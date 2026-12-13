using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Storage.Quarantine;

/// <summary>
/// 隔离区布局（`docs/任务计划.md` T1.7）。
///
/// 物理布局：
/// <code>
/// &lt;state&gt;/quarantine/&lt;yyyyMMdd&gt;/&lt;OperationId&gt;/&lt;原名&gt;
/// </code>
///
/// - <c>&lt;state&gt;</c>：任务数据目录，与端点同卷（保证移入走同卷改名而不是跨卷复制），
///   且**不得**落在同步 root 内（F15）；
/// - <c>quarantine</c>：隔离区根目录；
/// - <c>&lt;yyyyMMdd&gt;</c>：日期桶，按 UTC 日期；
/// - <c>&lt;OperationId&gt;</c>：一次操作一个目录，不同操作不会互相覆盖；
/// - <c>&lt;原名&gt;</c>：原始临时文件名。
///
/// 隔离区里放的是「归属存疑、但不允许直接删除」的临时文件（规范 §6）；
/// 每个文件旁边有一份 <c>.quarantine-meta.json</c> 记录，写明原路径与原因。
/// </summary>
public sealed record QuarantineLayout
{
    /// <summary>任务数据目录（绝对路径）。</summary>
    public required string StateRoot { get; init; }

    /// <summary>隔离区根目录（<c>&lt;state&gt;/quarantine</c>）。</summary>
    public string QuarantineRoot => Path.Combine(StateRoot, ReservedPaths.QuarantineDirectoryName);

    /// <summary>由任务数据目录构造布局，并校验它没有落在同步 root 内（F15）。</summary>
    public static QuarantineLayout ForStateRoot(string stateRoot, string? syncRoot = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(stateRoot);

        if (!string.IsNullOrEmpty(syncRoot))
        {
            StateRootGuard.EnsureNotOverlapping(stateRoot, syncRoot);
        }

        return new QuarantineLayout { StateRoot = Path.GetFullPath(stateRoot) };
    }

    /// <summary>构造某次操作的隔离区路径。</summary>
    public QuarantinePath CreateEntry(string operationId, string originalName, DateTimeOffset timestampUtc) =>
        QuarantinePath.ForOperation(timestampUtc, operationId, originalName);
}
