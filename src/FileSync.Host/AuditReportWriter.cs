using System.Globalization;
using System.Text;
using FileSync.Engine.Sync;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>
/// 周期对账（T2.6）的可复核报告 —— 到期强制全量的那一轮留下的一份 Markdown。
///
/// 为什么必须留下文件而不是只打日志：审计的价值在于「事后有人能复核」。
/// 控制台输出会被滚掉、`--json` 是给脚本看的；而「三个月前那次全量到底扫到了什么、
/// 为什么删了 12 个文件」这种问题，只能靠一份落在磁盘上、能单独打开读的报告回答。
///
/// 落点：<c>&lt;stateRoot&gt;/reports/audit-&lt;yyyyMMddHHmmssZ&gt;.md</c>。
/// 文件名用 UTC 时间戳而不是递增序号：序号需要读目录才知道下一个是多少，
/// 并发或从备份恢复时容易撞号；时间戳天然有序且不会覆盖已有报告。
///
/// **绝不写入端点凭据、带口令的 URL 或原始 SMB 报文**：报告是给人看的，
/// 一旦把凭据写进一个「会被 `task` 目录备份出去」的文件，就等于换了个地方泄露。
/// 因此这里只用任务定义里的路径与引擎返回的计数，不做任何端点交互。
/// </summary>
public static class AuditReportWriter
{
    /// <summary>报告目录名（在任务数据目录下）。</summary>
    public const string ReportsDirectoryName = "reports";

    /// <summary>
    /// 写一份审计报告；返回报告路径。
    /// </summary>
    /// <param name="stateRoot">任务数据目录（<c>CliContext.TaskStateRoot</c> 给出的那份）。</param>
    /// <param name="definition">任务定义（取任务 id / 名称 / root，不取任何凭据）。</param>
    /// <param name="result">本轮同步结果。</param>
    /// <param name="startedUtc">本轮开始时间（UTC）。</param>
    /// <param name="finishedUtc">本轮结束时间（UTC）。</param>
    /// <param name="exitCode">本轮退出码。</param>
    /// <param name="auditSource">审计配置来源（<c>cli</c> / <c>task</c>）。</param>
    /// <param name="intervalText">生效的审计间隔文本。</param>
    /// <param name="maxRuns">生效的轮数上限。</param>
    /// <exception cref="IOException">报告目录不可写。</exception>
    public static string Write(
        string stateRoot,
        TaskDefinition definition,
        SyncRunResult result,
        DateTimeOffset startedUtc,
        DateTimeOffset finishedUtc,
        int exitCode,
        string auditSource,
        string intervalText,
        int maxRuns)
    {
        ArgumentException.ThrowIfNullOrEmpty(stateRoot);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(result);

        var directory = Path.Combine(stateRoot, ReportsDirectoryName);
        Directory.CreateDirectory(directory);

        var stem = $"audit-{startedUtc.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}Z";
        var path = PickAvailablePath(directory, stem);

        var text = Compose(
            definition,
            result,
            startedUtc,
            finishedUtc,
            exitCode,
            auditSource,
            intervalText,
            maxRuns);

        // 与任务清单同一原则：先写临时文件再原子替换。报告写到一半断电会留下一个
        // 「看起来存在、内容截断」的审计证据 —— 那比没有报告更坏（有人会据此下结论）。
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        AtomicFileReplace.Move(temporary, path, overwrite: false);

        return path;
    }

    /// <summary>
    /// 选一个没被占用的文件名：同一秒内跑了两轮（<c>--audit-max-runs 1</c> 时很常见）会撞名。
    ///
    /// **绝不覆盖已有报告**：那是审计证据，「后一份盖掉前一份」等于静默丢掉一次审计。
    /// 做法与 KeepBoth 冲突副本同一原则：落点被占就递增找空位（<c>-2</c>、<c>-3</c>…）。
    ///
    /// 上限 64：再往上说明单秒写了 60+ 份报告，那只可能是调用方在刷，
    /// 继续递增收只有坏处（不能无限循环，也不能静默放弃 —— 超出时抛出，由调用方告警）。
    ///
    /// 公开是因为它是纯命名策略、可以被单独穷举测试（撞名靠真实运行很难稳定复现）；
    /// 它没有任何开关、也不改变生产行为。
    /// </summary>
    /// <param name="directory">报告目录。</param>
    /// <param name="stem">不含扩展名的文件名前缀（<c>audit-yyyyMMddHHmmssZ</c>）。</param>
    public static string PickAvailablePath(string directory, string stem)
    {
        const int MaxAttempts = 64;

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var suffix = attempt == 1 ? string.Empty : $"-{attempt.ToString(CultureInfo.InvariantCulture)}";
            var candidate = Path.Combine(directory, stem + suffix + ".md");

            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new IOException(
            $"同一秒内已存在 {MaxAttempts} 份审计报告，拒绝继续递增命名：{Path.Combine(directory, stem)}*.md");
    }

