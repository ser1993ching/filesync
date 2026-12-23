using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Core.Model;

namespace FileSync.Core.Merge;

/// <summary>两端内容比较结果。</summary>
public enum ContentComparison
{
    /// <summary>缺少完整指纹，无法证明内容是否相同。</summary>
    Unknown = 0,
    Same,
    Different,
}

/// <summary>三方判定结果。</summary>
public sealed record MergeResult
{
    public required SyncDecision Decision { get; init; }

    /// <summary>判定依据，必须能对应到判定表的一行。</summary>
    public required string Reason { get; init; }

    /// <summary>是否是破坏性动作（删除），需要熔断保护。</summary>
    public required bool IsDestructive { get; init; }

    /// <summary>是否必须把冲突双方的版本都保留为可恢复副本。</summary>
    public required bool RequiresConflictCopy { get; init; }

    /// <summary>是否因无法判定而必须停止自动处理。</summary>
    public bool IsUnknown => Decision == SyncDecision.Unknown;

    /// <summary>
    /// 这是「改名 / 移动后的旧路径清理」——目标端那份是同一份文件换了个位置留下的旧副本，
    /// 必须**直接删除**（不进回收区）。
    ///
    /// ### 为什么需要单独一个标记（而不是新开一个 SyncDecision）
    ///
    /// 判定结论本身（<c>DeleteOnB</c> / <c>DeleteOnA</c>）是对的：那一侧确实多了一份该清掉的东西。
    /// 不同的只是**落点**：普通删除进回收区（用户可能反悔），
    /// 改名清理的旧副本是同一份文件的另一个名字，进回收区只会让用户每改一次名就多一条垃圾。
    /// 把「落到哪里」放在判定之后再决定，与 <c>ApplyDeleteMode</c> 同一个思路。
    /// </summary>
    public bool IsRenameCleanup { get; init; }

    /// <summary>
    /// 这条新增路径是**某次改名的终点**，值是同一侧的旧路径。
    ///
    /// ### 为什么判定结论本身不变
    ///
    /// 判定器看到的仍然是「这一侧多了个文件」→ <c>CreateOnB</c>。
    /// <c>RenamedFrom</c> 只是**追加一条线索**：告诉计划层
    /// 「这条新建其实是对端某次改名的终点，对端那份旧副本还在」。
    ///
    /// ### 谁来填
    ///
    /// <c>SyncEngine.RenameAdjusted</c>：它在改名配对成立时补这个字段
    /// （配对由 <c>RenameDetector</c> 给出，严格一对一）。
    /// 判定层自己不知道「谁改名了」——它只做三方比对。
    /// </summary>
    public RelativePath? RenamedFrom { get; init; }

    /// <summary>
    /// <see cref="RenamedFrom"/> 是个文件还是目录（阶段 2 目录级搬移用）。
    ///
    /// ### 为什么必须要这个字段
    ///
    /// 计划层需要知道「这一对改名能不能合成一次目录改名」，而目录改名有自己的硬门：
    /// **整棵子树里每一条都得当次改名解释**（详案 §5.1.1）。所以计划改写时要按粒度
    /// 分组统计 —— 分不清粒度就可能把「目录改名 + 里头改了一个文件」当成整棵搬，
    /// 那会把用户改过的文件版本换掉。
    ///
    /// ### 默认值
    ///
    /// <see cref="EntryKind.File"/>：阶段 1 的老行为就是文件级，缺省也不破坏它。
    /// </summary>
    public EntryKind RenamedFromKind { get; init; } = EntryKind.File;
}

