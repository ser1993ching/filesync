using FileSync.Abstractions.Paths;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Storage;

namespace FileSync.Engine.Plan;

/// <summary>改名就地搬移：改写计划的结果。</summary>
public sealed record RenameMoveRewriteResult
{
    /// <summary>计划有没有被改写（没找到可搬移的对就一点不动）。</summary>
    public required bool Changed { get; init; }

    /// <summary>合成成「原地搬名」的项数（文件级 + 目录级都算，一一对应计划里的 Move 项）。</summary>
    public required int MoveCount { get; init; }

    /// <summary>其中**目录整棵搬**的项数（阶段 2；是 <see cref="MoveCount"/> 的子集）。</summary>
    public required int DirectoryMoveCount { get; init; }

    /// <summary>被丢掉的旧路径删除项数（每对丢一个）。</summary>
    public required int RemovedDeleteCount { get; init; }

    /// <summary>被丢掉的旧路径**永久**删除项数（每对丢一个）。</summary>
    public required int RemovedPermanentDeleteCount { get; init; }

    /// <summary>
    /// 被改成 Move（或并进目录整棵搬）的复制项数 = 原计划里不再以 Copy 存在的项数。
    /// </summary>
    public required int ConvertedCopyCount { get; init; }

    /// <summary>被目录整棵搬吃掉的成员复制项数（它们不再以 Copy 存在，也不再单写 Move 项）。</summary>
    public required int CoalescedCopyCount { get; init; }

    /// <summary>被目录整棵搬吃掉的目录删除项数（DeleteDirectory / DeleteDirectoryPermanent）。</summary>
    public required int RemovedDirectoryDeleteCount { get; init; }

    /// <summary>其中永久删除的目录项数（DeleteDirectoryPermanent）。</summary>
    public required int RemovedPermanentDirectoryDeleteCount { get; init; }

    /// <summary>被目录整棵搬吃掉的建目录项数（CreateDirectory）。</summary>
    public required int RemovedCreateDirectoryCount { get; init; }

    /// <summary>没改写（没有可搬移的对）。</summary>
    public static RenameMoveRewriteResult Unchanged { get; } = new()
    {
        Changed = false,
        MoveCount = 0,
        DirectoryMoveCount = 0,
        RemovedDeleteCount = 0,
        RemovedPermanentDeleteCount = 0,
        ConvertedCopyCount = 0,
        CoalescedCopyCount = 0,
        RemovedDirectoryDeleteCount = 0,
        RemovedPermanentDirectoryDeleteCount = 0,
        RemovedCreateDirectoryCount = 0,
    };
}

/// <summary>
/// 把计划里的「复制新路径 + 永久删旧路径」改写成「在目标端原地搬名」。
///
/// ### 为什么在**计划层**改写，而不是在判定层就合成一个 decision
///
/// 判定流有强顺序约束：必须按路径**前序序**到达（父目录先于子项），
/// 而一对改名的「旧路径」与「新路径」哪个排在前面**不确定**
/// （<c>new.txt</c> &lt; <c>old.txt</c>，但 <c>a.txt</c> &lt; <c>z.txt</c> 反过来）。
/// 在流里就地合成会破坏顺序 → 乱序项一律不进计划。
///
/// 计划文件**已经在磁盘上、已经按路径排好序**：读两遍就能改写而不乱序。
///
/// ### 四道硬门（文件级，缺一不可）
///
/// 详案 §4 列了四道门，本类把它们全部落在**改写时**：
///
/// <list type="number">
/// <item>改名配对成立（严格一对一）—— 由 <c>RenameDetector</c> 保证，
/// 表现为复制项上的 <see cref="SyncPlanItem.MoveSourcePath"/> 非空；</item>
/// <item>旧路径判定 = 删除 + 改名清理 + 可删 —— 表现为旧路径项
/// <see cref="SyncAction.DeletePermanent"/> 且 <see cref="SyncPlanItem.RenameCleanup"/> 为真；</item>
/// <item>新路径判定 = 新建 —— 表现为复制项；</item>
/// <item>★ **内容同源**：源端新路径的完整指纹 == 目标端旧路径的完整指纹
/// —— 表现为两个指纹都是 <see cref="FingerprintKind.Full"/> 且值相等。</item>
/// </list>
///
/// ### 阶段 2：目录级搬移（在文件级之上再加一道门）
///
/// 目录整棵搬的收益是「一次系统调用搬完一棵树」，风险是「一棵树里只要有一个成员不该搬，
/// 整棵树就搬错」。所以**在这里是把文件级已经判定可搬的成员再收成组**，
/// 不是另起一套判定：
///
/// <list type="number">
/// <item>组成员必须都来自**目录配对**（<see cref="SyncPlanItem.MoveSourceIsDirectory"/>）；</item>
/// <item>成员在新旧路径上「根以下逐段一致」（否则那不是目录改名，是子项自己挪了位置）；</item>
/// <item>组里**没有一个成员被拒**（指纹对不上 / 方向不同 / 被两条复制项认领）；</item>
/// <item>两个不同的旧根不能推出同一个新根（计划不自洽 → 整组放弃）。</item>
/// </list>
///
/// 任何一条不满足 → 整组放弃，成员退回**文件级**搬移（阶段 1 的行为）。
/// 这仍然是安全的：每个成员自己已经过了文件级的四道门。
///
/// ### 任何一条不满足 → 退回今天的 Copy + DeletePermanent
///
/// **不得静默降级**：不满足就是「不做搬移」，计划保持原样（复制 + 永久删），
/// 执行层完全看不到「搬移」这个动作。
///
/// ### 内存上限
///
/// 几张索引，条目数 = 改名对数（&lt;= <c>RenameDetector.MaxTrackedEntries</c> = 10 万），
/// **与文件总数无关**。
/// </summary>
public static class RenameMoveRewriter
{
    /// <summary>计划改写的临时落点后缀。</summary>
    private const string StagingSuffix = ".rewrite";

