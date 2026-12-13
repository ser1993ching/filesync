using System.Text;
using FileSync.Abstractions.Endpoints;
using FileSync.Engine.Recovery;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 故障注入矩阵 F01–F16 的本地自动化用例（阶段 1 / T1.11）。
///
/// 矩阵与归属见 `docs/故障注入矩阵.md`。本文件只放**跨进程强杀**与**端到端**两类用例；
/// 纯端点级的注入在各自文件里（`ExecutorTests` / `SyncRandomModelTests`）。
///
/// 三条纪律（与矩阵报告 §1.1 一致）：
/// 1. 注入钩子只存在于测试程序集，生产代码（`src/**`）不加测试专用分支；
/// 2. 跨进程强杀统一用「标记文件 + 父进程强杀」，不用 <c>Environment.FailFast</c>
///    （交互式 Windows 会弹「已停止工作」对话框把测试卡死）；
/// 3. 用例断言的是**通过标准里点名的行为**，不是"跑过一遍"。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class FaultInjectionTests
{
    /// <summary>复制注入用的源文件长度（4 MiB：足够让 1% 与 99% 都落在一个 128 KiB 缓冲区之外）。</summary>
    private const long SourceLength = 4 * 1024 * 1024;

    // ================================================================ F01

    /// <summary>
    /// F01：复制 1% / 50% / 99% 时杀进程。
    ///
    /// 通过标准：**正式目标不出现半成品；重启后可恢复**。
    ///
    /// 断言分四步：
    /// 1. 崩溃瞬间正式路径上必须是**完整的旧版本**（不能是复制了一半的新内容）；
    /// 2. 半截内容只允许待在临时文件里，且临时文件的字节数正好是 P%（证明注入点真的在"复制到 P%"）；
    /// 3. 重启恢复把临时文件判为"不完整、丢弃重试"，正式目标仍是旧版本；
    /// 4. 再跑一轮（模拟重启后的重试）目标收敛到新内容，旧版本进了回收区（不得静默丢失）。
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(50)]
    [InlineData(99)]
    public async Task Fault_F01_复制进行到指定百分比时杀进程_正式目标无半成品且重启后可恢复(int percent)
    {
        using var workspace = new CrashTestWorkspace();
        workspace.WriteSourceBytes(SourceLength);
        workspace.WriteTarget("旧版本内容");

        await CrashWorkerRunner.RunAndKillAsync(workspace, "CopyProgress", percent);

        var target = Path.Combine(workspace.TargetRoot, "file.txt");

        // 1. 正式目标不得出现半成品：仍是完整的旧版本。
        Assert.Equal("旧版本内容", File.ReadAllText(target));

        // 2. 半截内容只在临时文件里，字节数正好是 P%。
        var temporary = Assert.Single(
            Directory.GetFiles(workspace.TargetRoot, "*.filesync-tmp.*", SearchOption.AllDirectories));

        var expectedBytes = SourceLength * percent / 100;
        Assert.Equal(expectedBytes, new FileInfo(temporary).Length);

        // 3. 重启恢复：临时文件不完整 → 丢弃并标记可重试，正式目标不动。
        var (report, _) = await CrashRecovery.RecoverAsync(workspace);

        var outcome = Assert.Single(report.Outcomes);
        Assert.Equal(RecoveryDecision.DiscardTemporaryRetryable, outcome.Decision);
        Assert.True(outcome.Retryable);
        Assert.False(report.BaseAdvanced);

        Assert.Equal("旧版本内容", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(workspace.TargetRoot, "*.filesync-tmp.*", SearchOption.AllDirectories));

        // 4. 重启后重跑：目标收敛到新内容，旧版本进回收区。
        await CrashWorkerRunner.RunToCompletionAsync(workspace);

        Assert.Equal(SourceLength, new FileInfo(target).Length);
        Assert.Equal("旧版本内容", await ReadRecycleContentAsync(workspace));
    }

    /// <summary>回收区里的旧版本内容（任取一条文件条目）。</summary>
    private static async Task<string> ReadRecycleContentAsync(CrashTestWorkspace workspace)
    {
        var target = WindowsFileSystemEndpoint.CreateProbed(
            workspace.TargetRoot,
            resolveFileIds: false,
            stateRootPath: workspace.StateRoot);

        await foreach (var entry in target.EnumerateRecycleAsync(CancellationToken.None))
        {
            if (entry.Kind != EntryKind.File)
            {
                continue;
            }

            await using var stream = await target.OpenRecycleReadAsync(entry.Path, CancellationToken.None);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return await reader.ReadToEndAsync();
        }

        Assert.Fail("回收区里没有旧版本。");
        return string.Empty;
    }
}
