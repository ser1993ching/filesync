using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Storage.Index;

namespace FileSync.Engine.Scan;

/// <summary>
/// 扫描结束后的**重命名 / 移动识别**：把「旧路径消失 + 新路径出现」认成一次「换个位置」。
///
/// ### 为什么需要它（现场问题）
///
/// 在同步 root 里把 <c>报表-最终版.xlsx</c> 复制一份改成 <c>报表-最终版-2.xlsx</c>
/// （或者直接把文件改名、挪进别的文件夹），按三方判定这是两件事：旧路径「一侧没了」→ 判定成删除；
/// 新路径「一侧多了」→ 判定成新建。结果是对端多出一个新文件，同时**旧文件被搬进回收区**。
/// 用户视角这是「我只是改了个名字 / 挪了个地方，回收区里怎么多了一份」。
///
/// ### 判定依据（两级，先严后宽）
///
/// <list type="number">
/// <item>
/// <b>文件身份</b>（首选）：同一份内容在改名前后身份不变，复制出来的新文件则是新身份。
/// 这一条最可靠，但要求端点声明 <see cref="EndpointCapabilities.StableFileId"/> 且调用方
/// 开启了取身份；多数 NAS 不满足。更现实的问题是：**扫描阶段默认不取身份** ——
/// 那是每个文件一次额外的句柄打开，实测让整轮扫描慢 5 倍多（1000 个文件 79 ms → 435 ms）。
/// </item>
/// <item>
/// <b>内容指纹（长度 + 修改时间）</b>（兜底）：改名和同卷移动**都不改变**这两个值，
/// 复制出来的是新文件（长度可能相同，但修改时间等于复制时刻，通常不同）。
/// 它不花任何额外 I/O —— 两个值本来就在扫描结果里 —— 因此在「扫描不取身份」的前提下
/// 也能工作。代价是**只能一对一配**：同一组指纹出现多次时无法确定谁对谁，
/// 此时一律放弃（见 <see cref="MaxFingerprintGroupSize"/>）。
/// </item>
/// </list>
///
/// ### 为什么兜底方案必须严格唯一
///
/// 指纹撞车是真实存在的：批量解压出来的文件常有一模一样的长度和修改时间（压缩包内的时间戳）。
/// 若把它们两两配上，就可能把 A 文件当成 B 文件的「新位置」—— 后果是对端**少一个文件**。
/// 这个代价远大于「多一个回收区副本」（后者用户看得见、能恢复；前者是静默的数据错位）。
/// 所以规则是：**同一指纹必须在「消失」和「出现」两侧都恰好只有一条**才配对，否则整组放弃。
///
/// ### 为什么必须**确认旧路径已不存在**
///
/// 只认「两边指纹相同」会把「先复制、再删掉原文件」也当成改名。那样虽然结果也对
/// （不产生回收区副本），但它掩盖了一个事实：用户可能只是想留两份。
/// 更要紧的是边界：脚本 A 阶段看到 <c>a.txt</c>、B 阶段 enum 到 <c>b.txt</c>，
/// 中间用户**把 a.txt 复制成了 b.txt 但没删** —— 此时两份都存在，
/// 硬认成改名就会让对端只剩一个。
/// 所以定论是：**同一个指纹必须只落在一个现存路径上**。
/// 枚举早于改名的那一侧（旧路径还在）和枚举晚于改名的那一侧（旧路径已消失）都满足它。
///
/// ### 目录也参与（2026-12-21 新增）
///
/// 早先版本**不配对目录**，理由是「目录改名不产生回收区副本」。现场反馈推翻了它：
/// 把整个文件夹挪进下一层时，目录里**每一个文件**都会走「旧路径没了 + 新路径有了」，
/// 于是对端每挪一个文件夹就多出一整份副本 —— 比单个文件改名严重得多。
///
/// 目录的指纹只能用「路径」本身（目录没有有意义的内容长度与修改时间：目录 mtime 随子项增删变化，
/// 不是身份）。因此目录按「**整棵子树的相对结构**」配对，见 <see cref="TryPairDirectories"/>：
/// 只有当目录下的**全部条目**都能一一对上时才算移动，任何一处对不上就整棵放弃。
///
/// ### 内存
///
/// 几个哈希表，元素是「消失的路径」和「出现的路径」，每个只存路径与两个整型指纹。
/// 上限 <see cref="MaxTrackedEntries"/>（各 10 万）与计划里「需人工处理」清单的 256 条同一思路：
/// 宁可少认一些（退化成删除 + 新建，方向安全），也不让识别变成新的内存黑洞。
///
/// ### 不做的判定
///
/// <list type="bullet">
/// <item><b>不配对内容不同的条目</b>：指纹里含修改时间，用户在两侧都改过就会不同，
/// 这应该继续走冲突判定（KeepBoth / 覆盖），不是移动。</item>
/// <item><b>不在两侧之间配对</b>：改名与移动只可能在**同一侧**发生，跨侧配对没有任何依据。</item>
/// </list>
/// </summary>
internal sealed class RenameDetector
{
    /// <summary>每侧最多跟踪多少个候选（消失的 / 出现的各算一次）。</summary>
    public const int MaxTrackedEntries = 100_000;