    /// <summary>
    /// 改写一份计划文件（原地覆盖）。
    ///
    /// 没有可搬移的对时**一点不动**（不重写文件、不改内容）。
    /// </summary>
    /// <param name="planPath">计划文件路径（会被原地替换）。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task<RenameMoveRewriteResult> RewriteAsync(string planPath, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(planPath);

        var pairs = await FindPairsAsync(planPath, ct).ConfigureAwait(false);

        if (pairs.Count == 0 && pairs.DirectoryMoves.Count == 0)
        {
            return RenameMoveRewriteResult.Unchanged;
        }

        // 目录组的成员索引（成员新路径 → 组身份）。
        var coalesced = BuildCoalescedIndex(pairs.DirectoryMoves);

        var stagingPath = planPath + StagingSuffix;
        var written = 0;
        var removedDirectoryDeletes = 0;
        var removedPermanentDirectoryDeletes = 0;
        var removedCreateDirectories = 0;

        try
        {
            // 第 2 遍：边读边写。
            //
            // 读的是 planPath，写的是 stagingPath —— 两个不同的文件，互不干扰。
            // 读句柄必须在**替换原文件之前**关掉：Windows 上目标文件被打开（且不允许
            // FILE_SHARE_DELETE）时，覆盖替换会直接失败（Win32 32）。
            using (var reader = PlanReader.Open(planPath))
            {
                using var writer = new PlanWriter(stagingPath, reader.Header);

                await foreach (var item in reader.ReadItemsAsync(ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();

                    // 目录整棵搬的「脚手架」目录项：新根下的 CreateDirectory 与旧根下的
                    // DeleteDirectory / DeleteDirectoryPermanent 已被整棵搬取代，必须丢掉 ——
                    // 否则执行时目标端新根会先被建出来（目录 Move 拒绝覆盖已存在的新根），
                    // 旧根也会先被删（非空目录删不掉，且就算删掉也会妨碍整棵搬）。
                    if (pairs.DirectoryMoves.Count > 0
                        && IsAbsorbedDirectoryScaffolding(
                            item,
                            pairs.DirectoryMoves,
                            out var absorbedPermanentDelete))
                    {
                        if (item.Action == SyncAction.CreateDirectory)
                        {
                            removedCreateDirectories++;
                        }
                        else
                        {
                            removedDirectoryDeletes++;

                            if (absorbedPermanentDelete)
                            {
                                removedPermanentDirectoryDeletes++;
                            }
                        }

                        continue;
                    }

                    if (pairs.DroppedDeletes.Contains(item.RelativePath))
                    {
                        // 这条删除被搬移取代了：丢掉（搬移会把旧路径改名到新路径）。
                        continue;
                    }

                    // 目录整棵搬的成员：文件级那一对不再单写。
                    //
                    // 但组代表那条要把**原始计划项**留下来当模板 —— 目录项需要照抄它的
                    // OperationId / TaskId / ScanEpochId / Direction。
                    if (item.MoveSourcePath is { } source
                        && coalesced.TryGetValue(item.RelativePath, out var member)
                        && IsUnder(source, member.OldRoot))
                    {
                        if (member.IsRepresentative)
                        {
                            member.Template = item;
                        }

                        continue;
                    }

                    if (pairs.ByNewPath.TryGetValue(item.RelativePath, out var pair))
                    {
                        await writer.WriteAsync(ToMoveItem(item, pair), ct).ConfigureAwait(false);
                        written++;
                        continue;
                    }

                    await writer.WriteAsync(item, ct).ConfigureAwait(false);
                    written++;
                }

                // ★ 目录 Move 项追加在**末尾**。
                //
                // ### 为什么在末尾而不是原位
                //
                // 计划必须按路径前序序递增（<c>Planner</c> 的顺序校验、<c>Executor</c> 的执行顺序都依赖它）。
                // 目录项（例如 <c>photos</c>）是它成员（<c>photos/2024/a.jpg</c>）的前缀 ——
                // 原位插入要「记住上一次写到哪里」，跨批次就失效。
                //
                // 追加在末尾是安全的：目录 Move 只依赖**它自己的源目录存在**，
                // 与其它文件级动作互不依赖；所有成员都已经在它前面被写完了。
                // 执行顺序因此是「先把别的事做完，最后整棵搬目录」—— 语义上没有变化。
                foreach (var move in pairs.DirectoryMoves)
                {
                    ct.ThrowIfCancellationRequested();

                    if (!coalesced.TryGetValue(move.RepresentativeNewPath, out var owner)
                        || owner.Template is not { } template)
                    {
                        continue;
                    }

                    await writer.WriteAsync(
                        ToDirectoryMoveItem(template, move.OldRoot, move.NewRoot), ct).ConfigureAwait(false);
                    written++;
                }

                if (written == 0)
                {
                    // 一条都没写：不是「正常改写」，而是原计划全是可搬移项（不可能，但别产出空计划）。
                    throw new InvalidDataException("改名就地搬移改写后计划为空，已放弃改写（保留原计划）。");
                }

                await writer.CompleteAsync(ct).ConfigureAwait(false);
            }

            await AtomicFileReplace.MoveAsync(stagingPath, planPath, overwrite: true, ct).ConfigureAwait(false);

            return new RenameMoveRewriteResult
            {
                Changed = true,

                // 计划里的 Move 项 = 没被目录组吃掉的成员对 + 每个目录一根。
                MoveCount = (pairs.ByNewPath.Count - CoalescedMemberCount(pairs)) + pairs.DirectoryMoves.Count,
                DirectoryMoveCount = pairs.DirectoryMoves.Count,

                // 丢掉一条复制项同时丢掉它对应的那条永久删除。
                RemovedDeleteCount = pairs.DroppedDeletes.Count,
                RemovedPermanentDeleteCount = pairs.DroppedDeletes.Count,

                // 「被改成 Move 的复制项」= 所有进了搬移对的新路径（文件级 Move + 被目录整棵搬吃掉的成员）。
                // 两条都从 Copy 里消失：文件级变成 Move 项，成员被并进目录项，CopyCount 都要扣。
                ConvertedCopyCount = pairs.ByNewPath.Count,
                CoalescedCopyCount = CoalescedMemberCount(pairs),
                RemovedDirectoryDeleteCount = removedDirectoryDeletes,
                RemovedPermanentDirectoryDeleteCount = removedPermanentDirectoryDeletes,
                RemovedCreateDirectoryCount = removedCreateDirectories,
            };
        }
        finally
        {
            SafeDeleteLocalFile(stagingPath);
            SafeDeleteLocalFile(stagingPath + ".tmp");
        }
    }

