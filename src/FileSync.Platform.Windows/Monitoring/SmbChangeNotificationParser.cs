using System.Text;

namespace FileSync.Platform.Windows.Monitoring;

/// <summary>
/// SMB Change Notification 的原始动作（对应 Win32 的 <c>FILE_ACTION_*</c>）。
/// </summary>
public enum DirectoryChangeAction
{
    /// <summary>新建（文件或目录）。</summary>
    Added = 1,

    /// <summary>删除。</summary>
    Removed = 2,

    /// <summary>内容或元数据变化。</summary>
    Modified = 3,

    /// <summary>改名的旧名（此时新名还没出现）。</summary>
    RenamedOldName = 4,

    /// <summary>改名的新名。</summary>
    RenamedNewName = 5,
}

/// <summary>一条原始变化通知。</summary>
public sealed record DirectoryChangeEntry
{
    /// <summary>动作类型。</summary>
    public required DirectoryChangeAction Action { get; init; }

    /// <summary>
    /// 相对**被监视根**的路径（Windows 习惯的反斜杠；子树监视时含子目录前缀）。
    /// </summary>
    public required string Name { get; init; }
}

/// <summary>
/// <c>ReadDirectoryChangesW</c> 返回缓冲的解析器（纯函数，便于逐条断言）。
///
/// 为什么单独拎出来：通知解析是「把内核字节翻译成提示」的唯一一处，
/// 翻译错了上层就会把改名当成删除、把新建当成修改 —— 这类错误在真机上很难看出来，
/// 所以必须在本地用构造出来的字节逐条钉死。
///
/// 缓冲布局（<c>FILE_NOTIFY_INFORMATION</c>）：
/// <code>
/// DWORD NextEntryOffset;   // 下一条记录的偏移；0 = 这是最后一条
/// DWORD Action;            // FILE_ACTION_*
/// DWORD FileNameLength;    // 文件名长度（字节，不是字符）
/// WCHAR FileName[1];       // 以 NUL 结尾的文件名
/// </code>
/// 每条记录按 8 字节对齐，所以 <c>NextEntryOffset</c> 已经含了对齐填充。
/// </summary>
public static class SmbChangeNotificationParser
{
    /// <summary>单条记录的头部长度（NextEntryOffset + Action + FileNameLength）。</summary>
    private const int HeaderLength = 12;

    /// <summary>
    /// 解析一批通知。
    /// </summary>
    /// <param name="buffer">内核返回的缓冲。</param>
    /// <param name="length">有效字节数（<= buffer.Length）。</param>
    /// <returns>解析出的通知；缓冲损坏时返回已解析出的部分（不抛异常 —— 半个提示好过崩溃）。</returns>
    public static IReadOnlyList<DirectoryChangeEntry> Parse(ReadOnlySpan<byte> buffer, int length)
    {
        if (length < 0 || length > buffer.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(length), length, "长度超出缓冲范围。");
        }

        var entries = new List<DirectoryChangeEntry>();
        var offset = 0;

        while (offset + HeaderLength <= length)
        {
            var next = ReadInt32(buffer, offset);
            var action = ReadInt32(buffer, offset + 4);
            var nameLength = ReadInt32(buffer, offset + 8);

            // 名字长度必须是正数，且必须完整落在缓冲里；否则说明缓冲已损坏，停在这里。
            if (nameLength <= 0 || offset + HeaderLength + nameLength > length)
            {
                break;
            }

            var name = Encoding.Unicode.GetString(buffer.Slice(offset + HeaderLength, nameLength));

            entries.Add(new DirectoryChangeEntry
            {
                Action = MapAction(action),
                Name = name,
            });

            if (next == 0)
            {
                break;
            }

            if (next < HeaderLength || offset + next > length)
            {
                break;
            }

            offset += next;
        }

        return entries;
    }

    private static DirectoryChangeAction MapAction(int action) => action switch
    {
        1 => DirectoryChangeAction.Added,
        2 => DirectoryChangeAction.Removed,
        3 => DirectoryChangeAction.Modified,
        4 => DirectoryChangeAction.RenamedOldName,
        5 => DirectoryChangeAction.RenamedNewName,
        _ => DirectoryChangeAction.Modified,
    };

    private static int ReadInt32(ReadOnlySpan<byte> buffer, int offset) =>
        buffer[offset]
        | (buffer[offset + 1] << 8)
        | (buffer[offset + 2] << 16)
        | (buffer[offset + 3] << 24);
}
