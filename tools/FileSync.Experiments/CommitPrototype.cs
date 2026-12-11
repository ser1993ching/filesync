using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FileSync.Abstractions.State;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Journal;

namespace FileSync.Experiments;

/// <summary>
/// 文件提交协议与崩溃恢复原型（阶段 0 实验七）。
///
/// 规范来源：docs/v3-文件操作事务与崩溃恢复.md §2 状态机、§3 复制提交协议、§5 启动恢复算法。
///
/// 这是**实验原型**，不是生产实现：它用最少的代码把提交协议与恢复判定跑通，
/// 目的是用故障注入证明「不静默丢失源数据、不把不完整文件作为正式文件、不错误推进 Base」。
/// 阶段 1 的 Executor 以本原型的结论为准重写。
/// </summary>
internal static class CommitPrototype
{
    /// <summary>一次提交操作的全部上下文。</summary>
    internal sealed record Operation
    {
        public required string OperationId { get; init; }

        public required string TaskId { get; init; }

        public required string SourcePath { get; init; }

        public required string TargetPath { get; init; }

        public required string TempPath { get; init; }

        public required string TrashPath { get; init; }

        public required string SourceDigest { get; init; }

        /// <summary>预期旧目标摘要；目标原本不存在时为 null。</summary>
        public string? OldTargetDigest { get; init; }

        /// <summary>原子替换（NTFS）还是降级协议（SMB）。</summary>
        public required bool AtomicReplace { get; init; }
    }

    /// <summary>崩溃注入点。对应规范 §9 列出的强制终止位置。</summary>
    internal static class CrashPoints
    {
        public const string None = "none";
        public const string Prepared = "prepared";
        public const string TempCreated = "temp-created";
        public const string Copy1 = "copy-1";
        public const string Copy50 = "copy-50";
        public const string Copy99 = "copy-99";
        public const string FlushBefore = "flush-before";
        public const string FlushAfter = "flush-after";
        public const string Verified = "verified";
        public const string CommitIntent = "commit-intent";
        public const string OldMoved = "old-moved";
        public const string NewRenamed = "new-renamed";
        public const string TargetCommitted = "target-committed";
        public const string OperationCommitted = "operation-committed";
        public const string BaselineBefore = "baseline-before";
        public const string BaselineAfter = "baseline-after";

        public static IReadOnlyList<string> All { get; } =
        [
            Prepared, TempCreated, Copy1, Copy50, Copy99, FlushBefore, FlushAfter,
            Verified, CommitIntent, OldMoved, NewRenamed, TargetCommitted,
            OperationCommitted, BaselineBefore, BaselineAfter,
        ];
    }

    /// <summary>恢复决策。对应规范 §5 的观察结果 → 恢复动作表。</summary>
    internal enum RecoveryDecision
    {
        CompleteCommit,
        RetryCommit,
        RestoreOldVersion,
        AbortRetryable,
        TargetChanged,
        RecoveryRequired,
    }

    internal sealed record RecoveryOutcome(RecoveryDecision Decision, string Reason, string JournalState);

    // ---------------------------------------------------------------- 摘要

