using System.Runtime.CompilerServices;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Merge;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Storage.Index;

namespace FileSync.Engine.Reconcile;

/// <summary>三方判定配置。</summary>
public sealed record ReconcileOptions
{
    /// <summary>
    /// 名称比较规则。必须与扫描时使用的规则一致（任务级规则：
    /// 任一端区分大小写 → 区分大小写；否则不区分）。
    /// </summary>
    public StringComparison NameComparison { get; init; } = StringComparison.OrdinalIgnoreCase;

    /// <summary>
    /// 排除规则（T4.5）。
    ///
    /// 命中的路径**在判定表里不存在**：不产生任何动作、不动 Base、不产生删除结论。
    /// 命中的路径会以 <see cref="PathDecision.Excluded"/> = true 的形式**如实报出来**，
    /// 让预览能把它们列成「排除项」（不能静默消失）。
    /// </summary>
    public ExcludeRuleSet Excludes { get; init; } = ExcludeRuleSet.Empty;
}

/// <summary>
/// 单个路径的三方判定结果。
///
/// 删除类结论必须同时满足：判定不是 Unknown、两侧观察都是 Complete。
/// 「未扫描到」永远不能变成「不存在」（v3 同步引擎 §1 第 2 条）。
/// </summary>
public sealed record PathDecision
{
    public required RelativePath Path { get; init; }

    public required MergeResult Result { get; init; }

    /// <summary>A 侧本轮观察的可信度。</summary>
    public required ObservationConfidence AConfidence { get; init; }

    /// <summary>B 侧本轮观察的可信度。</summary>
    public required ObservationConfidence BConfidence { get; init; }

    /// <summary>A 侧的观察（计划生成时用于填写预期条件）。</summary>
    public SideObservation? A { get; init; }

    /// <summary>B 侧的观察（计划生成时用于填写预期条件）。</summary>
    public SideObservation? B { get; init; }

    /// <summary>基线条目（计划生成时用于填写预期条件）。</summary>
    public BaseEntry? Base { get; init; }

    /// <summary>是否可以产生删除动作（必须两侧观察都完整）。</summary>
    public bool CanDelete =>
        !Excluded
        && !Result.IsUnknown
        && Result.IsDestructive
        && AConfidence == ObservationConfidence.Complete
        && BConfidence == ObservationConfidence.Complete;

    /// <summary>是否需要执行动作。</summary>
    public bool RequiresAction =>
        !Excluded
        && Result.Decision is not SyncDecision.NoAction and not SyncDecision.Unknown;

    /// <summary>是否必须停下来人工处理。</summary>
    public bool NeedsAttention => !Excluded && (Result.IsUnknown || Result.RequiresConflictCopy);

    /// <summary>
    /// 该路径是否被**排除规则**排除（T4.5）。
    ///
    /// 为 true 时：它相当于在三方判定里**不存在** ——
    /// 不产生任何动作、不动 Base、**绝不产生删除结论**。
    /// 它的存在只是为了能被如实报出来（预览里的「排除项」分类）。
    /// </summary>
    public bool Excluded { get; init; }
}

/// <summary>
/// 三方判定接入扫描结果（v3 同步引擎 §3、§5）。
///
/// 数据来源：两侧的扫描索引（A、B）+ Base 索引，三者都按同一前序遍历序排列，
/// 因此可以做一次**三方 merge-walk**：内存里只保留三路的当前条目，
/// 不随文件数增长（v3 低内存存储与扫描架构 §1、§3）。
///
/// 判定规则全部复用 <see cref="ThreeWayMerge"/>（阶段 0 实验三已逐行验证）。
/// 本类只负责：
/// 1. 把扫描条目转成观察（缺失 = 缺失，可信度按子树粒度）；
/// 2. 处理名称冲突与类型冲突（必须停下来人工处理）；
/// 3. 保证 Unknown / Incomplete 不产生删除结论。
/// </summary>
public sealed class Reconciler
{
    private readonly ReconcileOptions _options;

