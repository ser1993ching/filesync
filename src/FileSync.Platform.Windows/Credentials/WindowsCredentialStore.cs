using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using FileSync.Platform.Windows.Native;

namespace FileSync.Platform.Windows.Credentials;

/// <summary>凭据操作的结果类别。</summary>
public enum CredentialStoreStatus
{
    /// <summary>成功。</summary>
    Ok,

    /// <summary>目标不存在（读/删的正常结果）。</summary>
    NotFound,

    /// <summary>参数非法（空目标、空密钥、超长密钥）。</summary>
    InvalidArgument,

    /// <summary>
    /// 当前环境不支持凭据管理器（没有交互式登录会话，例如服务账户 / 部分 CI）。
    ///
    /// 单独列出来是为了让调用方能给出「这台机器上没法存凭据，请改用显式凭据参数」这种可行动的诊断，
    /// 而不是一个 Win32 数字。
    /// </summary>
    EnvironmentUnsupported,

    /// <summary>访问被拒绝。</summary>
    AccessDenied,

    /// <summary>其它失败（见 <see cref="CredentialStoreResult.Win32Error"/>）。</summary>
    Failed,
}

/// <summary>凭据操作结果（**永不包含密钥**，可以直接进日志）。</summary>
public sealed record CredentialStoreResult
{
    /// <summary>结果类别。</summary>
    public required CredentialStoreStatus Status { get; init; }

    /// <summary>Win32 错误码（0 = 成功）。</summary>
    public int Win32Error { get; init; }

    /// <summary>可读说明（不含密钥）。</summary>
    public string? Message { get; init; }

    /// <summary>是否成功。</summary>
    public bool Success => Status == CredentialStoreStatus.Ok;

    /// <summary>构造一个成功结果。</summary>
    public static CredentialStoreResult Ok(int win32Error = 0) =>
        new() { Status = CredentialStoreStatus.Ok, Win32Error = win32Error };

    public override string ToString() => $"{Status}({Win32Error}) {Message}".TrimEnd();
}

/// <summary>读到的凭据。</summary>
public sealed record StoredCredential
{
    /// <summary>用户名。</summary>
    public required string UserName { get; init; }

    /// <summary>密钥（**不要写进日志、不要进异常消息**）。</summary>
    public required string Secret { get; init; }

    /// <summary>故意遮蔽密钥：凭据对象常被误打进日志，这里从类型层面止损。</summary>
    public override string ToString() => $"StoredCredential {{ UserName = {UserName}, Secret = *** }}";
}

/// <summary>读取结果。</summary>
public sealed record CredentialReadResult
{
    /// <summary>结果类别。</summary>
    public required CredentialStoreStatus Status { get; init; }

    /// <summary>读到时的凭据；否则为 null。</summary>
    public StoredCredential? Credential { get; init; }

    /// <summary>Win32 错误码。</summary>
    public int Win32Error { get; init; }

    /// <summary>可读说明（不含密钥）。</summary>
    public string? Message { get; init; }

    /// <summary>是否读到。</summary>
    public bool Success => Status == CredentialStoreStatus.Ok;
}

/// <summary>凭据的列表条目（**不含密钥**）。</summary>
public sealed record CredentialSummary
{
    /// <summary>凭据管理器里的目标名（形如 <c>FileSync:\\server\share</c>）。</summary>
    public required string Target { get; init; }

    /// <summary>用户名。</summary>
    public required string UserName { get; init; }
}

/// <summary>
/// 用 Windows 凭据管理器存 NAS/SMB 凭据（T2.2 的「凭据」部分）。
///
/// 为什么不用自己的配置文件加密：规范 §6 要求「凭据走 Windows Credential Manager / DPAPI，
/// **不得落明文配置/日志**」。凭据管理器本身就是 OS 提供的、按用户加密存储的实现：
/// 我们既不决定加密算法，也不持有密钥材料，**磁盘上根本没有明文**（不像 `task.json` 里塞密码）。
///
/// 几条刻意的选择：
/// <list type="bullet">
/// <item><b>目标名按共享归一</b>（`FileSync:\\server\share`）：一个共享一份凭据，
/// 大小写与尾部斜杠不影响命中；目标名里**不含任何密钥材料**，它是可见的；</item>
/// <item><b>密钥块用 UTF-16LE</b>：与 Windows 自己的密码块一致，避免多字节字符被二次编码搞坏；</item>
/// <item><b>上限 2560 字节</b>（`CRED_MAX_CREDENTIAL_BLOB_SIZE`）：超了必须**明确拒绝**，
/// 而不是让系统悄悄截断 —— 截断后的密码会在别处以「认证失败」的形式出现，极难排查；</item>
/// <item><b>不抛异常，返回结果对象</b>：凭据读不到≠程序有 bug，调用方要能按「没配凭据」正常降级；</item>
/// <item><b>结果对象、异常消息、ToString 都不含密钥</b>：这一条有专门的用例守着。</item>
/// </list>
/// </summary>
public sealed class WindowsCredentialStore
{
    /// <summary>目标名前缀（同时是「这条凭据属于 FileSync」的标记，便于用户自己清理）。</summary>
    public const string TargetPrefix = "FileSync:";

