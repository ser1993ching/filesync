using FileSync.Engine.Monitoring;

namespace FileSync.Tests;

/// <summary>
/// 「需要对账」标记（阶段 3 T3.4）。
///
/// 三条纪律在这里被钉死：
/// <list type="number">
/// <item>置脏是**合并**的：已经脏了就不重复写（变化提示的频率远高于同步轮次）；</item>
/// <item>清脏是**比较并交换**：代数变了就说明扫描期间又来了变化，这时不许清；</item>
/// <item>读不出来**保守按脏处理**：「不知道」不等于「干净」。</item>
/// </list>
/// </summary>
public sealed class DirtyFlagTests : IDisposable
{
    private readonly string _directory;

    private readonly string _path;

    public DirtyFlagTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "filesync-dirty-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "dirty.json");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响结论。
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task 文件不存在时读出来是null_即从未脏过()
    {
        Assert.Null(await DirtyFlag.ReadAsync(_path, CancellationToken.None));
    }

    [Fact]
    public async Task 置脏后能读回_并带上原因()
    {
        var state = await DirtyFlag.MarkDirtyAsync(_path, "fsw-overflow", CancellationToken.None);

        Assert.True(state.Dirty);
        Assert.Equal(1, state.Generation);

        var read = await DirtyFlag.ReadAsync(_path, CancellationToken.None);

        Assert.NotNull(read);
        Assert.True(read!.Dirty);
        Assert.Equal(1, read.Generation);
        Assert.Equal("fsw-overflow", read.Reason);
    }

    [Fact]
    public async Task 重复置脏是合并的_代数不增_原因保留最早那条()
    {
        await DirtyFlag.MarkDirtyAsync(_path, "第一条原因", CancellationToken.None);
        var second = await DirtyFlag.MarkDirtyAsync(_path, "第二条原因", CancellationToken.None);

        Assert.True(second.Dirty);
        Assert.Equal(1, second.Generation);
        Assert.Equal("第一条原因", second.Reason);
    }

    [Fact]
    public async Task 清脏后变干净_代数保留()
    {
        var dirty = await DirtyFlag.MarkDirtyAsync(_path, "原因", CancellationToken.None);

        Assert.True(await DirtyFlag.ClearIfUnchangedAsync(_path, dirty.Generation, CancellationToken.None));

        var read = await DirtyFlag.ReadAsync(_path, CancellationToken.None);

        Assert.NotNull(read);
        Assert.False(read!.Dirty);
        Assert.Equal(1, read.Generation);
    }

    [Fact]
    public async Task 代数对不上时_不许清()
    {
        // 引擎读到代数 1 → 扫描期间监控又置脏（代数 2）→ 引擎的收尾不许把它抹掉。
        await DirtyFlag.MarkDirtyAsync(_path, "第一次", CancellationToken.None);

        // 模拟「期间来了新变化」：清脏失败 → 再置脏 → 代数变成 2。
        var current = await DirtyFlag.ReadAsync(_path, CancellationToken.None);
        Assert.NotNull(current);

        await File.WriteAllTextAsync(_path, $$"""{"dirty":true,"generation":2,"reason":"新变化"}""");

        Assert.False(await DirtyFlag.ClearIfUnchangedAsync(_path, current!.Generation, CancellationToken.None));

        var read = await DirtyFlag.ReadAsync(_path, CancellationToken.None);
        Assert.True(read!.Dirty);
        Assert.Equal(2, read.Generation);
    }

    [Fact]
    public async Task 清过之后再脏_代数继续往上走()
    {
        var first = await DirtyFlag.MarkDirtyAsync(_path, "第一次", CancellationToken.None);
        await DirtyFlag.ClearIfUnchangedAsync(_path, first.Generation, CancellationToken.None);

        var second = await DirtyFlag.MarkDirtyAsync(_path, "第二次", CancellationToken.None);

        Assert.True(second.Dirty);
        Assert.Equal(2, second.Generation);
    }

    [Fact]
    public async Task 标记文件损坏时保守按脏处理()
    {
        await File.WriteAllTextAsync(_path, "这不是 JSON");

        var read = await DirtyFlag.ReadAsync(_path, CancellationToken.None);

        Assert.NotNull(read);
        Assert.True(read!.Dirty);
        Assert.Equal(0, read.Generation);
    }
}
