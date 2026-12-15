using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using FileSync.Abstractions.Endpoints;
using FileSync.Platform.Windows.Monitoring;
using FileSync.Platform.Windows.Native;
using Microsoft.Win32.SafeHandles;

namespace FileSync.Platform.Windows.Endpoints;

/// <summary>
/// 文件系统端点能力探测（阶段 0 技术验证）。
///
/// 目的：把"能不能依赖这个语义"变成可复现的观察结论，而不是假设。
/// 每项探测都在独立临时目录内进行，结束后清理。
/// 同时支持本地路径与 UNC/SMB 路径，两者的结论必须分别记录，不得互相外推。
/// </summary>
public sealed class EndpointCapabilityProbe
{
    private readonly string _probeRoot;
    private readonly bool _isRemote;
    private readonly string _serverName;
    private readonly string _shareName;
    private string _workDirectory = string.Empty;
    private bool _caseSensitive;
    private bool _atomicReplaceSupported;
    private bool _replaceOverClosedTargetWorks;
    private bool _replaceOverOpenTargetWorks;
    private bool _degradedCommitSupported;

    public EndpointCapabilityProbe(string probeRoot, INetworkDriveResolver? resolver = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(probeRoot);

        resolver ??= SystemNetworkDriveResolver.Instance;

        // 远端 = UNC **或** 网络映射盘。两者指向同一个 SMB 共享，语义必须一致：
        // 只认 UNC 的旧判定会把映射盘当本地卷（远端保护失效、卷身份判错）。
        _isRemote = WindowsPathIdentity.IsRemote(probeRoot, resolver);
        _probeRoot = WindowsPathIdentity.IsUnc(probeRoot) ? probeRoot.TrimEnd('\\') : Path.GetFullPath(probeRoot);

        if (_isRemote)
        {
            // 映射盘要还原成 UNC 才能拿到服务器/共享名：Z:\ → \\server\share。
            var uncRoot = WindowsPathIdentity.Canonicalize(_probeRoot, resolver);

            if (WindowsPathIdentity.IsUnc(uncRoot))
            {
                var parts = uncRoot[2..].Split('\\', 2);
                _serverName = parts[0];
                _shareName = parts.Length > 1 ? parts[1].Split('\\')[0] : string.Empty;
            }
            else
            {
                // 映射盘解析不出来（例如映射已经断开）：用盘符当身份，
                // 绝不能拿本地路径切前两个字符当服务器名。
                _serverName = WindowsPathIdentity.TryGetDriveRoot(_probeRoot, out var driveRoot)
                    ? driveRoot
                    : _probeRoot;
                _shareName = string.Empty;
            }
        }
        else
        {
            _serverName = string.Empty;
            _shareName = string.Empty;
        }
    }

    /// <summary>是否探测的是远端（SMB/UNC 或网络映射盘）端点。</summary>
    public bool IsRemote => _isRemote;

    public EndpointCapabilityReport Probe()
    {
        // 端点必须**已经存在且可访问**。探测不负责创建用户的目录：
        // 旧实现直接 CreateDirectory，把「路径写错」变成了「在 NAS 上静默建目录」。
        EnsureRootAccessible();

        _workDirectory = Path.Combine(_probeRoot, $"filesync-probe-{Guid.NewGuid():N}"[..24]);
        Directory.CreateDirectory(_workDirectory);

        var findings = new List<CapabilityFinding>();
        try
        {
            var probes = new List<Func<CapabilityFinding>>
            {
                ProbeAtomicCreate,
                ProbeReplaceWithClosedTarget,
                ProbeReplaceOverOpenTarget,
                ProbeReplaceOverNonSharingTarget,
                ProbeAtomicReplaceViaRenameInfoEx,
                ProbeDegradedCommitProtocol,
                ProbeSameDirectoryRename,
                ProbeEmptyDirectoryRecycle,
                ProbeFileLocking,
                ProbeFlushSemantics,
                ProbeTimestampPrecision,
                ProbeFileIdStability,
                ProbeCaseFolding,
                ProbeLongPath,
                ProbeAlternateDataStream,
                ProbeUsnJournal,
                ProbeChangeNotification,
            };

            foreach (var probe in probes)
            {
                findings.Add(RunSafely(probe));
            }
        }
        finally
        {
            TryCleanUp();
        }

        var volume = _isRemote
            ? (Root: _probeRoot, Name: $"{_serverName}\\{_shareName}", SerialNumber: 0u, FileSystemType: "SMB")
            : GetVolumeInformation(_probeRoot);

        return new EndpointCapabilityReport
        {
            ProbeRoot = _probeRoot,
            VolumeRoot = volume.Root,
            VolumeName = volume.Name,
            VolumeSerialNumber = volume.SerialNumber,
            FileSystemType = volume.FileSystemType,
            Kind = _isRemote ? EndpointKind.SmbUnc : EndpointKind.LocalNtfs,
            Findings = findings,
            Capabilities = DeriveCapabilities(findings),
            Unproven = BuildUnproven(),
            ProbedAtUtc = DateTimeOffset.UtcNow,
        };
    }

    private List<string> BuildUnproven()
    {
        var unproven = new List<string>
        {
            "掉电/崩溃后的真实持久化：FlushFileBuffers 成功不等于数据已落到稳定介质，需要断电或强制崩溃实验。",
            "文件 ID 在重启后是否仍然有效：本次探测只能验证同一进程内的重开、rename、copy 行为。",
            "服务端实现差异：即使探测的是 SMB，服务端换成 Samba 或 NAS 后语义仍可能不同，必须在每种服务端上单独探测。",
        };

        if (_isRemote)
        {
            unproven.Add("独占共享语义可能由本机 SMB 重定向器强制，而不是服务端强制；跨机器占用行为未验证。");
            unproven.Add("服务端断线、重连、缓存一致性与凭据失效路径未验证。");
        }

        return unproven;
    }

