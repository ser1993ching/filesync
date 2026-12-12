using FileSync.Abstractions.Endpoints;

namespace FileSync.Engine.Recovery;

/// <summary>
/// 启动恢复判定表（docs/v3-文件操作事务与崩溃恢复.md §5）。
///
/// 判定是纯函数：输入证据，输出一行判定，不做任何 I/O。
/// 这样每一行都能单独用测试钉住（任务卡 T1.6：每行一个测试）。
/// </summary>
public static class RecoveryDecider
{
    /// <summary>
    /// 按七行判定表判定文件复制/覆盖类操作。
    ///
    /// 判定顺序（严格按证据分支，不得猜测）：
    /// 1. 目标已是预期新内容 → 补记并幂等推进 Base；
    /// 2. 目标与预期新/旧内容都不匹配 → TargetChanged，停手重扫；
    /// 3. 临时文件完整 → 重放提交阶段（目标仍是旧版）或校验回收版本后继续提交（目标已空）；
    /// 4. 临时文件不完整 → 源端已变则丢弃重扫，否则删除临时文件并标 Retryable；
    /// 5. 没有临时文件 → 目标缺失且旧版本在回收区则回滚旧版本，其余按证据不足处理。
    /// </summary>
    public static RecoveryDecision Decide(RecoveryEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);

        var operation = evidence.Operation;

        // 行 1：正式目标内容等于预期新内容 → 补写提交记录，再幂等推进 Base。
        if (evidence.TargetIsNewVersion)
        {
            return RecoveryDecision.AlreadyCommitted;
        }

        // 行 4：正式目标与预期新/旧内容都不匹配 → TargetChanged，停止自动恢复并重新扫描。
        if (evidence.TargetExists)
        {
            if (evidence.TargetIsDirectory || !evidence.TargetIsOldVersion)
            {
                return RecoveryDecision.TargetChanged;
            }
        }

        // 临时文件完整且校验通过。
        if (evidence.TempExists && evidence.TempMatchesExpected)
        {
            // 行 2：临时文件完整，正式目标仍符合预期旧状态 → 重新执行提交阶段
            //（必须包含「旧目标移入回收区」，否则原子替换会静默覆盖旧版本）。
            if (evidence.TargetIsOldVersion)
            {
                return RecoveryDecision.ReplayCommit;
            }

            // 正式目标已不在（降级协议窗口 / KeepBoth 把旧版本改名的场景）。
            if (!evidence.TargetExists)
            {
                // 行 5：旧目标已进入回收区、新目标尚未提交 → 验证回收版本后继续提交。
                if (evidence.RecycleExists && evidence.RecycleMatchesOldVersion)
                {
                    return RecoveryDecision.ReplayCommitAfterRecycle;
                }

                // KeepBoth：旧版本被改名到冲突副本 → 同样可以继续提交。
                if (evidence.AlternateExists && evidence.AlternateIsOldVersion)
                {
                    return RecoveryDecision.ReplayCommitAfterRecycle;
                }

                // 首次创建（目标原本就不存在）：没有旧版本要保护，直接重放提交。
                if (!operation.TargetExpectedToExist)
                {
                    return RecoveryDecision.ReplayCommit;
                }

                // 目标缺失、旧版本也不在回收区：证据不足，禁止猜测。
                return RecoveryDecision.RecoveryRequired;
            }
        }

        // 临时文件存在但不完整（或与预期不符）。
        if (evidence.TempExists)
        {
            // 行 6：源端已变化，临时文件内容与源预期不符 → 丢弃/隔离临时文件，重新扫描。
            if (!evidence.SourceAvailable || !evidence.SourceMatchesExpected)
            {
                return evidence.SourceAvailable
                    ? RecoveryDecision.DiscardTemporaryRescan
                    : RecoveryDecision.Undetermined;
            }

            // 行 3：临时文件不完整，正式目标仍是旧版本 → 安全删除临时文件，标记 Retryable。
            return RecoveryDecision.DiscardTemporaryRetryable;
        }

        // 没有临时文件可用。
        if (evidence.TargetIsOldVersion)
        {
            // 目标仍是旧版：操作还没到提交阶段，临时文件已不存在 → 标记可重试，不动目标。
            return RecoveryDecision.DiscardTemporaryRetryable;
        }

        if (!evidence.TargetExists)
        {
            // 行 5 的退化分支：旧版本在回收区、新版本不可用 → 回滚旧版本，不得留下空目标。
            if (evidence.RecycleExists && evidence.RecycleMatchesOldVersion)
            {
                return RecoveryDecision.RestoreFromRecycle;
            }

            // KeepBoth：旧版本在冲突副本里 → 同样必须把它搬回，不得留下空目标。
            if (evidence.AlternateExists && evidence.AlternateIsOldVersion)
            {
                return RecoveryDecision.RestoreFromRecycle;
            }

            // 首次创建且什么都没发生 → 无事可做。
            if (!operation.TargetExpectedToExist)
            {
                return RecoveryDecision.NothingToDo;
            }

            // 目标缺失、旧版本不在回收区、也没有临时文件：证据不足。
            return RecoveryDecision.RecoveryRequired;
        }

        return RecoveryDecision.RecoveryRequired;
    }
}