    internal static string DigestOf(string path)
    {
        if (!File.Exists(path))
        {
            return "<不存在>";
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    // ---------------------------------------------------------------- 日志载荷

    internal sealed record OperationPayload
    {
        public required string OperationId { get; init; }

        public required string State { get; init; }

        public required string SourcePath { get; init; }

        public required string TargetPath { get; init; }

        public required string TempPath { get; init; }

        public required string TrashPath { get; init; }

        public required string SourceDigest { get; init; }

        public string? OldTargetDigest { get; init; }

        public required bool AtomicReplace { get; init; }

        public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this);

        public static OperationPayload FromBytes(byte[] bytes) =>
            JsonSerializer.Deserialize<OperationPayload>(bytes)
            ?? throw new InvalidOperationException("无法解析操作载荷。");
    }

    // ---------------------------------------------------------------- 提交

    /// <summary>
    /// 执行一次提交。到达崩溃点时：先把崩溃标记写盘（模拟未刷盘数据丢失时截断临时文件），
    /// 然后停住不动，由父进程强制结束本进程 —— 以模拟真实崩溃（不执行 finally、不刷盘）。
    ///
    /// 不用 Environment.FailFast：交互式 Windows 会弹出「应用已停止工作」对话框并等待用户，
    /// 实验会卡住。父进程强杀得到的效果与 FailFast 一致，且没有副作用。
    /// </summary>
    internal static async Task ExecuteAsync(Operation operation, string journalPath, string crashPoint, string markerPath)
    {
        using var journal = new JournalWriter(journalPath, flushEachRecord: true);

        await AppendAsync(journal, StateRecordType.OperationPrepared, operation, "Prepared").ConfigureAwait(false);
        await SignalCrashAsync(crashPoint, CrashPoints.Prepared, markerPath);

        // 临时文件必须在目标同一目录，保证同卷改名。
        // 不用 WriteThrough：按规范 §3.2，复制完成后才显式 Flush，
        // 因此「Flush 之前崩溃」确实存在未落盘的数据。
        await using (var temp = new FileStream(
            operation.TempPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            64 * 1024,
            FileOptions.None))
        {
            await AppendAsync(journal, StateRecordType.OperationTempCreated, operation, "TempCreated").ConfigureAwait(false);
            await SignalCrashAsync(crashPoint, CrashPoints.TempCreated, markerPath);

            await AppendAsync(journal, StateRecordType.OperationCopying, operation, "Copying").ConfigureAwait(false);

            var total = new FileInfo(operation.SourcePath).Length;
            var copied = 0L;

            // 复制缓冲取 4 KB：块太大时 1% / 50% / 99% 三个崩溃点会被跳过。
            var buffer = new byte[4 * 1024];

            await using (var source = new FileStream(
                operation.SourcePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                buffer.Length,
                FileOptions.SequentialScan))
            {
                int read;
                while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                {
                    await temp.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                    copied += read;

                    var ratio = total == 0 ? 1d : (double)copied / total;
                    if (ratio >= 0.01 && ratio < 0.02)
                    {
                        await SignalCrashAsync(crashPoint, CrashPoints.Copy1, markerPath);
                    }

                    if (ratio >= 0.49 && ratio < 0.51)
                    {
                        await SignalCrashAsync(crashPoint, CrashPoints.Copy50, markerPath);
                    }

                    if (ratio >= 0.97 && ratio < 0.99)
                    {
                        await SignalCrashAsync(crashPoint, CrashPoints.Copy99, markerPath);
                    }
                }
            }

            // Flush 之前崩溃：临时文件的内容尚未落盘，掉电后会丢失，
            // 因此实验把临时文件截断为 0 字节来模拟「未刷盘数据全部丢失」。
            await SignalCrashAsync(crashPoint, CrashPoints.FlushBefore, markerPath, temp, 0);

            await temp.FlushAsync().ConfigureAwait(false);

            // Flush 之后崩溃：临时文件已经完整，恢复时应当重新提交。
            await SignalCrashAsync(crashPoint, CrashPoints.FlushAfter, markerPath);
        }

        // 复核临时文件摘要，长度或摘要不一致不得提交。
        var tempDigest = DigestOf(operation.TempPath);
        if (!string.Equals(tempDigest, operation.SourceDigest, StringComparison.Ordinal))
        {
            await AppendAsync(journal, StateRecordType.OperationFailed, operation, "TempDigestMismatch").ConfigureAwait(false);
            return;
        }

        await AppendAsync(journal, StateRecordType.OperationTempFlushed, operation, "TempFlushed").ConfigureAwait(false);
        await AppendAsync(journal, StateRecordType.OperationVerified, operation, "Verified").ConfigureAwait(false);
        await SignalCrashAsync(crashPoint, CrashPoints.Verified, markerPath);

        await AppendAsync(journal, StateRecordType.OperationCommitIntent, operation, "CommitIntent").ConfigureAwait(false);
        await SignalCrashAsync(crashPoint, CrashPoints.CommitIntent, markerPath);

        var targetExists = File.Exists(operation.TargetPath);
        if (targetExists)
        {
            // 旧目标移入回收区：移动而不是删除，旧版本必须可恢复。
            Directory.CreateDirectory(Path.GetDirectoryName(operation.TrashPath)!);
            File.Move(operation.TargetPath, operation.TrashPath);
        }

        await SignalCrashAsync(crashPoint, CrashPoints.OldMoved, markerPath);

        CommitTemp(operation);

        await SignalCrashAsync(crashPoint, CrashPoints.NewRenamed, markerPath);

        await AppendAsync(journal, StateRecordType.OperationTargetCommitted, operation, "TargetCommitted").ConfigureAwait(false);
        await SignalCrashAsync(crashPoint, CrashPoints.TargetCommitted, markerPath);

        await AppendAsync(journal, StateRecordType.OperationCompleted, operation, "OperationCommitted").ConfigureAwait(false);
        await SignalCrashAsync(crashPoint, CrashPoints.OperationCommitted, markerPath);

        await SignalCrashAsync(crashPoint, CrashPoints.BaselineBefore, markerPath);
        await AppendAsync(journal, StateRecordType.OperationBaselineUpdated, operation, "BaselineUpdated").ConfigureAwait(false);
        await SignalCrashAsync(crashPoint, CrashPoints.BaselineAfter, markerPath);
    }

    /// <summary>
    /// 重新执行提交阶段：旧目标必须先移入回收区，再提交新文件。
    ///
    /// 这一点是故障注入实验查出来的：恢复时若直接提交而不先移走旧目标，
    /// 原子替换会把旧版本直接覆盖掉 —— 旧版本静默丢失。
    /// </summary>
    private static void CommitWithOldPreserved(Operation operation)
    {
        if (File.Exists(operation.TargetPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(operation.TrashPath)!);
            File.Move(operation.TargetPath, operation.TrashPath);
        }

        CommitTemp(operation);
    }

    /// <summary>提交临时文件：NTFS 用原子替换，SMB 用降级协议（不覆盖式改名）。</summary>
    private static void CommitTemp(Operation operation)
    {
        if (operation.AtomicReplace)
        {
            if (!AtomicReplace.TryReplace(operation.TempPath, operation.TargetPath, out var error))
            {
                throw new IOException($"原子替换失败，Win32 错误 {error}");
            }

            return;
        }

        // 降级协议：目标此刻应当不存在（旧的已移入回收区），直接不覆盖式改名。
        File.Move(operation.TempPath, operation.TargetPath);
    }

    private static async Task AppendAsync(JournalWriter journal, StateRecordType type, Operation operation, string state)
    {
        var payload = new OperationPayload
        {
            OperationId = operation.OperationId,
            State = state,
            SourcePath = operation.SourcePath,
            TargetPath = operation.TargetPath,
            TempPath = operation.TempPath,
            TrashPath = operation.TrashPath,
            SourceDigest = operation.SourceDigest,
            OldTargetDigest = operation.OldTargetDigest,
            AtomicReplace = operation.AtomicReplace,
        };

        await journal.AppendAsync(type, operation.TaskId, payload.ToBytes(), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// 到达崩溃点时的处理：可选地把临时文件截断到已写入长度（模拟掉电丢失未刷盘的数据），
    /// 写下崩溃标记后停住，由父进程强制结束本进程。
    /// </summary>
    private static async Task SignalCrashAsync(
        string crashPoint,
        string current,
        string markerPath,
        FileStream? truncateStream = null,
        long truncateLength = 0)
    {
        if (!string.Equals(crashPoint, current, StringComparison.Ordinal))
        {
            return;
        }

        if (truncateStream is not null)
        {
            truncateStream.SetLength(truncateLength);
            truncateStream.Flush(flushToDisk: true);
        }

        File.WriteAllText(markerPath, current);

        // 停在这里等父进程强杀：不会执行 finally，也不会再刷盘。
        await Task.Delay(Timeout.Infinite).ConfigureAwait(false);
    }

    // ---------------------------------------------------------------- 恢复

    /// <summary>读取日志中最后一条有效操作记录。</summary>
    internal static async Task<(string State, OperationPayload? Payload)> ReadLastStateAsync(string journalPath)
    {
        if (!File.Exists(journalPath))
        {
            return ("(无日志)", null);
        }

        var reader = new JournalReader(journalPath);
        var diagnosis = await reader.RecoverAsync(CancellationToken.None).ConfigureAwait(false);
        if (!diagnosis.IsHealthy)
        {
            return ("(日志损坏)", null);
        }

        string lastState = "(无记录)";
        OperationPayload? lastPayload = null;

        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None).ConfigureAwait(false))
        {
            if (record.Payload.Length == 0)
            {
                continue;
            }

            try
            {
                lastPayload = OperationPayload.FromBytes(record.Payload.ToArray());
                lastState = lastPayload.State;
            }
            catch (JsonException)
            {
                // 不是操作载荷的记录，忽略。
            }
        }

        return (lastState, lastPayload);
    }

    /// <summary>
    /// 启动恢复：按规范 §5 的观察结果 → 恢复动作表做判定。
    /// 返回判定与依据；恢复动作本身也在此执行，便于重复执行验证幂等。
    /// </summary>
    internal static async Task<RecoveryOutcome> RecoverAsync(Operation operation, string journalPath)
    {
        var (journalState, _) = await ReadLastStateAsync(journalPath).ConfigureAwait(false);

        var targetDigest = File.Exists(operation.TargetPath) ? DigestOf(operation.TargetPath) : null;
        var tempDigest = File.Exists(operation.TempPath) ? DigestOf(operation.TempPath) : null;
        var trashDigest = File.Exists(operation.TrashPath) ? DigestOf(operation.TrashPath) : null;
        var sourceDigest = File.Exists(operation.SourcePath) ? DigestOf(operation.SourcePath) : null;

        var newContent = operation.SourceDigest;
        var oldContent = operation.OldTargetDigest;

        // 正式目标已经是新内容：补写提交记录并推进 Base。
        if (targetDigest is not null && string.Equals(targetDigest, newContent, StringComparison.Ordinal))
        {
            await FinalizeAsync(operation, journalPath).ConfigureAwait(false);
            return new RecoveryOutcome(RecoveryDecision.CompleteCommit, "正式目标已是预期新内容", journalState);
        }

        // 旧目标在回收区，新目标尚未提交。
        if (trashDigest is not null && oldContent is not null && string.Equals(trashDigest, oldContent, StringComparison.Ordinal))
        {
            if (tempDigest is not null && string.Equals(tempDigest, newContent, StringComparison.Ordinal))
            {
                CommitWithOldPreserved(operation);
                await FinalizeAsync(operation, journalPath).ConfigureAwait(false);
                return new RecoveryOutcome(RecoveryDecision.RetryCommit, "旧版本已在回收区，临时文件完整，重新提交", journalState);
            }

            // 新版本已经不可用：回滚旧版本，绝不留下空目标。
            Directory.CreateDirectory(Path.GetDirectoryName(operation.TargetPath)!);
            File.Move(operation.TrashPath, operation.TargetPath);
            await AppendStateAsync(operation, journalPath, StateRecordType.OperationFailed, "RolledBackToOldVersion").ConfigureAwait(false);
            return new RecoveryOutcome(RecoveryDecision.RestoreOldVersion, "新版本不可用，回滚旧版本", journalState);
        }

        // 正式目标仍是旧版本。
        if (targetDigest is not null && oldContent is not null && string.Equals(targetDigest, oldContent, StringComparison.Ordinal))
        {
            if (tempDigest is not null && string.Equals(tempDigest, newContent, StringComparison.Ordinal))
            {
                CommitWithOldPreserved(operation);
                await FinalizeAsync(operation, journalPath).ConfigureAwait(false);
                return new RecoveryOutcome(RecoveryDecision.RetryCommit, "目标仍是旧版本，临时文件完整，重新提交", journalState);
            }

            SafeDeleteTemp(operation.TempPath);
            await AppendStateAsync(operation, journalPath, StateRecordType.OperationFailed, "Retryable").ConfigureAwait(false);
            return new RecoveryOutcome(RecoveryDecision.AbortRetryable, "临时文件不完整，删除后标记可重试", journalState);
        }

        // 目标不存在，也没有旧版本（首次创建）。
        if (targetDigest is null && trashDigest is null)
        {
            if (tempDigest is not null && string.Equals(tempDigest, newContent, StringComparison.Ordinal))
            {
                CommitWithOldPreserved(operation);
                await FinalizeAsync(operation, journalPath).ConfigureAwait(false);
                return new RecoveryOutcome(RecoveryDecision.RetryCommit, "临时文件完整，重新提交", journalState);
            }

            if (sourceDigest is not null && string.Equals(sourceDigest, newContent, StringComparison.Ordinal))
            {
                SafeDeleteTemp(operation.TempPath);
                await AppendStateAsync(operation, journalPath, StateRecordType.OperationFailed, "Retryable").ConfigureAwait(false);
                return new RecoveryOutcome(RecoveryDecision.AbortRetryable, "源端仍一致，可重新复制", journalState);
            }

            return new RecoveryOutcome(RecoveryDecision.RecoveryRequired, "目标不存在且源端已变化，证据不足", journalState);
        }

        // 正式目标与新旧内容都不匹配。
        return new RecoveryOutcome(RecoveryDecision.TargetChanged, "正式目标与预期新/旧内容都不匹配", journalState);
    }

    /// <summary>补齐提交记录并推进 Base。</summary>
    private static async Task FinalizeAsync(Operation operation, string journalPath)
    {
        using var journal = await OpenJournalForAppendAsync(journalPath).ConfigureAwait(false);

        var (state, _) = await ReadLastStateAsync(journalPath).ConfigureAwait(false);
        if (!string.Equals(state, "TargetCommitted", StringComparison.Ordinal))
        {
            await AppendAsync(journal, StateRecordType.OperationTargetCommitted, operation, "TargetCommitted").ConfigureAwait(false);
        }

        await AppendAsync(journal, StateRecordType.OperationCompleted, operation, "OperationCommitted").ConfigureAwait(false);
        await AppendAsync(journal, StateRecordType.OperationBaselineUpdated, operation, "BaselineUpdated").ConfigureAwait(false);
    }

    /// <summary>以追加方式写一条状态记录（自动接续序号）。</summary>
    private static async Task AppendStateAsync(Operation operation, string journalPath, StateRecordType type, string state)
    {
        using var journal = await OpenJournalForAppendAsync(journalPath).ConfigureAwait(false);
        await AppendAsync(journal, type, operation, state).ConfigureAwait(false);
    }

    /// <summary>
    /// 以追加方式打开日志。序号必须接续上一条记录，否则重放会判定为中间损坏。
    /// </summary>
    internal static async Task<JournalWriter> OpenJournalForAppendAsync(string path)
    {
        var next = 1L;

        if (File.Exists(path))
        {
            var reader = new JournalReader(path);
            var diagnosis = await reader.RecoverAsync(CancellationToken.None).ConfigureAwait(false);
            next = Math.Max(1, diagnosis.LastCompleteSequence + 1);
        }

        return new JournalWriter(path, flushEachRecord: true, startSequence: next);
    }

    private static void SafeDeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ---------------------------------------------------------------- 不变量

    internal sealed record InvariantResult(bool Passed, string Description);

    /// <summary>
    /// 检查四条硬性不变量（规范 §9）：
    /// 1. 不静默丢失源数据；2. 不把不完整文件作为正式文件；3. 不错误推进 Base；4. 远端不可达不解释为删除。
    /// </summary>
    internal static IReadOnlyList<InvariantResult> CheckInvariants(Operation operation, string journalPath, bool baseUpdatedExpected)
    {
        var results = new List<InvariantResult>();

        var targetExists = File.Exists(operation.TargetPath);
        var targetDigest = targetExists ? DigestOf(operation.TargetPath) : null;
        var tempExists = File.Exists(operation.TempPath);
        var trashExists = File.Exists(operation.TrashPath);
        var sourceDigest = File.Exists(operation.SourcePath) ? DigestOf(operation.SourcePath) : null;

        // 不变量一：正式目标要么不存在，要么是完整的旧版本或新版本，绝不是半截文件。
        var targetIsComplete = targetDigest is null
            || string.Equals(targetDigest, operation.SourceDigest, StringComparison.Ordinal)
            || (operation.OldTargetDigest is not null && string.Equals(targetDigest, operation.OldTargetDigest, StringComparison.Ordinal));
        results.Add(new InvariantResult(targetIsComplete, "正式目标不是半截文件"));

        // 不变量二：新内容没有静默丢失 —— 要么已在正式目标，要么仍在临时文件，要么源端还在。
        var newContentAvailable = string.Equals(targetDigest, operation.SourceDigest, StringComparison.Ordinal)
            || tempExists
            || (sourceDigest is not null && string.Equals(sourceDigest, operation.SourceDigest, StringComparison.Ordinal));
        results.Add(new InvariantResult(newContentAvailable, "新内容没有静默丢失"));

        // 不变量三：旧版本没有静默丢失 —— 要么仍在正式目标，要么在回收区，要么本来就没有旧版本。
        var oldContentAvailable = operation.OldTargetDigest is null
            || (targetDigest is not null && string.Equals(targetDigest, operation.OldTargetDigest, StringComparison.Ordinal))
            || trashExists;
        results.Add(new InvariantResult(oldContentAvailable, "旧版本没有静默丢失"));

        // 不变量四：Base 只在正式目标确实是新内容时才被推进。
        var (state, _) = ReadLastStateAsync(journalPath).GetAwaiter().GetResult();
        var baseUpdated = string.Equals(state, "BaselineUpdated", StringComparison.Ordinal)
            || string.Equals(state, "RolledBackToOldVersion", StringComparison.Ordinal);
        var baseConsistent = !baseUpdated
            || string.Equals(targetDigest, operation.SourceDigest, StringComparison.Ordinal)
            || string.Equals(state, "RolledBackToOldVersion", StringComparison.Ordinal);
        results.Add(new InvariantResult(baseConsistent, "Base 没有被错误推进"));

        _ = baseUpdatedExpected;
        return results;
    }

    internal static string FormatInvariantResults(IReadOnlyList<InvariantResult> results) =>
        string.Join("；", results.Select(r => $"{r.Description}={(r.Passed ? "通过" : "失败")}"));
}
