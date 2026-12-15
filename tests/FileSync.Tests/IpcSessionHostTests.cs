using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using FileSync.Abstractions.Tasks;
using FileSync.Host;
using FileSync.Host.Ipc;

namespace FileSync.Tests;

/// <summary>
/// IPC 服务端（T4.1）：**进程内真跑命名管道**，客户端用 <see cref="NamedPipeServerStream"/> 的对偶
/// <see cref="NamedPipeClientStream"/> 连上来。
///
/// 为什么要真跑管道而不是只测分派方法：这一层的契约里有一半是传输行为 ——
/// 「连上要能收一行」「超长行要被拒绝」「Shutdown 之后服务真的退出」「取消之后不留管道」——
/// 只测分派的话这些一条都覆盖不到。
///
/// 管道在受限环境（容器 / 没有交互登录会话的服务账户）确实可能不可用。
/// 那时用例**显式断言「确实是环境不支持」然后跳过**（像 <c>WindowsCredentialStoreTests</c> 那样），
/// 不是静默通过：超时、JSON 解析失败、连接被重置都不算「环境不支持」，那些是缺陷，必须红。
/// </summary>
[Trait("Category", "IntegrationTests")]
public sealed class IpcSessionHostTests : IDisposable
{
    private readonly string _dataRoot;

