using System.Security.Cryptography;
using System.Text;
using FileSync.Abstractions.Content;

namespace FileSync.Tests;

/// <summary>
/// <see cref="ContentDigest"/> 的池化复用门禁。
///
/// 摘要计算在「扫描取指纹 → 提交前复核临时文件 → 提交后复核正式文件」里每个文件要走三遍，
/// 所以缓冲与 <see cref="IncrementalHash"/> 都改成了从池里租（T1.12 低内存验收）。
///
/// 池化引入的唯一新风险是**脏数据复用**：
/// <see cref="IncrementalHash.GetHashAndReset"/> 之后哈希器是干净的，可以安全放回池里；
/// 但异常路径（取消、IO 失败）上哈希器里可能残留半截数据，
/// 放回池里会让**下一个文件的摘要算错** —— 而摘要算错会让三方判定误判「内容不同」。
///
/// 这三条用例把「复用后仍然算对」和「失败路径不污染下一次」钉死。
/// </summary>
public class ContentDigestTests
{
    [Fact]
    public void OfStream_连续计算多个文件_摘要与独立计算一致()
    {
        // 故意用不同长度的内容：让哈希器的「已追加字节数」在两次调用之间对不上，
        // 一旦哈希器没被复位，摘要立刻就不一样。
        var payloads = new[]
        {
            Encoding.UTF8.GetBytes("a"),
            Encoding.UTF8.GetBytes("bb"),
            Encoding.UTF8.GetBytes("ccc"),
            Encoding.UTF8.GetBytes(new string('x', 4096)),
            Encoding.UTF8.GetBytes(string.Empty),
            Encoding.UTF8.GetBytes(new string('y', 200_000)),
        };

        foreach (var payload in payloads)
        {
            var expected = Convert.ToHexString(SHA256.HashData(payload));

            using var stream = new MemoryStream(payload);
            var actual = ContentDigest.OfStream(stream);

            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public async Task OfStream_取消之后_后续摘要仍然正确()
    {
        using var cts = new CancellationTokenSource();

        // 关键：要让哈希器**已经吞进了一部分数据**之后再取消，
        // 否则异常发生时哈希器还是空的，复用不出问题（用例就白写了）。
        var payload = Encoding.UTF8.GetBytes(new string('z', 300_000));
        using var stream = new CancelOnSecondReadStream(payload, cts);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await Task.Run(() => ContentDigest.OfStream(stream, cts.Token)));

        // 失败路径上的哈希器带着半截数据，绝不能回池里污染下一次摘要。
        var expected = Convert.ToHexString(SHA256.HashData(payload));
        using var again = new MemoryStream(payload);
        Assert.Equal(expected, ContentDigest.OfStream(again));
    }

    [Fact]
    public void OfFile_与OfStream_结果一致()
    {
        var path = Path.Combine(Path.GetTempPath(), $"filesync-digest-{Guid.NewGuid():N}.bin");
        var payload = Encoding.UTF8.GetBytes(new string('m', 50_000));

        try
        {
            File.WriteAllBytes(path, payload);

            var expected = Convert.ToHexString(SHA256.HashData(payload));
            Assert.Equal(expected, ContentDigest.OfFile(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Matches_大小写不敏感且拒绝空值()
    {
        Assert.True(ContentDigest.Matches("ABCD", "abcd"));
        Assert.False(ContentDigest.Matches("ABCD", "abce"));
        Assert.False(ContentDigest.Matches(null, "abcd"));
        Assert.False(ContentDigest.Matches(string.Empty, "abcd"));
    }

    /// <summary>
    /// 第二次读时触发取消：保证调用方在哈希器已经追加了第一批数据之后才失败。
    /// </summary>
    private sealed class CancelOnSecondReadStream : Stream
    {
        private readonly MemoryStream _inner;
        private readonly CancellationTokenSource _cts;
        private int _reads;

        public CancelOnSecondReadStream(byte[] payload, CancellationTokenSource cts)
        {
            _inner = new MemoryStream(payload);
            _cts = cts;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _reads++;
            var read = _inner.Read(buffer, offset, count);

            if (_reads == 2)
            {
                _cts.Cancel();
            }

            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            _reads++;
            var read = _inner.Read(buffer);

            if (_reads == 2)
            {
                _cts.Cancel();
            }

            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
