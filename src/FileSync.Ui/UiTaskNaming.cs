namespace FileSync.Ui;

/// <summary>
/// 根据同步目录自动生成任务名（纯函数，无 Win32，可离线断言）。
///
/// 新建任务时用户只需要选 A / B 两个目录，任务名由这里生成，避免「先想名字再建任务」的负担。
/// 规则：
/// <list type="bullet">
/// <item>只有一侧有路径 → 取那一侧的目录名；</item>
/// <item>两侧目录名不同 → <c>A ↔ B</c>；</item>
/// <item>两侧目录名相同 → 带上一级目录区分（<c>父A/A ↔ 父B/B</c>），避免出现两个一样的名字；</item>
/// <item>盘符根目录（<c>C:\</c>）用 <c>C:</c> 当名字，UNC 根（<c>\\nas\share</c>）用 <c>share</c>。</item>
/// </list>
/// </summary>
public static class UiTaskNaming
{
    /// <summary>任务名最大长度（超过就截断，避免极端路径把名字拉得很长）。</summary>
    public const int MaxNameLength = 80;

    /// <summary>按 A / B 两端目录生成任务名；两边都空时返回空串。</summary>
    /// <param name="rootA">A 端目录。</param>
    /// <param name="rootB">B 端目录。</param>
    public static string FromRoots(string? rootA, string? rootB)
    {
        var a = Leaf(rootA);
        var b = Leaf(rootB);

        if (a.Length == 0 && b.Length == 0)
        {
            return string.Empty;
        }

        if (b.Length == 0)
        {
            return Limit(a);
        }

        if (a.Length == 0)
        {
            return Limit(b);
        }

        if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return Limit($"{a} ↔ {b}");
        }

        // 两侧目录名相同：用上一级区分；再不行用（A）/（B）后缀。
        var pa = ParentLeaf(rootA);
        var pb = ParentLeaf(rootB);

        if (pa.Length > 0 && pb.Length > 0
            && !string.Equals(pa, pb, StringComparison.OrdinalIgnoreCase))
        {
            return Limit($"{pa}/{a} ↔ {pb}/{b}");
        }

        return Limit($"{a}（A） ↔ {b}（B）");
    }

    /// <summary>取一个路径的「目录名」标签（根路径退化为盘符 / 共享名）。</summary>
    /// <param name="root">路径。</param>
    internal static string Leaf(string? root)
    {
        var trimmed = Trim(root);

        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var last = LastSegment(trimmed);

        if (last.Length > 0)
        {
            return last;
        }

        // C:\ → C:；\\nas\share\ → 取 share（Trim 去掉尾部斜杠后 LastSegment 已有值）
        return trimmed;
    }

    private static string ParentLeaf(string? root)
    {
        var trimmed = Trim(root);

        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var cut = trimmed.LastIndexOfAny(['\\', '/']);

        if (cut <= 0)
        {
            return string.Empty;
        }

        var parent = Trim(trimmed[..cut]);
        var leaf = LastSegment(parent);

        return leaf;
    }

    private static string LastSegment(string path)
    {
        var cut = path.LastIndexOfAny(['\\', '/']);

        if (cut < 0)
        {
            return path;
        }

        return path[(cut + 1)..];
    }

    private static string Trim(string? path)
    {
        var trimmed = (path ?? string.Empty).Trim();

        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        // 去掉多余的尾部斜杠；盘符根 C:\ 退化为 C:，UNC 根退化为 \\server\share。
        var value = trimmed.TrimEnd('\\', '/');

        return value.Length == 0 ? trimmed : value;
    }

    private static string Limit(string name) =>
        name.Length <= MaxNameLength ? name : name[..MaxNameLength];
}
