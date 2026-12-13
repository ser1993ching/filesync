namespace FileSync.Storage.Layout;

/// <summary>
/// 卷身份判定：两个路径是否落在**同一个卷**（同一本地卷，或同一 SMB 共享）。
///
/// 为什么需要它：回收区的「移入」用的是 <c>File.Move</c>，同卷时是一次改名（原子），
/// 跨卷时会退化成复制 + 删除 —— 中途崩溃可能两头都不完整。因此
/// **回收区必须与它服务的同步 root 同卷**，这一点必须在配置校验期就拒绝，不能等到删除那一刻才发现。
///
/// 判定口径（保守）：
/// <list type="bullet">
/// <item>UNC（<c>\\server\share\…</c>）：比较 <c>\\server\share</c>，大小写不敏感。
/// 同一共享下的不同子目录算同卷 —— SMB 上的改名确实由同一个服务端完成。</item>
/// <item>本地路径：比较卷根（<c>C:\</c>），大小写不敏感。</item>
/// <item>一个 UNC 一个本地：一律不同卷（远端与本地不可能是同一个卷）。</item>
/// </list>
/// 这是一个**必要不充分**判定：同卷也可能因为重定向/符号链接落到别处，
/// 那种情况由执行期的错误分类兜底，但绝不能因为「看起来同卷」就跳过校验。
/// </summary>
public static class VolumeIdentity
{
    /// <summary>两个路径是否同卷。</summary>
    public static bool SameVolume(string first, string second)
    {
        ArgumentException.ThrowIfNullOrEmpty(first);
        ArgumentException.ThrowIfNullOrEmpty(second);

        var a = Describe(first);
        var b = Describe(second);

        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 卷标识：UNC 取 <c>\\server\share</c>，本地取卷根。
    /// 返回值可直接用于日志与错误信息（用户能看懂「这两个不是同一个共享」）。
    /// </summary>
    public static string Describe(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var trimmed = TrimTrailingSeparators(path);

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal))
        {
            // \\server\share[\rest] → \\server\share
            var parts = trimmed[2..].Split(
                path.Contains('\\', StringComparison.Ordinal) ? ['\\', '/'] : ['\\', '/'],
                StringSplitOptions.RemoveEmptyEntries);

            return parts.Length >= 2
                ? @"\\" + parts[0] + @"\" + parts[1]
                : @"\\" + string.Join(@"\", parts);
        }

        return Path.GetPathRoot(path) ?? string.Empty;
    }

    /// <summary>该路径是否是 UNC（远端）路径。</summary>
    public static bool IsUnc(string path) =>
        !string.IsNullOrEmpty(path) && TrimTrailingSeparators(path).StartsWith(@"\\", StringComparison.Ordinal);

    private static string TrimTrailingSeparators(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');

        // 只保留 UNC 前缀本身："//" 不能被削成空串。
        return trimmed.Length == 0 ? path : trimmed;
    }
}
