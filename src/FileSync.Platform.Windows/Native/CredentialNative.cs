using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace FileSync.Platform.Windows.Native;

/// <summary>
/// Windows 凭据管理器（`advapi32!Cred*`）的原生声明。
///
/// 只放 Platform.Windows 层：架构门禁规定只有平台适配层与自绘 UI 允许 P/Invoke。
/// </summary>
internal static class CredentialNative
{
    /// <summary>通用凭据（用户名 + 密钥块，Windows 自行加密存储）。</summary>
    internal const uint CredTypeGeneric = 1;

    /// <summary>随用户配置文件持久化（跨重启仍在）。</summary>
    internal const uint CredPersistLocalMachine = 2;

    /// <summary>`CRED_MAX_CREDENTIAL_BLOB_SIZE`：密钥块上限 5 × 512 字节。</summary>
    internal const int MaxCredentialBlobSize = 2560;

    /// <summary>`ERROR_NOT_FOUND`：目标不存在（读/删时的正常结果，不是故障）。</summary>
    internal const int ErrorNotFound = 1168;

    /// <summary>`ERROR_NO_SUCH_LOGON_SESSION`：没有交互式登录会话（服务账户/CI 常见）。</summary>
    internal const int ErrorNoSuchLogonSession = 1312;

    /// <summary>`ERROR_ACCESS_DENIED`。</summary>
    internal const int ErrorAccessDenied = 5;

    /// <summary>`ERROR_INVALID_PARAMETER`。</summary>
    internal const int ErrorInvalidParameter = 87;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct CredentialW
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", EntryPoint = "CredWriteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredWrite(ref CredentialW credential, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredRead(string target, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", EntryPoint = "CredDeleteW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredDelete(string target, uint type, uint flags);

    /// <summary>
    /// 枚举凭据（<paramref name="target"/> 传 null = 全部）。
    /// 返回的缓冲是一组指向 <see cref="CredentialW"/> 的指针，用完必须 <see cref="CredFree"/>。
    /// </summary>
    [DllImport("advapi32.dll", EntryPoint = "CredEnumerateW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool CredEnumerate(
        string? target,
        uint flags,
        out uint count,
        out IntPtr credentials);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    internal static extern void CredFree(IntPtr buffer);
}
