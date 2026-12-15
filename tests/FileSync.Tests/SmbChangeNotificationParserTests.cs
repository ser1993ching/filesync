using System.Text;
using FileSync.Platform.Windows.Monitoring;

namespace FileSync.Tests;

/// <summary>
/// SMB Change Notification 的缓冲解析（阶段 3 T3.3）。
///
/// 为什么单测：通知解析是「把内核字节翻译成提示」的唯一一处，
/// 翻译错了上层就会把改名当成删除、把新建当成修改 ——
/// 这类错误在真机上极难看出来（提示照样来，只是一律错），
/// 所以必须用构造出来的字节逐条钉死。
/// </summary>
public sealed class SmbChangeNotificationParserTests
{
    [Fact]
    public void 空缓冲_不产出任何通知()
    {
        Assert.Empty(SmbChangeNotificationParser.Parse([], 0));
    }

    [Fact]
    public void 单条新增_动作与文件名都对()
    {
        var buffer = Build((1, "hello.txt"));

        var entries = SmbChangeNotificationParser.Parse(buffer, buffer.Length);

        var entry = Assert.Single(entries);
        Assert.Equal(DirectoryChangeAction.Added, entry.Action);
        Assert.Equal("hello.txt", entry.Name);
    }

    [Fact]
    public void 五种动作都能被翻译()
    {
        var buffer = Build(
            (1, "a.txt"),
            (2, "b.txt"),
            (3, "c.txt"),
            (4, "d-old.txt"),
            (5, "d-new.txt"));

        var entries = SmbChangeNotificationParser.Parse(buffer, buffer.Length);

        Assert.Equal(5, entries.Count);
        Assert.Equal(DirectoryChangeAction.Added, entries[0].Action);
        Assert.Equal(DirectoryChangeAction.Removed, entries[1].Action);
        Assert.Equal(DirectoryChangeAction.Modified, entries[2].Action);
        Assert.Equal(DirectoryChangeAction.RenamedOldName, entries[3].Action);
        Assert.Equal(DirectoryChangeAction.RenamedNewName, entries[4].Action);
    }

    [Fact]
    public void 子目录前缀原样保留_不丢层级()
    {
        // 递归监视时内核给的是「相对被监视根」的路径，必须原样带过去：
        // 丢了层级，上层就无法定位到底是哪个文件变了。
        var buffer = Build((1, @"sub\dir\file.txt"));

        var entry = Assert.Single(SmbChangeNotificationParser.Parse(buffer, buffer.Length));

        Assert.Equal(@"sub\dir\file.txt", entry.Name);
    }

    [Fact]
    public void 未知动作按修改处理_不丢通知()
    {
        // 内核将来加了新动作位时，我们宁可报成「变了」也不能把通知丢掉。
        var buffer = Build((99, "x.txt"));

        var entry = Assert.Single(SmbChangeNotificationParser.Parse(buffer, buffer.Length));

        Assert.Equal(DirectoryChangeAction.Modified, entry.Action);
    }

    [Fact]
    public void 缓冲被截断_只返回能解析的部分_不抛异常()
    {
        var buffer = Build((1, "a.txt"), (1, "b.txt"));

        // 只给第一条记录的长度（12 字节头 + 名字的 UTF-16 字节数）：第二条的头部不完整。
        var firstRecordLength = 12 + Encoding.Unicode.GetByteCount("a.txt");
        var entries = SmbChangeNotificationParser.Parse(buffer, firstRecordLength);

        var entry = Assert.Single(entries);
        Assert.Equal("a.txt", entry.Name);
    }

    [Fact]
    public void 名字长度越界_停止解析_不越界读()
    {
        var buffer = Build((1, "a.txt"));

        // 把 FileNameLength 改成超出缓冲的值。
        WriteInt32(buffer, 8, 0x1000);

        Assert.Empty(SmbChangeNotificationParser.Parse(buffer, buffer.Length));
    }

    [Fact]
    public void 长度超出缓冲_直接拒绝()
    {
        var buffer = Build((1, "a.txt"));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => SmbChangeNotificationParser.Parse(buffer, buffer.Length + 1));
    }

    /// <summary>
    /// 构造 <c>FILE_NOTIFY_INFORMATION</c> 缓冲。
    /// 记录按 8 字节对齐（内核就是这么排的），<c>NextEntryOffset</c> 含对齐填充。
    /// </summary>
    private static byte[] Build(params (int Action, string Name)[] records)
    {
        var blocks = new List<byte[]>();

        foreach (var (action, name) in records)
        {
            var nameBytes = Encoding.Unicode.GetBytes(name);
            var size = 12 + nameBytes.Length;
            var padded = (size + 7) & ~7;

            var block = new byte[padded];
            WriteInt32(block, 0, 0);
            WriteInt32(block, 4, action);
            WriteInt32(block, 8, nameBytes.Length);
            nameBytes.CopyTo(block, 12);

            blocks.Add(block);
        }

        var total = 0;
        foreach (var block in blocks)
        {
            total += block.Length;
        }

        var buffer = new byte[total];
        var offset = 0;

        for (var i = 0; i < blocks.Count; i++)
        {
            // 先拷贝记录，再回填 NextEntryOffset（反过来会把刚写的偏移盖掉）。
            blocks[i].CopyTo(buffer, offset);
            WriteInt32(buffer, offset, i == blocks.Count - 1 ? 0 : blocks[i].Length);
            offset += blocks[i].Length;
        }

        return buffer;
    }

    private static void WriteInt32(byte[] buffer, int offset, int value)
    {
        buffer[offset] = (byte)(value & 0xFF);
        buffer[offset + 1] = (byte)((value >> 8) & 0xFF);
        buffer[offset + 2] = (byte)((value >> 16) & 0xFF);
        buffer[offset + 3] = (byte)((value >> 24) & 0xFF);
    }
}
