using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FileSync.Platform.Windows.Native;

/// <summary>
/// 平台层原生调用。仅 FileSync.Platform.Windows 与 FileSync.Ui 允许使用 P/Invoke。
/// </summary>
internal static class WindowsNative
{
    internal const uint CreateNew = 1;
    internal const uint OpenExisting = 3;
    internal const uint FileAttributeNormal = 0x80;
    internal const uint FileFlagBackupSemantics = 0x02000000;
    internal const uint FileFlagOverlapped = 0x40000000;
    internal const uint FileListDirectory = 0x0001;
    internal const uint FileShareRead = 0x00000001;
    internal const uint FileShareWrite = 0x00000002;
    internal const uint FileShareDelete = 0x00000004;
    internal const uint FileReadAttributes = 0x0080;
    internal const uint FileReadData = 0x00000001;
    internal const uint Delete = 0x00010000;

    internal const int FileRenameInfoEx = 22;
    internal const uint FileRenameFlagReplaceIfExists = 0x00000001;
    internal const uint FileRenameFlagPosixSemantics = 0x00000002;

    internal const uint FsctlReadUsnJournal = 0x000900BB;

    internal const int ErrorSuccess = 0;
    internal const int ErrorNotSupported = 50;
    internal const int ErrorInvalidParameter = 87;
    internal const int ErrorAccessDenied = 5;
    internal const int ErrorSharingViolation = 32;
    internal const int ErrorFileExists = 80;

    /// <summary>ERROR_NOTIFY_ENUM_DIR：通知缓冲区溢出（丢了一批通知，必须触发对账）。</summary>
    internal const int ErrorNotifyEnumDir = 234;

    /// <summary>ERROR_IO_INCOMPLETE：重叠 I/O 尚未完成。</summary>
    internal const int ErrorIoIncomplete = 996;

    /// <summary>ERROR_OPERATION_ABORTED：重叠 I/O 被取消（停止监视时）。</summary>
    internal const int ErrorOperationAborted = 995;

    // ---- 变化通知的过滤位（ReadDirectoryChangesW 的 dwNotifyFilter）----
    internal const uint FileNotifyChangeFileName = 0x00000001;
    internal const uint FileNotifyChangeDirName = 0x00000002;
    internal const uint FileNotifyChangeSize = 0x00000008;
    internal const uint FileNotifyChangeLastWrite = 0x00000010;
    internal const uint FileNotifyChangeCreation = 0x00000040;

    [StructLayout(LayoutKind.Sequential)]
    internal struct FileTime
    {
        public uint Low;
        public uint High;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public FileTime CreationTime;
        public FileTime LastAccessTime;
        public FileTime LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    /// <summary>
    /// Win32 <c>OVERLAPPED</c> 结构。
    ///
    /// 布局必须与原生一致，否则 <c>hEvent</c> 会落在错误偏移，
    /// 表现为「调用成功但永远等不到通知」（WORKLOG §58 实测踩过）。
    /// 注意中间那个是**联合体**（DWORD Offset + DWORD OffsetHigh，共 8 字节），
    /// 不是三个独立成员。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct Overlapped
    {
        public IntPtr Internal;
        public IntPtr InternalHigh;
        public uint Offset;
        public uint OffsetHigh;
        public IntPtr Event;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct UsnJournalDataV2
    {
        public ulong UsnJournalId;
        public ulong FirstUsn;
        public ulong NextUsn;
        public ulong LowestValidUsn;
        public ulong MaxUsn;
        public ulong MaximumSize;
        public ulong AllocationDelta;
        public ushort MinRecordVersion;
        public ushort MaxRecordVersion;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetFileInformationByHandle(
        SafeFileHandle file,
        out ByHandleFileInformation information);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetVolumeInformationW(
        string rootPathName,
        StringBuilder volumeNameBuffer,
        uint volumeNameSize,
        out uint volumeSerialNumber,
        out uint maximumComponentLength,
        out uint fileSystemFlags,
        StringBuilder fileSystemNameBuffer,
        uint fileSystemNameSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool FlushFileBuffers(SafeFileHandle file);

    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool DeviceIoControl(
        SafeFileHandle device,
        uint controlCode,
        IntPtr inBuffer,
        uint inBufferSize,
        IntPtr outBuffer,
        uint outBufferSize,
        out uint bytesReturned,
        IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool ReadDirectoryChangesW(
        SafeFileHandle directory,
        IntPtr buffer,
        int bufferLength,
        [MarshalAs(UnmanagedType.Bool)] bool includeSubdirectories,
        uint notifyFilter,
        out uint bytesReturned,
        ref Overlapped overlapped,
        IntPtr completionRoutine);

    /// <summary>取重叠 I/O 的结果。<paramref name="wait"/> 为 true 时阻塞等待完成。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool GetOverlappedResult(
        SafeFileHandle file,
        ref Overlapped overlapped,
        out uint bytesTransferred,
        [MarshalAs(UnmanagedType.Bool)] bool wait);

    /// <summary>取消句柄上挂起的 I/O（停止监视时用来唤醒等待中的线程）。</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CancelIoEx(SafeFileHandle file, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool SetFileInformationByHandle(
        SafeFileHandle file,
        int informationClass,
        IntPtr information,
        uint bufferSize);

    /// <summary>
    /// 通过 SetFileInformationByHandle(FileRenameInfoEx) 执行重命名/替换。
    /// 这是把临时文件转正为正式文件时唯一能拿到原子替换语义的路径：
    /// MoveFileEx 的 MOVEFILE_REPLACE_EXISTING 在目标被打开时会失败。
    /// </summary>
    internal static bool TryRenameEx(SafeFileHandle handle, string targetPath, uint flags, out int error)
    {
        const int headerSize = 20;
        var nameBytes = Encoding.Unicode.GetBytes(targetPath);
        var total = headerSize + nameBytes.Length;
        var buffer = Marshal.AllocHGlobal(total + 4);

        try
        {
            for (var offset = 0; offset < total + 4; offset += 4)
            {
                Marshal.WriteInt32(buffer, offset, 0);
            }

            Marshal.WriteInt32(buffer, 0, unchecked((int)flags));
            Marshal.WriteIntPtr(buffer, 8, IntPtr.Zero);
            Marshal.WriteInt32(buffer, 16, nameBytes.Length);
            Marshal.Copy(nameBytes, 0, buffer + headerSize, nameBytes.Length);

            if (SetFileInformationByHandle(handle, FileRenameInfoEx, buffer, (uint)total))
            {
                error = 0;
                return true;
            }

            error = Marshal.GetLastWin32Error();
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
