using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Merge;
using FileSync.Core.Model;

namespace FileSync.Tests;

/// <summary>
/// 三方状态机的随机模型测试（v3 测试策略 §1.2）。
///
/// 用固定种子生成随机的 A/B 操作序列（创建、修改、删除），逐步应用判定表并核对不变量。
/// 种子与步骤序号会出现在失败信息里，保证可复现。
/// </summary>
public class ThreeWayMergeModelTests
{
    private const int SeedCount = 200;
    private const int StepsPerSeed = 60;
    private const string Tombstone = "<deleted>";

    [Fact]
    public void Random_Sequences_Preserve_Data_Safety_Invariants()
    {
        var seenDecisions = new HashSet<SyncDecision>();

        for (var seed = 0; seed < SeedCount; seed++)
        {
            var model = new SyncModel();
            var random = new Random(seed);

            for (var step = 0; step < StepsPerSeed; step++)
            {
                var path = $"file-{random.Next(4)}";
                Mutate(random, model, path);

                // 随机把某一侧的本轮观察降级为不完整，制造 Unknown 判定。
                var degraded = random.Next(8) == 0
                    ? (random.Next(2) == 0 ? Side.A : Side.B)
                    : Side.None;

                var before = LiveContents(model, path);
                var result = ApplyMerge(model, path, degraded);
                var after = ReachableContents(model, path);

                seenDecisions.Add(result.Decision);

                var missing = before.Where(h => !after.Contains(h)).ToArray();
                Assert.True(
                    missing.Length == 0,
                    $"seed={seed} step={step} path={path}: 内容丢失 {string.Join(",", missing)}（判定 {result.Decision}: {result.Reason}）");

                AssertConverged(model, path, result, seed, step);
                AssertBaseIsConsistent(model, path, result, seed, step);
            }
        }

        // 模型必须真的走遍判定表，否则随机测试没有覆盖价值。
        SyncDecision[] required =
        [
            SyncDecision.NoAction,
            SyncDecision.CreateOnA,
            SyncDecision.CreateOnB,
            SyncDecision.UpdateOnA,
            SyncDecision.UpdateOnB,
            SyncDecision.AdoptAsBase,
            SyncDecision.KeepBothConflict,
            SyncDecision.DeleteOnA,
            SyncDecision.DeleteOnB,
            SyncDecision.DeleteBoth,
            SyncDecision.DeleteModifyConflict,
            SyncDecision.Unknown,
        ];

        var uncovered = required.Where(d => !seenDecisions.Contains(d)).ToArray();
        Assert.True(uncovered.Length == 0, $"随机序列未覆盖判定: {string.Join(", ", uncovered)}");
    }

    [Fact]
    public void Random_Sequences_Never_Delete_From_Incomplete_Observations()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var model = new SyncModel();
            var random = new Random(seed);

