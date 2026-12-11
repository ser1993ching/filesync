namespace FileSync.Abstractions.Tasks;

/// <summary>任务运行状态。</summary>
public enum TaskRunState
{
    Idle = 0,
    Starting,
    Scanning,
    Planning,
    Executing,
    Recovering,
    Paused,
    Failed,
}
