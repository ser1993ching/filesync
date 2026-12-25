using FileSync.Abstractions.Paths;

namespace FileSync.Storage.Layout;

/// <summary>
/// 状态数据磁盘布局（v3 低内存存储 §2.1）。
/// data 根目录必须可配置，且必须位于所有同步 root 之外。
/// </summary>
public sealed record StateLayout
{
    public required string DataRoot { get; init; }

    public string ManifestPath => Path.Combine(DataRoot, "manifest.json");

    public string JournalDirectory => Path.Combine(DataRoot, "journal");

    public string SnapshotDirectory => Path.Combine(DataRoot, "snapshots");

    public string OperationsDirectory => Path.Combine(DataRoot, "operations");

    public string ConflictsDirectory => Path.Combine(DataRoot, "conflicts");

    public string TrashDirectory => Path.Combine(DataRoot, "trash");

    public string LogsDirectory => Path.Combine(DataRoot, "logs");

    /// <summary>扫描索引目录（扫描结果落盘处）。</summary>
    public string ScanDirectory => Path.Combine(DataRoot, "scans");

    /// <summary>监控状态目录（变化提示 → 需要对账的标记）。</summary>
    public string MonitorDirectory => Path.Combine(DataRoot, "monitor");

    /// <summary>
    /// 「需要对账」标记文件（跨轮证据）。
    ///
    /// 独立于 journal：变化提示的频率远高于同步轮次，
    /// 写进 journal 只会把日志撑大；而且这里需要的是**可覆盖的状态**（脏位 + 代数），
    /// 追加式日志表达不了「清脏」。
    /// </summary>
    public string MonitorStatePath => Path.Combine(MonitorDirectory, "dirty.json");

    /// <summary>
    /// 临时文件清理「已完成」标记（跨轮证据，L0 收尾 §156）。
    ///
    /// 独立于 journal：它表达的是「上一轮清理跑完了」这一位事实。
    /// 启动序列据此在「journal 无未收敛操作 + 恢复没动手 + 标记在」时**跳过全树清理**
    /// —— 否则每一轮都要把两侧整棵树再走一遍找临时文件（实测 46 MB/轮的分配来源）。
    /// </summary>
    public string TempCleanupMarkerPath => Path.Combine(MonitorDirectory, "temp-cleanup.done");

    /// <summary>扫描外部排序的临时段目录（用完即清）。</summary>
    public string ScanSpillDirectory => Path.Combine(DataRoot, "scans", "spill");

    /// <summary>某个 ScanEpoch 的索引文件路径。</summary>
    public string ScanIndexPath(Guid epochId) =>
        Path.Combine(ScanDirectory, $"scan-{epochId:N}.idx");

    /// <summary>
    /// 连续永久失败台账路径（任务数据目录内）。
    ///
    /// 独立于 journal：<c>OperationFailed</c> 不是恢复器的终态记录，
    /// 写进 journal 会让恢复器把这些操作当成“未完成操作”反复接管。
    /// </summary>
    public string FailureLedgerPath => Path.Combine(DataRoot, "failures.json");

    public string JournalSegmentPath(int segment) =>
        Path.Combine(JournalDirectory, $"segment-{segment:D6}.log");

    public string SnapshotPath(long sequence) =>
        Path.Combine(SnapshotDirectory, $"baseline-{sequence:D6}.idx");

    public string InflightOperationsPath => Path.Combine(OperationsDirectory, "inflight.log");

    /// <summary>校验 data 根目录未与任一同步根目录重叠。</summary>
    public static bool IsOverlapping(string dataRoot, string syncRoot)
    {
        var data = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataRoot));
        var sync = Path.TrimEndingDirectorySeparator(Path.GetFullPath(syncRoot));

        return string.Equals(data, sync, StringComparison.OrdinalIgnoreCase)
            || data.StartsWith(sync + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || sync.StartsWith(data + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }
}
