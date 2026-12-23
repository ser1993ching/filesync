using System.Text.Json.Nodes;
using FileSync.Engine.State;

namespace FileSync.Host.Commands;

/// <summary>
/// 连续永久失败台账命令：<c>failures list</c> / <c>failures clear</c>。
///
/// ### 它解决什么问题
///
/// 同一路径连续永久失败 3 次后，引擎把它降级成「需人工处理」并**不再进计划**
/// （<see cref="PermanentFailureLedger"/>，WORKLOG §21.3）。降级本身是保护，
/// 但在此之前用户没有任何**人话**途径把它解掉：只能手工编辑或删掉 <c>failures.json</c>
/// （`docs/恢复手册.md` §7 里那句「人工清账 = 删条目/整文件」就是这么写的）。
/// 手工编辑 JSON 既容易写坏，也**不会**进审计 —— 谁在什么时候放行了一条路径，事后查不到。
///
/// 这个命令就是那条正路：列出、逐条清、整表清，每次都落盘并说清楚清了多少。
///
/// ### 三条纪律
///
/// <list type="number">
/// <item><b>绝不顺带同步</b>：清账只改台账，不跑 sync、不碰基线、不碰用户文件。
/// 清完再跑 <c>sync --preview</c> 看那条路径是不是真的好了 —— 这是用户的事，不是命令的事。</item>
/// <item><b>清账要说清「清没了什么」</b>：返回被清掉的键与次数，
/// 否则用户分不清「清了 0 条（键对不上）」和「清了 1 条（已恢复）」，两种结果完全不同。</item>
/// <item><b>台账坏了不装作成功</b>：<see cref="PermanentFailureLedger"/> 读不出来时按空台账处理，
/// 于是「清账成功、清了 0 条」会被误读成「本来就没有」。所以这里显式读一次原文件：
/// 文件存在但解析不出来 → 明确说「台账已损坏，按空台账处理」，而不是静默成功。</item>
/// </list>
/// </summary>
public static class FailureLedgerCommand
{
    private static readonly CommandSpec ListSpec = new("failures list", ["task-id"], []);

    private static readonly CommandSpec ClearSpec = new("failures clear", ["task-id", "key"], ["all"]);

    /// <summary>分派 <c>failures</c> 子命令。</summary>
    public static int Run(CliContext context, string[] tokens)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        if (tokens.Length == 0)
        {
            return CommandOutput.Fail(
                context,
                "failures",
                ExitCodes.UsageError,
                "failures 需要子命令：list / clear。");
        }

        var subcommand = tokens[0];
        var rest = tokens[1..];