    /// <summary>
    /// 同一指纹最多允许多少条还能配对。超过上限的指纹整组放弃。
    ///
    /// 取 1 是**有意的**：要求严格一对一。撞车的指纹（批量解压、模板文件）一旦放松到 N 对 N，
    /// 就无法确定谁对应谁，配错的后果是对端少文件。
    /// 这里写成常量而不是字面量 1，是为了让「为什么是 1」有地方解释。
    /// </summary>
    private const int MaxFingerprintGroupSize = 1;

    /// <summary>一端的候选集合。</summary>
    private sealed class SideCandidates
    {
        /// <summary>旧索引里消失了、带文件身份的路径（身份 → 路径）。</summary>
        public Dictionary<string, RelativePath> VanishedByIdentity { get; } = new(StringComparer.Ordinal);

        /// <summary>旧索引里消失了、按内容指纹等待配对的条目。</summary>
        public Dictionary<Fingerprint, List<RelativePath>> VanishedByFingerprint { get; } = [];

        /// <summary>旧索引里消失了、按内容指纹等待配对的**目录**（值为它的子项结构签名）。</summary>
        public List<(RelativePath Path, string Signature)> VanishedDirectories { get; } = [];

        /// <summary>这一轮新出现、带文件身份的路径（身份 → 路径）。</summary>
        public Dictionary<string, List<RelativePath>> AppearedByIdentity { get; } = new(StringComparer.Ordinal);

        /// <summary>这一轮新出现、按内容指纹等待配对的条目。</summary>
        public Dictionary<Fingerprint, List<RelativePath>> AppearedByFingerprint { get; } = [];

        /// <summary>这一轮新出现的目录（路径 → 子项结构签名）。</summary>
        public Dictionary<string, string> AppearedDirectories { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>超过上限之后不再收集（并如实记下来）。</summary>
        public bool Truncated { get; set; }

        /// <summary>当前收集了多少条（决定是否到达上限）。</summary>
        public int Count => VanishedByIdentity.Count
            + VanishedByFingerprint.Count
            + AppearedByIdentity.Count
            + AppearedByFingerprint.Count
            + VanishedDirectories.Count
            + AppearedDirectories.Count;

        /// <summary>配对完成后清空（下一轮从头收集）。</summary>
        public void Clear()
        {
            VanishedByIdentity.Clear();
            VanishedByFingerprint.Clear();
            VanishedDirectories.Clear();
            AppearedByIdentity.Clear();
            AppearedByFingerprint.Clear();
            AppearedDirectories.Clear();
        }
    }

    /// <summary>
    /// 内容指纹：长度 + 修改时间。
    ///
    /// 不含路径（改名/移动的要点正是路径变了）、不含身份（不取身份的场景下没有）。
    /// 刻意**不含文件属性**：属性变化（比如误加了只读位）不该让一个文件变成「认不出来」。
    /// </summary>
    private readonly record struct Fingerprint(long Length, long LastWriteTicks)
    {
        public static Fingerprint Of(ScanEntry entry) =>
            new(entry.Length, entry.LastWriteTimeUtc.UtcTicks);
    }

