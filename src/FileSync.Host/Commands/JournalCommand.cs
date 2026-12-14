using System.Text.Json.Nodes;
using FileSync.Storage;
using FileSync.Storage.Journal;

namespace FileSync.Host.Commands;

/// <summary>
/// 状态目录维护：<c>journal --task-id X --compact</c>。
///
/// 压缩 journal（丢弃已完成操作的过程记录）是**显式动作**，不做自动阈值触发：
/// 它重写恢复证据文件，什么时候做必须由使用者决定，而不是在某一轮同步里悄悄发生。
/// 因此「阈值」在这里是**使用者的跳过条件**（<c>--if-larger-than</c>）：给了阈值也仍然要先说
/// <c>--compact</c>，只是小到没必要重写时不重写，并明确告诉用户为什么跳过。
///
/// <c>--side a|b</c>（Card J）：默认压缩任务数据目录下那一份 journal；
/// 给了 <c>--side</c> 就压缩**该侧端点数据目录**（<c>&lt;state-root-{side}&gt;/journal/state.log</c>，
/// 与 <c>TaskLoader.ResolveEndpointStateRoot</c> 同一套路径规则）。该侧没配数据目录时
/// **退出码 3 而不是静默退回默认那份** —— 「我明明指定了 B 侧、它却压了本机那份」是最难发现的那类错。
/// </summary>
public static class JournalCommand
{
    private static readonly CommandSpec Spec = new(
        "journal",
        ["task-id", "if-larger-than", "side"],
        ["compact"]);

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

        // 阈值：给了就必须认得懂。非法值绝不能当成「没给」—— 那会变成「你以为设了阈值，
        // 结果它照压不误（或者反过来永远跳过）」，两种都没有一行提示。
        long? thresholdBytes = null;
        if (parsed.Value("if-larger-than") is { } thresholdText)
        {
            if (!SizeOptions.TryParse(thresholdText, out var parsedThreshold))
            {
                return CommandOutput.Fail(
                    context,
                    "journal",
                    ExitCodes.UsageError,
                    $"--if-larger-than 取值非法：「{thresholdText}」（可用 {SizeOptions.UnitsHint}，必须大于 0，不带小数）。");
            }

            thresholdBytes = parsedThreshold;
        }

        // 端点侧：只认 a / b，别的值一律用法错误。
        var sideText = parsed.Value("side");
        string? side = null;
        if (sideText is not null)
        {
            side = sideText.ToLowerInvariant() switch
            {
                "a" => "a",
                "b" => "b",
                _ => null,
            };

            if (side is null)
            {
                return CommandOutput.Fail(
                    context,
                    "journal",
                    ExitCodes.UsageError,
                    $"--side 取值非法：「{sideText}」（只能是 a 或 b）。");
            }
        }

        var load = TaskLoader.TryLoad(context, "journal", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        // 默认那份用 TaskStateRoot（任务数据目录）；--side 用该侧端点数据目录。
        // 两边都不做 F15 / 同卷校验：压缩只读写那一个文件，不产生回收对象，
        // 而 status 的契约同样是「端点挂了也能用」。
        string stateRoot;
        if (side is null)
        {
            stateRoot = context.TaskStateRoot(definition.TaskId);
        }
        else
        {
            var configured = side == "a" ? definition.StateRootA : definition.StateRootB;
            if (string.IsNullOrWhiteSpace(configured))
            {
                return CommandOutput.Fail(
                    context,
                    "journal",
                    ExitCodes.ConfigurationInvalid,
                    $"该任务没有配置 {side.ToUpperInvariant()} 侧端点数据目录（--state-root-{side}），"
                    + $"没有该侧的 journal 可压缩。"
                    + $"（不会退回去压默认那份：你要的是 {side.ToUpperInvariant()} 侧。"
                    + $"确需压缩默认那份时去掉 --side。）");
            }

            stateRoot = Path.GetFullPath(configured);
        }

        var journalRelative = Path.Combine("journal", "state.log");
        var journalPath = Path.Combine(stateRoot, journalRelative);

        if (!File.Exists(journalPath))
        {
            return CommandOutput.Fail(
                context,
                "journal",
                ExitCodes.ConfigurationInvalid,
                side is null
                    ? "该任务还没有 journal（从未跑过），没有可压缩的记录。"
                    : $"{side.ToUpperInvariant()} 侧端点数据目录（{stateRoot}）下还没有 journal，没有可压缩的记录。");
        }

        var bytesBefore = new FileInfo(journalPath).Length;

        // 阈值判定在**打开 journal 之前**：跳过的语义是「什么都不动」，
        // 连 JournalStateStore 都不该被创建（它会顺手建目录、拿写锁）。
        if (thresholdBytes is { } threshold && bytesBefore < threshold)
        {
            var skippedPayload = new JsonObject
            {
                ["performed"] = false,
                ["skipped"] = true,
                ["thresholdBytes"] = threshold,
                ["journalBytes"] = bytesBefore,
                ["side"] = side,
                ["journalPath"] = journalPath,
            };

            return CommandOutput.Succeed(
                context,
                "journal",
                skippedPayload,
                diagnostics: null,
                lines:
                [
                    $"跳过（当前 {SizeOptions.Format(bytesBefore)} < 阈值 {SizeOptions.Format(threshold)}）："
                    + "journal 还没长到值得重写的大小，一条记录都没动。",
                    $"阈值由 --if-larger-than 指定；要看确切字节数用 --json（thresholdBytes / journalBytes）。",
                ]);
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
            ["skipped"] = false,
            ["thresholdBytes"] = thresholdBytes,
            ["journalBytes"] = bytesBefore,
            ["recordsBefore"] = result.RecordsBefore,
            ["recordsAfter"] = result.RecordsAfter,
            ["bytesBefore"] = result.BytesBefore,
            ["bytesAfter"] = result.BytesAfter,
            ["unresolvedOperations"] = result.UnresolvedOperations,
            ["side"] = side,
            ["journalPath"] = journalPath,
        };

        var where = side is null ? string.Empty : $"{side.ToUpperInvariant()} 侧 ";

        IReadOnlyList<string> lines = result.Performed
            ? new[]
            {
                $"{where}journal 已压缩：{result.RecordsBefore} → {result.RecordsAfter} 条，"
                + $"{SizeOptions.Format(result.BytesBefore)} → {SizeOptions.Format(result.BytesAfter)}",
                $"保留未收敛操作 {result.UnresolvedOperations} 个（它们的全部记录都在），"
                + "人工待办与永久删除审计一条未丢。",
            }
            : new[]
            {
                $"{where}journal 无需压缩：{result.RecordsBefore} 条记录里没有可丢的已完成操作"
                + $"（{SizeOptions.Format(result.BytesBefore)}）。",
            };

        return CommandOutput.Succeed(context, "journal", payload, diagnostics: null, lines);
    }
}
