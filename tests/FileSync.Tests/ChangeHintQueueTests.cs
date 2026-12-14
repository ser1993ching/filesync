using FileSync.Abstractions.Changes;
using FileSync.Abstractions.Paths;

namespace FileSync.Tests;

/// <summary>
/// 变化提示的有界队列（阶段 3 T3.1）。
///
/// 这些断言守的是一条纪律：**事件可以丢，但「丢了」这件事必须变成看得见的信号**。
/// 队列溢出如果被静默处理，上层就会以为「外面没变化」→ 永远不做全量对账 → 变更永久漏掉。
/// </summary>
public sealed class ChangeHintQueueTests
{
    [Fact]
    public void 未满时按序出入队()
    {
        var queue = new ChangeHintQueue(capacity: 4);

        Assert.True(queue.TryEnqueue(Hint(ChangeHintKind.Created, "a.txt")));
        Assert.True(queue.TryEnqueue(Hint(ChangeHintKind.Changed, "b.txt")));

        Assert.Equal(2, queue.Count);
        Assert.True(queue.TryDequeue(out var first));
        Assert.Equal(ChangeHintKind.Created, first!.Kind);
        Assert.True(queue.TryDequeue(out var second));
        Assert.Equal(ChangeHintKind.Changed, second!.Kind);
        Assert.False(queue.TryDequeue(out _));
    }

    [Fact]
    public void 队列满时入队失败_并记下溢出()
    {
        var queue = new ChangeHintQueue(capacity: 1);

        Assert.True(queue.TryEnqueue(Hint(ChangeHintKind.Created, "a.txt")));
        Assert.False(queue.TryEnqueue(Hint(ChangeHintKind.Created, "b.txt")));

        Assert.Equal(1, queue.DroppedCount);
        Assert.True(queue.IsOverflowed);
    }

    [Fact]
    public void 溢出提示优先于队列里已有的提示()
    {
        var queue = new ChangeHintQueue(capacity: 1, source: "fsw");

        queue.TryEnqueue(Hint(ChangeHintKind.Created, "a.txt"));
        queue.TryEnqueue(Hint(ChangeHintKind.Created, "b.txt"));

        Assert.True(queue.TryDequeue(out var overflow));
        Assert.Equal(ChangeHintKind.Overflow, overflow!.Kind);

        // 溢出的含义是「必须对账」——上层据此强制全量扫描。
        Assert.True(overflow.RequiresReconcile);
        Assert.Equal("fsw", overflow.Source);

        // 队列里原本那条仍然在（没有被溢出提示顶掉）。
        Assert.True(queue.TryDequeue(out var kept));
        Assert.Equal(ChangeHintKind.Created, kept!.Kind);
        Assert.Equal("a.txt", kept.Path.Value);
    }

    [Fact]
    public void 溢出状态被消费后清掉_但累计丢弃数不回头()
    {
        var queue = new ChangeHintQueue(capacity: 1);

        queue.TryEnqueue(Hint(ChangeHintKind.Created, "a.txt"));
        queue.TryEnqueue(Hint(ChangeHintKind.Created, "b.txt"));

        Assert.True(queue.TryDequeue(out var overflow));
        Assert.Equal(ChangeHintKind.Overflow, overflow!.Kind);

        Assert.False(queue.IsOverflowed);
        Assert.Equal(1, queue.DroppedCount);
    }

    [Fact]
    public void 容量至少为1()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ChangeHintQueue(capacity: 0));
    }

    private static ChangeHint Hint(ChangeHintKind kind, string path) => new()
    {
        Kind = kind,
        Path = RelativePath.TryCreate(path, out var relative) ? relative : RelativePath.Root,
        Source = "fsw",
        ObservedAtUtc = DateTimeOffset.UtcNow,
    };
}
