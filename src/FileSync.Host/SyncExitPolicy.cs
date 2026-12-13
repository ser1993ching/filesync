namespace FileSync.Host;

/// <summary>
/// 同步一轮之后的退出码判定（纯函数，可直接单测）。
///
/// 单独抽出来是因为「这一轮同步算不算成功」的判定是**对外契约**的一部分：
/// 脚本靠它决定是「重试」还是「叫人来处理」。把它从命令流程里抽出来，
/// 就能对每一种结果组合直接断言，不必真的造出「扫描不完整」这种现场。
///
/// 判定顺序（顺序本身也是契约）：
/// <list type="number">
/// <item>删除熔断 → 5：整份计划一项未执行，重试没有意义；</item>
/// <item>有失败项 → 4：可以重试；</item>
/// <item>扫描不完整 → 4：这一轮不允许删除、也没推进基线，不算收敛。</item>
/// </list>
/// </summary>
public static class SyncExitPolicy
{
    /// <summary>
    /// 判定一轮同步的退出码。
    /// </summary>
    /// <param name="destructiveAllowed">两侧扫描是否都完整（不完整就不允许删除结论）。</param>
    /// <param name="requiresConfirmation">是否因删除熔断而整份计划未执行。</param>
    /// <param name="failedCount">失败的计划项数量。</param>
    /// <returns><see cref="ExitCodes"/> 里的退出码。</returns>
    public static int Decide(bool destructiveAllowed, bool requiresConfirmation, int failedCount)
    {
        if (requiresConfirmation)
        {
            return ExitCodes.ManualInterventionRequired;
        }

        if (failedCount > 0)
        {
            return ExitCodes.SyncFailed;
        }

        if (!destructiveAllowed)
        {
            return ExitCodes.SyncFailed;
        }

        return ExitCodes.Success;
    }
}
