using System.Diagnostics;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 「只读提示」门禁：用户要求「如果是只读的情况，UI 要提示哪个文件能够访问但没有权限写入」。
///
/// 覆盖三段：
/// <list type="number">
/// <item><b>平台层</b>：<see cref="ReadOnlyEndpointInspector"/> 真能找出只读属性 / ACL 拒绝写入的文件与不可写根；</item>
/// <item><b>Host 层</b>：预览失败、执行单项失败都把「可读不可写」的清单放进 <see cref="RunProgress.ReadOnlyAccess"/>；</item>
/// <item><b>UI 状态层</b>：<see cref="UiReadOnlyNotice"/> 把报告变成浮层行与底栏摘要，可滚动。</item>
/// </list>
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class ReadOnlyNoticeTests : IDisposable
{
    private readonly string _basePath;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public ReadOnlyNoticeTests()
    {
        _basePath = Path.Combine(Path.GetTempPath(), "filesync-readonly-" + Guid.NewGuid().ToString("N")[..12]);
        _dataRoot = Path.Combine(_basePath, "data");
        _rootA = Path.Combine(_basePath, "A");
        _rootB = Path.Combine(_basePath, "B");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        AllowWrite(_rootB);
        ClearReadOnly(Path.Combine(_rootA, "draft.txt"));
        ClearReadOnly(Path.Combine(_rootA, "normal.txt"));

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(_basePath))
                {
                    Directory.Delete(_basePath, recursive: true);
                }

                break;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }
        }
    }

    // ---------------------------------------------------------------- 平台层

    [Fact]
    public void 检查器_只读属性文件_列为可读不可写()
    {
        WriteFile(_rootA, "draft.txt", "v1");
        WriteFile(_rootA, "normal.txt", "ok");
        var draft = Path.Combine(_rootA, "draft.txt");
        File.SetAttributes(draft, File.GetAttributes(draft) | FileAttributes.ReadOnly);

        var report = ReadOnlyEndpointInspector.Inspect(_rootA, "a");

        Assert.Equal("a", report.Side);
        Assert.True(report.RootReadable);
        Assert.True(report.RootWritable);
        var file = Assert.Single(report.Files);
        Assert.Equal("draft.txt", file.Path);
        Assert.Contains("只读", file.Reason, StringComparison.Ordinal);
        Assert.False(report.Truncated);
    }

    [Fact]
    public void 检查器_ACL拒绝写入的文件_列为可读不可写()
    {
        WriteFile(_rootA, "locked.txt", "v1");
        var locked = Path.Combine(_rootA, "locked.txt");
        DenyFileWrite(locked);

        try
        {
            var report = ReadOnlyEndpointInspector.Inspect(_rootA, "a");

            Assert.True(report.RootReadable);
            Assert.True(report.RootWritable);
            var file = Assert.Single(report.Files);
            Assert.Equal("locked.txt", file.Path);
            Assert.Contains("无写入权限", file.Reason, StringComparison.Ordinal);
        }
        finally
        {
            AllowWrite(locked);
        }
    }

    [Fact]
    public void 检查器_根目录不可写_可读但不可写()
    {
        WriteFile(_rootB, "inside.txt", "data");
        DenyWrite(_rootB);

        var report = ReadOnlyEndpointInspector.Inspect(_rootB, "b");

        Assert.Equal("b", report.Side);
        Assert.True(report.RootReadable);
        Assert.False(report.RootWritable);
        Assert.Empty(report.Files);
    }

    // ---------------------------------------------------------------- Host 层

    [Fact]
    public async Task 预览_同步根不可写_失败并报告只读根()
    {
        WriteFile(_rootA, "a.txt", "alpha");
        WriteFile(_rootB, "b.txt", "beta");
        DenyWrite(_rootB);

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1", SyncDirection.TwoWay);

        var started = manager.StartPreview("t1");
        Assert.True(started.Ok, started.Error);

        var progress = await WaitForFinishAsync(manager, started.RunId!);

        Assert.Equal(IpcRunPhase.Failed, progress.Phase);
        Assert.Contains("权限", progress.Error!, StringComparison.Ordinal);

        var reports = Assert.IsAssignableFrom<IReadOnlyList<ReadOnlyAccessReport>>(progress.ReadOnlyAccess);
        var report = Assert.Single(reports);
        Assert.Equal("b", report.Side);
        Assert.True(report.RootReadable);
        Assert.False(report.RootWritable);
    }

    [Fact]
    public async Task 执行_写入被拒目录失败_报告该文件可读不可写()
    {
        // A 侧多一个 sub/new.txt，B 侧的 sub 目录拒绝写入 → 执行到这一项必然 AccessDenied。
        WriteFile(_rootA, "sub/new.txt", "payload");
        var deniedDir = Path.Combine(_rootB, "sub");
        Directory.CreateDirectory(deniedDir);
        DenyWrite(deniedDir);

        try
        {
            using var manager = new SyncRunManager(_dataRoot);
            CreateTask("t1", SyncDirection.TwoWay);

            var started = manager.StartPreview("t1");
            var preview = await WaitForFinishAsync(manager, started.RunId!);
            Assert.Equal(IpcRunPhase.Completed, preview.Phase);

            var sync = manager.StartSync("t1", started.RunId!, preview.Preview!.Fingerprint, IpcDecision.KeepBoth);
            Assert.True(sync.Ok, sync.Error);

            var executed = await WaitForFinishAsync(manager, sync.RunId!);

            Assert.Equal(IpcRunPhase.Completed, executed.Phase);
            Assert.True(executed.FailedCount >= 1);

            var reports = Assert.IsAssignableFrom<IReadOnlyList<ReadOnlyAccessReport>>(executed.ReadOnlyAccess);
            var report = Assert.Single(reports, r => r.Side == "b");
            Assert.Contains(report.Files, f => f.Path == "sub/new.txt");
        }
        finally
        {
            AllowWrite(deniedDir);
        }
    }

    [Fact]
    public async Task 非权限失败_不带只读报告()
    {
        WriteFile(_rootA, "a.txt", "alpha");

        using var manager = new SyncRunManager(_dataRoot);
        CreateTask("t1", SyncDirection.TwoWay);

        var started = manager.StartPreview("t1");
        var preview = await WaitForFinishAsync(manager, started.RunId!);

        // 预览后内容变了 → 指纹过期，属于策略拒绝而不是权限失败。
        WriteFile(_rootA, "a2.txt", "beta");

        var sync = manager.StartSync("t1", started.RunId!, preview.Preview!.Fingerprint, IpcDecision.KeepBoth);
        var executed = await WaitForFinishAsync(manager, sync.RunId!);

        Assert.Equal(IpcRunPhase.Failed, executed.Phase);
        Assert.Null(executed.ReadOnlyAccess);
    }

    [Fact]
    public void 只读报告_经IPC序列化往返不丢()
    {
        var progress = new RunProgress
        {
            RunId = "run-1",
            TaskId = "t1",
            Kind = IpcRunKind.Execute,
            Phase = IpcRunPhase.Completed,
            Finished = true,
            StartedAtUtc = DateTimeOffset.UtcNow,
            ReadOnlyAccess =
            [
                new ReadOnlyAccessReport
                {
                    Side = "b",
                    Root = @"\\nas\share",
                    RootReadable = true,
                    RootWritable = false,
                    Files = [new ReadOnlyFileEntry { Path = "draft.txt", Reason = "只读属性" }],
                },
            ],
        };

        var json = System.Text.Json.JsonSerializer.Serialize(progress, IpcProtocol.Options);
        var round = System.Text.Json.JsonSerializer.Deserialize<RunProgress>(json, IpcProtocol.Options);

        Assert.NotNull(round?.ReadOnlyAccess);
        var report = Assert.Single(round!.ReadOnlyAccess!);
        Assert.Equal("b", report.Side);
        Assert.False(report.RootWritable);
        Assert.Equal("draft.txt", Assert.Single(report.Files).Path);
    }

    // ---------------------------------------------------------------- 夹具

    private void CreateTask(string taskId, SyncDirection direction)
    {
        var store = new TaskStore(_dataRoot);

        store.Add(new TaskDefinition
        {
            TaskId = taskId,
            Name = "只读提示测试",
            RootA = _rootA,
            RootB = _rootB,
            Direction = direction,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        });
    }

    private static async Task<RunProgress> WaitForFinishAsync(SyncRunManager manager, string runId)
    {
        for (var attempt = 0; attempt < 600; attempt++)
        {
            var progress = manager.GetProgress(runId);

            if (progress is not null && progress.Finished)
            {
                return progress;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"运行 {runId} 在 30 秒内没有结束。");
    }

    private static void WriteFile(string root, string relative, string content)
    {
        var absolute = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, content, new System.Text.UTF8Encoding(false));
        File.SetLastWriteTimeUtc(absolute, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
    }

    private static void ClearReadOnly(string path)
    {
        if (File.Exists(path))
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    /// <summary>
    /// 用 <c>icacls</c> 拒绝当前用户写入这个目录（只拒「写数据/追加」，保留读取与枚举）。
    /// 不用简单权限 <c>(W)</c>：在本机它连 SYNCHRONIZE 一并拒，结果连读都读不了 ——
    /// 那就不是「可访问但不可写」，而是不可访问了。
    /// </summary>
    private static void DenyWrite(string path)
    {
        var result = RunIcacls(path, "/deny", $"{Environment.UserName}:(WD,AD)");
        Assert.True(result == 0, $"icacls /deny 失败（退出码 {result}），无法造出不可写场景。");

        Assert.ThrowsAny<UnauthorizedAccessException>(
            () => File.WriteAllText(Path.Combine(path, "probe.txt"), "x"));
    }

    private static void DenyFileWrite(string path)
    {
        var result = RunIcacls(path, "/deny", $"{Environment.UserName}:(WD,AD)");
        Assert.True(result == 0, $"icacls /deny 失败（退出码 {result}），无法造出不可写场景。");

        Assert.ThrowsAny<UnauthorizedAccessException>(
            () => File.WriteAllText(path, "x"));

        // 前条件之二：仍然可读。
        Assert.NotEmpty(File.ReadAllText(path));
    }

    private static void AllowWrite(string path)
    {
        if (File.Exists(path) || Directory.Exists(path))
        {
            RunIcacls(path, "/remove:d", Environment.UserName);
        }
    }

    private static int RunIcacls(string path, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("icacls")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };

        startInfo.ArgumentList.Add(path);

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();

        return process.ExitCode;
    }
}

