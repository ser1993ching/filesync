using System.Text;
using FileSync.Abstractions.Content;
using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;

namespace FileSync.Tests;

/// <summary>
/// 提交协议的门禁（阶段 1 里程碑 1-1）。
///
/// 协议实现在 <see cref="CommitProtocol"/>，本地端点与 NAS 端点共用同一份；
/// 这里用内存假端点把故障注入到协议内部，验证的是协议本身。
///
/// 覆盖实验八的落地决策：旧版本不得静默丢失、摘要不符不得提交、
/// 提交失败不得留下空目标、正式路径被他人占用时不得覆盖。
/// </summary>
public class CommitProtocolTests
{
    private static readonly byte[] OldContent = Encoding.UTF8.GetBytes("alpha");
    private static readonly byte[] NewContent = Encoding.UTF8.GetBytes("new-content");

    [Fact]
    public async Task Commit_Replaces_Target_And_Keeps_Old_Version_In_Recycle()
    {
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("a.txt", OldContent);

        using var temporary = await CreateTemporaryAsync(endpoint, "a.txt", "op-1", NewContent);

        var result = await endpoint.CommitAsync(Request(temporary.Path, "a.txt", ".recycle/a.txt", NewContent), CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(NewContent, endpoint.ReadFile("a.txt"));
        Assert.Equal(OldContent, endpoint.ReadFile(".recycle/a.txt"));
    }

    [Fact]
    public async Task Commit_On_First_Create_Needs_No_Recycle_Path()
    {
        var endpoint = new FakeEndpoint();

        using var temporary = await CreateTemporaryAsync(endpoint, "a.txt", "op-1", NewContent);

        var result = await endpoint.CommitAsync(Request(temporary.Path, "a.txt", null, NewContent), CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.Equal(NewContent, endpoint.ReadFile("a.txt"));
    }

    [Fact]
    public async Task Commit_Rejects_Digest_Mismatch_And_Leaves_Target_Untouched()
    {
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("a.txt", OldContent);

        using var temporary = await CreateTemporaryAsync(endpoint, "a.txt", "op-1", NewContent);

        var request = Request(temporary.Path, "a.txt", ".recycle/a.txt", NewContent) with { ExpectedFullHash = new string('0', 64) };
        var result = await endpoint.CommitAsync(request, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(EndpointErrorKind.PermanentIo, result.ErrorKind);
        Assert.Equal(OldContent, endpoint.ReadFile("a.txt"));
    }

    [Fact]
    public async Task Commit_Without_Recycle_Path_Refuses_To_Overwrite()
    {
        // 实验八结论 1：没有回收位置就不能覆盖，否则旧版本被静默丢失。
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("a.txt", OldContent);

        using var temporary = await CreateTemporaryAsync(endpoint, "a.txt", "op-1", NewContent);

        var result = await endpoint.CommitAsync(Request(temporary.Path, "a.txt", null, NewContent), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(EndpointErrorKind.UnsupportedCapability, result.ErrorKind);
        Assert.Equal(OldContent, endpoint.ReadFile("a.txt"));
    }

    [Fact]
    public async Task Commit_Restores_Old_Version_When_Commit_Fails()
    {
        // 提交阶段失败时不得留下空目标：旧版本必须回到正式路径。
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("a.txt", OldContent);
        endpoint.MoveFailure = (source, _) => TemporaryFileNaming.IsTemporaryFileName(source.Name);

        using var temporary = await CreateTemporaryAsync(endpoint, "a.txt", "op-1", NewContent);

        var result = await endpoint.CommitAsync(Request(temporary.Path, "a.txt", ".recycle/a.txt", NewContent), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.True(result.RestoredOldVersion);
        Assert.Equal(OldContent, endpoint.ReadFile("a.txt"));
        Assert.False(endpoint.FileExists(".recycle/a.txt"));
    }

    [Fact]
    public async Task Commit_Does_Not_Overwrite_A_File_That_Appeared_At_The_Target()
    {
        // 正式路径被他人占用时不得覆盖，旧版本留在回收区等待人工处理。
        var endpoint = new FakeEndpoint();
        endpoint.AddFile("a.txt", OldContent);
        endpoint.MoveFailure = (source, target) =>
        {
            if (!TemporaryFileNaming.IsTemporaryFileName(source.Name))
            {
                return false;
            }

            endpoint.AddFile(target.Value, Encoding.UTF8.GetBytes("intruder"));
            return true;
        };

        using var temporary = await CreateTemporaryAsync(endpoint, "a.txt", "op-1", NewContent);

        var result = await endpoint.CommitAsync(Request(temporary.Path, "a.txt", ".recycle/a.txt", NewContent), CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.False(result.RestoredOldVersion);
        Assert.Equal(Encoding.UTF8.GetBytes("intruder"), endpoint.ReadFile("a.txt"));
        Assert.Equal(OldContent, endpoint.ReadFile(".recycle/a.txt"));
    }

    [Fact]
    public async Task Commit_Stops_When_Target_Was_Changed_Externally()
    {
        var endpoint = new FakeEndpoint { IsFileIdStable = true };
        endpoint.AddFile("a.txt", OldContent);

        var before = await endpoint.GetMetadataAsync(RelativePath.Parse("a.txt"), CancellationToken.None);
        Assert.NotNull(before);

        // 外部程序改写了目标。
        var external = Encoding.UTF8.GetBytes("external-edit");
        endpoint.AddFile("a.txt", external);

        using var temporary = await CreateTemporaryAsync(endpoint, "a.txt", "op-1", NewContent);
        var request = Request(temporary.Path, "a.txt", ".recycle/a.txt", NewContent) with
        {
            ExpectedExistingFileId = before!.FileId,
        };

        var result = await endpoint.CommitAsync(request, CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(EndpointErrorKind.PermanentIo, result.ErrorKind);
        Assert.Equal(external, endpoint.ReadFile("a.txt"));
    }

    [Fact]
    public async Task Move_Refuses_To_Overwrite_When_Endpoint_Lacks_Atomic_Replace()
    {
        // 降级端点（SMB）不得静默覆盖别人刚写入的文件。
        var endpoint = new FakeEndpoint { SupportsAtomicReplace = false };
        endpoint.AddFile("a.txt", OldContent);
        endpoint.AddFile("b.txt", NewContent);

        var result = await endpoint.MoveAsync(
            RelativePath.Parse("b.txt"),
            RelativePath.Parse("a.txt"),
            replaceExisting: true,
            CancellationToken.None);

        Assert.False(result.Succeeded);
        Assert.Equal(EndpointErrorKind.PermanentIo, result.ErrorKind);
        Assert.Equal(OldContent, endpoint.ReadFile("a.txt"));
    }

    [Fact]
    public async Task Move_Replaces_Target_When_Endpoint_Supports_Atomic_Replace()
    {
        var endpoint = new FakeEndpoint { SupportsAtomicReplace = true };
        endpoint.AddFile("a.txt", OldContent);
        endpoint.AddFile("b.txt", NewContent);

        var result = await endpoint.MoveAsync(
            RelativePath.Parse("b.txt"),
            RelativePath.Parse("a.txt"),
            replaceExisting: true,
            CancellationToken.None);

        Assert.True(result.Succeeded, result.ErrorMessage);
        Assert.True(result.UsedAtomicReplace);
        Assert.Equal(NewContent, endpoint.ReadFile("a.txt"));
    }

    // ---------------------------------------------------------------- 辅助

    private static async Task<TemporaryFile> CreateTemporaryAsync(
        FakeEndpoint endpoint,
        string target,
        string operationId,
        byte[] content)
    {
        var temporary = await endpoint.CreateNewTemporaryAsync(RelativePath.Parse(target), operationId, CancellationToken.None);
        await temporary.Content.WriteAsync(content);
        await temporary.Content.FlushAsync();

        return temporary;
    }

    private static CommitRequest Request(
        RelativePath temporaryPath,
        string target,
        string? recyclePath,
        byte[] content) => new()
        {
            TemporaryPath = temporaryPath,
            TargetPath = RelativePath.Parse(target),
            RecyclePath = recyclePath is null ? null : RelativePath.Parse(recyclePath),
            ExpectedLength = content.Length,
            ExpectedFullHash = ContentDigest.OfStream(new MemoryStream(content)),
        };
}
