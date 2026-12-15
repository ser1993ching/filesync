using FileSync.Host;

using var cancellation = new CancellationTokenSource();

Console.CancelKeyPress += (_, eventArgs) =>
{
    // Ctrl+C：先让命令自己收尾（别直接杀进程，避免留下半个状态）。
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

return await CommandLine.RunAsync(args, Console.Out, Console.Error, cancellation.Token, Console.In);
