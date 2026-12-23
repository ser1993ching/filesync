using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FileSync.Abstractions.State;
using FileSync.Engine.Sync;
using FileSync.Storage;

namespace FileSync.Host;

/// <summary>
/// 「一份旧报告被清理」的审计载荷（<see cref="StateRecordType.AuditReportPurged"/>）。
///
/// 原来是匿名对象 + 默认选项（反射式序列化）；改成具名记录 + 源生成上下文，
/// 字段名与顺序保持原样（小编：PascalCase 原名，不缩进）。
/// </summary>
internal sealed record AuditReportPurgedPayload
{
    public required string FileName { get; init; }

    public required string Reason { get; init; }

    public required DateTimeOffset ReportTimeUtc { get; init; }

    public required long Length { get; init; }

    public required DateTimeOffset PurgedAtUtc { get; init; }
}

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
///
/// **保留策略**（Card K）：<c>reports/</c> 不能只进不出 —— 一份日报口径的目录会无限增长，
/// 而「删审计证据」这件事本身必须留痕。见 <see cref="Purge"/>。
/// </summary>
public static partial class AuditReportWriter
{
    /// <summary>报告目录名（在任务数据目录下）。</summary>
    public const string ReportsDirectoryName = "reports";

    /// <summary>默认保留份数（含本轮刚写的那份）。超出即按「最旧优先」清理。</summary>
    /// <remarks>
    /// 真实的默认值住在 <see cref="FileSync.Abstractions.State.AuditReportRetentionPolicy"/>（待办 #24 ④）：
    /// 它同时是用户配置与运行时策略，两个阈值只能有**一个**权威默认值。
    /// 这里保留同名字段只为不破坏既有调用方（测试直接构造 <see cref="RetentionOptions"/>）。
    /// </remarks>
    public const int DefaultMaxReports = AuditReportRetentionPolicy.DefaultMaxReports;

    /// <summary>默认保留天数。**还没到期**的报告才留；到期即清。两层阈值任一满足就清。</summary>
    public const int DefaultMaxAgeDays = AuditReportRetentionPolicy.DefaultMaxAgeDays;

    /// <summary>清理理由：超出份数上限。</summary>
    public const string ReasonCount = "count";

    /// <summary>清理理由：超出保留天数。</summary>
    public const string ReasonAge = "age";

    /// <summary>
    /// 本策略认得的报告文件名：<c>audit-&lt;yyyyMMddHHmmss&gt;Z[-N].md</c>。
    ///
    /// **只删对得上的**：名字对不上的是别人的文件（用户手工放进来的说明、别的工具的报告），
    /// 既不是本策略产出的证据，也就没有任何理由替用户删除；名字对得上但时间解析不出来，
    /// 同样不动 —— 「猜一个时间」然后删掉一份自己看不懂的文件，是比不清理更坏的结果。
    /// </summary>
    [GeneratedRegex(@"^audit-(?<stamp>[0-9]{14})Z(?:-(?<suffix>[0-9]{1,4}))?\.md$", RegexOptions.CultureInvariant)]
    private static partial Regex ReportNamePattern();

    /// <summary>保留策略参数。两个阈值**任一**满足即清理（不是「同时满足」，那等于永不清理）。</summary>
    public sealed record RetentionOptions
    {
        /// <summary>保留份数（含本轮刚写的）。</summary>
        public int MaxReports { get; init; } = DefaultMaxReports;

        /// <summary>保留天数。</summary>
        public int MaxAgeDays { get; init; } = DefaultMaxAgeDays;

        /// <summary>判断「多久以前」的当前时刻（可注入，便于用例不靠等 90 天）。</summary>
        public DateTimeOffset NowUtc { get; init; } = DateTimeOffset.UtcNow;