    public Reconciler(ReconcileOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <summary>
    /// 对两侧扫描结果与 Base 做三方判定，按路径顺序产出判定。
    /// </summary>
    /// <param name="scanA">A 端扫描结果（必须带索引路径）。</param>
    /// <param name="scanB">B 端扫描结果（必须带索引路径）。</param>
    /// <param name="baseIndexPath">Base 索引路径；首次同步时为 null（等价于 Base 不存在）。</param>
    /// <param name="ct">取消令牌。</param>
    public async IAsyncEnumerable<PathDecision> ReconcileAsync(
        ScanResult scanA,
        ScanResult scanB,
        string? baseIndexPath,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scanA);
        ArgumentNullException.ThrowIfNull(scanB);

        if (string.IsNullOrEmpty(scanA.IndexPath))
        {
            throw new ArgumentException("A 端扫描结果没有索引路径，无法判定。", nameof(scanA));
        }

        if (string.IsNullOrEmpty(scanB.IndexPath))
        {
            throw new ArgumentException("B 端扫描结果没有索引路径，无法判定。", nameof(scanB));
        }

        // 名称冲突需要「看到下一个路径」才能确认，因此判定流带一项延迟。
        PathDecision? pending = null;

        await foreach (var raw in DecideAsync(scanA, scanB, baseIndexPath, ct).ConfigureAwait(false))
        {
            var decision = raw;

            if (pending is not null)
            {
                var conflict = DetectNameConflict(pending.Path, decision.Path);
                if (conflict is not null)
                {
                    pending = pending with { Result = conflict };
                    decision = decision with { Result = conflict };
                }

                yield return pending;
            }

            pending = decision;
        }

        if (pending is not null)
        {
            yield return pending;
        }
    }

