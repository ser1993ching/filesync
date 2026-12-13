using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Model;
using FileSync.Engine.State;

namespace FileSync.Tests;

/// <summary>
/// 连续永久失败台账的单元测试（WORKLOG §21.3 遗留债的实现侧）。
///
/// 这个台账解决的是一句具体的抱怨：「永久失败的目录删除项会在每轮重复出现在计划里」。
/// 因此测试只钉三件事：计数怎么涨、什么时候降级、怎么清账。
/// </summary>
public sealed class PermanentFailureLedgerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "filesync-ledger-" + Guid.NewGuid().ToString("N"));

    public PermanentFailureLedgerTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        GC.SuppressFinalize(this);
    }

    private string PathIn(string name) => Path.Combine(_root, name);

    [Fact]
    public void 台账_记录永久失败_连续计数递增且保留首次时间()
    {
        var ledger = new PermanentFailureLedger(PathIn("failures.json"));
        var key = PermanentFailureLedger.KeyOf("b", SyncAction.DeleteDirectory, "docs/old");

        var first = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        ledger.Record(key, EndpointErrorKind.PermanentIo, "目录非空", first);
        ledger.Record(key, EndpointErrorKind.PermanentIo, "目录非空", first.AddHours(1));

        var entry = ledger.Entries[key];
        Assert.Equal(2, entry.Count);
        Assert.Equal(first, entry.FirstFailedAtUtc);
        Assert.Equal(first.AddHours(1), entry.LastFailedAtUtc);
        Assert.Equal("PermanentIo", entry.LastErrorKind);
    }

    [Fact]
    public void 台账_成功一次即清零_连续计数不再累积()
    {
        var ledger = new PermanentFailureLedger(PathIn("failures.json"));
        var key = PermanentFailureLedger.KeyOf("b", SyncAction.DeleteDirectory, "docs/old");

        ledger.Record(key, EndpointErrorKind.PermanentIo, "目录非空", DateTimeOffset.UtcNow);
        ledger.Record(key, EndpointErrorKind.PermanentIo, "目录非空", DateTimeOffset.UtcNow);

        Assert.True(ledger.Clear(key));
        Assert.Empty(ledger.Entries);

        // 清零后再失败一次，计数从 1 重新开始（不是接着 3 算）。
        ledger.Record(key, EndpointErrorKind.PermanentIo, "目录非空", DateTimeOffset.UtcNow);
        Assert.Equal(1, ledger.Entries[key].Count);
    }

    [Fact]
    public void 台账_连续失败达到阈值_该键被抑制()
    {
        var ledger = new PermanentFailureLedger(PathIn("failures.json"));
        var key = PermanentFailureLedger.KeyOf("b", SyncAction.DeleteDirectory, "docs/old");

        ledger.Record(key, EndpointErrorKind.PermanentIo, "目录非空", DateTimeOffset.UtcNow);
        ledger.Record(key, EndpointErrorKind.PermanentIo, "目录非空", DateTimeOffset.UtcNow);

        Assert.Empty(ledger.GetSuppressedKeys(PermanentFailureLedger.DefaultMaxConsecutiveFailures));

        ledger.Record(key, EndpointErrorKind.PermanentIo, "目录非空", DateTimeOffset.UtcNow);

        var suppressed = ledger.GetSuppressedKeys(PermanentFailureLedger.DefaultMaxConsecutiveFailures);
        Assert.Contains(key, suppressed);
    }

    [Fact]
    public void 台账_不同侧或不同动作_互不干扰()
    {
        var ledger = new PermanentFailureLedger(PathIn("failures.json"));
        var now = DateTimeOffset.UtcNow;

        var bDelete = PermanentFailureLedger.KeyOf("b", SyncAction.DeleteDirectory, "docs/old");
        var aDelete = PermanentFailureLedger.KeyOf("a", SyncAction.DeleteDirectory, "docs/old");
        var bCopy = PermanentFailureLedger.KeyOf("b", SyncAction.Copy, "docs/old");

        for (var index = 0; index < 3; index++)
        {
            ledger.Record(bDelete, EndpointErrorKind.PermanentIo, "目录非空", now);
        }

        var suppressed = ledger.GetSuppressedKeys(PermanentFailureLedger.DefaultMaxConsecutiveFailures);

        Assert.Contains(bDelete, suppressed);
        Assert.DoesNotContain(aDelete, suppressed);
        Assert.DoesNotContain(bCopy, suppressed);
    }

    [Fact]
    public void 台账_落盘后重读_内容一致()
    {
        var path = PathIn("failures.json");
        var key = PermanentFailureLedger.KeyOf("b", SyncAction.DeleteDirectory, "docs/old");

        var ledger = new PermanentFailureLedger(path);
        ledger.Record(key, EndpointErrorKind.PermanentIo, "目录非空", DateTimeOffset.UtcNow);
        ledger.Save();

        var reopened = new PermanentFailureLedger(path);

        Assert.True(reopened.Entries.TryGetValue(key, out var entry));
        Assert.Equal(1, entry.Count);
        Assert.Equal("目录非空", entry.LastMessage);
    }

    [Fact]
    public void 台账_人工清账_计数归零且落盘()
    {
        var path = PathIn("failures.json");
        var key = PermanentFailureLedger.KeyOf("b", SyncAction.DeleteDirectory, "docs/old");

        var ledger = new PermanentFailureLedger(path);
        ledger.Record(key, EndpointErrorKind.PermanentIo, "目录非空", DateTimeOffset.UtcNow);
        ledger.Save();

        Assert.True(ledger.ClearAndSave(key));
        Assert.Empty(new PermanentFailureLedger(path).Entries);
    }

    [Fact]
    public void 台账_文件损坏_按空台账处理不抛异常()
    {
        var path = PathIn("failures.json");
        File.WriteAllText(path, "{ 这不是合法 JSON");

        var ledger = new PermanentFailureLedger(path);

        // 宁可多试几次：台账坏了就把用户路径判成"需人工处理"比"再也不重试"更糟。
        Assert.Empty(ledger.Entries);
        Assert.Empty(ledger.GetSuppressedKeys(PermanentFailureLedger.DefaultMaxConsecutiveFailures));
    }

    [Fact]
    public void 台账_键格式_侧与动作都参与()
    {
        Assert.Equal(
            "b|DeleteDirectory|docs/old",
            PermanentFailureLedger.KeyOf("b", SyncAction.DeleteDirectory, "docs/old"));

        // 计划项的侧口径必须与执行器一致（ToB → b，其余 → a）。
        Assert.Equal("b", PermanentFailureLedger.SideOf(PlanDirection.ToB));
        Assert.Equal("a", PermanentFailureLedger.SideOf(PlanDirection.ToA));
        Assert.Equal("a", PermanentFailureLedger.SideOf(PlanDirection.None));
    }
}
