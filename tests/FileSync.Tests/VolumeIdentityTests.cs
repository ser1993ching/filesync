using FileSync.Storage.Layout;

namespace FileSync.Tests;

/// <summary>
/// 卷身份判定（回收区必须与同步 root 同卷的前提）。
///
/// 这是一条**必要不充分**判定：判错方向的代价不对称 ——
/// 把同卷判成不同卷只是多要一次配置；把不同卷判成同卷会让「移入回收区」变成
/// 跨卷复制 + 删除（中途失败两头都不完整）。因此这里的用例偏向保守。
/// </summary>
public sealed class VolumeIdentityTests
{
    private static string BS => new('\\', 2);

    [Fact]
    public void Unc_同一共享不同子目录_算同卷()
    {
        Assert.True(VolumeIdentity.SameVolume(
            BS + "nas" + '\\' + "share" + '\\' + "a",
            BS + "nas" + '\\' + "share" + '\\' + "b" + '\\' + "c"));
    }

    [Fact]
    public void Unc_不同共享_不算同卷()
    {
        Assert.False(VolumeIdentity.SameVolume(
            BS + "nas" + '\\' + "share1",
            BS + "nas" + '\\' + "share2"));
    }

    [Fact]
    public void Unc_不同主机_不算同卷()
    {
        Assert.False(VolumeIdentity.SameVolume(
            BS + "nas1" + '\\' + "share",
            BS + "nas2" + '\\' + "share"));
    }

    [Fact]
    public void Unc_大小写不敏感()
    {
        Assert.True(VolumeIdentity.SameVolume(
            BS + "NAS" + '\\' + "Share",
            BS + "nas" + '\\' + "share"));
    }

    [Fact]
    public void Unc_与本地路径_一律不同卷()
    {
        var local = Path.Combine(Path.GetTempPath(), "filesync-volume");
        Assert.False(VolumeIdentity.SameVolume(BS + "nas" + '\\' + "share", local));
        Assert.False(VolumeIdentity.SameVolume(local, BS + "nas" + '\\' + "share"));
    }

    [Fact]
    public void 本地_同盘不同目录_算同卷()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        Assert.True(VolumeIdentity.SameVolume(Path.Combine(root, "a"), Path.Combine(root, "b", "c")));
    }

    [Fact]
    public void 本地_不同盘_不算同卷()
    {
        // 本机一定有 C:；第二个卷用 D: 或 E:（存在与否不影响判定逻辑）。
        Assert.False(VolumeIdentity.SameVolume(@"C:\a", @"D:\b"));
    }

    [Fact]
    public void 尾部斜杠不影响判定()
    {
        Assert.True(VolumeIdentity.SameVolume(
            BS + "nas" + '\\' + "share" + '\\',
            BS + "nas" + '\\' + "share"));
    }

    [Fact]
    public void Describe_返回可直接写进错误信息的卷标识()
    {
        Assert.Equal(BS + "nas" + '\\' + "share", VolumeIdentity.Describe(BS + "nas" + '\\' + "share" + '\\' + "x"));
        Assert.Equal(Path.GetPathRoot(@"C:\a\b")!, VolumeIdentity.Describe(@"C:\a\b"));
    }

    [Fact]
    public void IsUnc_识别远端路径()
    {
        Assert.True(VolumeIdentity.IsUnc(BS + "nas" + '\\' + "share"));
        Assert.False(VolumeIdentity.IsUnc(@"C:\a"));
    }
}
