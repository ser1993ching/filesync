namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 端点能力标志位。探测结果必须带版本与探测时间；能力未知按保守策略处理。
/// </summary>
[Flags]
public enum EndpointCapabilities
{
    None = 0,
    /// <summary>支持 USN Journal 增量（仅本地 NTFS 可依赖）。</summary>
    UsnJournal = 1 << 0,
    /// <summary>
    /// 支持 SMB Change Notification / 文件系统监控提示。
    ///
    /// **注意语义**：置位只代表「能拿到提示」，**不代表提示可信**。
    /// 变化通知在任何端上都可能丢事件（缓冲溢出、断线、服务端实现差异），
    /// 所以 <see cref="FileSync.Abstractions.Changes.IChangeSource.IsReliable"/> 永远可以为 false，
    /// 最终一致性一律靠周期对账与内容审计。本标志位只影响「要不要装事件源」，不影响对不对账。
    /// </summary>
    ChangeNotification = 1 << 1,
    /// <summary>支持以不覆盖方式原子创建文件。</summary>
    AtomicCreate = 1 << 2,
    /// <summary>支持同目录内原子重命名。</summary>
    SameDirectoryRename = 1 << 3,
    /// <summary>支持原子替换已存在文件。</summary>
    AtomicReplace = 1 << 4,
    /// <summary>Flush 后服务端保证持久化。</summary>
    DurableFlush = 1 << 5,
    /// <summary>文件名大小写敏感。</summary>
    CaseSensitiveNames = 1 << 6,
    /// <summary>文件 ID 在端点生命周期内稳定。</summary>
    StableFileId = 1 << 7,
    /// <summary>文件 ID 在重启后仍然有效。</summary>
    PersistentFileId = 1 << 8,
    /// <summary>端点当前只读。</summary>
    ReadOnly = 1 << 9,
    /// <summary>支持回收区语义（移动到受控目录而非直接删除）。</summary>
    RecycleBin = 1 << 10,
    /// <summary>可信的租约文件语义（原子创建 + 可校验持有者）。</summary>
    ReliableLease = 1 << 11,
    /// <summary>
    /// 支持“仅空目录移入回收区”语义（非递归删除）。
    /// 缺失该标志时端点不得自动删除目录，也不得用递归删除降级。
    /// </summary>
    EmptyDirectoryRecycle = 1 << 12,
}
