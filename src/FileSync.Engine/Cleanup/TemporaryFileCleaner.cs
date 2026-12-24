using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Engine.Model;
using FileSync.Engine.Recovery;
using FileSync.Storage.Quarantine;

namespace FileSync.Engine.Cleanup;

/// <summary>临时文件清理的 journal 载荷（审计用）。</summary>
public sealed record TemporaryFileCleanupPayload
{
    /// <summary>操作编号（临时文件名里解析出来的）。</summary>
    public string? OperationId { get; init; }

    /// <summary>临时文件路径（端点内相对路径）。</summary>
    public string? Path { get; init; }

    /// <summary>端点（A / B）。</summary>
    public string? Side { get; init; }

    /// <summary>处置原因。</summary>
    public string? Reason { get; init; }

    /// <summary>隔离区路径（被隔离时非空）。</summary>
    public string? QuarantinePath { get; init; }

    /// <summary>对应的正式目标路径。</summary>
    public string? TargetPath { get; init; }

    /// <summary>文件长度。</summary>
    public long Length { get; init; }
}

/// <summary>
/// 临时文件清理器（`docs/任务计划.md` T1.7；规范 §6 临时文件清理规则）。
///
/// **五个确认条件必须同时成立才允许删除**：
/// 1. 临时文件名能解析出 OperationId；
/// 2. 不存在仍有效的 Operation 引用（journal 里有该操作，且它已经终结）；
/// 3. 没有有效任务租约，文件也没有被句柄占用；
/// 4. 不是用户手工创建的同名文件（该 OperationId 必须是本工具 journal 里出现过的）；
/// 5. 依据状态日志与目标状态可以证明它是孤儿（操作已终结，且不是待人工恢复态）。
///
/// 任一条件无法确认 → **不删**：归属存疑的移入隔离区，仍在使用或属于证据的保留并报告。
/// 禁止启动时无条件删除所有临时文件（规范 §6）。
///
/// 内存约束：扫描是流式的（逐目录、逐条目产出），journal 只保留候选文件涉及的 OperationId，
/// 因此内存与同步目录规模无关，只与「候选临时文件数」相关。
/// </summary>
public sealed class TemporaryFileCleaner
{
    private const int MaxReportedPaths = 256;

    private readonly TemporaryFileCleanupOptions _options;

    private readonly Func<DateTimeOffset> _clock;

