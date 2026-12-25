using System.IO.Hashing;
using System.Text.Json;
using FileSync.Storage.Layout;

namespace FileSync.Storage.Snapshots;

/// <summary>
/// Snapshot 存储（v3 低内存存储 §2.3、文件操作事务 §7）。
///
/// 提交流程固定为：写临时 Snapshot → Flush → 校验 → 重新读取验证 → 发布 Snapshot 文件 →
/// 写临时 manifest → Flush → 校验 → 原子替换 manifest。只有 manifest 指向新 Snapshot 之后，
/// 才允许清理被覆盖的旧段。
/// </summary>
public sealed class SnapshotStore
{
    private readonly StateLayout _layout;

    public SnapshotStore(StateLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _layout = layout;
    }

    public string ManifestPath => _layout.ManifestPath;

    public async Task<StateManifest?> ReadManifestAsync(CancellationToken ct)
    {
        if (!File.Exists(ManifestPath))
        {
            return null;
        }

        await using var stream = new FileStream(ManifestPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var manifest = await JsonSerializer.DeserializeAsync(stream, StorageIndentedJsonContext.Default.StateManifest, ct).ConfigureAwait(false);

        if (manifest is null)
        {
            return null;
        }

        if (manifest.SchemaVersion > StateManifest.CurrentSchemaVersion)
        {
            throw new NotSupportedException($"状态清单版本 {manifest.SchemaVersion} 高于当前支持的 {StateManifest.CurrentSchemaVersion}，拒绝继续。");
        }

        return manifest;
    }

    /// <summary>
    /// 写入一个新 Snapshot 并原子地把 manifest 指向它。
    /// </summary>
    public async Task<SnapshotWriteResult> WriteSnapshotAsync(long sequence, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        Directory.CreateDirectory(_layout.SnapshotDirectory);

        var finalPath = _layout.SnapshotPath(sequence);
        var tempPath = finalPath + ".tmp";

        var expectedChecksum = ComputeChecksum(content.Span);

        await WriteAndFlushAsync(tempPath, content, ct).ConfigureAwait(false);

        // 重新读取验证：不能只相信写入返回值。
        var (verifiedLength, verifiedChecksum) = await MeasureAsync(tempPath, ct).ConfigureAwait(false);
        var contentVerified = verifiedLength == content.Length && verifiedChecksum == expectedChecksum;
        if (!contentVerified)
        {
            throw new IOException($"Snapshot 校验失败：写入 {content.Length} 字节 / 0x{expectedChecksum:X8}，读回 {verifiedLength} 字节 / 0x{verifiedChecksum:X8}。");
        }

        // 发布 Snapshot 文件。manifest 此刻仍指向旧 Snapshot，旧 Snapshot 仍然可用。
        await AtomicFileReplace.MoveAsync(tempPath, finalPath, overwrite: true, ct).ConfigureAwait(false);

        var manifest = new StateManifest
        {
            SchemaVersion = StateManifest.CurrentSchemaVersion,
            CurrentSnapshotSequence = sequence,
            CurrentSnapshotFile = Path.GetFileName(finalPath),
            CurrentSnapshotLength = verifiedLength,
            CurrentSnapshotChecksum = verifiedChecksum,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        var manifestVerified = await WriteManifestAsync(manifest, ct).ConfigureAwait(false);

        return new SnapshotWriteResult
        {
            Manifest = manifest,
            ContentVerified = contentVerified,
            ManifestVerified = manifestVerified,
        };
    }

    /// <summary>
    /// 从一个已落盘的源文件**流式**写入 Snapshot：复制 → 双端流式测长/校验 → 原子替换 → manifest。
    ///
    /// 为什么要有这个重载（L6，WORKLOG §151.6）：journal 快照可达 MB～10 MB 级，
    /// 旧的「整份读回成 byte[] 再写」会把整份内容在内存里再物化一遍；
    /// 快照文件本来就在磁盘上，逐块复制 + 逐块校验即可，零整份分配。
    /// </summary>
    public async Task<SnapshotWriteResult> WriteSnapshotAsync(long sequence, string sourcePath, CancellationToken ct)
    {
        Directory.CreateDirectory(_layout.SnapshotDirectory);

        var finalPath = _layout.SnapshotPath(sequence);
        var tempPath = finalPath + ".tmp";

        var (expectedLength, expectedChecksum) = await MeasureAsync(sourcePath, ct).ConfigureAwait(false);

        await using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, StreamVerify.ChunkSize, FileOptions.SequentialScan))
        await using (var target = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamVerify.ChunkSize, FileOptions.None))
        {
            await source.CopyToAsync(target, StreamVerify.ChunkSize, ct).ConfigureAwait(false);
            await target.FlushAsync(ct).ConfigureAwait(false);
            target.Flush(flushToDisk: true);
        }

