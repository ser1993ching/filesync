using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Platform.Windows.Credentials;
using FileSync.Platform.Windows.Native;

namespace FileSync.Platform.Windows.Endpoints;

/// <summary>
/// Windows 文件系统端点实现。本地 NTFS 与 UNC/SMB 共用一套代码，行为差异由能力档案决定。
///
/// 依据阶段 0 实验的结论（docs/experiments/）：
/// - 实验一、四：原子替换用 `FileRenameInfoEx`；SMB 不支持该原语，必须走降级协议；
/// - 实验四：降级协议 = 旧版本移入回收区 → 新文件移入正式路径；
/// - 实验五：端点不可达（Win32 53/59）不得映射成"文件不存在"；
/// - 实验六：读写一律以 `FileShare.ReadWrite | FileShare.Delete` 打开，避免互相阻塞；
/// - 实验八：恢复与提交都必须先保住旧版本，再提交新版本。
///
/// 提交顺序本身由 <see cref="CommitProtocol"/> 实现，端点只提供原语；
/// 本地 NTFS 的结论不得外推到 NAS，能力分支一律读 <see cref="EndpointDescriptor.Capabilities"/>。
/// </summary>
public sealed class WindowsFileSystemEndpoint : IFileSystemEndpoint
{
    private readonly string _root;
    private readonly bool _resolveFileIds;
    private readonly bool _fileIdentityTrusted;

    public WindowsFileSystemEndpoint(EndpointDescriptor descriptor, bool resolveFileIds = false)
    {
        ArgumentNullException.ThrowIfNull(descriptor);

        Descriptor = descriptor;
        _root = descriptor.CanonicalRootPath;

        // 文件身份（重命名检测）要不要信，分两道门：
        //   1) 调用方要求取（resolveFileIds）—— 取身份是一次额外的句柄打开，不能默认打开；
        //   2) **端点自己探测过**：能力档案声明了「端点生命周期内 ID 稳定」。
        //
        // 第二道门是这条链路的关键：文件 ID 稳定是 NTFS 的性质，SMB 服务端各不相同
        // （fnOS 实测不可用）。没探测到就退化成「删除 + 新建」，绝不错配重命名。
        _resolveFileIds = resolveFileIds
            && descriptor.Capabilities.HasFlag(EndpointCapabilities.StableFileId);

        // 第二道门的要求是「端点生命周期内稳定」（IsStable），不要求「重启后仍有效」。
        // 重命名识别只在**同一进程的多轮之间**比对（本轮索引 vs 上一轮索引），
        // 进程重启后旧索引里的身份能不能对上并不在它的假设里，所以刻意不拿
        // PersistentFileId 当门槛 —— 语义上宁可不配对。
        _fileIdentityTrusted = _resolveFileIds
            && descriptor.FileIdentity.IsStable;
    }

    public EndpointDescriptor Descriptor { get; }

    /// <summary>
    /// 探测能力并构造端点。能力档案来自真实探测，未探测的能力按保守（不保证原子）处理。
    /// </summary>
    /// <summary>
    /// 探测并构造端点。
    ///
    /// <paramref name="stateRootPath"/>：任务数据目录（回收区位于其下）。
    /// 传入时会做 F15 校验：数据目录不得落在同步 root 内（或反之），否则拒绝运行。
    /// </summary>
    public static WindowsFileSystemEndpoint CreateProbed(
        string rootPath,
        bool resolveFileIds = false,
        string? stateRootPath = null,
        string? credentialTarget = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(rootPath);

        // 凭据：**先**建立 SMB 会话，再探测。
        // 顺序反了的话，探测用的就是当前登录用户的身份 —— 于是「配了凭据却不生效」，
        // 而且报出来的错是「拒绝访问」，完全指不到真因。
        if (!string.IsNullOrEmpty(credentialTarget))
        {
            ConnectWithCredential(rootPath, credentialTarget);
        }

        var probe = new EndpointCapabilityProbe(rootPath);
        var report = probe.Probe();
        var descriptor = BuildDescriptor(report);

        if (!string.IsNullOrEmpty(stateRootPath))
        {
            // F15（拆分后）：端点级状态目录**允许**落在 root 内的保留目录
            // （默认就是 <root>\.filesync-trash —— 同卷，回收走原子改名），
            // 但落在 root 内的其它位置（用户数据区）仍然拒绝。
            StateRootGuard.EnsureEndpointStateRootAllowed(stateRootPath, report.ProbeRoot);
            descriptor = descriptor with { StateRootPath = Path.GetFullPath(stateRootPath) };
        }

        return new WindowsFileSystemEndpoint(descriptor, resolveFileIds);
    }