    // ---------------------------------------------------------------- 第 1 遍：找配对

    /// <summary>旧路径的删除项（够用来做「内容同源」校验的那些事实）。</summary>
    private sealed record OldDelete(
        ContentFingerprint? Fingerprint,
        string? FileId,
        PlanDirection Direction);

    /// <summary>新路径的复制项（够用来做配对与校验的那些事实）。</summary>
    private sealed record NewCopy(
        RelativePath Source,
        ContentFingerprint? Fingerprint,
        PlanDirection Direction,
        bool IsDirectoryRename);

    /// <summary>一对搬移：旧路径 → 新路径。</summary>
    private sealed record MovePair(
        RelativePath OldPath,
        RelativePath NewPath,
        OldDelete Old,
        NewCopy Copy);

    /// <summary>一个可以整棵搬的目录：旧根 → 新根 + 它的成员对。</summary>
    private sealed record DirectoryMove(
        RelativePath OldRoot,
        RelativePath NewRoot,
        RelativePath RepresentativeNewPath,
        List<MovePair> Members);

    /// <summary>找到的搬移对：文件级索引 + 目录组。</summary>
    private sealed record MovePairs(
        Dictionary<RelativePath, MovePair> ByNewPath,
        HashSet<RelativePath> DroppedDeletes,
        List<DirectoryMove> DirectoryMoves)
    {
        public int Count => ByNewPath.Count;
    }

