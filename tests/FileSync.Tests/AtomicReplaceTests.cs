using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 原子替换原语的回归门禁。
///
/// 依据实验一：NTFS 上 `FileRenameInfoEx` + POSIX 语义在目标被打开时仍可完成替换，
/// 旧句柄读到完整旧内容、新读者读到完整新内容。
/// 依据实验四：SMB 端点不支持该原语（Win32 错误 87）。
/// </summary>
public class AtomicReplaceTests : IDisposable
{
    private readonly string _root;

    public AtomicReplaceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "filesync-atomic-replace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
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
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void Replaces_Existing_Target_Atomically()
    {
        var source = Path.Combine(_root, "new.txt");
        var target = Path.Combine(_root, "target.txt");
        File.WriteAllText(source, "new-content");
        File.WriteAllText(target, "old-content");

        Assert.True(AtomicReplace.TryReplace(source, target, out var error));
        Assert.Equal(0, error);
        Assert.Equal("new-content", File.ReadAllText(target));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void Creates_Target_When_It_Does_Not_Exist()
    {
        var source = Path.Combine(_root, "fresh.txt");
        var target = Path.Combine(_root, "missing.txt");
        File.WriteAllText(source, "content");

        Assert.True(AtomicReplace.TryReplace(source, target, out _));
        Assert.Equal("content", File.ReadAllText(target));
    }

    [Fact]
    public void Replaces_Target_That_Is_Open_By_Another_Handle()
    {
        // 这是 NTFS 与 SMB 的关键差异：NTFS 上目标被打开（且共享 Delete）时仍可替换。
        var source = Path.Combine(_root, "new-open.txt");
        var target = Path.Combine(_root, "target-open.txt");
        File.WriteAllText(source, "new-content");
        File.WriteAllText(target, "old-content");

        using var handle = File.OpenHandle(
            target,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.None);

        Assert.True(AtomicReplace.TryReplace(source, target, out var error));
        Assert.Equal(0, error);
        Assert.Equal("new-content", File.ReadAllText(target));
    }

    [Fact]
    public void Old_Handle_Still_Reads_The_Old_Content()
    {
        // 原子替换成立的关键证据：旧句柄不能读到撕裂内容。
        var source = Path.Combine(_root, "new-torn.txt");
        var target = Path.Combine(_root, "target-torn.txt");
        File.WriteAllText(source, "new-content");
        File.WriteAllText(target, "old-content");

        using var handle = File.OpenHandle(
            target,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.None);

        Assert.True(AtomicReplace.TryReplace(source, target, out _));

        using var stream = new FileStream(handle, FileAccess.Read, 4096, isAsync: false);
        stream.Seek(0, SeekOrigin.Begin);
        using var reader = new StreamReader(stream);

        Assert.Equal("old-content", reader.ReadToEnd());
        Assert.Equal("new-content", File.ReadAllText(target));
    }

    [Fact]
    public void Fails_Without_Mutating_Target_When_Source_Is_Missing()
    {
        var target = Path.Combine(_root, "target-intact.txt");
        File.WriteAllText(target, "old-content");

        var source = Path.Combine(_root, "does-not-exist.txt");

        Assert.False(AtomicReplace.TryReplace(source, target, out var error));
        Assert.NotEqual(0, error);
        Assert.Equal("old-content", File.ReadAllText(target));
    }
}
