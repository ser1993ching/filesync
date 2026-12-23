using System.Runtime.CompilerServices;
using System.Text;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Tasks;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Sync;
using FileSync.Platform.Windows.Endpoints;
using FileSync.Storage.Layout;
using Xunit;

namespace FileSync.Tests;

/// <summary>
/// 端到端随机模型（阶段 1 T1.10，测试策略 §1.2 六条性质）。
///
/// 做法：随机生成 A/B 两侧的用户操作（创建 / 修改 / 删除 / 重命名 / 双侧并发改 / 空目录增删），
/// 随机穿插三类故障（扫描中断、IO 失败、中途"断电"），每轮同步后断言六条性质。
/// 随机种子固定可复现，失败时把种子与操作序列打出来。
///
/// 为什么用真实 NTFS 而不是 FakeEndpoint：合成端点"通过"而真实实现失败已经发生过
/// （WORKLOG 坑 #14）。回收区、临时文件、改名这些语义恰恰依赖真实文件系统。
/// 故障注入通过 <see cref="FaultInjectingEndpoint"/> 装饰真实端点完成 —— 不去改生产代码加钩子。
///
/// 六条性质对应的断言：
/// <list type="number">
/// <item>无冲突时两端收敛：成功轮次结束后 A/B 的文件内容表（排除冲突副本）一致。</item>
/// <item>有冲突时双方版本都可恢复：冲突发生过的两份内容都必须能在 A/B/回收区找到。</item>
/// <item>不完整扫描不传播删除：扫描被打断的轮次，任何一侧都不允许有文件消失。</item>
/// <item>同一操作重复执行不重复破坏：无用户改动的连续第二轮必须是零计划、零写入。</item>
/// <item>崩溃恢复后 Base 与实际一致，或明确进入人工恢复态：崩溃后重启，恢复要么收敛，要么抛阻断异常。</item>
/// <item>不静默丢数据：模型写过的每一份内容，只要用户没显式删除，就必须仍能在某处找到。</item>
/// </list>
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class SyncRandomModelTests : IDisposable
{
    private const int Rounds = 6;
    private const int MaxOpsPerRound = 4;

    private readonly string _basePath;
    private readonly string _rootA;
    private readonly string _rootB;
    private readonly string _state;
    private readonly TaskWorkspace _workspace;
    private readonly FaultInjectingEndpoint _endpointA;
    private readonly FaultInjectingEndpoint _endpointB;
    private readonly SyncTask _task;

    // ---- 参考模型 -------------------------------------------------------

    /// <summary>用户没删过的内容：必须始终能在 A / B / 回收区 / 隔离区找到。</summary>
    private readonly HashSet<string> _mustSurvive = new(StringComparer.Ordinal);

    /// <summary>发生过双侧并发修改的内容对：两份都必须可恢复。</summary>
    private readonly List<(string Path, string Left, string Right)> _conflicts = [];

    /// <summary>
    /// 被用户自己改写/删除掉的内容。
    ///
    /// 冲突断言要求"两个版本都要保住"，但如果用户后来又动了其中一份，
    /// 那份被用户亲手替换掉就是合法的 —— 这里记下来，避免把正常行为误判成数据丢失。
    /// </summary>
    private readonly HashSet<string> _userReplaced = new(StringComparer.Ordinal);

    /// <summary>操作日志，失败时连同种子一起打印。</summary>
    private readonly List<string> _log = [];

    private int _contentCounter;

    public SyncRandomModelTests()
    {
        _basePath = Path.Combine(Path.GetTempPath(), "filesync-model-" + Guid.NewGuid().ToString("N"));
        _rootA = Path.Combine(_basePath, "A");
        _rootB = Path.Combine(_basePath, "B");
        _state = Path.Combine(_basePath, "state");

        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        Directory.CreateDirectory(_state);

        _endpointA = new FaultInjectingEndpoint(
            WindowsFileSystemEndpoint.CreateProbed(_rootA, resolveFileIds: false, stateRootPath: _state));

        _endpointB = new FaultInjectingEndpoint(
            WindowsFileSystemEndpoint.CreateProbed(_rootB, resolveFileIds: false, stateRootPath: _state));

        _task = new SyncTask
        {
            TaskId = "task-model",
            Name = "random-model",
            EndpointA = _endpointA,
            EndpointB = _endpointB,
            Direction = SyncDirection.TwoWay,
            ConflictPolicy = ConflictPolicy.KeepBoth,
        };

        _workspace = TaskWorkspace.Create(_state, _task);
    }

    public void Dispose()
    {
        _workspace.Dispose();

        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                if (Directory.Exists(_basePath))
                {
                    Directory.Delete(_basePath, recursive: true);
                }

                break;
            }
            catch (IOException)
            {
                Thread.Sleep(20);
            }
            catch (UnauthorizedAccessException)
            {
                break;
            }
        }

        GC.SuppressFinalize(this);
    }

    // ================================================================ 入口

    /// <summary>
    /// 种子来自环境变量 `FILESYNC_MODEL_SEEDS`（逗号分隔），默认跑 1..4。
    /// CI 想扩大覆盖时不需要改代码，也不需要人盯着。
    /// </summary>
    public static TheoryData<int> Seeds()
    {
        var data = new TheoryData<int>();
        var raw = Environment.GetEnvironmentVariable("FILESYNC_MODEL_SEEDS");

        if (string.IsNullOrWhiteSpace(raw))
        {
            foreach (var seed in new[] { 1, 2, 3, 4 })
            {
                data.Add(seed);
            }

            return data;
        }

        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (int.TryParse(part, out var seed))
            {
                data.Add(seed);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task Random_Operation_Sequence_Holds_Six_Properties(int seed)
    {
        var random = new Random(seed);

        try
        {
            for (var round = 1; round <= Rounds; round++)
            {
                await RunRoundAsync(random, round);
            }
        }
        catch (Exception ex) when (ex is not Xunit.Sdk.XunitException)
        {
            Assert.Fail(Describe(seed, ex));
        }
    }

    private async Task RunRoundAsync(Random random, int round)
    {
        // ---- 1. 生成并执行用户操作（模拟两端各自被用户操作）
        var opCount = random.Next(1, MaxOpsPerRound + 1);
        for (var i = 0; i < opCount; i++)
        {
            ApplyUserOperation(random, round, i);
        }

        // ---- 2. 随机故障（三分之一概率），决定这一轮"真实世界有多糟"
        // 最后一轮强制干净：收敛（性质 1）与幂等（性质 4）必须有确定的验证机会，
        // 否则"每轮都出故障"会让这两条性质实际上一次也没被考过。
        var fault = round == Rounds
            ? Fault.None
            : random.Next(8) switch
            {
                <= 2 => Fault.None,
                3 => Fault.ScanInterrupted,
                4 => Fault.MutationError,
                _ => Fault.Crash,
            };

        var side = random.Next(2) == 0 ? _endpointA : _endpointB;
        var sideName = side == _endpointA ? "A" : "B";

        switch (fault)
        {
            case Fault.ScanInterrupted:
                // 扫描中断：让一侧枚举在若干个目录之后抛「端点不可用」。
                side.FailEnumeratingAfterDirectories = random.Next(1, 4);
                _log.Add($"r{round}: 扫描中断 ({sideName})");
                break;

            case Fault.MutationError:
                // 写失败（磁盘满 / 权限变化 / 共享冲突）：执行器应当把这一项记为失败，
                // 而不是把半成品当成正式文件。
                side.FailMutationAfter = random.Next(1, 3);
                side.FailMutationKind = EndpointErrorKind.PermanentIo;
                _log.Add($"r{round}: 写失败 ({sideName})");
                break;

            case Fault.Crash:
                // 中途断电：第 n 次写操作时直接抛异常，等同进程被强杀（不写清理代码）。
                side.CrashAfterMutations = random.Next(1, 3);
                _log.Add($"r{round}: 中途断电 ({sideName})");
                break;
        }

        var filesBeforeA = FileContents(_rootA);
        var filesBeforeB = FileContents(_rootB);
        // 扫描不完整 = 不允许产生删除结论；写失败与断电都只影响"是否推进基线"。
        var incomplete = fault == Fault.ScanInterrupted;

        SyncRunResult? result = null;
        var crashed = false;

        try
        {
            result = await RunAsync(previewOnly: false);
        }
        catch (Exception ex) when (ex is SimulatedCrashException or EndpointException or RecoveryBlockedException)
        {
            crashed = true;
            _log.Add($"r{round}: 同步中断 -> {ex.GetType().Name}: {Short(ex.Message)}");
        }
        finally
        {
            _endpointA.Reset();
            _endpointB.Reset();
        }

        if (result is not null)
        {
            LogExecution(round, result);
        }

        if (Environment.GetEnvironmentVariable("FILESYNC_MODEL_VERBOSE") == "1")
        {
            _log.Add($"r{round}: A={string.Join(",", FileContents(_rootA).Select(p => p.Key + "=" + p.Value))}");
            _log.Add($"r{round}: B={string.Join(",", FileContents(_rootB).Select(p => p.Key + "=" + p.Value))}");
        }

        // ---- 性质 6 / 2：任何轮次都不许静默丢数据（崩溃也一样）
        AssertNothingLost($"r{round} 同步后");

        // ---- 性质 3：不完整扫描不允许传播删除
        if (incomplete)
        {
            AssertNoDeletion(_rootA, filesBeforeA, $"r{round} 扫描不完整时 A");
            AssertNoDeletion(_rootB, filesBeforeB, $"r{round} 扫描不完整时 B");
        }

        // ---- 崩溃 / 中断之后：重启一次，验证恢复（性质 5）
        if (crashed)
        {
            try
            {
                result = await RunAsync(previewOnly: false);
                _log.Add($"r{round}: 重启后恢复成功");
            }
            catch (RecoveryBlockedException ex)
            {
                // 恢复明确拒绝继续 = 允许的"人工恢复态"，但必须解释得清。
                _log.Add($"r{round}: 恢复进入人工态 -> {Short(ex.Message)}");
                AssertNothingLost($"r{round} 人工态");
                return;
            }

            AssertNothingLost($"r{round} 恢复后");
        }

        if (result is null)
        {
            return;
        }

        // ---- 性质 1 / 4：只有"这一轮没有注入故障"时，收敛与幂等才是引擎自己的责任。
        // 出故障的轮次只要求"不丢数据、不误删"，剩下的工作留给后续轮次（这正是真实系统的样子）。
        if (fault != Fault.None)
        {
            return;
        }

        // 一轮可能只走一半（冲突副本要下一轮才带过去），允许最多 3 轮收敛。
        var settled = await AssertNoSilentDivergenceAsync($"r{round}");

        // 幂等只在"已经完全收敛"时断言：还有待人工处理的项时，"再跑一轮有计划"是正确行为。
        if (settled)
        {
            await AssertIdempotentAsync($"r{round}");
        }
    }

    private void LogExecution(int round, SyncRunResult result)
    {
        var execution = result.Execution;
        if (execution is null)
        {
            return;
        }

        _log.Add(
            $"r{round}: 执行 成功 {execution.SucceededCount} / 失败 {execution.FailedCount} / 跳过 {execution.SkippedCount}"
            + $" / 基线推进 {execution.BaseAdvanced}");

        if (execution.FailedPaths.Count > 0)
        {
            _log.Add($"r{round}: 失败路径 {string.Join(", ", execution.FailedPaths.Take(6))}");
        }
    }

    // ================================================================ 性质断言

    /// <summary>性质 6：模型写过的、用户没删的内容必须仍能在某处找到。</summary>
    private void AssertNothingLost(string where)
    {
        var available = new HashSet<string>(StringComparer.Ordinal);
        foreach (var map in AllContentSources())
        {
            foreach (var content in map.Values)
            {
                available.Add(content);
            }
        }

        var missing = _mustSurvive.Where(c => !available.Contains(c)).ToList();
        Assert.True(
            missing.Count == 0,
            $"{where}: 内容静默丢失 {missing.Count} 份 -> {string.Join(", ", missing.Take(8))}\n{Describe()}");

        // 性质 2：冲突的两份内容都要能恢复（可能落在冲突副本或回收区）。
        foreach (var (path, left, right) in _conflicts)
        {
            // 用户后来亲手改掉过的那一份，允许不再原样存在（是他的操作，不是同步丢的）。
            Assert.True(
                available.Contains(left) || _userReplaced.Contains(left),
                $"{where}: 冲突路径 {path} 的 A 版本丢失（{left}）\n{Describe()}");
            Assert.True(
                available.Contains(right) || _userReplaced.Contains(right),
                $"{where}: 冲突路径 {path} 的 B 版本丢失（{right}）\n{Describe()}");
        }
    }

    /// <summary>性质 3：不允许有文件在我们没做删除操作时消失。</summary>
    private static void AssertNoDeletion(string root, Dictionary<string, string> before, string where)
    {
        var after = FileContents(root);
        var vanished = before.Keys.Where(p => !after.ContainsKey(p)).ToList();

        Assert.True(
            vanished.Count == 0,
            $"{where}: 扫描不完整却传播了删除 -> {string.Join(", ", vanished.Take(8))}");
    }

    /// <summary>
    /// 性质 1：不允许「静默不一致」——两端的每一个差异都必须在计划、未决项或失败项里被明确报出来。
    ///
    /// 为什么不是"必须完全一致"：有些状态本来就该停下来等人（一侧删、一侧改；非空目录删除）。
    /// 把这些硬压成"一致"反而会丢失用户数据。这里断言的是更强也更真实的东西：
    /// **引擎可以停下来，但不许悄悄不一样**。
    /// 能做到完全收敛时，也顺带记录一条（说明性质 1 的强形式成立）。
    /// </summary>
    /// <returns>true 表示这一轮结束后已经"完全收敛"（零计划、零未决），可以再断言幂等。</returns>
    private async Task<bool> AssertNoSilentDivergenceAsync(string where)
    {
        SyncRunResult? result = null;

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            result = await RunAsync(previewOnly: false);

            var plannedPaths = await ReadPlanPathsAsync(result.PlanPath);
            var reported = result.Plan.AttentionPaths
                .Concat(result.Execution?.FailedPaths ?? [])
                .Concat(plannedPaths)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var left = ExcludeReported(FileContents(_rootA, excludeConflictCopies: true), reported);
            var right = ExcludeReported(FileContents(_rootB, excludeConflictCopies: true), reported);
            var equal = left.Count == right.Count
                && left.All(p => right.TryGetValue(p.Key, out var value) && value == p.Value);

            var verdict = equal ? "一致" : "仍有差异";

            _log.Add(
                $"{where}: 检查轮 {attempt} -> 计划 {result.Plan.ItemCount} 项，跳过 {result.Plan.SkippedCount} 项，"
                + $"未决/失败 {result.Execution?.FailedPaths.Count ?? 0} 项，两端{verdict}");

            if (!equal)
            {
                if (attempt < 3)
                {
                    continue;
                }

                var onlyLeft = left.Keys.Except(right.Keys, StringComparer.Ordinal).ToList();
                var onlyRight = right.Keys.Except(left.Keys, StringComparer.Ordinal).ToList();
                var differing = left.Where(p => right.TryGetValue(p.Key, out var value) && value != p.Value)
                    .Select(p => p.Key)
                    .ToList();

                var detail = string.Join(
                    Environment.NewLine,
                    new[]
                    {
                        $"{where}: 两端存在未被报出的差异（静默不一致）",
                        $"仅 A：{string.Join(", ", onlyLeft.Take(8))}",
                        $"仅 B：{string.Join(", ", onlyRight.Take(8))}",
                        $"内容不同：{string.Join(", ", differing.Take(8))}",
                        $"已报出：{string.Join(", ", reported.Take(12))}",
                        Describe(),
                    });

                Assert.Fail(detail);
            }

            if (result.Plan.ItemCount == 0 && reported.Count == 0)
            {
                _log.Add($"{where}: 完全收敛（零计划、零未决）");
                return true;
            }

            return false;
        }

        return false;
    }

    /// <summary>读出计划里的所有条目路径（用于判断"差异是否已被明确报出"）。</summary>
    private static async Task<List<string>> ReadPlanPathsAsync(string planPath)
    {
        var paths = new List<string>();

        if (!File.Exists(planPath))
        {
            return paths;
        }

        using var reader = PlanReader.Open(planPath);
        await foreach (var item in reader.ReadItemsAsync(CancellationToken.None))
        {
            paths.Add(item.RelativePath.Value);
        }

        return paths;
    }

    /// <summary>剔除已明确报出的路径（含其子树/冲突副本），剩下的必须两端一致。</summary>
    private static Dictionary<string, string> ExcludeReported(
        Dictionary<string, string> map,
        IReadOnlyList<string> reported)
    {
        if (reported.Count == 0)
        {
            return map;
        }

        return map
            .Where(pair => !reported.Any(path =>
                pair.Key == path
                || pair.Key.StartsWith(path + "/", StringComparison.Ordinal)
                || pair.Key.StartsWith(path + ".", StringComparison.Ordinal)))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

    /// <summary>性质 4：没有用户改动时，再跑一轮必须是零计划、零写入。</summary>
    private async Task AssertIdempotentAsync(string where)
    {
        // 先确保基线已经收敛（否则"零计划"这个断言没有意义）。
        var first = await RunAsync(previewOnly: false);
        _log.Add($"{where}: 幂等检查轮 -> 计划 {first.Plan.ItemCount} 项");
        var snapshotA = FileContents(_rootA);
        var snapshotB = FileContents(_rootB);
        var recycleBefore = RecycleFileCount();

        var second = await RunAsync(previewOnly: false);

        Assert.True(
            second.Plan.ItemCount == 0,
            $"{where}: 收敛后再跑一轮仍有 {second.Plan.ItemCount} 个计划项\n{Describe()}");

        Assert.Equal(snapshotA, FileContents(_rootA));
        Assert.Equal(snapshotB, FileContents(_rootB));

        // 满足前两条却多写了回收区 = 重复执行产生了额外破坏。
        Assert.Equal(recycleBefore, RecycleFileCount());
    }

    // ================================================================ 随机用户操作

    private enum Fault
    {
        None,
        ScanInterrupted,
        MutationError,
        Crash,
    }

    private enum UserOp
    {
        Create = 0,
        Modify = 1,
        Delete = 2,
        Rename = 3,
        ConcurrentModify = 4,
        CreateEmptyDirectory = 5,
        DeleteEmptyDirectory = 6,
    }

    private void ApplyUserOperation(Random random, int round, int index)
    {
        // 用户操作本身也可能失败（目标是同名目录、路径被占用……）。真实世界里用户会看到报错，
        // 模型里就当作"这次操作没发生"，否则一次失败会中断整条随机序列，覆盖度反而变差。
        try
        {
            ApplyUserOperationCore(random, round, index);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _log.Add($"r{round}.{index}: 用户操作失败（{ex.GetType().Name}: {Short(ex.Message)}）");
        }
    }

    private void ApplyUserOperationCore(Random random, int round, int index)
    {
        var op = (UserOp)random.Next(0, 7);
        var rootA = _rootA;
        var rootB = _rootB;

        switch (op)
        {
            case UserOp.Create:
                {
                    var side = random.Next(2) == 0 ? rootA : rootB;
                    var path = NewPath(random, "d" + random.Next(3));
                    var content = NextContent(round, index);

                    var absolute = Path.Combine(side, path);
                    if (File.Exists(absolute))
                    {
                        // 撞到已有文件 = 覆盖写入，语义等同 modify。
                        var replaced = ReadFile(side, path);
                        _mustSurvive.Remove(replaced);
                        _userReplaced.Add(replaced);
                        _conflicts.RemoveAll(c => c.Path == path);
                    }

                    WriteFile(side, path, content);
                    _log.Add($"r{round}.{index}: create {(side == rootA ? "A" : "B")}/{path} = {content}");
                    break;
                }

            case UserOp.Modify:
                {
                    var side = random.Next(2) == 0 ? rootA : rootB;
                    var existing = PickFile(side, random);
                    if (existing is null)
                    {
                        break;
                    }

                    var content = NextContent(round, index);

                    // 用户改写这一格：旧内容被用户自己替换掉了，不再要求"必须可恢复"；
                    // 该路径上的冲突记录也作废（用户已经用新内容替它表态了）。
                    var replaced = ReadFile(side, existing);
                    _mustSurvive.Remove(replaced);
                    _userReplaced.Add(replaced);
                    _conflicts.RemoveAll(c => c.Path == existing);

                    WriteFile(side, existing, content);
                    _log.Add($"r{round}.{index}: modify {(side == rootA ? "A" : "B")}/{existing} = {content}");
                    break;
                }

            case UserOp.Delete:
                {
                    var side = random.Next(2) == 0 ? rootA : rootB;
                    var existing = PickFile(side, random);
                    if (existing is null)
                    {
                        break;
                    }

                    // 用户显式删除：这份内容不再要求"必须可恢复"（同步把它删掉是正确行为）。
                    // 同时作废该路径上的冲突记录：用户选择删掉它，就谈不上"两个版本都要保住"。
                    var removed = ReadFile(side, existing);
                    _mustSurvive.Remove(removed);
                    _userReplaced.Add(removed);

                    foreach (var conflict in _conflicts.Where(c => c.Path == existing).ToArray())
                    {
                        _conflicts.Remove(conflict);
                    }
                    File.Delete(Path.Combine(side, existing));
                    _log.Add($"r{round}.{index}: delete {existing}");
                    break;
                }

            case UserOp.Rename:
                {
                    var side = random.Next(2) == 0 ? rootA : rootB;
                    var existing = PickFile(side, random);
                    if (existing is null)
                    {
                        break;
                    }

                    var content = ReadFile(side, existing);

                    var target = NewPath(random, "d" + random.Next(3));

                    // 改名不改变"这份内容必须可恢复"：冲突记录跟着路径走，
                    // 否则后面用户删掉新路径时，模型会一直要求旧路径上的版本必须存在（误报丢失）。
                    for (var i = 0; i < _conflicts.Count; i++)
                    {
                        if (_conflicts[i].Path == existing)
                        {
                            _conflicts[i] = (target, _conflicts[i].Left, _conflicts[i].Right);
                        }
                    }
                    var absolute = Path.Combine(side, target);
                    Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
                    File.Move(Path.Combine(side, existing), absolute, overwrite: false);
                    _log.Add($"r{round}.{index}: rename {(side == rootA ? "A" : "B")}/{existing} -> {target} ({content})");
                    break;
                }

            case UserOp.ConcurrentModify:
                {
                    var existing = PickFile(rootA, random);
                    if (existing is null)
                    {
                        break;
                    }

                    var left = NextContent(round, index) + "-a";
                    var right = NextContent(round, index) + "-b";

                    // 两侧各自用新内容覆盖：旧的 A/B 版本都被用户替换，不再要求可恢复。
                    foreach (var oldContent in new[] { ReadFile(rootA, existing), ReadFile(rootB, existing) })
                    {
                        _mustSurvive.Remove(oldContent);
                        _userReplaced.Add(oldContent);
                    }

                    _conflicts.RemoveAll(c => c.Path == existing);

                    WriteFile(rootA, existing, left);
                    WriteFile(rootB, existing, right);
                    _conflicts.Add((existing, left, right));
                    _log.Add($"r{round}.{index}: concurrent-modify {existing} A={left} B={right}");
                    break;
                }

            case UserOp.CreateEmptyDirectory:
                {
                    var side = random.Next(2) == 0 ? rootA : rootB;
                    var path = "e" + random.Next(3) + "/n" + random.Next(3);
                    Directory.CreateDirectory(Path.Combine(side, path));
                    _log.Add($"r{round}.{index}: mkdir {(side == rootA ? "A" : "B")}/{path}");
                    break;
                }

            case UserOp.DeleteEmptyDirectory:
                {
                    var side = random.Next(2) == 0 ? rootA : rootB;
                    var candidate = Directory.EnumerateDirectories(side, "*", SearchOption.AllDirectories)
                        .Where(d => !Directory.EnumerateFileSystemEntries(d).Any())
                        .OrderBy(d => d, StringComparer.Ordinal)
                        .FirstOrDefault();

                    if (candidate is null)
                    {
                        break;
                    }

                    Directory.Delete(candidate);
                    _log.Add($"r{round}.{index}: rmdir {Path.GetRelativePath(side, candidate)}");
                    break;
                }
        }
    }

    private string NextContent(int round, int index) => $"c{++_contentCounter}-r{round}-{index}";

    private string NewPath(Random random, string directory) =>
        $"{directory}/f{random.Next(8)}-{random.Next(1000)}.txt";

    /// <summary>随机挑一个已存在的文件（两端任一）。</summary>
    private static string? PickFile(string root, Random random)
    {
        var files = FileContents(root).Keys.OrderBy(p => p, StringComparer.Ordinal).ToList();
        return files.Count == 0 ? null : files[random.Next(files.Count)];
    }

    // ================================================================ 文件系统观察

    private static void WriteFile(string root, string relative, string content)
    {
        var absolute = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(absolute)!);
        File.WriteAllText(absolute, content, new UTF8Encoding(false));

        // 固定时间戳：同秒内写入会让元数据看起来没变，掩盖"内容变了"的事实。
        File.SetLastWriteTimeUtc(absolute, new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Utc));
    }

    private static string ReadFile(string root, string relative) =>
        File.Exists(Path.Combine(root, relative)) ? File.ReadAllText(Path.Combine(root, relative)) : string.Empty;

    private static Dictionary<string, string> FileContents(string root, bool excludeConflictCopies = false)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace(Path.DirectorySeparatorChar, '/');

            if (excludeConflictCopies && relative.Contains(ReservedPaths.ConflictSuffixFormat.Replace("{side}", "a"), StringComparison.Ordinal))
            {
                continue;
            }

            if (excludeConflictCopies && relative.Contains(ReservedPaths.ConflictSuffixFormat.Replace("{side}", "b"), StringComparison.Ordinal))
            {
                continue;
            }

            map[relative] = File.ReadAllText(file, Encoding.UTF8);
        }

        return map;
    }

    /// <summary>所有内容来源：A、B、回收区、隔离区。</summary>
    private IEnumerable<Dictionary<string, string>> AllContentSources()
    {
        yield return FileContents(_rootA);
        yield return FileContents(_rootB);

        var recycle = Path.Combine(_state, "recycle");
        if (Directory.Exists(recycle))
        {
            yield return FileContents(recycle);
        }

        var quarantine = Path.Combine(_state, "quarantine");
        if (Directory.Exists(quarantine))
        {
            yield return FileContents(quarantine);
        }
    }

    private int RecycleFileCount()
    {
        var recycle = Path.Combine(_state, "recycle");
        return Directory.Exists(recycle)
            ? Directory.EnumerateFiles(recycle, "*", SearchOption.AllDirectories).Count()
            : 0;
    }

    private Task<SyncRunResult> RunAsync(bool previewOnly)
    {
        // 每轮新建引擎：真实运行时重启也是这个形态，复用实例会掩盖"状态是否真的落盘"。
        var engine = new SyncEngine(_workspace.BuildEngineOptions(previewOnly, runStartupSequence: true));
        return engine.RunAsync(_task, _workspace.Journal, _workspace.BaseStore, CancellationToken.None);
    }

    // ================================================================ 失败现场

    private string Describe(int seed, Exception ex)
    {
        var text = new StringBuilder();
        text.AppendLine($"随机模型失败（种子 {seed}）：{ex.GetType().Name}: {Short(ex.Message)}");
        text.AppendLine(Describe());
        return text.ToString();
    }

    private string Describe()
    {
        var text = new StringBuilder();
        text.AppendLine("操作序列：");
        foreach (var line in _log)
        {
            text.AppendLine("  " + line);
        }

        text.AppendLine($"A 端：{string.Join(", ", FileContents(_rootA).Select(p => p.Key + "=" + p.Value))}");
        text.AppendLine($"B 端：{string.Join(", ", FileContents(_rootB).Select(p => p.Key + "=" + p.Value))}");
        return text.ToString();
    }

    private static string Short(string message) =>
        message.Length <= 200 ? message : message[..200] + "…";

    // ================================================================ 故障注入装饰器

    /// <summary>"断电"：装饰器抛出，测试当作进程被杀（之后的清理由下一轮 recovery 负责）。</summary>
    private sealed class SimulatedCrashException : Exception
    {
        public SimulatedCrashException(string message)
            : base(message)
        {
        }
    }

    /// <summary>
    /// 在真实端点上注入扫描中断 / IO 失败 / 中途断电。
    ///
    /// 为什么装饰而不是在端点上加钩子：故障是**测试**的关注点，生产代码不该为了测试长钩子
    /// （否则钩子自己也可能被"顺手"用于正常路径，T1.7 的清理判定就吃过这种亏）。
    /// </summary>
    private sealed class FaultInjectingEndpoint : IFileSystemEndpoint
    {
        private readonly IFileSystemEndpoint _inner;
        private int _enumeratedDirectories;
        private int _mutationsLeft = -1;
        private int _mutationErrorLeft = -1;

        public FaultInjectingEndpoint(IFileSystemEndpoint inner) => _inner = inner;

        /// <summary>枚举到第 N+1 个目录时抛「端点不可用」，模拟扫描中断。</summary>
        public int? FailEnumeratingAfterDirectories { get; set; }

        /// <summary>第 N 次写操作时抛"断电"，模拟进程被杀。</summary>
        public int? CrashAfterMutations
        {
            get => _mutationsLeft < 0 ? null : _mutationsLeft;
            set => _mutationsLeft = value ?? -1;
        }

        /// <summary>第 N 次写操作时按 <see cref="FailMutationKind"/> 抛 IO 类错误（磁盘满/权限变化）。</summary>
        public int? FailMutationAfter
        {
            get => _mutationErrorLeft < 0 ? null : _mutationErrorLeft;
            set => _mutationErrorLeft = value ?? -1;
        }

        /// <summary>写失败的错误分类，默认磁盘满（PermanentIo）。</summary>
        public EndpointErrorKind FailMutationKind { get; set; } = EndpointErrorKind.PermanentIo;

        /// <summary>解除所有注入（每轮结束必须调用，避免把上一轮的故障带进下一轮）。</summary>
        public void Reset()
        {
            FailEnumeratingAfterDirectories = null;
            CrashAfterMutations = null;
            FailMutationAfter = null;
            _enumeratedDirectories = 0;
        }

        public EndpointDescriptor Descriptor => _inner.Descriptor;

        public string RecycleRootPath => _inner.RecycleRootPath;

        public string QuarantineRootPath => _inner.QuarantineRootPath;

        public ValueTask<EndpointProbeResult> ProbeAsync(CancellationToken ct) => _inner.ProbeAsync(ct);

        public async IAsyncEnumerable<DirectoryEntry> EnumerateAsync(
            RelativePath directory,
            [EnumeratorCancellation] CancellationToken ct)
        {
            if (FailEnumeratingAfterDirectories is { } limit && ++_enumeratedDirectories > limit)
            {
                throw new EndpointException(
                    EndpointErrorKind.EndpointUnavailable,
                    $"模拟扫描中断：第 {_enumeratedDirectories} 个目录枚举失败",
                    directory);
            }

            await foreach (var entry in _inner.EnumerateAsync(directory, ct).WithCancellation(ct).ConfigureAwait(false))
            {
                yield return entry;
            }
        }

        public ValueTask<FileMetadata?> GetMetadataAsync(RelativePath path, CancellationToken ct) =>
            _inner.GetMetadataAsync(path, ct);

        public ValueTask CreateDirectoryAsync(RelativePath path, CancellationToken ct) =>
            Mutate(() => _inner.CreateDirectoryAsync(path, ct));

        public ValueTask<MoveResult> MoveToRecycleAsync(RelativePath source, RecyclePath recyclePath, CancellationToken ct) =>
            Mutate(() => _inner.MoveToRecycleAsync(source, recyclePath, ct));

        public ValueTask<MoveResult> MoveFromRecycleAsync(RecyclePath recyclePath, RelativePath target, CancellationToken ct) =>
            Mutate(() => _inner.MoveFromRecycleAsync(recyclePath, target, ct));

        public ValueTask<FileMetadata?> GetRecycleMetadataAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.GetRecycleMetadataAsync(recyclePath, ct);

        public ValueTask<Stream> OpenRecycleReadAsync(RecyclePath recyclePath, CancellationToken ct) =>
            _inner.OpenRecycleReadAsync(recyclePath, ct);

        public ValueTask CreateRecyclePlaceholderAsync(RecyclePath recyclePath, CancellationToken ct) =>
            Mutate(() => _inner.CreateRecyclePlaceholderAsync(recyclePath, ct));

        public ValueTask DeleteEmptyDirectoryAsync(RelativePath path, CancellationToken ct) =>
            Mutate(() => _inner.DeleteEmptyDirectoryAsync(path, ct));

        public ValueTask DeleteRecycleEntryAsync(RecyclePath recyclePath, CancellationToken ct) =>
            Mutate(() => _inner.DeleteRecycleEntryAsync(recyclePath, ct));

        public ValueTask<MoveResult> MoveToQuarantineAsync(RelativePath source, QuarantinePath quarantinePath, CancellationToken ct) =>
            Mutate(() => _inner.MoveToQuarantineAsync(source, quarantinePath, ct));

        public ValueTask<FileUsageState> GetUsageStateAsync(RelativePath path, CancellationToken ct) =>
            _inner.GetUsageStateAsync(path, ct);

        public IAsyncEnumerable<RecycleEntry> EnumerateRecycleAsync(CancellationToken ct) =>
            _inner.EnumerateRecycleAsync(ct);

        public ValueTask<Stream> OpenReadAsync(RelativePath path, CancellationToken ct) =>
            _inner.OpenReadAsync(path, ct);

        public ValueTask<TemporaryFile> CreateNewTemporaryAsync(RelativePath targetPath, string operationId, CancellationToken ct) =>
            Mutate(() => _inner.CreateNewTemporaryAsync(targetPath, operationId, ct));

        public ValueTask FlushFileAsync(RelativePath path, CancellationToken ct) =>
            _inner.FlushFileAsync(path, ct);

        public ValueTask<CommitResult> CommitAsync(CommitRequest request, CancellationToken ct) =>
            Mutate(() => _inner.CommitAsync(request, ct));

        public ValueTask<MoveResult> MoveAsync(RelativePath source, RelativePath target, bool replaceExisting, CancellationToken ct) =>
            Mutate(() => _inner.MoveAsync(source, target, replaceExisting, ct));
        public ValueTask<MoveResult> MoveDirectoryAsync(RelativePath source, RelativePath target, CancellationToken ct) =>
                Mutate(() => _inner.MoveDirectoryAsync(source, target, ct));

        public ValueTask DeleteAsync(RelativePath path, CancellationToken ct) =>
            Mutate(() => _inner.DeleteAsync(path, ct));

        private ValueTask<T> Mutate<T>(Func<ValueTask<T>> action)
        {
            ConsumeMutation();
            return action();
        }

        private ValueTask Mutate(Func<ValueTask> action)
        {
            ConsumeMutation();
            return action();
        }

        private void ConsumeMutation()
        {
            if (_mutationsLeft >= 0 && --_mutationsLeft <= 0)
            {
                throw new SimulatedCrashException("模拟中途断电：写操作进行中");
            }

            if (_mutationErrorLeft >= 0 && --_mutationErrorLeft <= 0)
            {
                throw new EndpointException(FailMutationKind, "模拟写失败", null);
            }
        }
    }
}