    private readonly SideCandidates _a = new();

    private readonly SideCandidates _b = new();

    private readonly Dictionary<string, (RelativePath From, RelativePath To)> _renamedOnA =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (RelativePath From, RelativePath To)> _renamedOnB =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A 侧的反向索引：终点路径 → 起点路径。
    ///
    /// 为什么必须有它：<see cref="TryGetRenamedFrom"/> 原来是在**全部配对**里线性扫一遍。
    /// 判定流里每条路径都会问一次「你是不是某次改名的终点」，
    /// 于是 10 万条配对就是 10 亿次比较 —— 直接把判定层拖死。
    /// 反向索引让它变成一次哈希查找（与 <see cref="TryGetRenamedTo"/> 对称）。
    /// </summary>
    private readonly Dictionary<string, RelativePath> _renamedFromOnA = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>B 侧的反向索引：终点路径 → 起点路径（理由同 <see cref="_renamedFromOnA"/>）。</summary>
    private readonly Dictionary<string, RelativePath> _renamedFromOnB = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _renamedDirectoriesOnA = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _renamedDirectoriesOnB = new(StringComparer.OrdinalIgnoreCase);

    private int _renamedCount;

    /// <summary>被识别出来的重命名 / 移动条数。</summary>
    public int Count => _renamedCount;

    /// <summary>是否有候选因为超过上限没被跟踪（调用方要如实报出来）。</summary>
    public bool Truncated => _a.Truncated || _b.Truncated;

