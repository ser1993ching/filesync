using System.Globalization;
using System.Text.Json.Nodes;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;
using FileSync.Platform.Windows.Credentials;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Host.Commands;

/// <summary>
/// 任务管理命令：<c>task add</c> / <c>task list</c> / <c>task remove</c>。
///
/// 这一层只管**配置**：写任务定义、读任务定义、删任务定义。
/// 跑同步是 <c>sync</c> 的事。
/// </summary>
public static class TaskCommands
{
    private static readonly CommandSpec AddSpec = new(
        "task add",
        [
            "name", "root-a", "root-b", "task-id", "direction", "conflict", "concurrency",
            "recycle-a", "recycle-b", "state-root-a", "state-root-b",
            "recycle-max-mb-a", "recycle-max-mb-b",
            "recycle-days-a", "recycle-days-b",
            "recycle-max-entries-a", "recycle-max-entries-b",
            "state-dir-max-mb", "state-dir-min-age-minutes", "state-dir-max-files",
            "journal-compact-mb",
            "audit-retention-max-reports", "audit-retention-max-age-days",
            "audit-interval", "audit-max-runs", "credential", "credential-a", "credential-b",
            "auto-sync-interval",
        ],
        ["no-recycle", "i-accept-unrecoverable-deletes", "lease", "auto-sync", "no-auto-sync"])
    {
        MultiValueOptions = ["exclude"],
    };

    private static readonly CommandSpec ListSpec = new("task list", [], []);

    private static readonly CommandSpec RemoveSpec = new("task remove", ["task-id"], []);

    /// <summary>分派 <c>task</c> 子命令。</summary>
    public static int Run(CliContext context, string[] tokens)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        if (tokens.Length == 0)
        {
            return CommandOutput.Fail(
                context,
                "task",
                ExitCodes.UsageError,
                "task 需要子命令：add / list / remove。");
        }

        var subcommand = tokens[0];
        var rest = tokens[1..];

