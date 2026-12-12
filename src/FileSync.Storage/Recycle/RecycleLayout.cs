using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Storage.Recycle;

/// <summary>
/// 回收区布局（`docs/任务计划.md` T1.5）。
///
/// 物理布局：
/// <code>
/// &lt;state&gt;/recycle/&lt;yyyyMMdd&gt;/&lt;OperationId&gt;/&lt;原名&gt;
/// </code>
///
/// - <c>&lt;state&gt;</c>：任务数据目录，与端点同卷（保证回收走同卷改名而不是跨卷复制），
///   且**不得**落在同步 root 内（F15，见 <see cref="StateRootGuard"/>）；
/// - <c>recycle</c>：回收区根目录；
/// - <c>&lt;yyyyMMdd&gt;</c>：日期分桶，按 UTC 日期；
/// - <c>&lt;OperationId&gt;</c>：一次操作一个目录，不同操作不会互相覆盖；
/// - <c>&lt;原名&gt;</c>：原始文件名（或目录名），人工回溯时一眼能认出来。
/// </summary>
public sealed record RecycleLayout
{
    /// <summary>任务数据目录（绝对路径）。</summary>
    public required string StateRoot { get; init; }

    /// <summary>回收区根目录（<c>&lt;state&gt;/recycle</c>）。</summary>
    public string RecycleRoot => Path.Combine(StateRoot, ReservedPaths.RecycleDirectoryName);

    /// <summary>由任务数据目录构造布局，并校验它没有落在同步 root 内（F15）。</summary>
    public static RecycleLayout ForStateRoot(string stateRoot, string? syncRoot = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(stateRoot);

        if (!string.IsNullOrEmpty(syncRoot))
        {
            StateRootGuard.EnsureNotOverlapping(stateRoot, syncRoot);
        }

        return new RecycleLayout { StateRoot = Path.GetFullPath(stateRoot) };
    }

    /// <summary>构造某次操作的回收区路径。</summary>
    public RecyclePath CreateEntry(string operationId, string originalName, DateTimeOffset timestampUtc) =>
        RecyclePath.ForOperation(timestampUtc, operationId, originalName);
}
