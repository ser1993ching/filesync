using System.Text.Json.Nodes;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Engine.State;

namespace FileSync.Host.Commands;

/// <summary>
/// 状态命令：<c>status --task-id</c>。
///
/// 语义：**只读、且不碰端点**。
/// 端点挂了（NAS 掉线、目录被删）时 status 仍然要能用 —— 这正是它的用途。
/// 因此这里不探测端点、不校验 root 是否存在，只读任务自己的状态目录。
/// </summary>
public static class StatusCommand
{
    private static readonly CommandSpec Spec = new("status", ["task-id"], []);

    /// <summary>执行 <c>status</c>。</summary>
    public static async Task<int> RunAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        var parsed = CliOptions.Parse(tokens, Spec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "status", ExitCodes.UsageError, parsed.Error!);
        }

        var load = TaskLoader.TryLoad(context, "status", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        // 排除规则（T4.5）已实现：不再拒绝带规则的任务，而是在输出里**如实列出来** ——
        // 用户要能看见「哪些路径被排除了」。
        if (definition.Exclude.Count > 0 && !ExcludeRuleSet.TryValidateAll(definition.Exclude, out var excludeError))
        {
            return CommandOutput.Fail(
                context,
                "status",
                ExitCodes.ConfigurationInvalid,
                $"该任务的排除规则写法不合法：{excludeError}");
        }

        // 周期对账配置（T2.6）：与 sync 同一套判定。status 不能跑整体配置校验
        // （那会去碰端点相关的 root 存在性与卷身份），但审计配置是纯数字，必须在这也挡住。
        if (!AuditOptions.TryValidateDefinition(definition, out var auditConfigError))
        {
            return CommandOutput.Fail(
                context,
                "status",
                ExitCodes.ConfigurationInvalid,
                auditConfigError!);
        }

        var stateRoot = context.TaskStateRoot(definition.TaskId);
        var basePath = Path.Combine(stateRoot, "snapshots", "base.idx");
        var plansPath = Path.Combine(stateRoot, "plans");
        var ledgerPath = Path.Combine(stateRoot, "failures.json");

        var baseExists = File.Exists(basePath);
        var baseEntryCount = baseExists ? await CountBaseEntriesAsync(basePath, ct).ConfigureAwait(false) : 0;
        var planFileCount = CountFiles(plansPath, "*.plan");
        var failureCount = CountLedgerEntries(ledgerPath);

        var journalPath = Path.Combine(stateRoot, "journal", "state.log");
        var journalBytes = File.Exists(journalPath) ? new FileInfo(journalPath).Length : 0;

        // 状态目录总量（待办 #32）：用户要能看见「占了多少 / 上限是多少」。
        // null = 统计不出来（目录读不到）；0 = 目录还不存在或确实是空的。
        var stateDirectoryUsage = MeasureStateDirectory(stateRoot);

        // 生效策略：未配置 = 默认值（4 GB / 10 分钟 / 200 个文件）。
        var stateDirectoryPolicy = definition.StateDirectory ?? new StateDirectoryPolicy();

        // 审计报告目录与保留策略（待办 #24 ④）：份数 + 生效阈值。
        // 统计不出来时为 null（目录读不到），不是 0。
        var reportsPath = Path.Combine(stateRoot, AuditReportWriter.ReportsDirectoryName);
        var auditReportCount = CountAuditReports(reportsPath);
        var auditReportRetention = AuditReportRetentionPolicy.Effective(definition.AuditReportRetention);

        // 生效落点（待办 #29 第 3 条）：stateRoots 显示的是**配置值**（null = 用默认落点），
        // effectiveStateRoots 显示**实际生效**的路径（默认 = <root>\.filesync-trash）。
        //
        // 两个字段都要在：只看配置值，用户会以为「没配 = 没有落点」；
        // 只看生效值，就分不清「显式配的」与「默认的」（后者在 root 内、跟着 root 搬家）。
        //
        // 刻意**不建目录**：status 是只读命令，读一下不该在用户的盘上留痕迹。
        var effectiveStateRootA = EffectiveStateRoot(definition.StateRootA, definition.RootA);
        var effectiveStateRootB = EffectiveStateRoot(definition.StateRootB, definition.RootB);

        // 分端点 journal（Card J）：
        // null 一律表示「这一侧没有这份 journal」（没配数据目录，或配了但引擎还没写过）。
        // **不是 0**：0 会跟「有这份 journal 且它是空文件」混成一囘事，两者处置不同
        // （前者要配 --state-root-{side}，后者无事可做）。文本里再把两种 null 分开说。
        var journalBytesA = SideJournalBytes(definition.StateRootA);
        var journalBytesB = SideJournalBytes(definition.StateRootB);

        // 周期对账状态（T2.6）：只读 journal，不碰端点 —— status 的契约是「端点挂了也能用」。
        var audit = await ReadAuditStateAsync(stateRoot, ct).ConfigureAwait(false);

        // 周期对账的**配置**（来自任务定义）与**判定**（来自引擎的 AuditSchedule）。
        // 判定一律走 AuditSchedule：Host 里绝不自写时间比较，否则两边语义分叉时
        // 会出现「status 说没到期、sync 却强制全量」这种没法解释的情况。
        AuditOptions.Resolve(definition, null, null, out var schedule, out var auditSource, out _);

        var auditDecision = schedule is null
            ? null
            : new FileSync.Engine.Audit.AuditSchedule(schedule)
                .Decide(audit ?? FileSync.Engine.Audit.AuditState.Never, DateTimeOffset.UtcNow);

        var result = new JsonObject
        {
            ["taskId"] = definition.TaskId,
            ["name"] = definition.Name,
            ["rootA"] = definition.RootA,
            ["rootB"] = definition.RootB,
            ["direction"] = definition.Direction.ToString(),
            ["conflictPolicy"] = definition.ConflictPolicy.ToString(),
            ["deleteMode"] = new JsonObject
            {
                ["a"] = definition.DeleteModeA.ToString(),
                ["b"] = definition.DeleteModeB.ToString(),
            },
            ["acknowledgeUnrecoverableDeletes"] = definition.AcknowledgeUnrecoverableDeletes,

            // 排除规则（T4.5）：如实列出（用户要能看见「哪些路径被排除了」）。
            ["exclude"] = JsonEnvelope.ToArray(definition.Exclude),
            ["stateRoots"] = new JsonObject
            {
                ["a"] = definition.StateRootA,
                ["b"] = definition.StateRootB,
            },
            // 生效落点：只加不改（既有字段不动，--json 兼容）。
            ["effectiveStateRoots"] = new JsonObject
            {
                ["a"] = effectiveStateRootA,
                ["b"] = effectiveStateRootB,
            },
            ["baseExists"] = baseExists,
            ["baseEntryCount"] = baseEntryCount,
            ["planFileCount"] = planFileCount,
            ["failureLedgerEntryCount"] = failureCount,

            // 状态目录瘦身策略与当前占用（待办 #32）：只加新字段，不改旧字段。
            // totalBytes 为 null = 统计不出来（目录读不到），不是 0。
            ["stateDirectory"] = new JsonObject
            {
                ["configured"] = definition.StateDirectory is not null,
                ["totalBytes"] = stateDirectoryUsage?.TotalBytes,
                ["fileCount"] = stateDirectoryUsage?.FileCount,
                ["maxTotalBytes"] = stateDirectoryPolicy.MaxTotalBytes,
                ["minimumAgeMinutes"] = stateDirectoryPolicy.MinimumAgeMinutes,
                ["maxFilesPerPass"] = stateDirectoryPolicy.MaxFilesPerPass,
            },

            // journal 自动收敛阈值（Q2 定稿 8 MB，task add --journal-compact-mb；0 = 关闭）：
            // 只加新字段，不改旧字段。
            ["journalCompact"] = new JsonObject
            {
                ["configured"] = definition.JournalCompactThresholdMb is not null,
                ["thresholdMb"] = definition.JournalCompactThresholdMb ?? 8,
            },

            // 审计报告保留策略（待办 #24 ④）：reportCount 为 null = 统计不出来，不是 0。
            ["auditReportRetention"] = new JsonObject
            {
                ["configured"] = definition.AuditReportRetention is not null,
                ["reportCount"] = auditReportCount,
                ["maxReports"] = auditReportRetention.MaxReports,
                ["maxAgeDays"] = auditReportRetention.MaxAgeDays,
            },
            // journalBytes 是既有稳定字段（默认那份），**保留不改**：破坏既有 --json 字段等于破坏契约。
            // journals 是 Card J 新增的三份字节，default 与 journalBytes 恒相等。
            ["journalBytes"] = journalBytes,
            ["journals"] = new JsonObject
            {
                ["default"] = journalBytes,
                ["a"] = journalBytesA,
                ["b"] = journalBytesB,
            },
            ["auditInterval"] = definition.AuditIntervalText,

            // 自动同步（#40）：只加新字段，不改旧字段。
            // autSync 报的是**生效值**（不是落盘里的 null）——
            // 用户问「到底开没开」时不应该还要自己推演默认值。
            ["autoSync"] = definition.AutoSyncEffective,
            ["autoSyncInterval"] = definition.AutoSyncIntervalTicks is { } autoSyncTicks
                ? AuditOptions.FormatDuration(TimeSpan.FromTicks(autoSyncTicks))
                : null,

            ["auditMaxRuns"] = definition.AuditIntervalTicks is null
                ? null
                : definition.AuditMaxRuns ?? AuditOptions.DefaultMaxRuns,
            // T2.6：启用了周期对账就必须给出「何时到期」——即使还没跑过（journal 不存在）。
            // 只因为「没 journal」就把整个 audit 置 null，用户恰好就看不到最该知道的一句：
            // 「下次运行会强制全量」。没配周期时仍然是 null（不凭空造到期时间）。
            ["audit"] = auditDecision is null
                ? null
                : new JsonObject
                {
                    ["lastAuditUtc"] = audit?.LastAuditUtc?.ToString(
                        "O",
                        System.Globalization.CultureInfo.InvariantCulture),
                    ["runsSinceLastAudit"] = audit?.RunsSinceLastAudit ?? 0,
                    ["nextDueUtc"] = auditDecision.NextDueUtc?.ToString(
                        "O",
                        System.Globalization.CultureInfo.InvariantCulture),
                    ["due"] = auditDecision.Due,
                    ["reason"] = auditDecision.Reason.ToString(),
                },
        };

        var diagnostics = new JsonObject
        {
            ["dataRoot"] = context.DataRoot,
            ["stateRoot"] = stateRoot,
            ["checkedAtUtc"] = DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        };

        return CommandOutput.Succeed(
            context,
            "status",
            result,
            diagnostics,
            lines:
            [
                $"任务 {definition.TaskId}（{definition.Name}）",
                $"  方向 {definition.Direction}，冲突策略 {definition.ConflictPolicy}",
                $"  A: {definition.RootA}",
                $"  B: {definition.RootB}",
                .. DescribeExcludeLines(definition),
                .. DescribeStateRootLines(definition, effectiveStateRootA, effectiveStateRootB),
                $"  基线：{(baseExists ? $"{baseEntryCount} 条" : "尚未建立")}",
                $"  计划文件：{planFileCount} 个",
                $"  连续失败台账：{failureCount} 条",
                $"  journal：{journalBytes / 1024d:0.0} KB（只增不减；可用 journal --compact 压缩）",
                .. DescribeJournalLines(definition, journalBytesA, journalBytesB),
                .. DescribeStateDirectoryLines(stateDirectoryUsage, stateDirectoryPolicy),
                .. DescribeAuditReportRetentionLines(auditReportCount, auditReportRetention),
                .. DescribeAuditLines(definition, audit, auditDecision, auditSource),
                .. DescribeAutoSyncLines(definition),
            ]);
    }

    /// <summary>
    /// 状态目录的当前占用（总量字节 + 文件数）。
    ///
    /// ★ **null = 统计不出来**，不是 0：目录读不到（权限、并发删、路径坏了）时返回 null，
    /// 让用户知道「没数出来」而不是「目录是空的」—— 这两件事的处置完全不同。
    /// 目录**不存在**才算 0（任务还没跑过，状态目录还没建）。
    ///
    /// 只读、尽量宽容：单个文件读不到就跳过，不让 status 崩掉
    /// （status 的契约是「端点挂了、目录坏了也能用」）。
    /// </summary>
    private static (long TotalBytes, int FileCount)? MeasureStateDirectory(string stateRoot)
    {
        try
        {
            if (!Directory.Exists(stateRoot))
            {
                return (0L, 0);
            }

            long total = 0;
            var count = 0;

            foreach (var file in Directory.EnumerateFiles(stateRoot, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                    count++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 单个文件读不到就跳过（并发删除 / 权限）；不影响其余统计。
                }
            }

            return (total, count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 状态目录的文本展示（待办 #32）。
    ///
    /// 说清三件事：**现在占多少**、**上限多少**、**清理时删多旧 / 一轮删几个**。
    /// </summary>
    private static List<string> DescribeStateDirectoryLines(
        (long TotalBytes, int FileCount)? usage,
        StateDirectoryPolicy policy)
    {
        var usageText = usage is { } measured
            ? $"{FormatBytes(measured.TotalBytes)} / {measured.FileCount} 个文件"
            : "统计不出来（目录读不到）";

        var limitText = policy.MaxTotalBytes > 0
            ? FormatBytes(policy.MaxTotalBytes)
            : "不限";

        return
        [
            $"  状态目录：{usageText}（上限 {limitText}；"
                + $"年龄门槛 {policy.MinimumAgeMinutes} 分钟，单轮最多删 {policy.MaxFilesPerPass} 个文件）",
        ];
    }

    /// <summary>
    /// 报告目录里「本策略认得的」报告份数（待办 #24 ④）。
    ///
    /// ★ 只数**对得上名字**的（<c>audit-&lt;UTC&gt;.md</c>）：用户手工放进来的说明文件不是报告，
    /// 数进来会让「30 份上限」看起来悄悄失效。
    /// **null = 统计不出来**（目录读不到），不是 0：两者处置完全不同。
    /// 目录不存在算 0（还没产生报告）。
    /// </summary>
    private static int? CountAuditReports(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return 0;
            }

            var count = 0;
            foreach (var path in Directory.EnumerateFiles(directory))
            {
                if (AuditReportWriter.TryParseReportName(Path.GetFileName(path), out _))
                {
                    count++;
                }
            }

            return count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// 审计报告保留的文本展示（待办 #24 ④）。
    ///
    /// 说清两件事：**现在有几份**、**阈值是几份 / 几天**。
    /// </summary>
    private static List<string> DescribeAuditReportRetentionLines(
        int? reportCount,
        AuditReportRetentionPolicy policy)
    {
        var countText = reportCount is { } counted
            ? $"{counted} 份"
            : "统计不出来（目录读不到）";

        return
        [
            $"  审计报告：{countText}（上限 {policy.MaxReports} 份 / {policy.MaxAgeDays} 天；"
                + "超出即按最旧清理，删前写 journal）",
        ];
    }

    /// <summary>字节 → 人话（MB / GB）。</summary>
    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024d * 1024 * 1024):0.00} GB";
        }

        if (bytes >= 1024L * 1024)
        {
            return $"{bytes / (1024d * 1024):0.00} MB";
        }

        if (bytes >= 1024)
        {
            return $"{bytes / 1024d:0.00} KB";
        }

        return $"{bytes} B";
    }

    /// <summary>
    /// 自动同步的文本展示（#40）。
    ///
    /// 要说清两件事：**配置上开没开**、**间隔多少**。
    /// 「开没开」用**生效值**（老任务字段缺失 → 按开算），
    /// 不能把 null 说成「关」—— 那是会让人以为「升级后不会自动同步」的错话。
    ///
    /// ⚠ 这里**不说**「后台服务现在有没有在跑」：status 是独立进程，
    /// 它不知道常驻服务的循环状态（那个在界面里看）。
    /// </summary>
    private static List<string> DescribeAutoSyncLines(TaskDefinition definition)
    {
        if (!definition.AutoSyncEffective)
        {
            return ["  自动同步：关（可用 --auto-sync 开启；开启后文件变化会自动同步）"];
        }

        var interval = definition.AutoSyncIntervalTicks is { } ticks
            ? AuditOptions.FormatDuration(TimeSpan.FromTicks(ticks))
            : "15m";

        return [$"  自动同步：开（无变化时每 {interval} 对账一次；关掉用 --no-auto-sync）"];
    }

    /// <summary>
    /// 某一侧的**生效**回收区落点（不建目录、不碰端点）。
    ///
    /// 规则与 <c>TaskLoader.ResolveEndpointStateRoot</c> 一致，但**没有副作用**：
    /// 那份实现会 <c>Directory.CreateDirectory</c>，而 status 是只读命令，
    /// 不能因为读一下状态就在用户的盘上留痕迹（也不能因为共享掉线而报错）。
    ///
    /// 路径畸形时**原样返回**（不抛）：status 的契约是「端点挂了、路径坏了也能用」，
    /// 一个坏路径不该让整条命令崩掉 —— 至少用户还看得见「配的是个什么鬼」。
    /// </summary>
    private static string EffectiveStateRoot(string? configured, string syncRoot)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(configured))
            {
                return Path.Combine(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(syncRoot)),
                    ReservedPaths.TrashDirectoryName);
            }

            return Path.GetFullPath(configured);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return string.IsNullOrWhiteSpace(configured) ? syncRoot : configured;
        }
    }

    /// <summary>
    /// 回收区落点的文本展示：说清楚是「默认落点（跟着 root 走）」还是「显式配置」。
    /// </summary>
    private static List<string> DescribeStateRootLines(
        TaskDefinition definition,
        string effectiveA,
        string effectiveB)
    {
        string Line(string side, string? configured, string effective)
        {
            var label = side.ToUpperInvariant();

            return string.IsNullOrWhiteSpace(configured)
                ? $"  回收区落点({label})：{effective}（默认：root 内的 {ReservedPaths.TrashDirectoryName}，跟着 root 走）"
                : $"  回收区落点({label})：{effective}（显式配置）";
        }

        return
        [
            Line("a", definition.StateRootA, effectiveA),
            Line("b", definition.StateRootB, effectiveB),
        ];
    }

    /// <summary>
    /// 分端点 journal 的文本展示（Card J）：固定三行，看得见的空位比「少了一行」更说明问题。
    /// </summary>
    /// <remarks>
    /// 三种情形分开说：①这一侧没配数据目录（不可用）；②配了但还没跑过（没有 journal）；
    /// ③有 journal（给大小 + 怎么压这一份）。只说「0.0 KB」会把①②糊成③。
    /// </remarks>
    /// <summary>
    /// 排除规则的文本展示（T4.5）：一行一条。
    ///
    /// 为什么要展示：排除是「用户主动不看的东西」，
    /// 看不见就等于「以为排掉了、实际没排」。
    /// </summary>
    private static List<string> DescribeExcludeLines(TaskDefinition definition)
    {
        if (definition.Exclude.Count == 0)
        {
            return [];
        }

        var lines = new List<string> { $"  排除规则（{definition.Exclude.Count} 条，被排除的路径在判定表里不存在）：" };

        // 逐条回显时**带上它实际匹配什么**：语法刻意最小（不做正则/取反），
        // 但「node_modules」与「node_modules/」的差别是静默的 —— 前者排不掉整个目录。
        // 只回显规则文本会让用户以为排掉了，实际全量同步。
        var set = new ExcludeRuleSet(definition.Exclude);

        foreach (var rule in set.Rules)
        {
            lines.Add($"    {rule.Pattern}");
            lines.Add($"      {rule.DescribeScope()}");
        }

        // ★ 漏写末尾 '/' 的汇总提醒：逐条 ⚠ 容易淹没在长列表里，
        //   而这类误写的后果是「整个目录没排掉、全量同步」—— 必须再说一句。
        var missingSlash = set.Rules.Where(rule => rule.LooksLikeDirectoryName).ToList();
        if (missingSlash.Count > 0)
        {
            lines.Add(
                "    ⚠ 有 " + missingSlash.Count + " 条规则没写末尾 '/'，只匹配根目录下同名项，不会递归："
                + string.Join("、", missingSlash.Select(rule => rule.Pattern + " → " + rule.Pattern + "/"))
                + "。只想匹配根层那一个文件/目录时保持现状即可。");
        }

        // 写法非法而被跳过的规则必须**明确报出来** —— 构造期不抛，跳过就是静默失效。
        var parsedCount = set.Count;
        if (parsedCount != definition.Exclude.Count)
        {
            lines.Add($"    ⚠ 有 {definition.Exclude.Count - parsedCount} 条规则写法不合法、已被跳过（这些规则不会生效）");
        }

        return lines;
    }

    private static List<string> DescribeJournalLines(TaskDefinition definition, long? journalBytesA, long? journalBytesB)
    {
        string Line(string side, string? stateRoot, long? bytes)
        {
            var label = side.ToUpperInvariant();
            if (string.IsNullOrWhiteSpace(stateRoot))
            {
                return $"  journal({label})：未配置该侧数据目录（--state-root-{side}），没有这一份";
            }

            return bytes is { } length
                ? $"  journal({label})：{length / 1024d:0.0} KB（{stateRoot}；用 journal --compact --side {side} 压缩）"
                : $"  journal({label})：该侧尚无 journal（{stateRoot}）";
        }

        return
        [
            Line("a", definition.StateRootA, journalBytesA),
            Line("b", definition.StateRootB, journalBytesB),
        ];
    }

    /// <summary>
    /// 某一侧端点数据目录下 journal 的字节数；**这一侧没有 journal 时返回 null**。
    /// 「没有」包含两种：没配数据目录、配了但文件还不存在（引擎尚未写过）。
    /// </summary>
    /// <remarks>
    /// 路径规则必须与引擎一致（<c>TaskLoader.ResolveEndpointStateRoot</c> + <c>StateLayout.JournalDirectory</c>
    /// 两条合起来 = <c>&lt;state root&gt;/journal/state.log</c>）。这里**不**调 ResolveEndpointStateRoot，
    /// 因为它会 <c>Directory.CreateDirectory</c> —— status 是只读命令，不能因为读一下就替用户建目录。
    /// </remarks>
    private static long? SideJournalBytes(string? configuredStateRoot)
    {
        if (string.IsNullOrWhiteSpace(configuredStateRoot))
        {
            return null;
        }

        var path = Path.Combine(Path.GetFullPath(configuredStateRoot), "journal", "state.log");
        return File.Exists(path) ? new FileInfo(path).Length : null;
    }

    /// <summary>
    /// 周期对账的文本展示（T2.6）。
    ///
    /// 三种情形必须分开说，不能糊成一句：
    /// <list type="bullet">
    /// <item>没配周期 → 说「未启用」并给出开启方法（否则用户以为审计已经在跑）；</item>
    /// <item>配了但从未跑过 → 说「首轮即会全量审计」；</item>
    /// <item>配了且跑过 → 间隔 / 轮数 / 上次审计 / 预计下次（或「已到期」）。</item>
    /// </list>
    /// </summary>
    private static List<string> DescribeAuditLines(
        TaskDefinition definition,
        FileSync.Engine.Audit.AuditState? audit,
        FileSync.Engine.Audit.AuditDecision? decision,
        string auditSource)
    {
        if (decision is null || definition.AuditIntervalText is not { } intervalText)
        {
            return ["  周期对账：未启用（任务定义里没有 --audit-interval）"];
        }

        var maxRuns = definition.AuditMaxRuns ?? AuditOptions.DefaultMaxRuns;
        var header = $"  周期对账：每 {intervalText} 一次 / 最多 {maxRuns} 轮一次";

        if (audit?.LastAuditUtc is not { } lastAudit)
        {
            return
            [
                header,
                "    尚未审计过：下次运行即会强制全量对账。",
            ];
        }

        var lastLine = $"    上次审计 {lastAudit:yyyy-MM-dd HH:mm:ss}Z，之后已跑 {audit.RunsSinceLastAudit} 轮";

        var nextLine = decision.Due
            ? $"    已到期（{DescribeReason(decision.Reason)}）：下次运行会强制全量对账。"
            : $"    预计下次 {decision.NextDueUtc:yyyy-MM-dd HH:mm:ss}Z（最早，也可能因轮数上限提前）。";

        return [header, lastLine, nextLine];
    }

    /// <summary>判定原因的短中文说法（完整长句在引擎的 <c>Explanation</c> 里，这里只要标签）。</summary>
    private static string DescribeReason(FileSync.Engine.Audit.AuditReason reason) => reason switch
    {
        FileSync.Engine.Audit.AuditReason.NeverAudited => "从未审计过",
        FileSync.Engine.Audit.AuditReason.IntervalElapsed => "已满间隔",
        FileSync.Engine.Audit.AuditReason.MaxRunsExceeded => "已跑满轮数上限",
        FileSync.Engine.Audit.AuditReason.ClockRollback => "时钟回拨",
        _ => reason.ToString(),
    };

    /// <summary>
    /// 读周期对账状态；journal 不存在时返回 null（任务从没跑过）。
    ///
    /// 刻意不创建 journal：status 是只读命令，读一个不存在的文件不该留下任何痕迹。
    /// </summary>
    private static async Task<FileSync.Engine.Audit.AuditState?> ReadAuditStateAsync(
        string stateRoot,
        CancellationToken ct)
    {
        var journalPath = Path.Combine(stateRoot, "journal", "state.log");
        if (!File.Exists(journalPath))
        {
            return null;
        }

        using var journal = new FileSync.Storage.Journal.JournalStateStore(journalPath);
        await journal.InitializeAsync(ct).ConfigureAwait(false);

        return await FileSync.Engine.Audit.AuditMarker.ReadStateAsync(journal, ct).ConfigureAwait(false);
    }

    private static async Task<int> CountBaseEntriesAsync(string basePath, CancellationToken ct)
    {
        try
        {
            var store = new BaseStore(basePath);
            var count = 0;

            await foreach (var _ in store.ReadAsync(ct).ConfigureAwait(false))
            {
                count++;
            }

            return count;
        }
        catch (IOException)
        {
            return -1;
        }
    }

    private static int CountFiles(string directory, string pattern)
    {
        if (!Directory.Exists(directory))
        {
            return 0;
        }

        return Directory.GetFiles(directory, pattern).Length;
    }

    private static int CountLedgerEntries(string ledgerPath)
    {
        if (!File.Exists(ledgerPath))
        {
            return 0;
        }

        try
        {
            return new PermanentFailureLedger(ledgerPath).Entries.Count;
        }
        catch (IOException)
        {
            return -1;
        }
    }
}
