using System.Collections.Concurrent;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Ipc;
using FileSync.Abstractions.Paths;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;
using FileSync.Engine.Reconcile;
using FileSync.Engine.Sync;
using FileSync.Host.Commands;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Host.Ipc;

/// <summary>
/// 运行管理：首次同步三段式（<b>只读预览 → 用户决策 → 执行</b>）的 Host 侧实现（T4.3）。
///
/// ### 为什么运行是「后台」的
///
/// 预览要扫两侧的文件树，NAS 上可能是几分钟。IPC 的连接是**短连接 + 串行**的
/// （见 <see cref="SessionHost"/>），如果同步在管道处理线程里跑，
/// 那么「问进度」这个请求就得排在同步后面 —— UI 会以为 Host 死了。
/// 所以：<b>运行在后台任务里跑，管道只负责「启动」与「查询」</b>。
///
/// ### 三段式的闸门
///
/// <list type="number">
/// <item><b>预览</b>：<see cref="SyncEngine"/> 以 <c>PreviewOnly=true</c> 跑一轮，
/// 只读不写（计划文件除外，它落在任务数据目录里）；产出观察指纹与差异索引。</item>
/// <item><b>决策</b>：UI 把「预览运行号 + 指纹 + 策略」发回来。
/// Host 先校验「这个预览确实存在、已完成、指纹一致」。</item>
/// <item><b>执行</b>：引擎带着 <c>ExpectedObservationFingerprint</c> 再跑一轮；
/// 扫描之后、执行之前它会比对指纹，<b>不一致直接拒绝执行</b>（一个字节都不写）。</item>
/// </list>
///
/// ### 策略支持面（必须如实说）
///
/// 引擎当前只实现了 KeepBoth 的语义（计划器不读 <c>ConflictPolicy</c>），
/// 因此只有「全保留」与「不同步」可执行；其余三种策略 Host **明确拒绝**并说明原因，
/// 绝不「按下了没反应」或「悄悄按 KeepBoth 执行」。
/// </summary>
public sealed class SyncRunManager : IDisposable
{
    /// <summary>同时保留的运行记录上限（超出时清理最老的**已结束**运行）。</summary>
    private const int MaxRetainedRuns = 64;

    private readonly string _dataRoot;
    private readonly TaskStore _store;
    private readonly TaskSerialGate _gate;
    private readonly ConcurrentDictionary<string, RunRecord> _runs = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private bool _disposed;

    /// <summary>构造运行管理器。</summary>
    /// <param name="dataRoot">全局数据根目录（任务状态都落在这里）。</param>
    /// <param name="gate">
    /// 进程内任务级串行门闩（与自动同步循环**必须共享同一个实例**）。
    /// 共享了才能保证「手动立即同步」与「自动轮次」不会同时跑同一任务。
    /// 不传则自建一份（单元测试 / 单独使用时行为不变）。
    /// </param>
    public SyncRunManager(string dataRoot, TaskSerialGate? gate = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);

