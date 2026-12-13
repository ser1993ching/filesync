# T1.8 扫描 checkpoint 续扫 —— 生产代码 API 交接

> 本文件由生产代码代理（lib）编写，供测试代理与集成者阅读。
> 记录的公共 API **就是实际落地的形态**（测试代理按此写用例即可）。

## 1. 最终落地的公共 API

### 1.1 `FileSync.Engine.Scan.ScanOptions`（既有属性全部不变）

```csharp
public sealed record ScanOptions
{
    public required string IndexDirectory { get; init; }
    public required string SpillDirectory { get; init; }
    public StringComparison NameComparison { get; init; } = StringComparison.OrdinalIgnoreCase;
    public int MaxEntriesInMemory { get; init; } = 1024;
    public int MaxOpenRuns { get; init; } = 16;
    public int BatchSize { get; init; } = 256;
    public bool ComputeDigests { get; init; }
    public string ScannerVersion { get; init; } = "1.0";

    // ---- T1.8 新增 ----
    public bool ResumeEnabled { get; init; } = true;                 // 允许续扫
    public int CheckpointEveryDirectories { get; init; } = 64;       // 必须 >= 1（1 合法）
    public int MaxCompletedDirectoriesInCheckpoint { get; init; } = 1024; // checkpoint 前缀容量上限（有界）
}
```

### 1.2 `FileSync.Engine.Scan.Scanner`

```csharp
public sealed class Scanner
{
    public Scanner(ScanOptions options);

    // 保持原签名：有可用 checkpoint 时自动续扫，否则全新全量扫描
    public Task<ScanResult> ScanAsync(IFileSystemEndpoint endpoint, CancellationToken ct);

    // T1.8 新增：续扫语义的显式入口（没有可用 checkpoint 时仍是全新全量扫描，
    // 绝不返回「空结果冒充续扫完成」）
    public Task<ScanResult> ResumeAsync(IFileSystemEndpoint endpoint, CancellationToken ct);

    // T1.8 新增：上一次扫描的续扫信息；上一次是完整全量扫描时为 null
    public ScanResumeInfo? LastResumeInfo { get; }

    // T1.8 新增：checkpoint 路径 = Path.Combine(options.IndexDirectory, "scan.ckpt")
    public string CheckpointPath { get; }
}
```

采用「`ScanResult` + `LastResumeInfo` 实例属性」而**不是**新返回类型：
上层（`Reconciler` / `Host`）已按 `ScanResult` 编排，换返回类型会波及无关模块；
「本轮是否跨 epoch 复用观察」是一条独立诊断信息，混进 `ScanResult` 会让 `IsComplete` 的可信度含糊。
注意：`LastResumeInfo` 是**实例属性**，每次扫描会覆盖；并发使用同一个 `Scanner` 应当避免。

### 1.3 `FileSync.Engine.Scan.ScanResumeInfo`

```csharp
public sealed record ScanResumeInfo
{
    public bool UsedCheckpoint { get; init; }        // 本轮是否真的用了 checkpoint
    public bool ResumedAcrossEpochs { get; init; }   // 复用的观察属于上一次中断的扫描
    public Guid? PreviousEpochId { get; init; }      // 被复用观察的 epoch
    public int ReusedDirectoryCount { get; init; }   // 复用（= checkpoint 里已完成）的目录数
    public int ReusedSubtreeCount { get; init; }     // 实际整体跳过的子树数
    public int RewalkedDirectoryCount { get; init; } // 本轮重新枚举的目录数
    public int DiscardedEntryCount { get; init; }    // 续扫前丢弃的旧残留记录数
    public long ReusedEntryCount { get; init; }      // 复用条目数
    public long RewalkedEntryCount { get; init; }    // 本轮重新观察条目数
}
```

`ReusedSubtreeCount` 与 `ReusedEntryCount` 是契约之外的两个补充字段（便于断言「真的没重新枚举」）。

### 1.4 `FileSync.Storage.Index.ScanCheckpoint`

```csharp
public static class ScanCheckpoint
{
    public static Task WriteAsync(string path, ScanCheckpointData data, CancellationToken ct);
    public static Task<ScanCheckpointData?> ReadAsync(string path, CancellationToken ct); // 缺失/损坏 → null，并删除损坏文件
    public static void Delete(string path);

    public static string ForIndex(string indexPath);                       // indexPath + ".ckpt"
    public static bool TryParseDirectory(string? value, out RelativePath directory); // 空串 = 根目录
    public static IReadOnlyList<string> BoundPrefix(IReadOnlyList<string> completed, int capacity);
    public static bool IsCoveredPrefix(IReadOnlyList<string> prefix, RelativePath directory, StringComparison comparison);
    public static byte[] Serialize(ScanCheckpointData data);
    public static ScanCheckpointData? Deserialize(ReadOnlySpan<byte> utf8);
}
```

