using System.Runtime.CompilerServices;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Storage.Index;

namespace FileSync.Engine.Scan;

/// <summary>
/// 扫描结束后的**重命名识别**：把「旧路径消失 + 新路径出现」认成一次改名。
///
/// ### 为什么需要它（现场问题）
///
/// 在同步 root 里把 <c>报表-最终版.xlsx</c> 复制一份改成 <c>报表-最终版-2.xlsx</c>
/// （或者直接把文件改名），按三方判定这是两件事：旧路径「一侧没了」→ 判定成删除；
/// 新路径「一侧多了」→ 判定成新建。结果是对端多出一个新文件，同时**旧文件被搬进回收区**。
/// 用户视角这是「我只是改了个名字，回收区里怎么多了一份」。
///
/// ### 判定依据
///
/// 端点提供**文件身份**（NTFS 上是 卷序列号 + 文件索引，见
/// <see cref="IFileSystemEndpoint.GetFileIdentityAsync"/>）。同一份内容在改名前后身份不变，
/// 复制出来的新文件则是一个新身份 —— 这两点正好把「改名」和「复制」区分开。
///
/// ### 为什么必须**确认文件已不存在**
///
/// 只认「两边身份相同」会把「先复制、再删掉原文件」也当成改名。那样虽然结果也对
/// （不产生回收区副本），但它掩盖了一个事实：用户可能只是想留两份。
/// 更要紧的是边界：脚本 A 阶段看到 <c>a.txt</c>、B 阶段 enum 到 <c>b.txt</c>，
/// 中间用户**把 a.txt 复制成了 b.txt 但没删** —— 此时两份都存在，
/// 硬认成改名就会让对端只剩一个。
/// 所以定论是：**同一个身份必须只落在一个现存路径上**。
/// 枚举早于改名的那一侧（旧路径还在）和枚举晚于改名的那一侧（旧路径已消失）都满足它。
///
/// ### 内存
///
/// 两个哈希表，元素是「被删除的路径」和「新出现的路径」。
/// 只收**带文件身份**的条目，因此不支持身份语义的端点（多数 NAS）退化成零开销的全空表。
/// 上限 <see cref="MaxTrackedEntries"/>（各 10 万）与计划里「需人工处理」清单的 256 条同一思路：
/// 宁可少认一些重命名（退化成删除 + 新建，方向安全），也不让重命名检测变成新的内存黑洞。
///
/// ### 不做的判定
///
/// <list type="bullet">
/// <item><b>不配对目录</b>：目录改名在判定表里是「删空目录 + 建目录」，没有回收区副作用，
/// 不产生用户抱怨的场景，且目录身份在多数端点不可靠。</item>
/// <item><b>不配对内容不同的条目</b>：身份相同但大小变了 = 用户在两侧都改过，
/// 这应该继续走冲突判定（KeepBoth），不是改名。</item>
/// <item><b>不在两侧之间配对</b>：重命名只可能在**同一侧**发生，跨侧配对没有任何依据。</item>
/// </list>
/// </summary>
internal sealed class RenameDetector
{
    /// <summary>每侧最多跟踪多少个候选（被删除的 / 新出现的各算一次）。</summary>
    public const int MaxTrackedEntries = 100_000;

    /// <summary>一端的候选集合。</summary>
    private sealed class SideCandidates
    {
        /// <summary>旧路径消失了，按文件身份等新名字。</summary>
        public Dictionary<string, RelativePath> Vanished { get; } = new(StringComparer.Ordinal);

        /// <summary>新路径出现了，按文件身份等旧名字。</summary>
        public Dictionary<string, RelativePath> Appeared { get; } = new(StringComparer.Ordinal);

        /// <summary>超过上限之后不再收集（并如实记下来）。</summary>
        public bool Truncated { get; set; }
    }

    private readonly SideCandidates _a = new();
    private readonly SideCandidates _b = new();

    private readonly Dictionary<string, (RelativePath From, RelativePath To)> _renamedOnA =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (RelativePath From, RelativePath To)> _renamedOnB =
        new(StringComparer.OrdinalIgnoreCase);

    private int _renamedCount;

    /// <summary>被识别出来的重命名条数。</summary>
    public int Count => _renamedCount;

    /// <summary>是否有候选因为超过上限没被跟踪（调用方要如实报出来）。</summary>
    public bool Truncated => _a.Truncated || _b.Truncated;

