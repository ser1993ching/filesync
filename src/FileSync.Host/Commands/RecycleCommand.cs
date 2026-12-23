using System.Text.Json.Nodes;
using FileSync.Abstractions.Ipc;
using FileSync.Host.Ipc;

namespace FileSync.Host.Commands;

/// <summary>
/// 回收区命令：<c>recycle list</c> / <c>recycle restore</c>（待办 #24 ③）。
///
/// ### 为什么要有它
///
/// <see cref="RecycleCenterService"/> 早就把「查看 / 还原」写完了，但**只有 IPC 界面**能用
/// （<c>docs/恢复手册.md</c> §8 因此写着「没有一键还原命令」）。要还原一个文件，
/// 用户得开 UI 或者手工搬回来 —— 手工搬最容易犯的错是覆盖了同名文件。
///
/// 这个命令就是那条**命令行**通道：搬移逻辑一个字都没重写，全部转给
/// <see cref="RecycleCenterService.RestoreAsync"/>（它下面用的是引擎恢复器同一段端点原语
/// <c>RecycleArea.MoveOutAsync</c>）。于是「绝不覆盖」这条纪律自动继承：
/// 目标已存在 → 端点硬拒绝 → 这里翻译成退出码 5 + 可读原因，源文件仍在原处。
///
/// ### 三条不许踩的线
///
/// <list type="number">
/// <item><b>不给默认目标</b>：回收区布局只存 basename，原相对路径已经丢了。
/// 默默还原到「root 下同名位置」很可能不是用户想要的地方 —— 所以 <c>--to</c> 必须显式给。
/// 列表里会给出 <c>suggestedTarget</c>，但那只是**推定值**，照抄之前请先看一眼。</item>
/// <item><b>不顺手跑同步</b>：还原只把文件搬回同步 root，不跑 sync。
/// 下一次同步会把它当成新文件（这正是用户要的），要不要跑是用户的决定。</item>
/// <item><b>失败即不动</b>：所有拒绝都发生在移动之前，源文件仍在回收区；
/// 退出码 5（需人工处理）而不是 4（同步失败）—— 没有同步，只有一次被拒的搬移。</item>
/// </list>
/// </summary>
public static class RecycleCommand
{
    private static readonly CommandSpec ListSpec = new("recycle list", ["task-id", "side", "offset", "limit"], []);

    private static readonly CommandSpec RestoreSpec = new("recycle restore", ["task-id", "side", "path", "to"], []);

    /// <summary>分派 <c>recycle</c> 子命令。</summary>
    public static async Task<int> RunAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        if (tokens.Length == 0)
        {
            return CommandOutput.Fail(
                context,
                "recycle",
                ExitCodes.UsageError,
                "recycle 需要子命令：list / restore。");
        }

        var subcommand = tokens[0];
        var rest = tokens[1..];