        _dataRoot = Path.GetFullPath(dataRoot);
        _store = new TaskStore(_dataRoot);
        _gate = gate ?? new TaskSerialGate();
    }

    /// <summary>本管理器使用的任务级门闩（给自动同步循环共享）。</summary>
    public TaskSerialGate Gate => _gate;

    /// <summary>
    /// 启动一次只读预览。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <returns>应答（失败时 <c>Ok=false</c> 且带可读原因）。</returns>
    public StartPreviewResponse StartPreview(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        if (_disposed)
        {
            return new StartPreviewResponse { Ok = false, Error = "Host 正在退出。" };
        }

        // 任务必须存在：不存在就别启动运行（否则后台任务里才炸，UI 只能看到一个空跑）。
        TaskDefinition definition;
        try
        {
            definition = TaskLoader.LoadOrThrow(_store, taskId);
        }
        catch (Exception ex) when (ex is TaskStoreException or TaskConfigurationException)
        {
            return new StartPreviewResponse { Ok = false, Error = ex.Message };
        }

        var run = new RunRecord(
            $"run-{Guid.NewGuid():N}",
            definition.TaskId,
            IpcRunKind.Preview);

        _runs[run.RunId] = run;
        TrimOldRuns();

        run.Start(ct => Task.Run(() => RunPreviewAsync(run, ct), CancellationToken.None));

        return new StartPreviewResponse { Ok = true, Accepted = true, RunId = run.RunId };
    }

    /// <summary>
    /// 按决策启动一次执行。
    /// </summary>
    /// <param name="taskId">任务 id。</param>
    /// <param name="previewRunId">预览运行的运行号。</param>
    /// <param name="fingerprint">预览给出的观察指纹。</param>
    /// <param name="decision">用户选择的策略。</param>
    /// <returns>应答（失败时 <c>Ok=false</c> 且带可读原因）。</returns>
    public StartSyncResponse StartSync(
        string taskId,
        string previewRunId,
        string fingerprint,
        IpcDecision decision)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(previewRunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);

        if (_disposed)
        {
            return new StartSyncResponse { Ok = false, Error = "Host 正在退出。" };
        }

        // 「不同步」：合法的决策结果，不是错误 —— 不启动任何运行，也不写任何东西。
        if (decision == IpcDecision.Skip)
        {
            return new StartSyncResponse
            {
                Ok = true,
                Accepted = false,
                RunId = null,
            };
        }

        // 引擎尚未实现的策略：明确拒绝，并说清楚为什么。
        if (decision is not IpcDecision.KeepBoth)
        {
            return new StartSyncResponse
            {
                Ok = false,
                Error = $"策略「{DecisionText(decision)}」尚未在引擎中实现"
                    + "（当前只实现了「全保留」与「不同步」）；请改用「全保留」，或等引擎补齐该策略的判定语义。",
            };
        }

        if (!_runs.TryGetValue(previewRunId, out var preview) || preview.Kind != IpcRunKind.Preview)
        {
            return new StartSyncResponse { Ok = false, Error = "预览运行不存在，请重新预览。" };
        }

        if (!preview.Finished)
        {
            return new StartSyncResponse { Ok = false, Error = "预览尚未完成，请等预览结束后再提交决策。" };
        }

        if (preview.Error is not null)
        {
            return new StartSyncResponse { Ok = false, Error = $"预览失败：{preview.Error}" };
        }

        if (!string.Equals(preview.Fingerprint, fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return new StartSyncResponse
            {
                Ok = false,
                Error = "预览指纹与本次提交不一致，请重新预览后再提交决策。",
            };
        }

        TaskDefinition definition;
        try
        {
            definition = TaskLoader.LoadOrThrow(_store, taskId);
        }
        catch (Exception ex) when (ex is TaskStoreException or TaskConfigurationException)
        {
            return new StartSyncResponse { Ok = false, Error = ex.Message };
        }

        var run = new RunRecord($"run-{Guid.NewGuid():N}", definition.TaskId, IpcRunKind.Execute);

        _runs[run.RunId] = run;
        TrimOldRuns();

        run.Start(ct => Task.Run(() => RunExecuteAsync(run, fingerprint, ct), CancellationToken.None));

        return new StartSyncResponse { Ok = true, Accepted = true, RunId = run.RunId };
    }

    /// <summary>取一次运行的进度快照。</summary>
    public RunProgress? GetProgress(string runId)
    {
        if (string.IsNullOrWhiteSpace(runId))
        {
            return null;
        }

        return _runs.TryGetValue(runId, out var run) ? run.Snapshot() : null;
    }

    /// <summary>
    /// 取预览差异的一页。
    /// </summary>
    /// <param name="runId">预览运行号。</param>
    /// <param name="offset">起始下标。</param>
    /// <param name="limit">本页最多多少条。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>本页与摘要；运行不存在或不是预览时返回 null。</returns>
    public async Task<(PagedResult<PreviewEntry> Page, PreviewSummary Summary)?> GetPreviewPageAsync(
        string runId,
        int offset,
        int limit,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(runId) || limit <= 0)
        {
            return null;
        }

        if (!_runs.TryGetValue(runId, out var run) || run.Kind != IpcRunKind.Preview)
        {
            return null;
        }

        var summary = run.Summary;

        if (summary is null || run.PreviewIndexPath is null)
        {
            return null;
        }

        var (items, total) = await PreviewIndex
            .ReadPageAsync(run.PreviewIndexPath, Math.Max(0, offset), limit, ct)
            .ConfigureAwait(false);

        return (
            new PagedResult<PreviewEntry>
            {
                Items = items,
                TotalCount = total,
                Offset = Math.Max(0, offset),
                Limit = limit,
            },
            summary);
    }

    /// <summary>
    /// 取冲突中心的一页冲突（**只读**：不重跑、不重扫）。
    ///
    /// 数据来自那次预览写下的**冲突专用索引**（只含 Conflict 类），
    /// 所以翻页不必全量解析整份清单。
    /// </summary>
    /// <param name="runId">预览运行号。</param>
    /// <param name="offset">起始下标。</param>
    /// <param name="limit">本页最多多少条。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>本页冲突与策略说明；运行不存在 / 不是预览时返回 null。</returns>
    public async Task<(PagedResult<ConflictEntry> Page, ConflictPolicyInfo Policy)?> GetConflictsAsync(
        string runId,
        int offset,
        int limit,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(runId) || limit <= 0)
        {
            return null;
        }

        if (!_runs.TryGetValue(runId, out var run) || run.Kind != IpcRunKind.Preview)
        {
            return null;
        }

        var conflictPath = run.ConflictIndexPath;

        if (conflictPath is null)
        {
            return null;
        }

        var (entries, total) = await PreviewIndex
            .ReadPageAsync(conflictPath, Math.Max(0, offset), limit, ct)
            .ConfigureAwait(false);

        var page = new PagedResult<ConflictEntry>
        {
            Items = [.. entries.Select(ToConflictEntry)],
            TotalCount = total,
            Offset = Math.Max(0, offset),
            Limit = limit,
        };

        return (page, CurrentPolicy());
    }

    /// <summary>
    /// 当前冲突策略的说明。
    ///
    /// ★ 这里必须写清「引擎只实现了全保留」：冲突中心如果摆一排按不动的策略按钮，
    /// 用户会以为「以 A 为准」也能用 —— 那是在暗示一个不存在的能力。
    /// </summary>
    private static ConflictPolicyInfo CurrentPolicy() => new()
    {
        Name = "全保留（KeepBoth）",
        Available = true,
        Note = "冲突时两个版本都保留：目标端旧版本改名为冲突副本，源端内容写到正式路径。"
            + "引擎当前只实现了这一种策略 —— 「以 A 为准 / 以 B 为准 / 只同步新增」在判定表里无语义，"
            + "Host 会明确拒绝，不会静默退化成全保留。",
    };

    /// <summary>
    /// 把一条冲突条目翻译成「当前策略下实际会怎么做」。
    ///
    /// 规则与计划器一致（<c>Planner.Map</c>：KeepBothConflict → KeepBoth / ToB）：
    /// 落点是 B 侧，源是 A 侧，旧版本改名成 <c>&lt;文件名&gt;.conflict-b</c>。
    /// </summary>
    private static ConflictEntry ToConflictEntry(PreviewEntry entry)
    {
        var name = Path.GetFileName(entry.Path.Replace('\\', '/'));
        var copyName = string.IsNullOrEmpty(name)
            ? entry.Path
            : ReservedPaths.ConflictFileName(name, "b");

        return new ConflictEntry
        {
            Path = entry.Path,
            LengthA = entry.LengthA,
            LengthB = entry.LengthB,
            HashA = entry.HashA,
            HashB = entry.HashB,
            ModifiedA = entry.ModifiedA,
            ModifiedB = entry.ModifiedB,
            TargetSide = "b",
            ConflictCopyName = copyName,
            ActualAction = $"B 侧旧版本改名为「{copyName}」，A 侧内容写到正式路径「{entry.Path}」。",
        };
    }

    public void Dispose()
    {
        _disposed = true;

        foreach (var run in _runs.Values)
        {
            run.Cancel();
        }
    }

    // ---------------------------------------------------------------- 运行体

    /// <summary>预览运行：只读一轮，产出指纹 + 差异索引 + 统计。</summary>
    private async Task RunPreviewAsync(RunRecord run, CancellationToken ct)
    {
        TaskDefinition? definition = null;
        try
        {
            run.SetPhase(IpcRunPhase.Starting);

            definition = TaskLoader.LoadOrThrow(_store, run.TaskId);
            var stateRoot = Path.Combine(_dataRoot, "tasks", run.TaskId);
            var task = TaskLoader.BuildOrThrow(definition, stateRoot);

            // 多客户端租约（T2.4）：任务定义里 lease = true 才接管。
            // 能力不成立就**拒绝运行** —— 不许默默当成单客户端。
            var lease = LeaseOptions.Resolve(stateRoot, definition, task, out var leaseError);
            if (leaseError is not null)
            {
                throw new TaskConfigurationException(leaseError);
            }

            using var workspace = TaskWorkspace.Create(stateRoot, task);
            await workspace.InitializeAsync(ct).ConfigureAwait(false);

            var options = workspace.BuildEngineOptions(previewOnly: true, lease: lease) with
            {
                ComputeObservationFingerprint = true,
                Progress = new RunProgressReporter(run),
            };

            var engine = new SyncEngine(options);

            run.SetPhase(IpcRunPhase.Scanning);

            var result = await engine
                .RunAsync(task, workspace.Journal, workspace.BaseStore, ct)
                .ConfigureAwait(false);

            var summary = await BuildPreviewAsync(run, result, workspace, task, ct).ConfigureAwait(false);

            run.CompletePreview(summary);
        }
        catch (OperationCanceledException)
        {
            run.Cancel();
        }
        catch (Exception ex)
        {
            run.Fail(Describe(ex), DiagnoseReadOnly(ex, definition));
        }
    }

    /// <summary>
    /// 执行运行：带指纹闸门跑一轮。
    ///
    /// 指纹不一致时引擎抛 <see cref="PreviewExpiredException"/> —— 那是**拒绝执行**，
    /// 不是失败：用户在界面上看到的是「预览已过期，请重新预览」。
    /// </summary>
    private async Task RunExecuteAsync(RunRecord run, string expectedFingerprint, CancellationToken ct)
    {
        TaskDefinition? definition = null;
        try
        {
            run.SetPhase(IpcRunPhase.Starting);

            // ★ 任务级串行：同一任务同一时刻只允许一个同步轮次（待办 #39）。
            //
            // 手动路径是「排队等」而不是「抢不到就跳过」：
            // 用户点下去的动作，跳过等于「点了没反应」，比等更差。
            // 等着期间 phase 停在 Starting，UI 能看到「正在等」而不悬空。
            //
            // 预览不拿这个门闩：它只读（写的是自己那个 runId 的预览索引），
            // 执行期间预览即使拿到旧值，也让后续指纹校验抦住 —— 已有机制。
            using var serial = await _gate.AcquireAsync(run.TaskId, ct).ConfigureAwait(false);

            definition = TaskLoader.LoadOrThrow(_store, run.TaskId);
            var stateRoot = Path.Combine(_dataRoot, "tasks", run.TaskId);
            var task = TaskLoader.BuildOrThrow(definition, stateRoot);

            // 多客户端租约：与 CLI 走同一份判定（两条路对「要不要接管」的判断必须一致）。
            var lease = LeaseOptions.Resolve(stateRoot, definition, task, out var leaseError);
            if (leaseError is not null)
            {
                throw new TaskConfigurationException(leaseError);
            }

            using var workspace = TaskWorkspace.Create(stateRoot, task);
            await workspace.InitializeAsync(ct).ConfigureAwait(false);

            var options = workspace.BuildEngineOptions(previewOnly: false, lease: lease) with
            {
                ExpectedObservationFingerprint = expectedFingerprint,
                Progress = new RunProgressReporter(run),
            };

            var engine = new SyncEngine(options);

            run.SetPhase(IpcRunPhase.Scanning);

            var result = await engine
                .RunAsync(task, workspace.Journal, workspace.BaseStore, ct)
                .ConfigureAwait(false);

            run.CompleteExecution(result, definition);
        }
        catch (PreviewExpiredException ex)
        {
            run.Fail(ex.Message);
        }
        catch (OperationCanceledException)
        {
            run.Cancel();
        }
        catch (Exception ex)
        {
            run.Fail(Describe(ex), DiagnoseReadOnly(ex, definition));
        }
    }

    /// <summary>
    /// 生成差异索引与统计摘要。
    ///
    /// 走的是**判定器**而不是计划文件：计划里只有「要做什么」，
    /// 而用户要看的是「两边分别是什么样」（大小、修改时间、摘要）——
    /// 那些信息在判定结果里（<see cref="PathDecision.A"/> / <c>B</c>）。
    ///
    /// 代价是再走一遍 merge-walk（只读索引，不再算哈希），内存仍然有界。
    /// </summary>
    private async Task<PreviewSummary> BuildPreviewAsync(
        RunRecord run,
        SyncRunResult result,
        TaskWorkspace workspace,
        SyncTask task,
        CancellationToken ct)
    {
        var indexPath = Path.Combine(workspace.Layout.DataRoot, "preview", run.RunId + ".jsonl");

        // 冲突索引单独一份：冲突中心要的是「冲突那一类」，
        // 而冲突在整份清单里可能只占千分之一 —— 每次翻页都全量解析一遍太贵。
        var conflictIndexPath = Path.Combine(
            workspace.Layout.DataRoot,
            "preview",
            run.RunId + ".conflict.jsonl");

        // 一个任务只留**一份**预览索引：旧的删掉。
        // 否则每预览一次就积一份（10 万条差异约 10 MB），任务数据目录会被慢慢吃满。
        DeleteOtherPreviewIndexes(workspace.Layout.DataRoot, indexPath, conflictIndexPath);

        // ★ 必须带上任务的排除规则（T4.5）：这一遍判定是给「预览分类」用的，
        // 不带规则就会把被排除的路径算成「仅 A 有」—— 预览里就看不到「排除项」了
        // （用户会以为那些文件真的要被同步过去）。
        var reconciler = new Reconciler(new ReconcileOptions
        {
            NameComparison = workspace.Comparison,
            Excludes = task.Excludes,
        });

        var baseIndexPath = File.Exists(workspace.BaseStore.BasePath)
            ? workspace.BaseStore.BasePath
            : null;

        var same = 0;
        var onlyOnA = 0;
        var onlyOnB = 0;
        var different = 0;
        var conflict = 0;
        var delete = 0;
        var attention = 0;
        var excluded = 0;
        var directories = 0;
        long total = 0;

        using (var writer = new PreviewIndex.Writer(indexPath))
        using (var conflictWriter = new PreviewIndex.Writer(conflictIndexPath))
        {
            await foreach (var decision in reconciler
                .ReconcileAsync(result.ScanA, result.ScanB, baseIndexPath, ct)
                .ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();

                var entry = PreviewClassifier.ToEntry(decision);

                total++;

                switch (entry.Category)
                {
                    case PreviewCategory.Same:
                        same++;
                        break;
                    case PreviewCategory.OnlyOnA:
                        onlyOnA++;
                        break;
                    case PreviewCategory.OnlyOnB:
                        onlyOnB++;
                        break;
                    case PreviewCategory.Different:
                        different++;
                        break;
                    case PreviewCategory.Conflict:
                        conflict++;
                        break;
                    case PreviewCategory.Delete:
                        delete++;
                        break;
                    case PreviewCategory.Excluded:
                        excluded++;
                        break;
                    default:
                        attention++;
                        break;
                }

                if (entry.IsDirectory)
                {
                    directories++;
                }

                await writer.WriteAsync(entry, ct).ConfigureAwait(false);

                if (entry.Category == PreviewCategory.Conflict)
                {
                    await conflictWriter.WriteAsync(entry, ct).ConfigureAwait(false);
                }
            }

            await writer.CompleteAsync(ct).ConfigureAwait(false);
            await conflictWriter.CompleteAsync(ct).ConfigureAwait(false);
        }

        run.SetPreviewIndexPath(indexPath, conflictIndexPath);

        return new PreviewSummary
        {
            Fingerprint = result.ObservationFingerprint ?? string.Empty,
            ScannedOnA = result.ScanA.ObservedEntryCount,
            ScannedOnB = result.ScanB.ObservedEntryCount,
            TotalPaths = total,
            SameCount = same,
            OnlyOnACount = onlyOnA,
            OnlyOnBCount = onlyOnB,
            DifferentCount = different,
            ConflictCount = conflict,
            DeleteCount = delete,
            AttentionCount = attention,
            ExcludedCount = excluded,
            DirectoryCount = directories,
        };
    }

    /// <summary>删掉同一个任务下的其它预览索引（只保留本次的）。</summary>
    private static void DeleteOtherPreviewIndexes(string taskStateRoot, params string[] keepPaths)
    {
        var directory = Path.Combine(taskStateRoot, "preview");

        if (!Directory.Exists(directory))
        {
            return;
        }

        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var path in keepPaths)
        {
            keep.Add(Path.GetFullPath(path));
        }

        try
        {
            foreach (var file in Directory.EnumerateFiles(directory, "*.jsonl"))
            {
                if (keep.Contains(Path.GetFullPath(file)))
                {
                    continue;
                }

                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 清不掉旧索引不影响本轮：它只是磁盘上的一个文件。
        }
    }

    /// <summary>
    /// 执行阶段出现权限不足的单项失败时，按侧生成只读诊断报告：
    /// 先扫一遍同步根（能访问但写不了的文件 + 根状态），再把失败项里没扫到的路径补上。
    /// </summary>
    private static IReadOnlyList<ReadOnlyAccessReport>? BuildDeniedReports(
        TaskDefinition definition,
        IReadOnlyList<DeniedFileFailure> deniedFiles)
    {
        var reports = new List<ReadOnlyAccessReport>();
        foreach (var side in new[] { "a", "b" })
        {
            var denied = deniedFiles.Where(f => f.Side == side).ToList();
            if (denied.Count == 0)
            {
                continue;
            }

            var root = side == "a" ? definition.RootA : definition.RootB;
            ReadOnlyAccessReport report;
            try
            {
                report = ReadOnlyEndpointInspector.Inspect(root, side);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
            {
                report = new ReadOnlyAccessReport
                {
                    Side = side,
                    Root = root,
                    RootReadable = true,
                    RootWritable = true,
                };
            }

            var files = report.Files.ToList();
            var truncated = report.Truncated;
            foreach (var failure in denied)
            {
                if (files.Any(existing => string.Equals(existing.Path, failure.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (files.Count >= ReadOnlyEndpointInspector.MaxListedFiles)
                {
                    truncated = true;
                    break;
                }

                files.Add(new ReadOnlyFileEntry
                {
                    Path = failure.Path,
                    Reason = "无写入权限（ACL / 共享权限 / 只读属性）",
                });
            }

            reports.Add(report with { Files = files, Truncated = truncated });
        }

        return reports.Count == 0 ? null : reports;
    }

    /// <summary>
    /// 运行因权限不足失败时，扫描涉及到的同步根，找出「能访问但写不了」的文件。
    /// 非权限类失败返回 null；诊断自身失败一律吞掉（绝不能掩盖原始失败）。
    /// </summary>
    private static IReadOnlyList<ReadOnlyAccessReport>? DiagnoseReadOnly(Exception failure, TaskDefinition? definition)
    {
        if (definition is null)
        {
            return null;
        }

        var exceptions = Flatten(failure);
        if (!exceptions.Any(IsPermissionError))
        {
            return null;
        }

        var sides = new List<string>(2);
        var endpoint = exceptions.OfType<EndpointException>().FirstOrDefault();
        if (endpoint?.Side is "a" or "b")
        {
            sides.Add(endpoint.Side);
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(definition.RootA))
            {
                sides.Add("a");
            }

            if (!string.IsNullOrWhiteSpace(definition.RootB))
            {
                sides.Add("b");
            }
        }

        var reports = new List<ReadOnlyAccessReport>(sides.Count);
        foreach (var side in sides)
        {
            var root = side == "a" ? definition.RootA : definition.RootB;
            if (string.IsNullOrWhiteSpace(root))
            {
                continue;
            }

            try
            {
                reports.Add(ReadOnlyEndpointInspector.Inspect(root, side));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
            {
                // 诊断失败不掩盖原始失败：没报告就当没诊断出来。
            }
        }

        return reports.Count == 0 ? null : reports;
    }

    private static List<Exception> Flatten(Exception failure)
    {
        var all = new List<Exception>();
        var pending = new Queue<Exception>();
        pending.Enqueue(failure);
        while (pending.Count > 0)
        {
            var current = pending.Dequeue();
            all.Add(current);
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    pending.Enqueue(inner);
                }
            }
            else if (current.InnerException is { } next)
            {
                pending.Enqueue(next);
            }
        }

        return all;
    }

    /// <summary>是不是「权限不足」类失败（只认 AccessDenied 或 Win32 5；不含 1326 错密码）。</summary>
    private static bool IsPermissionError(Exception exception) =>
        (exception is EndpointException endpoint && endpoint.Kind == EndpointErrorKind.AccessDenied)
        || (exception is not AggregateException && WindowsErrorClassifier.TryGetWin32Error(exception) == 5);

    /// <summary>把异常翻译成一句人话（用户看到的就是它）。</summary>
    private static string Describe(Exception ex) => ex switch
    {
        EmptySideGuardException guard => guard.Message,
        RecoveryBlockedException blocked => blocked.Message,
        EndpointException endpoint => endpoint.Message,
        PreviewExpiredException expired => expired.Message,
        InvalidOperationException invalid => invalid.Message,
        TaskConfigurationException config => config.Message,
        TaskStoreException store => store.Message,
        OperationCanceledException => "运行已被取消。",
        _ => $"{ex.GetType().Name}：{ex.Message}",
    };

    /// <summary>策略的中文名（错误提示用）。</summary>
    private static string DecisionText(IpcDecision decision) => decision switch
    {
        IpcDecision.KeepBoth => "全保留",
        IpcDecision.PreferA => "以 A 为准",
        IpcDecision.PreferB => "以 B 为准",
        IpcDecision.NewOnly => "只同步新增",
        IpcDecision.Skip => "不同步",
        _ => "未知策略",
    };

    /// <summary>清理太老的运行记录（只清已结束的，且连带删掉它的差异索引文件）。</summary>
    private void TrimOldRuns()
    {
        if (_runs.Count <= MaxRetainedRuns)
        {
            return;
        }

        List<KeyValuePair<string, RunRecord>> finished;

        lock (_lock)
        {
            finished = _runs
                .Where(pair => pair.Value.Finished)
                .OrderBy(pair => pair.Value.StartedAtUtc)
                .Take(_runs.Count - MaxRetainedRuns)
                .ToList();
        }

        foreach (var pair in finished)
        {
            if (_runs.TryRemove(pair.Key, out var removed))
            {
                removed.DeletePreviewIndex();
            }
        }
    }

    /// <summary>
    /// 一次运行的记录。
    ///
    /// 字段由后台线程写、由管道线程读 —— 所有读写都在同一把锁里，
    /// 快照是**一次性复制**出来的值（UI 拿到的是不可变记录）。
    /// </summary>
    private sealed class RunRecord
    {
        private readonly object _sync = new();
        private readonly CancellationTokenSource _cts = new();

        public RunRecord(string runId, string taskId, IpcRunKind kind)
        {
            RunId = runId;
            TaskId = taskId;
            Kind = kind;
            StartedAtUtc = DateTimeOffset.UtcNow;
            Phase = IpcRunPhase.Queued;
        }

        public string RunId { get; }

        public string TaskId { get; }

        public IpcRunKind Kind { get; }

        public DateTimeOffset StartedAtUtc { get; }

        public IpcRunPhase Phase { get; private set; }

        public bool Finished { get; private set; }

        public long Completed { get; private set; }

        public long Total { get; private set; }

        public string? Error { get; private set; }

        public string? Fingerprint { get; private set; }

        public PreviewSummary? Summary { get; private set; }

        public string? PreviewIndexPath { get; private set; }

        /// <summary>冲突专用索引路径（只含 Conflict 类）。</summary>
        public string? ConflictIndexPath { get; private set; }

        public DateTimeOffset? FinishedAtUtc { get; private set; }

        public int SucceededCount { get; private set; }

        public int FailedCount { get; private set; }

        public int SkippedCount { get; private set; }

        /// <summary>只读诊断报告（权限不足失败时有值）。</summary>
        public IReadOnlyList<ReadOnlyAccessReport>? ReadOnlyAccess { get; private set; }

        /// <summary>启动后台任务。</summary>
        public void Start(Func<CancellationToken, Task> body)
        {
            _ = Task.Run(() => body(_cts.Token), CancellationToken.None);
        }

        /// <summary>取消。</summary>
        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void SetPhase(IpcRunPhase phase)
        {
            lock (_sync)
            {
                Phase = phase;
            }
        }

        /// <summary>设置差异索引文件路径（跑完之后才知道）。</summary>
        public void SetPreviewIndexPath(string path, string? conflictPath = null)
        {
            lock (_sync)
            {
                PreviewIndexPath = path;
                ConflictIndexPath = conflictPath;
            }
        }

        /// <summary>应用引擎上报的进度。</summary>
        public void ApplyProgress(SyncProgress progress)
        {
            lock (_sync)
            {
                Phase = Map(progress.Phase);
                Completed = progress.Completed;
                Total = progress.Total;
            }
        }

        /// <summary>预览完成。</summary>
        public void CompletePreview(PreviewSummary summary)
        {
            lock (_sync)
            {
                Summary = summary;
                Fingerprint = summary.Fingerprint;
                Phase = IpcRunPhase.Completed;
                Finished = true;
                FinishedAtUtc = DateTimeOffset.UtcNow;
            }
        }

        /// <summary>执行完成。</summary>
        public void CompleteExecution(SyncRunResult result, TaskDefinition? definition = null)
        {
            lock (_sync)
            {
                Fingerprint = result.ObservationFingerprint;
                SucceededCount = result.Execution?.SucceededCount ?? 0;
                FailedCount = result.Execution?.FailedCount ?? 0;
                SkippedCount = result.Execution?.SkippedCount ?? 0;
                Completed = result.Execution?.TotalCount ?? result.Plan.ItemCount;
                Total = result.Plan.ItemCount;

                if (definition is not null
                    && result.Execution is { DeniedFiles.Count: > 0 } execution)
                {
                    ReadOnlyAccess = BuildDeniedReports(definition, execution.DeniedFiles);
                }
                Phase = IpcRunPhase.Completed;
                Finished = true;
                FinishedAtUtc = DateTimeOffset.UtcNow;
            }
        }

        /// <summary>失败。</summary>
        public void Fail(string error, IReadOnlyList<ReadOnlyAccessReport>? readOnlyAccess = null)
        {
            lock (_sync)
            {
                Error = error;
                ReadOnlyAccess = readOnlyAccess;
                Phase = IpcRunPhase.Failed;
                Finished = true;
                FinishedAtUtc = DateTimeOffset.UtcNow;
            }
        }

        /// <summary>取进度快照。</summary>
        public RunProgress Snapshot()
        {
            lock (_sync)
            {
                return new RunProgress
                {
                    RunId = RunId,
                    TaskId = TaskId,
                    Kind = Kind,
                    Phase = Phase,
                    Finished = Finished,
                    Completed = Completed,
                    Total = Total,
                    StartedAtUtc = StartedAtUtc,
                    FinishedAtUtc = FinishedAtUtc,
                    Error = Error,
                    Preview = Summary,
                    SucceededCount = SucceededCount,
                    FailedCount = FailedCount,
                    SkippedCount = SkippedCount,
                    ReadOnlyAccess = ReadOnlyAccess,
                };
            }
        }

        /// <summary>删掉差异索引文件（运行记录被清理时调用）。</summary>
        public void DeletePreviewIndex()
        {
            string? path;
            string? conflictPath;

            lock (_sync)
            {
                path = PreviewIndexPath;
                conflictPath = ConflictIndexPath;
                PreviewIndexPath = null;
                ConflictIndexPath = null;
            }

            foreach (var candidate in new[] { path, conflictPath })
            {
                if (candidate is null)
                {
                    continue;
                }

                try
                {
                    if (File.Exists(candidate))
                    {
                        File.Delete(candidate);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // 清不掉就留着：它只是任务数据目录里的一个文件，不是用户数据。
                }
            }
        }

        /// <summary>引擎阶段 → IPC 阶段。</summary>
        private static IpcRunPhase Map(SyncProgressPhase phase) => phase switch
        {
            SyncProgressPhase.Starting => IpcRunPhase.Starting,
            SyncProgressPhase.Scanning => IpcRunPhase.Scanning,
            SyncProgressPhase.Planning => IpcRunPhase.Planning,
            SyncProgressPhase.Executing => IpcRunPhase.Executing,
            SyncProgressPhase.Completed => IpcRunPhase.Completed,
            SyncProgressPhase.Failed => IpcRunPhase.Failed,
            _ => IpcRunPhase.Queued,
        };
    }

    /// <summary>把引擎的进度回调接到运行记录上（回调异常不许影响同步）。</summary>
    private sealed class RunProgressReporter(RunRecord run) : IProgress<SyncProgress>
    {
        public void Report(SyncProgress value)
        {
            try
            {
                run.ApplyProgress(value);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
            {
            }
        }
    }
}