    /// <summary>
    /// 扫描结束后调用：收一遍候选，再配对。
    /// </summary>
    /// <param name="engine">引擎（只在真正需要时取一次身份）。</param>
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
        // 这一步要读整份新索引，顺便把「新出现」的条目收进候选表。
        // 判「新」的办法：本轮有、上一轮没有 —— 所以先把上一轮的路径集合读出来。
        var previousPaths = new HashSet<string>(
            comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        await foreach (var previous in ScanIndexReader
            .Open(previousPath, requireOrdered: false, nameComparison: comparison)
            .ReadEntriesAsync(ct)
            .ConfigureAwait(false))
        {
            previousPaths.Add(previous.Path.Value);
        }

        var present = new HashSet<string>(
            comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        await foreach (var current in ScanIndexReader
            .Open(currentPath, requireOrdered: false, nameComparison: comparison)
            .ReadEntriesAsync(ct)
            .ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();

            present.Add(current.Path.Value);

            if (current.IsExcluded || previousPaths.Contains(current.Path.Value))
            {
                // 排除项不参与任何判定；上一轮就在的路径不是「新出现」。
                continue;
            }

            if (candidates.Count >= MaxTrackedEntries)
            {
                candidates.Truncated = true;
                break;
            }

            CollectAppeared(candidates, current);
        }

        // 2) 旧索引里有、这一轮**确实没有**的路径：登记为「消失」。
        //
        // 「确实没有」这一条是幂等性的关键：识别跑完之后，基线会在下一轮把新名字收进来，
        // 但**旧名字仍然留在上一轮索引里**（索引只记录「扫到什么」，不记录「谁被认成改名」）。
        // 没有这道检查，同一个文件会在之后每一轮都被反复认成「改了一次名」，
        // 于是每轮都重复产生一次删除动作 —— 回收区里就会一轮多一条。
        //
        // 目录也要先收齐全部条目才能算结构签名，因此单独走一遍。
        var vanishedDirectories = new List<ScanEntry>();

        await foreach (var previous in ScanIndexReader
            .Open(previousPath, requireOrdered: false, nameComparison: comparison)
            .ReadEntriesAsync(ct)
            .ConfigureAwait(false))
        {
            if (previous.IsExcluded || present.Contains(previous.Path.Value))
            {
                continue;
            }

            if (candidates.Count >= MaxTrackedEntries)
            {
                candidates.Truncated = true;
                break;
            }

            if (previous.IsDirectory)
            {
                vanishedDirectories.Add(previous);
                continue;
            }

            CollectVanished(candidates, previous);
        }

        if (candidates.Count == 0)
        {
            // 一条候选都没有，不必再往下算。
            return;
        }

        // 3) 目录配对：按「整棵子树的相对结构」找唯一对应。
        //
        // 目录没有可用的内容指纹，只能比较「它下面有什么」。这里用**相对结构签名**：
        // 把该目录下所有条目的「相对于该目录的路径 + 是否为目录」排序后拼成一个串。
        // 不含长度与时间 —— 目录里的文件很可能同时被同步过（时间戳会被对端改），
        // 但**结构**（叫什么名、在哪一层）在用户挪动目录时是稳定的。
        TryPairDirectories(
            candidates,
            vanishedDirectories,
            previousPath,
            currentPath,
            names,
            side == "a" ? _renamedDirectoriesOnA : _renamedDirectoriesOnB,
            comparison,
            ct);

        // 4) 文件配对：先按身份（最可靠），剩下的再按指纹。
        //    身份配对要求旧索引里存了身份 —— 那是调用方开启了取身份才会有；
        //    没开的时候这一步是空集合，全部走指纹。
        foreach (var pair in candidates.AppearedByIdentity)
        {
            if (!candidates.VanishedByIdentity.TryGetValue(pair.Key, out var from))
            {
                continue;
            }

            // 同一身份出现多个新路径说明这一侧自己就不自洽（分支/硬链接等），不猜。
            if (pair.Value.Count != 1)
            {
                continue;
            }

            if (names.TryAdd(from.Value, (from, pair.Value[0])))
            {
                _renamedCount++;
            }
        }

        // 5) 指纹配对：**严格一对一**。
        foreach (var pair in candidates.AppearedByFingerprint)
        {
            if (!candidates.VanishedByFingerprint.TryGetValue(pair.Key, out var fromList))
            {
                continue;
            }

            if (fromList.Count > MaxFingerprintGroupSize || pair.Value.Count > MaxFingerprintGroupSize)
            {
                // 撞车：同一指纹有多条，无法确定谁对谁。整组放弃 —— 少认一次只多一个副本，
                // 配错一次会让对端少一个文件。
                continue;
            }

            var from = fromList[0];
            var to = pair.Value[0];

            if (names.ContainsKey(from.Value))
            {
                // 已经被身份配对认领过（同一条路径不该有两个终点）。
                continue;
            }

            if (names.TryAdd(from.Value, (from, to)))
            {
                _renamedCount++;
            }
        }

        // 6. 建反向索引（终点 → 起点）。
        //
        // 必须在**全部配对做完之后**才建：目录展开（ExpandChildren）会往配对表里补子项，
        // 中途建的索引会漏掉它们。
        RebuildReverseIndex(names, side == "a" ? _renamedFromOnA : _renamedFromOnB);

        // 配完就清：这些路径本轮的结论已经由判定层落定，留着只会在下一轮产生误判。
        candidates.Clear();
    }

    /// <summary>收一条「新出现」的条目。</summary>
    private static void CollectAppeared(SideCandidates candidates, ScanEntry entry)
    {
        if (entry.IsDirectory)
        {
            // 目录的结构签名要等整份索引读完才能算（需要它的全部子项），先记下路径。
            candidates.AppearedDirectories.TryAdd(entry.Path.Value, string.Empty);
            return;
        }

        if (!string.IsNullOrEmpty(entry.FileId))
        {
            GetOrAdd(candidates.AppearedByIdentity, entry.FileId).Add(entry.Path);
        }

        GetOrAdd(candidates.AppearedByFingerprint, Fingerprint.Of(entry)).Add(entry.Path);
    }

    /// <summary>收一条「消失」的条目。</summary>
    private static void CollectVanished(SideCandidates candidates, ScanEntry entry)
    {
        if (!string.IsNullOrEmpty(entry.FileId))
        {
            candidates.VanishedByIdentity.TryAdd(entry.FileId, entry.Path);
        }

        GetOrAdd(candidates.VanishedByFingerprint, Fingerprint.Of(entry)).Add(entry.Path);
    }

    private static List<TValue> GetOrAdd<TKey, TValue>(
        Dictionary<TKey, List<TValue>> map,
        TKey key)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = [];
            map[key] = list;
        }

