namespace FileSync.Abstractions.Tasks;

/// <summary>
/// 删除落点策略（逐侧配置）。
///
/// 产品默认是 <see cref="Recycle"/>：删除先移入该端点的回收区，旧版本可恢复。
/// <see cref="Permanent"/> 直接销毁内容、**不可恢复**，因此只允许显式配置
/// （<c>task add --recycle-b permanent --i-accept-unrecoverable-deletes</c>），
/// 并要求每一条永久删除都留下审计记录（路径 / 大小 / 时间 / OperationId）。
///
/// 为什么不做成「全局默认永久删除」：NAS 常常是某个文件的唯一副本或归档目的地，
/// A 侧一次误删在回收区下可救、在永久删除下不可救。回收区是第一道防线，
/// 熔断（比例 + 绝对数）是第二道；选择 <see cref="Permanent"/> 只解除第一道，
/// 第二道照常生效。
/// </summary>
public enum DeleteMode
{
    /// <summary>移入该端点回收区（可恢复）。产品默认。</summary>
    Recycle = 0,

    /// <summary>直接删除，不可恢复；必须显式承认并留审计记录。</summary>
    Permanent = 1,
}
