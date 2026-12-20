using System.IO.Pipes;
using System.Text.Json.Nodes;
using FileSync.Host.Commands;
using FileSync.Host.Monitoring;
using FileSync.Host.Shell;
using FileSync.Platform.Windows.Shell;

namespace FileSync.Host.Ipc;

/// <summary>
/// IPC 命令：<c>ipc serve [--pipe &lt;名&gt;]</c>。
///
/// 它是 Host 的**服务形态**：起来之后阻塞在命名管道上，直到 Ctrl+C（令牌取消）
/// 或客户端发来 <c>Shutdown</c>。
///
/// 未经 <c>--json</c> 时只在 stderr 打一行「正在监听」，给终端里的人一个反馈；
/// <c>--json</c> 模式下 stdout 只输出**一条**「服务已就绪」信封，然后静默 ——
/// 脚本按行读 stdout 时不会被日志淹没。结束时（无论成功或取消）都**不**再输出半截字节：
/// 服务日志属于 stderr。
///
/// 这个命令**不写任何文件**：任务清单由别的命令写，这里只读。
/// </summary>
public static class IpcCommand
{
    /// <summary>
    /// <c>ipc</c> 的参数规格（公开出来是为了让门禁能钉住「哪些选项是合法的」）。
    /// </summary>
    /// <remarks>
    /// <c>--no-auto-sync</c> 是**总开关**：默认开（产品决策），关掉后任何任务都不会进常驻同步循环。
    /// 它是任务级 <c>autoSync</c> 的「且」关系 —— 两者都开才会跑。
    /// 用它排障，或用在不想要后台轮次的场合。
    /// </remarks>
    public static CommandSpec Spec { get; } = new("ipc", ["pipe"], ["tray", "no-auto-sync"]);

    /// <summary>执行 <c>ipc serve</c>。</summary>
    public static async Task<int> RunAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        if (tokens.Length == 0 || tokens[0] != "serve")
        {
            return CommandOutput.Fail(
                context,
                "ipc",
                ExitCodes.UsageError,
                tokens.Length == 0
                    ? "ipc 需要一个子命令（目前只有 serve）。"
                    : $"ipc 不认识子命令 '{tokens[0]}'（目前只有 serve）。");
        }

