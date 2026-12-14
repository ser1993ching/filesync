using System.Globalization;
using FileSync.Engine.Audit;

namespace FileSync.Host;

/// <summary>
/// 周期对账（T2.6）配置的解析与合并 —— <c>task add</c> 与 <c>sync</c> 共用同一套规则。
///
/// 为什么要单独一个文件：这张卡之前 <c>sync --audit-interval</c> 的解析只在
/// <see cref="Commands.SyncCommand"/> 里，<c>task add --audit-interval</c> 又要同一套时长语法与
/// 同一套校验（「只给轮数不给间隔」是用法错误）。复制一份解析逻辑必然会在以后分叉：
/// 一处接受 <c>7d</c>、另一处不认识，用户看到的错误取决于用哪条命令 —— 那种不一致最难排查。
///
/// 这里的取值优先级由 <see cref="Resolve"/> 统一实现：
/// **命令行显式给 &gt; 任务定义 &gt; 不启用**。
/// </summary>
public static class AuditOptions
{
    /// <summary>轮数兜底默认值（与 <see cref="AuditScheduleOptions"/> 一致）。</summary>
    public const int DefaultMaxRuns = 24;

    /// <summary>把时长写回可读文本（<c>24h</c> / <c>90m</c> / <c>7d</c>；无法整除时带小数）。</summary>
    /// <remarks>
    /// 任务定义里同时存「文本」和「Ticks」：
    /// 文本给人看（<c>task list</c> / 报告），Ticks 给程序用（不受解析歧义影响）。
    ///
    /// 选取单位的顺序是「小时 → 天 → 分钟 → 秒」，**不是**从大到小：
    /// 用户写的是 <c>24h</c>，回显成 <c>1d</c> 虽然等价，但对不上他手里的配置就是噪声 ——
    /// 「我配的 24h 去哪了」这种怀疑本身就值得避开。只有超过 1 天且整天才用 <c>d</c>。
    /// </remarks>
    public static string FormatDuration(TimeSpan duration)
    {
        if (duration.Ticks % TimeSpan.TicksPerHour == 0 && duration <= TimeSpan.FromHours(24))
        {
            return $"{duration.TotalHours.ToString("0", CultureInfo.InvariantCulture)}h";
        }

        if (duration.Ticks % TimeSpan.TicksPerDay == 0)
        {
            return $"{duration.TotalDays.ToString("0", CultureInfo.InvariantCulture)}d";
        }

        if (duration.TotalMinutes >= 1 && duration.Ticks % TimeSpan.TicksPerMinute == 0)
        {
            return $"{duration.TotalMinutes.ToString("0", CultureInfo.InvariantCulture)}m";
        }

        if (duration.Ticks % TimeSpan.TicksPerSecond == 0)
        {
            return $"{duration.TotalSeconds.ToString("0", CultureInfo.InvariantCulture)}s";
        }

        return duration.ToString("c", CultureInfo.InvariantCulture);
    }