    public TemporaryFileCleaner(TemporaryFileCleanupOptions? options = null, Func<DateTimeOffset>? clock = null)
    {
        _options = options ?? new TemporaryFileCleanupOptions();
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// 清理两个端点根下的孤儿临时文件。
    ///
    /// 调用顺序约定（启动流程）：**恢复判定之后、监控与新计划之前**。
    /// 清理本身可重复执行：没有候选文件时什么都不做。
    /// </summary>
    public async Task<TemporaryFileCleanupReport> CleanupAsync(
        SyncTask task,
        IStateStore journal,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(journal);

        if (!_options.Enabled)
        {
            return Empty();
        }

        var diagnostics = new List<string>();
        var sides = new[] { (Side: "a", Endpoint: task.EndpointA), (Side: "b", Endpoint: task.EndpointB) };
        var actions = new List<TemporaryFileCleanupAction>();
        var reasonCounts = new Dictionary<CleanupReason, int>();

        // 1. 扫描端点根，找临时文件候选（流式，内存与目录规模无关）。
        var candidates = new List<(string Side, IFileSystemEndpoint Endpoint, TemporaryFileCandidate Candidate)>();
        var truncated = false;
        var scannedFiles = 0;
        var notTemporaryFiles = 0;

        // 枚举失败的目录收集在这里（T1.14 缺陷修复）：单个子目录读不到只降级，不带崩整轮清理。
        var walk = new WalkState();

        foreach (var (side, endpoint) in sides)
        {
            await foreach (var file in ScanAsync(side, endpoint, walk, ct).ConfigureAwait(false))
            {
                scannedFiles++;

                if (!file.IsTemporary)
                {
                    // 不是本工具的临时文件：完全不动（只计数）。
                    notTemporaryFiles++;
                    continue;
                }

                if (candidates.Count >= _options.MaxEntriesPerRun)
                {
                    truncated = true;
                    break;
                }

                candidates.Add((side, endpoint, new TemporaryFileCandidate
                {
                    Path = file.Path,
                    TargetName = file.TargetName,
                    OperationId = file.OperationId,
                    Length = file.Length,
                }));
            }

            if (truncated)
            {
                break;
            }
        }

        if (notTemporaryFiles > 0)
        {
            reasonCounts[CleanupReason.NotTemporaryName] = notTemporaryFiles;
        }

        if (candidates.Count == 0)
        {
            return Empty(scannedFiles, notTemporaryFiles, walk);
        }

        // 2. 重放一次 journal，只保留候选文件涉及的 OperationId 的归属状态。
        var ownerships = await CollectOwnershipAsync(journal, candidates, ct).ConfigureAwait(false);

        // 3. 逐个判定并处置。
        var deleted = 0;
        var quarantined = 0;
        var kept = 0;
        var skipped = 0;
        long deletedBytes = 0;

        foreach (var (side, endpoint, candidate) in candidates)
        {
            ct.ThrowIfCancellationRequested();

            TemporaryFileCleanupAction outcome;
            try
            {
                outcome = await ProcessAsync(side, endpoint, candidate, ownerships, journal, diagnostics, ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // 最后一个兜底：**单个**候选出意外也不能带走整轮同步。
                // 清理器是「启动前的 housekeeping」，它的失败只该影响这一个文件，
                // 不该让同步进程直接退出（2026-12-23 实测缺陷的教训）。
                // 处置：文件保留（绝不删）+ 记账（诊断里写明原因）。
                diagnostics.Add($"处理临时文件时出错（{ex.GetType().Name}: {ex.Message}），文件保留：{candidate.Path}");
                outcome = Keep(side, candidate, CleanupReason.ProcessingFailed, "处理时出错，保留待人工判断。");
            }

            switch (outcome.Disposition)
            {
                case TemporaryFileDisposition.Deleted:
                    deleted++;
                    deletedBytes += candidate.Length;
                    break;
                case TemporaryFileDisposition.Quarantined:
                    quarantined++;
                    break;
                case TemporaryFileDisposition.Kept:
                    kept++;
                    break;
                default:
                    skipped++;
                    break;
            }

            reasonCounts[outcome.Reason] = reasonCounts.GetValueOrDefault(outcome.Reason) + 1;

            if (actions.Count < _options.MaxReportedActions && actions.Count < MaxReportedPaths)
            {
                actions.Add(outcome);
            }
        }

        if (truncated)
        {
            diagnostics.Add($"候选临时文件数达到上限 {_options.MaxEntriesPerRun}，本次只处理前一部分，其余留待下次启动。");
        }

        if (walk.UnreadableCount > 0)
        {
            diagnostics.Add(
                $"有 {walk.UnreadableCount} 个目录未能枚举（{walk.DescribeKinds()}），"
                + "其子树内的文件本轮完全没有被观察，因此既没有删除也没有隔离任何东西"
                + $"（路径见 UnreadableDirectories，最多列 {MaxReportedPaths} 条）。");
        }

        return new TemporaryFileCleanupReport
        {
            ScannedCount = scannedFiles,
            TemporaryFileCount = candidates.Count,
            DeletedCount = deleted,
            QuarantinedCount = quarantined,
            KeptCount = kept,
            SkippedCount = skipped,
            DeletedBytes = deletedBytes,
            Truncated = truncated,
            ReasonCounts = reasonCounts,
            Actions = actions,
            Diagnostics = diagnostics,
            UnreadableDirectoryCount = walk.UnreadableCount,
            UnreadableDirectories = walk.UnreadablePaths,
        };
    }

    // ---------------------------------------------------------------- 扫描

    /// <summary>扫描到的临时文件候选。</summary>
    private sealed record TemporaryFileCandidate
    {
        public required RelativePath Path { get; init; }

        public required string TargetName { get; init; }

        public required string OperationId { get; init; }

        public long Length { get; init; }
    }

    /// <summary>扫描到的文件（临时文件与非临时文件都算扫描数）。</summary>
    private readonly record struct ScannedFile
    {
        public required RelativePath Path { get; init; }

        /// <summary>是否符合临时文件命名约定（能解析出 OperationId）。</summary>
        public required bool IsTemporary { get; init; }

        public required string TargetName { get; init; }

        public required string OperationId { get; init; }

        public long Length { get; init; }
    }

    /// <summary>
    /// 递归扫描端点根，产出扫描到的文件。
    ///
    /// 递归深度有界（<see cref="TemporaryFileCleanupOptions.MaxDepth"/>），
    /// 广度是流式的：任何时刻只持有当前目录的枚举器。
    /// </summary>
    private async IAsyncEnumerable<ScannedFile> ScanAsync(
        string side,
        IFileSystemEndpoint endpoint,
        WalkState walk,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var file in WalkAsync(side, endpoint, RelativePath.Root, 0, walk, ct).ConfigureAwait(false))
        {
            yield return file;
        }
    }

    /// <summary>
    /// 递归扫描一个目录。
    ///
    /// **单个子目录枚举失败不抛出**（T1.14 缺陷修复）：只放弃这棵子树并在
    /// <paramref name="walk"/> 里记一笔，其余目录照常扫完。
    /// 这与扫描器（<c>Scanner</c>）的口径一致 —— 扫描器把目录枚举失败降级为
    /// <c>IsComplete = false</c>，清理器没有任何理由把整轮同步带崩。
    ///
    /// 保守语义：看不见的子树**一律不动**（既不可能被清理，也不可能被隔离）。
    /// 「看不见」不等于「已消失」或「已不归属」，这一点与规范 §6 五条件同源。
    ///
    /// 根目录例外：根枚举失败属**端点不可用**（与 <c>Scanner</c> 相同口径），直接抛给调用方。
    /// </summary>
    private async IAsyncEnumerable<ScannedFile> WalkAsync(
        string side,
        IFileSystemEndpoint endpoint,
        RelativePath directory,
        int depth,
        WalkState walk,
        [EnumeratorCancellation] CancellationToken ct)
    {
        // C# 不允许在带 catch 的 try 里 yield，所以「MoveNextAsync 会抛」不能靠包住整个循环解决：
        // 显式持有枚举器，把可能抛的调用单独圈出来，异常写在 catch 里、yield break 写在外面。
        IAsyncEnumerator<DirectoryEntry>? enumerator = null;
        var enumerationFailed = false;

        try
        {
            enumerator = endpoint.EnumerateAsync(directory, ct).GetAsyncEnumerator(ct);
        }
        catch (EndpointException ex)
        {
            // 根目录失败：端点不可用，直接抛（不会走到下面的 yield break）。
            walk.OnFailure(side, directory, ex);
            enumerationFailed = true;
        }

        if (enumerationFailed)
        {
            yield break;
        }

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                bool moved;
                var failed = false;
                try
                {
                    moved = await enumerator!.MoveNextAsync().ConfigureAwait(false);
                }
                catch (EndpointException ex)
                {
                    // 枚举中途失败：只放弃这棵子树，其余部分继续。
                    walk.OnFailure(side, directory, ex);
                    moved = false;
                    failed = true;
                }

                if (failed)
                {
                    yield break;
                }

                if (!moved)
                {
                    break;
                }

                var entry = enumerator!.Current;

                if (entry.Kind == EntryKind.Directory)
                {
                    // 保留目录（.filesync-trash）不是用户数据：它就落在同步 root 里，
                    // 里面装的是回收区旧版本与隔离记录。
                    // 扫描器会排除它（Scanner.cs），清理器必须**同口径** ——
                    // 否则隔离记录 sidecar（文件名 = 临时文件名 + .quarantine-meta.json）
                    // 会被当成孤儿临时文件，拿它的文件名当操作编号去建隔离区路径 →
                    // ArgumentException → 整轮同步崩（2026-12-23 实测缺陷）。
                    if (string.Equals(entry.Path.Name, ReservedPaths.TrashDirectoryName, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (depth < _options.MaxDepth)
                    {
                        await foreach (var nested in WalkAsync(side, endpoint, entry.Path, depth + 1, walk, ct).ConfigureAwait(false))
                        {
                            yield return nested;
                        }
                    }

                    continue;
                }

                // 条件 1：文件名能解析出 OperationId。解析不出来 → 不是本工具的临时文件，完全不动。
                var isTemporary = TemporaryFileNaming.TryParse(entry.Path.Name, out var targetName, out var operationId);

                yield return new ScannedFile
                {
                    Path = entry.Path,
                    IsTemporary = isTemporary,
                    TargetName = isTemporary ? targetName : string.Empty,
                    OperationId = isTemporary ? operationId : string.Empty,
                    Length = entry.Length,
                };
            }
        }
        finally
        {
            if (enumerator is not null)
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 扫描过程中的降级记账：哪些目录没能枚举、失败类别是什么。
    ///
    /// 单独抽成一个类是因为它要穿过递归的 <see cref="WalkAsync"/>（异步迭代器里
    /// 带 catch 的 try 不能 yield，局部变量不方便一路传）。
    /// </summary>
    private sealed class WalkState
    {
        private readonly List<string> _paths = [];

        private readonly Dictionary<EndpointErrorKind, int> _kinds = [];

        /// <summary>未能枚举的目录总数（可能大于已记录的路径条数）。</summary>
        public int UnreadableCount { get; private set; }

        /// <summary>已记录的路径（有界）。</summary>
        public IReadOnlyList<string> UnreadablePaths => _paths;

        /// <summary>
        /// 记录一次枚举失败。
        /// </summary>
        /// <exception cref="EndpointException">
        /// 根目录失败时原样重抛：根读不到 = 端点不可用，不能降级成「部分观察」，
        /// 否则启动流程会拿一个空扫描结果当“没事”继续跑。
        /// </exception>
        public void OnFailure(string side, RelativePath directory, EndpointException ex)
        {
            if (directory.IsRoot)
            {
                ExceptionDispatchInfo.Capture(ex).Throw();
                return;
            }

            UnreadableCount++;
            _kinds[ex.Kind] = _kinds.GetValueOrDefault(ex.Kind) + 1;

            if (_paths.Count < MaxReportedPaths)
            {
                _paths.Add($"{side}:{directory.Value}");
            }
        }

        /// <summary>把失败类别拼成诊断用的摘要。</summary>
        public string DescribeKinds() =>
            _kinds.Count == 0
                ? "未记录原因"
                : string.Join("，", _kinds.OrderByDescending(p => p.Value).Select(p => $"{p.Key} × {p.Value}"));
    }

    // ---------------------------------------------------------------- journal

    /// <summary>某个 OperationId 在 journal 里的归属状态。</summary>
    private sealed class OperationOwnership
    {
        /// <summary>journal 里是否出现过这个操作。</summary>
        public bool Seen { get; set; }

        /// <summary>任务编号。</summary>
        public string? TaskId { get; set; }

        /// <summary>是否仍在进行（没有终结记录）。</summary>
        public bool Live { get; set; }

        /// <summary>是否已终结（完成 / 已被恢复器收敛）。</summary>
        public bool Terminal { get; set; }

        /// <summary>是否处于「待人工恢复」状态。</summary>
        public bool Manual { get; set; }
    }

    /// <summary>
    /// 重放 journal，收集候选文件涉及的 OperationId 的归属状态。
    /// 只保留候选涉及的条目 → 内存与 journal 长度无关。
    /// </summary>
    private async Task<Dictionary<string, OperationOwnership>> CollectOwnershipAsync(
        IStateStore journal,
        List<(string Side, IFileSystemEndpoint Endpoint, TemporaryFileCandidate Candidate)> candidates,
        CancellationToken ct)
    {
        var wanted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (_, _, candidate) in candidates)
        {
            wanted.Add(candidate.OperationId);
        }

        var ownerships = new Dictionary<string, OperationOwnership>(StringComparer.Ordinal);

        await foreach (var record in journal.ReplayAsync(0, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            var operationId = ReadOperationId(record.Payload);
            if (operationId is null || !wanted.Contains(operationId))
            {
                continue;
            }

            if (!ownerships.TryGetValue(operationId, out var ownership))
            {
                ownership = new OperationOwnership();
                ownerships[operationId] = ownership;
            }

            ownership.Seen = true;
            ownership.TaskId ??= record.TaskId;

            switch (record.Type)
            {
                case StateRecordType.OperationCompleted:
                case StateRecordType.RecoveryResolved:
                    // 终结记录：操作到此结束（之前的“在进行”状态作废）。
                    ownership.Terminal = true;
                    ownership.Manual = false;
                    ownership.Live = false;
                    break;

                case StateRecordType.RecoveryRequired:
                    ownership.Terminal = true;
                    ownership.Manual = true;
                    ownership.Live = false;
                    break;

                default:
                    // 终态之后又出现普通记录：以终态为准（终态不会回退）。
                    if (!ownership.Terminal)
                    {
                        ownership.Live = true;
                    }

                    break;
            }
        }

        return ownerships;
    }

    private static string? ReadOperationId(ReadOnlyMemory<byte> payload)
    {
        if (payload.Length == 0)
        {
            return null;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize(payload.Span, EngineJsonContext.Default.RecoveryOperationPayload);
            return string.IsNullOrEmpty(parsed?.OperationId) ? null : parsed!.OperationId;
        }
        catch (JsonException)
        {
            // 载荷损坏：这条记录不提供证据（恢复器会把这类记录计入需人工恢复）。
            return null;
        }
    }

    // ---------------------------------------------------------------- 判定与处置

    /// <summary>
    /// 对一个候选临时文件执行五条件判定并处置。
    /// </summary>
    private async Task<TemporaryFileCleanupAction> ProcessAsync(
        string side,
        IFileSystemEndpoint endpoint,
        TemporaryFileCandidate candidate,
        Dictionary<string, OperationOwnership> ownerships,
        IStateStore journal,
        List<string> diagnostics,
        CancellationToken ct)
    {
        ownerships.TryGetValue(candidate.OperationId, out var ownership);

        // 条件 4 + 5：journal 里没有这个操作 → 无法确认归属（可能是用户手工创建的同名文件）。
        // 绝不删除：移入隔离区等人工判断。
        if (ownership is null || !ownership.Seen)
        {
            return await QuarantineAsync(
                side,
                endpoint,
                candidate,
                taskId: null,
                CleanupReason.UnknownOperation,
                "journal 里找不到对应操作，无法确认归属，移入隔离区。",
                journal,
                diagnostics,
                ct).ConfigureAwait(false);
        }

        // 条件 2：操作仍在进行（恢复判定中引用的临时文件不得被清理）。
        if (ownership.Live)
        {
            return Keep(side, candidate, CleanupReason.LiveOperation, "对应操作仍在进行，临时文件保留。");
        }

        // 操作待人工恢复：临时文件是证据，不得动。
        if (ownership.Manual)
        {
            return Keep(side, candidate, CleanupReason.ManualRecoveryPending, "对应操作待人工恢复，临时文件是证据，保留。");
        }

        // 条件 5：没有终结记录 → 无法证明是孤儿。
        if (!ownership.Terminal)
        {
            return await QuarantineAsync(
                side,
                endpoint,
                candidate,
                ownership.TaskId,
                CleanupReason.UnknownOperation,
                "对应操作没有终结记录，无法证明是孤儿，移入隔离区。",
                journal,
                diagnostics,
                ct).ConfigureAwait(false);
        }

        // 条件 3（上）：没有有效任务租约。
        if (await IsLeaseActiveAsync(ownership.TaskId, ct).ConfigureAwait(false))
        {
            return Keep(side, candidate, CleanupReason.TaskLeaseActive, "任务租约仍有效，可能有别的实例在工作，临时文件保留。");
        }

        // 条件 3（下）：文件没有被句柄占用。
        var usage = await endpoint.GetUsageStateAsync(candidate.Path, ct).ConfigureAwait(false);
        if (usage == FileUsageState.InUse)
        {
            return Keep(side, candidate, CleanupReason.FileInUse, "文件仍被占用，临时文件保留。");
        }

        if (usage == FileUsageState.Unknown)
        {
            return Keep(side, candidate, CleanupReason.UsageUnknown, "无法判断文件是否被占用，临时文件保留。");
        }

        // 五条件全部成立 → 可以删除。
        if (!_options.AllowDelete)
        {
            return Skip(side, candidate, CleanupReason.DeleteDisabled, "按配置未启用删除，临时文件跳过。");
        }

        try
        {
            await endpoint.DeleteAsync(candidate.Path, ct).ConfigureAwait(false);
        }
        catch (EndpointException ex)
        {
            return Keep(side, candidate, CleanupReason.DeleteFailed, $"删除失败：{ex.Message}");
        }

        await AppendAsync(
            journal,
            StateRecordType.TemporaryFileDeleted,
            side,
            candidate,
            CleanupReason.None,
            quarantinePath: null,
            ct).ConfigureAwait(false);

        return new TemporaryFileCleanupAction
        {
            Side = side,
            Path = candidate.Path.Value,
            OperationId = candidate.OperationId,
            Disposition = TemporaryFileDisposition.Deleted,
            Reason = CleanupReason.None,
            Message = "已证明是孤儿临时文件，删除。",
        };
    }

    /// <summary>移入隔离区（绝不直接删除）。</summary>
    private async Task<TemporaryFileCleanupAction> QuarantineAsync(
        string side,
        IFileSystemEndpoint endpoint,
        TemporaryFileCandidate candidate,
        string? taskId,
        CleanupReason reason,
        string message,
        IStateStore journal,
        List<string> diagnostics,
        CancellationToken ct)
    {
        if (!_options.AllowQuarantine)
        {
            return Skip(side, candidate, CleanupReason.QuarantineDisabled, message + "（按配置未启用隔离，跳过）");
        }

        var stateRoot = endpoint.Descriptor.StateRootPath;
        if (string.IsNullOrEmpty(stateRoot))
        {
            diagnostics.Add($"端点 {side} 未配置任务数据目录，无法移入隔离区：{candidate.Path}");
            return Keep(side, candidate, CleanupReason.QuarantineUnavailable, message + "（没有隔离区，保留）");
        }

        var area = new QuarantineArea(endpoint, QuarantineLayout.ForStateRoot(stateRoot));

        QuarantinePath quarantinePath;
        try
        {
            quarantinePath = area.CreatePath(candidate.OperationId, candidate.Path.Name, _clock());
        }
        catch (ArgumentException ex)
        {
            // 隔离区路径建不出来（操作编号非法等）：降级为「保留 + 记账」。
            // 绝不因为一个坏文件把整轮同步带崩（2026-12-23 实测缺陷）。
            diagnostics.Add($"隔离区路径非法（{ex.Message}），文件保留待人工处理：{candidate.Path}");
            return Keep(side, candidate, CleanupReason.QuarantineFailed, message + "（隔离区路径非法，保留）");
        }

        try
        {
            var moved = await area.MoveInAsync(candidate.Path, quarantinePath, ct).ConfigureAwait(false);
            if (!moved.Succeeded)
            {
                return Keep(side, candidate, CleanupReason.QuarantineFailed, message + "（移入失败，保留）");
            }
        }
        catch (EndpointException ex)
        {
            return Keep(side, candidate, CleanupReason.QuarantineFailed, message + $"（移入失败：{ex.Message}）");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 底层抛出非预期异常：同样降级为保留 + 记账，不让整轮同步崩。
            diagnostics.Add($"移入隔离区时出错（{ex.GetType().Name}: {ex.Message}），文件保留：{candidate.Path}");
            return Keep(side, candidate, CleanupReason.QuarantineFailed, message + "（移入出错，保留）");
        }

        // 原路径与原因记录：sidecar（人工可读）+ journal（审计）。
        var recordWritten = await area.WriteRecordAsync(
            quarantinePath,
            new QuarantineRecord
            {
                OriginalPath = candidate.Path.Value,
                OperationId = candidate.OperationId,
                Reason = reason.ToString(),
                QuarantinedAtUtc = _clock(),
                Length = candidate.Length,
                TaskId = taskId,
                TargetPath = candidate.TargetName,
            },
            ct).ConfigureAwait(false);

        if (!recordWritten)
        {
            diagnostics.Add($"隔离记录文件写入失败（不影响隔离本身）：{quarantinePath.Value}");
        }

        await AppendAsync(
            journal,
            StateRecordType.TemporaryFileQuarantined,
            side,
            candidate,
            reason,
            quarantinePath.Value,
            ct).ConfigureAwait(false);

        return new TemporaryFileCleanupAction
        {
            Side = side,
            Path = candidate.Path.Value,
            OperationId = candidate.OperationId,
            Disposition = TemporaryFileDisposition.Quarantined,
            Reason = reason,
            QuarantinePath = quarantinePath.Value,
            Message = message,
        };
    }

    private static TemporaryFileCleanupAction Keep(
        string side,
        TemporaryFileCandidate candidate,
        CleanupReason reason,
        string message) => new()
        {
            Side = side,
            Path = candidate.Path.Value,
            OperationId = candidate.OperationId,
            Disposition = TemporaryFileDisposition.Kept,
            Reason = reason,
            Message = message,
        };

    /// <summary>本次不处理（既不删也不隔离）。</summary>
    private static TemporaryFileCleanupAction Skip(
        string side,
        TemporaryFileCandidate candidate,
        CleanupReason reason,
        string message) => new()
        {
            Side = side,
            Path = candidate.Path.Value,
            OperationId = candidate.OperationId,
            Disposition = TemporaryFileDisposition.Skipped,
            Reason = reason,
            Message = message,
        };

    /// <summary>租约是否仍然有效（挡住清理）。</summary>
    private async Task<bool> IsLeaseActiveAsync(string? taskId, CancellationToken ct)
    {
        if (_options.LeaseProvider is null || string.IsNullOrEmpty(taskId))
        {
            // 没有启用租约机制（或拿不到任务号）→ 该条件视为已确认不成立。
            return false;
        }

        var lease = await _options.LeaseProvider.QueryAsync(taskId, ct).ConfigureAwait(false);
        if (lease is null)
        {
            return false;
        }

        if (lease.ExpiresAtUtc <= _clock())
        {
            return false;
        }

        if (_options.OwnOwnerId is { Length: > 0 } owner
            && string.Equals(lease.OwnerId, owner, StringComparison.Ordinal))
        {
            // 自己持有的租约不阻止清理。
            return false;
        }

        return true;
    }

    private static async Task AppendAsync(
        IStateStore journal,
        StateRecordType type,
        string side,
        TemporaryFileCandidate candidate,
        CleanupReason reason,
        string? quarantinePath,
        CancellationToken ct)
    {
        var payload = new TemporaryFileCleanupPayload
        {
            OperationId = candidate.OperationId,
            Path = candidate.Path.Value,
            Side = side,
            Reason = reason.ToString(),
            QuarantinePath = quarantinePath,
            TargetPath = candidate.TargetName,
            Length = candidate.Length,
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, EngineJsonContext.Default.TemporaryFileCleanupPayload);
        await journal.AppendAsync(type, "cleanup", bytes, ct).ConfigureAwait(false);
    }

    private static TemporaryFileCleanupReport Empty(
        int scannedFiles = 0,
        int notTemporaryFiles = 0,
        WalkState? walk = null)
    {
        var reasonCounts = new Dictionary<CleanupReason, int>();
        if (notTemporaryFiles > 0)
        {
            reasonCounts[CleanupReason.NotTemporaryName] = notTemporaryFiles;
        }

        return new TemporaryFileCleanupReport
        {
            ScannedCount = scannedFiles,
            TemporaryFileCount = 0,
            DeletedCount = 0,
            QuarantinedCount = 0,
            KeptCount = 0,
            SkippedCount = 0,
            DeletedBytes = 0,
            Truncated = false,
            ReasonCounts = reasonCounts,
            Actions = [],
            UnreadableDirectoryCount = walk?.UnreadableCount ?? 0,
            UnreadableDirectories = walk?.UnreadablePaths ?? [],
        };
    }
}