    /// <summary>
    /// 用凭据管理器里的凭据为远端共享建立 SMB 会话。
    ///
    /// 失败一律抛 <see cref="EndpointException"/>（端点不可用）：
    /// 「凭据不存在 / 凭据不对 / 已有会话」都是**环境问题**，不是配置写错，
    /// 所以走退出码 6（等环境恢复后重试）而不是 3。
    /// </summary>
    private static void ConnectWithCredential(string rootPath, string credentialTarget)
    {
        if (!WindowsPathIdentity.IsRemote(rootPath))
        {
            throw new EndpointException(
                EndpointErrorKind.AccessDenied,
                $"端点不可用：{rootPath}（凭据只对远端共享有意义；本地卷没有 SMB 会话可建立）",
                RelativePath.Root);
        }

        if (!WindowsPathIdentity.TryGetShareRoot(rootPath, out var shareRoot, SystemNetworkDriveResolver.Instance))
        {
            throw new EndpointException(
                EndpointErrorKind.AccessDenied,
                $"端点不可用：{rootPath}（无法推出共享根，凭据无处可用）",
                RelativePath.Root);
        }

        var read = new WindowsCredentialStore().TryRead(credentialTarget);

        if (!read.Success || read.Credential is null)
        {
            throw new EndpointException(
                EndpointErrorKind.EndpointUnavailable,
                $"端点不可用：{rootPath}（没有找到凭据「{credentialTarget}」"
                + $"（{read.Message ?? "凭据管理器里没有这条记录"}）"
                + $"—— 请先执行 filesync credential set --endpoint {shareRoot} --user <用户名>）",
                RelativePath.Root);
        }

        var connect = SmbCredentialConnector.Connect(shareRoot, read.Credential);

        if (!connect.Connected)
        {
            throw new EndpointException(
                EndpointErrorKind.AccessDenied,
                $"端点不可用：{rootPath}（{connect.Message}）",
                RelativePath.Root);
        }
    }

    /// <summary>把能力探测报告转成端点能力档案。</summary>
    public static EndpointDescriptor BuildDescriptor(EndpointCapabilityReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        var isRemote = report.Kind == EndpointKind.SmbUnc;
        var capabilities = report.Capabilities;
        var fileLocking = report.Find("文件锁 / 独占共享")?.Support == CapabilitySupport.Supported;
        var supportsAds = report.Find("备用数据流（ADS）")?.Support == CapabilitySupport.Supported;

        return new EndpointDescriptor
        {
            EndpointId = $"{report.Kind}:{report.VolumeName}",
            Kind = report.Kind,
            OriginalRootPath = report.ProbeRoot,
            CanonicalRootPath = report.ProbeRoot,
            FileSystemType = report.FileSystemType,
            ServerIdentity = isRemote ? report.VolumeName.Split('\\')[0] : report.VolumeRoot,
            RootIdentity = isRemote ? report.VolumeName : $"0x{report.VolumeSerialNumber:X8}",
            Comparison = PathComparisonRules.WindowsNtfs with
            {
                SupportsAlternateDataStreams = supportsAds,
            },
            Timestamps = new TimestampSemantics(TimestampPrecision.Nanosecond, true, false),
            FileIdentity = new FileIdentitySemantics(
                IsStable: capabilities.HasFlag(EndpointCapabilities.StableFileId),
                Scope: isRemote ? "共享" : "卷",
                SurvivesRestart: capabilities.HasFlag(EndpointCapabilities.PersistentFileId)),
            Durability = new DurabilitySemantics(
                AtomicCreate: capabilities.HasFlag(EndpointCapabilities.AtomicCreate),
                SameDirectoryRename: capabilities.HasFlag(EndpointCapabilities.SameDirectoryRename),
                AtomicReplace: capabilities.HasFlag(EndpointCapabilities.AtomicReplace),
                DurableFlush: capabilities.HasFlag(EndpointCapabilities.DurableFlush),
                FileLocking: fileLocking),
            Capabilities = capabilities,
            AvailableBytes = null,
            CapabilityVersion = 1,
            ProbedAt = report.ProbedAtUtc,
        };
    }

    // ---------------------------------------------------------------- 路径

    /// <summary>把端点内相对路径解析为系统绝对路径。</summary>
    private string Resolve(RelativePath path)
    {
        if (path.IsRoot)
        {
            return _root;
        }

        return Path.Combine(_root, path.Value.Replace(RelativePath.Separator, Path.DirectorySeparatorChar));
    }

