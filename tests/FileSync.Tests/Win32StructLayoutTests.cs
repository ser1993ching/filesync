using System.Reflection;
using System.Runtime.InteropServices;

namespace FileSync.Tests;

/// <summary>
/// Win32 互操作结构体的**字节级布局门禁**（T4.6 引入）。
///
/// ### 为什么这一组比「起个窗口看看」更关键
///
/// T4.6 抓到的三个致命 P/Invoke 缺陷都是**布局错位**：
/// <list type="bullet">
/// <item><c>PAINTSTRUCT</c> 少 <c>rgbReserved[32]</c>（56 vs 72 字节）→ <c>BeginPaint</c> 越界写栈 → 进程崩；</item>
/// <item><c>MINMAXINFO</c> 多一个字段（48 vs 40 字节）→ <c>StructureToPtr</c> 越界写；</item>
/// <item><c>WNDCLASSEX</c> 缺 <c>hIconSm</c> 又多 <c>cbSize</c>（72 va 80）→ 整个字段错位一格。</item>
/// </list>
///
/// 而**进程级**用例（<see cref="UiWindowStartupTests"/>）抓不牢这一层：
/// 越界写是否踩到 /GS 守卫取决于栈布局 —— 实测把 <c>PaintStruct</c> 退回 56 字节，
/// 进程级用例照样全绿（栈布局不同，越界落进未用空间）。
///
/// 所以这里用**反射读 <c>Marshal.SizeOf</c>** 直接卡字节数：
/// 它不依赖栈运气、不需要桌面、毫秒级，改错一个字段立刻红。
///
/// ### 数值来源
///
/// 全部取自 Windows SDK 头文件（x64）：
/// <code>
/// typedef struct tagPAINTSTRUCT { HDC hdc; BOOL fErase; RECT rcPaint;
///                                 BOOL fRestore; BOOL fIncUpdate; BYTE rgbReserved[32]; } PAINTSTRUCT;
/// typedef struct tagMINMAXINFO { POINT reserved; POINT ptMaxSize; POINT ptMaxPosition;
///                                POINT ptMinTrackSize; POINT ptMaxTrackSize; } MINMAXINFO;
/// typedef struct tagWNDCLASSEXW { UINT cbSize; UINT style; WNDPROC lpfnWndProc; int cbClsExtra;
///                                 int cbWndExtra; HINSTANCE hInstance; HICON hIcon; HCURSOR hCursor;
///                                 HBRUSH hbrBackground; LPCWSTR lpszMenuName; LPCWSTR lpszClassName;
///                                 HICON hIconSm; } WNDCLASSEXW;
/// </code>
/// x64 下指针 8 字节、<c>int</c>/<c>uint</c>/<c>BOOL</c> 4 字节、<c>RECT</c>/<c>POINT</c> 16/8 字节。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class Win32StructLayoutTests
{
    /// <summary>UI 程序集（自绘窗口所在）。</summary>
    private static readonly Assembly UiAssembly = Assembly.Load("FileSync.Ui");

    /// <summary>取 <c>FileSync.Ui.Win32Window</c> 的嵌套私有结构体类型。</summary>
    private static Type Nested(string name)
    {
        var window = UiAssembly.GetType("FileSync.Ui.Win32Window", throwOnError: true)!;
        var nested = window.GetNestedType(name, BindingFlags.NonPublic)
            ?? throw new InvalidOperationException($"在 Win32Window 里找不到嵌套类型 {name}。");

        return nested;
    }

    [Fact]
    public void PAINTSTRUCT必须是72字节()
    {
        // ★ 回归用例（T4.6 发现的**致命** bug）：
        // 旧定义 6 个字段 56 字节，漏了 rgbReserved[32]。
        // BeginPaint 无条件写满 72 字节到调用方栈槽 → 越界写 16 字节 → 0xC0000409 崩溃。
        //
        // 这条断言**不依赖栈布局**：只要少一个字节就红。
        var type = Nested("PaintStruct");
        var size = Marshal.SizeOf(type);

        Assert.True(
            size == 72,
            $"PAINTSTRUCT 必须是 72 字节（x64），实际 {size} 字节。"
            + "少了 rgbReserved[32] 的话 BeginPaint 会越界写栈，进程以 0xC0000409 崩掉。");
    }

    [Fact]
    public void PAINTSTRUCT的字段偏移必须与Win32一致()
    {
        // 光大小对不够：字段顺序错了照样读错值。
        var type = Nested("PaintStruct");

        Assert.Equal(0, Marshal.OffsetOf(type, "DeviceContext").ToInt32());
        Assert.Equal(8, Marshal.OffsetOf(type, "Erase").ToInt32());
        Assert.Equal(12, Marshal.OffsetOf(type, "PaintRect").ToInt32());
        Assert.Equal(28, Marshal.OffsetOf(type, "Restore").ToInt32());
        Assert.Equal(32, Marshal.OffsetOf(type, "IncUpdate").ToInt32());
        Assert.Equal(36, Marshal.OffsetOf(type, "Reserved").ToInt32());
    }

    [Fact]
    public void MINMAXINFO必须是40字节且MinTrackSize在偏移24()
    {
        // ★ 回归用例（T4.6 发现的真 bug）：
        // 旧定义 7 个字段 48 字节，MinTrackX/MinTrackY 落在 32/36 —— 那不是 ptMinTrackSize。
        // 后果：① 最小窗口尺寸从来没生效；② StructureToPtr 往 40 字节缓冲区写 48 字节，越界 8 字节。
        var type = Nested("MinMaxInfo");
        var size = Marshal.SizeOf(type);

        Assert.True(size == 40, $"MINMAXINFO 必须是 40 字节（5 个 POINT），实际 {size} 字节。");

        Assert.Equal(0, Marshal.OffsetOf(type, "Reserved").ToInt32());
        Assert.Equal(8, Marshal.OffsetOf(type, "MaxSize").ToInt32());
        Assert.Equal(16, Marshal.OffsetOf(type, "MaxPosition").ToInt32());
        Assert.Equal(24, Marshal.OffsetOf(type, "MinTrackSize").ToInt32());
        Assert.Equal(32, Marshal.OffsetOf(type, "MaxTrackSize").ToInt32());
    }

    [Fact]
    public void WNDCLASSEX必须是80字节且带IconSmall()
    {
        // ★ 回归用例（T4.6 发现的真 bug）：
        // 旧定义 11 字段 72 字节 —— 带 cbSize 却缺 hIconSm，配 RegisterClassW（要 10 字段无 cbSize 的 WNDCLASS）
        // 用，两边都不对应。Windows 把 cbSize(0x48) 读成 style，CS_HREDRAW|CS_VREDRAW 从未生效。
        var type = Nested("WindowClassEx");
        var size = Marshal.SizeOf(type);

        Assert.True(size == 80, $"WNDCLASSEX 必须是 80 字节（x64），实际 {size} 字节。");

        // 关键偏移（x64 实测，与结构体声明对齐）：
        // cbSize 0 / style 4 / lpfnWndProc 8 / cbClsExtra 16 / cbWndExtra 20 /
        // hInstance 24 / hIcon 32 / hCursor 40 / hbrBackground 48 /
        // lpszMenuName 56 / lpszClassName 64 / hIconSm 72。
        //
        // 错位时的典型症状：Windows 把 cbSize（72 / 0x48）当成 style 读回来。
        Assert.Equal(0, Marshal.OffsetOf(type, "Size").ToInt32());
        Assert.Equal(4, Marshal.OffsetOf(type, "Style").ToInt32());
        Assert.Equal(8, Marshal.OffsetOf(type, "WindowProc").ToInt32());
        Assert.Equal(24, Marshal.OffsetOf(type, "Instance").ToInt32());
        Assert.Equal(32, Marshal.OffsetOf(type, "Icon").ToInt32());
        Assert.Equal(40, Marshal.OffsetOf(type, "Cursor").ToInt32());
        Assert.Equal(48, Marshal.OffsetOf(type, "BackgroundBrush").ToInt32());
        Assert.Equal(64, Marshal.OffsetOf(type, "ClassName").ToInt32());
        Assert.Equal(72, Marshal.OffsetOf(type, "IconSmall").ToInt32());
    }

    [Fact]
    public void 注册窗口类用的是RegisterClassEx而不是RegisterClass()
    {
        // ★ 防回归：结构体改成 WNDCLASSEX 了，但 P/Invoke 还指着 RegisterClass 的话，
        // 依然会按 WNDCLASS（40 字节、无 cbSize）读 —— 白改。
        // 这里直接查 Win32Window 里调的是哪个入口。
        var window = UiAssembly.GetType("FileSync.Ui.Win32Window", throwOnError: true)!;

        var registerEx = window.GetMethod(
            "RegisterClassEx",
            BindingFlags.NonPublic | BindingFlags.Static);
        var registerPlain = window.GetMethod(
            "RegisterClass",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(registerEx);
        Assert.Null(registerPlain);

        // 同时确认它是 DllImport 且带 CharSet.Unicode（⇒ RegisterClassExW）。
        var dllImport = registerEx!.GetCustomAttribute<DllImportAttribute>();
        Assert.NotNull(dllImport);
        Assert.Equal("user32.dll", dllImport!.Value);
        Assert.Equal(CharSet.Unicode, dllImport.CharSet);
    }

    [Fact]
    public void DispatchMessage的返回值不能标成Bool()
    {
        // ★ 回归用例（T4.6 发现的真 bug）：
        // 旧声明是 `extern IntPtr DispatchMessage(...)` 却加了 `[return: MarshalAs(UnmanagedType.Bool)]`
        // —— 非法的托管/非托管组合，第一次调用就抛 MarshalDirectiveException，
        // 进程以 0xE0434352 退出。窗口已建出来但消息循环炸了，表现为「窗口存在但不可见」。
        var window = UiAssembly.GetType("FileSync.Ui.Win32Window", throwOnError: true)!;

        var dispatch = window.GetMethod(
            "DispatchMessage",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(dispatch);
        Assert.Equal(typeof(IntPtr), dispatch!.ReturnType);

        // 返回类型是 IntPtr 时不允许再挂 MarshalAs(Bool)。
        var marshalAs = dispatch.ReturnParameter.GetCustomAttribute<MarshalAsAttribute>();
        Assert.True(
            marshalAs is null,
            "DispatchMessage 返回 LRESULT（IntPtr），不能标 MarshalAs(UnmanagedType.Bool)"
            + "—— 那是非法组合，调用即抛 MarshalDirectiveException。");
    }
}
