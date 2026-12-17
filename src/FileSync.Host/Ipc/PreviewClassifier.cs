using FileSync.Abstractions.Ipc;
using FileSync.Core.Model;
using FileSync.Engine.Reconcile;

namespace FileSync.Host.Ipc;

/// <summary>
/// 把判定结果翻译成「用户看得懂的差异分类」（T4.3 预览统计区与差异明细共用这一套口径）。
///
/// ### 为什么要有这一层
///
/// 判定层的枚举（<see cref="SyncDecision"/>）是**引擎内部语义**
/// （<c>UpdateOnB</c>、<c>DeleteBoth</c>、<c>AdoptAsBase</c>……），
/// 直接端给用户会让人看不懂「A→B 更新」到底意味着什么。
/// 这里把它翻成七类：**相同 / 仅 A 有 / 仅 B 有 / 两侧不同 / 冲突 / 删除 / 需人工**。
///
/// ### 分类必须与判定一一对应
///
/// 任何一个判定都要落到且只落到一类里 —— 否则统计数字会互相咬不上
/// （「总数 = 各分类之和」是 UI 展示时最容易被用户当场验算的等式）。
/// </summary>
public static class PreviewClassifier
{
    /// <summary>把一条判定分类。</summary>
    public static PreviewCategory Classify(PathDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);

        // ★ 排除项先判：它不是「未知」，是用户主动不看的东西（T4.5）。
        if (decision.Excluded)
        {
            return PreviewCategory.Excluded;
        }

        return decision.Result.Decision switch
        {
            SyncDecision.NoAction => PreviewCategory.Same,
            SyncDecision.AdoptAsBase => PreviewCategory.Same,
            SyncDecision.AdoptDirectoryBase => PreviewCategory.Same,

            SyncDecision.CreateOnB => PreviewCategory.OnlyOnA,
            SyncDecision.CreateDirectoryOnB => PreviewCategory.OnlyOnA,
            SyncDecision.CreateOnA => PreviewCategory.OnlyOnB,
            SyncDecision.CreateDirectoryOnA => PreviewCategory.OnlyOnB,

            SyncDecision.UpdateOnB => PreviewCategory.Different,
            SyncDecision.UpdateOnA => PreviewCategory.Different,

            SyncDecision.KeepBothConflict => PreviewCategory.Conflict,
            SyncDecision.DeleteModifyConflict => PreviewCategory.Conflict,

            SyncDecision.DeleteOnA => PreviewCategory.Delete,
            SyncDecision.DeleteOnB => PreviewCategory.Delete,
            SyncDecision.DeleteBoth => PreviewCategory.Delete,
            SyncDecision.DeleteDirectoryOnA => PreviewCategory.Delete,
            SyncDecision.DeleteDirectoryOnB => PreviewCategory.Delete,
            SyncDecision.RemoveDirectoryBase => PreviewCategory.Delete,

            // Unknown 与任何没列出的判定都进「需人工」：宁可多报一条，
            // 也不能把「判不出来」悄悄算进「相同」或「删除」里。
            _ => PreviewCategory.Attention,
        };
    }

    /// <summary>把一条判定变成差异明细的一行。</summary>
    public static PreviewEntry ToEntry(PathDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);

        var isDirectory = decision.A?.Kind == FileSync.Abstractions.Endpoints.EntryKind.Directory
            || decision.B?.Kind == FileSync.Abstractions.Endpoints.EntryKind.Directory;

        return new PreviewEntry
        {
            Path = decision.Path.Value,
            Category = Classify(decision),
            IsDirectory = isDirectory,
            LengthA = decision.A is { Exists: true } a ? a.Length : 0,
            LengthB = decision.B is { Exists: true } b ? b.Length : 0,
            ModifiedA = decision.A is { Exists: true } ma ? ma.LastWriteTimeUtc : null,
            ModifiedB = decision.B is { Exists: true } mb ? mb.LastWriteTimeUtc : null,
            HashA = HashPrefix(decision.A),
            HashB = HashPrefix(decision.B),
        };
    }

    /// <summary>内容摘要前缀（十六进制 8 位；没有摘要时为 null）。</summary>
    private static string? HashPrefix(SideObservation? observation)
    {
        var value = observation?.Fingerprint?.Value;

        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        return value.Length <= 8 ? value : value[..8];
    }
}
