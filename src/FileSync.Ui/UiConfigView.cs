using System.Globalization;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.State;
using FileSync.Abstractions.Tasks;

namespace FileSync.Ui;

/// <summary>配置字段的种类（决定按 Enter 时是编辑文本还是循环取值）。</summary>
public enum UiConfigFieldKind
{
    /// <summary>只读展示（任务 id）。</summary>
    ReadOnly = 0,

    /// <summary>文本字段：按 Enter 打开单行输入框。</summary>
    Text,

    /// <summary>枚举字段：按 Enter 循环到下一个取值。</summary>
    Enum,

    /// <summary>开关字段：按 Enter 切换是 / 否。</summary>
    Bool,

    /// <summary>一条排除规则：按 Enter 编辑文本，Delete 删除。</summary>
    ExcludeRule,
}

/// <summary>配置页里的一行（由 <see cref="UiConfigView"/> 按当前草稿生成）。</summary>
/// <param name="Key">字段键（窗口据此取说明；排除规则是 <c>exclude:i</c>）。</param>
/// <param name="Label">左侧标签。</param>
/// <param name="Value">右侧当前值（已格式化）。</param>
/// <param name="Kind">字段种类。</param>
/// <param name="ExcludeIndex">排除规则下标；非排除规则为 -1。</param>
public sealed record UiConfigField(
    string Key,
    string Label,
    string Value,
    UiConfigFieldKind Kind,
    int ExcludeIndex = -1);

/// <summary>
/// 配置详情画面的**纯状态**（无 Win32）。
///
/// 精简后的 UI 的核心画面：把一条同步任务的全部配置摆出来，
/// 支持逐字段编辑、增删排除规则、保存（保存必须经 Host 校验）。
///
/// ### 硬约束
///
/// <list type="number">
/// <item><b>UI 不判规则合不合法</b>：路径是否存在、目录是否重叠、排除规则写法、审计间隔、
/// 永久删除是否已承认 —— 全部由 Host 校验并回一句人话；UI 只做数字输入的格式转换；</item>
/// <item><b>显示的是 Host 认可的配置</b>：保存成功后用 Host 应答里的 <see cref="TaskConfig"/>
/// 覆盖草稿，不保留本地猜测；</item>
/// <item><b>改动必须显式保存</b>：<see cref="Dirty"/> 为真时返回列表要过二次确认；</item>
/// <item><b>不持有全量任务清单</b>：只持有当前这一条配置的草稿。</item>
/// </list>
/// </summary>
public sealed class UiConfigView
{
    private TaskConfig _draft = new();
    private readonly List<string> _excludes = [];
    private string _maxConcurrencyText = "1";
    private string _auditMaxRunsText = string.Empty;

    // 回收区保留策略（逐侧各一份）：上限 MB / 保留天数 / 单轮条数。
    // 三项都留空 = 未配置（用默认值）；改任何一项 = 整份策略显式化。
    private string _recycleMaxMbA = string.Empty;
    private string _recycleDaysA = string.Empty;
    private string _recycleEntriesA = string.Empty;
    private string _recycleMaxMbB = string.Empty;
    private string _recycleDaysB = string.Empty;
    private string _recycleEntriesB = string.Empty;

    // 任务状态目录瘦身策略（待办 #32）：总量上限 MB / 年龄门槛（分钟）/ 单轮文件数。
    // 三项都留空 = 未配置（用默认值）；改任何一项 = 整份策略显式化。
    private string _stateDirMaxMb = string.Empty;
    private string _stateDirMinAge = string.Empty;
    private string _stateDirMaxFiles = string.Empty;

    // 审计报告保留策略（待办 #24 ④）：份数上限 / 保留天数。
    // 两项都留空 = 未配置（用默认值）；改任何一项 = 整份策略显式化。
    private string _auditRetentionMaxReports = string.Empty;
    private string _auditRetentionMaxAgeDays = string.Empty;

    private string? _editKey;
    private bool _addingRule;

    /// <summary>
    /// 任务名是否还处于「自动生成」状态（新建时 true）：
    /// 选完 A / B 目录会自动更新任务名；用户一旦手动改过名称就不再覆盖。
    /// </summary>
    private bool _autoName;

    /// <summary>当前画面（打开配置后是 <see cref="UiScreen.ConfigDetail"/>）。</summary>
    public UiScreen Screen { get; private set; } = UiScreen.TaskList;

    /// <summary>任务 id（新建时为空）。</summary>
    public string TaskId => _draft.TaskId;

    /// <summary>任务名。</summary>
    public string TaskName => _draft.Name;

    /// <summary>是否是新建的任务配置。</summary>
    public bool IsNew { get; private set; }

    /// <summary>是否有未保存的改动。</summary>
    public bool Dirty { get; private set; }

    /// <summary>当前草稿。</summary>
    public TaskConfig Draft => _draft;

    /// <summary>选中行下标（-1 = 没有行）。</summary>
    public int SelectedIndex { get; private set; } = -1;

    /// <summary>状态行。</summary>
    public string? Status { get; private set; }

    /// <summary>错误行（与状态行互斥）。</summary>
    public string? Problem { get; private set; }

    /// <summary>当前字段列表（主字段 + 排除规则逐条）。</summary>
    public IReadOnlyList<UiConfigField> Fields => BuildFields();

    /// <summary>
    /// 当前草稿里的排除规则条数。
    ///
    /// ★ **不要读 <see cref="Draft"/> 的 <c>Exclude</c>**：那份草稿的排除规则列表
    /// 是**保存那一刻才拼出来的**（<see cref="BuildSavePayload"/> 里 <c>Exclude = [.. _excludes]</c>），
    /// 平时一直是空数组。而真正编辑中的规则存在 <c>_excludes</c> 里。
    /// 读错的话，配置概要会永远显示「排除规则 0 条」——
    /// 真机截图复核时发现的（右侧明明显示「排除规则 1」，左侧概要却说 0 条）。
    /// </summary>
    public int ExcludeCount => _excludes.Count;