    /// <summary>原生调用需要扩展长度前缀；托管 API 不需要。</summary>
    private static string ToExtendedPath(string path)
    {
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal))
        {
            return path;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
    }

    // ---------------------------------------------------------------- 探测

    public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        EndpointCapabilityReport report;

        try
        {
            report = new EndpointCapabilityProbe(Descriptor.CanonicalRootPath).Probe();
        }
        catch (Exception ex) when (ex is IOException
                                      or UnauthorizedAccessException
                                      or System.Security.SecurityException)
        {
            // **根**探测失败 = 这一侧整体不可用，不是「某个子路径读不到」。
            //
            // 必须归成 EndpointUnavailable（而不是 NotFound / TransientIo）：
            // 端点不可用期间，依赖「远端缺失」的删除判定必须暂停 ——
            // 否则「读不到的根」会被当成「空的根」，本地文件就被当成「用户在 NAS 上删了」（伪删除）。
            //
            // 真机实测（docs/experiments/16-smb-outage-calibration-断联标定.md）：
            // 这台 NAS 上「远端目录被移走」报 **Win32 3**（ERROR_PATH_NOT_FOUND），
            // 而托管异常的分类把 DirectoryNotFoundException 归成 NotFound ——
            // NotFound 是**路径局部**的（“跳过这个子树继续扫”），
            // 于是补偿窗口不会打开、监控也不会把它记成「NAS 掉线」。
            // 同一个探针在 CLI 构造端点时已经被归成 EndpointUnavailable（退出码 6），
            // 这里必须与它一致：不然「构造时能用、跑起来就不算不可用」会很怪。
            throw new EndpointException(
                EndpointErrorKind.EndpointUnavailable,
                EndpointDiagnostics.Describe(Descriptor.CanonicalRootPath, ex),
                RelativePath.Root,
                ex);
        }

        return ValueTask.FromResult(new EndpointProbeResult
        {
            IsReachable = true,
            Descriptor = BuildDescriptor(report),
            Warnings = report.Unproven,
            UnsupportedOperations = report.Findings
                .Where(f => f.Support == CapabilitySupport.Unsupported)
                .Select(f => f.Name)
                .ToArray(),
            ProbedAtUtc = report.ProbedAtUtc,
            CapabilityVersion = 1,
        });
    }

    // ---------------------------------------------------------------- 枚举

    /// <summary>
    /// 流式枚举直接子项。任何时刻只持有当前目录的条目，不累积整棵树。
    ///
    /// 临时文件也会被枚举出来：端点是文件系统的忠实视图，
    /// "哪些是用户文件"由扫描器用 TemporaryFileNaming 判断。
    /// </summary>
    public async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
        RelativePath directory,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var absolute = Resolve(directory);

        // 目录枚举本身是同步 I/O，这里用同步枚举器流式产出，不把整目录物化成列表。
        var files = EnumerateSafely(() => Directory.EnumerateFiles(absolute), directory);
        var directories = EnumerateSafely(() => Directory.EnumerateDirectories(absolute), directory);

        // 枚举是**惰性**的：目录读不出来这个错误在**第一次 MoveNext 时**才抛，
        // 不在工厂调用里。所以 try/catch 必须包住**取下一个条目**，而不是包住 EnumerateSafely。
        //
        // 不包住的后果（真机实测，docs/experiments/16-smb-outage-calibration-断联标定.md）：
        // 远端目录被移走时，异常以裸 IOException 形态冒出扫描器 ——
        // 而扫描器「根目录的失败要当端点级错误抛出」的约定就落空了：
        // 引擎拿不到结构化分类，于是不写补偿标记、监控也不把它记成「NAS 掉线」。
        //
        // 注意：C# 不允许在带 catch 的 try 里 yield return，所以 try 只包住 MoveNext。
        using (var fileEnumerator = files.GetEnumerator())
        {
            while (true)
            {
                bool moved;
                try
                {
                    moved = fileEnumerator.MoveNext();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw Translate(ex, directory);
                }

                if (!moved)
                {
                    break;
                }

                ct.ThrowIfCancellationRequested();

                var entry = await DescribeAsync(fileEnumerator.Current, directory, ct).ConfigureAwait(false);
                if (entry is not null)
                {
                    yield return entry;
                }
            }
        }

        using (var directoryEnumerator = directories.GetEnumerator())
        {
            while (true)
            {
                bool moved;
                try
                {
                    moved = directoryEnumerator.MoveNext();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw Translate(ex, directory);
                }

                if (!moved)
                {
                    break;
                }

                ct.ThrowIfCancellationRequested();

                var entry = await DescribeAsync(directoryEnumerator.Current, directory, ct).ConfigureAwait(false);
                if (entry is not null)
                {
                    yield return entry;
                }
            }
        }
    }

    /// <summary>
    /// 建立目录枚举器。打开枚举器时的错误（目录不存在、被拒绝）立刻转成端点错误；
    /// 枚举过程中出现的错误在取下一项时抛出，同样由调用方看到。
    /// </summary>
    private static IEnumerable<string> EnumerateSafely(Func<IEnumerable<string>> factory, RelativePath directory)
    {
        try
        {
            return factory();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, directory);
        }
    }

    /// <summary>
    /// 取一个条目的元数据。文件在枚举后消失属于正常竞态，返回 null 而不是报错。
    ///
    /// <paramref name="parent"/>：正在枚举的目录，用它拼条目的相对路径。
    /// </summary>
    private async Task<DirectoryEntry?> DescribeAsync(string absolute, RelativePath parent, CancellationToken ct)
    {
        FileAttributes attributes;
        long length = 0;
        DateTime lastWriteTimeUtc;

        try
        {
            // Opt C-lite（WORKLOG §161）：一次元数据查询拿全。FileInfo 首次访问属性时只发一次
            // GetFileAttributesEx，Attributes / Length / LastWriteTimeUtc 是同一次调用的同一份快照；
            // 旧实现是 GetAttributes + new FileInfo().Length + GetLastWriteTimeUtc 三次系统调用，
            // 且长度与修改时间取自两个不同时刻。枚举段每条目的单价拆解见 §151.3。
            var file = new FileInfo(absolute);
            if (file.Exists)
            {
                attributes = file.Attributes;
                length = file.Length;
                lastWriteTimeUtc = file.LastWriteTimeUtc;
            }
            else
            {
                // FileInfo.Exists 会把「权限不足」也吞成 false —— 必须用会抛的调用复核一次，
                // 区分「文件消失了」（正常竞态，跳过）与「读不了」（端点错误，如实上报）。
                // 复核成功说明条目还活着且 FileInfo.Exists=false 唯一的解释是它是个目录
                //（FileInfo.Exists 对目录恒为 false）：再取一次目录的修改时间。
                attributes = File.GetAttributes(absolute);
                lastWriteTimeUtc = new DirectoryInfo(absolute).LastWriteTimeUtc;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, null);
        }

        var isDirectory = (attributes & FileAttributes.Directory) != 0;
        var relative = CombineRelative(parent, absolute);
        var fileId = _resolveFileIds && !isDirectory
            ? TryGetFileId(absolute)
            : null;

        await Task.CompletedTask;
        ct.ThrowIfCancellationRequested();

        return new DirectoryEntry
        {
            Path = relative,
            Kind = isDirectory ? EntryKind.Directory : EntryKind.File,
            Length = length,
            LastWriteTimeUtc = new DateTimeOffset(lastWriteTimeUtc, TimeSpan.Zero),
            Attributes = attributes,
            FileId = fileId,
        };
    }

    /// <summary>
    /// 拼出条目的相对路径：父相对路径 + 条目名。
    ///
    /// 旧实现是「绝对路径 → 去掉根 → Trim → 反斜杠换斜杠 → 解析」，
    /// 每条目要额外分配三四个中间字符串（实测 761 B/条目，是枚举阶段最大单项）。
    /// 枚举器返回的路径必然是「父绝对路径 + 分隔符 + 条目名」，
    /// 所以取末段名字与父相对路径拼一次即可，语义完全一致。
    /// </summary>
    private static RelativePath CombineRelative(RelativePath parent, string absolute)
    {
        var name = Path.GetFileName(absolute);
        if (name.Length == 0)
        {
            // 枚举器不会返回目录自身；真到了这里说明路径形态异常，按根处理而不是硬拼。
            return RelativePath.Root;
        }

        return parent.Combine(name);
    }

    // ---------------------------------------------------------------- 元数据

    public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct)
        => GetMetadataCoreAsync(path, includeFileId: true, ct);

    /// <inheritdoc />
    public ValueTask<FileMetadata?> GetMetadataWithoutIdentityAsync(RelativePath path, CancellationToken ct)
        => GetMetadataCoreAsync(path, includeFileId: false, ct);

    private async ValueTask<FileMetadata?> GetMetadataCoreAsync(RelativePath path, bool includeFileId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var absolute = Resolve(path);
        FileAttributes attributes;
        long length;
        DateTime lastWriteTimeUtc;

        try
        {
            // FileInfo.Exists 对目录恒为 false，目录必须用属性判断。
            attributes = File.GetAttributes(absolute);

            // 长度与修改时间一次拿全：原来的
            // File.GetAttributes + new FileInfo().Length + File.GetLastWriteTimeUtc 是三次系统调用，
            // 扫描摘要路径每文件要查两次元数据，这里省掉的是实打实的系统调用次数。
            if ((attributes & FileAttributes.Directory) == 0)
            {
                var info = new FileInfo(absolute);
                length = info.Length;
                lastWriteTimeUtc = info.LastWriteTimeUtc;
            }
            else
            {
                length = 0;
                lastWriteTimeUtc = new DirectoryInfo(absolute).LastWriteTimeUtc;
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // 端点不可达与文件不存在必须区分开：不可达要抛端点级错误。
            ProbeReachability(absolute);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, path);
        }

        var isDirectory = (attributes & FileAttributes.Directory) != 0;

        // 取身份是一次额外的句柄打开（还要拼一个 "卷序列号:文件索引" 字符串）。
        // 调用方明确说「不要身份」时不取；是否**能**取仍由端点自己的规矩把关。
        var fileId = includeFileId ? TryGetFileId(absolute) : null;

        await Task.CompletedTask;

        return new FileMetadata
        {
            Path = path,
            Kind = isDirectory ? EntryKind.Directory : EntryKind.File,
            Length = length,
            LastWriteTimeUtc = new DateTimeOffset(lastWriteTimeUtc, TimeSpan.Zero),
            Attributes = attributes,
            FileId = fileId,
        };
    }

    /// <summary>
    /// 当查询返回"不存在"时，确认端点本身是可达的。
    /// UNC 上服务端不可达也会报路径不存在，若不区分就会把远端当成空目录（批量删除风险）。
    /// </summary>
    private void ProbeReachability(string absolute)
    {
        try
        {
            var directory = Path.GetDirectoryName(absolute) ?? _root;

            // 目标可能位于多级尚不存在的父目录中。向上找到最近的现存祖先，
            // 再枚举它来确认端点可达；不能把“父目录尚未创建”误判成端点故障。
            while (!Directory.Exists(directory)
                && !string.Equals(directory, _root, StringComparison.OrdinalIgnoreCase))
            {
                var parent = Path.GetDirectoryName(directory);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, directory, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                directory = parent;
            }

            using var enumerator = Directory
                .EnumerateFileSystemEntries(directory, "*", new EnumerationOptions { IgnoreInaccessible = false, RecurseSubdirectories = false })
                .GetEnumerator();

            _ = enumerator.MoveNext();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, null);
        }
    }

    // ---------------------------------------------------------------- 目录

    public async ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var absolute = Resolve(path);

        try
        {
            if (File.Exists(absolute))
            {
                throw new EndpointException(EndpointErrorKind.PermanentIo, $"目标路径已是文件，不能创建目录：{path}", path);
            }

            Directory.CreateDirectory(absolute);
            await Task.CompletedTask;
        }
        catch (EndpointException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, path);
        }
    }

    // ---------------------------------------------------------------- 读写

    /// <summary>
    /// 端点打开文件流时用的内部缓冲大小：<c>0</c> = <b>不做任何用户态缓冲</b>。
    ///
    /// 语义说明（.NET 11 实测，别凭直觉改）：
    /// <list type="bullet">
    /// <item><c>bufferSize = 0</c>：FileStream 走「无缓冲」路径，读写直接落到系统调用，
    /// 数据只经过调用方自己那块固定缓冲一次。</item>
    /// <item><c>bufferSize = 1</c>：不是「无缓冲」，而是「1 字节缓冲」，
    /// 异步读路径会退化到逐字节搬运；本机实测 16 MB 异步读 1 档与 0 档耗时相同，
    /// 但语义仍然是 1 字节缓冲，没有理由用它。</item>
    /// <item>原来的 <c>ContentDigest.BufferSize</c>（128 KB）也**没有**带来可测收益：
    /// .NET 11 的 FileStream 不会在构造时按 bufferSize 预分配数组
    /// （实测同时持有 50 个 FileStream、bufferSize=128 KB 时每次构造只分配约 310 字节），
    /// 且开/关 1000 个文件后的常驻内存与 0 档在噪声内（工作集增量 250–380 KB，无差异）。</item>
    /// </list>
    ///
    /// 结论：端点只负责「打开文件」，缓冲由调用方的固定大小缓冲（摘要 128 KB / 复制 128 KB）负责，
    /// 端点不再自带第二块缓冲。
    /// </summary>
    private const int NoInternalBufferSize = 0;

    public async ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            // 共享读写 + 共享删除：既不阻塞别人，也不被别人阻塞（实验六结论）。
            var stream = new FileStream(
                Resolve(path),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                NoInternalBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            await Task.CompletedTask;
            return stream;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, path);
        }
    }

    public async ValueTask<TemporaryFile> CreateNewTemporaryAsync(
        RelativePath targetPath,
        string operationId,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        // 临时文件必须与目标同目录（同卷），且名称唯一、不覆盖既有文件。
        var temporary = TemporaryFileNaming.CreatePath(targetPath, operationId);
        var absolute = Resolve(temporary);

        try
        {
            // 目标可能位于尚不存在的子目录中。端点负责确保目标父目录存在，
            // 否则任意嵌套文件的首次同步都会在创建同目录临时文件时失败。
            var parentDirectory = Path.GetDirectoryName(absolute);
            if (!string.IsNullOrEmpty(parentDirectory))
            {
                Directory.CreateDirectory(parentDirectory);
            }

            // 同一 operationId 的残留临时文件属于本次操作，直接替换，避免 CREATE_NEW 失败。
            if (File.Exists(absolute))
            {
                File.Delete(absolute);
            }

            var stream = new FileStream(
                absolute,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete,
                NoInternalBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            await Task.CompletedTask;
            return new TemporaryFile(temporary, stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, temporary);
        }
    }

    public async ValueTask FlushFileAsync(RelativePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            using var handle = File.OpenHandle(
                Resolve(path),
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.None);

            if (!WindowsNative.FlushFileBuffers(handle))
            {
                var error = Marshal.GetLastWin32Error();
                throw new EndpointException(
                    WindowsErrorClassifier.Classify(error),
                    $"FlushFileBuffers 失败，Win32 错误 {error}",
                    path);
            }

            await Task.CompletedTask;
        }
        catch (EndpointException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, path);
        }
    }

    // ---------------------------------------------------------------- 提交

    /// <summary>
    /// 提交由 <see cref="CommitProtocol"/> 统一实现，端点只提供原语：
    /// 复核（读文件）、旧版本移入回收区（移动）、提交（按能力分支的改名）、
    /// 提交后复核。这样本地端点与 NAS 端点走的是同一套协议，行为差异只来自能力档案。
    /// </summary>
    public async ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
        await CommitProtocol.ExecuteAsync(this, request, ct).ConfigureAwait(false);

    // ---------------------------------------------------------------- 移动

    /// <summary>
    /// 把源目录整棵搬到目标位置（同卷改名，**只支持目录**）。
    ///
    /// 语义与 <see cref="MoveAsync"/> 有意不同：
    /// <list type="bullet">
    /// <item><b>没有 replaceExisting</b>：目标已存在就失败。目录「替换」只能靠删，不提供；</item>
    /// <item><b>源必须是目录</b>：源是文件或不存在 → 失败（分不清就无法让上层退回复制路径）；</item>
    /// <item><b>不跨卷</b>：跨卷会退化成递归复制 + 删，慢且中途失败留半掩，直接失败让上层退回复制路径。</item>
    /// </list>
    /// </summary>
    public async ValueTask<MoveResult> MoveDirectoryAsync(
        RelativePath source,
        RelativePath target,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var sourceAbsolute = Resolve(source);
        var targetAbsolute = Resolve(target);

        try
        {
            if (!Directory.Exists(sourceAbsolute))
            {
                return FailedMove(
                    File.Exists(sourceAbsolute) ? EndpointErrorKind.PermanentIo : EndpointErrorKind.NotFound,
                    File.Exists(sourceAbsolute)
                        ? $"源路径是文件不是目录，拒绝目录搬移：{source}"
                        : $"源目录不存在：{source}");
            }

            // 目标已存在一律拒绝（目录没有原子替换语义，见接口注释）。
            if (Directory.Exists(targetAbsolute) || File.Exists(targetAbsolute))
            {
                return FailedMove(EndpointErrorKind.PermanentIo, $"目标路径已存在，拒绝目录搬移（不得覆盖）：{target}");
            }

            Directory.Move(sourceAbsolute, targetAbsolute);
            await Task.CompletedTask;
            return new MoveResult { Succeeded = true, UsedAtomicReplace = false };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var translated = Translate(ex, target);
            return FailedMove(translated.Kind, translated.Message);
        }
    }

    /// <summary>
    /// 端点内的移动（改名）。是否允许覆盖取决于端点能力：
    /// 有原子替换能力时按 Windows 语义覆盖；没有时目标已存在就失败，绝不静默覆盖他人文件。
    /// </summary>
    public async ValueTask<MoveResult> MoveAsync(
        RelativePath source,
        RelativePath target,
        bool replaceExisting,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var sourceAbsolute = Resolve(source);
        var targetAbsolute = Resolve(target);

        try
        {
            var atomic = Descriptor.Capabilities.HasFlag(EndpointCapabilities.AtomicReplace);

            if (replaceExisting && atomic)
            {
                if (!AtomicReplace.TryReplace(sourceAbsolute, targetAbsolute, out var error))
                {
                    return FailedMove(
                        WindowsErrorClassifier.Classify(error),
                        $"原子替换失败，Win32 错误 {error}");
                }

                await Task.CompletedTask;
                return new MoveResult { Succeeded = true, UsedAtomicReplace = true };
            }

            // 降级路径：不覆盖式改名。目标已存在说明有别人动过，不得静默覆盖。
            if (replaceExisting && File.Exists(targetAbsolute))
            {
                return FailedMove(
                    EndpointErrorKind.PermanentIo,
                    "目标已存在且端点不具备原子替换能力，拒绝覆盖。");
            }

            File.Move(sourceAbsolute, targetAbsolute);
            await Task.CompletedTask;
            return new MoveResult { Succeeded = true, UsedAtomicReplace = false };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var translated = Translate(ex, target);
            return FailedMove(translated.Kind, translated.Message);
        }
    }

    private static MoveResult FailedMove(EndpointErrorKind kind, string message) => new()
    {
        Succeeded = false,
        UsedAtomicReplace = false,
        ErrorKind = kind,
        ErrorMessage = message,
    };

    // ---------------------------------------------------------------- 回收区与删除

    /// <summary>
    /// 回收区根目录（<c>&lt;state&gt;/recycle</c>）。
    /// 未配置任务数据目录时为空字符串：端点不具备回收语义，破坏性动作必须被拒绝。
    /// </summary>
    public string RecycleRootPath => string.IsNullOrEmpty(Descriptor.StateRootPath)
        ? string.Empty
        : Path.Combine(Descriptor.StateRootPath, ReservedPaths.RecycleDirectoryName);

    /// <summary>
    /// 隔离区根目录（<c>&lt;state&gt;/quarantine</c>）。
    /// 未配置任务数据目录时为空字符串：没有隔离区就不得移入，只能保留并报告。
    /// </summary>
    public string QuarantineRootPath => string.IsNullOrEmpty(Descriptor.StateRootPath)
        ? string.Empty
        : Path.Combine(Descriptor.StateRootPath, ReservedPaths.QuarantineDirectoryName);

    /// <summary>
    /// 取文件身份（重命名检测用）。
    ///
    /// 只有在能力探测确认「文件 ID 在端点生命周期内稳定」时才给值；否则一律 null，
    /// 让调用方退化成「删除 + 新建」。
    ///
    /// ★ 这里**不走缓存、也不读枚举结果**：调用方的用法是「扫描完 → 拿路径再取一次」。
    /// 把上一次枚举到的值缓存起来看起来能省一次句柄打开，但那会让「枚举之后改名」识别不出来 ——
    /// 而那正是我们要认的东西。
    /// </summary>
    public ValueTask<string?> GetFileIdentityAsync(RelativePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!_fileIdentityTrusted)
        {
            return ValueTask.FromResult<string?>(null);
        }

        return ValueTask.FromResult(TryGetFileId(Resolve(path)));
    }

    /// <summary>把回收区路径解析为系统绝对路径。</summary>
    private string ResolveRecycle(RecyclePath path)
    {
        if (string.IsNullOrEmpty(RecycleRootPath))
        {
            throw new EndpointException(
                EndpointErrorKind.UnsupportedCapability,
                "端点未配置回收区（任务数据目录），拒绝回收操作。",
                RelativePath.Root);
        }

        return Path.Combine(
            RecycleRootPath,
            path.Value.Replace(RelativePath.Separator, Path.DirectorySeparatorChar));
    }

    public async ValueTask<MoveResult> MoveToRecycleAsync(
        RelativePath source,
        RecyclePath recyclePath,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var sourceAbsolute = Resolve(source);
        var recycleAbsolute = ResolveRecycle(recyclePath);

        try
        {
            var directory = Path.GetDirectoryName(recycleAbsolute);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // 回收区落在用户自己的同步 root 里 → 给它加隐藏属性（点开头只是命名约定，
            // 隐藏属性才让资源管理器默认不显示）。失败无所谓：它只是「看不看得到」的事。
            TryMarkHidden(Descriptor.StateRootPath);

            // 移动而不是删除：旧版本必须可恢复。
            // 同卷时这是一次改名；跨卷会退化成复制 + 删除，因此调用方必须保证同卷。
            File.Move(sourceAbsolute, recycleAbsolute);
            await Task.CompletedTask;
            return new MoveResult { Succeeded = true, UsedAtomicReplace = false };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, source);
        }
    }

    /// <summary>
    /// 尽力给目录加隐藏属性（失败不影响任何语义）。
    ///
    /// 为什么：回收区目录落在**用户的同步 root 里**（默认 <c>&lt;root&gt;\.filesync-trash</c>），
    /// 点开头只是命名约定，资源管理器照样显示；隐藏属性才让它默认不显示。
    /// SMB 上服务端可能不支持 —— 那就当作没设上，不报错。
    /// </summary>
    private static void TryMarkHidden(string? directoryPath)
    {
        if (string.IsNullOrEmpty(directoryPath) || !Directory.Exists(directoryPath))
        {
            return;
        }

        try
        {
            var info = new DirectoryInfo(directoryPath);

            if ((info.Attributes & FileAttributes.Hidden) == 0)
            {
                info.Attributes |= FileAttributes.Hidden;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 只是「看不看得到」，失败就算了。
        }
    }

    public async ValueTask<MoveResult> MoveFromRecycleAsync(
        RecyclePath recyclePath,
        RelativePath target,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var recycleAbsolute = ResolveRecycle(recyclePath);
        var targetAbsolute = Resolve(target);

        try
        {
            if (!File.Exists(recycleAbsolute))
            {
                return FailedMove(EndpointErrorKind.NotFound, $"回收区里找不到旧版本：{recyclePath}");
            }

            if (File.Exists(targetAbsolute))
            {
                // 正式路径已被别人占用：不得覆盖。
                return FailedMove(EndpointErrorKind.PermanentIo, "正式路径已被占用，拒绝覆盖。");
            }

            var directory = Path.GetDirectoryName(targetAbsolute);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Move(recycleAbsolute, targetAbsolute);
            await Task.CompletedTask;
            return new MoveResult { Succeeded = true, UsedAtomicReplace = false };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, target);
        }
    }

    public ValueTask<FileMetadata?> GetRecycleMetadataAsync(
        RecyclePath recyclePath,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var absolute = ResolveRecycle(recyclePath);

        try
        {
            if (File.Exists(absolute))
            {
                var info = new FileInfo(absolute);
                return new ValueTask<FileMetadata?>(new FileMetadata
                {
                    Path = RelativePath.Root,
                    Kind = EntryKind.File,
                    Length = info.Length,
                    LastWriteTimeUtc = info.LastWriteTimeUtc,
                    Attributes = info.Attributes,
                    FileId = _resolveFileIds ? TryGetFileId(absolute) : null,
                });
            }

            if (Directory.Exists(absolute))
            {
                return new ValueTask<FileMetadata?>(new FileMetadata
                {
                    Path = RelativePath.Root,
                    Kind = EntryKind.Directory,
                    Length = 0,
                    LastWriteTimeUtc = Directory.GetLastWriteTimeUtc(absolute),
                    Attributes = FileAttributes.Directory,
                    FileId = null,
                });
            }

            return new ValueTask<FileMetadata?>((FileMetadata?)null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, RelativePath.Root);
        }
    }

    public async ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var absolute = ResolveRecycle(recyclePath);

        try
        {
            if (!File.Exists(absolute))
            {
                throw new EndpointException(
                    EndpointErrorKind.NotFound,
                    $"回收区里找不到条目：{recyclePath}",
                    RelativePath.Root);
            }

            // 共享读写 + 共享删除：与正式路径同一套打开语义。
            var stream = new FileStream(
                absolute,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                NoInternalBufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            await Task.CompletedTask;
            return stream;
        }
        catch (EndpointException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, RelativePath.Root);
        }
    }

    public async ValueTask<MoveResult> MoveToQuarantineAsync(
        RelativePath source,
        QuarantinePath quarantinePath,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrEmpty(QuarantineRootPath))
        {
            throw new EndpointException(
                EndpointErrorKind.UnsupportedCapability,
                "端点未配置隔离区（任务数据目录），不得移入隔离区。",
                RelativePath.Root);
        }

        var sourceAbsolute = Resolve(source);
        var quarantineAbsolute = Path.Combine(
            QuarantineRootPath,
            quarantinePath.Value.Replace(RelativePath.Separator, Path.DirectorySeparatorChar));

        try
        {
            var directory = Path.GetDirectoryName(quarantineAbsolute);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            // 移动而不是删除：隔离区里的文件必须还能被人工找回。
            File.Move(sourceAbsolute, quarantineAbsolute);
            await Task.CompletedTask;
            return new MoveResult { Succeeded = true, UsedAtomicReplace = false };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, source);
        }
    }

    public async ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var absolute = Resolve(path);

        try
        {
            // 独占打开：成功即证明没有别的句柄占用。
            using var handle = File.OpenHandle(
                absolute,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None,
                FileOptions.None);

            await Task.CompletedTask;
            return FileUsageState.NotInUse;
        }
        catch (FileNotFoundException)
        {
            return FileUsageState.NotInUse;
        }
        catch (DirectoryNotFoundException)
        {
            return FileUsageState.NotInUse;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var kind = WindowsErrorClassifier.Classify(ex);
            if (kind == EndpointErrorKind.SharingViolation || kind == EndpointErrorKind.Locked)
            {
                return FileUsageState.InUse;
            }

            // 权限不足等：无法判断。
            return FileUsageState.Unknown;
        }
    }

    public async ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var absolute = ResolveRecycle(recyclePath);

        try
        {
            if (Directory.Exists(absolute))
            {
                // 幂等：已存在且为空目录视为成功。
                if (Directory.EnumerateFileSystemEntries(absolute).GetEnumerator().MoveNext())
                {
                    throw new EndpointException(
                        EndpointErrorKind.PermanentIo,
                        $"回收占位目录已存在且非空：{recyclePath}",
                        RelativePath.Root);
                }

                return;
            }

            if (File.Exists(absolute))
            {
                throw new EndpointException(
                    EndpointErrorKind.PermanentIo,
                    $"回收占位路径已被文件占用：{recyclePath}",
                    RelativePath.Root);
            }

            var directory = Path.GetDirectoryName(absolute);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            Directory.CreateDirectory(absolute);
            await Task.CompletedTask;
        }
        catch (EndpointException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, RelativePath.Root);
        }
    }

    public async ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var absolute = Resolve(path);

        try
        {
            if (!Directory.Exists(absolute))
            {
                throw new EndpointException(
                    EndpointErrorKind.NotFound,
                    $"目录不存在：{path}",
                    path);
            }

            // 非递归删除：目录非空时系统直接失败，源目录内容不会被移动、也不会被删除。
            Directory.Delete(absolute, recursive: false);
            await Task.CompletedTask;
        }
        catch (EndpointException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, path);
        }
    }

    public async ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        var absolute = ResolveRecycle(recyclePath);

        try
        {
            if (File.Exists(absolute))
            {
                File.Delete(absolute);
            }
            else if (Directory.Exists(absolute))
            {
                // 只允许删除空占位目录，绝不递归。
                Directory.Delete(absolute, recursive: false);
            }

            await Task.CompletedTask;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, RelativePath.Root);
        }
    }

    public async IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (string.IsNullOrEmpty(RecycleRootPath) || !Directory.Exists(RecycleRootPath))
        {
            yield break;
        }

        // 结构：<recycle>/<yyyyMMdd>/<OperationId>/<原名>
        // 必须按「由旧到新」返回（日期分桶是 yyyyMMdd，字典序即时间序），
        // 保留策略的“最旧优先”清理依赖这个顺序。
        var buckets = new List<string>();
        try
        {
            buckets.AddRange(Directory.EnumerateDirectories(RecycleRootPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, RelativePath.Root);
        }

        buckets.Sort(StringComparer.Ordinal);

        foreach (var bucket in buckets)
        {
            ct.ThrowIfCancellationRequested();

            var dateBucket = Path.GetFileName(bucket);
            string[] operationDirectories;
            try
            {
                operationDirectories = Directory.GetDirectories(bucket);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw Translate(ex, RelativePath.Root);
            }

            foreach (var operationDirectory in operationDirectories)
            {
                ct.ThrowIfCancellationRequested();

                var operationId = Path.GetFileName(operationDirectory);
                string[] entries;
                try
                {
                    entries = Directory.GetFileSystemEntries(operationDirectory);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw Translate(ex, RelativePath.Root);
                }

                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();

                    var name = Path.GetFileName(entry);
                    if (!RecyclePath.TryCreate(dateBucket, operationId, name, out _, out _))
                    {
                        // 不是本工具的命名（可能被用户改过）：跳过，不得猜测。
                        continue;
                    }

                    var recyclePath = RecyclePath.Create(dateBucket, operationId, name);
                    var isDirectory = Directory.Exists(entry);

                    yield return new RecycleEntry
                    {
                        Path = recyclePath,
                        Kind = isDirectory ? EntryKind.Directory : EntryKind.File,
                        Length = isDirectory ? 0 : new FileInfo(entry).Length,
                        CreatedAtUtc = isDirectory
                            ? Directory.GetLastWriteTimeUtc(entry)
                            : File.GetLastWriteTimeUtc(entry),
                        OperationId = operationId,
                    };

                    await Task.CompletedTask;
                }
            }
        }
    }

    public async ValueTask DeleteAsync(RelativePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        try
        {
            File.Delete(Resolve(path));
            await Task.CompletedTask;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Translate(ex, path);
        }
    }

    // ---------------------------------------------------------------- 辅助

    /// <summary>取文件身份标识（卷序列号 + 文件索引）。不可用时返回 null。</summary>
    private static string? TryGetFileId(string absolute)
    {
        try
        {
            using var handle = File.OpenHandle(
                ToExtendedPath(absolute),
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileOptions.None);

            if (!WindowsNative.GetFileInformationByHandle(handle, out var info))
            {
                return null;
            }

            var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
            return $"{info.VolumeSerialNumber:X8}:{index:X16}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>把底层异常转成结构化的端点错误。</summary>
    private static EndpointException Translate(Exception ex, RelativePath? path)
    {
        var kind = WindowsErrorClassifier.Classify(ex);

        // **根目录读不出来 = 这一侧整体不可用**，不是「某个子目录没了」。
        //
        // 归成 EndpointUnavailable 的理由：端点不可用期间，依赖「远端缺失」的删除判定必须暂停；
        // 否则「读不到的根」会被当成「空的根」，本地文件就被当成「用户在 NAS 上删了」（伪删除）。
        //
        // 真机实测（docs/experiments/16-smb-outage-calibration-断联标定.md）：
        // 这台 NAS 上「远端目录被移走」报 Win32 3（ERROR_PATH_NOT_FOUND），
        // 而 NotFound 是**路径局部**的分类（“跳过这个子树继续扫”）——
        // 对根目录用那个分类，正好会把「整个端点没了」说成「这个子树没了」。
        if (path is { IsRoot: true } && kind is EndpointErrorKind.NotFound or EndpointErrorKind.TransientIo)
        {
            kind = EndpointErrorKind.EndpointUnavailable;
        }

        return new EndpointException(kind, ex.Message, path, ex);
    }
}
