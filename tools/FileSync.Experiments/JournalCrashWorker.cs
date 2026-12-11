using FileSync.Abstractions.State;
using FileSync.Storage.Journal;
using FileSync.Storage.Snapshots;

namespace FileSync.Experiments;

/// <summary>
/// 崩溃模拟子进程。父进程在指定时机强杀本进程，用于观察半写与提交中断的真实后果。
/// </summary>
public static class JournalCrashWorker
{
    public static async Task<int> Run(string[] args)
    {
        string? root = null;
        var mode = "journal";

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--root" when i + 1 < args.Length:
                    root = args[++i];
                    break;
                case "--mode" when i + 1 < args.Length:
                    mode = args[++i];
                    break;
                default:
                    Console.Error.WriteLine($"无法识别的参数 '{args[i]}'");
                    return 2;
            }
        }

        if (root is null)
        {
            Console.Error.WriteLine("缺少 --root");
            return 2;
        }

        Directory.CreateDirectory(root);
        var readyMarker = Path.Combine(root, "child-ready");

        if (mode == "snapshot")
        {
            await RunSnapshotMode(root, readyMarker).ConfigureAwait(false);
            return 0;
        }

        await RunJournalMode(root, readyMarker).ConfigureAwait(false);
        return 0;
    }

    private static async Task RunJournalMode(string root, string readyMarker)
    {
        var journalPath = Path.Combine(root, "journal", "segment-000001.log");
        Directory.CreateDirectory(Path.GetDirectoryName(journalPath)!);

        using var writer = new JournalWriter(journalPath);
        var payload = new byte[512];
        Array.Fill(payload, (byte)0x5A);

        var index = 0;
        while (true)
        {
            await writer.AppendAsync(StateRecordType.OperationStarted, "task-crash", payload, CancellationToken.None).ConfigureAwait(false);
            index++;

            if (index == 1)
            {
                File.WriteAllText(readyMarker, "ready");
            }

            await Task.Delay(1).ConfigureAwait(false);
        }
    }

    private static async Task RunSnapshotMode(string root, string readyMarker)
    {
        var layout = new Storage.Layout.StateLayout { DataRoot = root };
        var store = new SnapshotStore(layout);

        var content = new byte[64 * 1024];
        Array.Fill(content, (byte)0xA5);

        // 写入临时 Snapshot 后停在这里，等待父进程强杀：manifest 尚未更新。
        await WriteTempSnapshotOnlyAsync(store, layout, 2, content).ConfigureAwait(false);
        File.WriteAllText(readyMarker, "ready");

        while (true)
        {
            await Task.Delay(10).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 只写临时 Snapshot 并 Flush，不发布也不更新 manifest。用于模拟"提交中断"。
    /// </summary>
    private static async Task WriteTempSnapshotOnlyAsync(SnapshotStore store, Storage.Layout.StateLayout layout, long sequence, byte[] content)
    {
        Directory.CreateDirectory(layout.SnapshotDirectory);

        var finalPath = layout.SnapshotPath(sequence);
        var tempPath = finalPath + ".tmp";

        await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.None))
        {
            await stream.WriteAsync(content).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }
    }
}
