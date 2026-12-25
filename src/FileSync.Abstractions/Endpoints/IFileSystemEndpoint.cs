using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 文件系统端点契约（v3 NAS 适配层 §3）。
/// Core 只依赖本接口，不依赖 Windows API、SMB 细节或 UI。
/// </summary>
public interface IFileSystemEndpoint
{
    EndpointDescriptor Descriptor { get; }

    ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct);

    /// <summary>
    /// 流式枚举指定目录的直接子项。不保证排序；不得一次性物化整棵树。
    ///
    /// 枚举结果包含本工具创建的临时文件（临时文件与目标同目录）。
    /// 调用方必须用 TemporaryFileNaming 过滤后再当作用户文件。
    /// </summary>
    IAsyncEnumerable<DirectoryEntry> EnumerateAsync(RelativePath directory, CancellationToken ct);

    ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct);

    /// <summary>
    /// 取元数据，但**不取文件身份**（FileId）。
    ///
    /// 取身份是一次额外的句柄打开，还要拼一个身份字符串（实测约 552 B/次）。
    /// 只需要长度与修改时间的调用方（例如扫描摘要前后的稳定性复核）
    /// 用这个入口，省掉那一次句柄打开。
    ///
    /// 默认实现退回到 <see cref="GetMetadataAsync"/>：对不支持的端点行为不变，只是没省到开销。
    /// </summary>
    ValueTask<FileMetadata?> GetMetadataWithoutIdentityAsync(RelativePath path, CancellationToken ct)
        => GetMetadataAsync(path, ct);

    /// <summary>幂等创建目录；已存在目录视为成功，文件同路径必须报类型冲突。</summary>
    ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct);

    /// <summary>
    /// 回收区根目录（绝对路径）。
    ///
    /// 回收区位于**任务数据目录**内（与端点同卷、同端点），不在同步 root 里：
    /// 放在同步 root 里会被同步到对端，也会污染用户的目录视图。
    /// 未配置回收区时为空字符串 —— 此时端点不具备回收语义，破坏性动作必须被拒绝。
    /// </summary>
    string RecycleRootPath { get; }

    /// <summary>
    /// 隔离区根目录（绝对路径）。
    ///
    /// 隔离区用于「归属存疑但不能删除」的临时文件（规范 §6）。
    /// 与回收区一样位于**任务数据目录**内；未配置任务数据目录时为空字符串。
    /// </summary>
    string QuarantineRootPath { get; }

    /// <summary>
    /// 把源文件移入回收区（同一卷改名，不是复制，也不是立即永久删除）。
    ///
    /// 回收路径在**回收区命名空间**内，与端点根下的相对路径不是一回事。
    /// 端点必须保证回收根与端点根同卷：跨卷会退化成复制 + 删除，慢且可能丢数据。
    /// </summary>
    ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct);

    /// <summary>
    /// 把回收区里的文件搬回端点内的正式路径（提交失败回滚用）。
    /// 目标已被占用时必须失败，绝不覆盖别人的文件。
    /// </summary>
    ValueTask<MoveResult> MoveFromRecycleAsync(RecyclePath recyclePath, RelativePath target, CancellationToken ct);

    /// <summary>查询回收区条目；不存在返回 null。</summary>
    ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct);

    /// <summary>
    /// 流式读取回收区条目内容（规范 §5 第 5 行「验证回收版本」用）。
    /// 条目不存在时抛出 <see cref="EndpointException"/>（NotFound）；
    /// 回收区里是目录占位时同样报 NotFound（目录没有内容指纹）。
    /// </summary>
    ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct);

    /// <summary>
    /// 创建回收占位目录（目录回收用）：回收区里为一次目录删除留下一个唯一空目录。
    /// 幂等：已存在且为空目录视为成功；已存在但非空必须报冲突。
    /// </summary>
    ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct);

    /// <summary>
    /// 非递归删除空目录。源目录非空时必须失败，且**不得移动或删除其任何内容**。
    /// 端点无法保证该语义时不得实现本契约（能力标志 <see cref="EndpointCapabilities.EmptyDirectoryRecycle"/>）。
    /// </summary>
    ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct);

    /// <summary>
    /// 删除回收区条目。只允许删除文件或**空**占位目录，绝不递归删除。
    /// </summary>
    ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct);

    /// <summary>
    /// 把临时文件移入隔离区（同一卷改名，不是删除）。
    ///
    /// 用于「不能确认归属、又不允许直接删除」的临时文件（规范 §6）。
    /// 端点必须保证隔离根与端点根同卷；跨卷会退化成复制 + 删除。
    /// </summary>
    ValueTask<MoveResult> MoveToQuarantineAsync(RelativePath source, QuarantinePath quarantinePath, CancellationToken ct);

    /// <summary>
    /// 判断文件是否仍被占用（临时文件清理的「没有有效句柄」条件）。
    ///
    /// 端点无法判断时必须返回 <see cref="FileUsageState.Unknown"/>；
    /// 清理器遇到 Unknown 一律不删（「不知道」不等于「没被占用」）。
    /// </summary>
    ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct);

    /// <summary>流式枚举回收区条目（保留策略用；不得一次性物化全部条目）。</summary>
    IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(CancellationToken ct);

    /// <summary>
    /// 取一个条目的**文件身份**（重命名检测用）。
    ///
    /// 契约与「可靠」的定义：
    /// <list type="bullet">
    /// <item>同一文件在<b>枚举之后、重命名之前</b>取到的值必须与枚举时写进索引的值相等；</item>
    /// <item>重命名（甚至跨目录移动）之后取到的仍然是同一个值；</item>
    /// <item>复制出来的<b>新文件</b>必须是不同的值；</item>
    /// <item>条目不存在时返回 <c>null</c>（不是抛异常）。</item>
    /// </list>
    ///
    /// 端点<b>不保证</b>上述语义时必须返回 <c>null</c> ——
    /// 「不知道」不等于「没有重命名」：拿不到身份时同步只会退化成「删除 + 新建」（多一份回收区副本），
    /// 而**不会**因此丢数据。调用方不得把 <c>null</c> 当成「它是新文件」。
    ///
    /// 默认实现返回 <c>null</c>：只有真正满足上述语义的端点才覆写
    /// （见 <see cref="EndpointCapabilities.StableFileId"/> 与 <c>EndpointDescriptor.FileIdentity</c>）。
    /// </summary>
    ValueTask<string?> GetFileIdentityAsync(RelativePath path, CancellationToken ct) =>
        ValueTask.FromResult<string?>(null);

    ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct);

    /// <summary>
    /// 在目标同目录创建临时文件，用于写入后原子提交。
    ///
    /// 临时文件名遵循 TemporaryFileNaming 约定；路径由返回的句柄给出，
    /// 调用方不需要知道端点如何生成它。operationId 标识本次尝试，
    /// 同一 operationId 的残留临时文件会被替换。
    ///
    /// 提交前必须释放返回的句柄：改名之后句柄仍指向正式路径上的文件。
    /// </summary>
    ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct);

    ValueTask FlushFileAsync(RelativePath path, CancellationToken ct);

    ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct);

    /// <summary>
    /// 把源文件移动到目标位置（同一端点内）。
    ///
    /// replaceExisting 为 true 表示允许覆盖已存在的目标：
    /// 只有端点具备原子替换能力时才真正覆盖，否则目标已存在时返回失败，
    /// 绝不静默覆盖别人刚写入的文件。
    /// </summary>
    ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct);

    /// <summary>
    /// 把源**目录**整棵移动到目标位置（同一端点内，一次改名，不逐个搬子项）。
    ///
    /// ### 与 <see cref="MoveAsync"/> 的分工
    ///
    /// <see cref="MoveAsync"/> 只管文件（目标端实现走 <c>File.Move</c>，给目录会报错）。
    /// 目录必须走这一条：把目录当文件搬会得到一个「空目录」或直接失败，
    /// 而逐个子项搬是 N 次系统调用 —— 那正是本特性要消灭的成本。
    ///
    /// ### 目标已存在一律失败，**没有** replaceExisting
    ///
    /// 文件移动的 <c>replaceExisting</c> 存在的意义是「临时文件原子替换正式文件」。
    /// 目录替换没有任何正当用途（覆盖一棵目录 = 删掉用户的东西），
    /// 所以这里**不提供**这个开关：目标已存在就是失败，绝不覆盖。
    /// </summary>
    ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct);

    /// <summary>移动到受控回收区，而不是直接删除。</summary>
    ValueTask DeleteAsync(RelativePath path, CancellationToken ct);
}
