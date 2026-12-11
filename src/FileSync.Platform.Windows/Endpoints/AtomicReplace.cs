using System.Runtime.InteropServices;
using FileSync.Platform.Windows.Native;

namespace FileSync.Platform.Windows.Endpoints;

/// <summary>
/// 原子替换原语（本地 NTFS 专属）。
///
/// 依据实验一（docs/experiments/01-ntfs-capability-probe.md）：
/// `SetFileInformationByHandle(FileRenameInfoEx)` + `REPLACE_IF_EXISTS | POSIX_SEMANTICS`
/// 在目标被打开时仍能完成替换，旧句柄读到完整旧内容、新读者读到完整新内容。
///
/// 依据实验四（docs/experiments/04-smb-endpoint-capability.md）：
/// SMB 端点**不支持**该原语（Win32 错误 87），调用方必须按 `EndpointCapabilities.AtomicReplace`
/// 选择降级协议，不得无条件调用本方法。
/// </summary>
public static class AtomicReplace
{
    /// <summary>
    /// 用 sourcePath 的内容原子覆盖 targetPath。成功后 sourcePath 不再存在。
    /// </summary>
    /// <param name="win32Error">失败时的 Win32 错误码；成功时为 0。</param>
    /// <returns>替换是否成功。</returns>
    public static bool TryReplace(string sourcePath, string targetPath, out int win32Error)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourcePath);
        ArgumentException.ThrowIfNullOrEmpty(targetPath);

        using var handle = WindowsNative.CreateFileW(
            sourcePath,
            WindowsNative.Delete | WindowsNative.FileReadData,
            WindowsNative.FileShareRead | WindowsNative.FileShareWrite | WindowsNative.FileShareDelete,
            IntPtr.Zero,
            WindowsNative.OpenExisting,
            WindowsNative.FileAttributeNormal,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            win32Error = Marshal.GetLastWin32Error();
            return false;
        }

        return WindowsNative.TryRenameEx(
            handle,
            targetPath,
            WindowsNative.FileRenameFlagReplaceIfExists | WindowsNative.FileRenameFlagPosixSemantics,
            out win32Error);
    }
}
