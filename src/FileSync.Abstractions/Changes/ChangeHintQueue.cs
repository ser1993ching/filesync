namespace FileSync.Abstractions.Changes;

/// <summary>
/// 变化提示的**有界队列**（阶段 3 T3.1）。
///
/// 为什么必须有界：变化提示由内核/网络事件的回调线程产生，
/// 而消费端（对账调度）可能正忙着跑一轮扫描。队列无界 = 内存被事件洪水撑爆，
/// 与本项目的低内存预算（稳态 Working Set &lt; 40 MB）直接冲突。
///
/// 溢出**不许静默**：队列满时后来的提示进不来，
/// 这个事实必须变成一条 <see cref="ChangeHintKind.Overflow"/> 提示
/// （<see cref="ChangeHint.RequiresReconcile"/> 为真），由上层置「需要对账」标记。
/// 丢事件可以，**假装没丢不行**（docs/优化方案-USN与内存.md §8）。
///
/// 溢出提示**优先于**队列里已有的提示：它的含义是「我们可能漏了别的」，
/// 比任何单条事件都重要，必须先让上层知道。
/// </summary>
public sealed class ChangeHintQueue
{
    private readonly Queue<ChangeHint> _items = new();

    private readonly object _gate = new();

    private bool _overflowed;

    private int _droppedCount;

    /// <summary>建队列。</summary>
    /// <param name="capacity">容量（至少 1）。</param>
    /// <param name="source">提示来源标识（写进溢出提示，便于上层说清是哪一路溢出了）。</param>
    public ChangeHintQueue(int capacity, string source = "Unknown")
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentException.ThrowIfNullOrEmpty(source);

        Capacity = capacity;
        Source = source;
    }

    /// <summary>容量上限。</summary>
    public int Capacity { get; }

    /// <summary>提示来源标识。</summary>
    public string Source { get; }

    /// <summary>当前排队条数。</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    /// <summary>
    /// 因队列满而进不来的提示数（累计，只增不减）。
    ///
    /// 「累计」是刻意的：一次溢出之后队列被清空，这个数字仍然是那一次溢出的证据。
    /// </summary>
    public int DroppedCount
    {
        get
        {
            lock (_gate)
            {
                return _droppedCount;
            }
        }
    }

    /// <summary>是否处于「已溢出但还没被取走」的状态。</summary>
    public bool IsOverflowed
    {
        get
        {
            lock (_gate)
            {
                return _overflowed;
            }
        }
    }

    /// <summary>
    /// 入队。
    ///
    /// 返回 false = 队列已满，这条提示**进不来**（已记溢出，调用方应等溢出提示被消费）。
    /// 队列满时**不阻塞**：阻塞会把事件回调线程挂住，Windows 的事件缓冲区随即溢出，
    /// 丢的事件更多 —— 与我们要做的事正好相反。
    /// </summary>
    public bool TryEnqueue(ChangeHint hint)
    {
        lock (_gate)
        {
            if (_items.Count >= Capacity)
            {
                _overflowed = true;
                _droppedCount++;
                return false;
            }

            _items.Enqueue(hint);
            return true;
        }
    }

    /// <summary>
    /// 出队。溢出提示优先。
    /// </summary>
    /// <param name="hint">取到的提示；返回 false 时为 null。</param>
    public bool TryDequeue(out ChangeHint? hint)
    {
        lock (_gate)
        {
            if (_overflowed)
            {
                _overflowed = false;

                hint = new ChangeHint
                {
                    Kind = ChangeHintKind.Overflow,
                    Path = Paths.RelativePath.Root,
                    ObservedAtUtc = DateTimeOffset.UtcNow,
                    Source = Source,
                };

                return true;
            }

            if (_items.Count > 0)
            {
                hint = _items.Dequeue();
                return true;
            }

            hint = null;
            return false;
        }
    }
}