`ScanCheckpointData` / `ScanCheckpointFrame` 是 JSON 序列化的 record，
字段说明见 `src/FileSync.Storage/Index/ScanCheckpoint.cs`。

### 1.5 `FileSync.Storage.Index.ScanIndexSegmentMerger`

```csharp
public static class ScanIndexSegmentMerger
{
    public static Task<string> MergeAsync(
        IReadOnlyList<string> orderedSegmentPaths,
        string outputPath,
        Guid epochId,
        string endpointId,
        int maxOpenRuns,
        CancellationToken ct);
}
```

- 输入段必须是完整的索引文件（v1 或 v2 均可，带文件头），**不能**是裸记录流。
- 输出路径不得与任一输入段相同（会抛 `ArgumentException`）。
- **输入段归调用方所有，本方法绝不删除它们。**
- 多路归并，内存只与「打开段数 × 单条记录」有关；段数 > `maxOpenRuns` 时多轮归并。
- 同一路径在多个段出现时，**段序号更大的（后写的）胜出**。

### 1.6 `ScanIndexWriter` / `ScanIndexReader` 的新增成员

```csharp
public sealed class ScanIndexWriter
{
    public ScanIndexWriter(string finalPath, Guid epochId, string endpointId, int batchSize = 256); // 不变（v1 语义）

    public static ScanIndexWriter OpenResumable(
        string finalPath, Guid epochId, string endpointId,
        long baseEntryCount, string scannerVersion,
        StringComparison nameComparison, int batchSize = 256);

    public Task FlushAsync(CancellationToken ct);                     // 刷盘（含 Flush(flushToDisk: true)）
    public Task SealPartialAsync(int status, CancellationToken ct);   // 封存为部分索引
    public bool IsResumable { get; }
}

public sealed class ScanIndexReader
{
    public ScanIndexHeader Header { get; }
    public bool IsVerified { get; }        // 只有完成尾才为 true
    public bool IsPartial { get; }         // 读完记录后才知道（部分尾在文件末尾）
    public int PartialStatus { get; }
    public long FooterEntryCount { get; }
    public IAsyncEnumerable<ScanEntry> ReadEntriesAsync(CancellationToken ct);
}
```

`ScanIndexHeader` 新增：`IsResumable`、`BaseEntryCount`、`ScannerVersion`、`NameComparison`、`DataOffset`。

## 2. checkpoint 文件格式

- 路径：`<IndexDirectory>/scan.ckpt`（`Scanner.CheckpointPath`），与扫描索引同目录。
- 编码：UTF-8 JSON（`System.Text.Json`，无缩进）。
- schema：`ScanCheckpointData.CurrentSchemaVersion = 1`；更高版本一律当作「没有 checkpoint」。
- 原子写：临时文件 → `Flush(flushToDisk: true)` → 读回逐字节比对 → `File.Move(overwrite: true)`。
- 尺寸有界：
  - `CompletedDirectoryPrefix` 最多 `MaxCompletedDirectoriesInCheckpoint` 项（默认 1024）；
  - `PendingFrames` = 中断那一刻 DFS 栈上的帧（深度随目录深度，通常个位数）；
  - 明细清单（失败/冲突/跳过）上限 256 项。

关键字段：

| 字段 | 含义 |
|---|---|
| `SchemaVersion` | checkpoint schema 版本 |
| `EpochId` | 这份观察所属的 ScanEpoch |
| `EndpointId` / `RootIdentity` / `NameComparison` / `ScannerVersion` | 续扫匹配条件（任一不符 → 弃用） |
| `PartialIndexFileName` | 部分索引文件名（与 checkpoint 同目录） |
| `ObservedEntryCount` | 已刷盘的部分索引条目数（必须与索引实际记录数严格相等才能续扫） |
| `LastCompletedDirectory` | 最后一个完成目录（前序遍历序） |
| `CompletedDirectoryCount` | 已完成目录总数（可大于前缀长度） |
| `CompletedDirectoryPrefix` | 已完成目录的有界前缀（前序遍历序） |
| `PendingFrames[]` | `{ Directory, DirectoryFileId, ProducedChildCount }`，根 → 栈顶 |
| `FileCount` / `DirectoryCount` / `TotalBytes` / `TemporaryFileCount` / `SkippedPathCount` / `FailedDirectoryCount` / `Has*Flags` | 进度计数 |
| `ConflictedPaths` / `SkippedPaths` / `FailedDirectories` | 明细（各自有界） |