/// <summary>
/// 三方判定（v3 同步引擎 §5）。
///
/// 规则要点：
/// 1. 先排除扫描不完整、端点不可用、名称冲突等情况，再执行判定表；
/// 2. "已变"必须由完整指纹证明，时间戳差异不代表内容变化；
/// 3. 指纹缺失或无法计算时状态为 Unknown，不得猜测。
/// </summary>
public static class ThreeWayMerge
{
    public static MergeResult Decide(PathState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        if (state.HasNameConflict)
        {
            return Unknown("两端名称折叠冲突，停止该路径的自动写入");
        }

        var aMissing = !state.A.Exists;
        var bMissing = !state.B.Exists;

        // 未扫描到不能写成不存在。
        if (aMissing && state.A.Confidence != ObservationConfidence.Complete)
        {
            return Unknown($"A 端未观察到该路径，但本轮观察为 {state.A.Confidence}，不能判定为删除");
        }

        if (bMissing && state.B.Confidence != ObservationConfidence.Complete)
        {
            return Unknown($"B 端未观察到该路径，但本轮观察为 {state.B.Confidence}，不能判定为删除");
        }

        var baseExists = state.Base is { Exists: true };

        if (!baseExists)
        {
            return DecideWithoutBase(state, aMissing, bMissing);
        }

        return DecideWithBase(state, aMissing, bMissing);
    }

    private static MergeResult DecideWithoutBase(PathState state, bool aMissing, bool bMissing)
    {
        if (aMissing && bMissing)
        {
            return new MergeResult
            {
                Decision = SyncDecision.NoAction,
                Reason = "Base、A、B 三端都不存在",
                IsDestructive = false,
                RequiresConflictCopy = false,
            };
        }

        if (aMissing)
        {
            return new MergeResult
            {
                Decision = SyncDecision.CreateOnA,
                Reason = "Base 不存在，B 存在 → B → A 新建",
                IsDestructive = false,
                RequiresConflictCopy = false,
            };
        }

        if (bMissing)
        {
            return new MergeResult
            {
                Decision = SyncDecision.CreateOnB,
                Reason = "Base 不存在，A 存在 → A → B 新建",
                IsDestructive = false,
                RequiresConflictCopy = false,
            };
        }

        var comparison = CompareContent(state.A, state.B);
        if (comparison == ContentComparison.Unknown)
        {
            return Unknown("Base 不存在且两端都存在，但缺少完整指纹，无法证明内容是否相同");
        }

        return comparison == ContentComparison.Same
            ? new MergeResult
            {
                Decision = SyncDecision.AdoptAsBase,
                Reason = "Base 不存在，A、B 内容相同 → 接纳为共同初始内容并更新 Base",
                IsDestructive = false,
                RequiresConflictCopy = false,
            }
            : new MergeResult
            {
                Decision = SyncDecision.KeepBothConflict,
                Reason = "Base 不存在，A、B 内容不同 → 首轮/新增冲突，默认 KeepBoth",
                IsDestructive = false,
                RequiresConflictCopy = true,
            };
    }

