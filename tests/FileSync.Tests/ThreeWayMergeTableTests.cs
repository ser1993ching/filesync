using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Merge;
using FileSync.Core.Model;

namespace FileSync.Tests;

/// <summary>
/// 三方判定表的全覆盖单测（v3 同步引擎 §5）。
/// 每一行都直接对应规范判定表的一行。
/// </summary>
public class ThreeWayMergeTableTests
{
    [Theory]
    // Base 不存在
    [InlineData(null, "h1", null, SyncDecision.CreateOnB)]
    [InlineData(null, null, "h1", SyncDecision.CreateOnA)]
    [InlineData(null, "h1", "h1", SyncDecision.AdoptAsBase)]
    [InlineData(null, "h1", "h2", SyncDecision.KeepBothConflict)]
    [InlineData(null, null, null, SyncDecision.NoAction)]
    // Base 存在
    [InlineData("base", "base", "h2", SyncDecision.UpdateOnA)]
    [InlineData("base", "h2", "base", SyncDecision.UpdateOnB)]
    [InlineData("base", "h1", "h1", SyncDecision.AdoptAsBase)]
    [InlineData("base", "h1", "h2", SyncDecision.KeepBothConflict)]
    [InlineData("base", null, "base", SyncDecision.DeleteOnB)]
    [InlineData("base", "base", null, SyncDecision.DeleteOnA)]
    [InlineData("base", null, "h2", SyncDecision.DeleteModifyConflict)]
    [InlineData("base", "h2", null, SyncDecision.DeleteModifyConflict)]
    [InlineData("base", null, null, SyncDecision.DeleteBoth)]
    [InlineData("base", "base", "base", SyncDecision.NoAction)]
    public void Decision_Table_Maps_To_Expected_Result(
        string? baseHash,
        string? aHash,
        string? bHash,
        SyncDecision expected)
    {
        var result = ThreeWayMerge.Decide(BuildState(baseHash, aHash, bHash));

        Assert.Equal(expected, result.Decision);
        Assert.NotEqual(string.Empty, result.Reason);
    }

    [Fact]
    public void Delete_Decisions_Are_Marked_Destructive()
    {
        Assert.True(ThreeWayMerge.Decide(BuildState("base", null, "base")).IsDestructive);
        Assert.True(ThreeWayMerge.Decide(BuildState("base", "base", null)).IsDestructive);
        Assert.True(ThreeWayMerge.Decide(BuildState("base", null, null)).IsDestructive);

        Assert.False(ThreeWayMerge.Decide(BuildState("base", "h1", "base")).IsDestructive);
    }

    [Fact]
    public void Conflict_Decisions_Require_Keeping_Both_Versions()
    {
        Assert.True(ThreeWayMerge.Decide(BuildState("base", "h1", "h2")).RequiresConflictCopy);
        Assert.True(ThreeWayMerge.Decide(BuildState("base", null, "h2")).RequiresConflictCopy);
        Assert.True(ThreeWayMerge.Decide(BuildState(null, "h1", "h2")).RequiresConflictCopy);
    }

    [Fact]
    public void Incomplete_Scan_Never_Produces_A_Delete()
    {
        var state = BuildState("base", null, "base") with
        {
            A = Observation(false, null, ObservationConfidence.Incomplete),
        };

        var result = ThreeWayMerge.Decide(state);

        Assert.Equal(SyncDecision.Unknown, result.Decision);
        Assert.False(result.IsDestructive);
    }

    [Fact]
    public void Unavailable_Side_Never_Produces_A_Delete()
    {
        var state = BuildState("base", null, "base") with
        {
            B = Observation(false, null, ObservationConfidence.Unavailable),
        };

        Assert.Equal(SyncDecision.Unknown, ThreeWayMerge.Decide(state).Decision);
    }

    [Fact]
    public void Missing_Full_Fingerprint_Produces_Unknown_Instead_Of_Guessing()
    {
        // Base 存在、A 与 B 都存在，但 B 没有完整指纹 → 无法证明是否变化。
        var state = BuildState("base", "h1", "h1") with
        {
            B = Observation(true, null, ObservationConfidence.Complete),
        };

        var result = ThreeWayMerge.Decide(state);

        Assert.Equal(SyncDecision.Unknown, result.Decision);
    }

    [Fact]
    public void Metadata_Only_Fingerprint_Is_Not_Enough_To_Prove_Content()
    {
        var state = BuildState("base", "h1", "h2") with
        {
            A = new SideObservation
            {
                Confidence = ObservationConfidence.Complete,
                Exists = true,
                Fingerprint = ContentFingerprint.Metadata(100),
            },
        };

        Assert.Equal(SyncDecision.Unknown, ThreeWayMerge.Decide(state).Decision);
    }

    [Fact]
    public void Name_Conflict_Stops_Automatic_Writing()
    {
        var state = BuildState("base", "h1", "h2") with { HasNameConflict = true };

        var result = ThreeWayMerge.Decide(state);

        Assert.Equal(SyncDecision.Unknown, result.Decision);
        Assert.False(result.IsDestructive);
    }

    [Fact]
    public void Decision_Is_Deterministic()
    {
        var state = BuildState("base", "h1", "h2");

        var first = ThreeWayMerge.Decide(state);
        var second = ThreeWayMerge.Decide(state);

        Assert.Equal(first.Decision, second.Decision);
        Assert.Equal(first.Reason, second.Reason);
    }

    private static PathState BuildState(string? baseHash, string? aHash, string? bHash) => new()
    {
        Path = RelativePath.Parse("dir/file.txt"),
        A = Observation(aHash is not null, aHash),
        B = Observation(bHash is not null, bHash),
        Base = baseHash is null
            ? null
            : new BaseEntry
            {
                Path = RelativePath.Parse("dir/file.txt"),
                Kind = EntryKind.File,
                Fingerprint = ContentFingerprint.Full(baseHash, 100),
                Length = 100,
            },
    };

    private static SideObservation Observation(bool exists, string? hash, ObservationConfidence confidence = ObservationConfidence.Complete) => new()
    {
        Confidence = confidence,
        Exists = exists,
        Length = 100,
        Fingerprint = hash is null ? null : ContentFingerprint.Full(hash, 100),
    };
}
