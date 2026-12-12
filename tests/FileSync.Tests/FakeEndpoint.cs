using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Tests;

/// <summary>
/// 内存端点假实现（v3 NAS 适配层 §10 适配层测试）。
///
/// 必须能模拟：
/// - 不排序枚举、大小写敏感/不敏感、时间精度差异；
/// - 不支持原子替换、Flush 不可靠、文件 ID 不稳定；
/// - 访问被拒、目录中途枚举失败、远端断线；
/// - 文件被其他进程并发修改、锁定；
/// - 磁盘满、短读短写、重命名失败。
///
/// 假实现放在测试工程里（v3 总览 §3 的 "Test Fakes" 层），不进入产品程序集。
/// 提交走的是与真实端点相同的 <see cref="CommitProtocol"/>，因此协议在假实现上的结论
/// 对真实端点同样成立。
/// </summary>
public sealed class FakeEndpoint : IFileSystemEndpoint
{
    private sealed class FakeFile
    {
        public byte[] Content { get; set; } = [];

        public DateTimeOffset LastWriteTimeUtc { get; set; } = DateTimeOffset.UtcNow;

        public FileAttributes Attributes { get; set; } = FileAttributes.Normal;

        public string FileId { get; set; } = Guid.NewGuid().ToString("N");
    }

    /// <summary>写入即回写到假文件的流（模拟"写完就能读到"）。</summary>
    private sealed class WriteBackStream(FakeFile file) : MemoryStream
    {
        private readonly FakeFile _file = file;

        public override void Flush()
        {
            _file.Content = ToArray();
            base.Flush();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _file.Content = ToArray();
            }

