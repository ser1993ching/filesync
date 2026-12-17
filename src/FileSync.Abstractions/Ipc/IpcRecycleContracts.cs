namespace FileSync.Abstractions.Ipc;

/// <summary>
/// 回收区的契约（阶段 4 界面债：查看 / 定位 / 还原）。
///
/// ### 三条红线
///
/// <list type="number">
/// <item><b>查看是只读的</b>：<see cref="ListRecycleRequest"/> 与
/// <see cref="GetRecycleEntryRequest"/> 只读回收区，**不移动、不删除、不推进基线**。
/// 用户打开界面看一眼，不得产生任何写。</item>
/// <item><b>还原是显式动作</b>：<see cref="RestoreRecycleEntryRequest"/> 是这里**唯一的写命令**，
/// 由用户点「还原」并二次确认后才发出；Host 侧走的是
/// <c>RecycleArea.MoveOutAsync</c>（与引擎恢复器同一段端点原语）。</item>
/// <item><b>绝不覆盖</b>：目标已存在时 Host 一律拒绝并给出可读原因，
/// 与 KeepBoth「落点被占就递增、绝不覆盖」同一口径。</item>
/// </list>
///
/// ### 已知限制：还原目标只能是「推定目标」，不是精确还原
///
/// 回收区布局是 <c>&lt;state&gt;/recycle/&lt;yyyyMMdd&gt;/&lt;OperationId&gt;/&lt;原名&gt;</c>
/// （见 <c>RecyclePath</c>），**没有记录条目原来的相对路径** —— 只保留了 basename。
/// 所以一条 <c>a/sub/x.txt</c> 进回收区之后，回收区里只剩 <c>yyyyMMdd/&lt;op&gt;/x.txt</c>，
/// 「原来在 a/sub 下」这条信息已经丢了。
///
/// 因此：
/// <list type="bullet">
/// <item>界面给出的默认目标是「该侧同步 root 下的 basename」，只是**推定**；</item>
/// <item>用户必须能改这个目标（界面提供编辑），改完再确认；</item>
/// <item>接口与界面都必须**明说**「回收区未记录原始相对路径，以下为推定目标」，
/// 不许把它说成精确还原。</item>
/// </list>
///
/// 要修这条得改存储格式（<c>RecyclePath</c> 加字段或加 sidecar），
/// 那会碰 <c>tests/FileSync.Tests/Fixtures/net8-state</c> 的向后兼容门禁，
/// 不在界面卡的范围内 —— 记为已知限制，不在这里悄悄兜底。
/// </summary>

/// <summary>回收区条目一行的展示数据（**不含**任何写语义）。</summary>
public sealed record RecycleEntryInfo
{
    /// <summary>所属侧：<c>a</c> 或 <c>b</c>（回收区是逐侧的，A/B 各一个）。</summary>
    public required string Side { get; init; }

    /// <summary>回收区内的路径（相对回收根，形如 <c>20260102/op-1/x.txt</c>）。</summary>
    public required string RecyclePath { get; init; }

    /// <summary>原始文件名（basename；**原相对路径已丢失**，见类型注释）。</summary>
    public required string OriginalName { get; init; }

    /// <summary>产生该条目的操作编号。</summary>
    public required string OperationId { get; init; }

    /// <summary>进入回收区的时间（由日期分桶推出，UTC）。</summary>
    public required DateTimeOffset CreatedAtUtc { get; init; }

    /// <summary>长度（字节）；目录占位为 0。</summary>
    public required long Length { get; init; }

    /// <summary>条目类型：<c>File</c> 或 <c>Directory</c>（目录回收的占位目录）。</summary>
    public required string Kind { get; init; }

    /// <summary>
    /// 默认还原目标（相对该侧同步 root 的路径，即 basename）。
    ///
    /// ★ 这是**推定目标**：回收区没记原相对路径，界面必须据此提示，且允许用户修改。
    /// </summary>
    public required string SuggestedTarget { get; init; }
}

/// <summary>回收区摘要（列表抬头）。</summary>
public sealed record RecycleSummary
{
    /// <summary>两侧里**具备回收语义**的侧（如 <c>["a","b"]</c>）；空表示这个任务没有回收区。</summary>
    public IReadOnlyList<string> AvailableSides { get; init; } = [];