    /// <summary>
    /// 扫描结束后调用：先收一遍候选，再配对。
    /// </summary>
    /// <param name="engine">引擎（只在「还没读过的新路径」上取一次身份）。</param>
    /// <param name="side">候选属于哪一侧（<c>"a"</c> / <c>"b"</c>）。</param>
    /// <param name="currentPath">本轮扫描索引。</param>
    /// <param name="previousPath">上一轮的扫描索引（null = 没有可比对象）。</param>
    /// <param name="ct">取消令牌。</param>
    public async Task DetectAsync(
        IFileSystemEndpoint engine,
        string side,
        string currentPath,
        string? previousPath,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentException.ThrowIfNullOrEmpty(currentPath);

        if (previousPath is null || !File.Exists(previousPath))
        {
            // 没有上一轮索引（第一次扫描 / 上一轮没跑完没落盘）就不可能有「旧路径消失」。
            return;
        }

        var candidates = side == "a" ? _a : _b;
        var names = side == "a" ? _renamedOnA : _renamedOnB;
        var comparison = engine.Descriptor.Comparison.IsCaseSensitive
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;

        // 1) 本轮索引里出现了哪些路径（按名称比较规则建集合）。
        //
        // 为什么先收这一份：要判断「旧索引里的某条路径这一轮还在不在」。
        // 只凭「旧索引有、新索引没读到」是不够的 —— 新索引要按身份反查，为省内存只收
        // 「身份在旧索引里出现过」的条目，别的路径根本不会进集合。
        var present = new HashSet<string>(StringComparer.Ordinal);

        await foreach (var current in ScanIndexReader
            .Open(currentPath, requireOrdered: false, nameComparison: comparison)
            .ReadEntriesAsync(ct)
            .ConfigureAwait(false))
        {
            present.Add(comparison == StringComparison.Ordinal
                ? current.Path.Value
                : current.Path.Value.ToUpperInvariant());
        }

        // 2) 旧索引里有、这一轮**确实没有**的路径：按身份登记为「消失」。
        //
        // 「确实没有」这一条是幂等性的关键：改名识别跑完之后，基线会在下一轮把新名字收进来，
        // 但**旧名字仍然留在上一轮索引里**（索引只记录「扫到什么」，不记录「谁被认成改名」）。
        // 没有这道检查，同一个文件会在之后每一轮都被反复认成「改了一次名」，
        // 于是每轮都重复产生一次删除动作 —— 回收区里就会一轮多一条。
        await foreach (var previous in ScanIndexReader
            .Open(previousPath, requireOrdered: false, nameComparison: comparison)
            .ReadEntriesAsync(ct)
            .ConfigureAwait(false))
        {
            if (!IsCandidate(previous))
            {
                continue;
            }

            var key = comparison == StringComparison.Ordinal
                ? previous.Path.Value
                : previous.Path.Value.ToUpperInvariant();

            if (present.Contains(key))
            {
                continue;
            }

            if (candidates.Vanished.Count >= MaxTrackedEntries)
            {
                candidates.Truncated = true;
                break;
            }

            candidates.Vanished.TryAdd(previous.FileId!, previous.Path);
        }

        if (candidates.Vanished.Count == 0)
        {
            // 一条「消失」都没有，就不必再读一遍新索引。
            return;
        }

        // 3) 这一轮新出现、带身份、且身份在旧索引里登记过的路径：登记为「出现」。
        await foreach (var current in ScanIndexReader
            .Open(currentPath, requireOrdered: false, nameComparison: comparison)
            .ReadEntriesAsync(ct)
            .ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            if (current.IsDirectory || current.IsExcluded)
            {
                continue;
            }

            if (candidates.Appeared.Count >= MaxTrackedEntries)
            {
                candidates.Truncated = true;
                break;
            }

            var identity = current.FileId;

            if (string.IsNullOrEmpty(identity))
            {
                // 枚举时没取身份（端点不保证稳定身份 / 大文件目录解析失败）。
                // 这里补取一次，取不到就放弃这一条 —— 少认一次重命名只会多一个回收区副本，
                // 错配一次却可能让对端少一个文件。
                identity = await engine.GetFileIdentityAsync(current.Path, ct).ConfigureAwait(false);

                if (string.IsNullOrEmpty(identity))
                {
                    continue;
                }
            }

            if (!candidates.Vanished.ContainsKey(identity))
            {
                continue;
            }

            candidates.Appeared.TryAdd(identity, current.Path);
        }

        // 4) 配对：同一个身份既有「消失」又有「出现」= 改名。
        foreach (var pair in candidates.Appeared)
        {
            if (!candidates.Vanished.TryGetValue(pair.Key, out var from))
            {
                continue;
            }

            if (names.TryAdd(from.Value, (from, pair.Value)))
            {
                _renamedCount++;
            }
        }

        // 配完就清：这些路径本轮的结论已经由判定层落定，留着只会在下一轮产生误判。
        candidates.Vanished.Clear();
        candidates.Appeared.Clear();
    }

    /// <summary>某一侧某条路径是不是「另一次改名的起点」。</summary>
    /// <param name="side">侧别（<c>"a"</c> / <c>"b"</c>）。</param>
    /// <param name="path">路径。</param>
    /// <param name="to">改名后的路径（不是改名起点时为 default）。</param>
    public bool TryGetRenamedTo(string side, RelativePath path, out RelativePath to)
    {
        var names = side == "a" ? _renamedOnA : _renamedOnB;

        if (names.TryGetValue(path.Value, out var pair))
        {
            to = pair.To;
            return true;
        }

        to = default;
        return false;
    }

    /// <summary>某一侧某条路径是不是「某次改名的终点」。</summary>
    /// <param name="side">侧别（<c>"a"</c> / <c>"b"</c>）。</param>
    /// <param name="path">路径。</param>
    /// <param name="from">改名前的路径（不是改名终点时为 default）。</param>
    public bool TryGetRenamedFrom(string side, RelativePath path, out RelativePath from)
    {
        var names = side == "a" ? _renamedOnA : _renamedOnB;

        foreach (var pair in names.Values)
        {
            if (string.Equals(pair.To.Value, path.Value, StringComparison.OrdinalIgnoreCase))
            {
                from = pair.From;
                return true;
            }
        }

        from = default;
        return false;
    }

    /// <summary>
    /// 这一条能不能当重命名候选：文件、没被排除、带文件身份。
    ///
    /// 目录不参与（见类型注释里的「不做的判定」）；被排除的条目不参与任何判定；
    /// 没有身份的条目认不出来 —— 一律跳过，绝不能拿空串当身份去配对。
    /// </summary>
    private static bool IsCandidate(ScanEntry entry) =>
        !entry.IsDirectory && !entry.IsExcluded && !string.IsNullOrEmpty(entry.FileId);
}
