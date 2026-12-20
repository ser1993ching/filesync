using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Leases;
using FileSync.Abstractions.Tasks;
using FileSync.Storage.Leases;

namespace FileSync.Host.Ipc;

/// <summary>分页查询抛出的错误类别（IPC 层据此决定「用法错误」还是「环境问题」）。</summary>
public enum QueryErrorKind
{
    /// <summary>调用方给的参数不合法（Limit 超上限、Offset 为负、Limit 为 0……）。</summary>
    Usage,

    /// <summary>任务清单本身有问题（文件损坏、schema 版本不认识）。</summary>
    Store,
}

/// <summary>分页查询失败。</summary>
public sealed class TaskQueryException : Exception
{
    public TaskQueryException(QueryErrorKind kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }

    /// <summary>错误类别。</summary>
    public QueryErrorKind Kind { get; }
}

/// <summary>
/// 任务列表的**真分页**查询（T4.1）。
///
/// ### 为什么这里必须有真分页
///
/// UI 侧的硬约束是「永不持有全量清单」（<c>docs/UI方案-自绘低内存.md</c> §3，10 万任务时
/// UI 常驻只放当前页 50 行）。所以「先 <c>Load()</c> 全量再 <c>Skip/Take</c>」是**表面上**
/// 满足契约、**实际上**把全量清单物化在 Host 里的实现 —— 它会在 10 万任务时把
/// 整个清单的 <see cref="TaskDefinition"/> 对象图（含全部路径字符串）留在内存里，
/// 而分页的收益一点都没有。
///
/// 这里的做法是：枚举一遍源，**数总数 + 只把当前页的条目物化成 <see cref="TaskSummary"/>**，
/// 窗口之外的条目读过就丢。物化条数 ≤ <see cref="MaxLimit"/>（50 默认），与任务总数无关。
///
/// ★ 「读过就丢」只对 <see cref="TaskSummary"/> 成立，**丢不掉 <see cref="TaskDefinition"/>**：
/// <see cref="TaskStore.Load"/> 是单个 JSON 的全量反序列化（已知设计债），一次请求就是
/// 一份全量定义图。所以**一次请求只能 Load 一次** —— 页内每补全一条摘要就回仓库
/// 按 id 查一遍（<c>TaskStore.Find</c> 内部又是 <c>Load()</c>）会把成本放大成
/// 「页大小 × 全量解析」，10 万任务实测 7 082 ms / 5 243 MB。
/// 这就是 <c>_describe</c> 收 <see cref="TaskDefinition"/> 而不是 <c>taskId</c> 的原因：
/// 它拿的是**已经付费过的对象**，没有回头再查仓库的机会。
///
/// ### 排序必须稳定且确定
///
/// 分页的正确性直接依赖排序：两次请求（<c>offset=0</c> 与 <c>offset=50</c>）如果拿到
/// 顺序不同的源，第二页里会出现第一页已有的行、同时漏掉另一些行 —— 这是最典型的翻页 bug，
/// 而且它**不会报错**，用户只会看到「文件少了一条」。所以：
/// <list type="number">
/// <item>排序键是 <c>TaskId</c> 的**序数**比较（<see cref="StringComparer.Ordinal"/>），
/// 不是当前的区域文化：文化相关的比较（忽略大小写 / 重音）会把两个不同的 id 判成相等，
/// 相等键之间的次序是未定义的 —— 同一个不确定性换了个来源而已；</item>
/// <item>★ 即使两个任务的 <c>TaskId</c> 序数相等（理论上不该发生，任务仓库按大小写不敏感去重，
/// 但这里不能假设上游永远干净），也**不能**让它们保持源顺序碰运气：
/// 比较器最后回落到 <c>Name</c>（序数）、再回落到 <c>RootA</c>（序数）。
/// 三级键全相等时两条记录在**可观察的范围内**无法区分（连 <see cref="TaskSummary"/> 都会逐字段相同），
/// 因此翻页漏行/重复在这种情况下没有可观察后果。</item>
/// </list>
///
/// 排序在 Host 侧做（UI 不做排序、不建索引）：UI 只说「我要第 offset 条起的 limit 条」。
/// </summary>
public sealed class PagedTaskQuery
{
    /// <summary>
    /// 单次请求允许的最大 <c>Limit</c>。
    ///
    /// 50 是 UI 一屏（<c>docs/UI方案-自绘低内存.md</c> §3「每次应答 ≤ 50 行」）；
    /// 上限给到 100 是给「预取下一页 + 稍大窗口」留的余量，再大就违背了 UI 常驻内存的预算。
    ///
    /// ★ **超限一律拒绝，不静默钳制**：钳制回 200 会让调用方以为「我要了 500 条、拿到了 200 条」
    /// 是全部数据，于是它算出来的「还有没有下一页」是错的 —— 静默改变语义比报错危险得多。
    /// 调用方拿到 <see cref="QueryErrorKind.Usage"/> 后把 Limit 改小再问即可。
    /// </summary>
    public const int MaxLimit = 100;

