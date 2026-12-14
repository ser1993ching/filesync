using System.Text.Json.Nodes;
using FileSync.Host;

namespace FileSync.Tests;

/// <summary>
/// 周期对账报告（T2.6 第二刀 / Card H）的门禁。
///
/// 盯三件事：
/// <list type="number">
/// <item>**该写才写**：只有「到期强制全量」的 `<c>--run</c>` 才落报告 ——
/// 未到期的不写（否则真要复核的那份会被日报埋掉）、预览不写（预览的契约是零写操作）；</item>
/// <item>**报告能复核**：人打开就能看到「谁、什么时候、扫到多少、计划什么、执行结果、退出类别」；</item>
/// <item>**不泄露**：报告里不得出现端点凭据或带口令的路径（它是落在任务目录里、会被备份出去的文件）。</item>
/// </list>
///
/// 用真实 CLI 走完整路径而不是直接拼 <c>SyncRunResult</c>：
/// 报告的价值在于「这一轮真实发生了什么」，用构造对象测出来的只是一份模板渲染。
/// </summary>
public sealed class AuditReportTests : IDisposable
{
    private readonly string _root;
    private readonly string _dataRoot;
    private readonly string _rootA;
    private readonly string _rootB;

    public AuditReportTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"filesync-audit-report-{Guid.NewGuid():N}"[..30]);
        _dataRoot = Path.Combine(_root, "data");
        _rootA = Path.Combine(_root, "a");
        _rootB = Path.Combine(_root, "b");

        Directory.CreateDirectory(_dataRoot);
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响测试结论。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }

    [Fact]
    public void 到期强制全量的那一轮写出报告_内容可复核()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "hello");
        File.WriteAllText(Path.Combine(_rootA, "b.txt"), "world");

        AddAuditedTask("report-e2e");

        var run = Run("--json", "sync", "--task-id", "report-e2e", "--run");
        Assert.Equal(ExitCodes.Success, run.Code);

        var reportPath = JsonNode.Parse(run.Output)!["result"]!["auditReportPath"]!.GetValue<string>();

        Assert.True(File.Exists(reportPath), $"报告应当存在：{reportPath}");

        // 落点契约：<stateRoot>/reports/audit-<yyyyMMddHHmmssZ>.md
        var expectedDirectory = Path.Combine(_dataRoot, "tasks", "report-e2e", "reports");
        Assert.Equal(
            Path.GetFullPath(expectedDirectory),
            Path.GetFullPath(Path.GetDirectoryName(reportPath)!));

        var fileName = Path.GetFileName(reportPath);
        Assert.Matches(@"^audit-\d{14}Z\.md$", fileName);

        var content = File.ReadAllText(reportPath);

        // 至少要能回答：哪个任务、什么时候、扫到多少、计划什么、执行结果、退出类别。
        Assert.Contains("# 周期对账报告 — report-e2e", content, StringComparison.Ordinal);
        Assert.Contains("开始（UTC）", content, StringComparison.Ordinal);
        Assert.Contains("结束（UTC）", content, StringComparison.Ordinal);
        Assert.Contains("因审计到期而强制全量：**是**", content, StringComparison.Ordinal);
        Assert.Contains("## 扫描到的条目（两侧）", content, StringComparison.Ordinal);
        Assert.Contains("## 计划摘要", content, StringComparison.Ordinal);
        Assert.Contains("## 实际执行结果", content, StringComparison.Ordinal);
        Assert.Contains("## 结论", content, StringComparison.Ordinal);
        Assert.Contains("退出类别：`ok`", content, StringComparison.Ordinal);

        // 复制 2 项应该是真实数字，不是模板里的 0。
        Assert.Contains("| 复制 / 更新 | 2 |", content, StringComparison.Ordinal);
        Assert.Contains("| 成功 | 2 |", content, StringComparison.Ordinal);
    }

    [Fact]
    public void 文本输出打印报告路径()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");
        AddAuditedTask("report-text");

        var run = Run("sync", "--task-id", "report-text", "--run");

        Assert.Equal(ExitCodes.Success, run.Code);
        Assert.Contains("审计报告：", run.Output, StringComparison.Ordinal);

        // 打出来的路径必须真的能用（不是好看但错的字符串）。
        var line = run.Output
            .Split('\n')
            .FirstOrDefault(l => l.Contains("审计报告：", StringComparison.Ordinal));

        Assert.NotNull(line);
        var path = line[(line.IndexOf("审计报告：", StringComparison.Ordinal) + "审计报告：".Length)..].Trim();
        Assert.True(File.Exists(path), $"文本里打印的报告路径不可用：{path}");
    }

    [Fact]
    public void 未到期的一轮不写报告_auditReportPath为null()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");
        AddAuditedTask("report-second");

        Assert.Equal(ExitCodes.Success, Run("sync", "--task-id", "report-second", "--run").Code);

        var reportsDirectory = Path.Combine(_dataRoot, "tasks", "report-second", "reports");
        var firstCount = Directory.GetFiles(reportsDirectory, "audit-*.md").Length;
        Assert.Equal(1, firstCount);

        // 第二轮：24h 间隔远未到，也不该因为轮数到期 → 不写报告。
        var second = Run("--json", "sync", "--task-id", "report-second", "--run");
        Assert.Equal(ExitCodes.Success, second.Code);

        var result = JsonNode.Parse(second.Output)!["result"]!;
        Assert.Null(result["auditReportPath"]);
        Assert.False(result["audit"]!["forced"]!.GetValue<bool>());

        // 目录里仍然只有那一份 —— 「不写」是硬事实，不只是 JSON 里报 null。
        Assert.Equal(firstCount, Directory.GetFiles(reportsDirectory, "audit-*.md").Length);

        var text = Run("sync", "--task-id", "report-second", "--run");
        Assert.DoesNotContain("审计报告：", text.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void 预览不写报告_预览的契约是零写操作()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");
        AddAuditedTask("report-preview");

        var preview = Run("--json", "sync", "--task-id", "report-preview", "--preview");

        Assert.Equal(ExitCodes.Success, preview.Code);
        Assert.Null(JsonNode.Parse(preview.Output)!["result"]!["auditReportPath"]);

        var reportsDirectory = Path.Combine(_dataRoot, "tasks", "report-preview", "reports");
        Assert.False(
            Directory.Exists(reportsDirectory) && Directory.GetFiles(reportsDirectory, "audit-*.md").Length > 0,
            "预览不得留下任何审计报告");
    }

    [Fact]
    public void 未启用周期对账时不写报告()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "no-report", "--name", "不审计",
            "--root-a", _rootA, "--root-b", _rootB).Code);

        var run = Run("--json", "sync", "--task-id", "no-report", "--run");

        Assert.Equal(ExitCodes.Success, run.Code);
        Assert.Null(JsonNode.Parse(run.Output)!["result"]!["auditReportPath"]);
    }

    [Fact]
    public void 报告里不含端点凭据或带口令的路径()
    {
        // 即便任务定义里没有任何凭据，也把这条钉成契约：
        // 报告是落在任务目录、会被整体备份出去的文件，写进凭据等于换个地方泄露。
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");
        AddAuditedTask("report-secret");

        var run = Run("--json", "sync", "--task-id", "report-secret", "--run");
        Assert.Equal(ExitCodes.Success, run.Code);

        var reportPath = JsonNode.Parse(run.Output)!["result"]!["auditReportPath"]!.GetValue<string>();
        var content = File.ReadAllText(reportPath);

        foreach (var forbidden in new[] { "password", "passwd", "pwd=", "Password", "credential", "SMBIOS" })
        {
            Assert.DoesNotContain(forbidden, content, StringComparison.OrdinalIgnoreCase);
        }

        Assert.False(string.IsNullOrWhiteSpace(content), "报告不能是空文件");
    }

    [Fact]
    public void 每轮到期都落一份报告_撞名也不丢不覆盖()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        // --audit-max-runs 1：审计后跑满 1 轮就会再次到期 → 第 1/3/5 轮都强制全量。
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "report-twice", "--name", "多轮审计",
            "--root-a", _rootA, "--root-b", _rootB,
            "--audit-interval", "24h", "--audit-max-runs", "1").Code);

        var forcedRounds = 0;

        // 跑 5 轮：连跑的任务很可能在同一秒内到期 → 真会撞上秒级文件名，
        // 正是「撞名不准覆盖、也不准丢」那条修复要盖住的分支。
        for (var round = 1; round <= 5; round++)
        {
            var run = Run("--json", "sync", "--task-id", "report-twice", "--run");
            Assert.Equal(ExitCodes.Success, run.Code);

            var result = JsonNode.Parse(run.Output)!["result"]!;
            var forced = result["audit"]!["forced"]!.GetValue<bool>();
            var reportPath = result["auditReportPath"]?.GetValue<string>();

            if (forced)
            {
                forcedRounds++;

                // 到期就必须有报告：位 null 意味着报告静默丢了（丢的是审计证据）。
                Assert.NotNull(reportPath);
                Assert.True(File.Exists(reportPath), $"第 {round} 轮的报告应当存在：{reportPath}");
            }
            else
            {
                Assert.Null(reportPath);
            }
        }

        var reportsDirectory = Path.Combine(_dataRoot, "tasks", "report-twice", "reports");
        var reportCount = Directory.GetFiles(reportsDirectory, "audit-*.md").Length;

        // 硬事实：强制全量了几轮，就必须有几份报告（撞名时旧行为会少一份 → 这里会红）。
        Assert.True(forcedRounds >= 2, $"应该有至少两轮到期，实际 {forcedRounds}");
        Assert.Equal(forcedRounds, reportCount);

        // 文件名永远落在这个形状里（后续轮要么另一秒，要么 -2 递增后缀）。
        foreach (var file in Directory.GetFiles(reportsDirectory, "audit-*.md"))
        {
            Assert.Matches(@"audit-\d{14}Z(-\d+)?\.md$", Path.GetFileName(file));
        }
    }

    [Fact]
    public void 文件名撞名时递增后缀_绝不覆盖已有报告()
    {
        // 撞名靠真实运行很难稳定复现（决定于是否刚好同一秒），
        // 所以直接穷举命名策略：占住那一刻的文件，看它选哪个。
        var directory = Path.Combine(_root, "naming");
        Directory.CreateDirectory(directory);

        const string Stem = "audit-20300102030405Z";

        // 1. 空目录 → 用基名。
        Assert.Equal(
            Path.Combine(directory, Stem + ".md"),
            AuditReportWriter.PickAvailablePath(directory, Stem));

        // 2. 占住基名 → 选 -2。
        var first = Path.Combine(directory, Stem + ".md");
        File.WriteAllText(first, "第一份审计证据");
        Assert.Equal(
            Path.Combine(directory, Stem + "-2.md"),
            AuditReportWriter.PickAvailablePath(directory, Stem));

        // 3. 再占住 -2 → 选 -3。
        File.WriteAllText(Path.Combine(directory, Stem + "-2.md"), "第二份");
        Assert.Equal(
            Path.Combine(directory, Stem + "-3.md"),
            AuditReportWriter.PickAvailablePath(directory, Stem));

        // 已存在的报告内容一律没被动过（这条比文件名的递增更要紧）。
        Assert.Equal("第一份审计证据", File.ReadAllText(first));
    }

    private void AddAuditedTask(string taskId) =>
        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", taskId, "--name", taskId,
            "--root-a", _rootA, "--root-b", _rootB, "--audit-interval", "24h").Code);

    private (int Code, string Output, string Error) Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();

        var full = new List<string> { "--data-root", _dataRoot };
        full.AddRange(args);

        var code = CommandLine.Run([.. full], output, error);

        return (code, output.ToString(), error.ToString());
    }
}