        return subcommand switch
        {
            "list" => await ListAsync(context, rest, ct).ConfigureAwait(false),
            "restore" => await RestoreAsync(context, rest, ct).ConfigureAwait(false),
            _ => CommandOutput.Fail(
                context,
                "recycle",
                ExitCodes.UsageError,
                $"未知的 recycle 子命令 '{subcommand}'（可用：list / restore）。"),
        };
    }

    private static async Task<int> ListAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        var parsed = CliOptions.Parse(tokens, ListSpec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "recycle.list", ExitCodes.UsageError, parsed.Error!);
        }

        var load = TaskLoader.TryLoad(context, "recycle", parsed.Value("task-id"), out var definition);
        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        var side = NormalizeSide(parsed.Value("side"), out var sideError);
        if (sideError is not null)
        {
            return CommandOutput.Fail(context, "recycle.list", ExitCodes.UsageError, sideError);
        }

        // 分页参数：给了就得认得懂。非法值当「没给」会让脚本默默拿到第 1 页，
        // 然后以为「就这么几条」—— 所以非法一律 2。
        if (!TryParseInt(parsed.Value("offset"), 0, out var offset) || offset < 0)
        {
            return CommandOutput.Fail(
                context,
                "recycle.list",
                ExitCodes.UsageError,
                $"--offset 取值非法：「{parsed.Value("offset")}」（必须是非负整数）。");
        }

        if (!TryParseInt(parsed.Value("limit"), ListRecycleRequestDefaultLimit, out var limit) || limit < 1)
        {
            return CommandOutput.Fail(
                context,
                "recycle.list",
                ExitCodes.UsageError,
                $"--limit 取值非法：「{parsed.Value("limit")}」（必须是正整数）。");
        }

        // 上限与 IPC 分页同一口径（PagedTaskQuery.MaxLimit），不另定一套。
        if (limit > PagedTaskQuery.MaxLimit)
        {
            return CommandOutput.Fail(
                context,
                "recycle.list",
                ExitCodes.UsageError,
                $"--limit 超出上限（{PagedTaskQuery.MaxLimit}），收到 {limit}。");
        }

        var service = new RecycleCenterService(context.DataRoot);

        var (page, summary) = await service
            .ListAsync(definition.TaskId, side, offset, limit, ct)
            .ConfigureAwait(false);

        var entries = new JsonArray();

        foreach (var entry in page.Items)
        {
            entries.AddNode(new JsonObject
            {
                ["side"] = entry.Side,
                ["recyclePath"] = entry.RecyclePath,
                ["originalName"] = entry.OriginalName,
                ["operationId"] = entry.OperationId,
                ["kind"] = entry.Kind,
                ["length"] = entry.Length,
                ["createdAtUtc"] = entry.CreatedAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                ["suggestedTarget"] = entry.SuggestedTarget,
            });
        }

        var result = new JsonObject
        {
            ["taskId"] = definition.TaskId,
            ["side"] = side,
            ["offset"] = page.Offset,
            ["limit"] = page.Limit,
            ["totalCount"] = page.TotalCount,
            ["returnedCount"] = page.Items.Count,
            ["summary"] = new JsonObject
            {
                ["availableSides"] = ToJsonArray(summary.AvailableSides),
                ["totalCount"] = summary.TotalCount,
                ["totalBytes"] = summary.TotalBytes,
                ["note"] = summary.Note,
            },
            ["entries"] = entries,
        };

        var lines = new List<string>
        {
            $"任务 {definition.TaskId} 的回收区（{side?.ToUpperInvariant() ?? "A+B"}）："
            + $"共 {page.TotalCount} 条 / {summary.TotalBytes} 字节（本页 {page.Items.Count} 条）",
            "  " + summary.Note,
        };

        foreach (var entry in page.Items)
        {
            lines.Add(
                $"  [{entry.Side}] {entry.RecyclePath} · {entry.Kind} · {entry.Length} 字节"
                + $" · 推定目标 {entry.SuggestedTarget}");
        }

        if (page.Offset + page.Items.Count < page.TotalCount)
        {
            lines.Add($"  还有更多：--offset {page.Offset + page.Items.Count}");
        }

        if (page.Items.Count > 0)
        {
            lines.Add(
                "  还原一条：recycle restore --task-id <id> --side <a|b> "
                + "--path \"<上面的回收区路径>\" --to <相对同步 root 的路径>");
            lines.Add("  ⚠ 回收区没有记录原始相对路径，suggestedTarget 只是 basename 推定值，用之前请核对。");
        }

        return CommandOutput.Succeed(context, "recycle.list", result, lines: lines);
    }

    private static async Task<int> RestoreAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        var parsed = CliOptions.Parse(tokens, RestoreSpec);
        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "recycle.restore", ExitCodes.UsageError, parsed.Error!);
        }

        var side = NormalizeSide(parsed.Value("side"), out var sideError);
        if (sideError is not null || side is null)
        {
            // restore 必须指定侧：A/B 各有自己的回收区，蒙一个就可能搬到另一侧去。
            return CommandOutput.Fail(
                context,
                "recycle.restore",
                ExitCodes.UsageError,
                sideError ?? "必须给出 '--side a' 或 '--side b'（A/B 各有自己的回收区，不能替你猜）。");
        }

        var taskId = parsed.Value("task-id");
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return CommandOutput.Fail(context, "recycle.restore", ExitCodes.UsageError, "必须给出 '--task-id <id>'。");
        }

        var recyclePath = parsed.Value("path");
        var target = parsed.Value("to");

        if (string.IsNullOrWhiteSpace(recyclePath))
        {
            return CommandOutput.Fail(
                context,
                "recycle.restore",
                ExitCodes.UsageError,
                "必须给出 '--path <回收区路径>'（形如 20260102/op-1/x.txt，用 'recycle list' 复制原样的一串）。");
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            return CommandOutput.Fail(
                context,
                "recycle.restore",
                ExitCodes.UsageError,
                "必须给出 '--to <相对同步 root 的路径>'。回收区没有记录原始相对路径，"
                    + "所以不给一个推定值替你猜 —— 放错地方比不还原更糟。");
        }

        var service = new RecycleCenterService(context.DataRoot);

        var response = await service
            .RestoreAsync(taskId, side, recyclePath, target, ct)
            .ConfigureAwait(false);

        var result = new JsonObject
        {
            ["taskId"] = taskId,
            ["side"] = side,
            ["recyclePath"] = recyclePath,
            ["target"] = target,
            ["succeeded"] = response.Succeeded,
            ["refusalKind"] = response.RefusalKind,
            ["message"] = response.Message,
        };

        // 消息理论上不该为空（每条拒绝都写了原因），但契约上是可空的：
        // 真出现空消息时补一句兜底，而不是让 NullReferenceException 变成退出码 1（崩溃）。
        var message = response.Message ?? (response.Succeeded ? "已还原。" : "还原被拒绝（没有给出原因）。");

        // ★ 被拒绝 = 需人工处理（5），不是同步失败（4）：没有同步发生，只有一次被拒的搬移。
        // 用户脚本可以据此区分「操作没成（要改参数）」和「同步跑坏了（要看日志）」。
        return response.Succeeded
            ? CommandOutput.Succeed(context, "recycle.restore", result, lines: [message])
            : CommandOutput.Fail(
                context,
                "recycle.restore",
                ExitCodes.ManualInterventionRequired,
                message,
                result: result);
    }

    /// <summary>列表默认每页条数（与 <see cref="ListRecycleRequest.Limit"/> 的默认值保持一致）。</summary>
    private const int ListRecycleRequestDefaultLimit = 50;

    /// <summary>把字符串列表装成 AOT 友好的 JsonArray。</summary>
    private static JsonArray ToJsonArray(IReadOnlyList<string> values)
    {
        var array = new JsonArray();

        foreach (var value in values)
        {
            array.AddValue(value);
        }

        return array;
    }

    /// <summary>把 <c>--side</c> 归一成 <c>a</c>/<c>b</c>/null；非法值给出可读错误。</summary>
    private static string? NormalizeSide(string? text, out string? error)
    {
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var normalized = text.Trim().ToLowerInvariant();

        if (normalized is "a" or "b")
        {
            return normalized;
        }

        error = $"--side 取值非法：「{text}」（只能是 a 或 b）。";
        return null;
    }

    /// <summary>解析可选整数选项；未给时用默认值。</summary>
    private static bool TryParseInt(string? text, int fallback, out int value)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            value = fallback;
            return true;
        }

        return int.TryParse(
            text,
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out value);
    }
}