    /// <summary>
    /// 扩展长度路径。UNC 必须用 \\?\UNC\ 前缀，直接把 \\?\ 拼在 UNC 前面是无效路径。
    /// </summary>
    /// <summary>
    /// 确认探测根存在且可访问。
    ///
    /// 两步，顺序不能换：
    /// <list type="number">
    /// <item>先枚举一个条目。这一步失败会带上原始 Win32 错误码：
    /// 5 = 权限不足，3 = 路径不存在（本地卷）。用 <c>Directory.Exists</c> 代替会把这两种
    /// 故障混成一种（它对「不存在」和「没权限」一律返回 false），诊断就废了。</item>
    /// <item>再问一次「这个目录到底在不在」。Samba 上**枚举一个不存在的子目录会成功返回空**
    /// （WORKLOG §34.2 那个数据破坏 bug 的根因就是它）。旧实现在这里直接
    /// <c>CreateDirectory</c>，于是「路径写错」被悄悄变成「在 NAS 上建了个新目录」，
    /// 用户的文件被复制进一个谁也没打算用的地方。这一步把那种情况变成明确的
    /// 「路径不存在」诊断。</item>
    /// </list>
    /// </summary>
    private void EnsureRootAccessible()
    {
        try
        {
            using var enumerator = new DirectoryInfo(_probeRoot).EnumerateFileSystemInfos().GetEnumerator();
            enumerator.MoveNext();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 原样抛出：调用方要靠异常里的 Win32 错误码区分「不可写」与「路径不存在」。
            throw;
        }

        if (!Directory.Exists(_probeRoot))
        {
            if (File.Exists(_probeRoot))
            {
                throw new IOException($"端点路径不是目录：{_probeRoot}");
            }

            throw new DirectoryNotFoundException($"端点路径不存在：{_probeRoot}");
        }
    }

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

    private static CapabilityFinding RunSafely(Func<CapabilityFinding> probe)
    {
        try
        {
            return probe();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or Win32Exception)
        {
            return new CapabilityFinding
            {
                Name = probe.Method.Name,
                Support = CapabilitySupport.Inconclusive,
                Evidence = $"探测过程抛出 {ex.GetType().Name}: {ex.Message}",
                Conclusion = "本次探测未取得结论，该能力按不支持处理，直到有新的证据。",
            };
        }
    }

    // ---------------------------------------------------------------- 原子创建

    private CapabilityFinding ProbeAtomicCreate()
    {
        var path = Path.Combine(_workDirectory, "atomic-create.bin");
        var gate = new ManualResetEventSlim(false);
        var created = 0;
        var failures = new List<int>();

        void Worker()
        {
            gate.Wait();
            try
            {
                using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.WriteByte(0);
                Interlocked.Increment(ref created);
            }
            catch (IOException ex)
            {
                lock (failures)
                {
                    failures.Add(ex.HResult);
                }
            }
        }

        var threads = new List<Thread>();
        for (var i = 0; i < 2; i++)
        {
            var thread = new Thread(Worker);
            threads.Add(thread);
            thread.Start();
        }

        gate.Set();
        foreach (var thread in threads)
        {
            thread.Join();
        }

        var exclusive = created == 1 && failures.Count == 1;

        return new CapabilityFinding
        {
            Name = "原子创建（CREATE_NEW 不覆盖）",
            Support = exclusive ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = $"2 线程并发创建同一路径：成功 {created} 次，失败 {failures.Count} 次（HRESULT 0x{failures.FirstOrDefault():X8}）。",
            Conclusion = exclusive
                ? "CREATE_NEW 是原子的，可作为多客户端任务租约文件的创建原语。"
                : "并发创建未被独占，租约文件不可靠，必须退化为单客户端模式。",
        };
    }

    // ---------------------------------------------------------------- 原子替换

    private CapabilityFinding ProbeReplaceWithClosedTarget()
    {
        var target = Path.Combine(_workDirectory, "replace-target.txt");
        var temp = Path.Combine(_workDirectory, "replace-temp.txt");
        File.WriteAllText(target, "old-content");
        File.WriteAllText(temp, "new-content");

        string outcome;
        try
        {
            File.Move(temp, target, overwrite: true);
            outcome = "替换成功";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            outcome = $"替换被拒绝: {ex.GetType().Name}, HRESULT 0x{ex.HResult:X8}";
        }

        var replaced = outcome == "替换成功";
        var content = replaced ? File.ReadAllText(target) : "(未替换)";

        return new CapabilityFinding
        {
            Name = "替换语义（目标未被打开，File.Move overwrite）",
            Support = replaced ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = $"{outcome}；替换后目标内容 = '{content}'。",
            Conclusion = replaced
                ? "目标未被占用时，File.Move(overwrite) 可完成替换。这条路径不能证明原子性，只能证明可用。"
                : "连未占用的目标都无法替换，替换语义不可用，必须降级为『删除旧文件 + 重命名临时文件』并接受崩溃窗口。",
        };
    }

    private CapabilityFinding ProbeReplaceOverOpenTarget()
    {
        var target = Path.Combine(_workDirectory, "replace-open.txt");
        var temp = Path.Combine(_workDirectory, "replace-open-temp.txt");
        File.WriteAllText(target, "old-content");
        File.WriteAllText(temp, "new-content");

        using var handle = File.OpenHandle(
            target,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.None);

        string outcome;
        try
        {
            File.Move(temp, target, overwrite: true);
            outcome = "替换成功";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            outcome = $"替换被拒绝: {ex.GetType().Name}, HRESULT 0x{ex.HResult:X8}";
        }

        var blocked = outcome != "替换成功";

        return new CapabilityFinding
        {
            Name = "替换语义（目标被打开且共享 Delete，File.Move overwrite）",
            Support = blocked ? CapabilitySupport.Supported : CapabilitySupport.Partial,
            Evidence = outcome,
            Conclusion = blocked
                ? "MoveFileEx 的替换语义在目标被打开时失败，即使句柄已共享 Delete。提交路径不得依赖 File.Move(overwrite) 完成替换。"
                : "File.Move(overwrite) 可替换被打开的目标；仍需确认替换是否原子（见 FileRenameInfoEx 探测）。",
        };
    }

