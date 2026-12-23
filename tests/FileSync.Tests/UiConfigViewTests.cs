using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Tasks;
using FileSync.Ui;

namespace FileSync.Tests;

/// <summary>
/// 精简 UI 的配置详情画面（<see cref="UiConfigView"/>）纯逻辑。
///
/// 重点守住：
/// <list type="number">
/// <item>字段来自 Host 配置，默认值符合产品决策（TwoWay / KeepBoth / Recycle）；</item>
/// <item>枚举 / 开关按 Enter 循环，文本按 Enter 编辑；</item>
/// <item>排除规则可增删，改动先留在草稿里（按 S 才保存）；</item>
/// <item>数字字段只做格式转换，业务校验留给 Host。</item>
/// </list>
/// </summary>
public sealed class UiConfigViewTests
{
    private static TaskConfig SampleConfig() => new()
    {
        TaskId = "t1",
        Name = "任务一",
        RootA = "C:\\A",
        RootB = "D:\\B",
        Direction = SyncDirection.TwoWay,
        ConflictPolicy = ConflictPolicy.KeepBoth,
        DeleteModeA = DeleteMode.Recycle,
        DeleteModeB = DeleteMode.Recycle,
        MaxTransferConcurrency = 2,
        AuditIntervalText = "24h",
        AuditMaxRuns = 24,
        Exclude = ["*.tmp", "build/"],
    };

    [Fact]
    public void 打开已有配置_显示全部字段与排除规则()
    {
        var view = new UiConfigView();

        view.OpenExisting(SampleConfig());

        Assert.Equal(UiScreen.ConfigDetail, view.Screen);
        Assert.Equal("t1", view.TaskId);
        Assert.False(view.IsNew);
        Assert.False(view.Dirty);
        // 29 个主字段（待办 #32 新增 3 个状态目录瘦身字段、#24 ④ 新增 2 个审计报告保留字段）+ 2 条排除规则。
        Assert.Equal(29 + 2, view.Fields.Count);
        Assert.Equal("任务一", view.SelectedField!.Value);
        Assert.Contains("*.tmp", view.Fields.Select(f => f.Value));
        Assert.Contains("build/", view.Fields.Select(f => f.Value));
    }

    [Fact]
    public void 新建配置_默认值符合产品决策()
    {
        var view = new UiConfigView();

        view.OpenNew();

        Assert.Equal(UiScreen.ConfigDetail, view.Screen);
        Assert.True(view.IsNew);
        Assert.Equal(string.Empty, view.TaskId);
        Assert.Equal(SyncDirection.TwoWay, view.Draft.Direction);
        Assert.Equal(ConflictPolicy.KeepBoth, view.Draft.ConflictPolicy);
        Assert.Equal(DeleteMode.Recycle, view.Draft.DeleteModeA);
        Assert.Equal(DeleteMode.Recycle, view.Draft.DeleteModeB);
        Assert.False(view.Draft.AcknowledgeUnrecoverableDeletes);
        Assert.Equal(1, view.Draft.MaxTransferConcurrency);
    }

    [Fact]
    public void 选中项移动不越界()
    {
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig());

        Assert.Equal(1, view.SelectedIndex);

        Assert.True(view.Move(1));
        Assert.Equal(2, view.SelectedIndex);

        Assert.True(view.End());
        Assert.Equal(view.Fields.Count - 1, view.SelectedIndex);

        Assert.False(view.Move(1));
        Assert.Equal(view.Fields.Count - 1, view.SelectedIndex);

        Assert.True(view.Home());
        Assert.Equal(0, view.SelectedIndex);

