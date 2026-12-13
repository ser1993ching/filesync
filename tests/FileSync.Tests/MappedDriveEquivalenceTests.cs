using System.Diagnostics;
using FileSync.Abstractions.Endpoints;
using FileSync.Host;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 映射盘夹具：整个测试进程共用一个 <c>net use</c> 映射。
///
/// 映射是**进程级全局状态**，所以只能建一次、在进程退出时删掉；
/// 建不出来（没有 SMB 环境 / 盘符不够 / net use 失败）就整类跳过，
/// 不许在环境不具备时假装通过。
/// </summary>
public static class MappedDriveFixture
{
    private static readonly object Gate = new();
    private static bool _initialized;

    /// <summary>映射到的盘符（如 <c>Z:</c>）；失败时为 null。</summary>
    public static string? DriveLetter { get; private set; }

    /// <summary>映射到的共享根（如 <c>\\192.168.1.101\filesync</c>）；失败时为 null。</summary>
    public static string? ShareRoot { get; private set; }

    /// <summary>跳过的原因；为 null 表示夹具可用。</summary>
    public static string? SkipReason { get; private set; }

    /// <summary>确保映射就绪（幂等）。</summary>
    public static void Ensure()
    {
        lock (Gate)
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;

            var uncRoot = SmbTestEndpoint.Root;
            if (uncRoot is null)
            {
                SkipReason = $"未设置 {SmbTestEndpoint.RootVariable}，跳过映射盘用例。";
                return;
            }

            if (!WindowsPathIdentity.TryGetShareRoot(uncRoot, out var shareRoot, SystemNetworkDriveResolver.Instance))
            {
                SkipReason = $"无法从 {uncRoot} 推出共享根，跳过映射盘用例。";
                return;
            }

            var letter = FindFreeDriveLetter();
            if (RunNet($"use {letter} {shareRoot}") != 0)
            {
                SkipReason = $"net use {letter} {shareRoot} 失败，跳过映射盘用例。";
                return;
            }

            DriveLetter = letter;
            ShareRoot = shareRoot;

            // 进程退出时删掉映射：测试跑完不能给机器留一个野盘符。
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try
                {
                    RunNet($"use {letter} /delete /y");
                }
                catch (Exception)
                {
                    // 进程退出路径上不再抛异常。
                }
            };
        }
    }

    private static string FindFreeDriveLetter()
    {
        var used = DriveInfo.GetDrives()
            .Select(drive => drive.Name.TrimEnd('\\', '/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var letter in new[] { "Z:", "Y:", "X:", "W:", "V:" })
        {
            if (!used.Contains(letter))
            {
                return letter;
            }
        }

        throw new InvalidOperationException("没有空闲盘符可用于映射盘测试。");
    }

    private static int RunNet(string arguments)
    {
        var startInfo = new ProcessStartInfo("net.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        foreach (var part in arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            startInfo.ArgumentList.Add(part);
        }

        using var process = Process.Start(startInfo)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();

        return process.ExitCode;
    }
}

/// <summary>只在映射盘夹具就绪时运行的用例。</summary>
public sealed class MappedDriveFactAttribute : FactAttribute
{
    public MappedDriveFactAttribute()
    {
        MappedDriveFixture.Ensure();

        if (MappedDriveFixture.SkipReason is { } reason)
        {
            Skip = reason;
        }
    }
}

/// <summary>
/// 映射盘与 UNC 的等价性（T2.2，真机）。
///
/// 映射盘（<c>net use Z: \\nas\share</c>）与 UNC 指向**同一个 SMB 共享**，
/// 语义必须完全一致：同样的能力档案、同样的远端保护、同样的删除落点。
///
/// 这不是洁癖：旧判定只认 UNC，把映射盘当本地卷，于是
/// <list type="bullet">
/// <item>「远端完整但为空」保护对映射盘失效 —— WORKLOG §34.2 那个数据破坏 bug 从映射盘回来；</item>
/// <item>回收区同卷校验把映射盘与它背后的共享当成两个卷，正确配置被误拒（退出码 3）。</item>
/// </list>
///
/// 需要真实 SMB 端点：环境变量 <c>FILESYNC_PROBE_SMB_ROOT</c>。
/// </summary>
public sealed class MappedDriveEquivalenceTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _localA;
    private readonly List<string> _createdOnNas = [];

    public MappedDriveEquivalenceTests()
    {
        MappedDriveFixture.Ensure();

        _root = Path.Combine(Path.GetTempPath(), $"filesync-mapped-{Guid.NewGuid():N}"[..24]);
        _dataRoot = Path.Combine(_root, "data");
        _localA = Path.Combine(_root, "a");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_localA);
    }

    public void Dispose()
    {
        // NAS 上只留自己建的目录，用完必须清干净（不许碰共享根下的其他内容）。
        foreach (var path in _createdOnNas)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- 能力档案

    [MappedDriveFact]
    public void 映射盘与UNC_能力档案一致()
    {
        var uncRoot = MakeNasDir("unc");
        var mappedRoot = MakeMappedDir("map");

        var uncReport = new EndpointCapabilityProbe(uncRoot).Probe();
        var mappedReport = new EndpointCapabilityProbe(mappedRoot).Probe();

        // 端点类型必须一致：映射盘若被判成本地卷，远端保护就不生效。
        Assert.Equal(EndpointKind.SmbUnc, uncReport.Kind);
        Assert.Equal(uncReport.Kind, mappedReport.Kind);
        Assert.Equal(uncReport.FileSystemType, mappedReport.FileSystemType);

        // 共享身份一致：\\server\share 与 Z:\ 是同一个共享。
        Assert.Equal(uncReport.VolumeName, mappedReport.VolumeName);

        // 能力档案逐项一致（真实 NAS 实测：SMB 不支持原子替换、回收区语义可用）。
        Assert.Equal(uncReport.Capabilities, mappedReport.Capabilities);
        Assert.False(mappedReport.Capabilities.HasFlag(EndpointCapabilities.AtomicReplace));
    }

    [MappedDriveFact]
    public void 映射盘_远端被清空时不得据此删除本地文件()
    {
        // 这是映射盘必须与 UNC 同口径的**要害**：旧判定把映射盘当本地卷，
        // 于是这一条保护失效，远端被清空就会把本地文件删掉（WORKLOG §34.2 的数据破坏）。
        var uncRoot = MakeNasDir("unc-guard");
        var mappedRoot = MakeMappedDir("map-guard");
        var uncState = MakeNasDir("unc-guard-state");
        var mappedState = MakeNasDir("map-guard-state");

        var uncTask = RunTask("guard-unc", uncRoot, uncState);
        var mappedTask = RunTask("guard-map", mappedRoot, mappedState);

        foreach (var task in new[] { uncTask, mappedTask })
        {
            WriteFile(Path.Combine(task.LocalRoot, "a.txt"), "alpha");

            var first = Run("sync", "--task-id", task.TaskId, "--run");
            Assert.Equal(ExitCodes.Success, first.Code);

            // 把远端清空（模拟共享没挂上 / 目录被移走 / 权限配错）。
            foreach (var file in Directory.GetFiles(task.RemoteRoot))
            {
                File.Delete(file);
            }

            var second = Run("sync", "--task-id", task.TaskId, "--run");

            // 远端被清空 → 必须拒绝执行删除（退出码 5，需人工确认）。
            Assert.Equal(ExitCodes.ManualInterventionRequired, second.Code);
            Assert.Contains("confirm-empty-side", second.Error, StringComparison.Ordinal);

            // 最关键的一条：本地文件一个都不许少。
            Assert.True(File.Exists(Path.Combine(task.LocalRoot, "a.txt")), "远端被清空时删掉了本地文件 —— 数据破坏。");
        }
    }

    // ---------------------------------------------------------------- 删除落点

    [MappedDriveFact]
    public void 映射盘与UNC_删除落点一致_回收副本都落在NAS侧状态目录()
    {
        var uncState = MakeNasDir("unc-state");
        var mappedState = MakeNasDir("map-state");
        var uncRoot = MakeNasDir("unc-del");
        var mappedRoot = MakeMappedDir("map-del");

        var uncTask = RunTask("del-unc", uncRoot, uncState);
        var mappedTask = RunTask("del-map", mappedRoot, mappedState);

        foreach (var task in new[] { uncTask, mappedTask })
        {
            WriteFile(Path.Combine(task.LocalRoot, "old.txt"), "payload");

            var first = Run("sync", "--task-id", task.TaskId, "--run");
            Assert.Equal(ExitCodes.Success, first.Code);
            Assert.True(File.Exists(Path.Combine(task.RemoteRoot, "old.txt")), "复制没有落到远端。");

            // 删掉本地文件 → 引擎要删掉远端那份 → 远端那份先进**远端侧**回收区。
            File.Delete(Path.Combine(task.LocalRoot, "old.txt"));

            var second = Run("sync", "--task-id", task.TaskId, "--run");
            Assert.Equal(ExitCodes.Success, second.Code);
            Assert.False(File.Exists(Path.Combine(task.RemoteRoot, "old.txt")), "远端文件没有被删除。");

            // 回收副本必须落在该侧的状态目录（同一个共享内），不是本机任务数据目录。
            var recycled = Directory
                .GetFiles(task.StateRoot, "old.txt", SearchOption.AllDirectories)
                .ToArray();

            Assert.Single(recycled);
            Assert.Equal("payload", File.ReadAllText(recycled[0]));
        }
    }

    // ---------------------------------------------------------------- 夹具

    private sealed record TaskRun(string TaskId, string LocalRoot, string RemoteRoot, string StateRoot);

    private TaskRun RunTask(string taskId, string remoteRoot, string stateRoot)
    {
        var add = Run(
            "task", "add",
            "--task-id", taskId,
            "--name", taskId,
            "--root-a", _localA,
            "--root-b", remoteRoot,
            "--state-root-b", stateRoot);

        Assert.Equal(ExitCodes.Success, add.Code);

        return new TaskRun(taskId, _localA, remoteRoot, stateRoot);
    }

    /// <summary>在共享里建一个目录（用完由 Dispose 删掉）。</summary>
    private string MakeNasDir(string suffix)
    {
        var path = Path.Combine(MappedDriveFixture.ShareRoot!, $"night-t37-test-{suffix}-{Guid.NewGuid():N}"[..44]);
        Directory.CreateDirectory(path);
        _createdOnNas.Add(path);

        return path;
    }

    /// <summary>通过映射盘建一个目录（共享里的同一个目录，用完由 Dispose 删掉）。</summary>
    private string MakeMappedDir(string suffix)
    {
        var name = $"night-t37-test-{suffix}-{Guid.NewGuid():N}"[..44];
        var path = $"{MappedDriveFixture.DriveLetter}\\{name}";

        Directory.CreateDirectory(path);
        _createdOnNas.Add(Path.Combine(MappedDriveFixture.ShareRoot!, name));

        return path;
    }

    private static void WriteFile(string path, string content)
    {
        File.WriteAllText(path, content, new System.Text.UTF8Encoding(false));
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
    }

    private (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error);

        return (code, output.ToString(), error.ToString());
    }
}