    /// <summary>当前选中的字段（没有则 null）。</summary>
    public UiConfigField? SelectedField
    {
        get
        {
            var fields = BuildFields();

            return SelectedIndex >= 0 && SelectedIndex < fields.Count ? fields[SelectedIndex] : null;
        }
    }

    /// <summary>正在编辑的字段键（窗口用来决定输入框标题；未编辑为 null）。</summary>
    public string? EditingKey => _editKey;

    /// <summary>打开一条已有任务的配置。</summary>
    /// <param name="config">Host 给出的配置。</param>
    public void OpenExisting(TaskConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        Load(config);
        IsNew = false;
        _autoName = false;
        Dirty = false;
        Screen = UiScreen.ConfigDetail;
        SelectedIndex = 1;
        Status = "配置已加载。";
        Problem = null;
        CancelEdit();
    }

    /// <summary>打开新建任务配置（空草稿 + 产品默认值）。</summary>
    public void OpenNew()
    {
        Load(new TaskConfig());
        IsNew = true;
        _autoName = true;
        Dirty = false;
        Screen = UiScreen.ConfigDetail;
        SelectedIndex = 1;
        Status = "新建任务配置。";
        Problem = null;
        CancelEdit();
    }

    /// <summary>关闭配置页，回到任务列表。</summary>
    public void Close()
    {
        Screen = UiScreen.TaskList;
        Dirty = false;
        CancelEdit();
    }

    /// <summary>用 Host 认可的配置覆盖草稿（保存成功后调用）。</summary>
    /// <param name="saved">Host 回读确认后的配置。</param>
    /// <param name="created">是否新建。</param>
    public void MarkSaved(TaskConfig saved, bool created)
    {
        ArgumentNullException.ThrowIfNull(saved);

        Load(saved);
        IsNew = false;
        _autoName = false;
        Dirty = false;
        Screen = UiScreen.ConfigDetail;
        ClampSelection();
        Status = created
            ? $"已新建任务配置「{saved.Name}」。"
            : $"已保存任务配置「{saved.Name}」。";
        Problem = null;
        CancelEdit();
    }

    /// <summary>设置错误信息（清掉状态行）。</summary>
    public void SetProblem(string message)
    {
        Problem = message;
        Status = null;
    }

    /// <summary>设置状态信息（清掉错误行）。</summary>
    public void SetStatus(string message)
    {
        Status = message;
        Problem = null;
    }

    /// <summary>选中指定行（越界会被夹到合法范围）；返回选中项是否发生变化。</summary>
    public bool Select(int index)
    {
        var count = BuildFields().Count;

        if (count == 0)
        {
            var changed = SelectedIndex != -1;
            SelectedIndex = -1;
            return changed;
        }

        var next = Math.Clamp(index, 0, count - 1);

        if (next == SelectedIndex)
        {
            return false;
        }

        SelectedIndex = next;
        return true;
    }

    /// <summary>上下移动选中行；已在边界时返回 false。</summary>
    public bool Move(int delta)
    {
        if (delta == 0)
        {
            return false;
        }

        if (SelectedIndex < 0)
        {
            return Select(0);
        }

        return Select(SelectedIndex + delta);
    }

    /// <summary>翻页（按可见行数移动）。</summary>
    public bool Page(int delta, int pageSize) => Move(delta * Math.Max(1, pageSize));

    /// <summary>跳到第一行。</summary>
    public bool Home() => Select(0);

    /// <summary>跳到最后一行。</summary>
    public bool End() => Select(BuildFields().Count - 1);

    /// <summary>
    /// 循环当前枚举 / 开关字段的取值。
    /// </summary>
    /// <returns>字段支持循环时返回 true；文本 / 只读 / 排除规则返回 false。</returns>
    public bool CycleSelected()
    {
        var field = SelectedField;

        if (field is null)
        {
            return false;
        }

        switch (field.Key)
        {
            case "direction":
                _draft = _draft with
                {
                    Direction = _draft.Direction switch
                    {
                        SyncDirection.TwoWay => SyncDirection.OneWayToB,
                        SyncDirection.OneWayToB => SyncDirection.OneWayToA,
                        _ => SyncDirection.TwoWay,
                    },
                };
                break;

            case "conflictPolicy":
                _draft = _draft with
                {
                    ConflictPolicy = _draft.ConflictPolicy switch
                    {
                        ConflictPolicy.KeepBoth => ConflictPolicy.PreferNewer,
                        ConflictPolicy.PreferNewer => ConflictPolicy.PreferOlder,
                        ConflictPolicy.PreferOlder => ConflictPolicy.Manual,
                        _ => ConflictPolicy.KeepBoth,
                    },
                };
                break;

            case "deleteModeA":
                _draft = _draft with { DeleteModeA = NextDeleteMode(_draft.DeleteModeA) };
                break;

            case "deleteModeB":
                _draft = _draft with { DeleteModeB = NextDeleteMode(_draft.DeleteModeB) };
                break;

            case "ack":
                _draft = _draft with { AcknowledgeUnrecoverableDeletes = !_draft.AcknowledgeUnrecoverableDeletes };
                break;

            case "lease":
                _draft = _draft with { Lease = !_draft.Lease };
                break;

            case "autoSync":
                // 勾选框读写的是**生效值**：老任务的 AutoSync 是 null（按开算），
                // 直接取反 `_draft.AutoSync` 会变成 `!null` 编译不过/语义错。
                _draft = _draft with { AutoSync = !_draft.AutoSyncEffective };
                break;

            default:
                return false;
        }

        Dirty = true;
        Problem = null;

        if (_draft.DeleteModeA == DeleteMode.Permanent || _draft.DeleteModeB == DeleteMode.Permanent)
        {
            Status = _draft.AcknowledgeUnrecoverableDeletes
                ? "已选择永久删除，并已承认不可恢复删除。"
                : "已选择永久删除：需要同时把「承认不可恢复删除」设为「是」，否则保存会被 Host 拒绝。";
        }
        else
        {
            Status = "已修改（尚未保存）。";
        }

        return true;
    }

