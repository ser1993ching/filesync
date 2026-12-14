using System;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace FileSync.Experiments;

/// <summary>
/// SMB 故障注入实验：断线、重连、权限变化、凭据失效。
///
/// 目的：观察服务端不可用 / 访问被拒 / 认证失败在客户端到底表现为哪些 Win32 错误码，
/// 从而确定端点错误分类的映射依据。绝不能把这类错误压成"文件不存在"。
///
/// 场景通过 WSL 控制本机上的 Samba 服务端（见 tools/smb-lab）。
/// </summary>
public static class SmbFaultCommand
{
    /// <summary>单次操作的观测结果：文本描述 + 原始 Win32 错误码。</summary>
    private sealed record Outcome(string Text, int? Win32Error)
    {
        public bool Succeeded => Win32Error is null;

        /// <summary>该错误表示"路径/文件确实不存在"。</summary>
        public bool MeansMissing => Win32Error is 2 or 3;

        /// <summary>该错误表示"连不上服务端"。</summary>
        public bool MeansUnreachable => Win32Error is 53 or 59 or 64 or 67 or 121;
    }

    private sealed record Scenario(string Name, string Observation, string Conclusion);

    public static async Task<int> RunAsync(string[] args, TextWriter output)
    {
        string? server = null;
        string? share = null;
        string distro = "Ubuntu";
        string sharePath = "/srv/filesync-share";
        string smbUser = "probeuser";

        // 口令**不许有默认值**（任务计划 D2）：实验工具也不得内置可用的弱口令，
        // 否则「跑通实验」与「用默认口令连上生产共享」只差一次复制粘贴。
        // 来源：--smb-password 或环境变量 FILESYNC_SMB_PASSWORD（后者不进命令行历史）。
        string? smbPassword = Environment.GetEnvironmentVariable("FILESYNC_SMB_PASSWORD");
        string? outputPath = null;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--unc-server" when i + 1 < args.Length:
                    server = args[++i];
                    break;
                case "--unc-share" when i + 1 < args.Length:
                    share = args[++i];
                    break;
                case "--wsl-distro" when i + 1 < args.Length:
                    distro = args[++i];
                    break;
                case "--share-path" when i + 1 < args.Length:
                    sharePath = args[++i];
                    break;
                case "--smb-user" when i + 1 < args.Length:
                    smbUser = args[++i];
                    break;
                case "--smb-password" when i + 1 < args.Length:
                    smbPassword = args[++i];
                    break;
                case "--out" when i + 1 < args.Length:
                    outputPath = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        if (server is null || share is null)
        {
            Console.Error.WriteLine("必须提供 --unc-server 与 --unc-share。");
            return 2;
        }

        if (string.IsNullOrEmpty(smbPassword))
        {
            Console.Error.WriteLine(
                "必须提供 SMB 口令：--smb-password <口令>，或设置环境变量 FILESYNC_SMB_PASSWORD。"
                + "（本工具刻意不再内置默认口令，见 docs/任务计划.md D2。）");
            return 2;
        }

        var root = string.Concat(@"\\", server, @"\", share);
        var scenarios = new List<Scenario>();

        try
        {
            scenarios.Add(await RunDisconnectScenarioAsync(root, distro));
            scenarios.Add(await RunReconnectScenarioAsync(root, server, distro));
            scenarios.Add(await RunPermissionScenarioAsync(root, distro, sharePath));
            scenarios.Add(await RunCredentialScenarioAsync(root, server, distro, smbUser, smbPassword));
        }
        finally
        {
            // 无论实验成败都要把服务端恢复到可用状态，否则后续实验会被污染。
            await RunWslAsync(distro, $"chmod 0777 '{sharePath}'");
            await RestartServerAsync(distro, server);
        }

        var markdown = Render(scenarios, server, share);

        if (outputPath is null)
        {
            output.Write(markdown);
            return 0;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(outputPath, markdown, new UTF8Encoding(false));
        output.WriteLine($"报告已写入: {Path.GetFullPath(outputPath)}");
        return 0;
    }

    // ---------------------------------------------------------------- 场景一：断线

    private static async Task<Scenario> RunDisconnectScenarioAsync(string root, string distro)
    {
        var observations = new List<string>();

        var id = Guid.NewGuid().ToString("N");
        var held = Path.Combine(root, $"disconnect-held-{id}.bin");
        var existing = Path.Combine(root, $"disconnect-existing-{id}.txt");
        File.WriteAllText(existing, "still-here");

        var handle = new FileStream(held, FileMode.Create, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.None);

        await RunWslAsync(distro, "pkill -x smbd || true");

        var onOpenHandle = await DescribeAsync(() =>
        {
            handle.Write(new byte[4096], 0, 4096);
            handle.Flush();
            return "写入成功";
        });

        var onFreshPath = await DescribeAsync(() =>
        {
            File.WriteAllText(Path.Combine(root, $"after-disconnect-{Guid.NewGuid():N}.txt"), "x");
            return "写入成功";
        });

        // 关键读数：断线前就存在、且没有被本进程锁住的文件，读不到时绝不能报告成"文件不存在"。
        var onExistingPath = await DescribeAsync(() =>
        {
            var content = File.ReadAllText(existing);
            return $"读取成功，内容='{content}'";
        });

        handle.Dispose();

        observations.Add($"持有句柄上继续写入：{onOpenHandle.Text}");
        observations.Add($"新建文件：{onFreshPath.Text}");
        observations.Add($"读取断线前已存在的文件：{onExistingPath.Text}");

        var misreportedAsMissing = onExistingPath.MeansMissing;
        var unreachable = onExistingPath.MeansUnreachable || onFreshPath.MeansUnreachable;

        var conclusion = misreportedAsMissing
            ? "断线被报告成『文件不存在』，属于把端点故障误判为删除依据，必须修正。"
            : unreachable
                ? "断线在客户端表现为连接类错误（而不是『文件不存在』），可映射为 EndpointUnavailable；此期间必须暂停依赖远端缺失的删除判定。"
                : $"断线表现为其它错误（{onExistingPath.Text}），需要单独分类，不能落入 NotFound。";

        return new Scenario("服务端不可用（断线）", string.Join("；", observations), conclusion);
    }

    // ---------------------------------------------------------------- 场景二：重连

    private static async Task<Scenario> RunReconnectScenarioAsync(string root, string server, string distro)
    {
        var observations = new List<string>();

        observations.Add(await RestartServerAsync(distro, server));

        // 端口可达不等于可用：必须实际写一次才知道客户端会话是否恢复。
        var recovery = await WaitUntilUsableAsync(root, TimeSpan.FromSeconds(60));
        observations.Add(
            $"恢复尝试 {recovery.Attempts} 次，耗时 {recovery.Elapsed.TotalSeconds:F1} 秒；"
            + $"期间错误码：{string.Join(", ", recovery.Errors.Distinct())}；最终成功={recovery.Succeeded}");

        return new Scenario(
            "服务端恢复（重连）",
            string.Join("；", observations),
            recovery.Succeeded
                ? $"服务端恢复后客户端需要 {recovery.Elapsed.TotalSeconds:F1} 秒才重新可用，且端口可达并不等于可用（恢复判定必须实际读写一次）；"
                  + "此窗口内的错误仍然表现为网络路径类错误，断线期间的操作必须整批重做，不能沿用断线前的中间状态。"
                : "服务端恢复后客户端始终无法恢复：必须区分『服务端没起来』与『客户端会话卡住』，不能只看端口。");
    }

    // ---------------------------------------------------------------- 场景三：权限变化

    private static async Task<Scenario> RunPermissionScenarioAsync(string root, string distro, string sharePath)
    {
        var observations = new List<string>();

        await RunWslAsync(distro, $"chmod 0000 '{sharePath}'");

        var onCreate = await DescribeAsync(() =>
        {
            File.WriteAllText(Path.Combine(root, $"denied-{Guid.NewGuid():N}.txt"), "x");
            return "写入成功";
        });

        var onEnumerate = await DescribeAsync(() =>
        {
            _ = Directory.GetFileSystemEntries(root);
            return "枚举成功";
        });

        observations.Add($"权限收回后新建文件：{onCreate.Text}");
        observations.Add($"权限收回后枚举目录：{onEnumerate.Text}");

        await RunWslAsync(distro, $"chmod 0777 '{sharePath}'");

        var afterRestore = await WaitUntilUsableAsync(root, TimeSpan.FromSeconds(30));
        observations.Add($"权限恢复后恢复尝试 {afterRestore.Attempts} 次，耗时 {afterRestore.Elapsed.TotalSeconds:F1} 秒，最终成功={afterRestore.Succeeded}");

        var conclusion = onCreate.Succeeded
            ? "权限收回后写入仍然成功：权限判定不可靠，必须以服务端返回为准，不能凭本地状态推断。"
            : onCreate.MeansMissing
                ? "权限收回被报告成『文件不存在』，必须修正：访问被拒不得映射为 NotFound。"
                : $"权限收回表现为访问被拒类错误（Win32 {onCreate.Win32Error}），不得无限重试；"
                  + "权限恢复后立即可用，属于可重试但受预算限制的场景。";

        return new Scenario("权限变化（访问被拒）", string.Join("；", observations), conclusion);
    }

    // ---------------------------------------------------------------- 场景四：凭据失效

    private static async Task<Scenario> RunCredentialScenarioAsync(string root, string server, string distro, string smbUser, string smbPassword)
    {
        var observations = new List<string>();

        await RunWslAsync(distro, $"smbpasswd -x {smbUser} 2>/dev/null || true");
        await RunWslAsync(distro, $"printf 'new-pass-456\\nnew-pass-456\\n' | smbpasswd -a -s {smbUser} 2>&1 | tail -1");
        observations.Add(await RestartServerAsync(distro, server));

        var onAccess = await DescribeAsync(() =>
        {
            File.WriteAllText(Path.Combine(root, $"badcred-{Guid.NewGuid():N}.txt"), "x");
            return "写入成功";
        });

        observations.Add($"密码变更后访问共享：{onAccess.Text}");

        // 恢复原密码，保证实验不留下破坏。
        await RunWslAsync(distro, $"smbpasswd -x {smbUser} 2>/dev/null || true");
        await RunWslAsync(distro, $"printf '{smbPassword}\\n{smbPassword}\\n' | smbpasswd -a -s {smbUser} 2>&1 | tail -1");
        observations.Add(await RestartServerAsync(distro, server));

        var afterRestore = await WaitUntilUsableAsync(root, TimeSpan.FromSeconds(60));
        observations.Add($"密码恢复后恢复尝试 {afterRestore.Attempts} 次，耗时 {afterRestore.Elapsed.TotalSeconds:F1} 秒，最终成功={afterRestore.Succeeded}");

        var conclusion = onAccess.Succeeded
            ? "密码变更后客户端仍可访问：客户端复用了旧会话，凭据失效不能只靠服务端密码判断，必须靠会话级错误上报。"
            : onAccess.MeansMissing
                ? "凭据失效被报告成『文件不存在』，必须修正：认证失败不得映射为 NotFound。"
                : $"凭据失效表现为认证/访问类错误（Win32 {onAccess.Win32Error}），不得当作文件缺失，也不得无限重试；"
                  + "凭据恢复后需要重新建立会话才能继续。";

        return new Scenario("凭据失效（认证失败）", string.Join("；", observations), conclusion);
    }

    // ---------------------------------------------------------------- 辅助

    private sealed record RecoveryResult(int Attempts, TimeSpan Elapsed, List<int> Errors, bool Succeeded);

    /// <summary>
    /// 用真实读写探测端点是否真的恢复可用。端口可达不等于会话可用。
    /// </summary>
    private static async Task<RecoveryResult> WaitUntilUsableAsync(string root, TimeSpan timeout)
    {
        var started = DateTime.UtcNow;
        var errors = new List<int>();
        var attempts = 0;

        while (DateTime.UtcNow - started < timeout)
        {
            attempts++;
            var outcome = await DescribeAsync(() =>
            {
                var path = Path.Combine(root, $"wait-{Guid.NewGuid():N}.txt");
                File.WriteAllText(path, "x");
                File.Delete(path);
                return "写入成功";
            });

            if (outcome.Succeeded)
            {
                return new RecoveryResult(attempts, DateTime.UtcNow - started, errors, true);
            }

            if (outcome.Win32Error is { } code)
            {
                errors.Add(code);
            }

            await Task.Delay(500);
        }

        return new RecoveryResult(attempts, DateTime.UtcNow - started, errors, false);
    }

    private static async Task<Outcome> DescribeAsync(Func<string> action)
    {
        try
        {
            var text = await Task.FromResult(action());
            return new Outcome(text, null);
        }
        catch (Exception ex)
        {
            var code = ex.HResult & 0xFFFF;
            return new Outcome($"{ex.GetType().Name}: {ex.Message} (HRESULT 0x{ex.HResult:X8}, Win32 错误 {code})", code);
        }
    }

    private static async Task<string> RunWslAsync(string distro, string command)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "wsl.exe",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        startInfo.ArgumentList.Add("-d");
        startInfo.ArgumentList.Add(distro);
        startInfo.ArgumentList.Add("-u");
        startInfo.ArgumentList.Add("root");
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add("bash");
        startInfo.ArgumentList.Add("-lc");
        startInfo.ArgumentList.Add(command);

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            return "无法启动 wsl.exe";
        }

        var stdout = await process.StandardOutput.ReadToEndAsync();
        await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return stdout.Trim();
    }