    private static MergeResult DecideWithBase(PathState state, bool aMissing, bool bMissing)
    {
        if (aMissing && bMissing)
        {
            return new MergeResult
            {
                Decision = SyncDecision.DeleteBoth,
                Reason = "Base 存在，A、B 均已删除 → 确认墓碑后清理 Base 记录",
                IsDestructive = true,
                RequiresConflictCopy = false,
            };
        }

        if (aMissing)
        {
            var bChangedOnly = IsChanged(state.B, state.Base);
            if (bChangedOnly is null)
            {
                return Unknown("Base 存在且 A 已删除，但缺少完整指纹，无法判断 B 是否也变化");
            }

            return bChangedOnly == true
                ? new MergeResult
                {
                    Decision = SyncDecision.DeleteModifyConflict,
                    Reason = "Base 存在，A 已删除、B 已修改 → 删除/修改冲突，保留修改版并提示",
                    IsDestructive = false,
                    RequiresConflictCopy = true,
                }
                : new MergeResult
                {
                    Decision = SyncDecision.DeleteOnB,
                    Reason = "Base 存在，A 已删除、B 未变 → 删除 B（先回收），记录墓碑",
                    IsDestructive = true,
                    RequiresConflictCopy = false,
                };
        }

        if (bMissing)
        {
            var aChangedOnly = IsChanged(state.A, state.Base);
            if (aChangedOnly is null)
            {
                return Unknown("Base 存在且 B 已删除，但缺少完整指纹，无法判断 A 是否也变化");
            }

            return aChangedOnly == true
                ? new MergeResult
                {
                    Decision = SyncDecision.DeleteModifyConflict,
                    Reason = "Base 存在，A 已修改、B 已删除 → 修改/删除冲突，保留修改版并提示",
                    IsDestructive = false,
                    RequiresConflictCopy = true,
                }
                : new MergeResult
                {
                    Decision = SyncDecision.DeleteOnA,
                    Reason = "Base 存在，A 未变、B 已删除 → 删除 A（先回收），记录墓碑",
                    IsDestructive = true,
                    RequiresConflictCopy = false,
                };
        }

        var aChangedResult = IsChanged(state.A, state.Base);
        var bChangedResult = IsChanged(state.B, state.Base);
        if (aChangedResult is null || bChangedResult is null)
        {
            return Unknown("Base 存在且两端都在，但缺少完整指纹，无法判断哪一侧变化");
        }

        var aChanged = aChangedResult.Value;
        var bChanged = bChangedResult.Value;

        if (!aChanged && !bChanged)
        {
            return new MergeResult
            {
                Decision = SyncDecision.NoAction,
                Reason = "Base 存在，A、B 均未变",
                IsDestructive = false,
                RequiresConflictCopy = false,
            };
        }

        if (aChanged && !bChanged)
        {
            return new MergeResult
            {
                Decision = SyncDecision.UpdateOnB,
                Reason = "Base 存在，A 已变、B 未变 → A → B",
                IsDestructive = false,
                RequiresConflictCopy = false,
            };
        }

        if (!aChanged && bChanged)
        {
            return new MergeResult
            {
                Decision = SyncDecision.UpdateOnA,
                Reason = "Base 存在，A 未变、B 已变 → B → A",
                IsDestructive = false,
                RequiresConflictCopy = false,
            };
        }

        var comparison = CompareContent(state.A, state.B);
        if (comparison == ContentComparison.Unknown)
        {
            return Unknown("Base 存在且两端都变化，但缺少完整指纹，无法判断两端内容是否相同");
        }

        return comparison == ContentComparison.Same
            ? new MergeResult
            {
                Decision = SyncDecision.AdoptAsBase,
                Reason = "Base 存在，A、B 都已变但内容相同 → 更新 Base，不复制",
                IsDestructive = false,
                RequiresConflictCopy = false,
            }
            : new MergeResult
            {
                Decision = SyncDecision.KeepBothConflict,
                Reason = "Base 存在，A、B 都已变且内容不同 → 冲突，默认 KeepBoth",
                IsDestructive = false,
                RequiresConflictCopy = true,
            };
    }

    /// <summary>
    /// 判断某侧相对 Base 是否变化。缺少完整指纹时返回 null（不可判定），不得猜测。
    /// </summary>
    private static bool? IsChanged(SideObservation side, BaseEntry? baseEntry)
    {
        if (side.Fingerprint is not { Kind: FingerprintKind.Full } || baseEntry?.Fingerprint is not { Kind: FingerprintKind.Full })
        {
            return null;
        }

        return !string.Equals(side.Fingerprint.Value, baseEntry.Fingerprint.Value, StringComparison.Ordinal);
    }

    private static ContentComparison CompareContent(SideObservation a, SideObservation b)
    {
        if (a.Fingerprint is not { Kind: FingerprintKind.Full } || b.Fingerprint is not { Kind: FingerprintKind.Full })
        {
            return ContentComparison.Unknown;
        }

        return string.Equals(a.Fingerprint.Value, b.Fingerprint.Value, StringComparison.Ordinal)
            ? ContentComparison.Same
            : ContentComparison.Different;
    }

    private static MergeResult Unknown(string reason) => new()
    {
        Decision = SyncDecision.Unknown,
        Reason = reason,
        IsDestructive = false,
        RequiresConflictCopy = false,
    };
}