/// <summary>只读提示浮层的纯状态测试（无 Win32）。</summary>
public sealed class UiReadOnlyNoticeTests
{
    [Fact]
    public void 打开_生成侧别标题与文件行()
    {
        var notice = new UiReadOnlyNotice();
        notice.Open(
            [
                new ReadOnlyAccessReport
                {
                    Side = "a",
                    Root = @"C:\sync",
                    RootReadable = true,
                    RootWritable = true,
                    Files =
                    [
                        new ReadOnlyFileEntry { Path = "draft.txt", Reason = "只读属性" },
                        new ReadOnlyFileEntry { Path = "notes.txt", Reason = "无写入权限" },
                    ],
                },
            ],
            "运行因权限不足失败。");

        Assert.True(notice.Active);
        Assert.Equal("A 侧：C:\\sync", notice.Lines[2].Text);
        Assert.True(notice.Lines[2].Emphasis);
        Assert.Contains(notice.Lines, l => l.Text.Contains("draft.txt", StringComparison.Ordinal));
        Assert.Contains(notice.Lines, l => l.Text.Contains("notes.txt", StringComparison.Ordinal));
    }

    [Fact]
    public void 不可写根_给出目录权限不足提示()
    {
        var notice = new UiReadOnlyNotice();
        notice.Open(
            [
                new ReadOnlyAccessReport
                {
                    Side = "b",
                    Root = @"\\nas\share",
                    RootReadable = true,
                    RootWritable = false,
                },
            ]);

        Assert.Contains(notice.Lines, l => l.Text.Contains("同步根不可写入", StringComparison.Ordinal));
    }

