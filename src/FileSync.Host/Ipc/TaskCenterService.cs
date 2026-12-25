using System.Text;
using System.Text.Json;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.State;
using FileSync.Engine.Recovery;
using FileSync.Engine.Sync;
using FileSync.Host.Commands;
using FileSync.Storage.Journal;
using FileSync.Storage.Quarantine;

namespace FileSync.Host.Ipc;

/// <summary>
/// 恢复中心与日志的 Host 侧实现（T4.4）。
///
/// ### 三条纪律
///
/// <list type="number">
/// <item><b>恢复中心是只读的</b>：它只回答「journal 里还留着哪些没做完的操作」。
/// 读取用 <see cref="RecoveryJournalIndex"/>（纯读 journal），**不跑恢复器** ——
/// 恢复器会重放提交、删临时文件、推进基线，那是写操作，不能因为用户看了一眼界面就发生。</item>
/// <item><b>「立即恢复」是显式动作</b>：走的是与 CLI <c>recover</c> **同一段</b>
/// <see cref="StartupRecovery"/> 代码，不另写一套（两套恢复逻辑必然漂移）。</item>
/// <item><b>日志只读且不许越界</b>：文件名必须是**纯文件名**，且解析后必须仍落在任务的日志目录内
/// （否则 <c>..\..\..\</c> 就能把任意文件读出来）。</item>
/// </list>
/// </summary>
public sealed class TaskCenterService
{
    /// <summary>日志尾部一次最多读多少行。</summary>
    public const int MaxLogLines = 2000;

    /// <summary>恢复结果逐项返回的最大条数（有界：一次应答不能变成全量清单）。</summary>
    public const int MaxReportedOutcomes = 50;

    /// <summary>完成项一次最多返回多少条（有界）。</summary>
    public const int MaxCompletedItems = 500;

    private readonly string _dataRoot;
    private readonly TaskStore _store;

    /// <summary>构造服务。</summary>
    /// <param name="dataRoot">全局数据根目录。</param>
    public TaskCenterService(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);

