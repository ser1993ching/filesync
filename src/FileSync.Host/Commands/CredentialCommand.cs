using System.Text.Json.Nodes;
using FileSync.Platform.Windows.Credentials;

namespace FileSync.Host.Commands;

/// <summary>
/// 凭据命令：<c>credential set|list|remove</c>。
///
/// 凭据走 **Windows 凭据管理器**（规范 §6：不得落明文配置/日志）：
/// <list type="bullet">
/// <item><b>密钥只从标准输入读</b>（<c>--password-stdin</c>），**永远不接受命令行参数** ——
/// 命令行参数会进进程列表、进 shell 历史、进工单截图；</item>
/// <item><b>任务定义里只存目标名</b>（<c>FileSync:\\server\share</c>），密钥永远不进配置文件；</item>
/// <item><b>所有输出都不含密钥</b>（连错误消息也不含）。</item>
/// </list>
/// </summary>
public static class CredentialCommand
{
    /// <summary>凭据目标名的前缀（与 <see cref="WindowsCredentialStore.TargetPrefix"/> 一致）。</summary>
    public const string TargetPrefix = WindowsCredentialStore.TargetPrefix;

    private static readonly CommandSpec SetSpec = new(
        "credential.set",
        ["endpoint", "user"],
        ["password-stdin"]);

    private static readonly CommandSpec ListSpec = new(
        "credential.list",
        [],
        []);

    private static readonly CommandSpec RemoveSpec = new(
        "credential.remove",
        ["endpoint", "target"],
        []);

    /// <summary>执行 <c>credential</c>。</summary>
    public static Task<int> RunAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        if (tokens.Length == 0)
        {
            return Task.FromResult(CommandOutput.Fail(
                context,
                "credential",
                ExitCodes.UsageError,
                "用法：filesync credential set|list|remove …"));
        }

        return tokens[0] switch
        {
            "set" => RunSetAsync(context, tokens[1..], ct),
            "list" => RunListAsync(context, tokens[1..]),
            "remove" => RunRemoveAsync(context, tokens[1..]),
            _ => Task.FromResult(CommandOutput.Fail(
                context,
                "credential",
                ExitCodes.UsageError,
                $"未知子命令「{tokens[0]}」（可用：set / list / remove）")),
        };
    }

    private static Task<int> RunSetAsync(CliContext context, string[] tokens, CancellationToken ct)
    {
        var parsed = CliOptions.Parse(tokens, SetSpec);
        if (!parsed.Ok)
        {
            return Task.FromResult(CommandOutput.Fail(context, "credential", ExitCodes.UsageError, parsed.Error!));
        }

        var endpoint = parsed.Value("endpoint");
        var user = parsed.Value("user");

        if (endpoint is null || user is null)
        {
            return Task.FromResult(CommandOutput.Fail(
                context,
                "credential",
                ExitCodes.UsageError,
                "必填选项缺失：--endpoint（远端共享路径）与 --user（用户名）。"));
        }

        if (!parsed.Has("password-stdin"))
        {
            // 密钥**只能**从标准输入读：命令行参数会进进程列表与 shell 历史。
            return Task.FromResult(CommandOutput.Fail(
                context,
                "credential",
                ExitCodes.UsageError,
                "缺少 --password-stdin：密钥只允许从标准输入读（命令行参数会进进程列表与 shell 历史）。"));
        }

        var secret = context.Input.ReadLine();
        if (string.IsNullOrEmpty(secret))
        {
            return Task.FromResult(CommandOutput.Fail(
                context,
                "credential",
                ExitCodes.UsageError,
                "标准输入里没有读到密钥（读一行，不含换行）。"));
        }

        var target = WindowsCredentialStore.TargetForEndpoint(endpoint);
        var result = new WindowsCredentialStore().Save(target, user, secret);

        if (!result.Success)
        {
            return Task.FromResult(CommandOutput.Fail(
                context,
                "credential",
                ExitCodes.ConfigurationInvalid,
                $"保存凭据失败：{result.Message ?? result.ToString()}"));
        }

        var payload = new JsonObject
        {
            ["target"] = target,
            ["userName"] = user,
        };

        return Task.FromResult(CommandOutput.Succeed(
            context,
            "credential",
            payload,
            new JsonObject { ["storedIn"] = "Windows 凭据管理器" },
            [$"已保存凭据「{target}」（用户 {user}）；密钥存于 Windows 凭据管理器，不写入配置文件与日志。"]));
    }

    private static Task<int> RunListAsync(CliContext context, string[] tokens)
    {
        var parsed = CliOptions.Parse(tokens, ListSpec);
        if (!parsed.Ok)
        {
            return Task.FromResult(CommandOutput.Fail(context, "credential", ExitCodes.UsageError, parsed.Error!));
        }

        var summaries = new WindowsCredentialStore().List();

        var rows = new JsonArray();
        foreach (var summary in summaries)
        {
            rows.AddNode(new JsonObject
            {
                ["target"] = summary.Target,
                ["userName"] = summary.UserName,
            });
        }

        var lines = summaries.Count == 0
            ? new[] { "没有配置任何凭据。" }
            : summaries.Select(s => $"{s.Target}  用户 {s.UserName}").ToArray();

        return Task.FromResult(CommandOutput.Succeed(
            context,
            "credential",
            new JsonObject { ["credentials"] = rows },
            new JsonObject { ["count"] = summaries.Count },
            lines));
    }

    private static Task<int> RunRemoveAsync(CliContext context, string[] tokens)
    {
        var parsed = CliOptions.Parse(tokens, RemoveSpec);
        if (!parsed.Ok)
        {
            return Task.FromResult(CommandOutput.Fail(context, "credential", ExitCodes.UsageError, parsed.Error!));
        }

        var target = parsed.Value("target") ?? parsed.Value("endpoint");
        if (target is null)
        {
            return Task.FromResult(CommandOutput.Fail(
                context,
                "credential",
                ExitCodes.UsageError,
                "必填选项缺失：--endpoint（远端共享路径）或 --target（完整目标名）。"));
        }

        // 传的是共享路径时按共享归一；传的是完整目标名时原样使用。
        var normalized = target.StartsWith(TargetPrefix, StringComparison.Ordinal)
            ? target
            : WindowsCredentialStore.TargetForEndpoint(target);

        // 注意：存储层的 Delete 是幂等的（不存在也算成功），
        // 但 CLI 要区分「真的删了」与「压根没这条凭据」——后者是命令行传错目标，报 3。
        var existing = new WindowsCredentialStore().TryRead(normalized);
        if (existing.Status == CredentialStoreStatus.NotFound)
        {
            return Task.FromResult(CommandOutput.Fail(
                context,
                "credential",
                ExitCodes.ConfigurationInvalid,
                $"凭据不存在：{normalized}"));
        }

        var result = new WindowsCredentialStore().Delete(normalized);

        if (!result.Success)
        {
            return Task.FromResult(CommandOutput.Fail(
                context,
                "credential",
                ExitCodes.ConfigurationInvalid,
                $"删除凭据失败：{result.Message ?? result.ToString()}"));
        }

        return Task.FromResult(CommandOutput.Succeed(
            context,
            "credential",
            new JsonObject { ["target"] = normalized },
            new JsonObject(),
            [$"已删除凭据「{normalized}」。"]));
    }
}
