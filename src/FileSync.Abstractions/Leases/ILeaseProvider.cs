namespace FileSync.Abstractions.Leases;

/// <summary>租约标识。破坏性操作前必须复核持有者 LeaseId 匹配。</summary>
public readonly record struct LeaseId(string Value)
{
    public bool IsEmpty => string.IsNullOrEmpty(Value);

    public override string ToString() => Value;
}

/// <summary>任务租约内容（v3 NAS 适配层 §8）。</summary>
public sealed record TaskLease
{
    public required string TaskId { get; init; }

    public required LeaseId LeaseId { get; init; }

    /// <summary>持有者标识（机器 + 用户）。</summary>
    public required string OwnerId { get; init; }

    /// <summary>进程实例标识，用于识别进程重启后的失活持有者。</summary>
    public required string ProcessInstanceId { get; init; }

    public required DateTimeOffset AcquiredAtUtc { get; init; }

    public required DateTimeOffset ExpiresAtUtc { get; init; }

    public required int FormatVersion { get; init; } = 1;
}

/// <summary>租约获取结果。</summary>
public sealed record LeaseAcquireResult
{
    public required bool Acquired { get; init; }

    public TaskLease? Lease { get; init; }

    /// <summary>被拒绝时的原因（如已被他人持有）。</summary>
    public string? Reason { get; init; }

    /// <summary>当前持有者信息（不含凭据）。</summary>
    public TaskLease? ExistingLease { get; init; }
}

/// <summary>
/// 任务租约提供方。跨客户端互斥；不支持可靠锁文件语义的端点禁止多客户端模式。
/// </summary>
public interface ILeaseProvider
{
    ValueTask<LeaseAcquireResult> TryAcquireAsync(string taskId, TimeSpan duration, CancellationToken ct);

    ValueTask<bool> TryRenewAsync(LeaseId leaseId, TimeSpan duration, CancellationToken ct);

    /// <summary>仅允许删除 LeaseId 匹配的文件。</summary>
    ValueTask ReleaseAsync(LeaseId leaseId, CancellationToken ct);

    ValueTask<TaskLease?> QueryAsync(string taskId, CancellationToken ct);
}