    /// <summary>
    /// 把端点路径归一成凭据管理器里的目标名：`\\server\share\任意\子目录` → `FileSync:\\server\share`。
    ///
    /// 为什么要归一：同一个共享可能被写成 `\\NAS\filesync`、`\\nas\filesync\`、
    /// `\\NAS\filesync\项目\A` 三种形式，用户不会关心这些差别，凭据也不该因此「配了却不生效」。
    /// 不是 UNC 路径时原样保留（映射盘/本地路径各自一份）。
    /// </summary>
    public static string TargetForEndpoint(string endpointPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(endpointPath);

        var trimmed = endpointPath.Trim().TrimEnd('\\', '/');

        var normalized = NormalizeUnc(trimmed) ?? trimmed;

        return TargetPrefix + normalized;
    }

    /// <summary>保存（或覆盖）凭据。</summary>
    public CredentialStoreResult Save(string target, string userName, string secret)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return Invalid("目标名不能为空。");
        }

        if (string.IsNullOrEmpty(userName))
        {
            return Invalid("用户名不能为空。");
        }

        if (string.IsNullOrEmpty(secret))
        {
            return Invalid("密钥不能为空（空密钥会变成「无密码」语义，静默通过认证失败更难排查）。");
        }

        var blob = Encoding.Unicode.GetBytes(secret);

        if (blob.Length > CredentialNative.MaxCredentialBlobSize)
        {
            return Invalid(
                $"密钥过长：{blob.Length} 字节，Windows 凭据管理器上限 {CredentialNative.MaxCredentialBlobSize} 字节。"
                + "拒绝写入而不是截断——截断后的密码只会在认证时以「失败」出现。");
        }

        var targetPtr = IntPtr.Zero;
        var userNamePtr = IntPtr.Zero;
        var blobPtr = IntPtr.Zero;

        try
        {
            targetPtr = Marshal.StringToCoTaskMemUni(target);
            userNamePtr = Marshal.StringToCoTaskMemUni(userName);
            blobPtr = Marshal.AllocCoTaskMem(blob.Length);
            Marshal.Copy(blob, 0, blobPtr, blob.Length);

            var credential = new CredentialNative.CredentialW
            {
                Type = CredentialNative.CredTypeGeneric,
                TargetName = targetPtr,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CredentialNative.CredPersistLocalMachine,
                UserName = userNamePtr,
            };

            return CredentialNative.CredWrite(ref credential, 0)
                ? CredentialStoreResult.Ok()
                : FromLastError("写入凭据失败");
        }
        finally
        {
            Array.Clear(blob);
            FreeCoTaskMem(blobPtr);
            FreeCoTaskMem(targetPtr);
            FreeCoTaskMem(userNamePtr);
        }
    }

    /// <summary>读取凭据；不存在返回 <see cref="CredentialStoreStatus.NotFound"/>（不是异常）。</summary>
    public CredentialReadResult TryRead(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return new CredentialReadResult
            {
                Status = CredentialStoreStatus.InvalidArgument,
                Message = "目标名不能为空。",
            };
        }

        if (!CredentialNative.CredRead(target, CredentialNative.CredTypeGeneric, 0, out var handle))
        {
            var error = Marshal.GetLastWin32Error();
            var status = Classify(error);

            return new CredentialReadResult
            {
                Status = status,
                Win32Error = error,
                Message = Describe(status, error, "读取凭据失败"),
            };
        }

        try
        {
            var credential = Marshal.PtrToStructure<CredentialNative.CredentialW>(handle);

            var userName = credential.UserName == IntPtr.Zero
                ? string.Empty
                : Marshal.PtrToStringUni(credential.UserName) ?? string.Empty;

            var secret = credential.CredentialBlobSize == 0 || credential.CredentialBlob == IntPtr.Zero
                ? string.Empty
                : Marshal.PtrToStringUni(credential.CredentialBlob, (int)credential.CredentialBlobSize / 2) ?? string.Empty;

            return new CredentialReadResult
            {
                Status = CredentialStoreStatus.Ok,
                Credential = new StoredCredential { UserName = userName, Secret = secret },
            };
        }
        finally
        {
            CredentialNative.CredFree(handle);
        }
    }

    /// <summary>删除凭据；不存在也算成功（幂等）。</summary>
    public CredentialStoreResult Delete(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return Invalid("目标名不能为空。");
        }

        if (CredentialNative.CredDelete(target, CredentialNative.CredTypeGeneric, 0))
        {
            return CredentialStoreResult.Ok();
        }

        var error = Marshal.GetLastWin32Error();

        return error == CredentialNative.ErrorNotFound
            ? CredentialStoreResult.Ok(error)
            : FromLastError("删除凭据失败");
    }

    // ---------------------------------------------------------------- 内部

    private static string? NormalizeUnc(string path)
    {
        if (!path.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = path[2..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);

        return parts.Length >= 2
            ? $@"\\{parts[0]}\{parts[1]}".ToLowerInvariant()
            : null;
    }

    private static CredentialStoreResult Invalid(string message) => new()
    {
        Status = CredentialStoreStatus.InvalidArgument,
        Message = message,
    };

    private static CredentialStoreResult FromLastError(string context)
    {
        var error = Marshal.GetLastWin32Error();
        var status = Classify(error);

        return new CredentialStoreResult
        {
            Status = status,
            Win32Error = error,
            Message = Describe(status, error, context),
        };
    }

    /// <summary>
    /// 列出本工具自己的凭据（只列 <see cref="TargetPrefix"/> 开头的目标）。
    ///
    /// **只返回目标名与用户名，绝不返回密钥**：列表是要给人看的、也常被粘进工单。
    /// </summary>
    public IReadOnlyList<CredentialSummary> List()
    {
        var summaries = new List<CredentialSummary>();

        if (!CredentialNative.CredEnumerate(null, 0, out var count, out var buffer))
        {
            return summaries;
        }

        try
        {
            for (var i = 0; i < count; i++)
            {
                var pointer = Marshal.ReadIntPtr(buffer, i * IntPtr.Size);
                if (pointer == IntPtr.Zero)
                {
                    continue;
                }

                var credential = Marshal.PtrToStructure<CredentialNative.CredentialW>(pointer);
                var target = Marshal.PtrToStringUni(credential.TargetName);

                if (target is null || !target.StartsWith(TargetPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                summaries.Add(new CredentialSummary
                {
                    Target = target,
                    UserName = Marshal.PtrToStringUni(credential.UserName) ?? string.Empty,
                });
            }
        }
        finally
        {
            CredentialNative.CredFree(buffer);
        }

        summaries.Sort((left, right) => string.Compare(left.Target, right.Target, StringComparison.OrdinalIgnoreCase));

        return summaries;
    }

    private static CredentialStoreStatus Classify(int error) => error switch
    {
        0 => CredentialStoreStatus.Ok,
        CredentialNative.ErrorNotFound => CredentialStoreStatus.NotFound,
        CredentialNative.ErrorNoSuchLogonSession => CredentialStoreStatus.EnvironmentUnsupported,
        CredentialNative.ErrorAccessDenied => CredentialStoreStatus.AccessDenied,
        CredentialNative.ErrorInvalidParameter => CredentialStoreStatus.InvalidArgument,
        _ => CredentialStoreStatus.Failed,
    };

    private static string Describe(CredentialStoreStatus status, int error, string context) => status switch
    {
        CredentialStoreStatus.NotFound => "凭据不存在（这台机器上没有为它配置过）。",
        CredentialStoreStatus.EnvironmentUnsupported =>
            "当前环境无法使用 Windows 凭据管理器（没有交互式登录会话，例如服务账户或部分 CI 环境）。",
        CredentialStoreStatus.AccessDenied => "访问 Windows 凭据管理器被拒绝。",
        CredentialStoreStatus.InvalidArgument => "参数不被凭据管理器接受。",
        _ => $"{context}（Win32 错误 {error}）。",
    };

    private static void FreeCoTaskMem(IntPtr pointer)
    {
        if (pointer != IntPtr.Zero)
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }
}
