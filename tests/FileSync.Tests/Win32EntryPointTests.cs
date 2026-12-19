using System.Reflection;
using System.Runtime.InteropServices;

namespace FileSync.Tests;

/// <summary>
/// <c>[DllImport]</c> 的**库名 + 出口名**必须真能在系统 DLL 里解析到。
///
/// ### 为什么要有这一组
///
/// 托盘图标曾经「看不见」（WORKLOG §99），根因有两个、都在 P/Invoke 声明上：
/// <list type="bullet">
/// <item><c>ExtractIconExW</c> 写在 <c>user32.dll</c>，实际导出在 <c>shell32.dll</c>
/// → 运行时 <c>EntryPointNotFoundException</c>，被 <c>LoadTrayIcon</c> 的兜底
/// <c>catch</c> 吞掉、静默走「取不到图标」路径；</item>
/// <item>兜底的 <c>LoadIconW(NULL, "32512")</c> 把 <c>MAKEINTRESOURCE</c> 写成了字符串
/// → 查不到资源返回 NULL。</item>
/// </list>
/// 两处都**不报错、不崩溃**，只表现为「托盘里空了一格」—— 纯靠跑一遍测不出来，
/// 所以这里直接反射每个 DllImport 声明，调 <c>NativeLibrary.TryGetExport</c> 把
/// 「库名写错 / 出口名写错」变成秒级红灯。
///
/// 不需要桌面会话（只是 LoadLibrary + GetProcAddress），可以在测试里安心跑。
/// </summary>
public sealed class Win32EntryPointTests
{
    [Theory]
    [InlineData("FileSync.Platform.Windows")]
    [InlineData("FileSync.Ui")]
    public void 每个DllImport都能在对应系统库里解析到出口(string assemblyName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var assembly = Assembly.Load(assemblyName);
        var missing = new List<string>();

        foreach (var type in assembly.GetTypes())
        {
            var methods = type.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static
                | BindingFlags.Instance | BindingFlags.DeclaredOnly);

            foreach (var method in methods)
            {
                var attribute = method.GetCustomAttribute<DllImportAttribute>();
                if (attribute is null)
                {
                    continue;
                }

                if (!NativeLibrary.TryLoad(attribute.Value, out var library))
                {
                    missing.Add($"{type.FullName}.{method.Name} → 库加载失败：{attribute.Value}");
                    continue;
                }

                try
                {
                    // ExactSpelling=false 时 CLR 会按 CharSet 拼后缀再试原名；两者任一存在即可。
                    var resolved = false;
                    foreach (var candidate in Candidates(method, attribute))
                    {
                        if (NativeLibrary.TryGetExport(library, candidate, out _))
                        {
                            resolved = true;
                            break;
                        }
                    }

                    if (!resolved)
                    {
                        var declared = string.IsNullOrEmpty(attribute.EntryPoint) ? method.Name : attribute.EntryPoint;
                        missing.Add($"{type.FullName}.{method.Name} → {attribute.Value}!{declared}");
                    }
                }
                finally
                {
                    NativeLibrary.Free(library);
                }
            }
        }

        Assert.True(
            missing.Count == 0,
            "以下 P/Invoke 在系统库里找不到出口（库名或出口名写错）：\n  " + string.Join("\n  ", missing));
    }

    private static IEnumerable<string> Candidates(MethodInfo method, DllImportAttribute attribute)
    {
        var entry = string.IsNullOrEmpty(attribute.EntryPoint) ? method.Name : attribute.EntryPoint;

        if (attribute.ExactSpelling)
        {
            yield return entry;
            yield break;
        }

        var suffix = attribute.CharSet == CharSet.Unicode ? "W" : "A";
        yield return entry + suffix;
        yield return entry;
    }
}
