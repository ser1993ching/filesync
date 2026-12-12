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
}
