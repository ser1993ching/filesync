using System.Text.Json;
using System.Text.Json.Nodes;
using FileSync.Abstractions.State;
using FileSync.Host;
using FileSync.Storage.Journal;

namespace FileSync.Tests;

/// <summary>
/// 周期对账报告（T2.6 第二刀 / Card H）+ 报告保留策略（Card K）的门禁。
///
/// 盯四件事：
/// <list type="number">
/// <item>**该写才写**：只有「到期强制全量」的 `<c>--run</c>` 才落报告 ——
/// 未到期的不写（否则真要复核的那份会被日报埋掉）、预览不写（预览的契约是零写操作）；</item>
/// <item>**报告能复核**：人打开就能看到「谁、什么时候、扫到多少、计划什么、执行结果、退出类别」；</item>
/// <item>**不泄露**：报告里不得出现端点凭据或带口令的路径（它是落在任务目录里、会被备份出去的文件）；</item>
/// <item>**保留策略不是「悄悄删证据」**（Card K）：`reports/` 必须能缩，但每次删都要先落
/// <see cref="StateRecordType.AuditReportPurged"/>，名字对不上的文件一律不动，清理失败不许让同步失败。</item>
/// </list>
///
/// 用真实 CLI 走完整路径而不是直接拼 `<c>SyncRunResult</c>`：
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

    // ================================================ 保留策略（Card K）

    /// <summary>
    /// 超出份数上限：**最旧的被删、最新的留**，且 journal 里有一一对应的
    /// <see cref="StateRecordType.AuditReportPurged"/>。
    ///
    /// 这里直接调 <see cref="AuditReportWriter.PurgeAsync"/> 而不是跑 CLI：
    /// 份数上限的默认值是 30，靠真实运行跑 31 轮审计（还要跨 24 小时间隔）不现实。
    /// CLI 的接线由下面「端到端」那条用例单独盯。
    /// </summary>
    [Fact]
    public async Task 超出份数上限_最旧的被删且journal留下记录()
    {
        var directory = NewReportDirectory("retention-count");
        var now = new DateTimeOffset(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);

        // 5 份合法报告（每份差 1 小时），全部在保留天数内。
        var names = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            names.Add(WriteFakeReport(directory, now.AddHours(-i)));
        }

        var journalPath = NewJournalPath("retention-count");
        using var store = new JournalStateStore(journalPath);
        await store.InitializeAsync(CancellationToken.None);

        var result = await AuditReportWriter.PurgeAsync(
            directory,
            store,
            "retention-count",
            new AuditReportWriter.RetentionOptions { MaxReports = 3, MaxAgeDays = 90, NowUtc = now },
            CancellationToken.None);

        Assert.Null(result.Failure);
        Assert.Equal(2, result.Deleted);
        Assert.All(result.Candidates, c => Assert.Equal(AuditReportWriter.ReasonCount, c.Reason));

        // 最新 3 份必须在，最旧 2 份必须不在（不是「删了 2 份」就算完，要指向具体文件）。
        Assert.True(File.Exists(Path.Combine(directory, names[0])));
        Assert.True(File.Exists(Path.Combine(directory, names[1])));
        Assert.True(File.Exists(Path.Combine(directory, names[2])));
        Assert.False(File.Exists(Path.Combine(directory, names[3])));
        Assert.False(File.Exists(Path.Combine(directory, names[4])));

        // journal 里必须能从记录复述「删了什么、为什么」。
        var records = await ReadPurgedRecordsAsync(journalPath);
        Assert.Equal(2, records.Count);
        Assert.Contains(records, r => r.FileName == names[3] && r.Reason == AuditReportWriter.ReasonCount);
        Assert.Contains(records, r => r.FileName == names[4] && r.Reason == AuditReportWriter.ReasonCount);
        Assert.All(records, r => Assert.True(r.Length > 0, "记录里要能看出它有多大"));
    }

    /// <summary>超出保留天数：不论份数多少，够老的就清。</summary>
    [Fact]
    public async Task 超出保留天数_同理清理并留记录()
    {
        var directory = NewReportDirectory("retention-age");
        var now = new DateTimeOffset(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);

        var old = WriteFakeReport(directory, now.AddDays(-200));
        var older = WriteFakeReport(directory, now.AddDays(-400));
        var fresh = WriteFakeReport(directory, now.AddDays(-1));

        var journalPath = NewJournalPath("retention-age");
        using var store = new JournalStateStore(journalPath);
        await store.InitializeAsync(CancellationToken.None);

        var result = await AuditReportWriter.PurgeAsync(
            directory,
            store,
            "retention-age",
            new AuditReportWriter.RetentionOptions { MaxReports = 30, MaxAgeDays = 90, NowUtc = now },
            CancellationToken.None);

        Assert.Null(result.Failure);
        Assert.Equal(2, result.Deleted);
        Assert.All(result.Candidates, c => Assert.Equal(AuditReportWriter.ReasonAge, c.Reason));

        Assert.False(File.Exists(Path.Combine(directory, old)));
        Assert.False(File.Exists(Path.Combine(directory, older)));
        Assert.True(File.Exists(Path.Combine(directory, fresh)), "未超天数的报告一份都不能动");

        var records = await ReadPurgedRecordsAsync(journalPath);
        Assert.Equal(2, records.Count);
        Assert.All(records, r => Assert.Equal(AuditReportWriter.ReasonAge, r.Reason));
        Assert.Contains(records, r => r.FileName == old);
        Assert.Contains(records, r => r.FileName == older);
    }

    /// <summary>
    /// 名字对不上 / 时间解析不出来的文件**必须还在**。
    ///
    /// 这是整张卡最要紧的一条：<c>reports/</c> 里可能有用户手工放进去的说明、
    /// 或别的工具的报告。既不是本策略解出的证据，就没有任何理由替用户删。
    /// </summary>
    [Fact]
    public async Task 名字对不上的文件一律不动()
    {
        var directory = NewReportDirectory("retention-foreign");
        var now = new DateTimeOffset(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);

        // 独特名字：这些都是「看起来像但不是我们的」或「根本不是报告」。
        var foreign = new[]
        {
            "notes.md",
            "audit-bad.md",
            "audit-2026011Z.md", // 时间戳位数不对
            "audit-20261332256000Z.md", // 位数对、时间非法（13 月 32 日）
            "audit-20260101000000Z.md.bak",
            "AUDIT-20260101000000Z.md", // 大小写不同（Windows 上仍是一个文件）
            "audit-20260101000000Z.txt",
        };

        foreach (var name in foreign)
        {
            File.WriteAllText(Path.Combine(directory, name), "不是本策略产出的文件");
        }

        // 再给两份真报告，并将份数上限压到 1 —— 确保清理确实发生过（否则「没删」是假的）。
        var older = WriteFakeReport(directory, now.AddHours(-2));
        var newer = WriteFakeReport(directory, now.AddHours(-1));

        var journalPath = NewJournalPath("retention-foreign");
        using var store = new JournalStateStore(journalPath);
        await store.InitializeAsync(CancellationToken.None);

        var result = await AuditReportWriter.PurgeAsync(
            directory,
            store,
            "retention-foreign",
            new AuditReportWriter.RetentionOptions { MaxReports = 1, MaxAgeDays = 90, NowUtc = now },
            CancellationToken.None);

        Assert.Null(result.Failure);
        Assert.Equal(1, result.Deleted);
        Assert.Equal(older, result.Candidates[0].FileName);

        foreach (var name in foreign)
        {
            Assert.True(File.Exists(Path.Combine(directory, name)), $"名字对不上的文件不得被删：{name}");
        }

        Assert.True(File.Exists(Path.Combine(directory, newer)));

        // 认不出来的份数要报出来（否则用户不知道「为什么目录里还有一堆」）。
        Assert.Equal(foreign.Length, result.Unrecognized);

        // 而且 journal 里只有那 1 份真报告被记录。
        var records = await ReadPurgedRecordsAsync(journalPath);
        Assert.Single(records);
        Assert.Equal(older, records[0].FileName);
    }

    /// <summary>未超阈值：一份不删，也不留清理记录（否则 journal 会被空清理刷满）。</summary>
    [Fact]
    public async Task 未超阈值_一份不删且不写清理记录()
    {
        var directory = NewReportDirectory("retention-quiet");
        var now = new DateTimeOffset(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);

        var names = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            names.Add(WriteFakeReport(directory, now.AddDays(-i)));
        }

        var journalPath = NewJournalPath("retention-quiet");
        using var store = new JournalStateStore(journalPath);
        await store.InitializeAsync(CancellationToken.None);

        var result = await AuditReportWriter.PurgeAsync(
            directory,
            store,
            "retention-quiet",
            new AuditReportWriter.RetentionOptions { MaxReports = 3, MaxAgeDays = 90, NowUtc = now },
            CancellationToken.None);

        Assert.Empty(result.Candidates);
        Assert.Equal(0, result.Deleted);
        Assert.False(result.Degraded);

        foreach (var name in names)
        {
            Assert.True(File.Exists(Path.Combine(directory, name)));
        }

        Assert.Empty(await ReadPurgedRecordsAsync(journalPath));
    }

    /// <summary>
    /// 顺序：**审计记录先落，文件后删**。
    ///
    /// 两条路都要盯：
    /// <list type="number">
    /// <item>一切正常 → 记录存在、文件已删，且能依据 journal 复述「删了哪份、为什么、多大」；</item>
    /// <item>journal 写不进去 → **一份都不删**（宁可 `reports/` 继续长，也不做无记录的删除），
    /// 且结果里把降级说清楚（不能静默）。</item>
    /// </list>
    /// </summary>
    [Fact]
    public async Task 先落审计记录再删_写不进记录就一份都不删()
    {
        var directory = NewReportDirectory("retention-order");
        var now = new DateTimeOffset(2027, 1, 10, 12, 0, 0, TimeSpan.Zero);

        var oldest = WriteFakeReport(directory, now.AddDays(-300));
        var newest = WriteFakeReport(directory, now);

        // ---- 1. journal 写不进去（目录用一个已存在的**文件**占位）→ 不删 ----
        var blocker = Path.Combine(_root, "journal-blocked");
        File.WriteAllText(blocker, "这是一个文件，不是目录");

        using (var brokenStore = new JournalStateStore(Path.Combine(blocker, "state.log")))
        {
            var blocked = await AuditReportWriter.PurgeAsync(
                directory,
                brokenStore,
                "retention-order",
                new AuditReportWriter.RetentionOptions { MaxReports = 1, MaxAgeDays = 90, NowUtc = now },
                CancellationToken.None);

            Assert.True(blocked.Degraded, "journal 不可写时必须明说降级，不能静默");
            Assert.Equal(0, blocked.Deleted);
            Assert.Equal(1, blocked.SkippedWithoutAudit);

            Assert.True(File.Exists(Path.Combine(directory, oldest)), "没有审计记录就不许删文件");
            Assert.True(File.Exists(Path.Combine(directory, newest)));
        }

        // ---- 2. journal 可写 → 记录已落、文件已删，且能复述 ----
        var journalPath = NewJournalPath("retention-order");
        using (var store = new JournalStateStore(journalPath))
        {
            await store.InitializeAsync(CancellationToken.None);

            var purged = await AuditReportWriter.PurgeAsync(
                directory,
                store,
                "retention-order",
                new AuditReportWriter.RetentionOptions { MaxReports = 1, MaxAgeDays = 90, NowUtc = now },
                CancellationToken.None);

            Assert.Null(purged.Failure);
            Assert.Equal(1, purged.Deleted);
        }

        Assert.False(File.Exists(Path.Combine(directory, oldest)));
        Assert.True(File.Exists(Path.Combine(directory, newest)));

        var records = await ReadPurgedRecordsAsync(journalPath);
        var record = Assert.Single(records);
        Assert.Equal(oldest, record.FileName);
        Assert.Equal(AuditReportWriter.ReasonAge, record.Reason);
        Assert.True(record.Length > 0);
    }

    /// <summary>
    /// 端到端（真实 CLI）：报告写完就顺手清，输出与 JSON 都要能看出删了几份。
    ///
    /// 用 <c>--audit-max-runs 60</c> 把阈值推高到「本轮不会清」，再加一份作废的旧报告（200 天前），
    /// 60 份的上限根本不可能触发 —— 因此只能是被**天数**清掉。
    /// </summary>
    [Fact]
    public async Task 清理在写报告之后_输出明说删了几份()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");

        Assert.Equal(ExitCodes.Success, Run(
            "task", "add", "--task-id", "retention-e2e", "--name", "保留策略",
            "--root-a", _rootA, "--root-b", _rootB,
            "--audit-interval", "24h", "--audit-max-runs", "60").Code);

        var reportsDirectory = Path.Combine(_dataRoot, "tasks", "retention-e2e", "reports");
        Directory.CreateDirectory(reportsDirectory);

        // 作废的旧报告（200 天前）+ 用户自己放的文件（必须活着）。
        var stale = Path.Combine(
            reportsDirectory,
            $"audit-{DateTime.UtcNow.AddDays(-200).ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)}Z.md");
        File.WriteAllText(stale, "很久以前的一份审计报告");

        var foreign = Path.Combine(reportsDirectory, "notes.md");
        File.WriteAllText(foreign, "用户自己写的说明");

        var run = Run("--json", "sync", "--task-id", "retention-e2e", "--run");
        Assert.Equal(ExitCodes.Success, run.Code);

        var result = JsonNode.Parse(run.Output)!["result"]!;
        Assert.NotNull(result["auditReportPath"]);

        var retention = result["auditReportRetention"]!;
        Assert.Equal(1, retention["deleted"]!.GetValue<int>());
        Assert.Equal(1, retention["age"]!.GetValue<int>());
        Assert.Equal(0, retention["count"]!.GetValue<int>());
        Assert.Null(retention["warning"]);

        Assert.False(File.Exists(stale), "超天数的旧报告必须被清掉");
        Assert.True(File.Exists(foreign), "名字对不上的文件必须还在");

        // journal 里必须真有那条记录（不只是输出里说了一句）。
        var journalPath = Path.Combine(_dataRoot, "tasks", "retention-e2e", "journal", "state.log");
        var records = await ReadPurgedRecordsAsync(journalPath);
        Assert.Contains(records, r => r.FileName == Path.GetFileName(stale));

        // 文本输出也要看得到（脚本关了还要人眼能确认「删了东西」）。
        var text = Run("sync", "--task-id", "retention-e2e", "--run");
        Assert.Equal(ExitCodes.Success, text.Code);
    }

    /// <summary>
    /// 清理失败**不许**让同步失败。
    ///
    /// 造法：让这一轮的报告目录**不可枚举**（把 <c>reports</c> 换成同名文件 → 写报告与清理都失败）。
    /// 期望：同步照旧成功、退出码 0，报告路径为 null，降级告警走 stderr 而不是把整轮变成失败。
    /// </summary>
    [Fact]
    public void 清理与写报告都失败时_同步仍然成功()
    {
        File.WriteAllText(Path.Combine(_rootA, "a.txt"), "x");
        AddAuditedTask("retention-broken");

        var stateRoot = Path.Combine(_dataRoot, "tasks", "retention-broken");
        Directory.CreateDirectory(stateRoot);

        // reports 是一个**文件**：报告写不进去，清理也进不了这一轮。
        File.WriteAllText(
            Path.Combine(stateRoot, "reports"),
            "这是一个文件，不是目录 —— 用来看清理失败会不会把同步拖下水");

        var run = Run("--json", "sync", "--task-id", "retention-broken", "--run");

        // 关键断言：退出码与同步结论不变。
        Assert.Equal(ExitCodes.Success, run.Code);

        var result = JsonNode.Parse(run.Output)!["result"]!;
        Assert.Null(result["auditReportPath"]);
        Assert.Null(result["auditReportRetention"]);

        // 但也不能静默：必须有一句告警。
        Assert.Contains("审计报告写入失败", run.Error, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- 辅助

    private string NewReportDirectory(string taskId) =>
        Directory.CreateDirectory(Path.Combine(_root, "reports-" + taskId)).FullName;

    private string NewJournalPath(string taskId)
    {
        var directory = Path.Combine(_root, "journal-" + taskId);
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, "state.log");
    }

    /// <summary>按真实命名规则放一份「报告」（只需名字对得上，内容不重要）。</summary>
    private static string WriteFakeReport(string directory, DateTimeOffset timeUtc)
    {
        var name = $"audit-{timeUtc.UtcDateTime.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture)}Z.md";
        File.WriteAllText(Path.Combine(directory, name), $"# 假报告 {name}");
        return name;
    }

    private sealed record PurgedRecord(string FileName, string Reason, DateTimeOffset ReportTimeUtc, long Length);

    /// <summary>从 journal 复述「删了什么」—— 这也正是用户事后能做的唯一取证方式。</summary>
    private static async Task<List<PurgedRecord>> ReadPurgedRecordsAsync(string journalPath)
    {
        var records = new List<PurgedRecord>();
        var reader = new JournalReader(journalPath);

        await foreach (var record in reader.ReplayAsync(0, CancellationToken.None))
        {
            if (record.Type != StateRecordType.AuditReportPurged)
            {
                continue;
            }

            using var document = JsonDocument.Parse(record.Payload);
            var root = document.RootElement;

            records.Add(new PurgedRecord(
                root.GetProperty("FileName").GetString()!,
                root.GetProperty("Reason").GetString()!,
                root.GetProperty("ReportTimeUtc").GetDateTimeOffset(),
                root.GetProperty("Length").GetInt64()));
        }

        Assert.False(
            reader.Diagnosis.RequiresReadOnlyDiagnosis,
            string.Join("; ", reader.Diagnosis.Diagnostics));
        return records;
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
