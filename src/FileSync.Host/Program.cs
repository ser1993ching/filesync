using FileSync.Host;

using var cancellation = new CancellationTokenSource();

// L3 线程收敛（WORKLOG §151.5）：线程池上限 = min(处理器数, 8)。
//
// 为什么：Workstation GC 下线程池上限默认 = 处理器数，同步期实测 16–19 条线程，
// 每条线程栈提交 ≈ 0.5 MB，是同步期非托管私有的主要来源之一。
// 收到 8 以内后，出口判据是「线程 ≤ 12 + 耗时回退 ≤ 15%」——耗时必须实测（L3 的门禁）。
//
// 为什么不会饿死：本工程的执行路径全是异步 I/O（await 到 IOCP 上续），唯一显式的
// CPU 并行是执行器的有界并发复制；收窄只影响同时跑的 CPU 段数量，不影响正确性。
// GC 线程数不受此设置影响（Workstation GC 自行决定）。
ThreadPool.GetMinThreads(out var minWorker, out var minIocp);
ThreadPool.GetMaxThreads(out _, out var iocpMax);
var workerMax = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));
if (workerMax < minWorker)
{
    ThreadPool.SetMinThreads(workerMax, minIocp);
}

ThreadPool.SetMaxThreads(workerMax, iocpMax);

Console.CancelKeyPress += (_, eventArgs) =>
{
    // Ctrl+C：先让命令自己收尾（别直接杀进程，避免留下半个状态）。
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

return await CommandLine.RunAsync(args, Console.Out, Console.Error, cancellation.Token, Console.In);
