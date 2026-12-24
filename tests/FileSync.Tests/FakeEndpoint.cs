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

    /// <summary>回收区条目（与端点根不同命名空间）。</summary>
    private readonly Dictionary<string, FakeRecycleEntry> _recycle = new(StringComparer.Ordinal);

    /// <summary>隔离区条目（与端点根不同命名空间）。</summary>
    private readonly Dictionary<string, FakeRecycleEntry> _quarantine = new(StringComparer.Ordinal);

    /// <summary>回收区条目。</summary>
    private sealed class FakeRecycleEntry
    {
        public required byte[] Content { get; init; }

        public required EntryKind Kind { get; init; }

        public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;
    }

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

    /// <summary>
    /// 移动失败时的错误分类（默认 <see cref="EndpointErrorKind.TransientIo"/>）。
    ///
    /// 换卷、端点不支持、权限不足这些场景的错误分类各不相同，
    /// 而「失败就回退成复制 + 永久删」这条路径必须对**所有**分类都成立。
    /// </summary>
    public EndpointErrorKind MoveFailureKind { get; set; } = EndpointErrorKind.TransientIo;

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
            RootIdentity = "root-fake",
            StateRootPath = "/fake-state",
            Comparison = PathComparisonRules.WindowsNtfs with { IsCaseSensitive = false },
            Timestamps = DefaultTimestamps,
            FileIdentity = new FileIdentitySemantics(false, "Fake", false),
            Durability = new DurabilitySemantics(true, true, false, false, false),
            Capabilities = EndpointCapabilities.AtomicCreate
                | EndpointCapabilities.SameDirectoryRename
                | EndpointCapabilities.RecycleBin
                | EndpointCapabilities.EmptyDirectoryRecycle,
            ProbedAt = DateTimeOffset.UtcNow,
        };
    }

    public EndpointDescriptor Descriptor { get; set; }

    /// <summary>最近一次提交的旧版本回收位置。</summary>
    public string? LastRecyclePath { get; private set; }

    // ---------------------------------------------------------------- 枚举计量

    /// <summary>
    /// 每个目录被枚举的次数（键为端点内相对路径，根目录为空串）。
    ///
    /// 用于「续扫不得重复枚举已完成子树」这类断言：计量必须真实反映
    /// <see cref="EnumerateAsync"/> 被调用的次数，而不是扫描器自报的数字。
    /// </summary>
    public Dictionary<string, int> EnumerationCounts { get; } = new(StringComparer.Ordinal);

    /// <summary>目录枚举的总次数（所有目录累加）。</summary>
    public int TotalDirectoriesEnumerated
    {
        get
        {
            lock (EnumerationCounts)
            {
                var total = 0;
                foreach (var count in EnumerationCounts.Values)
                {
                    total += count;
                }

                return total;
            }
        }
    }

    /// <summary>某个目录被枚举的次数；未枚举过返回 0。</summary>
    public int EnumerationCountOf(string relativePath)
    {
        lock (EnumerationCounts)
        {
            return EnumerationCounts.TryGetValue(Normalize(relativePath), out var count) ? count : 0;
        }
    }

    /// <summary>清空枚举计量（用于「同一端点实例上分阶段断言」）。</summary>
    public void ResetEnumerationCounts()
    {
        lock (EnumerationCounts)
        {
            EnumerationCounts.Clear();

            // 序号也必须一起重置：FailEnumerationAtDirectory 是按「累计枚举到的第 N 个目录」判定的，
            // 只清字典会让序号继续往上走，于是「扫到第 4 个目录失败」在续扫时还会在第 N+4 个目录上再炸一次，
            // 续扫永远跑不到完整。
            _directoryEnumerations = 0;
        }
    }

    /// <summary>
    /// 枚举到第 N 个目录时抛错（从 1 开始计，含根目录），用于精确模拟「扫到一半崩溃/断线」。
    /// 计数跨调用累加，因此同一次扫描内第二次枚举同一目录也会计数。
    /// 异常在产出任何条目之前抛出，避免半途截断造成的条目顺序不确定。
    /// </summary>
    public int? FailEnumerationAtDirectory { get; set; }

    /// <summary>枚举到第 N 个目录时抛出的异常（配合 <see cref="FailEnumerationAtDirectory"/>）。</summary>
    public Exception? EnumerationAtDirectoryFailure { get; set; }

    /// <summary>每枚举一个目录回调一次（参数为累计枚举到的目录序号，从 1 开始）。</summary>
    public Action<int>? OnDirectoryEnumerated { get; set; }

    private int _directoryEnumerations;

    private void RecordEnumeration(RelativePath directory)
    {
        int ordinal;
        lock (EnumerationCounts)
        {
            var key = Key(directory);
            EnumerationCounts.TryGetValue(key, out var count);
            EnumerationCounts[key] = count + 1;
            ordinal = ++_directoryEnumerations;
        }

        if (FailEnumerationAtDirectory is { } limit && ordinal >= limit)
        {
            throw EnumerationAtDirectoryFailure ?? new IOException($"枚举第 {ordinal} 个目录时失败（注入）。");
        }

        OnDirectoryEnumerated?.Invoke(ordinal);
    }

    /// <summary>回收区根目录（与端点同卷的任务数据目录）。</summary>
    public string RecycleRootPath { get; set; } = "/fake-state/recycle";

    /// <summary>隔离区根目录（与端点同卷的任务数据目录）。</summary>
    public string QuarantineRootPath { get; set; } = "/fake-state/quarantine";

    /// <summary>文件占用状态（默认：未被占用）。</summary>
    public FileUsageState UsageState { get; set; } = FileUsageState.NotInUse;

    /// <summary>元数据查询是否模拟“端点不可达”（恢复阶段的暂时性失败）。</summary>
    public bool MetadataUnavailable { get; set; }

    /// <summary>写入回收区时抛出的异常（模拟回收区满、权限拒绝等）。</summary>
    public Exception? RecycleFailure { get; set; }

    /// <summary>移入隔离区时抛出的异常（模拟隔离区故障；非预期异常也用它）。</summary>
    public Exception? QuarantineFailure { get; set; }

    /// <summary>非递归删除空目录时抛出的异常（模拟端点不支持、权限拒绝等）。</summary>
    public Exception? DeleteEmptyDirectoryFailure { get; set; }

    /// <summary>回收区占用的字节数（模拟回收区满）。</summary>
    public long RecycleUsedBytes { get; set; }

    /// <summary>回收区字节上限；超过时回收失败。0 表示不限。</summary>
    public long RecycleCapacityBytes { get; set; }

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

    /// <summary>
    /// 直接向回收区放一个条目（用于保留策略测试：构造不同年代、不同大小的条目）。
    /// </summary>
    public FakeEndpoint AddRecycleEntry(
        string operationId,
        string originalName,
        byte[] content,
        DateTimeOffset createdAtUtc)
    {
        var path = RecyclePath.ForOperation(createdAtUtc, operationId, originalName);
        RecycleUsedBytes += content.Length;
        _recycle[path.Value] = new FakeRecycleEntry
        {
            Content = content,
            Kind = EntryKind.File,
            CreatedAtUtc = createdAtUtc,
        };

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
        RecordEnumeration(directory);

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
        if (MetadataUnavailable)
        {
            throw new EndpointException(EndpointErrorKind.EndpointUnavailable, "端点不可达（注入）。", path);
        }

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
                ErrorKind = MoveFailureKind,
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

    public ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        MoveDirectoryCallCount++;

        if (MoveFailure is not null && MoveFailure(source, target))
        {
            return ValueTask.FromResult(new MoveResult
            {
                Succeeded = false,
                UsedAtomicReplace = false,
                ErrorKind = MoveFailureKind,
                ErrorMessage = "移动失败（注入）。",
            });
        }

        var sourceKey = Key(source);
        if (!_directories.Contains(sourceKey))
        {
            return ValueTask.FromResult(new MoveResult
            {
                Succeeded = false,
                UsedAtomicReplace = false,
                ErrorKind = _files.ContainsKey(sourceKey) ? EndpointErrorKind.PermanentIo : EndpointErrorKind.NotFound,
                ErrorMessage = $"源目录不存在: {source}",
            });
        }

        var targetKey = Key(target);
        if (_directories.Contains(targetKey) || _files.ContainsKey(targetKey))
        {
            return ValueTask.FromResult(new MoveResult
            {
                Succeeded = false,
                UsedAtomicReplace = false,
                ErrorKind = EndpointErrorKind.PermanentIo,
                ErrorMessage = $"目标路径已存在，拒绝目录搬移（不得覆盖）：{target}",
            });
        }

        // 整棵搬：目录本身与它底下每条文件、子目录一起改名（真实端点是同卷一次改名）。
        var movedFiles = _files
            .Where(pair => pair.Key.StartsWith(sourceKey + "/", StringComparison.Ordinal))
            .ToList();

        var movedDirectories = _directories
            .Where(d => d.StartsWith(sourceKey + "/", StringComparison.Ordinal))
            .ToList();

        foreach (var file in movedFiles)
        {
            _files.Remove(file.Key);
        }

        foreach (var directory in movedDirectories)
        {
            _directories.Remove(directory);
        }

        _directories.Remove(sourceKey);
        EnsureDirectory(targetKey);

        foreach (var file in movedFiles)
        {
            _files[targetKey + file.Key[sourceKey.Length..]] = file.Value;
        }

        foreach (var directory in movedDirectories)
        {
            _directories.Add(targetKey + directory[sourceKey.Length..]);
        }

        return ValueTask.FromResult(new MoveResult { Succeeded = true, UsedAtomicReplace = false });
    }

    public ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (RecycleFailure is not null)
        {
            throw RecycleFailure;
        }

        if (!TryGet(source, out var file))
        {
            throw new EndpointException(EndpointErrorKind.NotFound, $"文件不存在: {source}", source);
        }

        if (RecycleCapacityBytes > 0 && RecycleUsedBytes + file.Content.Length > RecycleCapacityBytes)
        {
            throw new EndpointException(EndpointErrorKind.OutOfSpace, "回收区空间不足（注入）。", source);
        }

        RecycleUsedBytes += file.Content.Length;
        _recycle[recyclePath.Value] = new FakeRecycleEntry
        {
            Content = file.Content,
            Kind = EntryKind.File,
        };

        _files.Remove(Key(source));
        LastRecyclePath = recyclePath.Value;
        return ValueTask.FromResult(new MoveResult { Succeeded = true, UsedAtomicReplace = false });
    }

    public ValueTask<MoveResult> MoveFromRecycleAsync(RecyclePath recyclePath, RelativePath target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!_recycle.TryGetValue(recyclePath.Value, out var entry))
        {
            return ValueTask.FromResult(new MoveResult
            {
                Succeeded = false,
                UsedAtomicReplace = false,
                ErrorKind = EndpointErrorKind.NotFound,
                ErrorMessage = $"回收区里找不到旧版本：{recyclePath}",
            });
        }

        if (_files.ContainsKey(Key(target)))
        {
            return ValueTask.FromResult(new MoveResult
            {
                Succeeded = false,
                UsedAtomicReplace = false,
                ErrorKind = EndpointErrorKind.PermanentIo,
                ErrorMessage = "正式路径已被占用，拒绝覆盖。",
            });
        }

        RecycleUsedBytes -= entry.Content.Length;
        _recycle.Remove(recyclePath.Value);
        _files[Key(target)] = new FakeFile { Content = entry.Content };
        return ValueTask.FromResult(new MoveResult { Succeeded = true, UsedAtomicReplace = false });
    }

    public ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct)
    {
        if (!_recycle.TryGetValue(recyclePath.Value, out var entry))
        {
            return ValueTask.FromResult<FileMetadata?>(null);
        }

        return ValueTask.FromResult<FileMetadata?>(new FileMetadata
        {
            Path = RelativePath.Root,
            Kind = entry.Kind,
            Length = entry.Kind == EntryKind.Directory ? 0 : entry.Content.Length,
            LastWriteTimeUtc = entry.CreatedAtUtc,
            Attributes = entry.Kind == EntryKind.Directory ? FileAttributes.Directory : FileAttributes.Normal,
            FileId = null,
        });
    }

    public ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (!_recycle.TryGetValue(recyclePath.Value, out var entry) || entry.Kind != EntryKind.File)
        {
            throw new EndpointException(
                EndpointErrorKind.NotFound,
                $"回收区里找不到文件条目：{recyclePath}",
                RelativePath.Root);
        }

        return ValueTask.FromResult<Stream>(new MemoryStream(entry.Content, writable: false));
    }

    public ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (RecycleFailure is not null)
        {
            throw RecycleFailure;
        }

        if (_recycle.TryGetValue(recyclePath.Value, out var existing))
        {
            if (existing.Kind != EntryKind.Directory)
            {
                throw new EndpointException(
                    EndpointErrorKind.PermanentIo,
                    $"回收占位路径已被文件占用：{recyclePath}",
                    RelativePath.Root);
            }

            return ValueTask.CompletedTask;
        }

        _recycle[recyclePath.Value] = new FakeRecycleEntry
        {
            Content = [],
            Kind = EntryKind.Directory,
        };

        return ValueTask.CompletedTask;
    }

    public ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (DeleteEmptyDirectoryFailure is not null)
        {
            throw DeleteEmptyDirectoryFailure;
        }

        var key = Key(path);
        if (!_directories.Contains(key))
        {
            throw new EndpointException(EndpointErrorKind.NotFound, $"目录不存在: {path}", path);
        }

        // 非递归删除：非空目录必须失败，且内容不受影响。
        var hasChildren = _files.Keys.Any(k => k.StartsWith(key + "/", StringComparison.Ordinal))
            || _directories.Any(d => d.StartsWith(key + "/", StringComparison.Ordinal));

        if (hasChildren)
        {
            throw new EndpointException(EndpointErrorKind.PermanentIo, $"目录非空，拒绝删除: {path}", path);
        }

        _directories.Remove(key);
        return ValueTask.CompletedTask;
    }

    public ValueTask<MoveResult> MoveToQuarantineAsync(RelativePath source, QuarantinePath quarantinePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (QuarantineFailure is not null)
        {
            throw QuarantineFailure;
        }

        if (!TryGet(source, out var file))
        {
            throw new EndpointException(EndpointErrorKind.NotFound, $"文件不存在: {source}", source);
        }

        _quarantine[quarantinePath.Value] = new FakeRecycleEntry
        {
            Content = file.Content,
            Kind = EntryKind.File,
        };

        _files.Remove(Key(source));
        return ValueTask.FromResult(new MoveResult { Succeeded = true, UsedAtomicReplace = false });
    }

    public ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(UsageState);
    }

    public ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        if (_recycle.TryGetValue(recyclePath.Value, out var entry))
        {
            RecycleUsedBytes -= entry.Content.Length;
            _recycle.Remove(recyclePath.Value);
        }

        return ValueTask.CompletedTask;
    }

    public async IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // 按「由旧到新」返回（回收路径以 yyyyMMdd 日期桶开头，字典序即时间序）：
        // 保留策略的“最旧优先”清理依赖这个顺序。
        var ordered = _recycle.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToList();

        foreach (var pair in ordered)
        {
            ct.ThrowIfCancellationRequested();

            if (!RecyclePath.TryParse(pair.Key, out var path))
            {
                continue;
            }

            yield return new RecycleEntry
            {
                Path = path,
                Kind = pair.Value.Kind,
                Length = pair.Value.Kind == EntryKind.Directory ? 0 : pair.Value.Content.Length,
                CreatedAtUtc = pair.Value.CreatedAtUtc,
                OperationId = path.OperationId,
            };

            await Task.CompletedTask;
        }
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

    /// <summary>目录是否存在（<c>MoveDirectoryAsync</c> 的整棵搬要能验证到它）。</summary>
    public bool DirectoryExists(string relativePath) => _directories.Contains(Normalize(relativePath));

    /// <summary><c>MoveDirectoryAsync</c> 被真实调用过的次数（跑过多少次「一次搬一棵树」）。</summary>
    public int MoveDirectoryCallCount { get; private set; }

    /// <summary>回收区里是否存在条目。</summary>
    public bool RecycleExists(RecyclePath path) => _recycle.ContainsKey(path.Value);

    /// <summary>读取回收区里的文件内容。</summary>
    public byte[]? ReadRecycleFile(RecyclePath path) =>
        _recycle.TryGetValue(path.Value, out var entry) && entry.Kind == EntryKind.File ? entry.Content : null;

    /// <summary>回收区条目是否为空目录占位。</summary>
    public bool RecycleIsDirectory(RecyclePath path) =>
        _recycle.TryGetValue(path.Value, out var entry) && entry.Kind == EntryKind.Directory;

    /// <summary>回收区条目总数。</summary>
    public int RecycleCount => _recycle.Count;

    /// <summary>隔离区里是否存在条目。</summary>
    public bool QuarantineExists(QuarantinePath path) => _quarantine.ContainsKey(path.Value);

    /// <summary>读取隔离区里的文件内容。</summary>
    public byte[]? ReadQuarantineFile(QuarantinePath path) =>
        _quarantine.TryGetValue(path.Value, out var entry) && entry.Kind == EntryKind.File ? entry.Content : null;

    /// <summary>隔离区条目总数。</summary>
    public int QuarantineCount => _quarantine.Count;
}