    /// <summary>本次查询覆盖的条目总数（跨所选侧）。</summary>
    public int TotalCount { get; init; }

    /// <summary>本次查询覆盖的条目总字节数（目录占位为 0）。</summary>
    public long TotalBytes { get; init; }

    /// <summary>一行说明（含「推定目标」这条限制的人话提示）。</summary>
    public required string Note { get; init; }
}

/// <summary>请求分页列出回收区条目（**只读**）。</summary>
public sealed record ListRecycleRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "ListRecycle";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>只看某一侧（<c>a</c> / <c>b</c>）；null = 两侧合并（按 A、B 顺序）。</summary>
    public string? Side { get; init; }

    /// <summary>起始下标。</summary>
    public int Offset { get; init; }

    /// <summary>本页最多多少条。</summary>
    public int Limit { get; init; } = 50;
}

/// <summary>回收区列表应答。</summary>
public sealed record ListRecycleResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "ListRecycle";

    /// <summary>本页条目（**只有这一页**：UI 永不持有全量清单）。</summary>
    public PagedResult<RecycleEntryInfo> Page { get; init; } = new()
    {
        Items = [],
        TotalCount = 0,
        Offset = 0,
        Limit = 0,
    };

    /// <summary>摘要。</summary>
    public RecycleSummary? Summary { get; init; }
}

/// <summary>请求查单个回收区条目（**只读**，会真的去 <c>InspectAsync</c> 一次）。</summary>
public sealed record GetRecycleEntryRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "GetRecycleEntry";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>所属侧（<c>a</c> / <c>b</c>）。</summary>
    public required string Side { get; init; }

    /// <summary>回收区路径（相对回收根）。</summary>
    public required string RecyclePath { get; init; }
}

/// <summary>单条目应答：**如实区分**实体文件 / 占位目录 / 已经不在了。</summary>
public sealed record GetRecycleEntryResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "GetRecycleEntry";

    /// <summary>条目（回收区里已经不在了时为 null）。</summary>
    public RecycleEntryInfo? Entry { get; init; }

    /// <summary>
    /// 实地探查到的类型：<c>File</c> / <c>Directory</c> / <c>Missing</c>。
    ///
    /// 与 <see cref="RecycleEntryInfo.Kind"/> 分开说：列表里的 Kind 来自枚举，
    /// 这里来自一次实地 <c>InspectAsync</c> —— 两者不一致时以本字段为准并如实告知。
    /// </summary>
    public required string ActualKind { get; init; }

    /// <summary>能不能还原（占位目录同样可还原；已经不在了就不行）。</summary>
    public bool Restorable { get; init; }

    /// <summary>一行说明（占位目录、已丢失等情形在这里说清）。</summary>
    public required string Note { get; init; }
}

/// <summary>请求把一条回收区条目还原到正式路径（**唯一的写命令**，需用户二次确认）。</summary>
public sealed record RestoreRecycleEntryRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "RestoreRecycleEntry";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>所属侧（<c>a</c> / <c>b</c>）。</summary>
    public required string Side { get; init; }

    /// <summary>回收区路径（相对回收根）。</summary>
    public required string RecyclePath { get; init; }

    /// <summary>
    /// 目标路径（相对该侧同步 root）。**默认是推定目标**（basename），用户可改。
    ///
    /// 校验：必须是合法相对路径（挡 <c>..</c> / 绝对路径 / 盘符 / 通配符），
    /// 且不得是状态目录或同步 root 本身。
    /// </summary>
    public required string TargetPath { get; init; }
}

/// <summary>还原应答。</summary>
public sealed record RestoreRecycleEntryResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "RestoreRecycleEntry";

    /// <summary>是否真的搬回去了。</summary>
    public bool Succeeded { get; init; }

    /// <summary>被拒绝时的原因分类（<c>TargetExists</c> / <c>TargetInvalid</c> / <c>NotInRecycle</c> / <c>Failed</c>）。</summary>
    public string? RefusalKind { get; init; }

    /// <summary>一句话结论（成功时写清落到哪里；拒绝时写清为什么、以及**源文件没被动**）。</summary>
    public string? Message { get; init; }
}
