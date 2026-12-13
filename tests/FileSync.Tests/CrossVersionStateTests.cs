using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Scans;
using FileSync.Storage.Index;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// 跨版本状态兼容（.NET 8 → .NET 11 迁移，Phase D 的 M4）。
///
/// 夹具 <c>Fixtures/net8-state</c> 由 **.NET 8 构建**真实跑两轮同步产生（不是手写字节）：
/// A 端四个条目（<c>readme.txt</c> / <c>docs/a.txt</c> / <c>docs/b.txt</c> / 空目录 <c>empty</c>），
/// B 端一个条目（<c>only-b.txt</c>，第二轮被改过），最终基线里有两侧并集。
///
/// 为什么必须留这个用例：产品承诺「升级客户端不丢状态」，而「格式没变」这句话
/// 只有拿旧版本真的写出来的字节在新版本上读一遍才算证明。
/// 任何一次存储格式改动，如果忘了保持向后兼容，这里会立刻红。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class CrossVersionStateTests
{
    private static string FixtureRoot => Path.Combine(AppContext.BaseDirectory, "Fixtures", "net8-state");

    private static async Task<List<ScanEntry>> ReadIndexAsync(string path)
    {
        using var reader = ScanIndexReader.Open(path, nameComparison: StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, reader.Header.Version);

        var entries = new List<ScanEntry>();
        await foreach (var entry in reader.ReadEntriesAsync(CancellationToken.None))
        {
            entries.Add(entry);
        }

        // 页校验与 footer 校验在完整枚举后才成立（读完才知道尾部计数对不对）。
        Assert.True(reader.IsVerified, $"索引校验失败：{path}");
        Assert.Equal(reader.FooterEntryCount, entries.Count);
        return entries;
    }

    [Fact]
    public void Fixture_Is_Copied_To_Test_Output()
    {
        Assert.True(Directory.Exists(FixtureRoot), $"夹具目录缺失：{FixtureRoot}");
        Assert.True(File.Exists(Path.Combine(FixtureRoot, "snapshots", "base.idx")));
        Assert.True(File.Exists(Path.Combine(FixtureRoot, "journal", "state.log")));
    }

    [Fact]
    public async Task Net11_Reads_Net8_Base_Index_With_All_Entries()
    {
        var entries = await ReadIndexAsync(Path.Combine(FixtureRoot, "snapshots", "base.idx"));

        var paths = entries.Select(e => e.Path.Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("readme.txt", paths);
        Assert.Contains("docs", paths);
        Assert.Contains("docs/a.txt", paths);
        Assert.Contains("docs/b.txt", paths);
        Assert.Contains("empty", paths);

        // 目录条目类型必须是目录：基线的目录模型（T1.4）在旧字节里也要还原得出来。
        var empty = entries.Single(e => e.Path.Value == "empty");
        Assert.Equal(EntryKind.Directory, empty.Kind);

        // 内容长度与旧版本一致（回归点：长度字段的位置/宽度不能漂移）。
        var a = entries.Single(e => e.Path.Value == "docs/a.txt");
        Assert.Equal(5, a.Length);
    }

    [Fact]
    public async Task Net11_Reads_Net8_Scan_Indexes()
    {
        var scanFiles = Directory
            .EnumerateFiles(Path.Combine(FixtureRoot, "scans"), "*.idx", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.Equal(4, scanFiles.Count);

        var total = 0;
        foreach (var file in scanFiles)
        {
            var entries = await ReadIndexAsync(file);
            Assert.NotEmpty(entries);
            total += entries.Count;
        }

        // 四份扫描索引合计至少覆盖两侧并集的 6 个条目。
        Assert.True(total >= 6, $"扫描索引条目合计 {total}，少于预期。");
    }

    [Fact]
    public async Task Net11_Replays_Net8_Journal()
    {
        var store = new JournalStateStore(Path.Combine(FixtureRoot, "journal", "state.log"));

        var records = new List<long>();
        await foreach (var record in store.ReplayAsync(0, CancellationToken.None))
        {
            records.Add(record.Sequence);
        }

        // 两轮同步的提交记录（目标已提交 / 基线推进等）必须能完整回放，
        // 且 CRC 全部通过——半条或损坏记录会让 ReplayAsync 抛异常。
        Assert.True(records.Count >= 4, $"journal 只回放出 {records.Count} 条记录。");
        Assert.Equal(records.Count, records.Distinct().Count());
        Assert.True(records.SequenceEqual(records.OrderBy(s => s)));
    }
}