        return subcommand switch
        {
            "add" => Add(context, rest),
            "list" => List(context, rest),
            "remove" => Remove(context, rest),
            _ => CommandOutput.Fail(
                context,
                "task",
                ExitCodes.UsageError,
                $"未知的 task 子命令 '{subcommand}'（可用：add / list / remove）。"),
        };
    }

    private static int Add(CliContext context, string[] tokens)
    {
        var parsed = CliOptions.Parse(tokens, AddSpec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.UsageError, parsed.Error!);
        }

        // 排除规则（T4.5）：**真的会生效**（判定阶段跳过两侧观察）。
        // 写法必须先校验 —— 一条写错的规则会让用户以为排掉了、实际没排。
        var excludes = parsed.ValuesOf("exclude");

        if (!ExcludeRuleSet.TryValidateAll(excludes, out var excludeError))
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.UsageError, excludeError!);
        }

        var name = parsed.Value("name");
        var rootA = parsed.Value("root-a");
        var rootB = parsed.Value("root-b");

        if (name is null || rootA is null || rootB is null)
        {
            return CommandOutput.Fail(
                context,
                "task.add",
                ExitCodes.UsageError,
                "必填选项缺失：--name、--root-a、--root-b。");
        }

        if (!TryParseDirection(parsed.Value("direction"), out var direction))
        {
            return CommandOutput.Fail(
                context,
                "task.add",
                ExitCodes.UsageError,
                $"--direction 取值非法（可用：two-way / one-way-to-b / one-way-to-a）。");
        }

        if (!TryParseConflictPolicy(parsed.Value("conflict"), out var conflictPolicy))
        {
            return CommandOutput.Fail(
                context,
                "task.add",
                ExitCodes.UsageError,
                "--conflict 取值非法（可用：keep-both / prefer-newer / prefer-older / manual）。");
        }

        var concurrency = 1;
        if (parsed.Value("concurrency") is { } concurrencyText)
        {
            if (!int.TryParse(concurrencyText, NumberStyles.Integer, CultureInfo.InvariantCulture, out concurrency))
            {
                return CommandOutput.Fail(
                    context,
                    "task.add",
                    ExitCodes.UsageError,
                    "--concurrency 必须是正整数。");
            }
        }

        if (parsed.Has("no-recycle"))
        {
            return CommandOutput.Fail(
                context,
                "task.add",
                ExitCodes.UsageError,
                "--no-recycle 已废弃：旧版该选项从未生效（删除一直进回收区）。"
                + "请改用 --recycle-a / --recycle-b recycle|permanent（permanent 需同时传 --i-accept-unrecoverable-deletes）。");
        }

        if (!TryParseDeleteMode(parsed.Value("recycle-a"), out var deleteModeA)
            || !TryParseDeleteMode(parsed.Value("recycle-b"), out var deleteModeB))
        {
            return CommandOutput.Fail(
                context,
                "task.add",
                ExitCodes.UsageError,
                "--recycle-a / --recycle-b 取值非法（可用：recycle / permanent）。");
        }

        // 周期对账（T2.6）：与 sync 同一套解析与校验 ——
        // 只给 --audit-max-runs 不给间隔同样是用法错误（退出码 2），不许静默忽略。
        if (!AuditOptions.TryParseCli(
                parsed.Value("audit-interval"),
                parsed.Value("audit-max-runs"),
                out var auditInterval,
                out var auditMaxRuns,
                out var auditError))
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.UsageError, auditError!);
        }

        var taskId = parsed.Value("task-id") ?? GenerateTaskId(name);

        // 自动同步开关（产品决策：默认开，且老任务升级后也开）。
        //
        // 三态必须分清楚：
        //   --auto-sync      → true
        //   --no-auto-sync   → false
        //   都不给           → null（落盘不写这个字段，读取时按默认开处理）
        //
        // 为什么不「都不给就写 true」：落盘写死 true 会让老任务的「从未配置」
        // 与「用户显式开启」混为一谈，以后想区分两者（比如升级提示只提醒一次）就没有依据了。
        var autoSyncFlag = false;
        bool? autoSync = null;

        if (parsed.Has("auto-sync") && parsed.Has("no-auto-sync"))
        {
            return CommandOutput.Fail(
                context,
                "task.add",
                ExitCodes.UsageError,
                "--auto-sync 与 --no-auto-sync 不能同时用。");
        }

        if (parsed.Has("auto-sync"))
        {
            autoSync = true;
            autoSyncFlag = true;
        }
        else if (parsed.Has("no-auto-sync"))
        {
            autoSync = false;
            autoSyncFlag = true;
        }

        TimeSpan? autoSyncInterval = null;

        if (parsed.Value("auto-sync-interval") is { Length: > 0 } autoSyncIntervalText)
        {
            if (!AuditOptions.TryParseDuration(autoSyncIntervalText, out var parsedAutoSyncInterval))
            {
                return CommandOutput.Fail(
                    context,
                    "task.add",
                    ExitCodes.UsageError,
                    $"无法识别的 --auto-sync-interval「{autoSyncIntervalText}」：请用 15m / 1h / 24h 这类写法。");
            }

            if (parsedAutoSyncInterval < TimeSpan.FromSeconds(1))
            {
                return CommandOutput.Fail(
                    context,
                    "task.add",
                    ExitCodes.UsageError,
                    "--auto-sync-interval 不能小于 1 秒。");
            }

            autoSyncInterval = parsedAutoSyncInterval;
        }

        // 只给间隔、不给开关也没有意义：那不是错（间隔总会被未来的开关用上），
        // 但不提醒的话用户会以为「给了间隔就等于开了自动同步」。
        var autoSyncIntervalNote = autoSyncInterval is not null && !autoSyncFlag && autoSync is null
            ? "注意：只给了 --auto-sync-interval，但没给 --auto-sync / --no-auto-sync；"
                + "自动同步默认就是开的，这个间隔已经对当前默认生效。"
            : null;

        // 凭据（T2.2）：**按侧**指定。
        //
        // 为什么必须分侧：凭据是「某个远端共享的身份」，本地卷根本没有 SMB 会话可建立。
        // 一个任务里 A/B 两侧可能一远一近、甚至都远，所以：
        //   --credential-a / --credential-b  显式指定哪一侧用哪个凭据；
        //   --credential（简写）            自动落到**唯一那个远端侧**；两端都远或都不远 → 报错让人说清楚。
        var credentialA = NormalizeCredentialTarget(parsed.Value("credential-a"));
        var credentialB = NormalizeCredentialTarget(parsed.Value("credential-b"));
        var shared = NormalizeCredentialTarget(parsed.Value("credential"));

        if (shared is not null && (credentialA is not null || credentialB is not null))
        {
            return CommandOutput.Fail(
                context,
                "task.add",
                ExitCodes.UsageError,
                "--credential 不能与 --credential-a / --credential-b 同时用：请说清楚凭据给哪一侧。");
        }

        if (shared is not null)
        {
            var rootAIsRemote = WindowsPathIdentity.IsRemote(rootA);
            var rootBIsRemote = WindowsPathIdentity.IsRemote(rootB);

            if (rootAIsRemote && rootBIsRemote)
            {
                return CommandOutput.Fail(
                    context,
                    "task.add",
                    ExitCodes.UsageError,
                    "两端都是远端共享，说不清 --credential 给哪一侧：请改用 --credential-a / --credential-b。");
            }

            if (!rootAIsRemote && !rootBIsRemote)
            {
                return CommandOutput.Fail(
                    context,
                    "task.add",
                    ExitCodes.UsageError,
                    "两端都是本地路径，没有远端共享可用凭据（凭据只对 SMB 共享有意义）。");
            }

            if (rootAIsRemote)
            {
                credentialA = shared;
            }
            else
            {
                credentialB = shared;
            }
        }

        if (credentialA is not null && !WindowsPathIdentity.IsRemote(rootA))
        {
            return CommandOutput.Fail(
                context,
                "task.add",
                ExitCodes.UsageError,
                $"--credential-a 只能用于远端共享，A 侧「{rootA}」是本地路径（本地卷没有 SMB 会话）。");
        }

        if (credentialB is not null && !WindowsPathIdentity.IsRemote(rootB))
        {
            return CommandOutput.Fail(
                context,
                "task.add",
                ExitCodes.UsageError,
                $"--credential-b 只能用于远端共享，B 侧「{rootB}」是本地路径（本地卷没有 SMB 会话）。");
        }

        // 回收区保留策略（逐侧）：三个值都可以不给，不给的那一项用默认值。
        // 全部不给 → 整个字段留 null（落盘也是 null），这样「未配置」与「显式配成默认值」能区分开。
        if (!TryParseRecyclePolicy(parsed, "a", out var recycleA, out var recycleError))
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.UsageError, recycleError!);
        }

        if (!TryParseRecyclePolicy(parsed, "b", out var recycleB, out var recycleErrorB))
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.UsageError, recycleErrorB!);
        }

        // 状态目录瘦身策略（待办 #32）：三个阀都可以不给，不给的那一项用默认值。
        // 全都不给 → 整个字段留 null（落盘也是 null），「未配置」与「显式配成默认值」能区分开。
        if (!TryParseStateDirectoryPolicy(parsed, out var stateDirectory, out var stateDirectoryError))
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.UsageError, stateDirectoryError!);
        }

        // 审计报告保留策略（待办 #24 ④）：两个阈值都可以不给，给一项则另一项用默认值。
        if (!TryParseAuditReportRetention(parsed, out var auditRetention, out var auditRetentionError))
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.UsageError, auditRetentionError!);
        }

        // journal 自动收敛阈值（Q2 定稿 8 MB）：不给 = 用引擎默认 8 MB；0 = 显式关闭。
        if (!TryParseJournalCompactMb(parsed, out var journalCompactMb, out var journalCompactError))
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.UsageError, journalCompactError!);
        }

        var definition = new TaskDefinition
        {
            TaskId = taskId,
            Name = name,
            RootA = Path.GetFullPath(rootA),
            RootB = Path.GetFullPath(rootB),
            Direction = direction,
            ConflictPolicy = conflictPolicy,
            StateRootA = NormalizeOptionalPath(parsed.Value("state-root-a")),
            StateRootB = NormalizeOptionalPath(parsed.Value("state-root-b")),
            DeleteModeA = deleteModeA,
            DeleteModeB = deleteModeB,
            RecycleCleanupA = recycleA,
            RecycleCleanupB = recycleB,
            StateDirectory = stateDirectory,
            JournalCompactThresholdMb = journalCompactMb,
            AuditReportRetention = auditRetention,
            AcknowledgeUnrecoverableDeletes = parsed.Has("i-accept-unrecoverable-deletes"),
            MaxTransferConcurrency = concurrency,
            AuditIntervalTicks = auditInterval?.Ticks,
            AuditIntervalText = auditInterval is { } parsedInterval
                ? AuditOptions.FormatDuration(parsedInterval)
                : null,
            AuditMaxRuns = auditMaxRuns,
            CredentialTargetA = credentialA,
            CredentialTargetB = credentialB,
            Lease = parsed.Has("lease"),
            AutoSync = autoSync,
            AutoSyncIntervalTicks = autoSyncInterval?.Ticks,
            Exclude = excludes,
        };

        var stateRoot = context.TaskStateRoot(definition.TaskId);

        try
        {
            TaskValidation.Validate(definition, stateRoot);
        }
        catch (TaskConfigurationException ex)
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.ConfigurationInvalid, ex.Message);
        }
        catch (ArgumentException ex)
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.ConfigurationInvalid, ex.Message);
        }

        try
        {
            context.Store.Add(definition);
        }
        catch (TaskStoreException ex)
        {
            return CommandOutput.Fail(context, "task.add", ExitCodes.ConfigurationInvalid, ex.Message);
        }
        catch (IOException ex)
        {
            // 数据目录不可写 / 不是目录：环境问题，不是配置写错。
            return CommandOutput.Fail(context, "task.add", ExitCodes.EndpointUnavailable, ex.Message);
        }

        var result = new JsonObject
        {
            ["taskId"] = definition.TaskId,
            ["name"] = definition.Name,
            ["rootA"] = definition.RootA,
            ["rootB"] = definition.RootB,
            ["direction"] = definition.Direction.ToString(),
            ["conflictPolicy"] = definition.ConflictPolicy.ToString(),
            ["deleteMode"] = DeleteModeJson(definition),
            ["stateRoots"] = new JsonObject
            {
                ["a"] = definition.StateRootA,
                ["b"] = definition.StateRootB,
            },
            ["maxTransferConcurrency"] = definition.MaxTransferConcurrency,
            ["stateDirectory"] = StateDirectoryPolicyJson(definition.StateDirectory),
            ["journalCompact"] = JournalCompactJson(definition.JournalCompactThresholdMb),
            ["auditReportRetention"] = AuditReportRetentionJson(definition.AuditReportRetention),
            ["auditInterval"] = definition.AuditIntervalText,
            ["auditMaxRuns"] = EffectiveAuditMaxRuns(definition),
            ["credentialA"] = definition.CredentialTargetA,
            ["credentialB"] = definition.CredentialTargetB,
            ["lease"] = definition.Lease,
            ["autoSync"] = definition.AutoSyncEffective,
            ["autoSyncInterval"] = definition.AutoSyncIntervalTicks is { } ticks
                ? AuditOptions.FormatDuration(TimeSpan.FromTicks(ticks))
                : null,
        };

        var lines = new List<string>
        {
            $"已添加任务 {definition.TaskId}（{definition.Name}）",
            $"  A: {definition.RootA}",
            $"  B: {definition.RootB}",
        };

        if (definition.CredentialTargetA is { } targetA)
        {
            lines.Add($"  A 侧凭据：{targetA}（密钥存于 Windows 凭据管理器，不进任务定义与日志）");
        }

        if (definition.CredentialTargetB is { } targetB)
        {
            lines.Add($"  B 侧凭据：{targetB}（密钥存于 Windows 凭据管理器，不进任务定义与日志）");
        }

        lines.Add(definition.AuditIntervalText is { } configuredInterval
            ? $"  周期对账：每 {configuredInterval} 一次 / 最多 {EffectiveAuditMaxRuns(definition)} 轮一次"
            : "  周期对账：未启用（可用 --audit-interval 开启）");

        // 状态目录瘦身策略（待办 #32）：写进去就说清楚，用户不用再去 status 里猜。
        var stateDirectoryEffective = definition.StateDirectory ?? new StateDirectoryPolicy();
        lines.Add(definition.StateDirectory is null
            ? "  状态目录瘦身：默认（总量上限 4096 MB / 年龄门槛 10 分钟 / 单轮 200 个文件）"
            : "  状态目录瘦身：总量上限 "
                + FormatMegabytes(stateDirectoryEffective.MaxTotalBytes)
                + " / 年龄门槛 "
                + stateDirectoryEffective.MinimumAgeMinutes.ToString(CultureInfo.InvariantCulture)
                + " 分钟 / 单轮 "
                + stateDirectoryEffective.MaxFilesPerPass.ToString(CultureInfo.InvariantCulture)
                + " 个文件");

        // 审计报告保留策略（待办 #24 ④）：同上 —— 配了就回显，没配就说默认值。
        var auditRetentionEffective = AuditReportRetentionPolicy.Effective(definition.AuditReportRetention);
        lines.Add(definition.AuditReportRetention is null
            ? "  审计报告保留：默认（30 份 / 90 天；超出即按最旧清理，删前写 journal）"
            : "  审计报告保留："
                + auditRetentionEffective.MaxReports.ToString(CultureInfo.InvariantCulture)
                + " 份 / "
                + auditRetentionEffective.MaxAgeDays.ToString(CultureInfo.InvariantCulture)
                + " 天（超出即按最旧清理，删前写 journal）");

        // 自动同步：**把默认开这件事说出来**。
        // 用户没给任何开关时它也是开的 —— 不说一声的话，
        // 「升级后磁盘自己动」会变成一个莫名其妙的惊吓。
        lines.Add(definition.AutoSyncEffective
            ? $"  自动同步：开"
                + (definition.AutoSyncIntervalTicks is { } intervalTicks
                    ? $"（无变化时每 {AuditOptions.FormatDuration(TimeSpan.FromTicks(intervalTicks))} 对账一次）"
                    : "（无变化时每 15 分钟对账一次）")
                + "；关掉用 --no-auto-sync。"
            : "  自动同步：关（可用 --auto-sync 开启）。");

        if (autoSyncIntervalNote is not null)
        {
            lines.Add($"  ⚠ {autoSyncIntervalNote}");
        }

        // 排除规则：**写入时就把它实际会匹配什么说清楚**。
        // 写法合法不等于语义符合意图 —— `node_modules` 语法没问题，却排不掉
        // `node_modules/pkg.js`（逐段精确匹配、段数必须相等）。
        // 等用户到 status 里才发现已经太晚：中间可能已经跑过几轮全量同步。
        if (definition.Exclude.Count > 0)
        {
            var set = new ExcludeRuleSet(definition.Exclude);

            lines.Add($"  排除规则（{definition.Exclude.Count} 条）：");

            foreach (var rule in set.Rules)
            {
                lines.Add($"    {rule.Pattern}");
                lines.Add($"      {rule.DescribeScope()}");
            }

            // ★ 写入那一刻就把「漏写 '/'」指出来：等用户去 status 里发现就太晚了，
            //   中间可能已经跑过几轮全量同步。
            var missingSlash = set.Rules.Where(rule => rule.LooksLikeDirectoryName).ToList();
            if (missingSlash.Count > 0)
            {
                lines.Add(
                    "    ⚠ 有 " + missingSlash.Count + " 条规则没写末尾 '/'，只匹配根目录下同名项，不会递归："
                    + string.Join("、", missingSlash.Select(rule => rule.Pattern + " → " + rule.Pattern + "/"))
                    + "。");
            }
        }

        return CommandOutput.Succeed(
            context,
            "task.add",
            result,
            diagnostics: new JsonObject { ["stateRoot"] = stateRoot },
            lines: lines);
    }

    /// <summary>
    /// 任务定义里生效的轮数上限（null = 尚未启用 / 用默认值）。
    ///
    /// 不把默认值写回定义：写回了就分不清「用户明确要 24」与「默认 24」，
    /// 以后改默认值时老任务的行为会被静默钉在旧值上。
    /// </summary>
    private static int? EffectiveAuditMaxRuns(TaskDefinition definition) =>
        definition.AuditIntervalTicks is null
            ? null
            : definition.AuditMaxRuns ?? AuditOptions.DefaultMaxRuns;

    private static int List(CliContext context, string[] tokens)
    {
        var parsed = CliOptions.Parse(tokens, ListSpec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "task.list", ExitCodes.UsageError, parsed.Error!);
        }

        IReadOnlyList<TaskDefinition> tasks;
        try
        {
            tasks = context.Store.Load();
        }
        catch (TaskStoreException ex)
        {
            return CommandOutput.Fail(context, "task.list", ExitCodes.ConfigurationInvalid, ex.Message);
        }
        catch (IOException ex)
        {
            return CommandOutput.Fail(context, "task.list", ExitCodes.EndpointUnavailable, ex.Message);
        }

        var array = new JsonArray();
        foreach (var task in tasks.OrderBy(task => task.TaskId, StringComparer.Ordinal))
        {
            array.AddNode(new JsonObject
            {
                ["taskId"] = task.TaskId,
                ["name"] = task.Name,
                ["rootA"] = task.RootA,
                ["rootB"] = task.RootB,
                ["direction"] = task.Direction.ToString(),
                ["conflictPolicy"] = task.ConflictPolicy.ToString(),
                ["deleteMode"] = new JsonObject
                {
                    ["a"] = task.DeleteModeA.ToString(),
                    ["b"] = task.DeleteModeB.ToString(),
                },
                ["maxTransferConcurrency"] = task.MaxTransferConcurrency,

                // 回收区保留策略（逐侧）：null = 未配置（用默认 2 GB / 120 天 / 1000 条）。
                ["recycleCleanup"] = new JsonObject
                {
                    ["a"] = RecyclePolicyJson(task.RecycleCleanupA),
                    ["b"] = RecyclePolicyJson(task.RecycleCleanupB),
                },

                // 状态目录瘦身策略（待办 #32）：null = 未配置（用默认 4 GB / 10 分钟 / 200 个文件）。
                ["stateDirectory"] = StateDirectoryPolicyJson(task.StateDirectory),
                // journal 自动收敛阈值（Q2 定稿）：null = 未配置（用默认 8 MB）；0 = 显式关闭。
                ["journalCompact"] = JournalCompactJson(task.JournalCompactThresholdMb),
                // 审计报告保留策略（待办 #24 ④）：null = 未配置（用默认 30 份 / 90 天）。
                ["auditReportRetention"] = AuditReportRetentionJson(task.AuditReportRetention),
                ["auditInterval"] = task.AuditIntervalText,
                ["auditMaxRuns"] = EffectiveAuditMaxRuns(task),
                ["credentialA"] = task.CredentialTargetA,
                ["credentialB"] = task.CredentialTargetB,
                ["lease"] = task.Lease,
                ["autoSync"] = task.AutoSyncEffective,
                ["autoSyncInterval"] = task.AutoSyncIntervalTicks is { } listTicks
                    ? AuditOptions.FormatDuration(TimeSpan.FromTicks(listTicks))
                    : null,

                // 排除规则（T4.5）：如实列出（用户要能看见「哪些路径被排除了」）。
                ["exclude"] = JsonEnvelope.ToArray(task.Exclude),
            });
        }

        var result = new JsonObject { ["tasks"] = array };

        var lines = new List<string>();
        if (tasks.Count == 0)
        {
            lines.Add("（还没有任务）");
        }
        else
        {
            foreach (var task in tasks.OrderBy(task => task.TaskId, StringComparer.Ordinal))
            {
                var exclude = task.Exclude.Count == 0
                    ? string.Empty
                    : "  排除：" + string.Join(", ", task.Exclude);

                lines.Add($"{task.TaskId}\t{task.Name}\t{task.Direction}\t{task.ConflictPolicy}\t{task.RootA}\t{task.RootB}{exclude}");
            }
        }

        return CommandOutput.Succeed(context, "task.list", result, lines: lines);
    }

    private static int Remove(CliContext context, string[] tokens)
    {
        var parsed = CliOptions.Parse(tokens, RemoveSpec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "task.remove", ExitCodes.UsageError, parsed.Error!);
        }

        var taskId = parsed.Value("task-id");
        if (taskId is null)
        {
            return CommandOutput.Fail(context, "task.remove", ExitCodes.UsageError, "必填选项缺失：--task-id。");
        }

        bool removed;
        try
        {
            removed = context.Store.Remove(taskId);
        }
        catch (TaskStoreException ex)
        {
            return CommandOutput.Fail(context, "task.remove", ExitCodes.ConfigurationInvalid, ex.Message);
        }
        catch (IOException ex)
        {
            return CommandOutput.Fail(context, "task.remove", ExitCodes.EndpointUnavailable, ex.Message);
        }

        if (!removed)
        {
            return CommandOutput.Fail(
                context,
                "task.remove",
                ExitCodes.ConfigurationInvalid,
                $"任务不存在：{taskId}");
        }

        var result = new JsonObject { ["taskId"] = taskId, ["removed"] = true };

        return CommandOutput.Succeed(
            context,
            "task.remove",
            result,
            lines: [$"已删除任务 {taskId}"]);
    }

    private static bool TryParseDirection(string? text, out SyncDirection direction)
    {
        direction = SyncDirection.TwoWay;

        if (text is null)
        {
            return true;
        }

        switch (text)
        {
            case "two-way":
                direction = SyncDirection.TwoWay;
                return true;
            case "one-way-to-b":
                direction = SyncDirection.OneWayToB;
                return true;
            case "one-way-to-a":
                direction = SyncDirection.OneWayToA;
                return true;
            default:
                return false;
        }
    }

    private static bool TryParseConflictPolicy(string? text, out ConflictPolicy policy)
    {
        policy = ConflictPolicy.KeepBoth;

        if (text is null)
        {
            return true;
        }

        switch (text)
        {
            case "keep-both":
                policy = ConflictPolicy.KeepBoth;
                return true;
            case "prefer-newer":
                policy = ConflictPolicy.PreferNewer;
                return true;
            case "prefer-older":
                policy = ConflictPolicy.PreferOlder;
                return true;
            case "manual":
                policy = ConflictPolicy.Manual;
                return true;
            default:
                return false;
        }
    }

    /// <summary>
    /// 生成任务 id：名字的可读前缀 + 随机后缀。
    ///
    /// 为什么不直接用名字：任务 id 必须唯一，重名时加后缀比报错更省事，
    /// 但仍要保证不同任务不会撞 id（后缀就是干这个的）。
    /// </summary>
    /// <summary>可选的绝对路径：未给出返回 null，给出则规范化成完整路径。</summary>
    private static string? NormalizeOptionalPath(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : Path.GetFullPath(path);

    /// <summary>
    /// 归一 <c>--credential</c> 的取值：远端共享路径 → 凭据目标名；完整目标名原样保留。
    ///
    /// 任务定义里**只存目标名**（<c>FileSync:\\server\share</c>）——
    /// 密钥存在 Windows 凭据管理器里，永远不进配置文件、不进日志。
    /// </summary>
    private static string? NormalizeCredentialTarget(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();

        return trimmed.StartsWith(WindowsCredentialStore.TargetPrefix, StringComparison.Ordinal)
            ? trimmed
            : WindowsCredentialStore.TargetForEndpoint(trimmed);
    }

    /// <summary>
    /// 某一侧的回收区策略 → JSON。
    ///
    /// null（未配置）时回填**生效值**（默认 2 GB / 120 天 / 1000 条），
    /// 但用 <c>configured: false</c> 标出来 —— 用户要能看出「这是默认值，不是我配的」。
    /// </summary>
    private static JsonNode? RecyclePolicyJson(RecycleCleanupPolicy? policy)
    {
        var effective = policy ?? new RecycleCleanupPolicy();

        return new JsonObject
        {
            ["configured"] = policy is not null,
            ["maxBytes"] = effective.MaxBytes,
            ["retentionDays"] = effective.RetentionDays,
            ["maxEntriesPerRun"] = effective.MaxEntriesPerRun,
        };
    }

    /// <summary>
    /// 字节 → 「MB」文本（向上取整，不让已配的上限因为显示而变小）。
    /// </summary>
    private static string FormatMegabytes(long bytes)
    {
        const long oneMb = 1024 * 1024;

        if (bytes <= 0)
        {
            return "不限";
        }

        return ((bytes + oneMb - 1) / oneMb).ToString(CultureInfo.InvariantCulture) + " MB";
    }

    /// <summary>
    /// 任务状态目录瘦身策略 → JSON（待办 #32）。
    ///
    /// null（未配置）时回填**生效值**（默认 4 GB / 10 分钟 / 200 个文件），
    /// 但用 <c>configured: false</c> 标出来 —— 用户要能看出「这是默认值，不是我配的」。
    /// </summary>
    private static JsonObject StateDirectoryPolicyJson(StateDirectoryPolicy? policy)
    {
        var effective = policy ?? new StateDirectoryPolicy();

        return new JsonObject
        {
            ["configured"] = policy is not null,
            ["maxTotalBytes"] = effective.MaxTotalBytes,
            ["minimumAgeMinutes"] = effective.MinimumAgeMinutes,
            ["maxFilesPerPass"] = effective.MaxFilesPerPass,
        };
    }

    /// <summary>
    /// 解析任务状态目录瘦身策略（<c>--state-dir-max-mb</c> /
    /// <c>--state-dir-min-age-minutes</c> / <c>--state-dir-max-files</c>）。
    ///
    /// 三项都没给 → 输出 null（表示「未配置」，用默认值）；
    /// 给了任意一项 → 其余用默认值补齐。
    /// 字节上限在 CLI 上用 **MB 整数**（UI 同）：用户看的是 MB，落盘的是字节；0 表示不限。
    /// </summary>
    private static bool TryParseStateDirectoryPolicy(
        CliParseResult parsed,
        out StateDirectoryPolicy? policy,
        out string? error)
    {
        var defaults = new StateDirectoryPolicy();
        policy = null;
        error = null;

        var maxMbText = parsed.Value("state-dir-max-mb");
        var ageText = parsed.Value("state-dir-min-age-minutes");
        var filesText = parsed.Value("state-dir-max-files");

        if (maxMbText is null && ageText is null && filesText is null)
        {
            return true;
        }

        var maxBytes = defaults.MaxTotalBytes;
        var age = defaults.MinimumAgeMinutes;
        var files = defaults.MaxFilesPerPass;

        if (maxMbText is not null)
        {
            if (!long.TryParse(maxMbText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb) || mb < 0)
            {
                error = $"--state-dir-max-mb 必须是 ≥ 0 的整数（单位 MB；0 表示不限）。当前值：「{maxMbText}」。";
                return false;
            }

            if (mb > long.MaxValue / (1024 * 1024))
            {
                error = $"--state-dir-max-mb 太大（{mb} MB）—— 换算成字节会溢出。";
                return false;
            }

            maxBytes = mb * 1024 * 1024;
        }

        if (ageText is not null)
        {
            if (!int.TryParse(ageText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAge) || parsedAge < 0)
            {
                error = $"--state-dir-min-age-minutes 必须是 ≥ 0 的整数（0 表示不按年龄跳过）。当前值：「{ageText}」。";
                return false;
            }

            age = parsedAge;
        }

        if (filesText is not null)
        {
            if (!int.TryParse(filesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedFiles) || parsedFiles < 1)
            {
                error = $"--state-dir-max-files 必须是 ≥ 1 的整数（0 会让状态目录永远不瘦身，不接受）。当前值：「{filesText}」。";
                return false;
            }

            files = parsedFiles;
        }

        policy = new StateDirectoryPolicy
        {
            MaxTotalBytes = maxBytes,
            MinimumAgeMinutes = age,
            MaxFilesPerPass = files,
        };

        return true;
    }

    /// <summary>
    /// journal 自动收敛阈值 → JSON（Q2 定稿）：null（未配置）时回填**生效值**（引擎默认 8 MB），
    /// 用 <c>configured: false</c> 标出「这是默认值，不是我配的」。0 = 显式关闭，如实显示。
    /// </summary>
    private static JsonObject JournalCompactJson(long? thresholdMb) => new()
    {
        ["configured"] = thresholdMb is not null,
        ["thresholdMb"] = thresholdMb ?? 8,
    };

    /// <summary>
    /// 解析 journal 自动收敛阈值（<c>--journal-compact-mb</c>，Q2 定稿，WORKLOG §151.9）。
    ///
    /// 不给 → null（未配置，用引擎默认 8 MB）；0 = 显式关闭自动收敛；
    /// 上限按字节换算溢出防御。负数不接受（语义是「阈值」，不是「方向」）。
    /// </summary>
    private static bool TryParseJournalCompactMb(CliParseResult parsed, out long? thresholdMb, out string? error)
    {
        thresholdMb = null;
        error = null;

        var text = parsed.Value("journal-compact-mb");
        if (text is null)
        {
            return true;
        }

        if (!long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb) || mb < 0)
        {
            error = $"--journal-compact-mb 必须是 ≥ 0 的整数（单位 MB；0 表示关闭自动收敛；不给 = 默认 8 MB）。当前值：「{text}」。";
            return false;
        }

        if (mb > long.MaxValue / (1024 * 1024))
        {
            error = $"--journal-compact-mb 太大（{mb} MB）—— 换算成字节会溢出。";
            return false;
        }

        thresholdMb = mb;
        return true;
    }

    /// <summary>
    /// 审计报告保留策略 → JSON（待办 #24 ④）。
    ///
    /// 与 <see cref="StateDirectoryPolicyJson"/> 同一套契约：null（未配置）时回填**生效值**，
    /// 用 <c>configured: false</c> 标出「这是默认值，不是我配的」。
    /// </summary>
    private static JsonObject AuditReportRetentionJson(AuditReportRetentionPolicy? policy)
    {
        var effective = AuditReportRetentionPolicy.Effective(policy);

        return new JsonObject
        {
            ["configured"] = policy is not null,
            ["maxReports"] = effective.MaxReports,
            ["maxAgeDays"] = effective.MaxAgeDays,
        };
    }

    /// <summary>
    /// 解析审计报告保留策略（<c>--audit-retention-max-reports</c> / <c>--audit-retention-max-age-days</c>）。
    ///
    /// 两项都没给 → 输出 null（表示「未配置」，用默认值 30 份 / 90 天）；
    /// 给了任意一项 → 另一项用默认值补齐。两项都必须 ≥ 1：
    /// 0 份 = 一份都不留、0 天 = 刚写的也算过期，那等于把「保留」变成「全删」，不接受。
    /// </summary>
    private static bool TryParseAuditReportRetention(
        CliParseResult parsed,
        out AuditReportRetentionPolicy? policy,
        out string? error)
    {
        var defaults = new AuditReportRetentionPolicy();
        policy = null;
        error = null;

        var maxReportsText = parsed.Value("audit-retention-max-reports");
        var maxAgeDaysText = parsed.Value("audit-retention-max-age-days");

        if (maxReportsText is null && maxAgeDaysText is null)
        {
            return true;
        }

        var maxReports = defaults.MaxReports;
        var maxAgeDays = defaults.MaxAgeDays;

        if (maxReportsText is not null)
        {
            if (!int.TryParse(maxReportsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedReports)
                || parsedReports < 1)
            {
                error = $"--audit-retention-max-reports 必须是 ≥ 1 的整数（0 会把刚写的报告也删掉）。当前值：「{maxReportsText}」。";
                return false;
            }

            maxReports = parsedReports;
        }

        if (maxAgeDaysText is not null)
        {
            if (!int.TryParse(maxAgeDaysText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDays)
                || parsedDays < 1)
            {
                error = $"--audit-retention-max-age-days 必须是 ≥ 1 的整数（0 会把刚写的报告也当成过期）。当前值：「{maxAgeDaysText}」。";
                return false;
            }

            maxAgeDays = parsedDays;
        }

        policy = new AuditReportRetentionPolicy
        {
            MaxReports = maxReports,
            MaxAgeDays = maxAgeDays,
        };

        return true;
    }

    private static JsonObject DeleteModeJson(TaskDefinition definition) => new()
    {
        ["a"] = definition.DeleteModeA.ToString(),
        ["b"] = definition.DeleteModeB.ToString(),
    };

    /// <summary>解析 --recycle-a / --recycle-b 的取值；未给出时默认 recycle。</summary>
    private static bool TryParseDeleteMode(string? text, out DeleteMode mode)
    {
        if (string.IsNullOrEmpty(text))
        {
            mode = DeleteMode.Recycle;
            return true;
        }

        if (text.Equals("recycle", StringComparison.OrdinalIgnoreCase))
        {
            mode = DeleteMode.Recycle;
            return true;
        }

        if (text.Equals("permanent", StringComparison.OrdinalIgnoreCase))
        {
            mode = DeleteMode.Permanent;
            return true;
        }

        mode = DeleteMode.Recycle;
        return false;
    }

    /// <summary>
    /// 解析某一侧的回收区保留策略（<c>--recycle-max-mb-*</c> / <c>--recycle-days-*</c> / <c>--recycle-max-entries-*</c>）。
    ///
    /// 三项都没给 → 输出 null（表示「未配置」，用默认值）；
    /// 给了任意一项 → 其余用默认值补齐。
    ///
    /// 字节上限在 CLI 上用 **MB 整数**（UI 同）：用户看的是 MB，
    /// 落盘的是字节；0 表示不限。
    /// </summary>
    private static bool TryParseRecyclePolicy(
        CliParseResult parsed,
        string side,
        out RecycleCleanupPolicy? policy,
        out string? error)
    {
        var defaults = new RecycleCleanupPolicy();
        policy = null;
        error = null;

        var maxMbText = parsed.Value($"recycle-max-mb-{side}");
        var daysText = parsed.Value($"recycle-days-{side}");
        var entriesText = parsed.Value($"recycle-max-entries-{side}");

        if (maxMbText is null && daysText is null && entriesText is null)
        {
            return true;
        }

        long maxBytes = defaults.MaxBytes;
        var days = defaults.RetentionDays;
        var entries = defaults.MaxEntriesPerRun;

        if (maxMbText is not null)
        {
            if (!long.TryParse(maxMbText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mb) || mb < 0)
            {
                error = $"--recycle-max-mb-{side} 必须是 ≥ 0 的整数（单位 MB；0 表示不限）。当前值：「{maxMbText}」。";
                return false;
            }

            if (mb > long.MaxValue / (1024 * 1024))
            {
                error = $"--recycle-max-mb-{side} 太大（{mb} MB）—— 换算成字节会溢出。";
                return false;
            }

            maxBytes = mb * 1024 * 1024;
        }

        if (daysText is not null)
        {
            if (!int.TryParse(daysText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedDays) || parsedDays < 0)
            {
                error = $"--recycle-days-{side} 必须是 ≥ 0 的整数（0 表示不按时间清理）。当前值：「{daysText}」。";
                return false;
            }

            days = parsedDays;
        }

        if (entriesText is not null)
        {
            if (!int.TryParse(entriesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedEntries) || parsedEntries < 1)
            {
                error = $"--recycle-max-entries-{side} 必须是 ≥ 1 的整数（单轮最多清几条）。当前值：「{entriesText}」。";
                return false;
            }

            entries = parsedEntries;
        }

        policy = new RecycleCleanupPolicy
        {
            Enabled = defaults.Enabled,
            MaxBytes = maxBytes,
            RetentionDays = days,
            MaxEntriesPerRun = entries,
        };

        return true;
    }

    internal static string GenerateTaskId(string name)
    {
        var slug = new string(name
            .Trim()
            .Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : '-')
            .ToArray())
            .Trim('-');

        while (slug.Contains("--", StringComparison.Ordinal))
        {
            slug = slug.Replace("--", "-", StringComparison.Ordinal);
        }

        if (slug.Length == 0)
        {
            slug = "task";
        }

        if (slug.Length > 32)
        {
            slug = slug[..32];
        }

        return $"{slug}-{Guid.NewGuid().ToString("N")[..8]}";
    }
}
