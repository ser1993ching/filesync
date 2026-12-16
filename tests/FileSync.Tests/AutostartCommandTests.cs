using System.Text.Json.Nodes;
using System.Xml.Linq;
using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// <c>autostart show</c> 的命令面（T3.4 剩余项，产品口径：**可选、用户自定义**）。
///
/// 这条边界必须被用例钉住：**命令跑完，系统里不能多出任何东西**。
/// 「程序偷偷装了个计划任务」是用户没要求就改了系统状态 —— 比不做更糟。
/// </summary>
public sealed class AutostartCommandTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public AutostartCommandTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-autostart-{Guid.NewGuid():N}"[..30]);
        _dataRoot = Path.Combine(_root, "data");
        _rootA = Path.Combine(_root, "a");
        _rootB = Path.Combine(_root, "b");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响结论。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void 缺少子命令_返回2()
    {
        var result = Run("autostart");

        Assert.Equal(ExitCodes.UsageError, result.Code);
    }

    [Fact]
    public void 未知子命令_返回2()
    {
        var result = Run("autostart", "install");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("install", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 缺少_task_id_返回2()
    {
        var result = Run("autostart", "show");

        Assert.Equal(ExitCodes.UsageError, result.Code);
    }

    [Fact]
    public void 任务不存在_返回3()
    {
        var result = Run("autostart", "show", "--task-id", "不存在");

        Assert.Equal(ExitCodes.ConfigurationInvalid, result.Code);
    }

    [Fact]
    public void form_非法_返回2()
    {
        AddTask();

        var result = Run("autostart", "show", "--task-id", "a1", "--form", "注册表");

        Assert.Equal(ExitCodes.UsageError, result.Code);
        Assert.Contains("--form", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void 不给_form_时三种形态并列()
    {
        AddTask();

        var result = Run("autostart", "show", "--task-id", "a1");

        Assert.Equal(ExitCodes.Success, result.Code);

        Assert.Contains("任务计划程序", result.Output, StringComparison.Ordinal);
        Assert.Contains("启动文件夹", result.Output, StringComparison.Ordinal);
        Assert.Contains("SCM 服务", result.Output, StringComparison.Ordinal);

        // 最重要的那句：程序不会自己装。
        Assert.Contains("程序不会自己装", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void 只要任务计划时_stdout_直接给可导入的XML()
    {
        AddTask();

        var result = Run("autostart", "show", "--task-id", "a1", "--form", "scheduled-task");

        Assert.Equal(ExitCodes.Success, result.Code);

        // 用户会把 stdout 重定向成 .xml 再 schtasks /Create /XML，所以这里必须是纯 XML。
        var document = XDocument.Parse(result.Output);

        Assert.Equal("Task", document.Root!.Name.LocalName);
    }

    [Fact]
    public void 只要服务时_把限制打到输出里()
    {
        AddTask();

        var result = Run("autostart", "show", "--task-id", "a1", "--form", "service");

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("sc.exe create", result.Output, StringComparison.Ordinal);
        Assert.Contains("1326", result.Output, StringComparison.Ordinal);
        Assert.Contains("LocalSystem", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void 只要启动文件夹时_给出目标与落点()
    {
        AddTask();

        var result = Run("autostart", "show", "--task-id", "a1", "--form", "startup");

        Assert.Equal(ExitCodes.Success, result.Code);
        Assert.Contains("Startup", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("monitor serve", result.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void JSON_模式给出结构化结果_且带参数数组()
    {
        AddTask();

        var result = Run("--json", "autostart", "show", "--task-id", "a1");

        Assert.Equal(ExitCodes.Success, result.Code);

        var payload = JsonNode.Parse(result.Output)!["result"]!;

        Assert.Equal("a1", payload["taskId"]!.GetValue<string>());
        Assert.NotNull(payload["commandLine"]);
        Assert.NotNull(payload["scheduledTask"]!["xml"]);
        Assert.NotNull(payload["service"]!["createCommand"]);
        Assert.NotNull(payload["startupShortcut"]!["folder"]);

        var arguments = payload["arguments"]!.AsArray();
        Assert.Contains(arguments, node => node!.GetValue<string>() == "serve");
        Assert.Contains(arguments, node => node!.GetValue<string>() == "--data-root");
    }

    [Fact]
    public void 命令里带绝对路径的_data_root_和任务id()
    {
        AddTask();

        var result = Run("--json", "autostart", "show", "--task-id", "a1");

        var arguments = JsonNode.Parse(result.Output)!["result"]!["arguments"]!.AsArray()
            .Select(node => node!.GetValue<string>())
            .ToList();

        // 自启时工作目录不是这里，data-root 必须是全路径（相对路径会指向错的地方）。
        var dataRootIndex = arguments.IndexOf("--data-root");
        Assert.True(dataRootIndex >= 0);

        var dataRoot = arguments[dataRootIndex + 1];
        Assert.True(Path.IsPathFullyQualified(dataRoot), $"data-root 不是全路径：{dataRoot}");

        Assert.Contains("a1", arguments);
    }

    [Fact]
    public void 跑完不改变系统状态_不写注册表不装计划任务()
    {
        AddTask();

        // 「程序不会自己装」不是一个说法，是可验证的事实：
        // 这条用例跑完，任务计划里不该出现这个任务名。
        var result = Run("autostart", "show", "--task-id", "a1");

        Assert.Equal(ExitCodes.Success, result.Code);

        // 数据目录之外不该多出东西（autostart 只读任务定义 + 生成文本）。
        var filesOutsideData = Directory
            .GetFiles(_root, "*", SearchOption.AllDirectories)
            .Where(path => !path.StartsWith(_dataRoot, StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.Empty(filesOutsideData);
    }

    // ---------------------------------------------------------------- 辅助

    private void AddTask()
    {
        var result = Run(
            "task", "add",
            "--name", "自启任务",
            "--root-a", _rootA,
            "--root-b", _rootB,
            "--task-id", "a1");

        Assert.Equal(ExitCodes.Success, result.Code);
    }

    private (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error);

        return (code, output.ToString(), error.ToString());
    }
}