    /// <summary>
    /// 第 1 遍：读计划，建两张小索引，算出可以搬移的对。
    /// </summary>
    private static async Task<MovePairs> FindPairsAsync(string planPath, CancellationToken ct)
    {
        var oldDeletes = new Dictionary<RelativePath, OldDelete>();
        var newCopies = new Dictionary<RelativePath, NewCopy>();

        using var reader = PlanReader.Open(planPath);

        await foreach (var item in reader.ReadItemsAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            if (item.Action == SyncAction.DeletePermanent && item.RenameCleanup)
            {
                // 旧路径的删除项。只收一份：同一路径出现两条删除项说明计划本身不自洽。
                oldDeletes[item.RelativePath] = new OldDelete(
                    item.ExpectedTargetFingerprint,
                    item.ExpectedTargetFileId,
                    item.Direction);
            }
            else if (item.Action == SyncAction.Copy && item.MoveSourcePath is { } moveSource)
            {
                newCopies[item.RelativePath] = new NewCopy(
                    moveSource,
                    item.ExpectedSourceFingerprint,
                    item.Direction,
                    item.MoveSourceIsDirectory);
            }
        }

        var byNewPath = new Dictionary<RelativePath, MovePair>();
        var dropped = new HashSet<RelativePath>();
        var claimedOld = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 判定为「这一对不能搬」的新路径（目录改写要靠它判断「这棵树里有成员搬不了」）。
        var rejected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (newPath, copy) in newCopies)
        {
            // 门 1：改名配对成立（复制项带了来源路径），且旧路径确实有一条「改名清理」删除项。
            if (!oldDeletes.TryGetValue(copy.Source, out var old))
            {
                rejected.Add(newPath.Value);
                rejected.Add(copy.Source.Value);
                continue;
            }

            // 门 2（方向）：两边必须指向同一侧 —— 搬移是「目标端内部」的改名。
            if (old.Direction != copy.Direction)
            {
                rejected.Add(newPath.Value);
                rejected.Add(copy.Source.Value);
                continue;
            }

            // 一个旧路径只能被搬走一次（两条复制项认领同一个旧路径 = 计划不自洽，放弃）。
            if (!claimedOld.Add(copy.Source.Value))
            {
                rejected.Add(newPath.Value);
                rejected.Add(copy.Source.Value);
                continue;
            }

            // 门 4：★ 内容同源。两个指纹都必须是完整指纹且值相等。
            //
            // 这一道是**硬门**：不相等就退回「复制 + 永久删」。
            // 因为「改名 + 同时改内容」在指纹级配对上是成立的（配对证明的是「同一份文件换了位置」，
            // 不是「内容相同」）—— 搬过去会让对端旧内容留在新名字下。
            if (!ProvesSameContent(old.Fingerprint, copy.Fingerprint))
            {
                rejected.Add(newPath.Value);
                rejected.Add(copy.Source.Value);
                continue;
            }

            byNewPath[newPath] = new MovePair(copy.Source, newPath, old, copy);
            dropped.Add(copy.Source);
        }

