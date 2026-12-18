using System.Reflection;
using System.Xml.Linq;

namespace FileSync.Tests;

/// <summary>
/// 依赖方向门禁（v3 技术架构总览 §3）。依赖只能向下：
/// Core 不引用 Windows API/SMB/UI/具体存储；Ui 只能经 Host/IPC。
/// </summary>
public class ArchitectureTests
{
    private static readonly string[] AllModules =
    [
        "FileSync.Abstractions",
        "FileSync.Core",
        "FileSync.Storage",
        "FileSync.Platform.Windows",
        "FileSync.Engine",
        "FileSync.Host",
        "FileSync.Ui",
        "FileSync.Launcher",
    ];

    /// <summary>每个模块允许引用的 FileSync 模块集合（项目级，必须精确匹配）。</summary>
    private static readonly Dictionary<string, string[]> AllowedDependencies = new()
    {
        ["FileSync.Abstractions"] = [],
        ["FileSync.Core"] = ["FileSync.Abstractions"],
        ["FileSync.Storage"] = ["FileSync.Abstractions"],
        ["FileSync.Platform.Windows"] = ["FileSync.Abstractions"],
        ["FileSync.Engine"] = ["FileSync.Abstractions", "FileSync.Core", "FileSync.Platform.Windows", "FileSync.Storage"],
        ["FileSync.Host"] = ["FileSync.Abstractions", "FileSync.Core", "FileSync.Engine", "FileSync.Platform.Windows", "FileSync.Storage"],
        ["FileSync.Ui"] = ["FileSync.Abstractions"],
        // 启动器只允许依赖「契约 + 平台层」：它自己不碰引擎、不碰存储、不碰界面实现。
        ["FileSync.Launcher"] = ["FileSync.Abstractions", "FileSync.Platform.Windows"],
    };

    /// <summary>允许使用 P/Invoke 的模块：只有平台适配层与自绘 UI。</summary>
    private static readonly string[] NativeInteropAllowed = ["FileSync.Platform.Windows", "FileSync.Ui"];

    /// <summary>
    /// 模块名 → 程序集名。
    ///
    /// ★ 启动器是**唯一一个项目名与程序集名不同**的模块：
    /// 项目叫 <c>FileSync.Launcher</c>（源码目录名），而它产出的 exe 叫
    /// <c>FileSync.exe</c>（用户双击的那个图标）—— 所以这里必须显式记一份映射，
    /// 否则门禁会按项目名去 <c>Assembly.Load</c>，加载不到。
    /// </summary>
    private static readonly Dictionary<string, string> ModuleAssemblies = new()
    {
        ["FileSync.Abstractions"] = "FileSync.Abstractions",
        ["FileSync.Core"] = "FileSync.Core",
        ["FileSync.Storage"] = "FileSync.Storage",
        ["FileSync.Platform.Windows"] = "FileSync.Platform.Windows",
        ["FileSync.Engine"] = "FileSync.Engine",
        ["FileSync.Host"] = "FileSync.Host",
        ["FileSync.Ui"] = "FileSync.Ui",
        ["FileSync.Launcher"] = "FileSync",
    };

    public static TheoryData<string> Modules
    {
        get
        {
            var data = new TheoryData<string>();
            foreach (var module in AllModules)
            {
                data.Add(module);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void Project_References_Match_Allowed_Dependencies(string module)
    {
        var actual = GetProjectReferences(module);
        var allowed = AllowedDependencies[module].OrderBy(n => n, StringComparer.Ordinal).ToArray();

        Assert.Equal(allowed, actual);
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void Assembly_References_Stay_Within_Allowed_Dependencies(string module)
    {
        var referenced = Assembly.Load(ModuleAssemblies[module]).GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(n => n.StartsWith("FileSync.", StringComparison.Ordinal))
            .ToArray();

        var allowed = AllowedDependencies[module];
        var violations = referenced.Where(r => !allowed.Contains(r, StringComparer.Ordinal)).ToArray();

        Assert.Empty(violations);
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void Only_Platform_And_Ui_May_Use_Native_Interop(string module)
    {
        if (NativeInteropAllowed.Contains(module, StringComparer.Ordinal))
        {
            return;
        }

        var assembly = Assembly.Load(ModuleAssemblies[module]);
        var offenders = assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttributes(typeof(System.Runtime.InteropServices.DllImportAttribute), false).Length > 0)
            .Select(m => m.DeclaringType?.FullName + "." + m.Name)
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void Core_Does_Not_Depend_On_FileSystemWatcher()
    {
        var referenced = Assembly.Load("FileSync.Core").GetReferencedAssemblies().Select(a => a.Name!).ToArray();

        Assert.DoesNotContain("System.IO.FileSystemWatcher", referenced);
    }

    [Fact]
    public void Ui_Does_Not_Depend_On_Engine_Or_Storage()
    {
        var referenced = Assembly.Load("FileSync.Ui").GetReferencedAssemblies().Select(a => a.Name!).ToArray();

        Assert.DoesNotContain("FileSync.Engine", referenced);
        Assert.DoesNotContain("FileSync.Storage", referenced);
        Assert.DoesNotContain("FileSync.Core", referenced);
    }

    private static string[] GetProjectReferences(string module)
    {
        var csproj = Path.Combine(AppContext.BaseDirectory, "ProjectFiles", module, module + ".csproj");
        Assert.True(File.Exists(csproj), $"未找到项目文件副本: {csproj}");

        return XDocument.Load(csproj)
            .Descendants()
            .Where(e => e.Name.LocalName == "ProjectReference")
            .Select(e => e.Attribute("Include")?.Value)
            .Where(v => !string.IsNullOrEmpty(v))
            .Select(v => Path.GetFileNameWithoutExtension(v!.Replace('\\', '/')))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();
    }
}
