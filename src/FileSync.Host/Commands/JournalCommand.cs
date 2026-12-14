using System.Text.Json.Nodes;
using FileSync.Storage;
using FileSync.Storage.Journal;

namespace FileSync.Host.Commands;

/// <summary>
/// 状态目录维护：<c>journal --task-id X --compact</c>。
///
/// 压缩 journal（丢弃已完成操作的过程记录）是**显式动作**，不做自动阈值触发：
/// 它重写恢复证据文件，什么时候做必须由使用者决定，而不是在某一轮同步里悄悄发生。
/// </summary>
public static class JournalCommand
{
    private static readonly CommandSpec Spec = new("journal", ["task-id"], ["compact"]);

    /// <summary>执行 <c>journal</c>。</summary>
    public static async Task<int> RunAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        var parsed = CliOptions.Parse(tokens, Spec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "journal", ExitCodes.UsageError, parsed.Error!);
        }

        if (!parsed.Has("compact"))
        {
            return CommandOutput.Fail(
                context,
                "journal",
                ExitCodes.UsageError,
                "必须给出 '--compact'（当前只支持压缩这一个动作）。");
        }

        var load = TaskLoader.TryLoad(context, "journal", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        var stateRoot = context.TaskStateRoot(definition.TaskId);
        var journalPath = Path.Combine(stateRoot, "journal", "state.log");

        if (!File.Exists(journalPath))
        {
            return CommandOutput.Fail(
                context,
                "journal",
                ExitCodes.ConfigurationInvalid,
                "该任务还没有 journal（从未跑过），没有可压缩的记录。");
        }

        JournalCompactor.Result result;
        try
        {
            // 走 JournalStateStore 的入口：压缩前必须关掉自己的写句柄（否则原子替换撞 Win32 5），
            // 压缩后 writer 从重编号后的序号重建。
            using var journal = new JournalStateStore(journalPath);
            await journal.InitializeAsync(ct).ConfigureAwait(false);

            result = await journal.CompactAsync(definition.TaskId, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            // journal 中间损坏：不许压缩（会连诊断证据一起重写掉）。
            return CommandOutput.Fail(context, "journal", ExitCodes.ManualInterventionRequired, ex.Message);
        }
        catch (AtomicFileReplaceException ex)
        {
            // 替换撞瞬时占用：按「可重试」类别（4）给码，调用方重跑即可。
            return CommandOutput.Fail(context, "journal", ExitCodes.SyncFailed, ex.Message);
        }

        var payload = new JsonObject
        {
            ["performed"] = result.Performed,
            ["recordsBefore"] = result.RecordsBefore,
            ["recordsAfter"] = result.RecordsAfter,
            ["bytesBefore"] = result.BytesBefore,
            ["bytesAfter"] = result.BytesAfter,
            ["unresolvedOperations"] = result.UnresolvedOperations,
        };

        IReadOnlyList<string> lines = result.Performed
            ? new[]
            {
                $"journal 已压缩：{result.RecordsBefore} → {result.RecordsAfter} 条，"
                + $"{FormatBytes(result.BytesBefore)} → {FormatBytes(result.BytesAfter)}",
                $"保留未收敛操作 {result.UnresolvedOperations} 个（它们的全部记录都在），"
                + "人工待办与永久删除审计一条未丢。",
            }
            : new[]
            {
                $"journal 无需压缩：{result.RecordsBefore} 条记录里没有可丢的已完成操作（{FormatBytes(result.BytesBefore)}）。",
            };

        return CommandOutput.Succeed(context, "journal", payload, diagnostics: null, lines);
    }

    private static string FormatBytes(long bytes) =>
        bytes >= 1024 * 1024
            ? $"{bytes / 1024d / 1024d:0.0} MB"
            : $"{bytes / 1024d:0.0} KB";
}
