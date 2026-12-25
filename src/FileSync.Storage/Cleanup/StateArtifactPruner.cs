using System.Text.Json;
using FileSync.Abstractions.State;
using FileSync.Storage.Index;

namespace FileSync.Storage.Cleanup;

/// <summary>可清理的「任务状态产物」种类（**只认本工具自己生成的命名**）。</summary>
public enum StateArtifactKind
{
    /// <summary>扫描索引：<c>scans/**/scan-&lt;epoch&gt;.idx</c>。</summary>
    ScanIndex = 0,

    /// <summary>同步计划文件：<c>plans/plan-&lt;id&gt;.plan</c>（含其临时段）。</summary>
    Plan = 1,

    /// <summary>扫描外部排序的溢写段：<c>scans/spill/**/run-*.tmp</c>。</summary>
    SpillRun = 2,
}

/// <summary>
/// 任务状态目录瘦身的配置（待办 #31）。
///
/// 为什么要瘦身：扫描索引（<c>scan-&lt;epoch&gt;.idx</c>）每轮生成一份，
/// 计划文件（<c>plan-&lt;id&gt;.plan</c>）每轮也生成一份，而旧代码**只删临时文件、从不删旧产物**
/// —— 状态目录一轮轮变大，且没有任何上限（WORKLOG §107）。
/// </summary>
public sealed record StatePruneOptions
{
    /// <summary>默认总量上限：4 GB。</summary>
    public const long DefaultMaxTotalBytes = StateDirectoryPolicy.DefaultMaxTotalBytes;

    /// <summary>任务状态目录（数据根）。</summary>
    public required string DataRoot { get; init; }

    /// <summary>
    /// 状态目录总量上限（字节）。超过后按最旧清理自己生成的产物。
    /// 0 或负数 = 不做上限清理（只做常规的旧扫描索引清理）。
    /// </summary>
    public long MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;

    /// <summary>单次清理最多删多少个文件（同时限制审计记录条数，防止 journal 被撑爆）。</summary>
    public int MaxFilesPerPass { get; init; } = StateDirectoryPolicy.DefaultMaxFilesPerPass;

    /// <summary>每侧扫描索引数量上限（超出保留最新 N 份）；0 = 不限。</summary>
    public int MaxScanIndexesPerSide { get; init; } = StateDirectoryPolicy.DefaultMaxScanIndexesPerSide;

    /// <summary>计划文件（按计划 ID 计）数量上限（超出保留最新 N 个）；0 = 不限。</summary>
    public int MaxPlanFiles { get; init; } = StateDirectoryPolicy.DefaultMaxPlanFiles;

    /// <summary>
    /// 「不在使用中」的判定门槛：最后修改时间落在门槛内的文件一律**视为在用，不删**。
    ///
    /// 为什么需要它：本工具的清理是「按命名认自己的产物」，但**在用**这件事光看名字看不出来 ——
    /// 预览流程会在同步轮次结束后继续读那一轮的扫描索引（Host 侧 <c>BuildPreviewAsync</c>），
    /// 预览轮次又**不拿租约**（只读、不写），所以确实存在「清理器与预览读同一份索引」的窗口。
    /// 门槛把「刚刚写出来的东西」挡在清理之外，代价只是多留几分钟的旧产物。
    /// </summary>
    public TimeSpan MinimumAge { get; init; } = TimeSpan.FromMinutes(StateDirectoryPolicy.DefaultMinimumAgeMinutes);

    /// <summary>时钟注入（测试用；默认 UTC now）。</summary>
    public Func<DateTimeOffset>? Clock { get; init; }

    /// <summary>
    /// 由用户配置（<see cref="StateDirectoryPolicy"/>）装配运行时选项。
    ///
    /// 为什么要有这一层：配置类型住在 Abstractions（用户可见、可落盘），
    /// 运行时选项住在 Storage（引擎内部）。**映射只此一处**，
    /// 免得「UI 显示的阈值」与「引擎实际用的阈值」分叉。
    /// </summary>
    /// <param name="dataRoot">任务状态目录（数据根）。</param>
    /// <param name="policy">用户配置。</param>
    public static StatePruneOptions FromPolicy(string dataRoot, StateDirectoryPolicy policy)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        ArgumentNullException.ThrowIfNull(policy);