        var parsed = CliOptions.Parse(tokens[1..], Spec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "ipc", ExitCodes.UsageError, parsed.Error!);
        }

        var pipeName = parsed.Value("pipe") ?? SessionHost.DefaultPipeName();

        // 托盘外壳是**显式开关**：交互式桌面里才需要托盘，
        // CI / 脚本 / 单元测试里起托盘纯噪音（待办清单 #2、WORKLOG §93）。
        var wantTray = parsed.Has("tray");

        var invalid = SessionHost.ValidatePipeName(pipeName);
        if (invalid is not null)
        {
            return CommandOutput.Fail(context, "ipc", ExitCodes.UsageError, invalid);
        }

        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // ★ 本机只允许一个后台 Host（WORKLOG §83）。
        //
        // 抢不到就说明已经有一个在跑：这不是错误，是用户双击了两次图标。
        // 直接退 0 并告诉他怎么把已有窗口叫出来 / 怎么停掉它 ——
        // 比让其跑到建管道那一步再报「名字被占」干净得多，也不会多占一份内存。
        using var single = SingleInstanceGuard.TryAcquire();
        if (single is null)
        {
            if (context.Json)
            {
                context.Output.WriteLine(JsonEnvelope.Success(
                    "ipc",
                    new JsonObject
                    {
                        ["subcommand"] = "serve",
                        ["alreadyRunning"] = true,
                    },
                    new JsonObject { ["dataRoot"] = context.DataRoot }));
            }
            else
            {
                context.Output.WriteLine(SingleInstanceGuard.AlreadyRunningMessage("FileSync.Host.exe"));
            }

            return ExitCodes.Success;
        }

        var query = PagedTaskQuery.ForDataRoot(context.DataRoot);

        // 运行管理（首次同步三段式）：预览 / 决策 / 执行都在 Host 侧跑，
        // UI 只发命令与读分页结果。
        //
        // ★ 任务级串行门闩（待办 #39 / #40）：必须与自动同步循环管理器**共用同一个实例**，
        // 共享了才能保证「手动立即同步」与「自动轮次」不会同时跑同一任务。
        var serialGate = new TaskSerialGate();

        using var runs = new SyncRunManager(context.DataRoot, serialGate);

        // 常驻自动同步（#40 方案 A）：为每个启用了 autoSync 的任务各跑一条循环。
        // 默认开；--no-auto-sync 可全局关掉。
        var wantAutoSync = !parsed.Has("no-auto-sync");
        await using var autoSync = new TaskSyncLoopManager(
            context.DataRoot,
            serialGate,
            message => context.Error.WriteLine(message));

        // 中心服务（恢复中心 / 日志）：同样是 Host 侧的事，UI 只读分页结果。
        var centers = new TaskCenterService(context.DataRoot);

        // 设置服务（排除规则增删）：写入仍走 Host 校验（UI 不自己判规则写法）。
        var settings = new TaskSettingsService(context.DataRoot);

        // 回收区服务（查看 / 定位 / 还原）：查看只读，还原是唯一的写命令且需 UI 二次确认。
        var recycle = new RecycleCenterService(context.DataRoot);

        // 任务配置服务（精简 UI 的配置读写）：写入走同一套 Host 校验。
        var configs = new TaskConfigService(context.DataRoot);

        var host = new SessionHost(
            query,
            stopping.Cancel,
            runs,
            centers,
            settings,
            recycle,
            configs,
            autoSync);

        // ★ 先把管道真正建起来，**再**宣布就绪。
        //
        // 修之前的顺序是反的：先打「已就绪」，建管道时若名字被另一个 Host 占用
        // 就抛未处理 IOException 直接崩 —— 人看到「已就绪」+ 一堆堆栈，UI 那边却说「连不上」，
        // 两句话对不上，让人以为 Host 好好跑着只是 UI 坏了。
        NamedPipeServerStream first;
        try
        {
            first = SessionHost.CreateServer(pipeName);
        }
        catch (InvalidOperationException ex)
        {
            // 管道名被占用 / 无权创建：这是「环境已占用」，不是配置错误。
            // 退回码 6（EndpointUnavailable），与「NAS 掉线、目录不可写」同一类。
            return CommandOutput.Fail(context, "ipc", ExitCodes.EndpointUnavailable, ex.Message);
        }

        // 现在管道确实存在了，说「已就绪」才算数。
        // 仍先写就绪信息再开始 accept：反过来的话脚本读不到「已就绪」就已经有连接进来了。
        if (context.Json)
        {
            context.Output.WriteLine(JsonEnvelope.Success(
                "ipc",
                new JsonObject
                {
                    ["subcommand"] = "serve",
                    ["pipe"] = pipeName,
                    ["maxLimit"] = PagedTaskQuery.MaxLimit,
                    ["schemaVersion"] = IpcProtocol.SchemaVersion,
                },
                new JsonObject
                {
                    ["dataRoot"] = context.DataRoot,
                    ["startedAtUtc"] = DateTimeOffset.UtcNow.ToString(
                        "O",
                        System.Globalization.CultureInfo.InvariantCulture),
                }));
        }
        else
        {
            context.Output.WriteLine($"IPC 服务已就绪：管道 {pipeName}（Ctrl+C 退出）");
        }

        // 托盘外壳（可选，--tray）：菜单里的「退出 FileSync 后台服务」
        // = 取消服务循环 → 管道关闭、状态落盘、退出码 0（干净收尾，不是强杀）。
        //
        // 放在「已就绪」之后才起：否则用户能在服务还没建好管道时就点退出。
        BackgroundShell? shell = null;
        if (wantTray)
        {
            DesktopShell.SetConsoleTitle(BackgroundShell.DisplayName);
            shell = BackgroundShell.Start(() => stopping.Cancel());

            // 托盘起没起来要说一句：起不来时服务照常跑，但用户得知道
            // 「为什么任务栏里没有那个图标」。
            context.Error.WriteLine(shell is null
                ? "托盘图标：不可用（当前环境没有可用的桌面会话），服务照常运行。"
                : "托盘图标：已就绪（右键图标可「打开主窗口 / 退出后台服务」）。");
        }

        // 常驻自动同步：为启用了 autoSync 的任务各起一条循环（#40 方案 A）。
        //
        // **在「已就绪」之后**才起：否则任务一多端点探测就把启动拖慢，
        // 外面读不到「已就绪」还以为 Host 没起来。
        // 也**不等**每条循环跑起来 —— StartAll 只负责把 Task 派出去。
        if (wantAutoSync)
        {
            var (started, overLimit) = autoSync.StartAll(stopping.Token);

            context.Error.WriteLine(started + overLimit == 0
                ? "自动同步：没有需要自动同步的任务（任务可用 --auto-sync / --no-auto-sync 控制）。"
                : $"自动同步：已启用 {started} 个任务的常驻循环"
                    + (overLimit > 0
                        ? $"（另有 {overLimit} 个任务因超出上限 {TaskSyncLoopManager.MaxAutoSyncLoops} 未启用，可在 status 里查看）"
                        : string.Empty)
                    + "。退出用 Ctrl+C 或托盘菜单。");
        }
        else
        {
            context.Error.WriteLine("自动同步：已用 --no-auto-sync 全局关闭（手动同步不受影响）。");
        }

        // 首次升级提示（#40 第 10 步）：默认开了自动同步，老任务升级后也会自动同步 ——
        // 用户没授权过这件事，至少得让 ta 知道。
        // **只提示一次**（标记文件），**只托盘气泡不弹系统窗**，没有托盘就静默跳过。
        if (wantAutoSync && shell is not null)
        {
            var notice = new AutoSyncUpgradeNotice(context.DataRoot);

            try
            {
                var tasks = context.Store.Load();
                var text = notice.Prepare(tasks);

                if (text is not null)
                {
                    shell.ShowBalloon("FileSync", text);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TaskStoreException)
            {
                // 提示不了就算了：功能不受影响。
            }
        }

        try
        {
            await host.RunAsync(pipeName, stopping.Token, first).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            // 后续轮次建管道失败（或预先建的那条已释放后又抢不到）：同样归为环境已占用。
            return CommandOutput.Fail(context, "ipc", ExitCodes.EndpointUnavailable, ex.Message);
        }
        finally
        {
            // 正常路径下 RunAsync 已经接管并释放了它；取消/异常路径由这里关。
            first.Dispose();
            shell?.Dispose();
        }

        // Ctrl+C 与 Shutdown 都是**正常结束**（退出码 0）：用户主动停服务不是失败。
        return ExitCodes.Success;
    }
}