    [Fact]
    public void 空报告_不打开()
    {
        var notice = new UiReadOnlyNotice();
        notice.Open([]);

        Assert.False(notice.Active);
    }

    [Fact]
    public void 滚动_夹在合法范围内()
    {
        var notice = new UiReadOnlyNotice();
        notice.Open([Report(20)]);

        notice.ScrollBy(5, 4);
        Assert.Equal(5, notice.Scroll);

        notice.ScrollBy(-100, 4);
        Assert.Equal(0, notice.Scroll);

        notice.ScrollBy(10000, 4);
        Assert.Equal(notice.Lines.Count - 4, notice.Scroll);
    }

    [Fact]
    public void 摘要_单文件直接点名_多文件给例子()
    {
        var single = UiReadOnlyNotice.Summarize([Report(1)]);
        Assert.Contains("1 个文件", single!, StringComparison.Ordinal);
        Assert.Contains("f0.txt", single!, StringComparison.Ordinal);

        var many = UiReadOnlyNotice.Summarize([Report(3)]);
        Assert.Contains("3 个文件", many!, StringComparison.Ordinal);
        Assert.Contains("如 f0.txt", many!, StringComparison.Ordinal);

        Assert.Null(UiReadOnlyNotice.Summarize(null));
    }

    [Fact]
    public void 浮层区域_在客户区内_关闭按钮在区域内()
    {
        var area = UiOverlays.ReadOnlyArea(1200, 800);
        Assert.True(area.Left >= 0 && area.Top >= 0);
        Assert.True(area.Right <= 1200 && area.Bottom <= 800);

        var button = UiOverlays.ReadOnlyCloseButton(area, 96);
        Assert.True(button.Left >= area.Left && button.Right <= area.Right);
        Assert.True(button.Top >= area.Top && button.Bottom <= area.Bottom);
    }

    private static ReadOnlyAccessReport Report(int files) => new()
    {
        Side = "a",
        Root = @"C:\sync",
        RootReadable = true,
        RootWritable = true,
        Files = [.. Enumerable.Range(0, files).Select(i => new ReadOnlyFileEntry
        {
            Path = $"f{i}.txt",
            Reason = "只读属性",
        })],
    };
}