        return new StatePruneOptions
        {
            DataRoot = dataRoot,
            MaxTotalBytes = policy.MaxTotalBytes,
            MaxFilesPerPass = policy.MaxFilesPerPass,
            MinimumAge = TimeSpan.FromMinutes(policy.MinimumAgeMinutes),
            MaxScanIndexesPerSide = policy.MaxScanIndexesPerSide,
            MaxPlanFiles = policy.MaxPlanFiles,
        };
    }
}

/// <summary>一个被清理掉的产物（审计明细）。</summary>
public sealed record StatePruneEntry
{
    /// <summary>被删文件的绝对路径。</summary>
    public required string Path { get; init; }

    /// <summary>产物种类。</summary>
    public required StateArtifactKind Kind { get; init; }

    /// <summary>被删文件的字节数。</summary>
    public required long Bytes { get; init; }

    /// <summary>删除理由（<c>stale-index</c> / <c>over-limit</c>）。</summary>
    public required string Reason { get; init; }

    /// <summary>删除时刻（UTC）。</summary>
    public required DateTimeOffset DeletedAtUtc { get; init; }
}

/// <summary>一次瘦身的结构化结果（可观测）。</summary>
public sealed record StatePruneResult
{
    /// <summary>清理前的状态目录总字节数。</summary>
    public long TotalBytesBefore { get; init; }

    /// <summary>清理后的状态目录总字节数。</summary>
    public long TotalBytesAfter { get; init; }

    /// <summary>清理前是否已超过上限。</summary>
    public bool OverLimitBefore { get; init; }

    /// <summary>清理后是否仍然超过上限（= 可清理的产物已清空，仍超限说明还有别的东西占着）。</summary>
    public bool LimitStillExceeded { get; init; }

    /// <summary>被删文件的字节数。</summary>
    public long DeletedBytes { get; init; }

    /// <summary>被删文件数。</summary>
    public int DeletedCount => Deleted.Count;

    /// <summary>被删文件明细（有界：单次最多 <see cref="StatePruneOptions.MaxFilesPerPass"/> 条）。</summary>
    public IReadOnlyList<StatePruneEntry> Deleted { get; init; } = [];

    /// <summary>因「正在使用中」而被跳过的文件（可观测：不静默放过）。</summary>
    public IReadOnlyList<string> Skipped { get; init; } = [];

    /// <summary>删除失败的文件（占用 / 权限）。</summary>
    public IReadOnlyList<string> Failed { get; init; } = [];
}

/// <summary>
/// 任务状态目录瘦身器（待办 #31）。
///
/// 三条纪律（缺一条就会变成「删用户文件」）：
/// <list type="number">
/// <item>**只删自己生成的**：只认本工具的命名（<c>scan-&lt;32hex&gt;.idx</c> / <c>plan-&lt;32hex&gt;.plan</c> /
///       <c>run-*.tmp</c>），不认识的文件一律不碰；</item>
/// <item>**只删不在用中的**：续扫用的部分索引（有 checkpoint 指着它）受保护；
///       刚写完（<see cref="StatePruneOptions.MinimumAge"/> 内）的文件一律视为在用；</item>
/// <item>**删了要留证据**：每个被删的文件都先往 journal 落一条审计记录
///       （<see cref="StateRecordType.StateArtifactPruned"/>），与永久删除审计同一纪律。</item>
/// </list>
///
/// 清理分三步：
/// <list type="number">
/// <item>**常规**：删掉不再被使用的旧扫描索引（上一轮 / 上上轮的产物）；</item>
/// <item>**数量上限**（L6）：每侧扫描索引保留最新 N 份、计划保留最新 N 个，
///       更旧的即使还在年龄门槛内也清（总量上限对「份数堆积」太松，WORKLOG §151.6）；</item>
/// <item>**超上限**：总量超过 <see cref="StatePruneOptions.MaxTotalBytes"/> 时，
///       按最旧优先继续清理自己生成的产物（计划文件 / 溢写段 / 剩余索引）。</item>
/// </list>
/// </summary>
public static class StateArtifactPruner
{
    /// <summary>删除理由：不再被使用的旧扫描索引。</summary>
    public const string ReasonStaleIndex = "stale-index";

    /// <summary>删除理由：状态目录总量超上限，按最旧清理。</summary>
    public const string ReasonOverLimit = "over-limit";

    /// <summary>删除理由：数量上限（保留最新 N 份，更旧的清掉，即使还在年龄门槛内）。</summary>
    public const string ReasonCountCap = "count-cap";

