namespace FileSync.Abstractions.Tasks;

/// <summary>
/// 观察可信度。只有 Complete 的观察才允许产生"缺失即删除"的结论。
/// </summary>
public enum ObservationConfidence
{
    /// <summary>本轮未观察，状态未知。</summary>
    Unknown = 0,

    /// <summary>本轮观察完整，缺失可作为删除候选。</summary>
    Complete,

    /// <summary>本轮观察不完整（部分子树失败），缺失不得视为删除。</summary>
    Incomplete,

    /// <summary>端点不可用，本轮无有效观察。</summary>
    Unavailable,
}
