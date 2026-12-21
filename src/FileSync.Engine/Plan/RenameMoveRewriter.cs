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

    /// <summary>合成成「原地搬名」的项数。</summary>
    public required int MoveCount { get; init; }

    /// <summary>被丢掉的旧路径删除项数（每对丢一个）。</summary>
    public required int RemovedDeleteCount { get; init; }

    /// <summary>被丢掉的旧路径**永久**删除项数（每对丢一个）。</summary>
    public required int RemovedPermanentDeleteCount { get; init; }

    /// <summary>被改成 Move 的复制项数（每对一个）。</summary>
    public required int ConvertedCopyCount { get; init; }

    /// <summary>没改写（没有可搬移的对）。</summary>
    public static RenameMoveRewriteResult Unchanged { get; } = new()
    {
        Changed = false,
        MoveCount = 0,
        RemovedDeleteCount = 0,
        RemovedPermanentDeleteCount = 0,
        ConvertedCopyCount = 0,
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
/// ### 四道硬门（缺一不可）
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
/// ### 任何一条不满足 → 退回今天的 Copy + DeletePermanent
///
/// **不得静默降级**：不满足就是「不做搬移」，计划保持原样（复制 + 永久删），
/// 执行层完全看不到「搬移」这个动作。
///
/// ### 内存上限
///
/// 两张小索引，条目数 = 改名对数（&lt;= <c>RenameDetector.MaxTrackedEntries</c> = 10 万），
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

        if (pairs.Count == 0)
        {
            return RenameMoveRewriteResult.Unchanged;
        }

        var stagingPath = planPath + StagingSuffix;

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

                    if (pairs.DroppedDeletes.Contains(item.RelativePath))
                    {
                        // 这条删除被搬移取代了：丢掉（搬移会把旧路径改名到新路径）。
                        continue;
                    }

                    if (pairs.ByNewPath.TryGetValue(item.RelativePath, out var pair))
                    {
                        await writer.WriteAsync(ToMoveItem(item, pair), ct).ConfigureAwait(false);
                        continue;
                    }

                    await writer.WriteAsync(item, ct).ConfigureAwait(false);
                }

                await writer.CompleteAsync(ct).ConfigureAwait(false);
            }

            await AtomicFileReplace.MoveAsync(stagingPath, planPath, overwrite: true, ct).ConfigureAwait(false);

            return new RenameMoveRewriteResult
            {
                Changed = true,
                MoveCount = pairs.ByNewPath.Count,
                RemovedDeleteCount = pairs.DroppedDeletes.Count,
                RemovedPermanentDeleteCount = pairs.DroppedDeletes.Count,
                ConvertedCopyCount = pairs.ByNewPath.Count,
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
        PlanDirection Direction);

    /// <summary>一对搬移：旧路径 → 新路径。</summary>
    private sealed record MovePair(
        RelativePath OldPath,
        RelativePath NewPath,
        OldDelete Old,
        NewCopy Copy);

    /// <summary>找到的搬移对（两张索引：按新路径查 / 按旧路径查）。</summary>
    private sealed record MovePairs(
        Dictionary<RelativePath, MovePair> ByNewPath,
        HashSet<RelativePath> DroppedDeletes)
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
                    item.Direction);
            }
        }

        var byNewPath = new Dictionary<RelativePath, MovePair>();
        var dropped = new HashSet<RelativePath>();
        var claimedOld = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (newPath, copy) in newCopies)
        {
            // 门 1：改名配对成立（复制项带了来源路径），且旧路径确实有一条「改名清理」删除项。
            if (!oldDeletes.TryGetValue(copy.Source, out var old))
            {
                continue;
            }

            // 门 2（方向）：两边必须指向同一侧 —— 搬移是「目标端内部」的改名。
            if (old.Direction != copy.Direction)
            {
                continue;
            }

            // 一个旧路径只能被搬走一次（两条复制项认领同一个旧路径 = 计划不自洽，放弃）。
            if (!claimedOld.Add(copy.Source.Value))
            {
                continue;
            }

            // 门 4：★ 内容同源。两个指纹都必须是完整指纹且值相等。
            //
            // 这一道是**硬门**：不相等就退回「复制 + 永久删」。
            // 因为「改名 + 同时改内容」在指纹级配对上是成立的（配对证明的是「同一份文件换了位置」，
            // 不是「内容相同」）—— 搬过去会让对端旧内容留在新名字下。
            if (!ProvesSameContent(old.Fingerprint, copy.Fingerprint))
            {
                continue;
            }

            byNewPath[newPath] = new MovePair(copy.Source, newPath, old, copy);
            dropped.Add(copy.Source);
        }

        return new MovePairs(byNewPath, dropped);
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

    // ---------------------------------------------------------------- 第 2 遍：改写

    /// <summary>把复制项改成搬移项。</summary>
    private static SyncPlanItem ToMoveItem(SyncPlanItem item, MovePair pair)
    {
        return item with
        {
            Action = SyncAction.Move,

            // 目的地就是原复制项的路径（新路径）；来源是旧路径。
            MoveSourcePath = pair.OldPath,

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