            for (var step = 0; step < StepsPerSeed; step++)
            {
                var path = $"file-{random.Next(4)}";
                Mutate(random, model, path);

                // 随机把某一侧的本轮观察降级为不完整。
                var degraded = random.Next(6) == 0
                    ? (random.Next(2) == 0 ? Side.A : Side.B)
                    : Side.None;

                var state = BuildState(model, path, degraded);
                var result = ThreeWayMerge.Decide(state);

                if (degraded != Side.None)
                {
                    var deletedSideGone = (degraded == Side.A && !model.A.ContainsKey(path))
                        || (degraded == Side.B && !model.B.ContainsKey(path));

                    if (deletedSideGone)
                    {
                        Assert.False(
                            result.IsDestructive,
                            $"seed={seed} step={step}: 观察不完整却产生了破坏性判定 {result.Decision}");
                    }
                }
            }
        }
    }

    // ---------------------------------------------------------------- 模型

    private enum Side
    {
        None,
        A,
        B,
    }

    private sealed class SyncModel
    {
        private int _contentCounter;

        public Dictionary<string, string> Base { get; } = new();

        public Dictionary<string, string> A { get; } = new();

        public Dictionary<string, string> B { get; } = new();

        /// <summary>回收区：被覆盖或删除的旧版本。</summary>
        public Dictionary<string, string> RecycleBin { get; } = new();

        /// <summary>冲突副本：KeepBoth 保留的双方版本。</summary>
        public Dictionary<string, string> ConflictCopies { get; } = new();

        /// <summary>存在未解决冲突的路径。</summary>
        public HashSet<string> PendingConflicts { get; } = new();

        public string NewContent() => $"content-{_contentCounter++}";
    }

    private static void Mutate(Random random, SyncModel model, string path)
    {
        var aAction = random.Next(10);
        if (aAction < 3)
        {
            model.A[path] = model.NewContent();
        }
        else if (aAction == 3)
        {
            model.A.Remove(path);
        }

        var bAction = random.Next(10);
        if (bAction < 3)
        {
            model.B[path] = model.NewContent();
        }
        else if (bAction == 3)
        {
            model.B.Remove(path);
        }

        // 偶尔让两侧内容相同（模拟复制或同一工具写入同一份内容），
        // 否则"两端内容相同"这一类判定永远不会被触发。
        if (random.Next(6) == 0
            && model.A.TryGetValue(path, out var shared)
            && model.B.TryGetValue(path, out _))
        {
            model.B[path] = shared;
        }
    }

    private static MergeResult ApplyMerge(SyncModel model, string path, Side degraded)
    {
        var result = ThreeWayMerge.Decide(BuildState(model, path, degraded));

        switch (result.Decision)
        {
            case SyncDecision.CreateOnB:
            case SyncDecision.UpdateOnB:
                if (model.B.TryGetValue(path, out var oldB))
                {
                    model.RecycleBin[$"{path}#replaced"] = oldB;
                }

                model.B[path] = model.A[path];
                model.Base[path] = model.A[path];
                model.PendingConflicts.Remove(path);
                break;

            case SyncDecision.CreateOnA:
            case SyncDecision.UpdateOnA:
                if (model.A.TryGetValue(path, out var oldA))
                {
                    model.RecycleBin[$"{path}#replaced"] = oldA;
                }

                model.A[path] = model.B[path];
                model.Base[path] = model.B[path];
                model.PendingConflicts.Remove(path);
                break;

            case SyncDecision.AdoptAsBase:
                model.Base[path] = model.A[path];
                model.PendingConflicts.Remove(path);
                break;

            case SyncDecision.DeleteOnB:
                model.RecycleBin[path] = model.B[path];
                model.B.Remove(path);
                model.Base[path] = Tombstone;
                model.PendingConflicts.Remove(path);
                break;

            case SyncDecision.DeleteOnA:
                model.RecycleBin[path] = model.A[path];
                model.A.Remove(path);
                model.Base[path] = Tombstone;
                model.PendingConflicts.Remove(path);
                break;

            case SyncDecision.DeleteBoth:
                if (model.A.TryGetValue(path, out var bothA))
                {
                    model.RecycleBin[$"{path}#a"] = bothA;
                }

                if (model.B.TryGetValue(path, out var bothB))
                {
                    model.RecycleBin[$"{path}#b"] = bothB;
                }

                model.A.Remove(path);
                model.B.Remove(path);
                model.Base[path] = Tombstone;
                model.PendingConflicts.Remove(path);
                break;

            case SyncDecision.KeepBothConflict:
                model.ConflictCopies[$"{path}#conflict"] = model.A[path];
                model.ConflictCopies[$"{path}#conflict-b"] = model.B[path];
                model.PendingConflicts.Add(path);
                break;

            case SyncDecision.DeleteModifyConflict:
                model.PendingConflicts.Add(path);
                break;

            case SyncDecision.Unknown:
                break;
        }

        return result;
    }

    private static PathState BuildState(SyncModel model, string path, Side degraded)
    {
        var aObservation = Observation(model.A, path, degraded == Side.A);
        var bObservation = Observation(model.B, path, degraded == Side.B);

        BaseEntry? baseEntry = null;
        if (model.Base.TryGetValue(path, out var baseHash))
        {
            baseEntry = new BaseEntry
            {
                Path = RelativePath.Parse(path),
                Kind = EntryKind.File,
                IsTombstone = baseHash == Tombstone,
                Fingerprint = baseHash == Tombstone ? null : ContentFingerprint.Full(baseHash, 100),
                Length = 100,
            };
        }

        return new PathState
        {
            Path = RelativePath.Parse(path),
            A = aObservation,
            B = bObservation,
            Base = baseEntry,
        };
    }

    private static SideObservation Observation(Dictionary<string, string> side, string path, bool degraded) => new()
    {
        Confidence = degraded ? ObservationConfidence.Incomplete : ObservationConfidence.Complete,
        Exists = side.TryGetValue(path, out var hash),
        Length = 100,
        Fingerprint = side.TryGetValue(path, out var content) ? ContentFingerprint.Full(content, 100) : null,
    };

    // ---------------------------------------------------------------- 不变量

    private static void AssertConverged(SyncModel model, string path, MergeResult result, int seed, int step)
    {
        if (result.IsUnknown || result.RequiresConflictCopy)
        {
            return;
        }

        if (!model.A.TryGetValue(path, out var a) || !model.B.TryGetValue(path, out var b))
        {
            return;
        }

        Assert.True(
            a == b,
            $"seed={seed} step={step} path={path}: 无冲突却未收敛（A='{a}', B='{b}'，判定 {result.Decision}）");
    }

    private static void AssertBaseIsConsistent(SyncModel model, string path, MergeResult result, int seed, int step)
    {
        // Base 只指向已完成并校验的状态。判定为 Unknown 或存在未解决冲突时，
        // Base 允许停留在上一次确认收敛的状态上——用户的后续改动尚未被处理。
        if (result.IsUnknown || result.RequiresConflictCopy)
        {
            return;
        }

        if (!model.Base.TryGetValue(path, out var baseHash) || baseHash == Tombstone)
        {
            return;
        }

        Assert.True(model.A.TryGetValue(path, out var a) && a == baseHash,
            $"seed={seed} step={step} path={path}: Base 指向 '{baseHash}' 但 A 为 '{(model.A.TryGetValue(path, out var av) ? av : "<缺失>")}'（判定 {result.Decision}）");

        Assert.True(model.B.TryGetValue(path, out var b) && b == baseHash,
            $"seed={seed} step={step} path={path}: Base 指向 '{baseHash}' 但 B 为 '{(model.B.TryGetValue(path, out var bv) ? bv : "<缺失>")}'（判定 {result.Decision}）");
    }

    private static HashSet<string> LiveContents(SyncModel model, string path)
    {
        var contents = new HashSet<string>(StringComparer.Ordinal);
        if (model.A.TryGetValue(path, out var a))
        {
            contents.Add(a);
        }

        if (model.B.TryGetValue(path, out var b))
        {
            contents.Add(b);
        }

        return contents;
    }

    private static HashSet<string> ReachableContents(SyncModel model, string path)
    {
        var contents = new HashSet<string>(StringComparer.Ordinal);

        if (model.A.TryGetValue(path, out var a))
        {
            contents.Add(a);
        }

        if (model.B.TryGetValue(path, out var b))
        {
            contents.Add(b);
        }

        foreach (var (key, value) in model.RecycleBin)
        {
            if (key.StartsWith(path, StringComparison.Ordinal))
            {
                contents.Add(value);
            }
        }

        foreach (var (key, value) in model.ConflictCopies)
        {
            if (key.StartsWith(path, StringComparison.Ordinal))
            {
                contents.Add(value);
            }
        }

        return contents;
    }
}
