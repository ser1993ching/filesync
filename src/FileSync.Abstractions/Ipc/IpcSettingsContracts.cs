using FileSync.Abstractions.Tasks;

namespace FileSync.Abstractions.Ipc;

/// <summary>
/// 设置页的契约（T4.5）。
///
/// ### 范围（刻意最小）
///
/// 只做**排除规则**的增删。其余设置（方向、冲突策略、删除落点）仍然只能在建任务时定 ——
/// 改方向等于改同步语义，不该由一个随手点的按钮完成。
///
/// ### 写入仍走 Host 校验
///
/// UI 不自己判断规则写法合不合法：它把字符串发给 Host，
/// Host 校验后写任务清单并把**新的完整设置**回给 UI。
/// UI 显示的一律是 Host 认可的那份 —— 不做「本地先显示、Host 再说不行」。
/// </summary>
public sealed record TaskSettings
{
    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>任务名。</summary>
    public required string Name { get; init; }

    /// <summary>A 侧同步 root。</summary>
    public required string RootA { get; init; }

    /// <summary>B 侧同步 root。</summary>
    public required string RootB { get; init; }

    /// <summary>同步方向。</summary>
    public required SyncDirection Direction { get; init; }

    /// <summary>冲突策略。</summary>
    public required ConflictPolicy ConflictPolicy { get; init; }

    /// <summary>A 侧删除落点策略。</summary>
    public required DeleteMode DeleteModeA { get; init; }

    /// <summary>B 侧删除落点策略。</summary>
    public required DeleteMode DeleteModeB { get; init; }

    /// <summary>排除规则（原始写法，按写入顺序）。</summary>
    public IReadOnlyList<string> ExcludeRules { get; init; } = [];
}

/// <summary>请求读取任务设置。</summary>
public sealed record GetTaskSettingsRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "GetTaskSettings";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }
}

/// <summary>任务设置应答。</summary>
public sealed record GetTaskSettingsResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "GetTaskSettings";

    /// <summary>设置。</summary>
    public TaskSettings? Settings { get; init; }
}

/// <summary>请求新增一条排除规则。</summary>
public sealed record AddExcludeRuleRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "AddExcludeRule";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>规则写法（相对路径 + 通配符；末尾 <c>/</c> 表示目录前缀）。</summary>
    public required string Pattern { get; init; }
}

/// <summary>新增排除规则的应答。</summary>
public sealed record AddExcludeRuleResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "AddExcludeRule";

    /// <summary>写入后的完整设置（UI 显示的就是它）。</summary>
    public TaskSettings? Settings { get; init; }
}

/// <summary>请求删除一条排除规则。</summary>
public sealed record RemoveExcludeRuleRequest : IpcRequest
{
    /// <inheritdoc />
    public override string Kind => "RemoveExcludeRule";

    /// <summary>任务 id。</summary>
    public required string TaskId { get; init; }

    /// <summary>规则写法（与写入时完全一致才删得掉）。</summary>
    public required string Pattern { get; init; }
}

/// <summary>删除排除规则的应答。</summary>
public sealed record RemoveExcludeRuleResponse : IpcResponse
{
    /// <inheritdoc />
    public override string Kind => "RemoveExcludeRule";

    /// <summary>写入后的完整设置。</summary>
    public TaskSettings? Settings { get; init; }
}