    private CapabilityFinding ProbeAtomicReplaceViaRenameInfoEx()
    {
        var scenarios = new List<ReplaceScenario>
        {
            RunReplaceScenario("目标未打开 + REPLACE_IF_EXISTS", targetOpen: false, WindowsNative.FileRenameFlagReplaceIfExists),
            RunReplaceScenario("目标已打开(共享 Delete) + REPLACE_IF_EXISTS", targetOpen: true, WindowsNative.FileRenameFlagReplaceIfExists),
            RunReplaceScenario("目标已打开(共享 Delete) + REPLACE_IF_EXISTS|POSIX", targetOpen: true, WindowsNative.FileRenameFlagReplaceIfExists | WindowsNative.FileRenameFlagPosixSemantics),
        };

        _replaceOverClosedTargetWorks = scenarios[0].Succeeded;
        _replaceOverOpenTargetWorks = scenarios[2].Succeeded && scenarios[2].Atomic;
        _atomicReplaceSupported = _replaceOverOpenTargetWorks;

        var evidence = string.Join("；", scenarios.Select(s => s.ToString()));

        var conclusion = _atomicReplaceSupported
            ? "FileRenameInfoEx 在目标被打开时仍可完成替换，且旧句柄读到完整旧内容、新读者读到完整新内容。提交临时文件→正式文件应使用该原语，不要用 File.Move(overwrite)。"
            : _replaceOverClosedTargetWorks
                ? "FileRenameInfoEx 只能替换未被打开的目标，无法在目标被打开时完成替换。提交路径必须降级为『保留旧版本 → 写入新文件 → 切换』，并在提交前复核目标现状。"
                : "FileRenameInfoEx 在本端点上完全不可用（连未被打开的目标也无法替换）。提交路径必须走降级协议：『旧版本移入回收区 → 新文件移入正式路径 → 复核』，并把崩溃窗口记为 RecoveryRequired。";

        return new CapabilityFinding
        {
            Name = "原子替换（SetFileInformationByHandle / FileRenameInfoEx）",
            Support = _atomicReplaceSupported ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = evidence,
            Conclusion = conclusion,
        };
    }

    private sealed record ReplaceScenario(string Label, bool Succeeded, bool Atomic, string Detail)
    {
        public override string ToString() => $"{Label}: {Detail}{(Atomic ? " → 原子替换成立" : string.Empty)}";
    }