    /// <summary>
    /// 开始编辑当前文本 / 排除规则字段。
    /// </summary>
    /// <returns>输入框初值；当前字段不可编辑时返回 null。</returns>
    public string? BeginEditSelected()
    {
        var field = SelectedField;

        if (field is null)
        {
            return null;
        }

        switch (field.Key)
        {
            case "name":
                _editKey = field.Key;
                return _draft.Name;

            case "rootA":
                _editKey = field.Key;
                return _draft.RootA;

            case "rootB":
                _editKey = field.Key;
                return _draft.RootB;

            case "stateRootA":
                _editKey = field.Key;
                return _draft.StateRootA ?? string.Empty;

            case "stateRootB":
                _editKey = field.Key;
                return _draft.StateRootB ?? string.Empty;

            case "maxConcurrency":
                _editKey = field.Key;
                return _maxConcurrencyText;

            case "recycleMaxMbA":
                _editKey = field.Key;
                return _recycleMaxMbA;

            case "recycleDaysA":
                _editKey = field.Key;
                return _recycleDaysA;

            case "recycleEntriesA":
                _editKey = field.Key;
                return _recycleEntriesA;

            case "recycleMaxMbB":
                _editKey = field.Key;
                return _recycleMaxMbB;

            case "recycleDaysB":
                _editKey = field.Key;
                return _recycleDaysB;

            case "recycleEntriesB":
                _editKey = field.Key;
                return _recycleEntriesB;

            case "stateDirMaxMb":
                _editKey = field.Key;
                return _stateDirMaxMb;

            case "stateDirMinAge":
                _editKey = field.Key;
                return _stateDirMinAge;

            case "stateDirMaxFiles":
                _editKey = field.Key;
                return _stateDirMaxFiles;

            case "auditRetentionMaxReports":
                _editKey = field.Key;
                return _auditRetentionMaxReports;

            case "auditRetentionMaxAgeDays":
                _editKey = field.Key;
                return _auditRetentionMaxAgeDays;

            case "auditInterval":
                _editKey = field.Key;
                return _draft.AuditIntervalText ?? string.Empty;

            case "auditMaxRuns":
                _editKey = field.Key;
                return _auditMaxRunsText;

            case "credentialA":
                _editKey = field.Key;
                return _draft.CredentialTargetA ?? string.Empty;

            case "credentialB":
                _editKey = field.Key;
                return _draft.CredentialTargetB ?? string.Empty;

            default:
                if (field.Kind == UiConfigFieldKind.ExcludeRule)
                {
                    _editKey = field.Key;
                    return _excludes[field.ExcludeIndex];
                }

                return null;
        }
    }

    /// <summary>开始新增一条排除规则（返回输入框初值空串）。</summary>
    public string BeginAddRule()
    {
        _addingRule = true;
        _editKey = "exclude:new";
        Status = "输入排除规则后确认（还需要保存才会写入 Host）。";
        Problem = null;

        return string.Empty;
    }

    /// <summary>
    /// 提交输入框文本到当前正在编辑的字段 / 新排除规则。
    /// </summary>
    /// <returns>当时确实有正在编辑的目标才返回 true。</returns>
    public bool ApplyEditText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (_addingRule)
        {
            var rule = text.Trim();
            _excludes.Add(rule);
            _addingRule = false;
            _editKey = null;
            Dirty = true;
            Select(MainFieldCount + _excludes.Count - 1);
            Status = "已添加排除规则（尚未保存）。";
            Problem = null;
            return true;
        }

        if (_editKey is not { } key)
        {
            return false;
        }

