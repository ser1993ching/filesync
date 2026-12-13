using System.Text.Json;
using System.Text.Json.Serialization;

namespace FileSync.Experiments.Memory;

/// <summary>测量作业的类型。</summary>
public enum MemoryJobKind
{
    /// <summary>只跑产品扫描器（FileSync.Engine.Scan.Scanner），测扫描形状与索引大小。</summary>
    Scan,

    /// <summary>跑完整同步引擎（FileSync.Engine.Sync.SyncEngine），测普通同步峰值。</summary>
    Sync,

    /// <summary>跑第二轮同步（无差异），测引擎稳态。</summary>
    SyncSteady,
}

/// <summary>作业说明（父进程写给测量进程）。</summary>
public sealed record MemoryJobSpec
{
    /// <summary>作业类型。</summary>
    public required string Kind { get; init; }

    /// <summary>数据集根目录（扫描对象 / 同步源端）。</summary>
    public required string DatasetRoot { get; init; }

    /// <summary>同步目标根目录（仅 Sync / SyncSteady 用）。</summary>
    public string? TargetRoot { get; init; }

    /// <summary>引擎状态目录（扫描索引、基线、journal）。</summary>
    public required string StateRoot { get; init; }

    /// <summary>采样间隔（毫秒）。</summary>
    public int IntervalMilliseconds { get; init; } = 100;

    /// <summary>输出结果文件。</summary>
    public required string ResultPath { get; init; }

    /// <summary>是否计算完整内容摘要（同步必须算；纯扫描可关）。</summary>
    public bool ComputeDigests { get; init; } = true;

    /// <summary>人类可读标签，写进报告。</summary>
    public string Label { get; init; } = string.Empty;
}

/// <summary>作业结果（测量进程写给父进程）。</summary>
public sealed record MemoryJobResult
{
    /// <summary>作业类型。</summary>
    public required string Kind { get; init; }

    /// <summary>标签。</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>是否成功。</summary>
    public bool Ok { get; init; }

    /// <summary>失败原因。</summary>
    public string? Error { get; init; }

    /// <summary>作业开始前的基线样本。</summary>
    public ProcessMemorySample? Baseline { get; init; }

    /// <summary>作业结束后的样本。</summary>
    public ProcessMemorySample? After { get; init; }

    /// <summary>采样序列。</summary>
    public IReadOnlyList<ProcessMemorySample> Samples { get; init; } = [];

    /// <summary>耗时（秒）。</summary>
    public double ElapsedSeconds { get; init; }

    /// <summary>观察到的文件数。</summary>
    public long Files { get; init; }

    /// <summary>观察到的总字节数。</summary>
    public long Bytes { get; init; }

    /// <summary>观察到的目录数。</summary>
    public long Directories { get; init; }

    /// <summary>扫描索引文件大小（字节）。</summary>
    public long IndexBytes { get; init; }

    /// <summary>状态目录总大小（索引 + 基线 + journal + 计划）。</summary>
    public long StateBytes { get; init; }

    /// <summary>同步复制的文件数。</summary>
    public long CopiedFiles { get; init; }

    /// <summary>同步复制的字节数。</summary>
    public long CopiedBytes { get; init; }

    /// <summary>计划条目数。</summary>
    public long PlanItems { get; init; }

    /// <summary>引擎自身版本信息（.NET 版本、GC 模式等）。</summary>
    public string RuntimeInfo { get; init; } = string.Empty;

    /// <summary>结果 JSON 的序列化设置。</summary>
    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>写结果文件。</summary>
    public void Save(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions), new System.Text.UTF8Encoding(false));
    }

    /// <summary>读结果文件。</summary>
    public static MemoryJobResult Load(string path) =>
        JsonSerializer.Deserialize<MemoryJobResult>(File.ReadAllText(path), JsonOptions)
        ?? throw new InvalidDataException($"作业结果文件无法解析：{path}");
}