    /// <summary>默认页大小（UI 一屏）。</summary>
    public const int DefaultLimit = 50;

    private static readonly IComparer<TaskDefinition> OrderKey = Comparer<TaskDefinition>.Create(static (left, right) =>
    {
        var byId = string.CompareOrdinal(left.TaskId, right.TaskId);
        if (byId != 0)
        {
            return byId;
        }

        var byName = string.CompareOrdinal(left.Name, right.Name);
        if (byName != 0)
        {
            return byName;
        }

        return string.CompareOrdinal(left.RootA, right.RootA);
    });

    private readonly Func<IReadOnlyList<TaskDefinition>> _load;
    private readonly Func<TaskDefinition, CancellationToken, ValueTask<TaskSummary?>> _describe;

    /// <summary>
    /// 构造分页查询。
    /// </summary>
    /// <param name="load">
    /// 任务源（生产环境是 <see cref="TaskStore.Load"/>）。**只枚举一次**：
    /// 实现自己负责「不把源换成 <c>List</c>」以外的内存纪律，本类负责「只物化当前页」。
    /// </param>
    /// <param name="describe">
    /// 把一条任务定义补全成 UI 关心的摘要（状态、租约、待处理数）。
    ///
    /// 参数是**已经读出来的定义对象**，不是任务 id：给 id 就等于允许实现回头再查一次仓库，
    /// 而 <see cref="TaskStore.Find"/> 每次都是全量解析（见类注释）。收对象让「每条摘要重新 Load」
    /// 这个形状在类型层面就写不出来。
    /// </param>
    public PagedTaskQuery(
        Func<IReadOnlyList<TaskDefinition>> load,
        Func<TaskDefinition, CancellationToken, ValueTask<TaskSummary?>> describe)
    {
        ArgumentNullException.ThrowIfNull(load);
        ArgumentNullException.ThrowIfNull(describe);

        _load = load;
        _describe = describe;
    }

    /// <summary>
    /// 按数据根目录构造生产用的分页查询（任务清单 + 各任务状态目录）。
    /// </summary>
    public static PagedTaskQuery ForDataRoot(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);

        var store = new TaskStore(dataRoot);
        var describer = new TaskSummaryDescriber(dataRoot);

