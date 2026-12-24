using FileSync.Abstractions.Paths;

namespace FileSync.Tests;

/// <summary>
/// 临时文件命名约定的门禁。
///
/// 临时文件会出现在目录枚举结果里，扫描器靠这个约定把它们与用户文件区分开；
/// 约定一旦松动，扫描器就会把半截临时文件当成用户文件参与同步。
/// </summary>
public class TemporaryFileNamingTests
{
    [Fact]
    public void Create_And_Parse_Round_Trips()
    {
        var name = TemporaryFileNaming.Create("report.docx", "op-42");

        Assert.True(TemporaryFileNaming.TryParse(name, out var targetName, out var operationId));
        Assert.Equal("report.docx", targetName);
        Assert.Equal("op-42", operationId);
        Assert.True(TemporaryFileNaming.IsTemporaryFileName(name));
    }

    [Fact]
    public void Create_Puts_Temporary_File_In_Target_Directory()
    {
        var path = TemporaryFileNaming.CreatePath(RelativePath.Parse("dir/report.docx"), "op-42");

        Assert.Equal("dir", path.Parent.Value);
        Assert.True(TemporaryFileNaming.IsTemporaryFileName(path.Name));
    }

    [Fact]
    public void Create_Truncates_Overlong_Target_Name_To_Fit_Segment_Limit()
    {
        var longName = new string('x', 250);

        var name = TemporaryFileNaming.Create(longName, "op-42");

        Assert.True(name.Length <= PathValidator.MaxSegmentLength);
        Assert.True(TemporaryFileNaming.TryParse(name, out var targetName, out _));
        Assert.StartsWith(longName[..100], targetName, StringComparison.Ordinal);
    }

    [Fact]
    public void User_File_That_Merely_Contains_The_Marker_Is_Not_A_Temporary_File()
    {
        // 用户文件不能被误判成临时文件，否则扫描会把它跳过。
        Assert.False(TemporaryFileNaming.IsTemporaryFileName("report.filesync-tmp.pdf"));
        Assert.False(TemporaryFileNaming.IsTemporaryFileName(".filesync-tmp.pdf"));
        Assert.False(TemporaryFileNaming.IsTemporaryFileName("report.docx"));
        Assert.False(TemporaryFileNaming.IsTemporaryFileName(".a.txt.filesync-tmp."));
    }

    [Fact]
    public void Target_Name_That_Contains_The_Marker_Still_Round_Trips()
    {
        var name = TemporaryFileNaming.Create("a.filesync-tmp.b", "op-42");

        Assert.True(TemporaryFileNaming.TryParse(name, out var targetName, out var operationId));
        Assert.Equal("a.filesync-tmp.b", targetName);
        Assert.Equal("op-42", operationId);
    }

    [Fact]
    public void Create_Rejects_Illegal_Operation_Id()
    {
        Assert.Throws<ArgumentException>(() => TemporaryFileNaming.Create("a.txt", "bad/id"));
        Assert.Throws<ArgumentException>(() => TemporaryFileNaming.Create("a.txt", string.Empty));
    }

    [Fact]
    public void Create_Rejects_Operation_Id_That_Is_Too_Long_For_The_Quarantine_Layout()
    {
        // 操作标识会作为**目录名**落进隔离区（<日期桶>/<操作标识>/<原名>），
        // 上限必须与隔离区路径一致，否则会出现「临时文件能建、隔离区路径建不出」的不一致。
        var tooLong = new string('a', TemporaryFileNaming.MaxOperationIdLength + 1);

        Assert.Throws<ArgumentException>(() => TemporaryFileNaming.Create("a.txt", tooLong));
    }

    [Fact]
    public void Create_Rejects_Operation_Id_With_Characters_Outside_The_Allowed_Set()
    {
        // '.' 是隔离记录 sidecar 的后缀字符，绝不能出现在操作标识里。
        Assert.Throws<ArgumentException>(() => TemporaryFileNaming.Create("a.txt", "op-1.quarantine-meta.json"));
    }

    [Fact]
    public void Quarantine_Record_Sidecar_Is_Not_A_Temporary_File()
    {
        // 隔离记录 sidecar 的文件名 = 临时文件名 + ".quarantine-meta.json"，
        // 它落在保留目录里。如果把它当成临时文件，解析出来的「操作标识」会带上
        // sidecar 后缀（非法），拿它去建隔离区路径就会抛异常把整轮同步带崩
        // （2026-12-23 实测缺陷）。
        var sidecar = ".leaf.bin.filesync-tmp.op-c74fc40ea9fc4762a9e6c84717fc7634-00010135.quarantine-meta.json";

        Assert.False(TemporaryFileNaming.IsTemporaryFileName(sidecar));
        Assert.False(TemporaryFileNaming.TryParse(sidecar, out _, out _));
    }

    [Fact]
    public void TryParse_Rejects_Operation_Id_That_Is_Not_A_Legal_Identifier()
    {
        // 后缀不是合法操作标识 → 不是本工具建的临时文件（完全不动）。
        Assert.False(TemporaryFileNaming.TryParse(".a.txt.filesync-tmp.not a legal id", out _, out _));
        Assert.False(TemporaryFileNaming.TryParse(".a.txt.filesync-tmp." + new string('a', 100), out _, out _));
    }
}