        switch (key)
        {
            case "name":
                _draft = _draft with { Name = text };
                _autoName = false;
                break;

            case "rootA":
                SetSyncRoot("rootA", text);
                break;

            case "rootB":
                SetSyncRoot("rootB", text);
                break;

            case "stateRootA":
                _draft = _draft with { StateRootA = NullIfBlank(text) };
                break;

            case "stateRootB":
                _draft = _draft with { StateRootB = NullIfBlank(text) };
                break;

            case "maxConcurrency":
                _maxConcurrencyText = text;
                break;

            case "recycleMaxMbA":
                _recycleMaxMbA = text;
                break;

            case "recycleDaysA":
                _recycleDaysA = text;
                break;

            case "recycleEntriesA":
                _recycleEntriesA = text;
                break;

            case "recycleMaxMbB":
                _recycleMaxMbB = text;
                break;

            case "recycleDaysB":
                _recycleDaysB = text;
                break;

            case "recycleEntriesB":
                _recycleEntriesB = text;
                break;

            case "stateDirMaxMb":
                _stateDirMaxMb = text;
                break;

            case "stateDirMinAge":
                _stateDirMinAge = text;
                break;

            case "stateDirMaxFiles":
                _stateDirMaxFiles = text;
                break;

            case "auditRetentionMaxReports":
                _auditRetentionMaxReports = text;
                break;

            case "auditRetentionMaxAgeDays":
                _auditRetentionMaxAgeDays = text;
                break;

            case "auditInterval":
                _draft = _draft with { AuditIntervalText = NullIfBlank(text) };
                break;

            case "auditMaxRuns":
                _auditMaxRunsText = text;
                break;

            case "credentialA":
                _draft = _draft with { CredentialTargetA = NullIfBlank(text) };
                break;

            case "credentialB":
                _draft = _draft with { CredentialTargetB = NullIfBlank(text) };
                break;

            default:
                if (key.StartsWith("exclude:", StringComparison.Ordinal)
                    && int.TryParse(key["exclude:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                    && index >= 0
                    && index < _excludes.Count)
                {
                    _excludes[index] = text.Trim();
                }
                else
                {
                    return false;
                }

                break;
        }

        _editKey = null;
        Dirty = true;
        Status = "已修改（尚未保存）。";
        Problem = null;

        return true;
    }

    /// <summary>是否是同步根目录字段（A 端目录 / B 端目录）—— 这两个字段点开文件夹选择框。</summary>
    /// <param name="key">字段键。</param>
    public static bool IsSyncRootField(string key) => key is "rootA" or "rootB";

    /// <summary>取同步根目录字段的当前值（给文件夹选择框当初始目录）。</summary>
    /// <param name="key">只能是 <c>rootA</c> 或 <c>rootB</c>。</param>
    public string CurrentRoot(string key) => key switch
    {
        "rootA" => _draft.RootA,
        "rootB" => _draft.RootB,
        _ => string.Empty,
    };

    /// <summary>
    /// 应用文件夹选择框选中的目录（与手动输入走同一套字段更新与自动命名逻辑）。
    /// </summary>
    /// <param name="key">只能是 <c>rootA</c> 或 <c>rootB</c>。</param>
    /// <param name="path">选中的目录路径。</param>
    /// <returns>字段可应用时返回 true。</returns>
    public bool ApplyPickedDirectory(string key, string path)
    {
        ArgumentNullException.ThrowIfNull(path);

        if (!IsSyncRootField(key))
        {
            return false;
        }

        SetSyncRoot(key, path.Trim());
        _editKey = null;
        Dirty = true;
        Status = "已修改（尚未保存）。";
        Problem = null;

        return true;
    }

    /// <summary>取消当前编辑（不改草稿）。</summary>
    public void CancelEdit()
    {
        _editKey = null;
        _addingRule = false;
    }

    private void SetSyncRoot(string key, string value)
    {
        var rootA = key == "rootA" ? value : _draft.RootA;
        var rootB = key == "rootB" ? value : _draft.RootB;

        _draft = _draft with
        {
            RootA = rootA,
            RootB = rootB,
            Name = _autoName ? UiTaskNaming.FromRoots(rootA, rootB) : _draft.Name,
        };
    }

    /// <summary>
    /// 删除当前选中的排除规则（只改草稿，按 S 才写 Host）。
    /// </summary>
    /// <returns>被删掉的规则；当前行不是排除规则时返回 null。</returns>
    public string? RemoveSelectedRule()
    {
        var field = SelectedField;

        if (field is null || field.Kind != UiConfigFieldKind.ExcludeRule)
        {
            return null;
        }

        var removed = _excludes[field.ExcludeIndex];
        _excludes.RemoveAt(field.ExcludeIndex);
        Dirty = true;
        ClampSelection();
        Status = $"已删除排除规则「{removed}」（尚未保存）。";
        Problem = null;

        return removed;
    }

    /// <summary>
    /// 把当前草稿转换成可发给 Host 的配置（只做数字格式转换；业务校验在 Host）。
    /// </summary>
    public bool TryBuildConfig(out TaskConfig config, out string? error)
    {
        config = _draft;
        error = null;

        if (!int.TryParse(
                _maxConcurrencyText.Trim(),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var concurrency)
            || concurrency < 1)
        {
            error = $"传输并发上限必须是 ≥ 1 的整数（当前输入「{_maxConcurrencyText}」）。";
            return false;
        }

        int? auditMaxRuns = null;

        if (!string.IsNullOrWhiteSpace(_auditMaxRunsText))
        {
            if (!int.TryParse(
                    _auditMaxRunsText.Trim(),
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var parsed)
                || parsed < 1)
            {
                error = $"距上次审计最多轮数必须是 ≥ 1 的整数，或留空用默认值（当前输入「{_auditMaxRunsText}」）。";
                return false;
            }

            auditMaxRuns = parsed;
        }

        // 回收区策略（逐侧）：三项都空 = 未配置（用默认）；改一项 = 整份显式化。
        if (!TryBuildRecyclePolicy(_recycleMaxMbA, _recycleDaysA, _recycleEntriesA, "A", out var recycleA, out var recycleError))
        {
            error = recycleError;
            return false;
        }

        if (!TryBuildRecyclePolicy(_recycleMaxMbB, _recycleDaysB, _recycleEntriesB, "B", out var recycleB, out var recycleErrorB))
        {
            error = recycleErrorB;
            return false;
        }

        // 状态目录瘦身策略（待办 #32）：三项都空 = 未配置（用默认）；改一项 = 整份显式化。
        if (!TryBuildStateDirectoryPolicy(
                _stateDirMaxMb,
                _stateDirMinAge,
                _stateDirMaxFiles,
                out var stateDirectory,
                out var stateDirectoryError))
        {
            error = stateDirectoryError;
            return false;
        }

        // 审计报告保留策略（待办 #24 ④）：两项都空 = 未配置（用默认）；改一项 = 整份显式化。
        if (!TryBuildAuditReportRetention(
                _auditRetentionMaxReports,
                _auditRetentionMaxAgeDays,
                out var auditRetention,
                out var auditRetentionError))
        {
            error = auditRetentionError;
            return false;
        }

        config = _draft with
        {
            TaskId = (_draft.TaskId ?? string.Empty).Trim(),
            Name = (_draft.Name ?? string.Empty).Trim(),
            RootA = (_draft.RootA ?? string.Empty).Trim(),
            RootB = (_draft.RootB ?? string.Empty).Trim(),
            StateRootA = NullIfBlank(_draft.StateRootA),
            StateRootB = NullIfBlank(_draft.StateRootB),
            MaxTransferConcurrency = concurrency,
            AuditIntervalText = NullIfBlank(_draft.AuditIntervalText),
            AuditMaxRuns = auditMaxRuns,
            CredentialTargetA = NullIfBlank(_draft.CredentialTargetA),
            CredentialTargetB = NullIfBlank(_draft.CredentialTargetB),
            RecycleCleanupA = recycleA,
            RecycleCleanupB = recycleB,
            StateDirectory = stateDirectory,
            AuditReportRetention = auditRetention,
            Exclude = [.. _excludes],
        };

        return true;
    }

    /// <summary>
    /// 把两个输入框拼成审计报告保留策略（待办 #24 ④）。
    ///
    /// 两项都空 → 输出 null（未配置，Host 侧用默认 30 份 / 90 天）；
    /// 只填一项 → 另一项用默认值补齐。两项都必须 ≥ 1：
    /// 0 份 = 一份不留、0 天 = 刚写的也算过期，等于把「保留」变成「全删」。
    /// </summary>
    private static bool TryBuildAuditReportRetention(
        string maxReportsText,
        string maxAgeDaysText,
        out AuditReportRetentionPolicy? policy,
        out string? error)
    {
        policy = null;
        error = null;

        var defaults = new AuditReportRetentionPolicy();

        if (string.IsNullOrWhiteSpace(maxReportsText) && string.IsNullOrWhiteSpace(maxAgeDaysText))
        {
            return true;
        }

        var maxReports = defaults.MaxReports;
        var maxAgeDays = defaults.MaxAgeDays;

        if (!string.IsNullOrWhiteSpace(maxReportsText))
        {
            if (!int.TryParse(maxReportsText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedReports)
                || parsedReports < 1)
            {
                error = $"审计报告保留份数必须是 ≥ 1 的整数（0 会把刚写的报告也删掉）。当前输入「{maxReportsText.Trim()}」。";
                return false;
            }

            maxReports = parsedReports;
        }

        if (!string.IsNullOrWhiteSpace(maxAgeDaysText))
        {
            if (!int.TryParse(maxAgeDaysText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedDays)
                || parsedDays < 1)
            {
                error = $"审计报告保留天数必须是 ≥ 1 的整数（0 会把刚写的报告也当成过期）。当前输入「{maxAgeDaysText.Trim()}」。";
                return false;
            }

            maxAgeDays = parsedDays;
        }

        policy = new AuditReportRetentionPolicy
        {
            MaxReports = maxReports,
            MaxAgeDays = maxAgeDays,
        };

        return true;
    }

    /// <summary>
    /// 把三个输入框拼成某一侧的回收区策略。
    ///
    /// 三项都空 → 输出 null（未配置，Host 侧用默认值）；
    /// 只填一项 → 其余用默认值补齐（默认 2 GB / 120 天 / 1000 条）。
    /// </summary>
    private static bool TryBuildRecyclePolicy(
        string maxMbText,
        string daysText,
        string entriesText,
        string side,
        out RecycleCleanupPolicy? policy,
        out string? error)
    {
        policy = null;
        error = null;

        var defaults = new RecycleCleanupPolicy();

        if (string.IsNullOrWhiteSpace(maxMbText)
            && string.IsNullOrWhiteSpace(daysText)
            && string.IsNullOrWhiteSpace(entriesText))
        {
            return true;
        }

        const long oneMb = 1024 * 1024;
        var maxBytes = defaults.MaxBytes;
        var days = defaults.RetentionDays;
        var entries = defaults.MaxEntriesPerRun;

        if (!string.IsNullOrWhiteSpace(maxMbText))
        {
            if (!long.TryParse(maxMbText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var mb) || mb < 0)
            {
                error = $"{side} 侧回收区上限必须是 ≥ 0 的整数（单位 MB；0 表示不限）。当前输入「{maxMbText.Trim()}」。";
                return false;
            }

            if (mb > long.MaxValue / oneMb)
            {
                error = $"{side} 侧回收区上限太大（{mb} MB）—— 换算成字节会溢出。";
                return false;
            }

            maxBytes = mb * oneMb;
        }

        if (!string.IsNullOrWhiteSpace(daysText))
        {
            if (!int.TryParse(daysText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedDays) || parsedDays < 0)
            {
                error = $"{side} 侧回收区保留天数必须是 ≥ 0 的整数（0 表示不按时间清理）。当前输入「{daysText.Trim()}」。";
                return false;
            }

            days = parsedDays;
        }

        if (!string.IsNullOrWhiteSpace(entriesText))
        {
            if (!int.TryParse(entriesText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedEntries) || parsedEntries < 1)
            {
                error = $"{side} 侧回收区单轮条数必须是 ≥ 1 的整数。当前输入「{entriesText.Trim()}」。";
                return false;
            }

            entries = parsedEntries;
        }

        policy = new RecycleCleanupPolicy
        {
            Enabled = defaults.Enabled,
            MaxBytes = maxBytes,
            RetentionDays = days,
            MaxEntriesPerRun = entries,
        };

        return true;
    }

    /// <summary>
    /// 把三个输入框拼成状态目录瘦身策略（待办 #32）。
    ///
    /// 三项都空 → 输出 null（未配置，引擎用默认 4 GB / 10 分钟 / 200 个）；
    /// 只填一项 → 其余用默认值补齐。
    ///
    /// ⚠ 上限以 MB 编辑：**0 表示不限**（不是 0 字节上限）。
    /// </summary>
    private static bool TryBuildStateDirectoryPolicy(
        string maxMbText,
        string minAgeText,
        string maxFilesText,
        out StateDirectoryPolicy? policy,
        out string? error)
    {
        policy = null;
        error = null;

        var defaults = new StateDirectoryPolicy();

        if (string.IsNullOrWhiteSpace(maxMbText)
            && string.IsNullOrWhiteSpace(minAgeText)
            && string.IsNullOrWhiteSpace(maxFilesText))
        {
            return true;
        }

        const long oneMb = 1024 * 1024;
        var maxBytes = defaults.MaxTotalBytes;
        var minAge = defaults.MinimumAgeMinutes;
        var maxFiles = defaults.MaxFilesPerPass;

        if (!string.IsNullOrWhiteSpace(maxMbText))
        {
            if (!long.TryParse(maxMbText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var mb) || mb < 0)
            {
                error = $"状态目录总量上限必须是 ≥ 0 的整数（单位 MB；0 表示不限）。当前输入「{maxMbText.Trim()}」。";
                return false;
            }

            if (mb > long.MaxValue / oneMb)
            {
                error = $"状态目录总量上限太大（{mb} MB）—— 换算成字节会溢出。";
                return false;
            }

            maxBytes = mb * oneMb;
        }

        if (!string.IsNullOrWhiteSpace(minAgeText))
        {
            if (!int.TryParse(minAgeText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedAge) || parsedAge < 0)
            {
                error = $"状态目录年龄门槛必须是 ≥ 0 的整数（单位分钟；0 表示不用年龄门槛）。当前输入「{minAgeText.Trim()}」。";
                return false;
            }

            minAge = parsedAge;
        }

        if (!string.IsNullOrWhiteSpace(maxFilesText))
        {
            if (!int.TryParse(maxFilesText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedFiles) || parsedFiles < 1)
            {
                error = $"状态目录单轮文件数必须是 ≥ 1 的整数。当前输入「{maxFilesText.Trim()}」。";
                return false;
            }

            maxFiles = parsedFiles;
        }

        policy = new StateDirectoryPolicy
        {
            MaxTotalBytes = maxBytes,
            MinimumAgeMinutes = minAge,
            MaxFilesPerPass = maxFiles,
        };

        return true;
    }

    private static string DisplayRecycleMb(string text) =>
        string.IsNullOrWhiteSpace(text) ? "（默认 2048）" : text.Trim();

    private static string DisplayRecycleDays(string text) =>
        string.IsNullOrWhiteSpace(text) ? "（默认 120）" : text.Trim();

    private static string DisplayRecycleEntries(string text) =>
        string.IsNullOrWhiteSpace(text) ? "（默认 1000）" : text.Trim();

    private static string DisplayStateDirMb(string text) =>
        string.IsNullOrWhiteSpace(text) ? "（默认 4096）" : text.Trim();

    private static string DisplayStateDirAge(string text) =>
        string.IsNullOrWhiteSpace(text) ? "（默认 10）" : text.Trim();

    private static string DisplayStateDirFiles(string text) =>
        string.IsNullOrWhiteSpace(text) ? "（默认 200）" : text.Trim();

    /// <summary>取字段的说明文字（给右下详情区显示）。</summary>
    /// <param name="field">字段。</param>
    public static string FieldHint(UiConfigField field)
    {
        ArgumentNullException.ThrowIfNull(field);

        if (field.Kind == UiConfigFieldKind.ExcludeRule)
        {
            const string Syntax = "排除规则：相对路径通配（* 与 ? 不跨 /；** 跨任意层；末尾 / = 整个目录；*.log 这类单段通配自动跨任意层）。";

            // ★ 选中某条规则时，把**这条规则实际能排掉什么**回显出来。
            //   光给语法说明不够：「node_modules」语法合法却排不掉 node_modules/pkg.js，
            //   而这种误写是静默的 —— 用户以为排掉了，实际全量同步。
            if (!field.Value.Contains('（', StringComparison.Ordinal)
                && ExcludeRuleSet.TryParse(field.Value, out var rule, out _))
            {
                return Syntax + "当前这条 → " + rule.DescribeScope();
            }

            return Syntax;
        }

        return field.Key switch
        {
            "taskId" => "任务 id 由 Host 在首次保存时生成；之后不可修改。",
            "name" => "任务显示名（新建时按 A / B 目录自动生成，手动改名后不再自动覆盖）。",
            "rootA" => "A 端同步目录（点击或按 Enter 打开文件夹选择框；只支持目录，不接受文件）。",
            "rootB" => "B 端同步目录（点击或按 Enter 打开文件夹选择框；只支持目录，不接受文件）。",
            "direction" => "同步方向：切换取值。",
            "conflictPolicy" => "冲突策略：切换取值。引擎当前只实现 KeepBoth。",
            "deleteModeA" => "A 侧删除策略：回收区（可恢复）或永久删除（不可恢复）。",
            "deleteModeB" => "B 侧删除策略：回收区（可恢复）或永久删除（不可恢复）。",
            "ack" => "选择永久删除时必须设为「是」，否则 Host 会拒绝保存。",
            "stateRootA" => "A 侧端点数据目录（回收区落点）；留空 = 默认落在 A 端 root 内的 .filesync-trash（同一卷，回收走原子改名）。",
            "stateRootB" => "B 侧端点数据目录（回收区落点）；留空 = 默认落在 B 端 root 内的 .filesync-trash（同一卷，回收走原子改名）。",
            "maxConcurrency" => "传输并发上限（≥ 1）。",
            "recycleMaxMbA" => "A 侧回收区字节上限（MB）；0 = 不限。留空 = 默认 2048 MB（2 GB）。",
            "recycleDaysA" => "A 侧回收区条目保留天数；0 = 不按时间清理。留空 = 默认 120 天。",
            "recycleEntriesA" => "A 侧回收区单轮最多清理几条（≥ 1）。留空 = 默认 1000。",
            "recycleMaxMbB" => "B 侧回收区字节上限（MB）；0 = 不限。留空 = 默认 2048 MB（2 GB）。",
            "recycleDaysB" => "B 侧回收区条目保留天数；0 = 不按时间清理。留空 = 默认 120 天。",
            "recycleEntriesB" => "B 侧回收区单轮最多清理几条（≥ 1）。留空 = 默认 1000。",
            "stateDirMaxMb" => "任务状态目录总量上限（MB）；0 = 不限。留空 = 默认 4096 MB（4 GB）。",
            "stateDirMinAge" => "状态目录里「不在用中」的年龄门槛（分钟）；不足这个时长的文件本轮跳过。留空 = 默认 10 分钟。",
            "stateDirMaxFiles" => "状态目录单轮最多清理几个文件（≥ 1）。留空 = 默认 200。",
            "auditRetentionMaxReports" => "审计报告最多保留几份（≥ 1，含刚写的那份）。留空 = 默认 30 份。",
            "auditRetentionMaxAgeDays" => "审计报告最多保留几天（≥ 1）。留空 = 默认 90 天。",
            "auditInterval" => "周期对账间隔（如 24h / 90m / 7d）；留空 = 不启用。",
            "auditMaxRuns" => "距上次审计最多允许跑多少轮；留空 = 默认 24。",
            "credentialA" => "A 侧凭据目标名（仅远端共享可设；只存目标名，不存密钥）。",
            "credentialB" => "B 侧凭据目标名（仅远端共享可设）。",
            "lease" => "多客户端任务租约开关。",
            _ => string.Empty,
        };
    }

    private static DeleteMode NextDeleteMode(DeleteMode current) =>
        current == DeleteMode.Recycle ? DeleteMode.Permanent : DeleteMode.Recycle;

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private void Load(TaskConfig config)
    {
        _draft = config with
        {
            TaskId = config.TaskId ?? string.Empty,
            Name = config.Name ?? string.Empty,
            RootA = config.RootA ?? string.Empty,
            RootB = config.RootB ?? string.Empty,
            Exclude = [],
        };

        _excludes.Clear();

        if (config.Exclude is { Count: > 0 } excludes)
        {
            _excludes.AddRange(excludes);
        }

        _maxConcurrencyText = Math.Max(1, config.MaxTransferConcurrency).ToString(CultureInfo.InvariantCulture);
        _auditMaxRunsText = config.AuditMaxRuns?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

        LoadRecycleTexts(ref _recycleMaxMbA, ref _recycleDaysA, ref _recycleEntriesA, config.RecycleCleanupA);
        LoadRecycleTexts(ref _recycleMaxMbB, ref _recycleDaysB, ref _recycleEntriesB, config.RecycleCleanupB);

        LoadStateDirectoryTexts(config.StateDirectory);
        LoadAuditReportRetentionTexts(config.AuditReportRetention);
    }

    /// <summary>
    /// 把审计报告保留策略灌进两个输入框（null = 未配置 → 两个框都空）。
    /// </summary>
    private void LoadAuditReportRetentionTexts(AuditReportRetentionPolicy? policy)
    {
        if (policy is null)
        {
            _auditRetentionMaxReports = string.Empty;
            _auditRetentionMaxAgeDays = string.Empty;
            return;
        }

        _auditRetentionMaxReports = policy.MaxReports.ToString(CultureInfo.InvariantCulture);
        _auditRetentionMaxAgeDays = policy.MaxAgeDays.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 把状态目录瘦身策略灌进三个输入框（null = 未配置 → 三个框都空）。
    /// </summary>
    private void LoadStateDirectoryTexts(StateDirectoryPolicy? policy)
    {
        if (policy is null)
        {
            _stateDirMaxMb = string.Empty;
            _stateDirMinAge = string.Empty;
            _stateDirMaxFiles = string.Empty;
            return;
        }

        // 上限以 MB 编辑（用户看的是 MB）；向上取整，不让已配的上限因为显示而变小。
        const long oneMb = 1024 * 1024;
        var mb = policy.MaxTotalBytes <= 0 ? 0 : (policy.MaxTotalBytes + oneMb - 1) / oneMb;

        _stateDirMaxMb = mb.ToString(CultureInfo.InvariantCulture);
        _stateDirMinAge = policy.MinimumAgeMinutes.ToString(CultureInfo.InvariantCulture);
        _stateDirMaxFiles = policy.MaxFilesPerPass.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 把某一侧的回收区策略灌进三个输入框（null = 未配置 → 三个框都空）。
    /// </summary>
    private static void LoadRecycleTexts(
        ref string maxMbText,
        ref string daysText,
        ref string entriesText,
        RecycleCleanupPolicy? policy)
    {
        if (policy is null)
        {
            maxMbText = string.Empty;
            daysText = string.Empty;
            entriesText = string.Empty;
            return;
        }

        // 上限以 MB 编辑（用户看的是 MB）；向上取整，不让已配的上限因为显示而变小。
        const long oneMb = 1024 * 1024;
        var mb = policy.MaxBytes <= 0 ? 0 : (policy.MaxBytes + oneMb - 1) / oneMb;

        maxMbText = mb.ToString(CultureInfo.InvariantCulture);
        daysText = policy.RetentionDays.ToString(CultureInfo.InvariantCulture);
        entriesText = policy.MaxEntriesPerRun.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>主字段数（不含排除规则）。</summary>
    private const int MainFieldCountValue = 29;

    private int MainFieldCount => MainFieldCountValue;

    private List<UiConfigField> BuildFields()
    {
        var fields = new List<UiConfigField>(MainFieldCount + _excludes.Count)
        {
            new("taskId", "任务 ID", string.IsNullOrEmpty(_draft.TaskId) ? "（保存时生成）" : _draft.TaskId, UiConfigFieldKind.ReadOnly),
            new("name", "任务名称", _draft.Name, UiConfigFieldKind.Text),
            new("rootA", "A 端目录", _draft.RootA, UiConfigFieldKind.Text),
            new("rootB", "B 端目录", _draft.RootB, UiConfigFieldKind.Text),
            new("direction", "同步方向", FormatDirection(_draft.Direction), UiConfigFieldKind.Enum),
            new("conflictPolicy", "冲突策略", FormatConflictPolicy(_draft.ConflictPolicy), UiConfigFieldKind.Enum),
            new("deleteModeA", "A 侧删除", FormatDeleteMode(_draft.DeleteModeA), UiConfigFieldKind.Enum),
            new("deleteModeB", "B 侧删除", FormatDeleteMode(_draft.DeleteModeB), UiConfigFieldKind.Enum),
            new("ack", "承认不可恢复删除", _draft.AcknowledgeUnrecoverableDeletes ? "是" : "否", UiConfigFieldKind.Bool),
            new("stateRootA", "A 端状态目录", _draft.StateRootA ?? "（默认：root 内 .filesync-trash）", UiConfigFieldKind.Text),
            new("stateRootB", "B 端状态目录", _draft.StateRootB ?? "（默认：root 内 .filesync-trash）", UiConfigFieldKind.Text),
            new("maxConcurrency", "传输并发上限", _maxConcurrencyText, UiConfigFieldKind.Text),
            new("recycleMaxMbA", "A 侧回收区上限（MB）", DisplayRecycleMb(_recycleMaxMbA), UiConfigFieldKind.Text),
            new("recycleDaysA", "A 侧回收区保留天数", DisplayRecycleDays(_recycleDaysA), UiConfigFieldKind.Text),
            new("recycleEntriesA", "A 侧回收区单轮条数", DisplayRecycleEntries(_recycleEntriesA), UiConfigFieldKind.Text),
            new("recycleMaxMbB", "B 侧回收区上限（MB）", DisplayRecycleMb(_recycleMaxMbB), UiConfigFieldKind.Text),
            new("recycleDaysB", "B 侧回收区保留天数", DisplayRecycleDays(_recycleDaysB), UiConfigFieldKind.Text),
            new("recycleEntriesB", "B 侧回收区单轮条数", DisplayRecycleEntries(_recycleEntriesB), UiConfigFieldKind.Text),
            new("auditInterval", "审计间隔", _draft.AuditIntervalText ?? "（不启用）", UiConfigFieldKind.Text),
            new("auditMaxRuns", "审计最多轮数", string.IsNullOrEmpty(_auditMaxRunsText) ? "（默认 24）" : _auditMaxRunsText, UiConfigFieldKind.Text),
            new("autoSync", "自动同步", _draft.AutoSyncEffective ? "是" : "否", UiConfigFieldKind.Bool),
            new("credentialA", "A 端凭据目标", _draft.CredentialTargetA ?? "（未设置）", UiConfigFieldKind.Text),
            new("credentialB", "B 端凭据目标", _draft.CredentialTargetB ?? "（未设置）", UiConfigFieldKind.Text),
            new("lease", "任务租约", _draft.Lease ? "是" : "否", UiConfigFieldKind.Bool),
            // 状态目录瘦身（待办 #32）放在**最后**：前面的字段下标是 UI 契约的一部分
            // （测试与「跳转到第 N 项」的操作都按位置来），插在中间会挪动别人的下标。
            new("stateDirMaxMb", "状态目录上限（MB）", DisplayStateDirMb(_stateDirMaxMb), UiConfigFieldKind.Text),
            new("stateDirMinAge", "状态目录年龄门槛（分钟）", DisplayStateDirAge(_stateDirMinAge), UiConfigFieldKind.Text),
            new("stateDirMaxFiles", "状态目录单轮文件数", DisplayStateDirFiles(_stateDirMaxFiles), UiConfigFieldKind.Text),
            // 审计报告保留（待办 #24 ④）同样放最后：既有字段下标一个不动。
            new(
                "auditRetentionMaxReports",
                "审计报告保留份数",
                string.IsNullOrEmpty(_auditRetentionMaxReports) ? "（默认 30）" : _auditRetentionMaxReports,
                UiConfigFieldKind.Text),
            new(
                "auditRetentionMaxAgeDays",
                "审计报告保留天数",
                string.IsNullOrEmpty(_auditRetentionMaxAgeDays) ? "（默认 90）" : _auditRetentionMaxAgeDays,
                UiConfigFieldKind.Text),
        };

        for (var i = 0; i < _excludes.Count; i++)
        {
            var value = string.IsNullOrEmpty(_excludes[i]) ? "（空）" : _excludes[i];
            fields.Add(new UiConfigField($"exclude:{i}", $"排除规则 {i + 1}", value, UiConfigFieldKind.ExcludeRule, i));
        }

        return fields;
    }

    private void ClampSelection()
    {
        var count = BuildFields().Count;
        SelectedIndex = count == 0 ? -1 : Math.Clamp(SelectedIndex < 0 ? 0 : SelectedIndex, 0, count - 1);
    }

    private static string FormatDirection(SyncDirection direction) => direction switch
    {
        SyncDirection.TwoWay => "双向（A ↔ B）",
        SyncDirection.OneWayToB => "仅 A → B",
        SyncDirection.OneWayToA => "仅 B → A",
        _ => direction.ToString(),
    };

    private static string FormatConflictPolicy(ConflictPolicy policy) => policy switch
    {
        ConflictPolicy.KeepBoth => "全保留（KeepBoth）",
        ConflictPolicy.PreferNewer => "以较新为准（PreferNewer，引擎未实现）",
        ConflictPolicy.PreferOlder => "以较旧为准（PreferOlder，引擎未实现）",
        ConflictPolicy.Manual => "人工处理（Manual，引擎未实现）",
        _ => policy.ToString(),
    };

    private static string FormatDeleteMode(DeleteMode mode) => mode switch
    {
        DeleteMode.Recycle => "回收区（可恢复）",
        DeleteMode.Permanent => "永久删除（不可恢复）",
        _ => mode.ToString(),
    };
}
