using FileSync.Abstractions.Ipc;

namespace FileSync.Platform.Windows.Endpoints;

/// <summary>
/// 只读诊断：扫描同步根，找出「能够访问（列得出 / 读得到）但没有写入权限」的文件。
///
/// 何时用：一次运行因权限不足（Win32 5 / <see cref="Abstractions.Endpoints.EndpointErrorKind.AccessDenied"/>）
/// 失败时，Host 调这里把「到底哪些文件可访问却写不了」交给 UI 显示 —— 用户要的是具体文件名，
/// 而不是笼统的「目录不可写或权限不足」。
///
/// 约束：一切有界（最多探测 <see cref="MaxProbedFiles"/> 个文件、最多列出 <see cref="MaxListedFiles"/> 项）；
/// 只用打开句柄判断（绝不写数据、不改属性）；单个条目失败直接跳过，诊断本身绝不抛异常打断运行失败上报。
/// </summary>
public static class ReadOnlyEndpointInspector
{
    /// <summary>最多列出的文件数（超出置 <see cref="ReadOnlyAccessReport.Truncated"/>）。</summary>
    public const int MaxListedFiles = 20;

    /// <summary>最多尝试探测的文件数（防大目录卡死界面/主循环）。</summary>
    public const int MaxProbedFiles = 200;

    /// <summary>扫描 <paramref name="root"/>，返回可访问但不可写的文件清单。</summary>
    public static ReadOnlyAccessReport Inspect(string root, string side, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(root);
        ArgumentException.ThrowIfNullOrEmpty(side);
        var fullRoot = Path.GetFullPath(root);

        var readable = IsRootReadable(fullRoot, cancellationToken);
        var writable = readable && IsRootWritable(fullRoot);

        if (!readable)
        {
            return new ReadOnlyAccessReport
            {
                Side = side,
                Root = fullRoot,
                RootReadable = false,
                RootWritable = false,
                Files = [],
            };
        }

        var listed = new List<ReadOnlyFileEntry>();
        var probed = 0;
        var truncated = false;

        var pending = new Queue<string>();
        pending.Enqueue(fullRoot);
        while (pending.Count > 0 && listed.Count < MaxListedFiles && probed < MaxProbedFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pending.Dequeue();
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                continue;
            }

            Array.Sort(entries, StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                if (listed.Count >= MaxListedFiles || probed >= MaxProbedFiles)
                {
                    truncated = true;
                    break;
                }

                FileAttributes attributes;
                try
                {
                    attributes = File.GetAttributes(entry);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    continue;
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    // 不跟随目录链接，避免环 / 越出同步根。
                    if ((attributes & FileAttributes.ReparsePoint) == 0)
                    {
                        pending.Enqueue(entry);
                    }

                    continue;
                }

                probed++;
                if (InspectFile(entry, attributes) is { } reason)
                {
                    listed.Add(new ReadOnlyFileEntry
                    {
                        Path = Path.GetRelativePath(fullRoot, entry).Replace('\\', '/'),
                        Reason = reason,
                    });
                }
            }
        }

        if (pending.Count > 0 && (listed.Count >= MaxListedFiles || probed >= MaxProbedFiles))
        {
            truncated = true;
        }

        return new ReadOnlyAccessReport
        {
            Side = side,
            Root = fullRoot,
            RootReadable = true,
            RootWritable = writable,
            Files = listed,
            Truncated = truncated,
        };
    }

    /// <summary>
    /// 判定单个文件：能读 + 不能写 → 返回原因；否则 null。
    /// 被占用（Win32 32/33）等非权限问题不报告。
    /// </summary>
    private static string? InspectFile(string path, FileAttributes attributes)
    {
        // ① 「能访问」：能打开读取。连读都读不了的不算「可访问」。
        if (!TryProbe(path, FileAccess.Read, out var readError))
        {
            if (readError is UnauthorizedAccessException || Win32Of(readError) is 5 or 1326)
            {
                return null;
            }
        }

        // ② 「不能写」：只读属性直接判定；否则打开写句柄试探（不写任何数据）。
        if ((attributes & FileAttributes.ReadOnly) != 0)
        {
            return "只读属性（FileAttributes.ReadOnly）";
        }

        if (TryProbe(path, FileAccess.Write, out var writeError))
        {
            return null;
        }

        if (writeError is UnauthorizedAccessException || Win32Of(writeError) == 5)
        {
            return "无写入权限（ACL / 共享权限）";
        }

        if (Win32Of(writeError) == 19)
        {
            return "只读介质";
        }

        return null;
    }

    private static bool IsRootReadable(string root, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var enumerator = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
            _ = enumerator.MoveNext();
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool IsRootWritable(string root)
    {
        var probe = Path.Combine(root, $".filesync-readonly-probe-{Environment.ProcessId}-{Guid.NewGuid():N}");
        try
        {
            using var stream = new FileStream(
                probe,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException exception) when (Win32Of(exception) is 5 or 19)
        {
            return false;
        }
        catch (Exception exception) when (exception is IOException or System.Security.SecurityException)
        {
            return false;
        }
        finally
        {
            // DeleteOnClose 在部分 SMB 实现上不生效，兜底删一次（删不掉就留着，不影响结论）。
            try
            {
                if (File.Exists(probe))
                {
                    File.Delete(probe);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // ignore
            }
        }
    }

    private static bool TryProbe(string path, FileAccess access, out Exception? error)
    {
        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                access,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1,
                FileOptions.None);
            error = null;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            error = exception;
            return false;
        }
    }

    private static int? Win32Of(Exception? exception) =>
        exception is null ? null : WindowsErrorClassifier.TryGetWin32Error(exception);
}