    /// <summary>checkpoint 文件名（<c>scan.ckpt</c>）。</summary>
    private const string CheckpointFileName = "scan" + ScanCheckpoint.FileExtension;

    /// <summary>「跳过」明细最多保留多少条（可观测，不是审计）。</summary>
    private const int MaxReportedSkips = 32;

    /// <summary>
    /// 清理一次任务状态目录。
    /// </summary>
    /// <param name="options">清理配置。</param>
    /// <param name="journal">审计落点（journal）；null = 不写审计（只在本工具外单独调用时用）。</param>
    /// <param name="taskId">任务标识（写进审计记录）。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task<StatePruneResult> PruneAsync(
        StatePruneOptions options,
        IStateStore? journal,
        string taskId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.DataRoot);

        var root = Path.GetFullPath(options.DataRoot);
        if (!Directory.Exists(root))
        {
            return new StatePruneResult();
        }

        var now = options.Clock?.Invoke() ?? DateTimeOffset.UtcNow;

        // 1. 在用中的文件：被 checkpoint 指着的部分索引（续扫要用）。
        var protectedPaths = await CollectProtectedPathsAsync(root, ct).ConfigureAwait(false);

        // 2. 枚举状态目录里的所有文件：统计总量 + 挑候选。
        var candidates = new List<Candidate>();
        var skipped = new List<string>();
        long totalBytes = 0;

        // 数量上限（L6）要看**全部**自己的产物（含年龄门槛内的与 checkpoint 引用的），
        // 否则保不出「最新 N 份」：门槛内的不删但要计数。
        var classified = new List<Candidate>();

        foreach (var file in EnumerateFilesSafe(root))
        {
            ct.ThrowIfCancellationRequested();

            var info = SafeFileInfo(file);
            if (info is null)
            {
                continue;
            }

            totalBytes += info.Length;

            var kind = Classify(root, file);
            if (kind is null)
            {
                continue;
            }

            var candidate = new Candidate(
                file,
                kind.Value,
                info.Length,
                info.LastWriteTimeUtc,
                Side: kind.Value == StateArtifactKind.ScanIndex ? ScanSideOf(root, file) : string.Empty,
                PlanId: kind.Value == StateArtifactKind.Plan ? PlanIdFromName(Path.GetFileName(file)) ?? string.Empty : string.Empty);
            classified.Add(candidate);

            if (protectedPaths.Contains(file))
            {
                // 续扫要用的部分索引：受保护（可观测：不静默放过）。
                if (skipped.Count < MaxReportedSkips)
                {
                    skipped.Add(file);
                }

                continue;
            }

            // 刚写完的 = 可能在用（预览流程会继续读它）。
            if (now - info.LastWriteTimeUtc < options.MinimumAge)
            {
                if (skipped.Count < MaxReportedSkips)
                {
                    skipped.Add(file);
                }

                continue;
            }

            candidates.Add(candidate);
        }

        var overLimitBefore = options.MaxTotalBytes > 0 && totalBytes > options.MaxTotalBytes;
        var deleted = new List<StatePruneEntry>();
        var failed = new List<string>();
        long deletedBytes = 0;
        var budget = Math.Max(0, options.MaxFilesPerPass);

        // 3. 常规清理：旧扫描索引（不属于续扫的那一份）。
        foreach (var candidate in candidates
            .Where(c => c.Kind == StateArtifactKind.ScanIndex)
            .OrderBy(c => c.LastWriteUtc, DateTimeOffsetComparer.Instance))
        {
            if (budget <= 0)
            {
                break;
            }

            if (await TryDeleteAsync(candidate, StateArtifactKind.ScanIndex, ReasonStaleIndex, journal, taskId, now, deleted, failed, ct).ConfigureAwait(false))
            {
                budget--;
                deletedBytes += candidate.Bytes;
            }
        }

        // 3.5 数量上限（L6，WORKLOG §151.6）：总量上限（默认 4 GB）对「份数堆积」太松 ——
        // 实测一轮高频会话堆出每侧 12 份扫描索引（2.45 MB/份）+ 17 份计划（最大 3.8 MB）= 状态目录 74 MB。
        // 规则：每组保留最新 N 份，更旧的**即使还在年龄门槛内**也清（审计理由 count-cap）。
        //
        // 为什么可以动年龄门槛内的文件：唯一有读方的永远是**最新一份** ——
        // 预览流程读的是 preview/&lt;runId&gt;.jsonl 派生物（Host 在轮内生成，不读 scan-*.idx）；
        // 改名配对读的是扫描器自己维护的 previous/previous.idx 副本（SyncEngine.ScanBothAsync 先复制再扫）；
        // checkpoint 引用的部分索引已在上面的保护名单里，不参与本阶段、也不计入 N。
        // 数据安全不受影响：删错（极端竞态下删到在读的）的后果是那一次预览/配对失败重扫，不是数据错。
        if (budget > 0 && (options.MaxScanIndexesPerSide > 0 || options.MaxPlanFiles > 0))
        {
            var capDeleted = new HashSet<string>(deleted.Select(d => d.Path), StringComparer.OrdinalIgnoreCase);

            // 扫描索引：每侧保留最新 N 份（checkpoint 引用的部分索引不参与、永不被删）。
            if (options.MaxScanIndexesPerSide > 0)
            {
                foreach (var side in classified
                    .Where(c => c.Kind == StateArtifactKind.ScanIndex
                        && !capDeleted.Contains(c.Path)
                        && !protectedPaths.Contains(c.Path))
                    .GroupBy(c => c.Side, StringComparer.Ordinal))
                {
                    foreach (var victim in side
                        .OrderByDescending(c => c.LastWriteUtc, DateTimeOffsetComparer.Instance)
                        .Skip(options.MaxScanIndexesPerSide))
                    {
                        if (budget <= 0)
                        {
                            break;
                        }

                        if (await TryDeleteAsync(victim, StateArtifactKind.ScanIndex, ReasonCountCap, journal, taskId, now, deleted, failed, ct).ConfigureAwait(false))
                        {
                            budget--;
                            deletedBytes += victim.Bytes;
                            capDeleted.Add(victim.Path);
                        }
                    }
                }
            }

            // 计划：按计划 ID 计数，保留最新 N 个计划，更旧的整组清（含 .tmp / .dir-delete 临时段）。
            if (options.MaxPlanFiles > 0 && budget > 0)
            {
                var planGroups = classified
                    .Where(c => c.Kind == StateArtifactKind.Plan
                        && !capDeleted.Contains(c.Path)
                        && !protectedPaths.Contains(c.Path))
                    .GroupBy(c => c.PlanId, StringComparer.Ordinal)
                    .OrderByDescending(g => g.Max(c => c.LastWriteUtc).Ticks)
                    .ToList();

                for (var index = options.MaxPlanFiles; index < planGroups.Count && budget > 0; index++)
                {
                    foreach (var victim in planGroups[index].OrderBy(c => c.LastWriteUtc, DateTimeOffsetComparer.Instance))
                    {
                        if (budget <= 0)
                        {
                            break;
                        }

                        if (await TryDeleteAsync(victim, StateArtifactKind.Plan, ReasonCountCap, journal, taskId, now, deleted, failed, ct).ConfigureAwait(false))
                        {
                            budget--;
                            deletedBytes += victim.Bytes;
                            capDeleted.Add(victim.Path);
                        }
                    }
                }
            }
        }

        // 4. 总量上限：超了就在剩余候选里按最旧继续清。
        var totalAfter = totalBytes - deletedBytes;
        var limitStillExceeded = overLimitBefore && options.MaxTotalBytes > 0 && totalAfter > options.MaxTotalBytes;

        if (overLimitBefore && budget > 0)
        {
            var deletedPaths = new HashSet<string>(deleted.Select(d => d.Path), StringComparer.OrdinalIgnoreCase);

            foreach (var candidate in candidates
                .Where(c => !deletedPaths.Contains(c.Path))
                .OrderBy(c => c.LastWriteUtc, DateTimeOffsetComparer.Instance))
            {
                if (budget <= 0 || totalAfter <= options.MaxTotalBytes)
                {
                    break;
                }

                if (await TryDeleteAsync(candidate, candidate.Kind, ReasonOverLimit, journal, taskId, now, deleted, failed, ct).ConfigureAwait(false))
                {
                    budget--;
                    deletedBytes += candidate.Bytes;
                    totalAfter -= candidate.Bytes;
                }
            }

            limitStillExceeded = totalAfter > options.MaxTotalBytes;
        }

        return new StatePruneResult
        {
            TotalBytesBefore = totalBytes,
            TotalBytesAfter = totalBytes - deletedBytes,
            OverLimitBefore = overLimitBefore,
            LimitStillExceeded = limitStillExceeded,
            DeletedBytes = deletedBytes,
            Deleted = deleted,
            Skipped = skipped,
            Failed = failed,
        };
    }

    /// <summary>
    /// 删一个候选文件：**先落审计，再删**（与永久删除审计同一纪律：删完就没证据了）。
    /// </summary>
    private static async Task<bool> TryDeleteAsync(
        Candidate candidate,
        StateArtifactKind kind,
        string reason,
        IStateStore? journal,
        string taskId,
        DateTimeOffset now,
        List<StatePruneEntry> deleted,
        List<string> failed,
        CancellationToken ct)
    {
        try
        {
            if (journal is not null)
            {
                var payload = new StateArtifactPrunedPayload
                {
                    Path = candidate.Path,
                    Kind = kind.ToString(),
                    Bytes = candidate.Bytes,
                    Reason = reason,
                    At = now,
                };

                await journal.AppendAsync(
                    StateRecordType.StateArtifactPruned,
                    taskId,
                    JsonSerializer.SerializeToUtf8Bytes(payload, StorageJsonContext.Default.StateArtifactPrunedPayload),
                    ct).ConfigureAwait(false);
            }

            File.Delete(candidate.Path);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 删不掉（被占用 / 权限）：留着，下一轮再试。不影响同步正确性。
            failed.Add(candidate.Path);
            return false;
        }

        deleted.Add(new StatePruneEntry
        {
            Path = candidate.Path,
            Kind = kind,
            Bytes = candidate.Bytes,
            Reason = reason,
            DeletedAtUtc = now,
        });

        return true;
    }

    /// <summary>
    /// 找出「正在使用中」的文件：被 checkpoint 指着的部分索引（续扫要用）。
    ///
    /// 为什么必须查 checkpoint：中断的扫描会留下 checkpoint + 部分索引，
    /// 那一轮的索引**必须保留到续扫完成**（或 checkpoint 被删）之后 ——
    /// 删了它，这一轮的续扫就退化成整轮重扫（慢，但不会错；不过续扫的前提就断了）。
    /// </summary>
    private static async Task<HashSet<string>> CollectProtectedPathsAsync(string root, CancellationToken ct)
    {
        var protectedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var checkpoint in EnumerateFilesSafe(root, CheckpointFileName))
        {
            ct.ThrowIfCancellationRequested();

            var data = await ScanCheckpoint.ReadAsync(checkpoint, ct).ConfigureAwait(false);
            if (data is null || string.IsNullOrEmpty(data.PartialIndexFileName))
            {
                continue;
            }

            var directory = Path.GetDirectoryName(checkpoint);
            if (string.IsNullOrEmpty(directory))
            {
                continue;
            }

            protectedPaths.Add(Path.GetFullPath(Path.Combine(directory, data.PartialIndexFileName)));
        }

        return protectedPaths;
    }

    /// <summary>
    /// 判断一个文件是不是「本工具自己生成的产物」；不是就返回 null（**绝不删**）。
    ///
    /// 命名规则与写入端一一对应：
    /// <list type="bullet">
    /// <item>扫描索引：<c>scans/&lt;侧&gt;/scan-&lt;32 位十六进制&gt;.idx</c>（<c>StateLayout.ScanIndexPath</c>）；</item>
    /// <item>计划文件：<c>plans/plan-&lt;32 位十六进制&gt;.plan</c>（含 <c>.tmp</c> / <c>.dir-delete</c> 临时段）；</item>
    /// <item>溢写段：<c>scans/spill/**/run-*.tmp</c>（外部排序的中间段，用完即清）。</item>
    /// </list>
    /// </summary>
    private static StateArtifactKind? Classify(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        if (segments.Length == 0)
        {
            return null;
        }

        var name = segments[^1];

        if (segments[0] == "scans")
        {
            if (IsScanIndexName(name))
            {
                return StateArtifactKind.ScanIndex;
            }

            if (segments.Length >= 2 && segments[1] == "spill" && name.StartsWith("run-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal))
            {
                return StateArtifactKind.SpillRun;
            }

            return null;
        }

        if (segments.Length == 2 && segments[0] == "plans" && IsPlanName(name))
        {
            return StateArtifactKind.Plan;
        }

        return null;
    }

    /// <summary><c>scan-&lt;32 位十六进制&gt;.idx</c>。</summary>
    private static bool IsScanIndexName(string name) =>
        name.StartsWith("scan-", StringComparison.Ordinal)
        && name.EndsWith(".idx", StringComparison.Ordinal)
        && IsHex32(name.AsSpan(5, name.Length - 9));

    /// <summary>扫描索引所属的侧（<c>scans/&lt;侧&gt;/scan-*.idx</c> 的第二段）。</summary>
    private static string ScanSideOf(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        var segments = relative.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        return segments.Length >= 2 ? segments[1] : string.Empty;
    }

    /// <summary>
    /// 从计划文件名取计划 ID（<c>plan-&lt;32 位十六进制&gt;</c>，剥掉 .plan / .tmp / .dir-delete 后缀）；
    /// 不是本工具的计划命名返回 null。
    /// </summary>
    private static string? PlanIdFromName(string name)
    {
        if (!name.StartsWith("plan-", StringComparison.Ordinal))
        {
            return null;
        }

        var rest = name.AsSpan(5);

        // 计划段文件：`plan-<hex32>.plan.dir-delete` / `plan-<hex32>.plan.dir-delete.tmp`。
        if (rest.EndsWith(".dir-delete.tmp", StringComparison.Ordinal))
        {
            rest = rest[..^".dir-delete.tmp".Length];
        }
        else if (rest.EndsWith(".dir-delete", StringComparison.Ordinal))
        {
            rest = rest[..^".dir-delete".Length];
        }
        else if (rest.EndsWith(".tmp", StringComparison.Ordinal))
        {
            rest = rest[..^".tmp".Length];
        }

        if (!rest.EndsWith(".plan", StringComparison.Ordinal))
        {
            return null;
        }

        var id = rest[..^".plan".Length];
        return IsHex32(id) ? new string(id) : null;
    }

    /// <summary><c>plan-&lt;32 位十六进制&gt;.plan</c>（可带 <c>.tmp</c> / <c>.dir-delete</c> 后缀）。</summary>
    private static bool IsPlanName(string name) => PlanIdFromName(name) is not null;

    /// <summary>是不是 32 位十六进制（GUID 的 <c>N</c> 格式）。</summary>
    private static bool IsHex32(ReadOnlySpan<char> value)
    {
        if (value.Length != 32)
        {
            return false;
        }

        foreach (var c in value)
        {
            var isHex = c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>枚举目录下的文件（跳过打不开的目录，不抛异常）。</summary>
    private static IEnumerable<string> EnumerateFilesSafe(string root, string pattern = "*")
    {
        var pending = new Stack<string>();
        pending.Push(root);

        while (pending.Count > 0)
        {
            var directory = pending.Pop();

            string[] files;
            string[] directories;

            try
            {
                files = Directory.GetFiles(directory, pattern);
                directories = Directory.GetDirectories(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }

            foreach (var child in directories)
            {
                pending.Push(child);
            }
        }
    }

    /// <summary>取文件信息（取不到就当没有这个文件）。</summary>
    private static FileInfo? SafeFileInfo(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>候选产物（Side / PlanId 供数量上限分组用；不相关种类为空串）。</summary>
    private sealed record Candidate(string Path, StateArtifactKind Kind, long Bytes, DateTimeOffset LastWriteUtc, string Side, string PlanId);

    /// <summary>审计载荷（源生成 JSON，见 <see cref="StorageJsonContext"/>）。</summary>
    internal sealed record StateArtifactPrunedPayload
    {
        /// <summary>被删文件的绝对路径。</summary>
        public required string Path { get; init; }

        /// <summary>产物种类（<see cref="StateArtifactKind"/> 的名字）。</summary>
        public required string Kind { get; init; }

        /// <summary>被删文件的字节数。</summary>
        public required long Bytes { get; init; }

        /// <summary>删除理由。</summary>
        public required string Reason { get; init; }

        /// <summary>删除时刻（UTC）。</summary>
        public required DateTimeOffset At { get; init; }
    }

    /// <summary>按时间排序用的比较器（<see cref="DateTimeOffset"/> 没有内置的实例比较器）。</summary>
    private sealed class DateTimeOffsetComparer : IComparer<DateTimeOffset>
    {
        public static readonly DateTimeOffsetComparer Instance = new();

        public int Compare(DateTimeOffset x, DateTimeOffset y) => x.CompareTo(y);
    }
}