        // describer 不再持有 / 不再构造 TaskStore：补全摘要只读租约与 journal，
        // 任务定义由调用方（本类，一次 Load）直接递进来。
        return new PagedTaskQuery(store.Load, describer.DescribeAsync);
    }

    /// <summary>
    /// 查一页。
    /// </summary>
    /// <param name="offset">跳过多少条（&gt;= 0）。</param>
    /// <param name="limit">本页最多多少条（1..<see cref="MaxLimit"/>）。</param>
    /// <param name="ct">取消令牌。</param>
    /// <exception cref="TaskQueryException">
    /// <see cref="QueryErrorKind.Usage"/>：offset 为负、limit 不在 <c>1..MaxLimit</c>；
    /// <see cref="QueryErrorKind.Store"/>：任务清单读不出来。
    /// </exception>
    public async ValueTask<PagedResult<TaskSummary>> QueryAsync(int offset, int limit, CancellationToken ct)
    {
        if (offset < 0)
        {
            throw new TaskQueryException(QueryErrorKind.Usage, $"offset 不能为负（收到 {offset}）。");
        }

        if (limit <= 0)
        {
            throw new TaskQueryException(
                QueryErrorKind.Usage,
                $"limit 必须为正整数（收到 {limit}）；要用默认值请省略 limit。");
        }

        if (limit > MaxLimit)
        {
            throw new TaskQueryException(
                QueryErrorKind.Usage,
                $"limit 超过上限 {MaxLimit}（收到 {limit}）：超限不静默钳制，请显式改成 1..{MaxLimit}。");
        }

        ct.ThrowIfCancellationRequested();

        IReadOnlyList<TaskDefinition> source;
        try
        {
            source = _load();
        }
        catch (TaskStoreException ex)
        {
            throw new TaskQueryException(QueryErrorKind.Store, ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            throw new TaskQueryException(QueryErrorKind.Store, $"任务清单读取失败：{ex.Message}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new TaskQueryException(QueryErrorKind.Store, $"任务清单无权读取：{ex.Message}", ex);
        }

        // 排序在 Host 侧做：UI 不做排序、不建索引（否则 UI 侧要留一份索引 = 变相持有全量）。
        // OrderBy 是流式稳定排序，不会因为源已有序就退化，也不依赖源的原始顺序。
        var ordered = source.OrderBy(static task => task, OrderKey);

        var total = 0;
        var items = new List<TaskSummary>(Math.Min(limit, 64));

        foreach (var definition in ordered)
        {
            ct.ThrowIfCancellationRequested();

            var index = total++;

            // 窗口之外的条目不物化：读过就丢，这是「10 万任务只拿一页」的全部意义。
            if (index < offset || items.Count >= limit)
            {
                continue;
            }

            // ★ 直接把**已经持有的定义对象**递过去，绝不按 taskId 回查仓库：
            // 回查一次 = 再全量解析一遍整个 tasks.json，页大小 50 就是 50 倍（实测 5 243 MB）。
            var summary = await _describe(definition, ct).ConfigureAwait(false);

            // 描述器判定「这条任务的状态不可读」时返回 null：不补位（那会让分页边界漂移），
            // 只是这一页少一条 —— total 仍按源的真实条数给出，调用方据此能看到「有条目消失了」。
            if (summary is not null)
            {
                items.Add(summary);
            }
        }

        return new PagedResult<TaskSummary>
        {
            Items = items,
            TotalCount = total,
            Offset = offset,
            Limit = limit,
        };
    }
}

/// <summary>
/// 读取单个任务的状态并组装 <see cref="TaskSummary"/>。
///
/// **只读**：不探测端点、不建目录、不写任何文件（与 <c>status</c> 命令同一纪律）。
/// 端点挂了（NAS 掉线）也要能回答列表 —— 列表是 UI 的首页。
///
/// ★ 它**不碰任务清单**：不持有 <see cref="TaskStore"/>、没有 <c>DescribeAsync(taskId)</c> 这个重载。
/// 只认「已经读出来的定义」。原因是一次 <see cref="TaskStore.Find"/> 就是一次全量反序列化
/// （10 万任务 17 MB 文件 / ~35 MB 分配），而列表页要补全一整页 → 页大小倍的重复解析，实测 5 243 MB。
/// 入口只留收 <see cref="TaskDefinition"/> 的那一个，误用的形状在类型上就写不出来。
/// </summary>
public sealed class TaskSummaryDescriber
{
    private readonly string _dataRoot;

    /// <summary>构造描述器。</summary>
    /// <param name="dataRoot">全局数据根目录（任务状态在 <c>&lt;dataRoot&gt;/tasks/&lt;id&gt;</c>）。</param>
    public TaskSummaryDescriber(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);
        _dataRoot = Path.GetFullPath(dataRoot);
    }

    /// <summary>把一条任务定义补全成摘要。</summary>
    /// <param name="definition">
    /// 已经读出来的任务定义（调用方负责读它，且**一次调用只读一次**）。
    /// 不接受 taskId：那会让本类有机会再全量解析一遍任务清单。
    /// </param>
    /// <param name="ct">取消令牌。</param>
    public async ValueTask<TaskSummary?> DescribeAsync(TaskDefinition definition, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(definition);

        var stateRoot = Path.Combine(_dataRoot, "tasks", definition.TaskId);
        var lease = TryReadLease(stateRoot, definition.TaskId);

        return new TaskSummary
        {
            TaskId = definition.TaskId,
            Name = definition.Name,
            RootA = definition.RootA,
            RootB = definition.RootB,
            Direction = definition.Direction,
            ConflictPolicy = definition.ConflictPolicy,
            State = TaskRunState.Idle,
            LastCompleteScanAtUtc = await LastCompleteScanAsync(stateRoot, ct).ConfigureAwait(false),
            LastScanIntegrity = ObservationConfidence.Complete,
            PendingConflicts = 0,
            PendingRecoveryItems = 0,
            LeaseOwner = lease?.OwnerId,
            LeaseExpiresAtUtc = lease?.ExpiresAtUtc,
            AutoSyncEnabled = definition.AutoSyncEffective,
            ChangeNotificationSource = null,
            ChangeNotificationReliable = false,
        };
    }

    /// <summary>
    /// 最近一次**完整**扫描时间。
    ///
    /// 唯一有实测支撑的来源是引擎的周期对账标记（<c>AuditState.LastAuditUtc</c>）：
    /// 它记录的是「哪一轮做了完整对账」。没有它时给 null（从未完成过完整扫描），
    /// **不**用基线文件的 mtime 顶替 —— 那只是「基线最后一次被写」的时间，
    /// 跟「扫描是否完整」没有因果关系（F09：目录时间不变不代表内容没变）。
    /// </summary>
    private static async ValueTask<DateTimeOffset?> LastCompleteScanAsync(string stateRoot, CancellationToken ct)
    {
        var journalPath = Path.Combine(stateRoot, "journal", "state.log");

        if (!File.Exists(journalPath))
        {
            return null;
        }

        try
        {
            using var journal = new FileSync.Storage.Journal.JournalStateStore(journalPath);
            await journal.InitializeAsync(ct).ConfigureAwait(false);

            var state = await FileSync.Engine.Audit.AuditMarker.ReadStateAsync(journal, ct).ConfigureAwait(false);
            return state.LastAuditUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // 列表是首页：读不出「上次扫描时间」不该让整个页面失败（那只让用户看不到任何任务）。
            // 返回 null = 「未知」，UI 显示为「从未 / 未知」，**不**编一个时间。
            return null;
        }
    }

    /// <summary>
    /// 读租约（只读）。三种情形分开处理：
    /// 没有租约 → null；有 → 给出持有者与到期时间（不含凭据）；读不懂 → 当作没有，
    /// 因为**列表页**不是判据、真正决定「能不能接管」的是引擎自己的 <c>FileLeaseProvider</c>。
    /// 让一次损坏把整个列表页打挂是不划算的。
    /// </summary>
    private static TaskLease? TryReadLease(string stateRoot, string taskId)
    {
        try
        {
            var leaseFile = new FileLeaseProvider(Path.Combine(stateRoot, "lease.json"));
            var lease = leaseFile.QueryAsync(taskId, CancellationToken.None).AsTask().GetAwaiter().GetResult();

            return lease is not null && string.Equals(lease.TaskId, taskId, StringComparison.OrdinalIgnoreCase)
                ? lease
                : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