        return list;
    }

    /// <summary>
    /// 目录配对：把「消失的目录」和「新出现的目录」按子树结构签名配成一对。
    ///
    /// ### 为什么整天放弃比配错好
    ///
    /// 目录配对一旦错了，对端会把一整个目录当成「换了个地方」，于是那个目录里
    /// **所有文件都不再复制**，只改基线记录 —— 用户会看到整棵目录「没同步过来」。
    /// 所以这里的门槛是：**结构签名必须唯一对应**，且目录里每条文件都得能被这次移动解释。
    /// 任何一处含糊（多个目录同签名、目录里还有与移动无关的变化）就放弃，退回逐文件判定。
    /// </summary>
    private static void TryPairDirectories(
        SideCandidates candidates,
        List<ScanEntry> vanishedDirectories,
        string previousPath,
        string currentPath,
        Dictionary<string, (RelativePath From, RelativePath To)> names,
        HashSet<string> matchedDirectories,
        StringComparison comparison,
        CancellationToken ct)
    {

        if (vanishedDirectories.Count == 0 || candidates.AppearedDirectories.Count == 0)
        {
            return;
        }

        // 先算两份签名表。签名 = 该目录下全部条目的「相对路径 + 类型」排序拼接。
        var vanishedSignatures = BuildDirectorySignatures(
            vanishedDirectories.Select(d => d.Path.Value),
            previousPath,
            comparison,
            ct);

        var appearedSignatures = BuildDirectorySignatures(
            candidates.AppearedDirectories.Keys,
            currentPath,
            comparison,
            ct);

        // 签名分组：只有「唯一对唯一」才配。
        var vanishedBySignature = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var (path, signature) in vanishedSignatures)
        {
            GetOrAdd(vanishedBySignature, signature.Signature).Add(path);
        }