        _dataRoot = Path.GetFullPath(dataRoot);
        _store = new TaskStore(_dataRoot);
    }

    // ---------------------------------------------------------------- 恢复中心（只读）

    /// <summary>
    /// 取恢复中心的一页（**只读**）。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="offset">起始下标。</param>
    /// <param name="limit">本页最多多少条。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="TaskConfigurationException">任务不存在。</exception>
    public async Task<(PagedResult<RecoveryEntry> Page, RecoverySummary Summary)> GetRecoveryAsync(
        string taskId,
        int offset,
        int limit,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        // 任务必须存在：不存在就别给「0 个未完成操作」—— 那会被读成「一切正常」。
        TaskLoader.LoadOrThrow(_store, taskId);

        var stateRoot = TaskStateRoot(taskId);
        var journalPath = JournalPathOf(stateRoot);

        var pending = new List<RecoveryEntry>();
        var unreadable = 0;

        if (File.Exists(journalPath))
        {
            using var journal = new JournalStateStore(journalPath);

            try
            {
                var index = await RecoveryJournalIndex
                    .BuildAsync(journal.ReplayAsync(0, ct), ct)
                    .ConfigureAwait(false);

                unreadable = index.UnreadableOperationRecords;

                foreach (var operation in index.PendingOperations)
                {
                    pending.Add(ToEntry(operation));
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                // journal 读不出来（中间损坏）：**不猜**，如实报。
                return (
                    new PagedResult<RecoveryEntry>
                    {
                        Items = [],
                        TotalCount = 0,
                        Offset = Math.Max(0, offset),
                        Limit = Math.Max(1, limit),
                    },
                    new RecoverySummary
                    {
                        PendingCount = 0,
                        UnreadableRecordCount = 0,
                        QuarantineCount = CountQuarantine(stateRoot),
                        Note = $"journal 读不出来（{ex.Message}）。恢复中心只读，不做任何修复；"
                            + "请用 `filesync recover --task-id " + taskId + "` 在命令行里做诊断与恢复。",
                    });
            }
        }

        var safeOffset = Math.Max(0, offset);
        var safeLimit = Math.Max(1, limit);

        var page = new PagedResult<RecoveryEntry>
        {
            Items = [.. pending.Skip(safeOffset).Take(safeLimit)],
            TotalCount = pending.Count,
            Offset = safeOffset,
            Limit = safeLimit,
        };

        var note = pending.Count == 0
            ? "没有未完成的操作：上次运行是干净结束的。"
            : "这些是上次运行没做完的操作；下次同步启动时会自动恢复（先恢复、再扫描），"
                + "也可以在这里按 Enter 立即执行一次恢复。";

        return (
            page,
            new RecoverySummary
            {
                PendingCount = pending.Count,
                UnreadableRecordCount = unreadable,
                QuarantineCount = CountQuarantine(stateRoot),
                Note = note,
            });
    }

    // ---------------------------------------------------------------- 立即恢复（写）

    /// <summary>
    /// 立即执行一次启动恢复（**写操作**：可能重放提交、删临时文件、推进基线）。
    ///
    /// 跑的是与 CLI <c>recover</c> 同一段 <see cref="StartupRecovery"/> 代码。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<RecoveryRunReport> RunRecoveryAsync(string taskId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        var definition = TaskLoader.LoadOrThrow(_store, taskId);
        var stateRoot = TaskStateRoot(taskId);
        var task = TaskLoader.BuildOrThrow(definition, stateRoot);

        using var workspace = TaskWorkspace.Create(stateRoot, task);
        await workspace.InitializeAsync(ct).ConfigureAwait(false);

        var report = await new StartupRecovery()
            .RecoverAsync(task, workspace.Journal, workspace.BaseStore, ct)
            .ConfigureAwait(false);

        var outcomes = new List<RecoveryEntry>();

        foreach (var outcome in report.Outcomes.Take(MaxReportedOutcomes))
        {
            outcomes.Add(new RecoveryEntry
            {
                OperationId = outcome.OperationId,
                Path = outcome.Path,
                Side = outcome.Side,
                Action = outcome.Action,
                LastRecord = outcome.Decision.ToString(),
                Note = outcome.Message ?? outcome.Decision.ToString(),
            });
        }

        var message = report.ManualRecoveryCount > 0
            ? $"恢复完成，但有 {report.ManualRecoveryCount} 项需人工处理（系统不猜、不自动写）。"
            : !report.JournalHealthy
                ? "journal 不健康，已停机：本次不做任何恢复写入。"
                : "恢复完成：没有遗留操作。";

        return new RecoveryRunReport
        {
            JournalHealthy = report.JournalHealthy,
            PendingCount = report.PendingOperationCount,
            ResolvedCount = report.ResolvedCount,
            RetryableCount = report.RetryableCount,
            ManualCount = report.ManualRecoveryCount,
            BaseAdvanced = report.BaseAdvanced,
            Outcomes = outcomes,
            Diagnostics = report.Diagnostics,
            Message = message,
        };
    }

    // ---------------------------------------------------------------- 完成项（只读）

    /// <summary>
    /// 列出最近完成的操作（**只读**：只重放 journal，不写任何东西）。
    ///
    /// 数据来自 journal 的 <c>OperationCompleted</c> 记录；内存只保留最近
    /// <paramref name="limit"/> 条（有界），总条数只记数字，不攒全量清单。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="limit">最多返回多少条（最近的优先）。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task<(IReadOnlyList<CompletedItem> Items, int TotalCount, bool Truncated, string Note)> ListCompletedItemsAsync(
        string taskId,
        int limit,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        // 任务必须存在：不存在就别给「0 条完成项」—— 那会被读成「一切正常」。
        TaskLoader.LoadOrThrow(_store, taskId);

        var bounded = Math.Clamp(limit <= 0 ? 100 : limit, 1, MaxCompletedItems);
        var journalPath = JournalPathOf(TaskStateRoot(taskId));
        var ring = new Queue<CompletedItem>();
        var total = 0;

        if (File.Exists(journalPath))
        {
            using var journal = new JournalStateStore(journalPath);

            // 只关心「已完成」一种记录的载荷（2026-12-25 内存优化）。
            var policy = JournalReplayPolicy.PayloadTypes(
                [StateRecordType.OperationCompleted],
                materializeTaskId: false);

            await foreach (var record in journal.ReplayAsync(0, policy, ct).ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();

                if (record.Type != StateRecordType.OperationCompleted)
                {
                    continue;
                }

                total++;

                var item = ToCompletedItem(record);

                if (item is null)
                {
                    continue;
                }

                ring.Enqueue(item);

                if (ring.Count > bounded)
                {
                    ring.Dequeue();
                }
            }
        }

        var items = ring.Reverse().ToArray();
        var truncated = total > items.Length;
        var note = total == 0
            ? "还没有完成项（journal 里没有 OperationCompleted 记录）。"
            : $"最近完成 {items.Length} 项 / 共 {total} 项。";

        return (items, total, truncated, note);
    }

    /// <summary>把一条 <c>OperationCompleted</c> 记录翻译成完成项；载荷读不出来时返回 null。</summary>
    private static CompletedItem? ToCompletedItem(StateRecord record)
    {
        if (record.Payload.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(record.Payload);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var operationId = ReadString(root, "OperationId") ?? ReadString(root, "operationId");
            var path = ReadString(root, "Path") ?? ReadString(root, "path");
            var action = ReadString(root, "Action") ?? ReadString(root, "action");
            var side = ReadString(root, "Side") ?? ReadString(root, "side");

            if (string.IsNullOrEmpty(operationId) && string.IsNullOrEmpty(path))
            {
                return null;
            }

            return new CompletedItem
            {
                OperationId = operationId ?? "seq-" + record.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Path = path ?? string.Empty,
                Side = side ?? "b",
                Action = action ?? string.Empty,
                CompletedAtUtc = record.WrittenAtUtc,
            };
        }
        catch (JsonException)
        {
            // 载荷损坏：这条记录不提供证据，跳过而不是让整个列表失败。
            return null;
        }
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    // ---------------------------------------------------------------- 日志

    /// <summary>列出任务的日志文件。</summary>
    /// <param name="taskId">任务 id。</param>
    public (IReadOnlyList<LogFileInfo> Files, string? Error) ListLogs(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        var directory = LogsDirectoryOf(TaskStateRoot(taskId));

        if (!Directory.Exists(directory))
        {
            return ([], null);
        }

        try
        {
            var files = new List<LogFileInfo>();

            foreach (var path in Directory.EnumerateFiles(directory))
            {
                var info = new FileInfo(path);

                files.Add(new LogFileInfo
                {
                    Name = info.Name,
                    LengthBytes = info.Length,
                    LastWriteTimeUtc = info.LastWriteTimeUtc,
                });
            }

            // 最近修改的排前面：用户要的通常是「刚刚出问题的那份」。
            files.Sort((left, right) => right.LastWriteTimeUtc.CompareTo(left.LastWriteTimeUtc));

            return (files, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], $"读取日志目录失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 读日志尾部若干行（**从旧到新**）。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="fileName">日志文件名（纯文件名）。</param>
    /// <param name="lines">要读多少行。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>尾部若干行、是否被截断（文件更长）、错误。</returns>
    public (IReadOnlyList<string> Lines, bool Truncated, string? Error) GetLogTail(
        string taskId,
        string fileName,
        int lines,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        var resolved = ResolveLogPath(TaskStateRoot(taskId), fileName, out var error);

        if (resolved is null)
        {
            return ([], false, error);
        }

        try
        {
            var count = Math.Clamp(lines <= 0 ? 200 : lines, 1, MaxLogLines);

            var (tail, truncated) = ReadTailLines(resolved, count, ct);

            return (tail, truncated, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ([], false, $"读取日志失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 把日志文件名解析成**任务日志目录内**的路径。
    ///
    /// 三道闸：必须是纯文件名（不含任何目录分隔符）、不能是 <c>.</c> / <c>..</c>、
    /// 解析后的完整路径必须仍在日志目录内。
    /// </summary>
    private static string? ResolveLogPath(string stateRoot, string fileName, out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(fileName))
        {
            error = "日志文件名不能为空。";
            return null;
        }

        if (fileName != Path.GetFileName(fileName)
            || fileName.Contains('/')
            || fileName.Contains('\\')
            || fileName is "." or "..")
        {
            error = "日志名只能是纯文件名（不含目录）。";
            return null;
        }

        if (fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "日志名包含非法字符。";
            return null;
        }

        var directory = LogsDirectoryOf(stateRoot);
        var full = Path.GetFullPath(Path.Combine(directory, fileName));

        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;

        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            error = "日志名越界。";
            return null;
        }

        if (!File.Exists(full))
        {
            error = $"日志文件不存在：{fileName}";
            return null;
        }

        return full;
    }

    /// <summary>
    /// 读文件尾部若干行（从旧到新）。
    ///
    /// ### 为什么不逐字节拼字符
    ///
    /// 第一版把字节直接当 char 塞进字符串 —— 于是**中文全变成乱码**（一个汉字 3 字节）。
    /// 现在改成「读尾部一块字节 → 整块按 UTF-8 解码 → 再按行拆」：
    /// 多字节字符天然正确，代价是块首可能截断一个字符（那一行本来就不要）。
    ///
    /// 内存：只读文件尾的一块（≤ 1 MB），不把整个日志读进来。
    /// </summary>
    private static (IReadOnlyList<string> Lines, bool Truncated) ReadTailLines(
        string path,
        int lines,
        CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.SequentialScan);

        var length = stream.Length;

        if (length == 0)
        {
            return ([], false);
        }

        // 读的块要足够放下 lines 行：按每行 200 字节估（不够就再乘）。
        var want = (int)Math.Min(length, Math.Max(64 * 1024, (long)lines * 200));

        var buffer = new byte[want];
        stream.Seek(length - want, SeekOrigin.Begin);
        stream.ReadExactly(buffer, 0, want);

        var text = Encoding.UTF8.GetString(buffer);

        var allLines = text.Split('\n');

        // 块首那一行可能被截断（且第一个字符可能只读到一半）—— 丢掉它。
        if (length > want)
        {
            allLines = allLines.Skip(1).ToArray();
        }

        var cleaned = new List<string>(allLines.Length);

        foreach (var line in allLines)
        {
            cleaned.Add(line.TrimEnd('\r'));
        }

        // 最后一行可能是文件末尾的空行（文件以 \n 结尾）：丢掉它。
        if (cleaned.Count > 0 && cleaned[^1].Length == 0)
        {
            cleaned.RemoveAt(cleaned.Count - 1);
        }

        var truncated = cleaned.Count > lines;

        if (truncated)
        {
            cleaned.RemoveRange(0, cleaned.Count - lines);
        }

        ct.ThrowIfCancellationRequested();

        return (cleaned, truncated);
    }

    // ---------------------------------------------------------------- 辅助

    /// <summary>任务状态目录。</summary>
    private string TaskStateRoot(string taskId) => Path.Combine(_dataRoot, "tasks", taskId);

    /// <summary>journal 路径（与 <c>TaskWorkspace</c> 用的是同一个文件）。</summary>
    private static string JournalPathOf(string stateRoot) => Path.Combine(stateRoot, "journal", "state.log");

    /// <summary>日志目录。</summary>
    private static string LogsDirectoryOf(string stateRoot) => Path.Combine(stateRoot, "logs");

    /// <summary>隔离区里的条目数（归属存疑、等人工判断的那些）。</summary>
    private static int CountQuarantine(string stateRoot)
    {
        var root = Path.Combine(stateRoot, "quarantine");

        if (!Directory.Exists(root))
        {
            return 0;
        }

        try
        {
            var count = 0;

            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                // sidecar 是记录文件，不算一个「条目」。
                if (!file.EndsWith(QuarantineArea.RecordSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    count++;
                }
            }

            return count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    /// <summary>把一条未完成操作翻译成恢复中心的一行。</summary>
    private static RecoveryEntry ToEntry(PendingOperation operation)
    {
        var note = operation.LastRecordType switch
        {
            StateRecordType.OperationPrepared => "已记录意图，尚未开始复制。",
            StateRecordType.OperationTempCreated => "临时文件已建立，尚未提交。",
            StateRecordType.OperationCopying => "复制进行中（崩溃时停在这里）。",
            StateRecordType.OperationTempFlushed => "临时文件已刷盘，尚未提交。",
            StateRecordType.OperationVerified => "临时文件已校验，尚未提交。",
            StateRecordType.OperationCommitIntent => "准备提交，尚未落地。",
            StateRecordType.OperationTargetCommitted => "目标已提交，基线未推进。",
            StateRecordType.OperationBaselineUpdated => "基线已推进，操作未记完成。",
            StateRecordType.OperationRecycled => "旧版本已入回收区，正式路径未清理。",
            StateRecordType.OperationRecyclePlaceholderCreated => "回收占位已建立，删除未完成。",
            StateRecordType.OperationSourceRemoved => "源已移除，操作未记完成。",
            _ => "操作未终结（下次启动时由恢复器按证据判定）。",
        };

        return new RecoveryEntry
        {
            OperationId = operation.OperationId,
            Path = operation.Path.Value,
            Side = operation.Side,
            Action = operation.Action,
            LastRecord = operation.LastRecordType.ToString(),
            TempPath = operation.TempPath?.Value,
            RecyclePath = operation.RecyclePath?.Value,
            AlternateTargetPath = operation.AlternateTargetPath?.Value,
            Note = note,
        };
    }
}
