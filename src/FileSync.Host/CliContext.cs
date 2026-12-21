using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Host;

/// <summary>CLI 运行的上下文（输出目标、是否 JSON、全局数据根目录）。</summary>
public sealed class CliContext
{
    public CliContext(TextWriter output, TextWriter error, bool json, string dataRoot)
        : this(output, error, json, dataRoot, TextReader.Null)
    {
    }

    /// <summary>构造 CLI 上下文（带输入流，供 <c>credential set</c> 从标准输入读密钥）。</summary>
    public CliContext(TextWriter output, TextWriter error, bool json, string dataRoot, TextReader input)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);

        Output = output;
        Error = error;
        Json = json;
        DataRoot = Path.GetFullPath(dataRoot);
        Input = input ?? TextReader.Null;
        Store = new TaskStore(DataRoot);
    }

    /// <summary>标准输入（<c>credential set</c> 从这里读密钥；默认是空输入）。</summary>
    public TextReader Input { get; }

    /// <summary>标准输出。</summary>
    public TextWriter Output { get; }

    /// <summary>标准错误。</summary>
    public TextWriter Error { get; }

    /// <summary>是否输出 JSON。</summary>
    public bool Json { get; }

    /// <summary>全局数据根目录（任务清单与各任务状态都落在这里）。</summary>
    public string DataRoot { get; }

    /// <summary>任务清单仓库。</summary>
    public TaskStore Store { get; }

    /// <summary>某个任务的状态目录（任务数据目录）。</summary>
    public string TaskStateRoot(string taskId)
    {
        ArgumentException.ThrowIfNullOrEmpty(taskId);
        return Path.Combine(DataRoot, "tasks", taskId);
    }
}

/// <summary>把配置里的路径变成可用的端点。</summary>
public static class EndpointFactory
{
    /// <summary>
    /// 探测并构造端点。
    ///
    /// 注意：能力探测会**在 root 内创建并删除临时文件**（探测原子替换、文件锁等能力必须写权限才能测），
    /// 所以只在真正要跑任务时才探测；<c>task add</c> 只校验路径，不探测、不写用户目录。
    /// </summary>
    /// <param name="root">该侧的同步根。</param>
    /// <param name="stateRoot">该侧的数据目录。</param>
    /// <param name="credentialTarget">该侧的凭据目标（可选）。</param>
    /// <param name="side">
    /// 这一侧是哪一边（<c>"a"</c> / <c>"b"</c>）。
    ///
    /// ★ 建端点**本身**就可能失败（NAS 掉线时第一步就卡在这里），
    /// 而这个工厂并不天然知道自己在为哪一侧服务 —— 不传就永远只能报
    /// 「端点不可达」，界面也就永远说不清是 A 还是 B 掉了。
    /// </param>
    /// <exception cref="EndpointException">端点不可用（路径不可达、权限不足等）。</exception>
    public static IFileSystemEndpoint Create(
        string root,
        string stateRoot,
        string? credentialTarget = null,
        string? side = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentException.ThrowIfNullOrEmpty(stateRoot);

        try
        {
            return WindowsFileSystemEndpoint.CreateProbed(
                root,
                resolveFileIds: false,
                stateRootPath: stateRoot,
                credentialTarget: credentialTarget);
        }
        catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or DirectoryNotFoundException
                                      or System.Security.SecurityException)
        {
            // 提示必须点明「到底是哪一种不可用」：不可写/权限不足、共享不可达、路径不存在
            // 是三种完全不同的处置方式（等环境恢复 / 检查 NAS / 先建目录）。
            // 原始 Win32 错误码一并带出，那是现场排障的第一手证据。
            throw new EndpointException(
                EndpointErrorKind.EndpointUnavailable,
                EndpointDiagnostics.Describe(root, ex),
                RelativePath.Root,
                innerException: null,
                side: side);
        }
    }
}