    private async IAsyncEnumerable<PathDecision> DecideAsync(
        ScanResult scanA,
        ScanResult scanB,
        string? baseIndexPath,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var aReader = ScanIndexReader.Open(scanA.IndexPath!, nameComparison: _options.NameComparison);
        using var bReader = ScanIndexReader.Open(scanB.IndexPath!, nameComparison: _options.NameComparison);
        using var baseReader = string.IsNullOrEmpty(baseIndexPath)
            ? null
            : ScanIndexReader.Open(baseIndexPath!, nameComparison: _options.NameComparison);

        await using var a = new Head<ScanEntry>(aReader.ReadEntriesAsync(ct));
        await using var b = new Head<ScanEntry>(bReader.ReadEntriesAsync(ct));
        await using var baseline = new Head<ScanEntry>(baseReader?.ReadEntriesAsync(ct));
        RelativePath? blockedSubtreeRoot = null;

        // ★ 「已被剪枝的排除目录」栈（路径字典序升序迭代 → 祖先一定先于后代出现）。
        //
        // 扫描层对目录前缀规则命中的目录**不再枚举子树**，所以那些深层文件本轮根本没被观察；
        // 但基线里还有它们的记录，而这里的迭代是拿「A/B/Base 路径并集」走的 ——
        // 不拦的话，用户会在预览清单里看到整棵旧子树的每一层都单独刷一行「已排除」。
        //
        // 用户要的是「只看目录本身」（原话：“要改成只显示目录本身”）。
        // 因此：只对**被排除且覆盖整棵子树**的目录本身报一行，它下面的后代一律不报。
        var prunedExcludedRoots = new List<RelativePath>();

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            var hasA = await a.EnsureAsync(ct).ConfigureAwait(false);
            var hasB = await b.EnsureAsync(ct).ConfigureAwait(false);
            var hasBase = await baseline.EnsureAsync(ct).ConfigureAwait(false);

            if (!hasA && !hasB && !hasBase)
            {
                yield break;
            }

            var path = MinPath(a.Current, b.Current, baseline.Current);
            var comparison = _options.NameComparison;

            ScanEntry? aEntry = null;
            ScanEntry? bEntry = null;
            ScanEntry? baseEntry = null;

            if (hasA && PathOrder.Compare(a.Current!.Path, path, comparison) == 0)
            {
                aEntry = a.Current;
                a.Consume();
            }

            if (hasB && PathOrder.Compare(b.Current!.Path, path, comparison) == 0)
            {
                bEntry = b.Current;
                b.Consume();
            }

            if (hasBase && PathOrder.Compare(baseline.Current!.Path, path, comparison) == 0)
            {
                baseEntry = baseline.Current;
                baseline.Consume();
            }

            var aConfidence = ConfidenceFor(scanA, path);
            var bConfidence = ConfidenceFor(scanB, path);
            var baseModel = BuildBaseEntry(baseEntry);
            var aObservation = BuildObservation(aEntry, aConfidence);
            var bObservation = BuildObservation(bEntry, bConfidence);

            // ★ 排除规则（T4.5）：命中的路径**在判定表里不存在**。
            //
            // 放在这里（三路都已消费、判定之前）有三个后果，全部是想要的：
            // ① 不产生任何动作（复制/删除/冲突都没有）；
            // ② Base 里的那条记录**原样保留**（排除不改基线）；
            // ③ **绝不可能**因为「加了排除规则」而多出一条删除结论
            //    （被排除的路径压根不进判定，判定器看不到它）。
            //
            // 注意它仍然要被**如实报出来**（Excluded = true），
            // 否则用户会以为「这些文件不存在」而不是「这些我跳过了」。
            if (_options.Excludes.Matches(path))
            {
                // 祖先已被剪枝：这一行不再单独报。子树整体是一行，不是每层一行。
                if (IsUnderAnyRoot(path, prunedExcludedRoots, comparison))
                {
                    continue;
                }

                // 当前路径本身就是「整棵子树都被排除」的目录 → 记下它，后代一律跳过。
                if (_options.Excludes.CoversSubtree(path))
                {
                    prunedExcludedRoots.Add(path);
                }

                yield return new PathDecision
                {
                    Path = path,
                    Result = Unknown("路径被排除规则排除（两侧都不看它，不产生任何动作）"),
                    AConfidence = aConfidence,
                    BConfidence = bConfidence,
                    A = aObservation,
                    B = bObservation,
                    Base = baseModel,
                    Excluded = true,
                };

                continue;
            }

            // 类型冲突必须隔离整个子树；后代即使单侧可见，也不能独立触发写入。
            if (blockedSubtreeRoot is { } blockedRoot && IsSameOrUnder(path, blockedRoot, _options.NameComparison))
            {
                yield return new PathDecision
                {
                    Path = path,
                    Result = Unknown($"路径位于类型冲突子树内：{blockedRoot}"),
                    AConfidence = aConfidence,
                    BConfidence = bConfidence,
                    A = aObservation,
                    B = bObservation,
                    Base = baseModel,
                };
                continue;
            }

            var aDirectory = aEntry?.IsDirectory == true;
            var bDirectory = bEntry?.IsDirectory == true;
            var aFile = aEntry is not null && !aDirectory;
            var bFile = bEntry is not null && !bDirectory;
            var baseDirectory = baseModel is { Exists: true, Kind: EntryKind.Directory };
            var baseFile = baseModel is { Exists: true, Kind: EntryKind.File };

            if ((aDirectory && bFile)
                || (bDirectory && aFile)
                || (baseDirectory && (aFile || bFile))
                || (baseFile && (aDirectory || bDirectory)))
            {
                blockedSubtreeRoot = path;
                yield return new PathDecision
                {
                    Path = path,
                    Result = Unknown("同一路径的文件/目录类型冲突，已隔离整个子树"),
                    AConfidence = aConfidence,
                    BConfidence = bConfidence,
                    A = aObservation,
                    B = bObservation,
                    Base = baseModel,
                };
                continue;
            }

            var result = aDirectory || bDirectory || baseDirectory
                ? DecideDirectory(aObservation, bObservation, baseModel)
                : ThreeWayMerge.Decide(new PathState
                {
                    Path = path,
                    A = aObservation,
                    B = bObservation,
                    Base = baseModel,
                    HasNameConflict = IsUnderAny(path, scanA.ConflictedPaths) || IsUnderAny(path, scanB.ConflictedPaths),
                });

            yield return new PathDecision
            {
                Path = path,
                Result = result,
                AConfidence = aConfidence,
                BConfidence = bConfidence,
                A = aObservation,
                B = bObservation,
                Base = baseModel,
            };
        }
    }

    /// <summary>
    /// 目录专用三方判定（`docs/目录同步与事务语义.md` §3）。
    ///
    /// 目录**不使用文件内容指纹**：目录没有可比较的内容摘要，
    /// 判定只看「存在性 + 类型 + 观察可信度」。
    /// 缺完整观察（Unknown / Incomplete）时不得产生删除结论。
    /// </summary>
    private static MergeResult DecideDirectory(
        SideObservation a,
        SideObservation b,
        BaseEntry? baseline)
    {
        // 类型冲突：同一路径一侧是文件、另一侧是目录（或基线是文件）。
        // 调用方已处理主分支，这里再做一次防御，避免目录语义被用在文件上。
        if (a.Exists && a.Kind != EntryKind.Directory)
        {
            return Unknown($"A 侧该路径是文件，不能按目录判定：{a.Kind}");
        }

        if (b.Exists && b.Kind != EntryKind.Directory)
        {
            return Unknown($"B 侧该路径是文件，不能按目录判定：{b.Kind}");
        }

        if (baseline is { Exists: true, Kind: EntryKind.File })
        {
            return Unknown("基线里该路径是文件，与当前目录类型冲突");
        }

        if (!a.Exists && !a.CanProveAbsence)
        {
            return Unknown($"A 侧目录缺失但观察不完整：{a.Confidence}");
        }

        if (!b.Exists && !b.CanProveAbsence)
        {
            return Unknown($"B 侧目录缺失但观察不完整：{b.Confidence}");
        }

        var baseExists = baseline is { Exists: true, Kind: EntryKind.Directory };

        if (!a.Exists && !b.Exists)
        {
            return DirectoryResult(
                baseExists ? SyncDecision.RemoveDirectoryBase : SyncDecision.NoAction,
                "两侧均不存在目录；若 Base 有目录记录则清理该记录",
                destructive: baseExists);
        }

        if (a.Exists && b.Exists)
        {
            return DirectoryResult(
                baseExists ? SyncDecision.NoAction : SyncDecision.AdoptDirectoryBase,
                "两侧均存在目录，只建立或保留目录 Base，不比较目录指纹");
        }

        if (a.Exists)
        {
            return DirectoryResult(
                baseExists ? SyncDecision.DeleteDirectoryOnA : SyncDecision.CreateDirectoryOnB,
                baseExists ? "Base 目录在 B 缺失，A 仍存在：产生 A 侧目录删除候选" : "A 侧新建目录，需要在 B 创建",
                destructive: baseExists);
        }

        return DirectoryResult(
            baseExists ? SyncDecision.DeleteDirectoryOnB : SyncDecision.CreateDirectoryOnA,
            baseExists ? "Base 目录在 A 缺失，B 仍存在：产生 B 侧目录删除候选" : "B 侧新建目录，需要在 A 创建",
            destructive: baseExists);
    }

    private static MergeResult DirectoryResult(
        SyncDecision decision,
        string reason,
        bool destructive = false) => new()
        {
            Decision = decision,
            Reason = reason,
            IsDestructive = destructive,
            RequiresConflictCopy = false,
        };

    // ---------------------------------------------------------------- 辅助

    private MergeResult? DetectNameConflict(RelativePath previous, RelativePath current)
    {
        if (previous == current)
        {
            return null;
        }

        if (PathOrder.CompareKeys(previous, current, _options.NameComparison) != 0)
        {
            return null;
        }

        return Unknown($"名称冲突：{previous} 与 {current} 的比较键相同但原始名称不同");
    }

    private static MergeResult Unknown(string reason) => new()
    {
        Decision = SyncDecision.Unknown,
        Reason = reason,
        IsDestructive = false,
        RequiresConflictCopy = false,
    };

    private RelativePath MinPath(ScanEntry? a, ScanEntry? b, ScanEntry? baseline)
    {
        var result = a?.Path ?? b?.Path ?? baseline!.Path;

        if (a is not null && PathOrder.Compare(a.Path, result, _options.NameComparison) < 0)
        {
            result = a.Path;
        }

        if (b is not null && PathOrder.Compare(b.Path, result, _options.NameComparison) < 0)
        {
            result = b.Path;
        }

        if (baseline is not null && PathOrder.Compare(baseline.Path, result, _options.NameComparison) < 0)
        {
            result = baseline.Path;
        }

        return result;
    }

    /// <summary>
    /// 观察可信度：失败子树与跳过路径下的条目一律 Incomplete；
    /// 其余条目在本轮扫描完整的前提下为 Complete。
    ///
    /// 失败与跳过都被精确定位到具体目录时，**只影响受影响的子树**
    /// （规范 §3.1：任意子目录枚举失败，应将受影响子树标记为 Unknown，
    /// 不得把它的所有后代当作已删除）。清单被截断时保守地整体降级。
    /// </summary>
    private static ObservationConfidence ConfidenceFor(ScanResult scan, RelativePath path)
    {
        if (IsUnderAny(path, scan.FailedDirectories))
        {
            return ObservationConfidence.Incomplete;
        }

        if (IsUnderAny(path, scan.SkippedPaths))
        {
            return ObservationConfidence.Incomplete;
        }

        if (!scan.IsComplete)
        {
            // 失败清单或跳过清单被截断 → 无法定位全部原因，保守降级。
            if (scan.FailedDirectoryCount > scan.FailedDirectories.Count)
            {
                return ObservationConfidence.Incomplete;
            }

            if (scan.SkippedPathCount > scan.SkippedPaths.Count)
            {
                return ObservationConfidence.Incomplete;
            }
        }

        return ObservationConfidence.Complete;
    }

    private static SideObservation BuildObservation(ScanEntry? entry, ObservationConfidence confidence)
    {
        if (entry is null)
        {
            return SideObservation.Missing(confidence);
        }

        return new SideObservation
        {
            Confidence = ObservationConfidence.Complete,
            Exists = true,
            Length = entry.Length,
            LastWriteTimeUtc = entry.LastWriteTimeUtc,
            FileId = entry.FileId,
            Fingerprint = entry.FullHash is { Length: > 0 } hash
                ? ContentFingerprint.Full(hash, entry.Length)
                : null,
            Kind = entry.Kind,
        };
    }

    private static BaseEntry? BuildBaseEntry(ScanEntry? entry)
    {
        if (entry is null)
        {
            return null;
        }

        return new BaseEntry
        {
            Path = entry.Path,
            Kind = entry.Kind,
            IsTombstone = entry.IsTombstone,
            Fingerprint = entry.FullHash is { Length: > 0 } hash
                ? ContentFingerprint.Full(hash, entry.Length)
                : null,
            Length = entry.Length,
            LastWriteTimeUtc = entry.LastWriteTimeUtc,
            LastOperationId = entry.LastOperationId,
        };
    }

    private static bool IsSameOrUnder(RelativePath path, RelativePath root, StringComparison comparison)
    {
        if (string.Equals(path.Value, root.Value, comparison))
        {
            return true;
        }

        return path.Value.StartsWith(root.Value + RelativePath.Separator, comparison);
    }

    /// <summary>
    /// 路径是否落在任意一个给定根**之下**（不含根本身）。
    ///
    /// 与 <see cref="IsUnderAny"/> 的区别：这里都是已经解析好的 <see cref="RelativePath"/>，
    /// 无需再尝试解析，而且只算「真后代」—— 根自己已经被报过了。
    /// </summary>
    private static bool IsUnderAnyRoot(RelativePath path, List<RelativePath> roots, StringComparison comparison)
    {
        for (var i = 0; i < roots.Count; i++)
        {
            if (path.Value.StartsWith(roots[i].Value + RelativePath.Separator, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsUnderAny(RelativePath path, IReadOnlyList<string> roots)
    {
        for (var i = 0; i < roots.Count; i++)
        {
            if (!RelativePath.TryCreate(roots[i], out var root))
            {
                continue;
            }

            if (root.IsRoot)
            {
                // 根目录失败：整轮观察都不可信。
                return true;
            }

            if (path == root || path.IsUnder(root))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 三路流的头部游标：只缓存一路的当前条目，内存占用与文件数无关。
    /// </summary>
    private sealed class Head<T>(IAsyncEnumerable<T>? source) : IAsyncDisposable
    {
        private readonly IAsyncEnumerator<T>? _enumerator = source?.GetAsyncEnumerator();

        public T? Current { get; private set; }

        public bool HasValue { get; private set; }

        public async ValueTask<bool> EnsureAsync(CancellationToken ct)
        {
            if (HasValue)
            {
                return true;
            }

            if (_enumerator is null)
            {
                return false;
            }

            if (await _enumerator.MoveNextAsync().ConfigureAwait(false))
            {
                Current = _enumerator.Current;
                HasValue = true;
                return true;
            }

            return false;
        }

        public void Consume()
        {
            HasValue = false;
            Current = default;
        }

        public async ValueTask DisposeAsync()
        {
            if (_enumerator is not null)
            {
                await _enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
