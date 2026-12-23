using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;

namespace FileSync.Engine.Recovery;

/// <summary>
/// 从 journal 重建出来的未完成操作。
///
/// 恢复器不信任「操作应该做到哪一步」的推断，只信任 journal 里落下来的事实
/// （记录类型 + 载荷），再用文件系统证据补齐判断。
/// </summary>
public sealed class PendingOperation
{
    /// <summary>操作编号；回收区路径与临时文件名都带它。</summary>
    public required string OperationId { get; init; }

    /// <summary>任务编号。</summary>
    public required string TaskId { get; set; }

    /// <summary>目标端（a / b）。</summary>
    public string Side { get; set; } = "b";

    /// <summary>动作类型文本（Copy / DeleteToRecycle / CreateDirectory / DeleteDirectory …）。</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>相对路径（目标路径）。</summary>
    public RelativePath Path { get; set; } = RelativePath.Root;

    /// <summary>临时文件路径（journal 里没有 TempCreated 记录时为空）。</summary>
    public RelativePath? TempPath { get; set; }

    /// <summary>预期新内容的完整摘要。</summary>
    public string? ExpectedHash { get; set; }

    /// <summary>预期新内容的长度。</summary>
    public long ExpectedLength { get; set; }

    /// <summary>目标端预期旧版本的完整摘要（覆盖场景必填）。</summary>
    public string? ExpectedTargetHash { get; set; }

    /// <summary>目标端预期旧版本的长度。</summary>
    public long ExpectedTargetLength { get; set; }

    /// <summary>目标端原本是否存在（false = 首次创建）。</summary>
    public bool TargetExpectedToExist { get; set; }

    /// <summary>回收位置（回收区命名空间）。</summary>
    public RecyclePath? RecyclePath { get; set; }

    /// <summary>冲突副本路径（KeepBoth 才有）：旧版本被改名到这里。</summary>
    public RelativePath? AlternateTargetPath { get; set; }

    /// <summary>
    /// 改名搬移的来源路径（目标端上的旧路径；只有 Move 动作才有）。
    ///
    /// 恢复判定靠它区分「搬成了」（旧路径没了）与「没搬成」（旧路径还在）。
    /// </summary>
    public RelativePath? MoveSourcePath { get; set; }

    /// <summary>
    /// 这次搬移是不是**目录整棵搬**（阶段 2）。
    ///
    /// 目录没有内容摘要可对：恢复判定只能看「新根在不在、旧根还在不在」，
    /// 拿文件的口径（比摘要）去判目录会永远落到「证据不足 → 人工」。
    /// </summary>
    public bool MoveSourceIsDirectory { get; set; }

    /// <summary>该操作出现过的记录类型。</summary>
    public HashSet<StateRecordType> Records { get; } = [];

    /// <summary>最后一条记录类型。</summary>
    public StateRecordType LastRecordType { get; set; } = StateRecordType.Unknown;

    /// <summary>是否已终结（完成 / 已被恢复器收敛 / 要求人工恢复）。</summary>
    public bool Resolved { get; set; }

    /// <summary>是否出现过某类记录。</summary>
    public bool Has(StateRecordType type) => Records.Contains(type);

    /// <summary>动作类型枚举（解析失败时返回 Unknown）。</summary>
    public Model.SyncAction ActionKind =>
        Enum.TryParse<Model.SyncAction>(Action, ignoreCase: false, out var parsed) ? parsed : Model.SyncAction.Unknown;
}
