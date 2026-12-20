using System.Globalization;
using FileSync.Abstractions.Ipc;

namespace FileSync.Host.Monitoring;

/// <summary>
/// 首次升级提示（#40 第 10 步）：告诉用户「已为您开启自动同步」。
///
/// ### 为什么要有
///
/// 产品决策是**默认开**（包括升级前的老任务）。这意味着用户第一次升级并启动后，
/// 磁盘会开始自己动 —— 而他**没授权过**这件事。
/// 不说一声的话，「升级后文件自己变了」会变成一个莫名其妙的惊吓，
/// 用户很可能先去查杀软而不是查我们的文档。
///
/// ### 规则
///
/// <list type="bullet">
/// <item><b>只提示一次</b>：提示过就写标记文件，以后不再提示（每次启动都弹是骚扰）；</item>
/// <item><b>只托盘气泡，不弹系统窗</b>：系统窗抢焦点、阻断操作；</item>
/// <item><b>只在「真的有老任务」时提示</b>：全是新任务（显式配过）就不用提
/// —— 用户自己配的，不用教他；</item>
/// <item><b>提示不了就算了</b>：没有托盘（非交互式会话）就静默跳过，
/// 不影响任何功能。</item>
/// </list>
/// </summary>
public sealed class AutoSyncUpgradeNotice
{
    /// <summary>标记文件名（放在全局数据根目录下）。</summary>
    public const string MarkerFileName = "autosync-upgrade-notice.json";

    private readonly string _markerPath;
    private readonly object _gate = new();

    /// <summary>构造提示器。</summary>
    /// <param name="dataRoot">全局数据根目录（标记文件落在这里）。</param>
    public AutoSyncUpgradeNotice(string dataRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(dataRoot);

        _markerPath = Path.Combine(Path.GetFullPath(dataRoot), MarkerFileName);
    }

    /// <summary>
    /// 判断「这次要不要提示」，并**在判定为要提示时立刻写标记**。
    ///
    /// 先写标记再提示：宁可漏提示一次，也不要在提示失败时反复弹。
    /// </summary>
    /// <param name="tasks">当前任务清单。</param>
    /// <returns>要提示时返回提示文案；不该提示返回 null。</returns>
    public string? Prepare(IReadOnlyList<TaskDefinition> tasks)
    {
        ArgumentNullException.ThrowIfNull(tasks);

        lock (_gate)
        {
            if (AlreadyNotified())
            {
                return null;
            }

            // 老任务 = 没显式配过自动同步的（AutoSync 为 null）。
            // 一个都没有 = 全是用户自己配的任务 → 不用教。
            var legacyCount = tasks.Count(task => task.AutoSync is null);

            if (legacyCount == 0)
            {
                return null;
            }

            // 先写标记：即使后面托盘气泡没弹出来，也不再反复尝试。
            TryWriteMarker(legacyCount);

            return legacyCount == 1
                ? "已为 1 个原有任务开启自动同步：文件变化后会自动同步。可在配置页关闭。"
                : $"已为 {legacyCount} 个原有任务开启自动同步：文件变化后会自动同步。可在配置页关闭。";
        }
    }

    /// <summary>标记文件是否已经存在（已提示过）。</summary>
    /// <returns>true = 已经提示过了。</returns>
    public bool AlreadyNotified()
    {
        try
        {
            return File.Exists(_markerPath);
        }
        catch (IOException)
        {
            // 读不了就当没提示过（宁可多提示一次）。
            return false;
        }
    }

    private void TryWriteMarker(int legacyCount)
    {
        try
        {
            var directory = Path.GetDirectoryName(_markerPath);

            if (directory is not null)
            {
                Directory.CreateDirectory(directory);
            }

            // 原子写：先写临时文件再替换（写一半断电不会留下半个文件，
            // 下次启动读坏了会当成「没提示过」——那只是多提示一次，不会出错）。
            //
            // ★ 用**纯文本**而不是 JSON：本项目要过 NativeAOT，
            // JSON 必须走源生成上下文（IL2026/IL3050 直接报编译错）。
            // 这个标记只有「有没有」的意义，格式不必讲究。
            var temporary = _markerPath + ".tmp";

            File.WriteAllText(
                temporary,
                $"{DateTimeOffset.UtcNow:O}\t{legacyCount.ToString(CultureInfo.InvariantCulture)}");

            File.Move(temporary, _markerPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 写不了标记不算失败：功能不受影响，只是下次可能再提示一次。
        }
    }
}
