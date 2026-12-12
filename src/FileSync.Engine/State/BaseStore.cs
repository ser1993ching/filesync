using System.Runtime.CompilerServices;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Storage.Index;

namespace FileSync.Engine.State;

/// <summary>
/// 基线存储（Base）。
///
/// Base 是最近一次**已确认收敛**的共同基线，不是任何一侧的副本。
/// 规则（v3 同步引擎 §7）：
/// 1. 只在文件操作完成、结果已验证之后才推进；
/// 2. 推进必须先落 journal 记录；
/// 3. 墓碑用于区分「已确认删除」与「暂时不可见」。
///
/// 物理形态：一份按路径排序的索引文件（与扫描索引同一套格式）。
/// 更新方式：把旧基线与本轮变更（都按路径有序）做一次线性归并 → 写新文件 → 校验 → 改名发布。
/// 因此推进基线不需要排序，也不需要把基线装进内存。
/// </summary>
public sealed class BaseStore
{
    private readonly string _basePath;
    private readonly StringComparison _comparison;

    public BaseStore(string basePath, StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        ArgumentException.ThrowIfNullOrEmpty(basePath);

        _basePath = basePath;
        _comparison = comparison;
    }

    /// <summary>基线索引文件路径。</summary>
    public string BasePath => _basePath;

    /// <summary>读取当前基线（按路径有序）。基线不存在时为空流。</summary>
    public async IAsyncEnumerable<ScanEntry> ReadAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!File.Exists(_basePath))
        {
            yield break;
        }

        using var reader = ScanIndexReader.Open(_basePath, nameComparison: _comparison);
        await foreach (var entry in reader.ReadEntriesAsync(ct).ConfigureAwait(false))
        {
            yield return entry;
        }
    }

    /// <summary>
    /// 把本轮变更合并进基线并原子发布。
    /// 变更必须按路径有序（计划按路径顺序生成，因此天然有序）；墓碑表示「已确认删除」。
    /// </summary>
    public async Task WriteAsync(IAsyncEnumerable<ScanEntry> changes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changes);

        var directory = Path.GetDirectoryName(_basePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        ScanIndexReader? existing = null;
        try
        {
            existing = File.Exists(_basePath)
                ? ScanIndexReader.Open(_basePath, nameComparison: _comparison)
                : null;

            using var writer = new ScanIndexWriter(_basePath, Guid.NewGuid(), "base");
            await MergeAsync(existing, changes, writer, ct).ConfigureAwait(false);

            // Windows 不允许在仍被读取句柄打开时替换 Base 文件。
            existing?.Dispose();
            existing = null;

            await writer.CompleteAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            existing?.Dispose();
        }
    }

    private static void ValidateBaseEntry(ScanEntry entry)
    {
        if (entry.Kind == EntryKind.Directory
            && (entry.Length != 0 || !string.IsNullOrEmpty(entry.FullHash)))
        {
            throw new InvalidDataException(
                $"Base 目录项必须使用零长度且不携带内容指纹：{entry.Path}。");
        }
    }

    private async Task MergeAsync(
        ScanIndexReader? existing,
        IAsyncEnumerable<ScanEntry> changes,
        ScanIndexWriter writer,
        CancellationToken ct)
    {
        var existingEnumerator = existing?.ReadEntriesAsync(ct).GetAsyncEnumerator(ct);
        var changeEnumerator = changes.GetAsyncEnumerator(ct);

        try
        {
            RelativePath? lastWrittenPath = null;
            var hasExisting = existingEnumerator is not null
                && await existingEnumerator.MoveNextAsync().ConfigureAwait(false);
            var hasChange = await changeEnumerator.MoveNextAsync().ConfigureAwait(false);

            while (hasExisting || hasChange)
            {
                RelativePath path;

                if (hasChange && (!hasExisting
                    || PathOrder.Compare(changeEnumerator.Current.Path, existingEnumerator!.Current.Path, _comparison) <= 0))
                {
                    path = changeEnumerator.Current.Path;
                }
                else
                {
                    path = existingEnumerator!.Current.Path;
                }

                // 归并同路径的两条记录：变更优先。
                ScanEntry? kept = null;

                while (hasExisting && PathOrder.Compare(existingEnumerator!.Current.Path, path, _comparison) == 0)
                {
                    ValidateBaseEntry(existingEnumerator.Current);
                    kept = existingEnumerator.Current;
                    hasExisting = await existingEnumerator.MoveNextAsync().ConfigureAwait(false);
                }

                while (hasChange && PathOrder.Compare(changeEnumerator.Current.Path, path, _comparison) == 0)
                {
                    var incoming = changeEnumerator.Current;
                    ValidateBaseEntry(incoming);
                    if (kept is { IsTombstone: false } && kept.Kind != incoming.Kind)
                    {
                        throw new InvalidDataException(
                            $"Base 同一路径不能从 {kept.Kind} 变更为 {incoming.Kind}：{incoming.Path}。");
                    }

                    kept = incoming;
                    hasChange = await changeEnumerator.MoveNextAsync().ConfigureAwait(false);
                }

                if (kept is not null)
                {
                    ValidateBaseEntry(kept);

                    if (lastWrittenPath is { } previous)
                    {
                        if (PathOrder.CompareKeys(previous, kept.Path, _comparison) == 0
                            && !string.Equals(previous.Value, kept.Path.Value, StringComparison.Ordinal))
                        {
                            throw new InvalidDataException(
                                $"Base 路径存在大小写/名称冲突：{previous} ↔ {kept.Path}。");
                        }

                        if (PathOrder.Compare(previous, kept.Path, _comparison) >= 0)
                        {
                            throw new InvalidDataException(
                                $"Base 变更必须按路径严格递增：{previous} → {kept.Path}。");
                        }
                    }

                    lastWrittenPath = kept.Path;
                    await writer.WriteAsync(kept, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            if (existingEnumerator is not null)
            {
                await existingEnumerator.DisposeAsync().ConfigureAwait(false);
            }

            await changeEnumerator.DisposeAsync().ConfigureAwait(false);
        }
    }
}