        /// <summary>
        /// 从任务配置（<see cref="AuditReportRetentionPolicy"/>）构造运行时选项。
        ///
        /// 唯一的换算点：CLI / UI 写的是 policy，清理器吃的是 options，
        /// 两边不许各写一遍映射（那样 UI 显示 30 份、清理器按别的数删，谁也发现不了）。
        /// </summary>
        public static RetentionOptions FromPolicy(AuditReportRetentionPolicy? configured, DateTimeOffset? nowUtc = null)
        {
            var policy = AuditReportRetentionPolicy.Effective(configured);

            return new RetentionOptions
            {
                MaxReports = policy.MaxReports,
                MaxAgeDays = policy.MaxAgeDays,
                NowUtc = nowUtc ?? DateTimeOffset.UtcNow,
            };
        }
    }

    /// <summary>一份被清理的报告（= 审计记录里的载荷）。</summary>
    public sealed record PurgedReport
    {
        /// <summary>被删的文件名（不含目录 —— 记录是给人看的，全路径里没有额外信息）。</summary>
        public required string FileName { get; init; }

        /// <summary>从文件名解析出的报告时间（UTC）。</summary>
        public required DateTimeOffset ReportTimeUtc { get; init; }

        /// <summary>清理理由：<c>count</c>（超出份数）或 <c>age</c>（超出天数）。</summary>
        public required string Reason { get; init; }

        /// <summary>删除时的文件长度（字节）。删掉之后只剩这个数能说明它有多大。</summary>
        public required long Length { get; init; }
    }

    /// <summary>
    /// 一次清理的结果。
    ///
    /// 三个字段刻意分开：**「该删几个」「审计记录写没写成功」「文件实际删掉几个」不是一回事**。
    /// 审计记录写不出去时**不删**（删完就没证据了），那是被跳过的候选，不是删除失败。
    /// </summary>
    public sealed record PurgeResult
    {
        /// <summary>按阈值判出来该清理的报告（最旧优先，已按理由归类）。</summary>
        public IReadOnlyList<PurgedReport> Candidates { get; init; } = [];

        /// <summary>审计记录已落、文件已真的删除干净的份数。</summary>
        public int Deleted { get; init; }

        /// <summary>目录里认不出来（名字对不上 / 时间解析不出）因而**没动**的文件数。</summary>
        public int Unrecognized { get; init; }

        /// <summary>审计记录写入失败等原因导致**没有删**的候选数（宁可留着证据，也不无记录地删）。</summary>
        public int SkippedWithoutAudit { get; init; }

        /// <summary>审计记录已落、但文件删除失败的数量（下一轮会再试）。</summary>
        public int DeleteFailed { get; init; }

        /// <summary>失败原因（给输出用；为空表示没出问题）。</summary>
        public string? Failure { get; init; }

        /// <summary>有没有需要向用户明说的降级（失败或「有候选但没删」）。</summary>
        public bool Degraded => Failure is not null || SkippedWithoutAudit > 0 || DeleteFailed > 0;
    }

    /// <summary>
    /// 清理 <paramref name="directory"/> 下的旧报告：**先落审计记录，再删文件**。
    ///
    /// 纪律与永久删除同一条：删完就没证据了，所以记录必须在删除**之前**落进 journal
    /// （<see cref="StateRecordType.AuditReportPurged"/>，压缩时也在 <c>NeverDrop</c> 里）。
    /// 记录写不出去 → 对应的文件**不删**（宁可目录继续长，也不做无记录的删除）。
    ///
    /// 清理是旁路证据的维护，**失败不允许让同步失败**：所有异常都收敛成
    /// <see cref="PurgeResult.Failure"/>，由调用方在输出里明说降级。
    /// </summary>
    /// <param name="directory">报告目录（<c>&lt;stateRoot&gt;/reports</c>）。</param>
    /// <param name="stateStore">落审计记录的 journal（真实调用方给 <c>TaskWorkspace.Journal</c>）。</param>
    /// <param name="taskId">任务 id（记录里的 TaskId 字段）。</param>
    /// <param name="options">阈值与当前时刻。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task<PurgeResult> PurgeAsync(
        string directory,
        IStateStore? stateStore,
        string taskId,
        RetentionOptions options,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(options);

