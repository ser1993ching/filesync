using System.Reflection;
using System.Runtime.InteropServices;

namespace FileSync.Tests;

/// <summary>
/// Win32 **A/W 变体绑定**门禁。
///
/// ### 背景：踩过的真实坑
///
/// 自绘窗口的原生标题栏只显示首字母 <c>F</c>（而不是 <c>FileSync — 任务配置</c>），
/// 排查了很久才定位到根因：
///
/// <list type="bullet">
/// <item>窗口是用 <c>CreateWindowExW</c> 建的（Unicode），标题串本身也完全正确
/// （进程内诊断：长度 15，码点 <c>0046,0069,...,4EFB,52A1,914D,7F6E</c>）；</item>
/// <item>但 <c>GetWindowTextW</c> 读回来只有 1 个字符，原始字节是 <c>46-00</c>
/// —— 也就是在 <c>F</c> 后面的 UTF-16 高位零字节处被截断了。</item>
/// </list>
///
/// 根因不是字符串封送，而是 **P/Invoke 绑定到了 ANSI 版本**：
/// <c>[DllImport("user32.dll")] extern IntPtr DefWindowProc(...)</c> 没有写 <c>CharSet</c>，
/// 而 <see cref="DllImportAttribute"/> 的 <see cref="CharSet.Ansi"/> 是默认值 ——
/// CLR 于是去探测 <c>DefWindowProcA</c>，它存在，就绑上了。
/// 于是 Unicode 窗口的默认消息处理走 ANSI 路径，标题被按字节读，
/// 在第一个零字节处截断。
///
/// **「不写 CharSet」≠「不指定编码」** —— 它等于**主动选了 ANSI**。
/// 这是本组用例存在的全部理由。
///
/// 换成 ASCII 标题只显示 <c>Z</c>、显式绑 <c>CreateWindowExW</c> 也只显示 <c>F</c> ——
/// 这些「看起来对」的修法都指向同一个点：<b>出问题的不是创建窗口的那一步</b>。
///
/// ### 为什么这一组要独立成门禁
///
/// 这类 bug 的特征是「窗口建得出来、进程不崩、只是某个字符串读回来少一半」，
/// 纯逻辑测试与布局测试全都测不到；而真机手工看又很容易漏掉
/// （标题少几个字不影响功能）。
///
/// 所以这里用**反射**把规则钉死：
/// <list type="number">
/// <item>凡是有 A/W 双版本的 API，入口点必须**显式写死 W 版本**；</item>
/// <item>而且必须 <c>ExactSpelling = true</c> —— 否则 CLR 还会先试
/// <c>&lt;名字&gt;W</c> 再试 <c>&lt;名字&gt;</c>，多一层不确定性；</item>
/// <item>本组只针对 <c>FileSync.Ui</c>（唯一允许 P/Invoke 的 UI 模块）。</item>
/// </list>
///
/// ### 代价与取舍
///
/// 显式写死 W 入口会牺牲一点点「换个平台自动换变体」的灵活性 ——
/// 但本项目本来就只跑 Windows（见 <c>docs/UI方案-自绘低内存.md</c>），
/// 换来的确定性值得。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class Win32UnicodeInteropTests
{
    /// <summary>UI 程序集（自绘窗口所在）。</summary>
    private static readonly Assembly UiAssembly = Assembly.Load("FileSync.Ui");

    /// <summary>
    /// 有 A/W 双版本、**必须显式绑 W** 的 user32/gdi32 入口基名。
    ///
    /// 列表以「去掉 W/A 后缀后的基名」匹配，所以
    /// <c>DrawTextW</c>（基名 <c>DrawText</c>）与 <c>DefWindowProc</c>（基名 <c>DefWindowProc</c>）
    /// 都会被收进来。
    ///
    /// ★ 只列**确实存在 A/W 双版本**的 API。
    ///   反例：<c>TranslateMessage</c> 就**没有** A/W 双版本 —— user32.dll 只导出无后缀的
    ///   <c>TranslateMessage</c>（实测 <c>GetProcAddress("TranslateMessageW")</c> 与
    ///   <c>GetProcAddress("TranslateMessageA")</c> 都返回 0）。
    ///   把它列进来就会逼着代码去写不存在的入口，运行时抛
    ///   <c>EntryPointNotFoundException</c>（实测踩过：进程以 0xE0434352 退出）。
    /// </summary>
    private static readonly HashSet<string> AwVariants = new(StringComparer.Ordinal)
    {
        // user32
        "CreateWindowEx",
        "RegisterClassEx",
        "GetModuleHandle",
        "DefWindowProc",
        "GetMessage",
        "DispatchMessage",
        "DrawText",
        "MessageBox",
        "LoadIcon",
        "LoadCursor",
        "SendMessage",
        "PostMessage",
        "SetWindowText",
        "GetWindowText",
        "FindWindow",
        "FindWindowEx",
        "GetClassName",
        "CharNext",
        "CharPrev",
        "LoadString",
        // shell32
        "SHBrowseForFolder",
        "SHGetPathFromIDList",
    };

    /// <summary>
    /// gdi32 里也有 A/W 双版本的那些（<c>CreateFont</c>、<c>TextOut</c> 之类）。
    /// 单独列出来是为了让失败信息更直白。
    /// </summary>
    private static readonly HashSet<string> GdiAwVariants = new(StringComparer.Ordinal)
    {
        "CreateFont",
        "TextOut",
        "GetTextExtentPoint32",
        "GetTextMetrics",
        "EnumFontFamilies",
    };

    /// <summary>取 UI 里所有带 <see cref="DllImportAttribute"/> 的方法。</summary>
    private static MethodInfo[] InteropMethods() =>
        UiAssembly.GetTypes()
            .SelectMany(t => t.GetMethods(
                BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttributes(typeof(DllImportAttribute), false).Length > 0)
            .ToArray();

    /// <summary>去掉结尾的 <c>W</c>/<c>A</c> 后缀，得到「基名」。</summary>
    private static string BaseName(string entryPoint)
    {
        if (entryPoint.Length > 1 && (entryPoint[^1] == 'W' || entryPoint[^1] == 'A'))
        {
            return entryPoint[..^1];
        }

        return entryPoint;
    }

    [Fact]
    public void 有AW双版本的API必须显式绑定W版本()
    {
        var violations = new List<string>();

        foreach (var method in InteropMethods())
        {
            var attr = method.GetCustomAttribute<DllImportAttribute>()!;

            // 实际会被调用到的入口点名字。
            var entryPoint = string.IsNullOrEmpty(attr.EntryPoint) ? method.Name : attr.EntryPoint!;

            var baseName = BaseName(entryPoint);

            var isAwVariant = AwVariants.Contains(baseName) || GdiAwVariants.Contains(baseName);

            if (!isAwVariant)
            {
                continue;
            }

            if (!entryPoint.EndsWith("W", StringComparison.Ordinal))
            {
                violations.Add(
                    $"{method.DeclaringType?.Name}.{method.Name}：入口点「{entryPoint}」不是 W 版本"
                    + "（没有 CharSet.Unicode 的默认回退会绑到 A 版本，Unicode 字符串会被按字节截断）。");

                continue;
            }

            if (!attr.ExactSpelling)
            {
                violations.Add(
                    $"{method.DeclaringType?.Name}.{method.Name}：入口点「{entryPoint}」没写 ExactSpelling = true，"
                    + "CLR 还会多探测一轮「<名字>W → <名字>」，绑定结果不确定。");
            }
        }

        Assert.True(
            violations.Count == 0,
            "以下 P/Invoke 必须显式绑定 W 变体（见 WORKLOG §77 的原生标题截断 bug）：\n"
            + string.Join("\n", violations));
    }

    [Fact]
    public void 所有互操作声明都要写死入口名()
    {
        // 不依赖 A/W 判别的那些（如 PostQuitMessage、FillRect）也要求 ExactSpelling = true：
        // 它们的入口名没有变体后缀，写死入口名只是为了让「绑到哪个符号」这件事一眼可见。
        var violations = new List<string>();

        foreach (var method in InteropMethods())
        {
            var attr = method.GetCustomAttribute<DllImportAttribute>()!;

            if (string.IsNullOrEmpty(attr.EntryPoint))
            {
                violations.Add($"{method.DeclaringType?.Name}.{method.Name}：没有写 EntryPoint，靠 CLR 自己探测入口名。");

                continue;
            }

            if (!attr.ExactSpelling)
            {
                violations.Add($"{method.DeclaringType?.Name}.{method.Name}：EntryPoint「{attr.EntryPoint}」没有 ExactSpelling = true。");
            }
        }

        Assert.True(
            violations.Count == 0,
            "所有 P/Invoke 都应写死 EntryPoint + ExactSpelling = true：\n"
            + string.Join("\n", violations));
    }

    [Fact]
    public void DefWindowProc必须绑W版本()
    {
        // 单独钉一条：这是「原生标题只剩首字母」的直接根因，
        // 不值得只靠上面那条通用规则兜着 —— 通用规则改了名字就会失效，这条不会。
        var window = UiAssembly.GetType("FileSync.Ui.Win32Window", throwOnError: true)!;

        var method = window.GetMethod("DefWindowProc", BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);

        var attr = method!.GetCustomAttribute<DllImportAttribute>();

        Assert.NotNull(attr);
        Assert.Equal("DefWindowProcW", attr!.EntryPoint);
        Assert.True(attr.ExactSpelling, "DefWindowProc 必须 ExactSpelling = true，否则会退回探测。");
        Assert.Equal(CharSet.Unicode, attr.CharSet);
    }

    [Fact]
    public void 写死的入口点必须在DLL里真实存在()
    {
        // ★ 这一条专门抓「写了不存在的入口名」。
        //
        //   实测踩过：把 TranslateMessage 改成 "TranslateMessageW"（想当然以为有 W 变体），
        //   编译通过、构建通过，但运行时抛 EntryPointNotFoundException ——
        //   进程以 0xE0434352 退出，窗口一闪就没，而且**没有任何纯逻辑测试能发现它**。
        //
        //   user32.dll 实际只导出无后缀的 TranslateMessage；
        //   GetProcAddress("TranslateMessageW") 与 ("TranslateMessageA") 都返回 0。
        //
        //   所以「有 A/W 双版本」这个前提必须**实测**，不能靠记忆。
        //   这里就用 GetProcAddress 把每个写死的入口点当场验一遍。
        var missing = new List<string>();

        foreach (var method in InteropMethods())
        {
            var attr = method.GetCustomAttribute<DllImportAttribute>()!;

            if (string.IsNullOrEmpty(attr.EntryPoint))
            {
                // 没有写死入口名的由另一条用例管。
                continue;
            }

            var module = LoadModule(attr.Value);

            if (module == IntPtr.Zero)
            {
                missing.Add($"{method.DeclaringType?.Name}.{method.Name}：找不到模块 {attr.Value}。");

                continue;
            }

            if (GetProcAddress(module, attr.EntryPoint!) == IntPtr.Zero)
            {
                missing.Add(
                    $"{method.DeclaringType?.Name}.{method.Name}：{attr.Value} 里没有导出「{attr.EntryPoint}」。"
                    + "注意：不是每个 API 都有 A/W 双版本（TranslateMessage 就只有无后缀的一个）。");
            }
        }

        Assert.True(
            missing.Count == 0,
            "以下写死的入口点在目标 DLL 里不存在（运行时才会抛 EntryPointNotFoundException）：\n"
            + string.Join("\n", missing));
    }

    /// <summary>加载一个 Win32 模块，返回其句柄（拿不到返回 0）。</summary>
    private static IntPtr LoadModule(string name) => name switch
    {
        "user32.dll" => GetModuleHandle("user32.dll"),
        "gdi32.dll" => GetModuleHandle("gdi32.dll"),
        "kernel32.dll" => GetModuleHandle("kernel32.dll"),
        "shell32.dll" => GetModuleHandle("shell32.dll"),
        "ole32.dll" => LoadLibrary("ole32.dll"),
        _ => IntPtr.Zero,
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetModuleHandleW", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "LoadLibraryW", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr LoadLibrary(string fileName);

    [DllImport("kernel32.dll", EntryPoint = "GetProcAddress", ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procedureName);
}