    private ReplaceScenario RunReplaceScenario(string label, bool targetOpen, uint flags)
    {
        var id = Guid.NewGuid().ToString("N");
        var target = Path.Combine(_workDirectory, $"rex-{id}.txt");
        var temp = Path.Combine(_workDirectory, $"rex-{id}.tmp");
        File.WriteAllText(target, "old-content");
        File.WriteAllText(temp, "new-content");

        SafeFileHandle? targetHandle = null;
        try
        {
            if (targetOpen)
            {
                targetHandle = File.OpenHandle(
                    target,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete,
                    FileOptions.None);
            }

            string viaSourceHandle;
            using (var sourceHandle = WindowsNative.CreateFileW(
                temp,
                WindowsNative.Delete | WindowsNative.FileReadData,
                WindowsNative.FileShareRead | WindowsNative.FileShareWrite | WindowsNative.FileShareDelete,
                IntPtr.Zero,
                WindowsNative.OpenExisting,
                WindowsNative.FileAttributeNormal,
                IntPtr.Zero))
            {
                if (sourceHandle.IsInvalid)
                {
                    return new ReplaceScenario(label, false, false, $"无法以 DELETE 权限打开源文件, Win32 错误 {Marshal.GetLastWin32Error()}");
                }

                if (!WindowsNative.TryRenameEx(sourceHandle, target, flags, out var error))
                {
                    return new ReplaceScenario(label, false, false, $"失败, Win32 错误 {error}");
                }

                viaSourceHandle = ReadThroughHandle(sourceHandle);
            }

            // 源句柄必须先释放：它带着 DELETE 权限，若仍持有，后续按 FileShare.Read 打开目标会触发共享冲突。
            var viaNewOpen = File.ReadAllText(target);
            var viaOldHandle = targetHandle is null ? "(无旧句柄)" : ReadThroughHandle(targetHandle);

            var atomic = viaNewOpen == "new-content"
                && viaSourceHandle == "new-content"
                && (targetHandle is null || viaOldHandle == "old-content");

            var detail = $"成功, 源句柄读到 '{viaSourceHandle}', 新开读到 '{viaNewOpen}', 旧句柄读到 '{viaOldHandle}'";
            return new ReplaceScenario(label, true, atomic, detail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new ReplaceScenario(label, false, false, $"异常 {ex.GetType().Name}, HRESULT 0x{ex.HResult:X8}");
        }
        finally
        {
            targetHandle?.Dispose();
        }
    }

    private static string ReadThroughHandle(SafeFileHandle handle)
    {
        using var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
        stream.Seek(0, SeekOrigin.Begin);
        return new StreamReader(stream).ReadToEnd();
    }

    private CapabilityFinding ProbeReplaceOverNonSharingTarget()
    {
        var target = Path.Combine(_workDirectory, "replace-blocked.txt");
        var temp = Path.Combine(_workDirectory, "replace-blocked-temp.txt");
        File.WriteAllText(target, "old-content");
        File.WriteAllText(temp, "new-content");

        using var handle = File.OpenHandle(
            target,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            FileOptions.None);

        string outcome;
        try
        {
            File.Move(temp, target, overwrite: true);
            outcome = "替换成功";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            outcome = $"替换被拒绝: {ex.GetType().Name}, HRESULT 0x{ex.HResult:X8}";
        }

        var blocked = outcome != "替换成功";
        var sharingViolation = outcome.Contains("0x80070020", StringComparison.Ordinal);

        return new CapabilityFinding
        {
            Name = "非 POSIX 替换语义（目标被独占打开时）",
            Support = blocked ? CapabilitySupport.Supported : CapabilitySupport.Partial,
            Evidence = $"目标以 FileShare.Read（未共享 Delete）打开时执行替换：{outcome}；替换后目标仍存在={File.Exists(target)}。",
            Conclusion = blocked
                ? $"本端点是非 POSIX 语义：目标被其他进程打开且未共享 Delete 时替换失败{(sharingViolation ? "（共享冲突）" : string.Empty)}。Executor 必须把共享冲突视为可重试错误，不得解释为删除或数据丢失。"
                : "替换在目标被独占打开时仍然成功，符合 POSIX 语义；仍需把共享冲突当作可重试错误以兼容 NAS。",
        };
    }

    // ---------------------------------------------------------------- 重命名

    private CapabilityFinding ProbeDegradedCommitProtocol()
    {
        var trash = Path.Combine(_workDirectory, "trash");
        Directory.CreateDirectory(trash);

        var target = Path.Combine(_workDirectory, "degraded-target.txt");
        var temp = Path.Combine(_workDirectory, "degraded-temp.txt");
        File.WriteAllText(target, "old-content");
        File.WriteAllText(temp, "new-content");

        var steps = new List<string>();
        var oldVersionPreserved = false;
        var targetHoldsNewContent = false;

        try
        {
            // 步骤一：旧版本移入回收区（跨目录移动，同卷）。
            var preserved = Path.Combine(trash, "old-version.bin");
            File.Move(target, preserved);
            steps.Add($"旧版本移入回收区=成功");

            // 步骤二：新文件移入正式路径（目标此时不存在，不覆盖式移动）。
            File.Move(temp, target);
            steps.Add("新文件移入正式路径=成功");

            oldVersionPreserved = File.Exists(preserved)
                && File.ReadAllText(preserved) == "old-content";
            targetHoldsNewContent = File.Exists(target)
                && File.ReadAllText(target) == "new-content";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            steps.Add($"中断: {ex.GetType().Name}, HRESULT 0x{ex.HResult:X8}");
        }

        var workable = oldVersionPreserved && targetHoldsNewContent;
        _degradedCommitSupported = workable;

        return new CapabilityFinding
        {
            Name = "降级提交协议（旧版本移入回收区 → 新文件移入正式路径 → 复核）",
            Support = workable ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = string.Join("；", steps)
                + $"；旧版本仍在回收区={oldVersionPreserved}；正式路径内容为新版本={targetHoldsNewContent}。",
            Conclusion = workable
                ? "降级协议在本端点可执行：旧版本通过移动（不是删除）保留在回收区，新文件移入正式路径后复核内容成立。步骤一与步骤二之间存在『正式路径暂时不存在』的崩溃窗口，Executor 必须先持久化 CommitIntent（含 OperationId）再执行步骤一，崩溃后依据 OperationId 决定重放新版本或回滚旧版本。"
                : "降级协议在本端点不可执行，旧版本可能无法安全保留。此时不得自动覆盖，必须拒绝覆盖并要求用户处理。",
        };
    }

    private CapabilityFinding ProbeSameDirectoryRename()
    {
        var source = Path.Combine(_workDirectory, "rename-source.txt");
        var target = Path.Combine(_workDirectory, "rename-target.txt");
        File.WriteAllText(source, "payload");

        using var handle = File.OpenHandle(
            source,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.None);

        var idBefore = ReadFileId(handle);
        File.Move(source, target);
        var idAfter = ReadFileId(handle);

        var renamed = !File.Exists(source) && File.Exists(target);
        var idStable = idBefore is not null && idAfter is not null && idBefore.Value == idAfter.Value;

        return new CapabilityFinding
        {
            Name = "同目录重命名（句柄保持打开）",
            Support = renamed ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = $"重命名成功={renamed}；句柄上的文件 ID 变化前={idBefore?.ToString() ?? "n/a"}，变化后={idAfter?.ToString() ?? "n/a"}，保持一致={idStable}。",
            Conclusion = renamed && idStable
                ? "同目录重命名原子且不改变文件 ID。重命名检测可以使用稳定文件 ID 作为第一判据。"
                : "同目录重命名不满足原子性或文件 ID 稳定性，重命名检测必须降级为指纹配对并接受歧义。",
        };
    }

    /// <summary>
    /// 探测“仅空目录移入回收区”语义：非递归删除空目录必须成功，
    /// 非空目录必须被拒绝且**内容不受影响**。
    /// </summary>
    private CapabilityFinding ProbeEmptyDirectoryRecycle()
    {
        var emptyDirectory = Path.Combine(_workDirectory, "empty-dir");
        var nonEmptyDirectory = Path.Combine(_workDirectory, "non-empty-dir");
        var keepFile = Path.Combine(nonEmptyDirectory, "keep.txt");

        Directory.CreateDirectory(emptyDirectory);
        Directory.CreateDirectory(nonEmptyDirectory);
        File.WriteAllText(keepFile, "payload");

        var emptyRemoved = false;
        var nonEmptyRejected = false;
        var contentIntact = false;

        try
        {
            Directory.Delete(emptyDirectory, recursive: false);
            emptyRemoved = !Directory.Exists(emptyDirectory);
        }
        catch (IOException)
        {
            emptyRemoved = false;
        }
        catch (UnauthorizedAccessException)
        {
            emptyRemoved = false;
        }

        try
        {
            Directory.Delete(nonEmptyDirectory, recursive: false);
        }
        catch (IOException)
        {
            nonEmptyRejected = true;
        }
        catch (UnauthorizedAccessException)
        {
            nonEmptyRejected = true;
        }

        contentIntact = File.Exists(keepFile);

        var supported = emptyRemoved && nonEmptyRejected && contentIntact;

        return new CapabilityFinding
        {
            Name = "仅空目录移入回收区（非递归删除）",
            Support = supported ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = $"空目录非递归删除成功={emptyRemoved}；非空目录被拒绝={nonEmptyRejected}；非空目录内容未受影响={contentIntact}。",
            Conclusion = supported
                ? "端点可以提供“仅空目录”语义：目录删除必须先确认目录为空，再用非递归删除；非空目录一律拒绝，不得递归删除。"
                : "端点无法保证“仅空目录”语义：不得自动删除目录，也不得用递归删除降级，只能报告人工处理。",
        };
    }

    // ---------------------------------------------------------------- 文件锁

    private CapabilityFinding ProbeFileLocking()
    {
        var path = Path.Combine(_workDirectory, "locked.bin");
        File.WriteAllText(path, "payload");

        using var exclusive = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None,
            FileOptions.None);

        string outcome;
        try
        {
            using var second = File.OpenHandle(
                path,
                FileMode.Open,
                FileAccess.ReadWrite,
                FileShare.None,
                FileOptions.None);
            outcome = "第二次独占打开成功";
        }
        catch (IOException ex)
        {
            outcome = $"第二次独占打开被拒绝: HRESULT 0x{ex.HResult:X8}";
        }

        var locked = outcome.Contains("0x80070020", StringComparison.Ordinal)
            || outcome.Contains("被拒绝", StringComparison.Ordinal);

        return new CapabilityFinding
        {
            Name = "文件锁 / 独占共享",
            Support = locked ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = outcome,
            Conclusion = locked
                ? "独占共享语义可用。文件被占用时应报告 SharingViolation 并退避重试，绝不可当作『文件不存在』或删除依据。"
                : "独占共享语义不可用，占用检测不可靠，必须依赖内容指纹复核而非句柄占用。",
        };
    }

