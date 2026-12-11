using FileSync.Abstractions.Paths;

namespace FileSync.Tests;

public class RelativePathTests
{
    [Fact]
    public void Root_Is_Empty_And_Has_No_Segments()
    {
        Assert.True(RelativePath.Root.IsRoot);
        Assert.Equal(string.Empty, RelativePath.Root.Value);
        Assert.Equal(0, RelativePath.Root.SegmentCount);
    }

    [Fact]
    public void Backslash_Is_Normalized_To_Separator()
    {
        var path = RelativePath.Parse("dir\\sub\\file.txt");

        Assert.Equal("dir/sub/file.txt", path.Value);
        Assert.Equal(["dir", "sub", "file.txt"], path.Segments);
    }

    [Fact]
    public void Name_And_Parent_Are_Derived_Correctly()
    {
        var path = RelativePath.Parse("dir/sub/file.txt");

        Assert.Equal("file.txt", path.Name);
        Assert.Equal(RelativePath.Parse("dir/sub"), path.Parent);
        Assert.Equal(RelativePath.Parse("dir"), path.Parent.Parent);
        Assert.Equal(RelativePath.Root, path.Parent.Parent.Parent);
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("dir/../../escape")]
    [InlineData("dir/./file")]
    [InlineData("..")]
    public void Path_Traversal_Is_Rejected(string raw)
    {
        Assert.False(RelativePath.TryCreate(raw, out _));
        Assert.Equal(PathValidationError.PathTraversal, PathValidator.ValidateRelative(raw).Error);
    }

    [Theory]
    [InlineData("/absolute")]
    [InlineData("\\\\server\\share")]
    public void Rooted_Paths_Are_Rejected(string raw)
    {
        Assert.False(RelativePath.TryCreate(raw, out _));
    }

    [Theory]
    [InlineData("C:\\data")]
    [InlineData("c:/data")]
    public void Drive_Qualified_Paths_Are_Rejected(string raw)
    {
        Assert.False(RelativePath.TryCreate(raw, out _));
        Assert.Equal(PathValidationError.DriveQualified, PathValidator.ValidateRelative(raw).Error);
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("con.txt")]
    [InlineData("LPT1")]
    public void Reserved_Device_Names_Are_Rejected(string raw)
    {
        Assert.False(RelativePath.TryCreate(raw, out _));
        Assert.Equal(PathValidationError.ReservedName, PathValidator.ValidateRelative(raw).Error);
    }

    [Theory]
    [InlineData("trailing.")]
    [InlineData("trailing ")]
    public void Trailing_Dot_Or_Space_Is_Rejected(string raw)
    {
        Assert.False(RelativePath.TryCreate(raw, out _));
        Assert.Equal(PathValidationError.TrailingDotOrSpace, PathValidator.ValidateRelative(raw).Error);
    }

    [Theory]
    [InlineData("bad:name")]
    [InlineData("bad<name")]
    [InlineData("bad|name")]
    public void Invalid_Characters_Are_Rejected(string raw)
    {
        Assert.False(RelativePath.TryCreate(raw, out _));
        Assert.Equal(PathValidationError.InvalidCharacter, PathValidator.ValidateRelative(raw).Error);
    }

    [Theory]
    [InlineData("bad*name")]
    [InlineData("bad?name")]
    public void Wildcards_Are_Rejected(string raw)
    {
        Assert.False(RelativePath.TryCreate(raw, out _));
        Assert.Equal(PathValidationError.InvalidWildcard, PathValidator.ValidateRelative(raw).Error);
    }

    [Fact]
    public void Empty_Path_Is_Rejected()
    {
        Assert.False(RelativePath.TryCreate(string.Empty, out _));
        Assert.Equal(PathValidationError.Empty, PathValidator.ValidateRelative(string.Empty).Error);
    }

    [Fact]
    public void Alternate_Data_Stream_Is_Rejected()
    {
        Assert.False(RelativePath.TryCreate("file.txt:stream", out _));
    }

    [Fact]
    public void Combine_Rejects_Illegal_Segment()
    {
        Assert.Throws<ArgumentException>(() => RelativePath.Root.Combine(".."));
    }

    [Fact]
    public void IsUnder_Compares_By_Segment_Boundary()
    {
        var ancestor = RelativePath.Parse("dir");

        Assert.True(RelativePath.Parse("dir/sub/file").IsUnder(ancestor));
        Assert.False(RelativePath.Parse("directory/file").IsUnder(ancestor));
        Assert.True(RelativePath.Root.IsUnder(ancestor) == false);
    }
}