    /// <summary>解析 <c>24h</c> / <c>90m</c> / <c>7d</c>（也接受 <c>30s</c>，主要给测试用）。</summary>
    public static bool TryParseDuration(string text, out TimeSpan duration)
    {
        duration = default;

        if (text.Length < 2)
        {
            return false;
        }

        var unit = char.ToLowerInvariant(text[^1]);
        var number = text[..^1];

        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) || value <= 0)
        {
            return false;
        }

        duration = unit switch
        {
            's' => TimeSpan.FromSeconds(value),
            'm' => TimeSpan.FromMinutes(value),
            'h' => TimeSpan.FromHours(value),
            'd' => TimeSpan.FromDays(value),
            _ => TimeSpan.Zero,
        };

        return duration > TimeSpan.Zero;
    }

    /// <summary>
    /// 解析命令行给出的 <c>--audit-interval</c> / <c>--audit-max-runs</c>。
    ///
    /// 「只给轮数不给间隔」是**用法错误**：没有周期就没有「审计」这件事，
    /// 静默忽略一个选项比报错更容易骗人。
    /// </summary>
    /// <param name="intervalText">间隔文本；null / 空白 = 没给。</param>
    /// <param name="maxRunsText">轮数文本；null / 空白 = 没给。</param>
    /// <param name="interval">解析出的间隔。</param>
    /// <param name="maxRuns">解析出的轮数上限。</param>
    /// <param name="error">失败原因（已含选项名，可直接给用户看）。</param>
    public static bool TryParseCli(
        string? intervalText,
        string? maxRunsText,
        out TimeSpan? interval,
        out int? maxRuns,
        out string? error)
    {
        interval = null;
        maxRuns = null;
        error = null;

        var hasInterval = !string.IsNullOrWhiteSpace(intervalText);
        var hasMaxRuns = !string.IsNullOrWhiteSpace(maxRunsText);

        if (!hasInterval)
        {
            if (hasMaxRuns)
            {
                error = "--audit-max-runs 必须与 --audit-interval 一起用（没有周期就没有审计）。";
                return false;
            }

            return true;
        }

        if (!TryParseDuration(intervalText!, out var parsedInterval) || parsedInterval <= TimeSpan.Zero)
        {
            error = $"--audit-interval 取值非法：「{intervalText}」（可用 24h / 90m / 7d，必须大于 0）。";
            return false;
        }

        interval = parsedInterval;

        if (hasMaxRuns)
        {
            if (!int.TryParse(maxRunsText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMaxRuns)
                || parsedMaxRuns < 1)
            {
                error = $"--audit-max-runs 必须是 ≥ 1 的整数：「{maxRunsText}」。";
                return false;
            }

            maxRuns = parsedMaxRuns;
        }

        return true;
    }

    /// <summary>
    /// 校验任务定义里的审计配置（<c>task add</c> 写入的形状之外，手改 tasks.json 能造出的形状）。
    ///
    /// 单独抽出来的理由：<c>status</c> 的契约是「端点挂了也能用」，它不能跑整体
    /// <see cref="TaskValidation.Validate"/>（那会去查 root 是否存在、卷身份）；
    /// 但审计配置是纯数字，与端点无关，两边**必须同一套判定**。
    /// </summary>
    /// <param name="definition">任务定义。</param>
    /// <param name="error">不合法时的原因；合法时为 null。</param>
    public static bool TryValidateDefinition(TaskDefinition definition, out string? error)
    {
        ArgumentNullException.ThrowIfNull(definition);
        error = null;

        if (definition.AuditIntervalTicks is { } ticks)
        {
            if (ticks <= 0)
            {
                error = $"周期对账间隔必须大于 0（当前是 {ticks} ticks / {TimeSpan.FromTicks(ticks)}）。";
                return false;
            }
        }
        else if (definition.AuditMaxRuns is not null)
        {
            // 配了轮数没有间隔 = 宣告一个永远不触发的审计。比报错危险。
            error = "任务配置了 audit-max-runs 却没有 audit-interval（没有周期就没有审计），拒绝运行。";
            return false;
        }

        if (definition.AuditMaxRuns is { } maxRuns && maxRuns < 1)
        {
            error = $"audit-max-runs 必须 ≥ 1（当前是 {maxRuns}）。";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 把「命令行 + 任务定义」合并成本轮生效的审计配置。
    ///
    /// 优先级：**命令行显式给 &gt; 任务定义 &gt; 不启用**。
    /// 两边都给了且不同**不报错**：命令行就是覆盖 —— 但 <paramref name="overridden"/> 会置真，
    /// 调用方必须在文本输出里说明「本轮按命令行覆盖」，否则用户会以为改的是任务配置。
    /// </summary>
    /// <param name="definition">任务定义（可能为空 = 没有任务配置）。</param>
    /// <param name="cliInterval">命令行间隔（null = 没给）。</param>
    /// <param name="cliMaxRuns">命令行轮数（null = 没给）。</param>
    /// <param name="schedule">生效的判定配置；null = 本轮不启用周期对账。</param>
    /// <param name="source">生效来源（<c>cli</c> / <c>task</c> / <c>none</c>，写进 JSON 与文本）。</param>
    /// <param name="overridden">命令行覆盖了任务定义里**不同**的配置。</param>
    public static void Resolve(
        TaskDefinition? definition,
        TimeSpan? cliInterval,
        int? cliMaxRuns,
        out AuditScheduleOptions? schedule,
        out string source,
        out bool overridden)
    {
        schedule = null;
        overridden = false;

        var taskInterval = definition?.AuditIntervalTicks is { } ticks ? TimeSpan.FromTicks(ticks) : (TimeSpan?)null;
        var taskMaxRuns = definition?.AuditMaxRuns;

        if (cliInterval is { } interval)
        {
            var maxRuns = cliMaxRuns
                ?? taskMaxRuns
                ?? DefaultMaxRuns;

            schedule = new AuditScheduleOptions { Interval = interval, MaxRunsBetweenAudits = maxRuns };
            source = "cli";

            // 两边都给了且不同 → 覆盖（不报错，但必须说出来）。
            overridden = taskInterval is { } configuredInterval
                         && (configuredInterval != interval || (cliMaxRuns is { } cliRuns && taskMaxRuns is { } taskRuns && cliRuns != taskRuns));

            return;
        }

        if (taskInterval is { } fromTask)
        {
            schedule = new AuditScheduleOptions
            {
                Interval = fromTask,
                MaxRunsBetweenAudits = taskMaxRuns ?? DefaultMaxRuns,
            };
            source = "task";
            return;
        }

        source = "none";
    }
}