    // ---------------------------------------------------------------- Flush

    private CapabilityFinding ProbeFlushSemantics()
    {
        var path = Path.Combine(_workDirectory, "flush.bin");
        var payload = new byte[64 * 1024];
        Array.Fill(payload, (byte)0xAB);

        using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            stream.Write(payload);
            stream.Flush(flushToDisk: true);
        }

        using var handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.None);

        var flushed = WindowsNative.FlushFileBuffers(handle);
        var error = Marshal.GetLastWin32Error();

        return new CapabilityFinding
        {
            Name = "Flush / WriteThrough 可用性",
            Support = flushed ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = $"FlushFileBuffers 返回 {flushed}（Win32 错误码 {error}）；FileOptions.WriteThrough 打开成功。",
            Conclusion = flushed
                ? "FlushFileBuffers 与 WriteThrough 可用且返回成功。但这不能作为掉电持久化的证明（见 Unproven）；提交后仍必须依赖内容复核。"
                : "Flush 不可用或失败，提交路径必须降级为『写入后重读校验』，并把 Flush 失败记为可重试错误。",
        };
    }

    // ---------------------------------------------------------------- 时间戳精度

    private CapabilityFinding ProbeTimestampPrecision()
    {
        var path = Path.Combine(_workDirectory, "timestamp.txt");
        File.WriteAllText(path, "x");

        var requested = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1_234_567);
        File.SetLastWriteTimeUtc(path, requested);
        var readBack = File.GetLastWriteTimeUtc(path);
        var deltaNanoseconds = Math.Abs((readBack - requested).Ticks) * 100;

        var writePath = Path.Combine(_workDirectory, "timestamp-write.txt");
        var before = DateTime.UtcNow;
        File.WriteAllText(writePath, "y");
        var after = DateTime.UtcNow;
        var observed = File.GetLastWriteTimeUtc(writePath);

        var skewMilliseconds = (observed - before).TotalMilliseconds;
        var withinWindow = observed >= before && observed <= after;

        var precise = deltaNanoseconds == 0;

        return new CapabilityFinding
        {
            Name = "时间戳精度",
            Support = precise ? CapabilitySupport.Supported : CapabilitySupport.Partial,
            Evidence =
                $"写入并回读 mtime，偏差 {deltaNanoseconds} ns（存储粒度判定依据）；" +
                $"写入时观测到 mtime 相对写入前偏移 {skewMilliseconds:F3} ms，落在写入窗口内={withinWindow}（该偏移受系统时钟与文件系统时间源影响，不作为存储粒度依据）。",
            Conclusion = precise
                ? "mtime 以 100ns 粒度存储。可用于元数据快速筛选，但按总览 §9 不得据此断言内容未变：时间戳差异不代表内容变化。"
                : "mtime 精度低于 100ns，只能作为提示；内容判定必须依赖完整指纹。",
        };
    }

    // ---------------------------------------------------------------- 文件 ID

    private CapabilityFinding ProbeFileIdStability()
    {
        var path = Path.Combine(_workDirectory, "fileid.txt");
        File.WriteAllText(path, "x");

        var idFirst = ReadFileId(path);
        var idSecond = ReadFileId(path);

        var renamed = path + ".renamed";
        File.Move(path, renamed);
        var idAfterRename = ReadFileId(renamed);

        var copy = path + ".copy";
        File.Copy(renamed, copy);
        var idAfterCopy = ReadFileId(copy);

        var stableAcrossReopen = idFirst is not null && idFirst == idSecond;
        var stableAcrossRename = idAfterRename is not null && idAfterRename == idFirst;
        var distinctAfterCopy = idAfterCopy is not null && idAfterCopy != idAfterRename;

        return new CapabilityFinding
        {
            Name = "文件 ID 稳定性",
            Support = stableAcrossReopen && stableAcrossRename && distinctAfterCopy
                ? CapabilitySupport.Supported
                : CapabilitySupport.Partial,
            Evidence = $"首次读取={idFirst?.ToString() ?? "n/a"}；重新打开={idSecond?.ToString() ?? "n/a"}；重命名后={idAfterRename?.ToString() ?? "n/a"}；复制后={idAfterCopy?.ToString() ?? "n/a"}。",
            Conclusion = stableAcrossReopen && stableAcrossRename && distinctAfterCopy
                ? "文件 ID 在重开与重命名后稳定、复制后改变。可作为重命名检测的第一判据，但必须处理硬链接、卷迁移与 ID 重用边界。"
                : "文件 ID 语义不稳定，重命名检测只能降级为完整指纹 + 辅助信息，且相同内容出现多个候选时不得自动配对。",
        };
    }

    // ---------------------------------------------------------------- 大小写

    private CapabilityFinding ProbeCaseFolding()
    {
        var directory = Path.Combine(_workDirectory, "case");
        Directory.CreateDirectory(directory);

        var created = Path.Combine(directory, "CaseProbe.TXT");
        File.WriteAllText(created, "x");

        var lowerResolved = File.Exists(Path.Combine(directory, "caseprobe.txt"));

        // 用不同大小写再写一次：如果卷大小写不敏感，写入的是同一个文件，原文件内容被覆盖。
        File.WriteAllText(Path.Combine(directory, "caseprobe.txt"), "y");

        var originalContent = File.ReadAllText(created);
        var listed = Directory.GetFiles(directory).Select(Path.GetFileName).ToArray();
        var singleFile = listed.Length == 1;
        var caseInsensitive = lowerResolved && singleFile && originalContent == "y";
        _caseSensitive = !caseInsensitive;

        return new CapabilityFinding
        {
            Name = "大小写折叠行为",
            Support = caseInsensitive ? CapabilitySupport.Supported : CapabilitySupport.Partial,
            Evidence = $"创建 'CaseProbe.TXT' 后小写路径可解析={lowerResolved}；用 'caseprobe.txt' 写入 'y' 后原文件内容='{originalContent}'；目录内文件数={listed.Length}，枚举结果 {string.Join(", ", listed)}。",
            Conclusion = caseInsensitive
                ? "卷大小写不敏感：不同大小写命中同一个文件。路径比较必须使用端点声明的规则，禁止全局 OrdinalIgnoreCase；扫描发现大小写折叠冲突时必须停止该子树自动写入。"
                : "卷大小写敏感或存在按目录的大小写敏感标志：不同大小写是不同文件。仍必须使用端点声明的比较规则。",
        };
    }

    // ---------------------------------------------------------------- 长路径

    private CapabilityFinding ProbeLongPath()
    {
        var deep = _workDirectory;
        var segment = new string('n', 60);
        for (var i = 0; i < 6; i++)
        {
            deep = Path.Combine(deep, $"seg{i:D2}-{segment}");
            Directory.CreateDirectory(deep);
        }

        var longPath = Path.Combine(deep, "leaf.txt");
        var length = longPath.Length;
        var beyondMaxPath = length > 260;

        var managedWrite = "未执行";
        try
        {
            File.WriteAllText(longPath, "x");
            managedWrite = File.Exists(longPath) ? "成功" : "写入后不可见";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            managedWrite = $"失败: {ex.GetType().Name}, HRESULT 0x{ex.HResult:X8}";
        }

        var nativeWithoutPrefix = ProbeNativeCreate(longPath);
        var nativeWithPrefix = ProbeNativeCreate(ToExtendedPath(longPath));

        var managedOk = managedWrite == "成功";

        return new CapabilityFinding
        {
            Name = "长路径（> MAX_PATH）",
            Support = managedOk ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = $"构造路径长度 {length} 字符（>260={beyondMaxPath}）；托管 API 写入：{managedWrite}；原生 CreateFile 无前缀：{nativeWithoutPrefix}；原生 CreateFile 带 \\\\?\\ 前缀：{nativeWithPrefix}。",
            Conclusion = managedOk
                ? $".NET 8 在 Windows 上走扩展长度路径，托管 API 不受 MAX_PATH 限制。原生调用（CreateFileW 等）必须自行加 {(WindowsPathIdentity.IsUnc(_probeRoot) ? @"\\?\UNC\" : @"\\?\\")} 前缀，否则长路径会失败。"
                : "长路径写入失败，所有路径操作必须显式处理超长名称并给出可读错误。",
        };
    }

    private static string ProbeNativeCreate(string path)
    {
        using var handle = WindowsNative.CreateFileW(
            path,
            WindowsNative.FileReadAttributes,
            WindowsNative.FileShareRead | WindowsNative.FileShareWrite | WindowsNative.FileShareDelete,
            IntPtr.Zero,
            WindowsNative.OpenExisting,
            WindowsNative.FileAttributeNormal,
            IntPtr.Zero);

        if (!handle.IsInvalid)
        {
            return "成功";
        }

        var error = Marshal.GetLastWin32Error();
        return $"失败: Win32 错误 {error}";
    }

    // ---------------------------------------------------------------- ADS

    private CapabilityFinding ProbeAlternateDataStream()
    {
        var path = Path.Combine(_workDirectory, "ads.txt");
        File.WriteAllText(path, "main");

        var stream = path + ":filesync-probe";
        string outcome;
        try
        {
            File.WriteAllText(stream, "sidecar");
            outcome = File.Exists(stream) ? "写入成功且可读回" : "写入后不可见";
        }
        catch (IOException ex)
        {
            outcome = $"写入失败: HRESULT 0x{ex.HResult:X8}";
        }

        var supported = outcome.StartsWith("写入成功", StringComparison.Ordinal);

        return new CapabilityFinding
        {
            Name = "备用数据流（ADS）",
            Support = supported ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = outcome,
            Conclusion = supported
                ? "本端点支持备用数据流。同步必须显式排除 ADS 或单独建模，否则目标端可能无法表达该条目。"
                : "端点不支持 ADS，同步时无需处理隐藏数据流。",
        };
    }

    // ---------------------------------------------------------------- USN

    private CapabilityFinding ProbeUsnJournal()
    {
        if (_isRemote)
        {
            return new CapabilityFinding
            {
                Name = "USN Journal 可用性",
                Support = CapabilitySupport.Unsupported,
                Evidence = $"端点为 UNC/SMB（{_serverName}\\{_shareName}），不存在本地 NTFS USN Journal。",
                Conclusion = "SMB 端点没有可依赖的持久变化日志。扫描必须完整遍历子树，禁止凭目录 mtime/条目数跳过内容审计。",
            };
        }

        var observations = new List<string>();
        var anySupported = false;

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
            {
                continue;
            }

            var root = drive.RootDirectory.FullName;
            var devicePath = @"\\.\" + root.TrimEnd('\\');
            var status = ReadUsnJournal(devicePath, out var detail);
            observations.Add($"{root} → {status}（{detail}）");

            if (status.StartsWith("可用", StringComparison.Ordinal))
            {
                anySupported = true;
            }
        }

        if (observations.Count == 0)
        {
            return new CapabilityFinding
            {
                Name = "USN Journal 可用性",
                Support = CapabilitySupport.Inconclusive,
                Evidence = "本机没有可用的固定卷。",
                Conclusion = "无法验证 USN，扫描必须完整遍历子树。",
            };
        }

        return new CapabilityFinding
        {
            Name = "USN Journal 可用性",
            Support = anySupported ? CapabilitySupport.Supported : CapabilitySupport.Unsupported,
            Evidence = string.Join("；", observations),
            Conclusion = anySupported
                ? "至少一个固定卷的 USN Journal 可读，可用于本地 NTFS 增量加速。但 JournalId 与 NextUsn 必须与 VolumeId 绑定校验；Journal 变化、NextUsn 越界、读取失败或权限降级时必须丢弃增量可信度并触发全量对账。"
                : "本机所有固定卷的 USN 读取都失败（可能是当前权限不足，也可能是卷不支持）。无论原因，扫描必须完整遍历子树，禁止凭目录 mtime/条目数跳过内容审计。",
        };
    }

    private static string ReadUsnJournal(string devicePath, out string detail)
    {
        using var handle = WindowsNative.CreateFileW(
            devicePath,
            WindowsNative.FileReadAttributes,
            WindowsNative.FileShareRead | WindowsNative.FileShareWrite | WindowsNative.FileShareDelete,
            IntPtr.Zero,
            WindowsNative.OpenExisting,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
        {
            var openError = Marshal.GetLastWin32Error();
            detail = $"打开卷设备失败，Win32 错误 {openError}";
            return "不可用";
        }

        var buffer = Marshal.AllocHGlobal(128);
        try
        {
            var ok = WindowsNative.DeviceIoControl(
                handle,
                WindowsNative.FsctlReadUsnJournal,
                IntPtr.Zero,
                0,
                buffer,
                128,
                out _,
                IntPtr.Zero);

            if (!ok)
            {
                var error = Marshal.GetLastWin32Error();
                detail = $"FSCTL_READ_USN_JOURNAL 失败，Win32 错误 {error}";
                return "不可用";
            }

            var data = Marshal.PtrToStructure<WindowsNative.UsnJournalDataV2>(buffer);
            detail =
                $"JournalId=0x{data.UsnJournalId:X16}，FirstUsn={data.FirstUsn}，NextUsn={data.NextUsn}，" +
                $"LowestValidUsn={data.LowestValidUsn}，MaxUsn={data.MaxUsn}，MaximumSize={data.MaximumSize} 字节，" +
                $"记录版本 {data.MinRecordVersion}..{data.MaxRecordVersion}";
            return "可用";
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // ---------------------------------------------------------------- 变化通知

    /// <summary>
    /// 变化通知能力（SMB Change Notification / 本地目录通知）。
    ///
    /// 探测方式：**真的去改一个文件，看通知能不能到**。
    /// <list type="number">
    /// <item>在探测工作目录里挂上监视；</item>
    /// <item>在本目录建一个文件 → 应当收到通知（证明“能拿到提示”）；</item>
    /// <item>在子目录里建一个文件 → 应当收到**带子目录前缀**的通知（证明“递归可用”）。</item>
    /// </list>
    ///
    /// 为什么递归单独验：<c>bWatchSubtree</c> 对远端目录**不是协议保证**，
    /// 有的服务端会静默忽略它 —— 那样就变成“只盯着顶层目录、看起来在监控”。
    /// 递归不可用不降级为「不支持」：本目录的通知仍然有价值，
    /// 但必须在证据里说清楚覆盖范围（漏掉的靠周期对账兜底）。
    /// </summary>
    private CapabilityFinding ProbeChangeNotification()
    {
        const string findingName = "变化通知（SMB Change Notification / 目录通知）";

        var subDirectory = Path.Combine(_workDirectory, "cn-sub");
        Directory.CreateDirectory(subDirectory);

        const string directName = "cn-direct.txt";
        const string deepName = "cn-deep.txt";

        using var watcher = new DirectoryChangeWatcher(
            _workDirectory,
            includeSubdirectories: true,
            DefaultChangeNotifyFilter,
            ChangeNotificationBufferSize);

        SafeFileHandle handle;
        try
        {
            handle = watcher.OpenDirectory();
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException)
        {
            var error = ex is Win32Exception win32 ? win32.NativeErrorCode : 0;

            return new CapabilityFinding
            {
                Name = findingName,
                Support = CapabilitySupport.Unsupported,
                Evidence = $"挂监视失败（Win32 错误 {error}）：{ex.Message}",
                Conclusion = "本端点拿不到变化通知：只能靠周期对账触发扫描（功能等价，只是更慢）。",
            };
        }

        var received = new List<DirectoryChangeEntry>();
        var gate = new object();
        var armed = new ManualResetEventSlim(false);

        using var cts = new CancellationTokenSource();

        var thread = new Thread(() =>
        {
            watcher.Watch(
                handle,
                cts.Token,
                entries =>
                {
                    lock (gate)
                    {
                        received.AddRange(entries);
                    }
                },
                _ => { },
                () => armed.Set(),
                out _);
        })
        {
            IsBackground = true,
            Name = "capability-probe-cn",
        };

        thread.Start();

        try
        {
            // 等到监视**真的挂上**再改文件：否则那个变化必然被漏掉，
            // 探测就会把「时序不对」误报成「服务端不支持变化通知」。
            armed.Wait(TimeSpan.FromSeconds(ChangeNotificationTimeoutSeconds));

            File.WriteAllText(Path.Combine(_workDirectory, directName), "probe");
            File.WriteAllText(Path.Combine(subDirectory, deepName), "probe");

            var deadline = DateTime.UtcNow.AddSeconds(ChangeNotificationTimeoutSeconds);

            while (DateTime.UtcNow < deadline)
            {
                lock (gate)
                {
                    if (HasDirect(received, directName) && HasDeep(received, deepName))
                    {
                        break;
                    }
                }

                Thread.Sleep(50);
            }
        }
        finally
        {
            cts.Cancel();
            thread.Join(TimeSpan.FromSeconds(5));
            handle.Dispose();
        }

        List<DirectoryChangeEntry> snapshot;
        lock (gate)
        {
            snapshot = received.ToList();
        }

        var direct = HasDirect(snapshot, directName);
        var deep = HasDeep(snapshot, deepName);

        var evidence =
            $"本目录变化通知={(direct ? "收到" : "未收到")}，子目录变化通知={(deep ? "收到" : "未收到")}"
            + $"（共收到 {snapshot.Count} 条通知，探测根 {_probeRoot}）";

        if (!direct)
        {
            return new CapabilityFinding
            {
                Name = findingName,
                Support = CapabilitySupport.Unsupported,
                Evidence = evidence,
                Conclusion = "本端点拿不到变化通知：只能靠周期对账触发扫描（功能等价，只是更慢）。",
            };
        }

        return new CapabilityFinding
        {
            Name = findingName,
            Support = CapabilitySupport.Supported,
            Evidence = evidence,
            Conclusion = deep
                ? "本端点能提供变化通知（含子目录递归）。通知只是提示：服务端可能不投递、可能合并、可能丢，"
                    + "所以一致性一律靠周期对账与内容审计，不许用“没有通知”推断“没有变化”。"
                : "本端点能提供变化通知，但**只覆盖被监视目录本身**（服务端不支持递归通知）。"
                    + "子目录里的变化收不到，靠周期对账兜底；不得把“顶层没通知”当成“整棵树没变化”。",
        };
    }

    private static bool HasDirect(List<DirectoryChangeEntry> entries, string name) =>
        entries.Any(entry => string.Equals(entry.Name, name, StringComparison.Ordinal));

    private static bool HasDeep(List<DirectoryChangeEntry> entries, string name) =>
        entries.Any(entry => entry.Name.EndsWith(name, StringComparison.Ordinal)
            && entry.Name.Contains('\\', StringComparison.Ordinal));

    /// <summary>变化通知探测的超时（秒）。服务端不支持时会等满这个时间。</summary>
    private const int ChangeNotificationTimeoutSeconds = 5;

    /// <summary>变化通知的内核缓冲大小（字节）。</summary>
    private const int ChangeNotificationBufferSize = 64 * 1024;

    /// <summary>变化通知的过滤位：文件名、目录名、大小、最后写入时间、创建时间。</summary>
    private const uint DefaultChangeNotifyFilter =
        WindowsNative.FileNotifyChangeFileName
        | WindowsNative.FileNotifyChangeDirName
        | WindowsNative.FileNotifyChangeSize
        | WindowsNative.FileNotifyChangeLastWrite
        | WindowsNative.FileNotifyChangeCreation;

    // ---------------------------------------------------------------- 辅助

    private static (ulong VolumeSerial, ulong FileIndex)? ReadFileId(string path)
    {
        using var handle = File.OpenHandle(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.None);

        return ReadFileId(handle);
    }

    private static (ulong VolumeSerial, ulong FileIndex)? ReadFileId(SafeFileHandle handle)
    {
        if (!WindowsNative.GetFileInformationByHandle(handle, out var info))
        {
            return null;
        }

        var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        return (info.VolumeSerialNumber, index);
    }

    private static (string Root, string Name, uint SerialNumber, string FileSystemType) GetVolumeInformation(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path)) ?? string.Empty;
        var volumeName = new StringBuilder(261);
        var fileSystemName = new StringBuilder(261);

        var ok = WindowsNative.GetVolumeInformationW(
            root,
            volumeName,
            (uint)volumeName.Capacity,
            out var serialNumber,
            out _,
            out _,
            fileSystemName,
            (uint)fileSystemName.Capacity);

        return (
            root,
            ok ? volumeName.ToString() : string.Empty,
            serialNumber,
            ok ? fileSystemName.ToString() : "Unknown");
    }

    private EndpointCapabilities DeriveCapabilities(IReadOnlyList<CapabilityFinding> findings)
    {
        var capabilities = EndpointCapabilities.None;

        if (IsSupported(findings, "原子创建（CREATE_NEW 不覆盖）"))
        {
            capabilities |= EndpointCapabilities.AtomicCreate | EndpointCapabilities.ReliableLease;
        }

        if (IsSupported(findings, "同目录重命名（句柄保持打开）"))
        {
            capabilities |= EndpointCapabilities.SameDirectoryRename;
        }

        if (_atomicReplaceSupported)
        {
            capabilities |= EndpointCapabilities.AtomicReplace;
        }

        if (_degradedCommitSupported)
        {
            capabilities |= EndpointCapabilities.RecycleBin;
        }

        if (IsSupported(findings, "仅空目录移入回收区（非递归删除）"))
        {
            capabilities |= EndpointCapabilities.EmptyDirectoryRecycle;
        }

        if (IsSupported(findings, "文件 ID 稳定性"))
        {
            capabilities |= EndpointCapabilities.StableFileId;
        }

        if (_caseSensitive)
        {
            capabilities |= EndpointCapabilities.CaseSensitiveNames;
        }

        if (IsSupported(findings, "USN Journal 可用性"))
        {
            capabilities |= EndpointCapabilities.UsnJournal;
        }

        if (IsSupported(findings, "变化通知（SMB Change Notification / 目录通知）"))
        {
            capabilities |= EndpointCapabilities.ChangeNotification;
        }

        return capabilities;
    }

    private static bool IsSupported(IReadOnlyList<CapabilityFinding> findings, string name)
    {
        var finding = findings.FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.Ordinal));
        return finding is { Support: CapabilitySupport.Supported };
    }

    private void TryCleanUp()
    {
        try
        {
            if (Directory.Exists(_workDirectory))
            {
                Directory.Delete(_workDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响探测结论；残留目录名带 filesync-probe- 前缀便于人工清理。
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