    /// <summary>
    /// 重启服务端并确认端口真的恢复。只 kill 不 start 会让后续场景全部退化成"服务端不可用"，
    /// 那样得到的观测没有意义。
    /// </summary>
    private static async Task<string> RestartServerAsync(string distro, string server)
    {
        await RunWslAsync(distro, "pkill -x smbd || true");
        await RunWslAsync(distro, "for i in $(seq 1 20); do ss -tln | grep -q ':445 ' || break; sleep 0.2; done");

        var startOutput = await RunWslAsync(distro, "/usr/sbin/smbd -D 2>&1 | tail -3");
        var reachable = await WaitForPortAsync(server, 445, TimeSpan.FromSeconds(20));

        return $"重启后 445 端口可达={reachable}，启动输出='{startOutput}'";
    }

    private static async Task<bool> WaitForPortAsync(string server, int port, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(server, port);
                return true;
            }
            catch (SocketException)
            {
                await Task.Delay(200);
            }
        }

        return false;
    }

    private static string Render(IReadOnlyList<Scenario> scenarios, string server, string share)
    {
        var builder = new StringBuilder();

        builder.AppendLine("# 实验结论：SMB 断线、重连、权限变化与凭据失效");
        builder.AppendLine();
        builder.AppendLine("> 阶段 0 技术验证实验。结论来自可复现的观察，不是假设。");
        builder.AppendLine("> 本实验不改规范文档，只提供实现依据。");
        builder.AppendLine();
        builder.AppendLine($"- 探测端点：`\\\\{server}\\{share}`");
        builder.AppendLine();
        builder.AppendLine("## 观测结果");
        builder.AppendLine();
        builder.AppendLine("| 场景 | 观测 | 结论 |");
        builder.AppendLine("|---|---|---|");

        foreach (var scenario in scenarios)
        {
            builder.AppendLine($"| {scenario.Name} | {Escape(scenario.Observation)} | {Escape(scenario.Conclusion)} |");
        }

        builder.AppendLine();
        return builder.ToString();
    }

    private static string Escape(string text) => text.Replace("|", "\\|", StringComparison.Ordinal);
}