## 3. 索引格式 v2

- `ScanIndexFormat.CurrentVersion = 2`；**v1 索引仍然可读**（reader 按文件头版本分派）。
- v1 头之后可追加**可续扫头**（魔数 `"RCSX"` + 版本 + `baseEntryCount` + `scannerVersion` + `nameComparison`）。
  读取端靠魔数探测：不匹配就回退到「紧跟 v1 头」，行为与 v1 完全一致。
- 文件尾两种形态（按魔数区分）：
  - 完成尾（v1/v2 通用）：`int64 entryCount | uint crc32 | "FSIDXEND"` → `IsVerified = true`
  - 部分尾（仅 v2）：`int64 entryCount | int32 status | "FSIDXPRT"` → `IsPartial = true`，**没有校验和**
- 部分索引**永远不能**被当作有效观察结果；它只是续扫线索。

## 4. 续扫决策（什么时候真续扫）

以下全部满足才续扫，任一不满足都退化为全新全量扫描：

1. checkpoint 可读且 schema 可识别；
2. `EndpointId` / `RootIdentity` / `NameComparison` / `ScannerVersion` 全部一致；
3. `CompletedDirectoryCount >= 1` 且前缀非空；
4. 部分索引存在、可读、`IsResumable`、`IsPartial`、`EpochId` 与 checkpoint 一致；
5. 部分索引实际记录数 **严格等于** `ObservedEntryCount`；
6. 前缀本身按前序遍历序严格递增；
7. `PendingFrames` 每一帧都是合法相对路径（空串 = 根目录）。

## 5. `IsComplete` 在续扫时如何计算

`IsComplete` 只由**本轮观察**决定，与「是否续扫」无关：

- 复用的已完成子树在 **旧 epoch** 里已经成功（checkpoint 里 `FailedDirectoryCount == 0 && !HasSkippedPaths` 才可能被复用）；
- 本轮重新遍历的目录全部成功、没有跳过路径/名称冲突 → `IsComplete = true`；
- 本轮任一目录失败、任一被跳过路径、任一名称冲突 → `IsComplete = false`。

并且：**只要 `Scanner.LastResumeInfo?.ResumedAcrossEpochs == true`，本轮就不是当前 epoch 看到了全部**。
要据此阻断删除判定，调用方必须同时看这两个信号。语义依据：v3 低内存存储与扫描架构 §3
「扫描进度写入磁盘 ScanCheckpoint；中断后可以重扫未完成目录，但未完成扫描不能证明删除」。

## 6. 续扫的执行方式（要点）

- 已完成目录**整体跳过子树**：目录项本身仍写入（父目录观察要完整、计数要对得上），但不再枚举其子树。
- 被中断的目录（`PendingFrames` 栈顶）**整个重列**；旧段里属于「本轮已重列范围」的残留记录在归并前被丢弃
  （流式裁切，计数进 `DiscardedEntryCount`），被复用子树的旧记录保留。
- 最终索引通过 `ScanIndexSegmentMerger` 归并成一个严格前序的索引；**对全量扫描也同样走归并器发布**，
  因此「扫描器产出的索引」只有一个发布口径（写完成尾 + 重新读取校验 + 改名发布）。
- 持久化节奏：每完成 `CheckpointEveryDirectories` 个目录 → 索引 `Flush(flushToDisk)` → 原子写 checkpoint。
- 完成（非取消）后删除 checkpoint；取消/异常**保留** checkpoint 与部分索引。
- 一条记录都没写出就被取消时不留任何产物（不制造「假进度」）。

## 7. 已知边界（未实现，测试请勿假设）

- **目录身份（fileId）比对未启用**：`ScanCheckpointFrame.DirectoryFileId` 目前恒为 null。
  枚举结果里的 `FileId` 属于子项而非目录自身，拿目录自身身份需要额外的定点元数据查询（很多端点不支持）。
  因此「端点重建目录」的检测退化为**按路径判断**：路径不在时该子树标记失败，扫描仍正确，只是不复用。
- **不完整但跑完的扫描不保留 checkpoint**：那种情况没有「下次可跳过的已完成子树」，留着会让下一轮误判。
  不完整本身由 `ScanResult.IsComplete = false` 报告。
- **直接复用前缀**：续扫要求 checkpoint 的已完成目录数 ≥ 1；根目录都没完成过的 checkpoint 不可用。
