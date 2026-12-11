namespace FileSync.Abstractions.Tasks;

/// <summary>冲突策略。默认 KeepBoth；PreferNewer 属显式风险策略。</summary>
public enum ConflictPolicy
{
    KeepBoth = 0,
    PreferNewer,
    PreferOlder,
    Manual,
}