            base.Dispose(disposing);
        }
    }

    private readonly Dictionary<string, FakeFile> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _directories = new(StringComparer.Ordinal) { string.Empty };

    // ---- 可注入的故障与特性 ----

    /// <summary>是否大小写敏感（默认不敏感，模拟 Windows 端点）。</summary>
    public bool IsCaseSensitive { get; set; }

    /// <summary>是否支持原子替换（默认不支持，模拟 NAS）。</summary>
    public bool SupportsAtomicReplace { get; set; }

    /// <summary>Flush 是否可靠（默认不可靠）。</summary>
    public bool IsFlushReliable { get; set; }

    /// <summary>文件 ID 是否稳定（默认不稳定）。</summary>
    public bool IsFileIdStable { get; set; }

    /// <summary>时间戳粒度（默认 1 秒）。</summary>
    public TimeSpan TimestampGranularity { get; set; } = TimeSpan.FromSeconds(1);

    private static readonly TimestampSemantics DefaultTimestamps = new(TimestampPrecision.OneSecond, true, false);

    /// <summary>枚举到第几个条目时抛错（模拟目录中途枚举失败）。</summary>
    public int? FailEnumerationAfter { get; set; }

    /// <summary>枚举时抛出的异常（模拟访问被拒 / 远端断线）。</summary>
    public Exception? EnumerationFailure { get; set; }

    /// <summary>
    /// 按目录注入枚举失败：返回非 null 的异常即在枚举该目录时抛出。
    /// 用于模拟「根目录正常、子目录枚举失败」（远端部分不可读）。
    /// </summary>
    public Func<RelativePath, Exception?>? EnumerationFailureFor { get; set; }

    /// <summary>写入时抛出的异常（模拟磁盘满）。</summary>
    public Exception? WriteFailure { get; set; }

    /// <summary>
    /// 移动失败判定（源, 目标）。返回 true 表示该次移动失败。
    /// 用于精确注入"提交阶段失败"，而不影响回滚阶段的移动。
    /// </summary>
    public Func<RelativePath, RelativePath, bool>? MoveFailure { get; set; }

    /// <summary>删除时抛出的异常。</summary>
    public Exception? DeleteFailure { get; set; }

    /// <summary>Flush 时抛出的异常。</summary>
    public Exception? FlushFailure { get; set; }

    /// <summary>读时短读的字节数上限（0 表示不截断）。</summary>
    public int ShortReadLimit { get; set; }

    /// <summary>枚举顺序是否为插入顺序之外的自定义顺序（默认 false → 按插入顺序返回，不排序）。</summary>
    public bool UnsortedEnumeration { get; set; }

    public FakeEndpoint()
    {
        Descriptor = new EndpointDescriptor
        {
            EndpointId = "fake",
            Kind = EndpointKind.InMemory,
            OriginalRootPath = "/fake",
            CanonicalRootPath = "/fake",
            FileSystemType = "Fake",
            Comparison = PathComparisonRules.WindowsNtfs with { IsCaseSensitive = false },
            Timestamps = DefaultTimestamps,
            FileIdentity = new FileIdentitySemantics(false, "Fake", false),
            Durability = new DurabilitySemantics(true, true, false, false, false),
            Capabilities = EndpointCapabilities.AtomicCreate | EndpointCapabilities.SameDirectoryRename,
            ProbedAt = DateTimeOffset.UtcNow,
        };
    }

    public EndpointDescriptor Descriptor { get; private set; }

    /// <summary>最近一次提交的旧版本回收位置。</summary>
    public string? LastRecyclePath { get; private set; }

    // ---------------------------------------------------------------- 构造数据

    public FakeEndpoint AddFile(string relativePath, byte[] content, DateTimeOffset? lastWrite = null)
    {
        var key = Normalize(relativePath);
        EnsureDirectory(Path.GetDirectoryName(key)?.Replace('\\', '/') ?? string.Empty);
        _files[key] = new FakeFile
        {
            Content = content,
            LastWriteTimeUtc = lastWrite ?? DateTimeOffset.UtcNow,
        };

        return this;
    }

    public FakeEndpoint AddDirectory(string relativePath)
    {
        EnsureDirectory(Normalize(relativePath));
        return this;
    }

    private void EnsureDirectory(string relative)
    {
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = string.Empty;

        foreach (var part in parts)
        {
            current = current.Length == 0 ? part : current + "/" + part;
            _directories.Add(current);
        }
    }

    private string Normalize(string path) => path.Replace('\\', '/').Trim('/');

    private string Key(RelativePath path) => Normalize(path.Value);

    private bool TryGet(RelativePath path, out FakeFile file)
    {
        var key = Key(path);
        if (_files.TryGetValue(key, out file!))
        {
            return true;
        }

        if (!IsCaseSensitive)
        {
            foreach (var (candidate, value) in _files)
            {
                if (string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase))
                {
                    file = value;
                    return true;
                }
            }
        }

        file = null!;
        return false;
    }

    // ---------------------------------------------------------------- 端点契约

    public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => ValueTask.FromResult(new EndpointProbeResult
    {
        IsReachable = true,
        Descriptor = Descriptor,
        ProbedAtUtc = DateTimeOffset.UtcNow,
    });

    public async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
        RelativePath directory,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var prefix = Key(directory);
        if (EnumerationFailureFor is { } failureSelector)
        {
            var failure = failureSelector(directory);
            if (failure is not null)
            {
                throw failure;
            }
        }

        // 直接子项：去掉目录前缀后不得再含分隔符。
        var withSlash = prefix.Length > 0 ? prefix + "/" : string.Empty;

        var matches = _files.Keys
            .Where(k => k.StartsWith(withSlash, StringComparison.Ordinal))
            .Where(k => k.AsSpan(withSlash.Length).IndexOf('/') < 0)
            .ToList();

        if (!UnsortedEnumeration)
        {
            matches.Reverse();
        }

        var childDirectories = _directories
            .Where(d => d.Length > prefix.Length && d.StartsWith(withSlash, StringComparison.Ordinal))
            .Where(d => d.AsSpan(withSlash.Length).IndexOf('/') < 0)
            .ToList();

        var index = 0;
        foreach (var key in matches)
        {
            ct.ThrowIfCancellationRequested();

            if (FailEnumerationAfter is { } limit && index >= limit)
            {
                throw EnumerationFailure ?? new IOException("枚举中途失败（注入）。");
            }

            index++;

            var file = _files[key];
            yield return new DirectoryEntry
            {
                Path = RelativePath.Parse(key),
                Kind = EntryKind.File,
                Length = file.Content.Length,
                LastWriteTimeUtc = file.LastWriteTimeUtc,
                Attributes = file.Attributes,
                FileId = IsFileIdStable ? file.FileId : Guid.NewGuid().ToString("N"),
            };

            await Task.CompletedTask;
        }

        foreach (var childDirectory in childDirectories)
        {
            ct.ThrowIfCancellationRequested();

            yield return new DirectoryEntry
            {
                Path = RelativePath.Parse(childDirectory),
                Kind = EntryKind.Directory,
                Length = 0,
                LastWriteTimeUtc = DateTimeOffset.UtcNow,
                Attributes = FileAttributes.Directory,
                FileId = null,
            };

            await Task.CompletedTask;
        }
    }

    public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct)
    {
        if (TryGet(path, out var file))
        {
            return ValueTask.FromResult<FileMetadata?>(new FileMetadata
            {
                Path = path,
                Kind = EntryKind.File,
                Length = file.Content.Length,
                LastWriteTimeUtc = file.LastWriteTimeUtc,
                Attributes = file.Attributes,
                FileId = IsFileIdStable ? file.FileId : Guid.NewGuid().ToString("N"),
            });
        }

        if (_directories.Contains(Key(path)))
        {
            return ValueTask.FromResult<FileMetadata?>(new FileMetadata
            {
                Path = path,
                Kind = EntryKind.Directory,
                Length = 0,
                LastWriteTimeUtc = DateTimeOffset.UtcNow,
                Attributes = FileAttributes.Directory,
                FileId = null,
            });
        }

        return ValueTask.FromResult<FileMetadata?>(null);
    }

    public ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = Key(path);
        if (_files.ContainsKey(key))
        {
            throw new EndpointException(EndpointErrorKind.PermanentIo, $"目标路径已是文件，不能创建目录：{path}", path);
        }

        EnsureDirectory(key);
        return ValueTask.CompletedTask;
    }

    public ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct)
    {
        if (!TryGet(path, out var file))
        {
            throw new EndpointException(EndpointErrorKind.NotFound, $"文件不存在: {path}", path);
        }

        var content = ShortReadLimit > 0
            ? file.Content.AsSpan(0, Math.Min(ShortReadLimit, file.Content.Length)).ToArray()
            : file.Content;

        return ValueTask.FromResult<Stream>(new MemoryStream(content, writable: false));
    }

    public ValueTask<TemporaryFile> CreateNewTemporaryAsync(
        RelativePath targetPath,
        string operationId,
        CancellationToken ct)
    {
        if (WriteFailure is not null)
        {
            throw WriteFailure;
        }

        // 与真实端点同一套命名约定。
        var temporary = TemporaryFileNaming.CreatePath(targetPath, operationId);
        var file = new FakeFile();
        _files[Key(temporary)] = file;

        return ValueTask.FromResult(new TemporaryFile(temporary, new WriteBackStream(file)));
    }

    public ValueTask FlushFileAsync(RelativePath path, CancellationToken ct)
    {
        if (FlushFailure is not null)
        {
            throw FlushFailure;
        }

        if (!IsFlushReliable)
        {
            throw new EndpointException(EndpointErrorKind.TransientIo, "Flush 不可靠（注入）。", path);
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>提交走产品用的同一个协议实现。</summary>
    public async ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
        await CommitProtocol.ExecuteAsync(this, request, ct).ConfigureAwait(false);

    public ValueTask<MoveResult> MoveAsync(
        RelativePath source,
        RelativePath target,
        bool replaceExisting,
        CancellationToken ct)
    {
        if (MoveFailure is not null && MoveFailure(source, target))
        {
            return ValueTask.FromResult(new MoveResult
            {
                Succeeded = false,
                UsedAtomicReplace = false,
                ErrorKind = EndpointErrorKind.TransientIo,
                ErrorMessage = "移动失败（注入）。",
            });
        }

        if (!TryGet(source, out var file))
        {
            return ValueTask.FromResult(new MoveResult
            {
                Succeeded = false,
                UsedAtomicReplace = false,
                ErrorKind = EndpointErrorKind.NotFound,
                ErrorMessage = $"源文件不存在: {source}",
            });
        }

        var targetKey = Key(target);
        var targetExists = _files.ContainsKey(targetKey);

        if (targetExists)
        {
            if (!replaceExisting || !SupportsAtomicReplace)
            {
                // 降级协议：目标已存在就失败，绝不静默覆盖别人刚写入的文件。
                return ValueTask.FromResult(new MoveResult
                {
                    Succeeded = false,
                    UsedAtomicReplace = false,
                    ErrorKind = EndpointErrorKind.PermanentIo,
                    ErrorMessage = "目标已存在且端点不具备原子替换能力，拒绝覆盖。",
                });
            }

            _files[targetKey] = file;
            _files.Remove(Key(source));
            return ValueTask.FromResult(new MoveResult { Succeeded = true, UsedAtomicReplace = true });
        }

        _files[targetKey] = file;
        _files.Remove(Key(source));
        return ValueTask.FromResult(new MoveResult { Succeeded = true, UsedAtomicReplace = false });
    }

    public ValueTask MoveToRecycleAsync(RelativePath source, RelativePath recyclePath, CancellationToken ct)
    {
        var sourceKey = Key(source);
        if (!_files.Remove(sourceKey, out var file))
        {
            throw new EndpointException(EndpointErrorKind.NotFound, $"文件不存在: {source}", source);
        }

        var recycleKey = Key(recyclePath);
        _files[recycleKey] = file;
        LastRecyclePath = recycleKey;
        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteAsync(RelativePath path, CancellationToken ct)
    {
        if (DeleteFailure is not null)
        {
            throw DeleteFailure;
        }

        _files.Remove(Key(path));
        return ValueTask.CompletedTask;
    }

    // ---------------------------------------------------------------- 测试辅助

    public byte[]? ReadFile(string relativePath) =>
        _files.TryGetValue(Normalize(relativePath), out var file) ? file.Content : null;

    public bool FileExists(string relativePath) => _files.ContainsKey(Normalize(relativePath));
}