        // 重新读取验证：不能只相信写入返回值。
        var (verifiedLength, verifiedChecksum) = await MeasureAsync(tempPath, ct).ConfigureAwait(false);
        var contentVerified = verifiedLength == expectedLength && verifiedChecksum == expectedChecksum;
        if (!contentVerified)
        {
            throw new IOException($"Snapshot 校验失败：源 {expectedLength} 字节 / 0x{expectedChecksum:X8}，写入 {verifiedLength} 字节 / 0x{verifiedChecksum:X8}。");
        }

        // 发布 Snapshot 文件。manifest 此刻仍指向旧 Snapshot，旧 Snapshot 仍然可用。
        await AtomicFileReplace.MoveAsync(tempPath, finalPath, overwrite: true, ct).ConfigureAwait(false);

        var manifest = new StateManifest
        {
            SchemaVersion = StateManifest.CurrentSchemaVersion,
            CurrentSnapshotSequence = sequence,
            CurrentSnapshotFile = Path.GetFileName(finalPath),
            CurrentSnapshotLength = verifiedLength,
            CurrentSnapshotChecksum = verifiedChecksum,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };

        var manifestVerified = await WriteManifestAsync(manifest, ct).ConfigureAwait(false);

        return new SnapshotWriteResult
        {
            Manifest = manifest,
            ContentVerified = contentVerified,
            ManifestVerified = manifestVerified,
        };
    }

    /// <summary>
    /// 清理早于当前 Snapshot 的旧文件。只能在 manifest 指向新 Snapshot 之后调用。
    /// </summary>
    public Task<int> CleanupOldSnapshotsAsync(long currentSequence, CancellationToken ct)
    {
        if (!Directory.Exists(_layout.SnapshotDirectory))
        {
            return Task.FromResult(0);
        }

        var removed = 0;
        foreach (var file in Directory.EnumerateFiles(_layout.SnapshotDirectory, "baseline-*.idx"))
        {
            ct.ThrowIfCancellationRequested();

            var sequence = ParseSnapshotSequence(Path.GetFileName(file));
            if (sequence is null || sequence >= currentSequence)
            {
                continue;
            }

            try
            {
                File.Delete(file);
                removed++;
            }
            catch (IOException)
            {
                // 清理失败不影响正确性：旧快照仍在，只是占用空间。
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return Task.FromResult(removed);
    }

    private async Task<bool> WriteManifestAsync(StateManifest manifest, CancellationToken ct)
    {
        Directory.CreateDirectory(_layout.DataRoot);

        var tempPath = ManifestPath + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, StorageIndentedJsonContext.Default.StateManifest);

        await WriteAndFlushAsync(tempPath, bytes, ct).ConfigureAwait(false);

        // 重新读取验证：不能只相信写入返回值。流式逐块比对，不把整份内容再物化成 byte[]（L6）。
        if (!await StreamVerify.FileMatchesAsync(tempPath, bytes, ct).ConfigureAwait(false))
        {
            throw new IOException("状态清单重新读取校验失败，拒绝替换 manifest。");
        }

        await AtomicFileReplace.MoveAsync(tempPath, ManifestPath, overwrite: true, ct).ConfigureAwait(false);
        return true;
    }

    private static async Task WriteAndFlushAsync(string path, ReadOnlyMemory<byte> content, CancellationToken ct)
    {
        await using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.None))
        {
            await stream.WriteAsync(content, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
    }

    private static async Task<(long Length, uint Checksum)> MeasureAsync(string path, CancellationToken ct)
    {
        var crc = new Crc32();
        long total = 0;

        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            crc.Append(buffer.AsSpan(0, read));
            total += read;
        }

        return (total, crc.GetCurrentHashAsUInt32());
    }

    private static uint ComputeChecksum(ReadOnlySpan<byte> content)
    {
        var crc = new Crc32();
        crc.Append(content);
        return crc.GetCurrentHashAsUInt32();
    }

    private static long? ParseSnapshotSequence(string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        if (!stem.StartsWith("baseline-", StringComparison.Ordinal))
        {
            return null;
        }

        var digits = stem["baseline-".Length..];
        return long.TryParse(digits, out var sequence) ? sequence : null;
    }
}
