using System.Text.Json;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Storage.Quarantine;

/// <summary>隔离记录（写在隔离文件旁边的 sidecar 里）。</summary>
public sealed record QuarantineRecord
{
    /// <summary>隔离前的原始相对路径（端点内）。</summary>
    public required string OriginalPath { get; init; }

    /// <summary>操作编号（临时文件名里解析出来的）。</summary>
    public required string OperationId { get; init; }

    /// <summary>隔离原因（为什么不能直接删）。</summary>
    public required string Reason { get; init; }

    /// <summary>隔离时间（UTC）。</summary>
    public required DateTimeOffset QuarantinedAtUtc { get; init; }

    /// <summary>文件长度（字节）。</summary>
    public long Length { get; init; }

    /// <summary>任务编号（能取到时）。</summary>
    public string? TaskId { get; init; }

    /// <summary>对应的正式目标路径（能取到时）。</summary>
    public string? TargetPath { get; init; }
}

/// <summary>隔离区里的一个条目。</summary>
public sealed record QuarantineEntry
{
    /// <summary>隔离区路径。</summary>
    public required QuarantinePath Path { get; init; }

    /// <summary>记录文件路径（sidecar）；没有 sidecar 时为 null。</summary>
    public string? RecordPath { get; init; }

    /// <summary>隔离记录（读到 sidecar 时非空）。</summary>
    public QuarantineRecord? Record { get; init; }
}

/// <summary>
/// 隔离区操作入口（`docs/任务计划.md` T1.7）。
///
/// 隔离区只做两件事：把「不能确认归属」的临时文件移进来，并写下可追溯的记录。
/// **隔离区里的文件永远不会被自动删除** —— 人工判断后再处理。
/// </summary>
public sealed class QuarantineArea
{
    /// <summary>隔离记录 sidecar 的后缀。</summary>
    public const string RecordSuffix = ".quarantine-meta.json";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly IFileSystemEndpoint _endpoint;
    private readonly Func<DateTimeOffset> _clock;

    public QuarantineArea(IFileSystemEndpoint endpoint, QuarantineLayout layout, Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(layout);

        _endpoint = endpoint;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        Layout = layout;
    }

    public QuarantineLayout Layout { get; }

    /// <summary>隔离区根目录（绝对路径）；端点未配置任务数据目录时为空。</summary>
    public string RootPath => _endpoint.QuarantineRootPath;

    /// <summary>隔离区是否可用（没有任务数据目录就不可用）。</summary>
    public bool IsAvailable => !string.IsNullOrEmpty(_endpoint.QuarantineRootPath);

    /// <summary>构造某次操作的隔离区路径。</summary>
    public QuarantinePath CreatePath(string operationId, string originalName, DateTimeOffset timestampUtc) =>
        Layout.CreateEntry(operationId, originalName, timestampUtc);

    /// <summary>
    /// 把文件移入隔离区（移动，不是复制、不是删除）。
    /// </summary>
    public ValueTask<MoveResult> MoveInAsync(RelativePath source, QuarantinePath path, CancellationToken ct) =>
        _endpoint.MoveToQuarantineAsync(source, path, ct);

    /// <summary>
    /// 写隔离记录 sidecar。
    ///
    /// sidecar 是「额外的人工可读记录」：真正的审计线索在 journal 里。
    /// 因此写失败不视为隔离失败，只把结果返回给调用方如实上报。
    /// </summary>
    public async Task<bool> WriteRecordAsync(QuarantinePath path, QuarantineRecord record, CancellationToken ct)
    {
        if (!IsAvailable)
        {
            return false;
        }

        try
        {
            var absolute = Path.Combine(
                _endpoint.QuarantineRootPath,
                path.Value.Replace(RelativePath.Separator, Path.DirectorySeparatorChar));

            var directory = Path.GetDirectoryName(absolute);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
            await File.WriteAllBytesAsync(absolute + RecordSuffix, bytes, ct).ConfigureAwait(false);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>读取隔离记录 sidecar；不存在或损坏时返回 null。</summary>
    public async Task<QuarantineRecord?> ReadRecordAsync(QuarantinePath path, CancellationToken ct)
    {
        if (!IsAvailable)
        {
            return null;
        }

        try
        {
            var absolute = Path.Combine(
                _endpoint.QuarantineRootPath,
                path.Value.Replace(RelativePath.Separator, Path.DirectorySeparatorChar));

            var recordPath = absolute + RecordSuffix;
            if (!File.Exists(recordPath))
            {
                return null;
            }

            await using var stream = new FileStream(recordPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return await JsonSerializer.DeserializeAsync<QuarantineRecord>(stream, JsonOptions, ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>sidecar 的绝对路径（不存在时返回 null）。</summary>
    public string? RecordPathOf(QuarantinePath path)
    {
        if (!IsAvailable)
        {
            return null;
        }

        var absolute = Path.Combine(
            _endpoint.QuarantineRootPath,
            path.Value.Replace(RelativePath.Separator, Path.DirectorySeparatorChar));

        return absolute + RecordSuffix;
    }
}
