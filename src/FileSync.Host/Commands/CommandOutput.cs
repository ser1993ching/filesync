using System.Text.Json.Nodes;

namespace FileSync.Host.Commands;

/// <summary>
/// 命令输出的统一出口。
///
/// 文本模式给人看，JSON 模式给脚本看；两者的**内容必须一致**（同一个结果，两种渲染），
/// 否则「CLI 显示成功但 JSON 说失败」这种事迟早会发生。
/// </summary>
internal static class CommandOutput
{
    /// <summary>成功输出：JSON 模式写信封，文本模式逐行写。</summary>
    public static int Succeed(
        CliContext context,
        string command,
        JsonObject result,
        JsonObject? diagnostics = null,
        IReadOnlyList<string>? lines = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(result);

        if (context.Json)
        {
            context.Output.WriteLine(JsonEnvelope.Success(command, result, diagnostics));
            return ExitCodes.Success;
        }

        foreach (var line in lines ?? [])
        {
            context.Output.WriteLine(line);
        }

        return ExitCodes.Success;
    }

    /// <summary>失败输出：错误信息走 stderr，JSON 模式写失败信封到 stdout。</summary>
    public static int Fail(
        CliContext context,
        string command,
        int exitCode,
        string message,
        JsonObject? diagnostics = null,
        JsonObject? result = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(message);

        if (context.Json)
        {
            context.Output.WriteLine(
                JsonEnvelope.Failure(command, exitCode, ExitCodes.CodeName(exitCode), message, result, diagnostics));
        }
        else
        {
            context.Error.WriteLine($"错误[{ExitCodes.CodeName(exitCode)}]：{message}");
        }

        return exitCode;
    }
}
