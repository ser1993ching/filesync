using FileSync.Abstractions.Scans;

namespace FileSync.Engine.Scan;

/// <summary>
/// 单目录的有界排序缓冲。
///
/// 目录条目数可能非常大（宽目录），因此内存里只保留有限条目；
/// 超过阈值就写「排序段」到磁盘，再多轮归并（v3 低内存存储与扫描架构 §3、§4）。
/// </summary>
internal sealed class DirectoryChildSorter : IDisposable
{
    private readonly ScanOptions _options;
    private readonly IComparer<ScanEntry> _comparer;
    private readonly List<ScanEntry> _buffer = [];
    private readonly List<string> _runFiles = [];

    /// <summary>
    /// 本次排序实例的唯一序号。
    ///
    /// 只用「线程 id + 计数器」会撞名：续扫时同一个线程会再建一个 sorter，
    /// 计数器又从头开始，于是第二轮的 run-&lt;tid&gt;-000000.tmp 正好撞上上一轮留下的同名段文件，
    /// 而上一轮的段可能还被归并游标打开着 —— 在 Windows 上就是「文件被另一进程占用」。
    /// 进程内递增的序号足以区分，且不引入随机性（便于复现）。
    /// </summary>
    private static int _instanceCounter;

    private readonly int _instance = Interlocked.Increment(ref _instanceCounter);

    private int _runCounter;
    private bool _disposed;

    public DirectoryChildSorter(ScanOptions options, IComparer<ScanEntry> comparer)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(comparer);

        _options = options;
        _comparer = comparer;
    }

    /// <summary>已写出的排序段文件（调用方负责在消费完毕后清理）。</summary>
    public IReadOnlyList<string> RunFiles => _runFiles;

    /// <summary>加入一个条目。缓冲区满时立刻溢写排序段。</summary>
    public async ValueTask AddAsync(ScanEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);

        _buffer.Add(entry);
        if (_buffer.Count >= _options.MaxEntriesInMemory)
        {
            await SpillAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 完成排序，返回按名称有序的条目流。
    /// 没有溢写时直接在内存里排序返回；否则把段文件多轮归并后流式返回。
    /// </summary>
    public async Task<IAsyncEnumerable<ScanEntry>> CompleteAsync(CancellationToken ct)
    {
        if (_runFiles.Count == 0)
        {
            _buffer.Sort(_comparer);
            var items = _buffer.ToArray();
            _buffer.Clear();
            return ToStream(items, ct);
        }

        if (_buffer.Count > 0)
        {
            await SpillAsync(ct).ConfigureAwait(false);
        }

        await ReduceRunsAsync(ct).ConfigureAwait(false);
        return MergeAsync(_runFiles, _comparer, ct);
    }

    private async ValueTask SpillAsync(CancellationToken ct)
    {
        _buffer.Sort(_comparer);

        // 溢写目录可能还不存在。
        // 扫描器会在开扫前建好溢写目录，但**执行器**的基线变更外部排序不会
        // （它的溢写目录是计划文件旁边的临时目录，用完即删）。
        // 少了这一步：变更条目数一旦超过内存阈值，就会以 DirectoryNotFoundException 失败
        // （T1.12 低内存验收在 1 千文件规模的同步作业上实测暴露）。
        Directory.CreateDirectory(_options.SpillDirectory);

        var path = NextRunPath();
        await ScanRunFile.WriteAsync(path, _buffer, ct).ConfigureAwait(false);
        _runFiles.Add(path);

        _buffer.Clear();
    }

    private string NextRunPath()
    {
        var name = $"run-{Environment.CurrentManagedThreadId:x}-{_instance:x}-{_runCounter:D6}.tmp";
        _runCounter++;
        return Path.Combine(_options.SpillDirectory, name);
    }

    /// <summary>段文件过多时多轮归并，控制同时打开的文件数。</summary>
    private async Task ReduceRunsAsync(CancellationToken ct)
    {
        while (_runFiles.Count > _options.MaxOpenRuns)
        {
            var next = new List<string>();

            for (var i = 0; i < _runFiles.Count; i += _options.MaxOpenRuns)
            {
                var group = _runFiles.GetRange(i, Math.Min(_options.MaxOpenRuns, _runFiles.Count - i));

                if (group.Count == 1)
                {
                    next.Add(group[0]);
                    continue;
                }

                var output = NextRunPath();
                await using (var stream = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.SequentialScan))
                {
                    await foreach (var entry in MergeAsync(group, _comparer, ct).ConfigureAwait(false))
                    {
                        await ScanRunFile.WriteAsync(stream, entry, ct).ConfigureAwait(false);
                    }

                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }

                foreach (var file in group)
                {
                    SafeDelete(file);
                }

                next.Add(output);
            }

            _runFiles.Clear();
            _runFiles.AddRange(next);
        }
    }

    private static async IAsyncEnumerable<ScanEntry> ToStream(
        IReadOnlyList<ScanEntry> items,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // 异步迭代器需要一个 await 点；这里不引入额外的异步开销。
        await Task.CompletedTask;

        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            yield return item;
        }
    }

    /// <summary>多路归并：所有段文件都已按同一比较器排好序。</summary>
    private static async IAsyncEnumerable<ScanEntry> MergeAsync(
        IReadOnlyList<string> files,
        IComparer<ScanEntry> comparer,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var enumerators = new List<IAsyncEnumerator<ScanEntry>>(files.Count);
        var current = new ScanEntry?[files.Count];

        try
        {
            for (var i = 0; i < files.Count; i++)
            {
                var enumerator = ScanRunFile.ReadAsync(files[i], ct).GetAsyncEnumerator(ct);
                enumerators.Add(enumerator);

                if (await enumerator.MoveNextAsync().ConfigureAwait(false))
                {
                    current[i] = enumerator.Current;
                }
            }

            while (true)
            {
                var best = -1;
                for (var i = 0; i < current.Length; i++)
                {
                    if (current[i] is null)
                    {
                        continue;
                    }

                    if (best < 0 || comparer.Compare(current[i]!, current[best]!) < 0)
                    {
                        best = i;
                    }
                }

                if (best < 0)
                {
                    yield break;
                }

                yield return current[best]!;

                var enumerator = enumerators[best];
                current[best] = await enumerator.MoveNextAsync().ConfigureAwait(false)
                    ? enumerator.Current
                    : null;
            }
        }
        finally
        {
            foreach (var enumerator in enumerators)
            {
                await enumerator.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static void SafeDelete(string path)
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
            // 清理失败不影响正确性：残留段文件不会被当成有效观察结果。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _buffer.Clear();

        foreach (var file in _runFiles)
        {
            SafeDelete(file);
        }

        _runFiles.Clear();
    }
}
