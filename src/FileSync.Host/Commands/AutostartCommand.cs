using System.Globalization;
using System.Text.Json.Nodes;

namespace FileSync.Host.Commands;

/// <summary>
/// <c>autostart</c>：开机自启的**注册物**（T3.4 剩余项，产品口径：**可选、用户自定义**）。
///
/// ## 这个命令**不装**任何东西
///
/// 它只打印三种形态各自的注册物（任务计划 XML / 启动文件夹路径 / <c>sc create</c> 命令行），
/// 用户自己读完、自己决定接不接。所有动作（<c>schtasks /Create</c>、<c>sc create</c>、
/// 放快捷方式）都由用户在自己的终端里执行 —— 因为那些动作的影响面
/// （以什么身份跑、开机跑几次、卸载怎么清）只有用户自己能判断。
///
/// 子命令：
/// <list type="bullet">
/// <item><c>autostart show --task-id &lt;id&gt; [--form scheduled-task|service|startup]</c>：
/// 打印注册物；给 <c>--form</c> 就只打印那一种。</item>
/// </list>
///
/// 退出码：0 正常；2 用法错误；3 任务不存在或配置非法。
/// </summary>
public static class AutostartCommand
{
    private static readonly CommandSpec Spec = new(
        "autostart",
        ["task-id", "form"],
        []);

    /// <summary>执行 <c>autostart</c>。</summary>
    public static int Run(CliContext context, string[] tokens)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(tokens);

        if (tokens.Length == 0)
        {
            return CommandOutput.Fail(
                context,
                "autostart",
                ExitCodes.UsageError,
                "缺少子命令：autostart show --task-id <id> [--form scheduled-task|service|startup]。");
        }

        if (!string.Equals(tokens[0], "show", StringComparison.Ordinal))
        {
            return CommandOutput.Fail(
                context,
                "autostart",
                ExitCodes.UsageError,
                $"未知子命令 '{tokens[0]}'（目前只有 show）。");
        }

        return Show(context, tokens[1..]);
    }

    private static int Show(CliContext context, string[] tokens)
    {
        var parsed = CliOptions.Parse(tokens, Spec);

        if (!parsed.Ok)
        {
            return CommandOutput.Fail(context, "autostart", ExitCodes.UsageError, parsed.Error!);
        }

        if (!TryParseForm(parsed.Value("form"), out var form, out var formError))
        {
            return CommandOutput.Fail(context, "autostart", ExitCodes.UsageError, formError!);
        }

        var load = TaskLoader.TryLoad(context, "autostart", parsed.Value("task-id"), out var definition);

        if (load != ExitCodes.Success || definition is null)
        {
            return load;
        }

        var hostExecutable = ResolveHostExecutable();

        var command = AutostartPlan.BuildServeCommand(
            hostExecutable,
            context.DataRoot,
            definition.TaskId);

        var taskName = string.Create(
            CultureInfo.InvariantCulture,
            $"FileSyncMonitor-{definition.TaskId}");

        var lines = new List<string>();
        var result = new JsonObject
        {
            ["taskId"] = definition.TaskId,
            ["commandLine"] = command.ToCommandLine(),
            ["arguments"] = command.ToJsonArray(),
            ["workingDirectory"] = command.WorkingDirectory,
        };

        if (form is null or AutostartPlan.AutostartForm.ScheduledTask)
        {
            var xml = AutostartPlan.BuildScheduledTaskXml(command, taskName);

            result["scheduledTask"] = new JsonObject
            {
                ["taskName"] = taskName,
                ["xml"] = xml,
            };

            if (form is AutostartPlan.AutostartForm.ScheduledTask)
            {
                // 只要这一种时，stdout 直接给 XML：用户可以重定向到文件再 schtasks /Create /XML。
                lines.Add(xml);
            }
        }

        if (form is null or AutostartPlan.AutostartForm.StartupShortcut)
        {
            result["startupShortcut"] = new JsonObject
            {
                ["folder"] = AutostartPlan.StartupFolderPath,
                ["target"] = command.ToCommandLine(),
            };

            if (form is AutostartPlan.AutostartForm.StartupShortcut)
            {
                lines.Add($"目标（新建快捷方式后填这里）：{command.ToCommandLine()}");
                lines.Add($"放到：{AutostartPlan.StartupFolderPath}");
                lines.Add("限制：快捷方式本身不会被系统重建，也不会自动重启（重启靠 monitor serve 自己）。");
            }
        }

        if (form is null or AutostartPlan.AutostartForm.Service)
        {
            var (serviceLine, caveats) = AutostartPlan.BuildServiceCreateCommand(command, taskName);

            result["service"] = new JsonObject
            {
                ["createCommand"] = serviceLine,
                ["caveats"] = ToJsonArray(caveats),
            };

            if (form is AutostartPlan.AutostartForm.Service)
            {
                lines.Add(serviceLine);
                lines.Add(string.Empty);
                lines.Add("⚠ 这一形态的限制（务必先读）：");

                foreach (var caveat in caveats)
                {
                    lines.Add("  - " + caveat);
                }
            }
        }

        if (form is null)
        {
            // 不给 --form 时给一份「三种形态并列」的说明，并明确「程序不会自己装」。
            lines.Add(AutostartPlan.BuildInstructions(command, definition.TaskId));
        }

        return CommandOutput.Succeed(context, "autostart", result, lines: lines);
    }

    private static JsonArray ToJsonArray(IReadOnlyList<string> values)
    {
        var array = new JsonArray();

        foreach (var value in values)
        {
            array.AddValue(value);
        }

        return array;
    }

    /// <summary>
    /// 找 Host 可执行文件（自启注册物里必须写**全路径**）。
    ///
    /// 与 <c>monitor serve</c> 同一套顺序：先 <c>FileSync.Host.exe</c>，再退到 dll。
    /// 自启场景下**绝不能**写一个相对路径或宿主路径 —— 开机时的工作目录不是这里。
    /// </summary>
    private static string ResolveHostExecutable()
    {
        var directory = AppContext.BaseDirectory;

        var exePath = Path.Combine(directory, "FileSync.Host.exe");

        if (File.Exists(exePath))
        {
            return exePath;
        }

        var dllPath = Path.Combine(directory, "FileSync.Host.dll");

        if (File.Exists(dllPath))
        {
            return dllPath;
        }

        var current = Environment.ProcessPath;

        return string.IsNullOrEmpty(current) ? exePath : current;
    }

    private static bool TryParseForm(
        string? text,
        out AutostartPlan.AutostartForm? form,
        out string? error)
    {
        form = null;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        switch (text.Trim().ToLowerInvariant())
        {
            case "scheduled-task":
            case "task":
                form = AutostartPlan.AutostartForm.ScheduledTask;
                return true;

            case "service":
            case "scm":
                form = AutostartPlan.AutostartForm.Service;
                return true;

            case "startup":
            case "shortcut":
                form = AutostartPlan.AutostartForm.StartupShortcut;
                return true;

            default:
                error = $"--form 只能是 scheduled-task / service / startup：「{text}」。";
                return false;
        }
    }
}