        var candidates = new List<PurgedReport>();
        var unrecognized = 0;

        try
        {
            candidates.AddRange(SelectExpired(directory, options, out unrecognized));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 列目录都列不动：什么都不删（找不到的东西不能假装删过）。
            return new PurgeResult { Failure = $"无法列出报告目录：{ex.Message}" };
        }

        if (candidates.Count == 0)
        {
            // 阈值没到：一份不删，也不写记录（否则每轮审计都在 journal 里留一条空清理）。
            return new PurgeResult { Unrecognized = unrecognized };
        }

        if (stateStore is null)
        {
            return new PurgeResult
            {
                Candidates = candidates,
                Unrecognized = unrecognized,
                SkippedWithoutAudit = candidates.Count,
                Failure = "没有可用的 journal，无法先落审计记录，本轮不清理旧报告。",
            };
        }

        // ---- 第一阶段：把全部审计记录先落盘（**一条删之前**） ----
        //
        // 为什么整批先写而不是「一份记录 + 一份删除」交替：交替时若第 2 份的记录写失败，
        // 第 1 份已经删了 —— 结果同样是「删了有记录」，没错，但调用方拿到的是一次中间态，
        // 而且「本轮删了几份」会变成「看 journal 写到哪里」。整批先写只有两种结局：
        //   全部记录落盘 → 进入删除阶段；任一记录写失败 → 一份都不删，候选留着下一轮。
        var audited = new List<PurgedReport>(candidates.Count);

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();

            // 删之前再确认一次名字仍然对得上（枚举与删除之间目录可能被别人动过）。
            if (!ReportNamePattern().IsMatch(candidate.FileName))
            {
                unrecognized++;
                continue;
            }

            var payload = JsonSerializer.SerializeToUtf8Bytes(
                new AuditReportPurgedPayload
                {
                    FileName = candidate.FileName,
                    Reason = candidate.Reason,
                    ReportTimeUtc = candidate.ReportTimeUtc,
                    Length = candidate.Length,
                    PurgedAtUtc = options.NowUtc,
                },
                HostAuditJsonContext.Default.AuditReportPurgedPayload);

            try
            {
                await stateStore.AppendAsync(
                    StateRecordType.AuditReportPurged,
                    taskId,
                    payload,
                    ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 记录写不进去 → 这一批**一份都不删**（无记录的删除等于偷偷丢掉审计证据）。
                // 报什么都行，就是不能报「删了」。
                return new PurgeResult
                {
                    Candidates = candidates,
                    Unrecognized = unrecognized,
                    SkippedWithoutAudit = candidates.Count,
                    Failure = $"审计记录写入失败，本轮不清理任何旧报告：{ex.Message}",
                };
            }

            audited.Add(candidate);
        }

        if (audited.Count == 0)
        {
            return new PurgeResult { Candidates = candidates, Unrecognized = unrecognized };
        }

        // ---- 第二阶段：删（此时每一条都有对应记录在 journal 里） ----
        var deleted = 0;
        var deleteFailed = 0;
        string? deleteFailure = null;

        foreach (var candidate in audited)
        {
            try
            {
                File.Delete(Path.Combine(directory, candidate.FileName));
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 记录已落、文件没删掉：方向是安全的（journal 说删了，文件还在），
                // 下一轮会重新判成候选。**绝不为对上记录而重试到同步失败**。
                deleteFailed++;
                deleteFailure ??= $"{candidate.FileName}：{ex.Message}";
            }
        }

        if (deleteFailed > 0)
        {
            deleteFailure = $"审计记录已落，但 {deleteFailed} 份旧报告删除失败（下一轮再试）：{deleteFailure}";
        }

