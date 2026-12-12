namespace FileSync.Core.Model;

/// <summary>
/// 三方判定结果（v3 同步引擎 §5 判定表）。Unknown 表示不可判定，必须转为重扫或人工处理。
/// </summary>
public enum SyncDecision
{
    /// <summary>无需动作。</summary>
    NoAction = 0,

    /// <summary>A → B 新建。</summary>
    CreateOnB,

    /// <summary>B → A 新建。</summary>
    CreateOnA,

    /// <summary>A → B 更新。</summary>
    UpdateOnB,

    /// <summary>B → A 更新。</summary>
    UpdateOnA,

    /// <summary>A/B 内容相同，只更新 Base，不复制。</summary>
    AdoptAsBase,

    /// <summary>首轮或新增冲突，默认 KeepBoth。</summary>
    KeepBothConflict,

    /// <summary>删除 B（先回收），记录墓碑。</summary>
    DeleteOnB,

    /// <summary>删除 A（先回收），记录墓碑。</summary>
    DeleteOnA,

    /// <summary>两端均删除，确认墓碑后清理 Base 记录。</summary>
    DeleteBoth,

    /// <summary>删除/修改冲突，保留修改版并提示。</summary>
    DeleteModifyConflict,

    /// <summary>不可判定（扫描不完整、指纹缺失、名称冲突等）。</summary>
    Unknown,

    // 目录动作追加在末尾，保持既有持久化枚举值不变。
    CreateDirectoryOnA,
    CreateDirectoryOnB,
    AdoptDirectoryBase,
    DeleteDirectoryOnA,
    DeleteDirectoryOnB,
    RemoveDirectoryBase,
}