        return new MovePairs(byNewPath, dropped, GroupByDirectory(byNewPath, newCopies, rejected));
    }

    /// <summary>两个指纹能否证明「内容相同」（都是完整指纹且值相等）。</summary>
    private static bool ProvesSameContent(ContentFingerprint? left, ContentFingerprint? right)
    {
        if (left is not { Kind: FingerprintKind.Full } || right is not { Kind: FingerprintKind.Full })
        {
            return false;
        }

        if (string.IsNullOrEmpty(left.Value) || string.IsNullOrEmpty(right.Value))
        {
            return false;
        }

        return string.Equals(left.Value, right.Value, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 目录分组（阶段 2）

    /// <summary>
    /// 按「目录改名的根」把成员分组。
    ///
    /// ### 只收目录配对的成员
    ///
    /// <see cref="SyncPlanItem.MoveSourceIsDirectory"/> 为真表示判定层是按**目录结构签名**
    /// 把整棵树配走的（<c>RenameDetector.TryPairDirectories</c>），子项是它补出来的。
    /// 文件级修改名不会带这个标记。
    ///
    /// ### 根怎么找
    ///
    /// 把旧路径与新路径逐段对齐，第一个不同的段就是被改名的那一段；它之前的公共前缀 + 这一段 = 根，
    /// 且要求**根以下逐段完全一致**（否则那是子项自己挪了位置，不是整棵目录改名）。
    /// 例：<c>photos/2024/a.jpg → pics/2024/a.jpg</c> ⇒ 根 <c>photos</c> → <c>pics</c>。
    ///
    /// ### 整组放弃的条件
    ///
    /// <list type="number">
    /// <item>有任何成员被记进 <paramref name="rejected"/>（指纹对不上 / 方向不同 / 被两条认领）；</item>
    /// <item>两个不同的旧根推算出同一个新根（计划本身不自洽）。</item>
    /// </list>
    ///
    /// **宁可少搬一次，也不能把对端旧内容放到新名字下。**
    /// </summary>
    private static List<DirectoryMove> GroupByDirectory(
        Dictionary<RelativePath, MovePair> byNewPath,
        Dictionary<RelativePath, NewCopy> newCopies,
        HashSet<string> rejected)
    {
        var groups = new Dictionary<RelativePath, (RelativePath NewRoot, List<MovePair> Members)>();

        // 被拒/没能配对的改名复制项，也要算进它所属的目录根：
        // 「目录里有一个成员搬不了」⇒ 整组放弃，而不是把其余成员硬收成目录 Move。
        var poisonedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (newPath, copy) in newCopies)
        {
            if (byNewPath.ContainsKey(newPath))
            {
                continue;
            }

            if (TryFindDirectoryRoot(copy.Source, newPath, out var rejectedOldRoot, out _))
            {
                poisonedRoots.Add(rejectedOldRoot.Value);
            }
        }

        foreach (var pair in byNewPath.Values)
        {
            if (!pair.Copy.IsDirectoryRename)
            {
                continue;
            }

            if (!TryFindDirectoryRoot(pair.OldPath, pair.NewPath, out var oldRoot, out var newRoot))
            {
                continue;
            }

            if (!groups.TryGetValue(oldRoot, out var group))
            {
                group = (newRoot, []);
            }

            group.Members.Add(pair);
            groups[oldRoot] = group;
        }

        var result = new List<DirectoryMove>();

        // 两个不同的旧根推算出同一个新根 ⇒ 两边都不自洽，全放弃（不是先到先得）。
        var newRootCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups.Values)
        {
            newRootCounts[group.NewRoot.Value] = newRootCounts.GetValueOrDefault(group.NewRoot.Value) + 1;
        }

        foreach (var (oldRoot, group) in groups)
        {
            var usable = group.Members.Count > 0
                && !poisonedRoots.Contains(oldRoot.Value)
                && newRootCounts[group.NewRoot.Value] == 1;

            if (usable)
            {
                var memberNewPaths = new HashSet<RelativePath>(group.Members.Select(m => m.NewPath));

                foreach (var pair in group.Members)
                {
                    if (rejected.Contains(pair.OldPath.Value) || rejected.Contains(pair.NewPath.Value))
                    {
                        usable = false;
                        break;
                    }
                }

                // 根之下还有别的文件级搬移对（没被收进本组）⇒ 同样整组放弃，避免「目录搬」
                // 与「文件搬」对同一棵树各说各话。
                if (usable)
                {
                    foreach (var pair in byNewPath.Values)
                    {
                        if (!memberNewPaths.Contains(pair.NewPath)
                            && IsUnder(pair.OldPath, oldRoot))
                        {
                            usable = false;
                            break;
                        }
                    }
                }
            }

            if (!usable)
            {
                continue;
            }

            // 代表 = 新路径最靠前的那一条：同一份计划每次改写出同一个结果（可复现）。
            var representative = group.Members
                .OrderBy(m => m.NewPath.Value, StringComparer.OrdinalIgnoreCase)
                .First();

            result.Add(new DirectoryMove(oldRoot, group.NewRoot, representative.NewPath, group.Members));
        }

        // 按旧根排序：改写结果的顺序要可复现。
        result.Sort((left, right) => string.CompareOrdinal(left.OldRoot.Value, right.OldRoot.Value));
        return result;
    }

    /// <summary>
    /// 一对改名路径能否推出「同一个根目录改成了新根目录」。
    ///
    /// 两侧根以下必须**逐段完全一致**（大小写不敏感，与端点比较规则一致），
    /// 且根不能是公共前缀的末尾（那说明新旧路径完全一样，不是改名）。
    /// </summary>
    private static bool TryFindDirectoryRoot(
        RelativePath oldPath,
        RelativePath newPath,
        out RelativePath oldRoot,
        out RelativePath newRoot)
    {
        oldRoot = default;
        newRoot = default;

        var oldSegments = oldPath.Value.Split(RelativePath.Separator);
        var newSegments = newPath.Value.Split(RelativePath.Separator);

        if (oldSegments.Length == 0 || newSegments.Length == 0)
        {
            return false;
        }

        var common = 0;
        while (common < oldSegments.Length
               && common < newSegments.Length
               && string.Equals(oldSegments[common], newSegments[common], StringComparison.OrdinalIgnoreCase))
        {
            common++;
        }

        // 根目录必须是「第一个不同的段」，两侧都得还有剩余（否则就是同一个路径）。
        if (common >= oldSegments.Length || common >= newSegments.Length)
        {
            return false;
        }

        var oldRest = oldSegments[common..];
        var newRest = newSegments[common..];

        if (oldRest.Length != newRest.Length)
        {
            return false;
        }

        for (var i = 1; i < oldRest.Length; i++)
        {
            if (!string.Equals(oldRest[i], newRest[i], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        oldRoot = RelativePath.FromSegments(oldSegments[..(common + 1)]);
        newRoot = RelativePath.FromSegments(newSegments[..(common + 1)]);
        return true;
    }

    /// <summary>一个成员在目录组里的身份：属于哪个组，以及它是不是模板来源。</summary>
    private sealed class CoalescedMember
    {
        /// <summary>组根（旧路径）。</summary>
        public required RelativePath OldRoot { get; init; }

        /// <summary>这条是不是组代表（只有代表项会被换成目录 Move）。</summary>
        public required bool IsRepresentative { get; init; }

        /// <summary>组代表那条**原复制项**（当模板用；读到之前为 null）。</summary>
        public SyncPlanItem? Template { get; set; }
    }

    /// <summary>为每个目录组算好「成员新路径 → 组身份」的索引。</summary>
    private static Dictionary<RelativePath, CoalescedMember> BuildCoalescedIndex(
        List<DirectoryMove> directoryMoves)
    {
        var index = new Dictionary<RelativePath, CoalescedMember>();

        foreach (var move in directoryMoves)
        {
            foreach (var member in move.Members)
            {
                index[member.NewPath] = new CoalescedMember
                {
                    OldRoot = move.OldRoot,
                    IsRepresentative = member.NewPath == move.RepresentativeNewPath,
                };
            }
        }

        return index;
    }

    /// <summary>
    /// 这条目录项是不是被某个目录组整棵搬「吃掉」的脚手架：
    /// 新根（含子目录）下的 <see cref="SyncAction.CreateDirectory"/>、
    /// 旧根（含子目录）下的 <see cref="SyncAction.DeleteDirectory"/> /
    /// <see cref="SyncAction.DeleteDirectoryPermanent"/>，且方向与组一致。
    /// </summary>
    private static bool IsAbsorbedDirectoryScaffolding(
        SyncPlanItem item,
        List<DirectoryMove> directoryMoves,
        out bool permanentDelete)
    {
        permanentDelete = item.Action == SyncAction.DeleteDirectoryPermanent;

        if (item.Action != SyncAction.CreateDirectory
            && item.Action != SyncAction.DeleteDirectory
            && item.Action != SyncAction.DeleteDirectoryPermanent)
        {
            return false;
        }

        foreach (var move in directoryMoves)
        {
            if (move.Members.Count == 0 || move.Members[0].Copy.Direction != item.Direction)
            {
                continue;
            }

            if (item.Action == SyncAction.CreateDirectory)
            {
                if (item.RelativePath == move.NewRoot || IsUnder(item.RelativePath, move.NewRoot))
                {
                    return true;
                }
            }
            else if (item.RelativePath == move.OldRoot || IsUnder(item.RelativePath, move.OldRoot))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>被目录整棵搬「吃掉」的文件级搬移项数（成员数 − 组数；每组留一条占位）。</summary>
    private static int CoalescedMemberCount(MovePairs pairs) =>
        pairs.DirectoryMoves.Sum(move => move.Members.Count);

    /// <summary>
    /// <paramref name="path"/> 是否在目录 <paramref name="directory"/> 之下（按分隔符边界判，不含自身）。
    /// </summary>
    private static bool IsUnder(RelativePath path, RelativePath directory)
    {
        var dir = directory.Value;

        return path.Value.Length > dir.Length + 1
            && path.Value.StartsWith(dir, StringComparison.OrdinalIgnoreCase)
            && path.Value[dir.Length] == RelativePath.Separator;
    }

    // ---------------------------------------------------------------- 第 2 遍：改写

    /// <summary>把复制项改成搬移项。</summary>
    private static SyncPlanItem ToMoveItem(SyncPlanItem item, MovePair pair)
    {
        return item with
        {
            Action = SyncAction.Move,

            // 目的地就是原复制项的路径（新路径）；来源是旧路径。
            MoveSourcePath = pair.OldPath,

            // 文件级搬移：来源是文件。
            MoveSourceIsDirectory = false,

            // 「要落到新路径的内容」= 原复制项的源端指纹。
            ExpectedSourceFingerprint = pair.Copy.Fingerprint,

            // 「搬之前旧文件得是什么样」= 旧路径的指纹（搬移前要复核它没被改过）。
            ExpectedTargetFingerprint = pair.Old.Fingerprint,
            ExpectedTargetFileId = pair.Old.FileId,

            // 新路径必须不存在（replaceExisting: false，无覆盖）。
            TargetExpectedToExist = false,

            // 搬移不产生回收位置，也不产生冲突副本。
            RecyclePath = null,
            AlternateTargetPath = null,

            // 这条确实是一次「改名清理」的收尾（旧路径的旧副本没了）。
            RenameCleanup = true,

            RetryClass = RetryClass.None,
        };
    }

    /// <summary>
    /// 把组代表那条复制项改成「目录整棵搬」的计划项。
    ///
    /// ### 为什么目录项不携带文件级预期
    ///
    /// 目录没有内容指纹。执行层（<c>Executor.ExecuteDirectoryMoveAsync</c>）只做根级复核：
    /// 源端新根是目录、目标端旧根是目录、目标端新根不存在、搬后新在旧不在；
    /// 成员级配对在改写层（目录组门）就已证明。
    /// </summary>
    private static SyncPlanItem ToDirectoryMoveItem(
        SyncPlanItem item,
        RelativePath oldRoot,
        RelativePath newRoot)
    {
        return item with
        {
            Action = SyncAction.Move,

            // 目的地是**新根目录**（不是那条成员文件）。
            RelativePath = newRoot,
            MoveSourcePath = oldRoot,
            MoveSourceIsDirectory = true,

            ExpectedSourceFingerprint = null,
            ExpectedSourceFileId = null,
            ExpectedSourceLastWriteTimeUtc = null,
            ExpectedLength = 0,
            ExpectedTargetFingerprint = null,
            ExpectedTargetFileId = null,

            // 新根必须不存在（目录搬移没有覆盖语义，端点会拒绝）。
            TargetExpectedToExist = false,

            RecyclePath = null,
            AlternateTargetPath = null,
            RenameCleanup = true,
            RetryClass = RetryClass.None,
        };
    }

    private static void SafeDeleteLocalFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
