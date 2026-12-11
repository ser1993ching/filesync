using System.Runtime.InteropServices;

namespace FileSync.Platform.Windows;

/// <summary>
/// 平台标识与运行环境信息。阶段 0 的 NTFS/SMB 能力探测在此模块展开。
/// </summary>
public static class WindowsPlatform
{
    public static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    public static string PlatformDescription =>
        $"{RuntimeInformation.OSDescription} / {RuntimeInformation.ProcessArchitecture}";

    public static string RuntimeVersion => Environment.Version.ToString();
}