        return new PurgeResult
        {
            Candidates = candidates,
            Deleted = deleted,
            Unrecognized = unrecognized,
            DeleteFailed = deleteFailed,
            Failure = deleteFailure,
        };
    }

    /// <summary>
    /// 按双阈值挑出该清理的报告（纯函数，不删任何东西）。
    ///
    /// 规则：
    /// <list type="number">
    /// <item><c>age</c>：报告时间早于 <c>NowUtc − MaxAgeDays</c> 的一律清；</item>
    /// <item><c>count</c>：余下的按时间**从新到旧**排序，第 <c>MaxReports</c> 份之后的清（最旧优先）；</item>
    /// <item>名字对不上或时间解析不出来的文件不参与，计入 <paramref name="unrecognized"/>，**不动**。</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<PurgedReport> SelectExpired(
        string directory,
        RetentionOptions options,
        out int unrecognized)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        ArgumentNullException.ThrowIfNull(options);

        unrecognized = 0;
        var purged = new List<PurgedReport>();

        if (!Directory.Exists(directory))
        {
            return purged;
        }

        var recognized = new List<(string FileName, DateTimeOffset Time, long Length)>();

        foreach (var path in Directory.EnumerateFiles(directory))
        {
            var fileName = Path.GetFileName(path);
            if (!TryParseReportName(fileName, out var time))
            {
                unrecognized++;
                continue;
            }

            long length;
            try
            {
                length = new FileInfo(path).Length;
            }
            catch (IOException)
            {
                length = 0;
            }

            recognized.Add((fileName, time, length));
        }

        // 新 → 旧。同一时间戳的不同后缀（-2、-3）按文件名再排一次，结果才是确定的。
        recognized.Sort((left, right) => left.Time != right.Time
            ? right.Time.CompareTo(left.Time)
            : string.CompareOrdinal(right.FileName, left.FileName));

        // 天数 ≤ 0 视为「只要没过阈值就不因时间清理」（负数没有意义，这里吸取成 0 而不是抛 ——
        // 清理是旁路维护，不能因为一个可笑的阈值让整轮同步失败）。
        var cutoff = options.MaxAgeDays > 0
            ? options.NowUtc.AddDays(-options.MaxAgeDays)
            : DateTimeOffset.MinValue;

        for (var index = 0; index < recognized.Count; index++)
        {
            var entry = recognized[index];

            if (entry.Time < cutoff)
            {
                purged.Add(new PurgedReport
                {
                    FileName = entry.FileName,
                    ReportTimeUtc = entry.Time,
                    Reason = ReasonAge,
                    Length = entry.Length,
                });
                continue;
            }

            if (index >= options.MaxReports)
            {
                purged.Add(new PurgedReport
                {
                    FileName = entry.FileName,
                    ReportTimeUtc = entry.Time,
                    Reason = ReasonCount,
                    Length = entry.Length,
                });
            }
        }

        return purged;
    }

    /// <summary>文件名是不是本策略产出的报告；是则解出它的时间（UTC）。</summary>
    public static bool TryParseReportName(string fileName, out DateTimeOffset time)
    {
        time = default;

        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        var match = ReportNamePattern().Match(fileName);
        if (!match.Success)
        {
            return false;
        }

        return DateTimeOffset.TryParseExact(
            match.Groups["stamp"].Value,
            "yyyyMMddHHmmss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out time);
    }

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
        builder.AppendLine($"| 改名就地搬移（不重传内容） | {result.Plan.MoveCount} |");
        builder.AppendLine($"| 其中整棵目录搬移 | {result.Plan.DirectoryMoveCount} |");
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

            // 放行是**单独一行**：拒绝与放行是两件事，混在一列会让报告读者以为是同一件事的两种写法。
            // 只在真的放行时出现，免得每份报告都多一条「没有删熔断」的噪声。
            if (result.Execution.DeleteFuseConfirmed)
            {
                builder.AppendLine("| 删除熔断已放行 | 是（命令行 --i-confirm-delete-fuse） |");
            }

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
