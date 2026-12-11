using FileSync.Ui;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        using var window = new Win32Window("FileSync");

        var exitCode = window.Run();
        if (exitCode != 0)
        {
            Win32Window.ShowError("FileSync", $"窗口初始化失败，错误码 {exitCode}。");
        }

        return exitCode;
    }
}