    /// <summary>拼报告正文（纯函数，便于单测逐条断言内容）。</summary>
    internal static string Compose(
        TaskDefinition definition,
        SyncRunResult result,
        DateTimeOffset startedUtc,
        DateTimeOffset finishedUtc,
        int exitCode,
        string auditSource,
        string intervalText,
        int maxRuns)
    {
        var builder = new StringBuilder();

        builder.Append("# 周期对账报告 — ").AppendLine(definition.TaskId);
        builder.AppendLine();
        builder.AppendLine("本报告由「周期对账到期 → 强制全量」的那一轮自动生成，供人工复核。");
        builder.AppendLine();

        builder.AppendLine("## 基本信息");
        builder.AppendLine();
        builder.AppendLine("| 项 | 值 |");
        builder.AppendLine("|---|---|");
        builder.AppendLine($"| 任务 id | `{definition.TaskId}` |");
        builder.AppendLine($"| 任务名 | {definition.Name} |");
        builder.AppendLine($"| 开始（UTC） | {FormatUtc(startedUtc)} |");
        builder.AppendLine($"| 结束（UTC） | {FormatUtc(finishedUtc)} |");
        builder.AppendLine($"| 耗时 | {(finishedUtc - startedUtc).TotalSeconds.ToString("F1", CultureInfo.InvariantCulture)} 秒 |");
        builder.AppendLine();

        builder.AppendLine("## 本轮是否强制全量");
        builder.AppendLine();
        builder.AppendLine($"- 审计到期：**{(result.AuditDue ? "是" : "否")}**");
        builder.AppendLine($"- 因审计到期而强制全量：**{(result.AuditForced ? "是" : "否")}**");
        builder.AppendLine($"- 本轮强制全量（含补偿对账）：{(result.ForcedFullScan ? "是" : "否")}");
        builder.AppendLine($"- 审计配置来源：{DescribeSource(auditSource)}（每 {intervalText} 一次 / 最多 {maxRuns} 轮一次）");
        builder.AppendLine();

        builder.AppendLine("## 扫描到的条目（两侧）");
        builder.AppendLine();
        builder.AppendLine("| 侧 | 完整 | 条目数 | 文件数 | 目录数 | 总字节 | 失败目录数 |");
        builder.AppendLine("|---|---|---|---|---|---|---|");
        AppendScanRow(builder, "A", result.ScanA);
        AppendScanRow(builder, "B", result.ScanB);
        builder.AppendLine();

        builder.AppendLine("## 计划摘要");
        builder.AppendLine();
        builder.AppendLine("| 项 | 数量 |");
        builder.AppendLine("|---|---|");
        builder.AppendLine($"| 计划项合计 | {result.Plan.ItemCount} |");
        builder.AppendLine($"| 复制 / 更新 | {result.Plan.CopyCount} |");
        builder.AppendLine($"| 删除 | {result.Plan.DeleteCount} |");
        builder.AppendLine($"| 其中永久删除（不可恢复） | {result.Plan.PermanentDeleteCount} |");
        builder.AppendLine($"| 被安全门禁抑制的删除 | {result.Plan.SuspendedDeleteCount} |");
        builder.AppendLine($"| 跳过 / 需人工 | {result.Plan.SkippedCount} |");
        builder.AppendLine();

        if (result.Plan.AttentionPaths.Count > 0)
        {
            builder.AppendLine("需人工关注的路径（有界，可能不是全部）：");
            builder.AppendLine();

            foreach (var path in result.Plan.AttentionPaths)
            {
                builder.AppendLine($"- `{path}`");
            }

            builder.AppendLine();
        }

        builder.AppendLine("## 实际执行结果");
        builder.AppendLine();

        if (result.Execution is null)
        {
            builder.AppendLine("预览模式：本轮没有执行任何写操作（报告用于记录审计判定，不代表已同步）。");
        }
        else
        {
            builder.AppendLine("| 项 | 值 |");
            builder.AppendLine("|---|---|");
            builder.AppendLine($"| 执行项合计 | {result.Execution.TotalCount} |");
            builder.AppendLine($"| 成功 | {result.Execution.SucceededCount} |");
            builder.AppendLine($"| 失败 | {result.Execution.FailedCount} |");
            builder.AppendLine($"| 跳过 | {result.Execution.SkippedCount} |");
            builder.AppendLine($"| 基线已推进 | {(result.Execution.BaseAdvanced ? "是" : "否")} |");
            builder.AppendLine($"| 删除熔断拒绝执行 | {(result.Execution.RequiresConfirmation ? "是" : "否")} |");

            if (result.Execution.RefusalReason is { Length: > 0 } reason)
            {
                builder.AppendLine($"| 拒绝原因 | {reason} |");
            }

            builder.AppendLine();

            if (result.Execution.FailedPaths.Count > 0)
            {
                builder.AppendLine("失败路径（有界）：");
                builder.AppendLine();

                foreach (var path in result.Execution.FailedPaths)
                {
                    builder.AppendLine($"- `{path}`");
                }

                builder.AppendLine();
            }
        }

        builder.AppendLine("## 结论");
        builder.AppendLine();
        builder.AppendLine($"- 本轮允许删除：{(result.DestructiveAllowed ? "是" : "否")}");
        builder.AppendLine($"- 基线已推进：{(result.BaseAdvanced ? "是" : "否")}");
        builder.AppendLine($"- 退出类别：`{ExitCodes.CodeName(exitCode)}`（退出码 {exitCode}）");
        builder.AppendLine($"- 计划文件：`{result.PlanPath}`");

        return builder.ToString();
    }

    private static void AppendScanRow(
        StringBuilder builder,
        string side,
        FileSync.Engine.Model.ScanResult scan)
    {
        builder.AppendLine(
            $"| {side} | {(scan.IsComplete ? "是" : "否")} | {scan.ObservedEntryCount} | "
            + $"{scan.ObservedFileCount} | {scan.ObservedDirectoryCount} | {scan.ObservedTotalBytes} | "
            + $"{scan.FailedDirectoryCount} |");
    }

    private static string DescribeSource(string source) => source switch
    {
        "cli" => "命令行参数",
        "task" => "任务定义",
        _ => "不启用",
    };

    private static string FormatUtc(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "Z";
}