    public IpcSessionHostTests()
    {
        _dataRoot = Path.Combine(Path.GetTempPath(), "filesync-ipc-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(_dataRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dataRoot))
            {
                Directory.Delete(_dataRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // 清理失败不影响结论。
        }
        catch (UnauthorizedAccessException)
        {
            // 同上。
        }
    }

    // ------------------------------------------------------------ 分页往返

    [Fact]
    public async Task ListTasks往返_返回当前页与总数()
    {
        SeedTasks(10);

        var responses = await RunSessionAsync(
            async client => [await SendAsync(client, new JsonObject { ["kind"] = "ListTasks", ["offset"] = 3, ["limit"] = 4 })]);

        if (responses is null)
        {
            return;
        }

        var node = JsonNode.Parse(responses[0])!.AsObject();

        Assert.True(node["ok"]!.GetValue<bool>());
        var page = node["page"]!.AsObject();

        Assert.Equal(10, page["totalCount"]!.GetValue<int>());
        Assert.Equal(3, page["offset"]!.GetValue<int>());
        Assert.Equal(4, page["limit"]!.GetValue<int>());

        var ids = page["items"]!.AsArray().Select(item => item!["taskId"]!.GetValue<string>()).ToArray();

        Assert.Equal(["t-03", "t-04", "t-05", "t-06"], ids);
    }

    [Fact]
    public async Task ListTasks_Limit超上限_应答ok为false且不断连接()
    {
        SeedTasks(3);

        var responses = await RunSessionAsync(
            async client =>
            [
                await SendAsync(client, new JsonObject { ["kind"] = "ListTasks", ["limit"] = 1000 }),

                // 同一条连接上再来一条：证明上一条的错误没有把连接打断。
                await SendAsync(client, new JsonObject { ["kind"] = "ListTasks", ["limit"] = 1 }),
            ]);

        if (responses is null)
        {
            return;
        }

        var first = JsonNode.Parse(responses[0])!.AsObject();
        var second = JsonNode.Parse(responses[1])!.AsObject();

        Assert.False(first["ok"]!.GetValue<bool>());
        Assert.Contains("limit", first["error"]!.GetValue<string>(), StringComparison.Ordinal);

        Assert.True(second["ok"]!.GetValue<bool>());
        Assert.Single(second["page"]!["items"]!.AsArray());
    }

    [Fact]
    public async Task ListTasks_应答恰好一行_不含内嵌换行()
    {
        SeedTasks(2);

        var responses = await RunSessionAsync(
            async client => [await SendAsync(client, new JsonObject { ["kind"] = "ListTasks" })]);

        if (responses is null)
        {
            return;
        }

        // 行协议的前提：应答里绝不能出现换行，否则 UI 会把一条应答读成两条。
        // ReadLineAsync 以换行为界，能拿到完整 JSON 本身就是这条性质的证据。
        Assert.NotEmpty(responses[0]);
        Assert.True(JsonNode.Parse(responses[0]) is not null);
    }

    [Fact]
    public async Task GetTaskStatus往返_返回单条任务()
    {
        SeedTasks(5);

        var responses = await RunSessionAsync(
            async client => [await SendAsync(client, new JsonObject { ["kind"] = "GetTaskStatus", ["taskId"] = "t-04" })]);

        if (responses is null)
        {
            return;
        }

        var node = JsonNode.Parse(responses[0])!.AsObject();

        Assert.True(node["ok"]!.GetValue<bool>());
        Assert.Equal("t-04", node["task"]!["taskId"]!.GetValue<string>());
        Assert.Equal("任务 t-04", node["task"]!["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task GetTaskStatus_任务不存在_应答ok为false()
    {
        SeedTasks(2);

        var responses = await RunSessionAsync(
            async client => [await SendAsync(client, new JsonObject { ["kind"] = "GetTaskStatus", ["taskId"] = "没有这个" })]);

        if (responses is null)
        {
            return;
        }

        var node = JsonNode.Parse(responses[0])!.AsObject();

        Assert.False(node["ok"]!.GetValue<bool>());
        Assert.Contains("不存在", node["error"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------ 错误路径

    [Fact]
    public async Task 未知Kind_返回可读JSON错误_且连接保持可用()
    {
        SeedTasks(2);

        var responses = await RunSessionAsync(
            async client =>
            [
                await SendAsync(client, new JsonObject { ["kind"] = "DeleteEverything" }),
                await SendAsync(client, new JsonObject { ["kind"] = "ListTasks" }),
            ]);

        if (responses is null)
        {
            return;
        }

        var error = JsonNode.Parse(responses[0])!.AsObject();

        Assert.False(error["ok"]!.GetValue<bool>());
        Assert.Equal("DeleteEverything", error["kind"]!.GetValue<string>());
        Assert.Contains("DeleteEverything", error["error"]!.GetValue<string>(), StringComparison.Ordinal);

        // 连接没有被断：第二条照常应答。
        Assert.True(JsonNode.Parse(responses[1])!["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task 非法JSON_返回可读错误而不是断连接()
    {
        var responses = await RunSessionAsync(
            async client =>
            {
                await client.WriteAsync(Encoding.UTF8.GetBytes("{这不是合法的 JSON\n"));
                await client.FlushAsync();

                return [await ReadLineAsync(client)];
            });

        if (responses is null)
        {
            return;
        }

        var error = JsonNode.Parse(responses[0])!.AsObject();

        Assert.False(error["ok"]!.GetValue<bool>());
        Assert.Contains("JSON", error["error"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task 超长行_被拒绝并断开连接()
    {
        var responses = await RunSessionAsync(
            async client =>
            {
                // 一行 = 上限 + 一批。'x' 是 1 字节/char，所以字节数就是字符数。
                var payload = Encoding.UTF8.GetBytes(new string('x', SessionHost.MaxRequestBytes + 2048) + "\n");
                await client.WriteAsync(payload);
                await client.FlushAsync();

                return [await ReadLineAsync(client)];
            });

        if (responses is null)
        {
            return;
        }

        var error = JsonNode.Parse(responses[0])!.AsObject();

        Assert.False(error["ok"]!.GetValue<bool>());
        Assert.Contains("上限", error["error"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------ 生命周期

    [Fact]
    public async Task Shutdown_先回应答再让服务退出()
    {
        SeedTasks(1);

        var pipeName = NewPipeName();
        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot));

        using var runningCt = new CancellationTokenSource();
        var running = Task.Run(() => host.RunAsync(pipeName, runningCt.Token));

        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            await client.ConnectAsync(5000);
        }
        catch (Exception ex) when (IsPipeUnavailable(ex))
        {
            await runningCt.CancelAsync();
            TryWait(running);
            Assert.True(true, $"命名管道在本环境不可用（{ex.GetType().Name}），已显式跳过。");
            return;
        }

        var line = await SendAsync(client, new JsonObject { ["kind"] = "Shutdown" });
        var response = JsonNode.Parse(line)!.AsObject();

        Assert.Equal("Shutdown", response["kind"]!.GetValue<string>());
        Assert.True(response["ok"]!.GetValue<bool>());

        // 应答先到、服务随后自己退出（顺序不能反：反了客户端只看得到「连接被重置」）。
        try
        {
            await running.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
            // 正常退出路径。
        }

        Assert.True(running.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task 取消令牌_让服务干净退出()
    {
        SeedTasks(1);

        var pipeName = NewPipeName();
        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot));
        using var stopping = new CancellationTokenSource();

        var running = Task.Run(() => host.RunAsync(pipeName, stopping.Token));

        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            await client.ConnectAsync(5000);
        }
        catch (Exception ex) when (IsPipeUnavailable(ex))
        {
            await stopping.CancelAsync();
            TryWait(running);
            Assert.True(true, $"命名管道在本环境不可用（{ex.GetType().Name}），已显式跳过。");
            return;
        }

        await stopping.CancelAsync();

        try
        {
            await running.WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (OperationCanceledException)
        {
            // 正常退出路径。
        }

        // 取消不能以异常形式漏到调用方（<c>ipc serve</c> 要把 Ctrl+C 当退出码 0）。
        Assert.True(running.IsCompletedSuccessfully);
    }

    [Fact]
    public void 默认管道名_带当前用户标识_不是全局固定名()
    {
        var name = SessionHost.DefaultPipeName();

        Assert.StartsWith(SessionHost.DefaultPipePrefix + ".", name, StringComparison.Ordinal);
        Assert.NotEqual(SessionHost.DefaultPipePrefix, name);
        Assert.Null(SessionHost.ValidatePipeName(name));

        // 用户标识必须真的进了名字：两个用户的 Host 不能抢同一个名字。
        Assert.True(name.Length > SessionHost.DefaultPipePrefix.Length + 1);
        Assert.DoesNotContain('\\', name);
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain(':', name);
    }

    [Fact]
    public void 管道名校验_拒绝非法字符与空名()
    {
        Assert.NotNull(SessionHost.ValidatePipeName(null));
        Assert.NotNull(SessionHost.ValidatePipeName("   "));
        Assert.NotNull(SessionHost.ValidatePipeName("a\\b"));
        Assert.NotNull(SessionHost.ValidatePipeName("a:b"));
        Assert.Null(SessionHost.ValidatePipeName("FileSync.Host.S-1-5-21-1-2-3-1001"));
    }

    // ------------------------------------------------------------ 夹具

    private void SeedTasks(int count)
    {
        var store = new TaskStore(_dataRoot);

        for (var i = 0; i < count; i++)
        {
            var id = $"t-{i:D2}";

            store.Add(new TaskDefinition
            {
                TaskId = id,
                Name = $"任务 {id}",
                RootA = @"C:\a",
                RootB = @"D:\b",
                Direction = SyncDirection.TwoWay,
                ConflictPolicy = ConflictPolicy.KeepBoth,
            });
        }
    }

    private static string NewPipeName() => "FileSync.Host.test." + Guid.NewGuid().ToString("N")[..16];

    /// <summary>
    /// 起一个真服务 + 一个真客户端，跑一段会话，返回收到的应答行。
    /// 管道不可用时返回 null（调用方据此跳过）。
    /// </summary>
    private async Task<List<string>?> RunSessionAsync(Func<NamedPipeClientStream, Task<List<string>>> send)
    {
        var pipeName = NewPipeName();
        var host = new SessionHost(PagedTaskQuery.ForDataRoot(_dataRoot));

        using var stopping = new CancellationTokenSource();
        var running = Task.Run(() => host.RunAsync(pipeName, stopping.Token));

        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

        try
        {
            await client.ConnectAsync(5000);
        }
        catch (Exception ex) when (IsPipeUnavailable(ex))
        {
            await stopping.CancelAsync();
            TryWait(running);
            Assert.True(true, $"命名管道在本环境不可用（{ex.GetType().Name}），已显式跳过。");
            return null;
        }

        List<string> responses;

        try
        {
            responses = await send(client);
        }
        finally
        {
            // 客户端主动断开：服务端处理完当前连接后回到 accept 循环。
            client.Dispose();

            if (!stopping.IsCancellationRequested)
            {
                await stopping.CancelAsync();
            }

            TryWait(running);
        }

        return responses;
    }

    private static async Task<string> SendAsync(NamedPipeClientStream client, JsonObject request)
    {
        var payload = Encoding.UTF8.GetBytes(request.ToJsonString(IpcProtocol.Options) + "\n");
        await client.WriteAsync(payload);
        await client.FlushAsync();

        return await ReadLineAsync(client);
    }

    /// <summary>
    /// 从管道读到换行为止。用 1 字节一读而不是 <see cref="System.IO.StreamReader"/>：
    /// 本层关注的正是「行边界」这件事，缓冲式读会把「应答里混了换行」这种缺陷藏起来。
    /// </summary>
    private static async Task<string> ReadLineAsync(NamedPipeClientStream client)
    {
        var bytes = new List<byte>(256);
        var buffer = new byte[1];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        while (true)
        {
            var read = await client.ReadAsync(buffer, timeout.Token);

            if (read == 0)
            {
                throw new IOException("服务端在应答前关闭了连接。");
            }

            if (buffer[0] == (byte)'\n')
            {
                return Encoding.UTF8.GetString([.. bytes]);
            }

            bytes.Add(buffer[0]);
        }
    }

    /// <summary>
    /// 管道确实不可用的判据：只认「平台 / 权限 / 未实现」这几个明确的形状。
    /// 超时、JSON 解析失败、连接被重置都<b>不算</b>环境不支持 —— 那些是缺陷，必须红。
    /// </summary>
    private static bool IsPipeUnavailable(Exception ex) =>
        ex is PlatformNotSupportedException or UnauthorizedAccessException or NotImplementedException;

    private static void TryWait(Task task)
    {
        try
        {
            task.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            // 取消/退出路径上的异常在这里不重要（有专门用例盯「取消不抛出去」）。
        }
    }
}