        var appearedBySignature = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var (path, signature) in appearedSignatures)
        {
            GetOrAdd(appearedBySignature, signature.Signature).Add(path);
        }

        foreach (var (signature, appearedList) in appearedBySignature)
        {
            if (!vanishedBySignature.TryGetValue(signature, out var vanishedList))
            {
                continue;
            }

            if (vanishedList.Count > MaxFingerprintGroupSize || appearedList.Count > MaxFingerprintGroupSize)
            {
                // 多个目录结构完全相同（比如两个都装着同结构空目录），无法确定。
                continue;
            }

            var from = vanishedList[0];
            var to = appearedList[0];

            if (names.ContainsKey(from))
            {
                continue;
            }

            // 目录本身与它**底下的每一条**都登记上。
            //
            // 为什么必须展开子项：目录移动时，子文件很可能指纹撞车（批量解压出来的文件
            // 长度、时间都一样，实测就是如此），那一步的逐文件指纹配对会整组放弃。
            // 但目录结构已经自证是「同一棵树换了个地方」，子项就无需再靠指纹证明自己。
            if (!names.TryAdd(from, (RelativePath.Parse(from), RelativePath.Parse(to))))
            {
                continue;
            }

            // 记成「目录级配对」：阶段 2 目录改名要靠它（子项是 ExpandChildren 补的，
            // 但只有这个集合里的路径才算「整棵子树被改走了」）。
            matchedDirectories.Add(from);

            ExpandChildren(names, from, to, vanishedSignatures[from].Children);
        }
    }

    /// <summary>
    /// 把已经配上的目录的**每条子项**也登记成「换了个位置」。
    ///
    /// 子项的相对路径来自结构签名（<c>甲.txt</c> / <c>子目录/</c> / <c>子目录/乙.txt</c>），
    /// 把它接到新的目录前缀上就得到新位置。
    /// 已存在的映射不覆盖（外面的指纹/身份配对可能已经给过更精确的结论）。
    /// </summary>
    private static void ExpandChildren(
        Dictionary<string, (RelativePath From, RelativePath To)> names,
        string from,
        string to,
        IEnumerable<string> children)
    {
        var separator = RelativePath.Separator;

        foreach (var child in children)
        {
            var relative = child.TrimEnd('/');

            if (relative.Length == 0)
            {
                continue;
            }

            var fromChild = from + separator + relative;

            if (names.ContainsKey(fromChild))
            {
                continue;
            }

            var toChild = to + separator + relative;

            names.TryAdd(fromChild, (RelativePath.Parse(fromChild), RelativePath.Parse(toChild)));
        }
    }

    /// <summary>
    /// 算一束目录的「子树结构签名」：目录下全部条目的相对路径 + 类型，排序后拼起来。
    ///
    /// 签名里**不含长度与时间**：用户挪动的意图是「换个地方」，内容有没有被改过是另一回事
    /// （那是判定层要处理的同步问题）。含进去会让「挪了目录又顺手改了个文件」认不出来，
    /// 而这恰恰是最常发生的情况。
    /// </summary>
    private static Dictionary<string, (string Signature, List<string> Children)> BuildDirectorySignatures(
        IEnumerable<string> directories,
        string indexPath,
        StringComparison comparison,
        CancellationToken ct)
    {
        var wanted = new HashSet<string>(
            directories,
            comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        // 每个待算目录收集自己的子项，边读边累加（不物化整棵子树）。
        var parts = new Dictionary<string, List<string>>(
            comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        foreach (var dir in wanted)
        {
            parts[dir] = [];
        }

        foreach (var entry in ScanIndexReader
                     .Open(indexPath, requireOrdered: false, nameComparison: comparison)
                     .ReadEntriesAsync(ct)
                     .ToBlockingEnumerable(ct))
        {
            ct.ThrowIfCancellationRequested();

            var value = entry.Path.Value;

            foreach (var dir in wanted)
            {
                // 只看这个目录之下的条目（前缀匹配 + 分隔符边界）。
                if (!IsUnder(value, dir))
                {
                    continue;
                }

                var relative = value.Length > dir.Length
                    ? value[(dir.Length + 1)..]
                    : string.Empty;

                if (relative.Length == 0)
                {
                    continue;
                }

                parts[dir].Add(entry.IsDirectory ? relative + "/" : relative);
            }
        }

        var result = new Dictionary<string, (string Signature, List<string> Children)>(
            comparison == StringComparison.Ordinal ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

        foreach (var dir in wanted)
        {
            var list = parts[dir];
            list.Sort(StringComparer.OrdinalIgnoreCase);
            result[dir] = (string.Join('\n', list), list);
        }

        return result;
    }

    /// <summary>一个路径是不是在某个目录之下（含多级），按分隔符边界判断。</summary>
    private static bool IsUnder(string path, string directory) =>
        directory.Length == 0
            ? true
            : path.Length > directory.Length
              && path.StartsWith(directory, StringComparison.OrdinalIgnoreCase)
              && path[directory.Length] == RelativePath.Separator;

    /// <summary>某一侧某条路径是不是「另一次改名的起点」。</summary>
    /// <param name="side">侧别（<c>"a"</c> / <c>"b"</c>）。</param>
    /// <param name="path">路径。</param>
    /// <param name="to">改名后的路径（不是改名起点时为 default）。</param>
    public bool TryGetRenamedTo(string side, RelativePath path, out RelativePath to) =>
        TryGetRenamedTo(side, path, out to, out _);

    /// <summary>
    /// 某一侧某条路径是不是「某次改名的起点」，以及那个名字是**文件还是目录**。
    ///
    /// 判定层用 <paramref name="isDirectory"/> 给新路径打上 <c>RenamedFromKind</c>：
    /// 阶段 2 只允许**整棵子树**一起搬的目录改名合成一次 <c>Directory.Move</c>，
    /// 而「起点在上一轮是目录」不足以证明这件事 —— 必须是被 <c>TryPairDirectories</c>
    /// 按目录结构签名**配走**的那一条。
    /// </summary>
    /// <param name="side">侧别（<c>"a"</c> / <c>"b"</c>）。</param>
    /// <param name="path">路径。</param>
    /// <param name="to">改名后的路径（不是改名起点时为 default）。</param>
    /// <param name="isDirectory">这条起点是不是被当成**目录**配走的。</param>
    public bool TryGetRenamedTo(string side, RelativePath path, out RelativePath to, out bool isDirectory)
    {
        var names = side == "a" ? _renamedOnA : _renamedOnB;
        var directories = side == "a" ? _renamedDirectoriesOnA : _renamedDirectoriesOnB;

        if (names.TryGetValue(path.Value, out var pair))
        {
            to = pair.To;
            isDirectory = IsInDirectoryPairing(directories, path.Value);
            return true;
        }

        to = default;
        isDirectory = false;
        return false;
    }

    /// <summary>某一侧某条路径是不是「某次改名的终点」。</summary>
    /// <param name="side">侧别（<c>"a"</c> / <c>"b"</c>）。</param>
    /// <param name="path">路径。</param>
    /// <param name="from">改名前的路径（不是改名终点时为 default）。</param>
    public bool TryGetRenamedFrom(string side, RelativePath path, out RelativePath from) =>
        TryGetRenamedFrom(side, path, out from, out _);

    /// <summary>
    /// 某一侧某条路径是不是「某次改名的终点」，以及那个起点是**文件还是目录**。
    ///
    /// 计划层需要粒度才能决定「这一对能不能合成一次目录改名」：
    /// 目录起点下的每条子项都是同一棵树的成员，只有全部成员都对得上才允许整棵搬
    /// （见 <c>RenameMoveRewriter</c> 的目录门）。
    /// </summary>
    /// <param name="side">侧别（<c>"a"</c> / <c>"b"</c>）。</param>
    /// <param name="path">路径。</param>
    /// <param name="from">改名前的路径（不是改名终点时为 default）。</param>
    /// <param name="kind">起点的条目类型（<see cref="EntryKind.File"/> / <see cref="EntryKind.Directory"/>）。</param>
    public bool TryGetRenamedFrom(string side, RelativePath path, out RelativePath from, out EntryKind kind)
    {
        var reverse = side == "a" ? _renamedFromOnA : _renamedFromOnB;
        var directories = side == "a" ? _renamedDirectoriesOnA : _renamedDirectoriesOnB;

        if (reverse.TryGetValue(path.Value, out var value))
        {
            from = value;
            kind = IsInDirectoryPairing(directories, value.Value) ? EntryKind.Directory : EntryKind.File;
            return true;
        }

        from = default;
        kind = EntryKind.Unknown;
        return false;
    }

    /// <summary>
    /// 一条路径是不是「被目录结构签名配走的那棵树里的条目」：它自己或它的某个祖先
    /// 在目录配对集合里（<see cref="TryPairDirectories"/> 记的是根，子项由 ExpandChildren 补）。
    /// </summary>
    private static bool IsInDirectoryPairing(HashSet<string> directories, string path)
    {
        if (directories.Contains(path))
        {
            return true;
        }

        var index = path.Length;

        while (index > 0)
        {
            var separator = path.LastIndexOf(RelativePath.Separator, index - 1);
            if (separator <= 0)
            {
                return false;
            }

            index = separator;

            if (directories.Contains(path[..separator]))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 由配对表建反向索引（终点 → 起点）。
    ///
    /// **同一个终点被两条起点认领时必须弃用这一条**：那说明配对表本身不自洽
    /// （例如目录展开补的子项与指纹配对撞上了），此时无法确定「这个终点是谁改过来的」，
    /// 猜一个就是拿数据冒险 —— 宁可退回「删除 + 新建」。
    /// </summary>
    private static void RebuildReverseIndex(
        Dictionary<string, (RelativePath From, RelativePath To)> names,
        Dictionary<string, RelativePath> reverse)
    {
        reverse.Clear();

        // 同一个终点被两条以上起点认领时，整条弃用（而不是「最后一个赢」）。
        var ambiguous = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var pair in names.Values)
        {
            var key = pair.To.Value;

            if (ambiguous.Contains(key))
            {
                continue;
            }

            if (!reverse.TryAdd(key, pair.From))
            {
                reverse.Remove(key);
                ambiguous.Add(key);
            }
        }
    }
}