        return subcommand switch
        {
            "list" => List(context, rest),
            "clear" => Clear(context, rest),
            _ => CommandOutput.Fail(
                context,
                "failures",
                ExitCodes.UsageError,
                $"未知的 failures 子命令 '{subcommand}'（可用：list / clear）。"),
        };
    }

    private static int List(CliContext context, string[] tokens)
    {
        var parsed = CliOptions.Parse(tokens, ListSpec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "failures.list", ExitCodes.UsageError, parsed.Error!);
        }

        var load = TaskLoader.TryLoad(context, "failures", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        var path = LedgerPath(context, definition.TaskId);
        var ledger = new PermanentFailureLedger(path);
        var suppressed = ledger.GetSuppressedKeys(PermanentFailureLedger.DefaultMaxConsecutiveFailures);

        var entries = new JsonArray();

        // 稳定排序：脚本按位置读时不会因为字典顺序变化而「抖动」。
        foreach (var pair in ledger.Entries.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            entries.AddNode(new JsonObject
            {
                ["key"] = pair.Key,
                ["count"] = pair.Value.Count,
                ["firstFailedAtUtc"] = pair.Value.FirstFailedAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["lastFailedAtUtc"] = pair.Value.LastFailedAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["lastErrorKind"] = pair.Value.LastErrorKind,
                ["lastMessage"] = pair.Value.LastMessage,
                ["suppressed"] = suppressed.Contains(pair.Key),
            });
        }

        var result = new JsonObject
        {
            ["taskId"] = definition.TaskId,
            ["ledgerPath"] = path,
            ["exists"] = File.Exists(path),
            ["damaged"] = IsDamaged(path),
            ["maxConsecutiveFailures"] = PermanentFailureLedger.DefaultMaxConsecutiveFailures,
            ["entryCount"] = ledger.Entries.Count,
            ["suppressedCount"] = suppressed.Count,
            ["entries"] = entries,
        };

        var lines = new List<string>
        {
            $"任务 {definition.TaskId} 的连续永久失败台账：{ledger.Entries.Count} 条"
            + $"（其中 {suppressed.Count} 条已降级为需人工处理，阈值 {PermanentFailureLedger.DefaultMaxConsecutiveFailures} 次）",
            $"  台账：{path}" + (File.Exists(path) ? string.Empty : "（不存在 = 从没有过永久失败）"),
        };

        if (IsDamaged(path))
        {
            lines.Add("  ⚠ 台账文件存在但读不出来（损坏 / 版本不符），已按空台账处理 —— 修好之前不必清账。");
        }

        foreach (var pair in ledger.Entries.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            var mark = suppressed.Contains(pair.Key) ? "⚠ 已降级" : "  仍在重试";
            lines.Add(
                $"  {mark} · {pair.Key} · 连续 {pair.Value.Count} 次 · 最近 {pair.Value.LastErrorKind}：{pair.Value.LastMessage}");
        }

        if (ledger.Entries.Count > 0)
        {
            lines.Add("  清一条：failures clear --task-id <id> --key \"<上面的键>\"；清全部：--all");
        }

        return CommandOutput.Succeed(context, "failures.list", result, lines: lines);
    }

    private static int Clear(CliContext context, string[] tokens)
    {
        var parsed = CliOptions.Parse(tokens, ClearSpec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "failures.clear", ExitCodes.UsageError, parsed.Error!);
        }

        var clearAll = parsed.Has("all");
        var key = parsed.Value("key");

        // 必须二者给一个：不给就等于「什么都没做却报成功」，那是假的。
        if (clearAll == (key is not null))
        {
            return CommandOutput.Fail(
                context,
                "failures.clear",
                ExitCodes.UsageError,
                "必须且只能给出 '--key <键>' 或 '--all' 之一。");
        }

        var load = TaskLoader.TryLoad(context, "failures", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        var path = LedgerPath(context, definition.TaskId);
        var damaged = IsDamaged(path);
        var ledger = new PermanentFailureLedger(path);

        var cleared = new JsonArray();

        if (clearAll)
        {
            // 整表清：先快照键，再逐条 ClearAndSave。
            // 单条 ClearAndSave 会写整个文件 —— 清 N 条写 N 次，N 通常个位数，可接受；
            // 换成「先全清再存一次」需要新增一个批量 API，而那个 API 一旦有人误用就变成
            // 「不落盘也报成功」，不值得为了这点写入次数引入。
            foreach (var existing in ledger.Entries.Keys.ToList())
            {
                if (ledger.ClearAndSave(existing))
                {
                    cleared.AddValue(existing);
                }
            }
        }
        else if (ledger.ClearAndSave(key!))
        {
            cleared.AddValue(key);
        }

        var result = new JsonObject
        {
            ["taskId"] = definition.TaskId,
            ["ledgerPath"] = path,
            ["clearedCount"] = cleared.Count,
            ["cleared"] = cleared,
            ["remainingCount"] = ledger.Entries.Count,
            ["damaged"] = damaged,
        };

        var lines = new List<string>
        {
            cleared.Count > 0
                ? $"已清账 {cleared.Count} 条（剩余 {ledger.Entries.Count} 条）。下次 sync 会重新试这些路径。"
                : $"没有清掉任何条目（台账现有 {ledger.Entries.Count} 条）。",
        };

        if (clearAll is false && cleared.Count == 0 && ledger.Entries.Count > 0)
        {
            // 键对不上是最常见的误用：不解释清楚，用户会以为「命令坏了」。
            lines.Add($"  --key 与台账里的键不一致（键形如 a|CopyToB|foo/bar.txt，用 'failures list' 复制原样的一串）。");
        }

        if (damaged)
        {
            lines.Add("  ⚠ 台账文件存在但读不出来（损坏 / 版本不符），本次按空台账处理；清完会重写成一份干净的。");
        }

        lines.Add("  提醒：清账只改台账，不跑同步 —— 请随后 'sync --task-id <id> --preview' 确认那条路径真的好了。");

        return CommandOutput.Succeed(context, "failures.clear", result, lines: lines);
    }

    /// <summary>台账文件路径（与引擎同一个落点：<c>&lt;任务数据目录&gt;/failures.json</c>）。</summary>
    private static string LedgerPath(CliContext context, string taskId) =>
        Path.Combine(context.TaskStateRoot(taskId), "failures.json");

    /// <summary>
    /// 台账文件是否「存在但读不出来」。格式知识在引擎侧（<see cref="PermanentFailureLedger.IsDamaged"/>），
    /// 这里只转发一句 —— Host 不该知道台账 JSON 长什么样。
    /// </summary>
    private static bool IsDamaged(string path) => PermanentFailureLedger.IsDamaged(path, out _);
}