        Assert.False(view.Move(-1));
        Assert.Equal(0, view.SelectedIndex);
    }

    [Fact]
    public void 枚举字段按Enter循环并标记未保存()
    {
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig());
        view.Select(4); // direction

        Assert.Equal("direction", view.SelectedField!.Key);
        Assert.True(view.CycleSelected());
        Assert.Equal(SyncDirection.OneWayToB, view.Draft.Direction);
        Assert.True(view.Dirty);

        Assert.True(view.CycleSelected());
        Assert.Equal(SyncDirection.OneWayToA, view.Draft.Direction);

        Assert.True(view.CycleSelected());
        Assert.Equal(SyncDirection.TwoWay, view.Draft.Direction);
    }

    [Fact]
    public void 开关字段按Enter切换()
    {
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig());
        view.Select(8); // ack

        Assert.True(view.CycleSelected());
        Assert.True(view.Draft.AcknowledgeUnrecoverableDeletes);
        Assert.True(view.CycleSelected());
        Assert.False(view.Draft.AcknowledgeUnrecoverableDeletes);
    }

    [Fact]
    public void 文本字段编辑提交后改草稿_取消不改()
    {
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig());
        view.Select(1); // name

        Assert.Equal("任务一", view.BeginEditSelected());
        Assert.True(view.ApplyEditText("改名"));
        Assert.Equal("改名", view.Draft.Name);
        Assert.True(view.Dirty);

        Assert.Equal("改名", view.BeginEditSelected());
        view.CancelEdit();
        Assert.Equal("改名", view.Draft.Name);
    }

    /// <summary>
    /// ★ 选中一条排除规则时，提示里必须把「这条规则实际能排掉什么」回显出来。
    ///
    /// 光给语法说明不够：<c>node_modules</c> 语法合法却排不掉 <c>node_modules/pkg.js</c>，
    /// 而 UI 是用户唯一能看到带 ⚠ 警告的地方（status 命令行很多人不看）。
    /// </summary>
    [Fact]
    public void 排除规则提示回显实际生效范围()
    {
        var missingSlash = new UiConfigField("exclude:0", "排除规则 1", "node_modules", UiConfigFieldKind.ExcludeRule, 0);
        var hint = UiConfigView.FieldHint(missingSlash);

        Assert.Contains("⚠", hint, StringComparison.Ordinal);
        Assert.Contains("node_modules/", hint, StringComparison.Ordinal);

        // 写对了就不该吓用户。
        var correct = new UiConfigField("exclude:0", "排除规则 1", "node_modules/", UiConfigFieldKind.ExcludeRule, 0);
        Assert.DoesNotContain("⚠", UiConfigView.FieldHint(correct), StringComparison.Ordinal);

        // 单段通配现在自动跨层，也不再警告。
        var wildcard = new UiConfigField("exclude:0", "排除规则 1", "*.log", UiConfigFieldKind.ExcludeRule, 0);
        var wildcardHint = UiConfigView.FieldHint(wildcard);
        Assert.DoesNotContain("⚠", wildcardHint, StringComparison.Ordinal);
        Assert.Contains("任意层级", wildcardHint, StringComparison.Ordinal);
    }

    [Fact]
    public void 新增与删除排除规则只改草稿()
    {
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig());

        Assert.Equal(string.Empty, view.BeginAddRule());
        Assert.True(view.ApplyEditText("node_modules/"));
        Assert.Contains("node_modules/", view.Fields.Select(f => f.Value));
        Assert.Equal(view.Fields.Count - 1, view.SelectedIndex);
        Assert.True(view.Dirty);

        var removed = view.RemoveSelectedRule();
        Assert.Equal("node_modules/", removed);
        Assert.DoesNotContain("node_modules/", view.Fields.Select(f => f.Value));
    }

    [Fact]
    public void 非排除规则行按删除返回null()
    {
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig());
        view.Select(1); // name

        Assert.Null(view.RemoveSelectedRule());
    }

    [Fact]
    public void 排除规则条数不能从草稿的Exclude里读()
    {
        // ★ 回归用例（真机截图复核时发现的显示 bug）：
        // 配置概要那行写的是「字段：N 项 + 排除规则 M 条」，
        // 当时 M 读的是 <c>view.Draft.Exclude.Count</c> ——
        // 而 <c>Draft</c> 的排除规则列表是**保存那一刻才拼出来的**，
        // 平时恒为空数组。于是右侧明明显示「排除规则 1」，左侧概要却一直显示「0 条」。
        //
        // 正确的读法是 <see cref="UiConfigView.ExcludeCount"/>（编辑中的那一份）。
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig());

        // SampleConfig 自带两条规则（*.tmp、build/）。
        Assert.Equal(2, view.ExcludeCount);

        view.BeginAddRule();
        Assert.True(view.ApplyEditText("node_modules/"));

        Assert.Equal(3, view.ExcludeCount);
        Assert.Equal(view.Fields.Count - 3, view.Fields.Count - view.ExcludeCount);

        // 草稿的 Exclude 仍然是空的 —— 这正是必须走 ExcludeCount 的原因。
        Assert.Empty(view.Draft.Exclude ?? []);

        // 删掉刚加的那条（新增后光标停在最后一条）。
        Assert.Equal("node_modules/", view.RemoveSelectedRule());

        Assert.Equal(2, view.ExcludeCount);
    }

    [Fact]
    public void 保存成功用Host应答覆盖草稿并清掉未保存标记()
    {
        var view = new UiConfigView();
        view.OpenNew();
        view.Select(1);
        view.BeginEditSelected();
        view.ApplyEditText("新任务");
        Assert.True(view.Dirty);

        view.MarkSaved(SampleConfig(), created: true);

        Assert.False(view.IsNew);
        Assert.False(view.Dirty);
        Assert.Equal("t1", view.TaskId);
        Assert.Contains("已新建", view.Status!, StringComparison.Ordinal);
    }

    [Fact]
    public void 并发数字非法时本地转换失败_不假装保存()
    {
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig());
        view.Select(11); // maxConcurrency

        Assert.Equal("2", view.BeginEditSelected());
        view.ApplyEditText("abc");

        Assert.False(view.TryBuildConfig(out _, out var error));
        Assert.Contains("并发", error!, StringComparison.Ordinal);
    }

    [Fact]
    public void 自动同步字段_老任务缺省显示为是_切换后变显式否()
    {
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig()); // AutoSync = null（老任务）

        var field = view.Fields.Single(f => f.Key == "autoSync");

        Assert.Equal("是", field.Value);

        view.Select(20); // autoSync

        Assert.Equal("autoSync", view.SelectedField!.Key);
        Assert.True(view.CycleSelected());
        Assert.False(view.Draft.AutoSync);
        Assert.True(view.Dirty);

        // 再切回去：变成**显式 true**，不是回到 null（勾选框只能写两态）。
        Assert.True(view.CycleSelected());
        Assert.True(view.Draft.AutoSync);
    }

    [Fact]
    public void 新建任务时自动同步默认开启()
    {
        var view = new UiConfigView();

        view.OpenNew();

        Assert.True(view.Draft.AutoSyncEffective);
    }

    [Fact]
    public void 构建配置时把草稿字段与排除规则一起带上()
    {
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig());
        view.Select(4);
        view.CycleSelected();

        Assert.True(view.TryBuildConfig(out var config, out var error));
        Assert.Null(error);
        Assert.Equal(SyncDirection.OneWayToB, config.Direction);
        Assert.Equal(["*.tmp", "build/"], config.Exclude);
        Assert.Equal(2, config.MaxTransferConcurrency);
    }

    [Fact]
    public void Host拒绝时错误行有内容()
    {
        var view = new UiConfigView();
        view.OpenExisting(SampleConfig());

        view.SetProblem("A / B 两侧同步 root 不能重叠。");

        Assert.Contains("重叠", view.Problem!, StringComparison.Ordinal);
        Assert.Null(view.Status);
    }

    [Theory]
    [InlineData(UiKeyMap.VkS, UiAction.SaveConfig)]
    [InlineData(UiKeyMap.VkA, UiAction.AddRule)]
    [InlineData(UiKeyMap.VkDelete, UiAction.RemoveRule)]
    [InlineData(UiKeyMap.VkE, UiAction.OpenConfig)]
    [InlineData(UiKeyMap.VkN, UiAction.NewTask)]
    [InlineData(UiKeyMap.VkD, UiAction.DeleteTask)]
    [InlineData(UiKeyMap.VkL, UiAction.OpenLogs)]
    [InlineData(UiKeyMap.VkC, UiAction.ToggleCompleted)]
    public void 精简UI相关的键都有动作(int key, UiAction expected)
    {
        Assert.Equal(expected, UiKeyMap.Translate(key));
    }

    [Theory]
    [InlineData(UiKeyMap.VkY, UiAction.Yes)]
    [InlineData(UiKeyMap.VkN, UiAction.No)]
    [InlineData(UiKeyMap.VkEscape, UiAction.No)]
    public void 确认层独占键盘_Y确认_N或Esc取消(int key, UiAction expected)
    {
        Assert.Equal(expected, UiKeyMap.TranslateConfirm(key));
    }
}
