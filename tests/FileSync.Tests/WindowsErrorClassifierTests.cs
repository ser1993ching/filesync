using FileSync.Abstractions.Endpoints;
using FileSync.Platform.Windows.Endpoints;

namespace FileSync.Tests;

/// <summary>
/// 阶段 0 实验五的回归门禁：把实测到的 Win32 错误码 → 端点错误分类固定成断言。
///
/// 最重要的一条：UNC 上的 ERROR_BAD_NETPATH(53) 是"服务端不可达"，不是"路径不存在"。
/// 判错会让远端被当成空目录，从而触发批量删除。
/// </summary>
public class WindowsErrorClassifierTests
{
    [Theory]
    [InlineData(2, EndpointErrorKind.NotFound)]
    [InlineData(3, EndpointErrorKind.NotFound)]
    [InlineData(5, EndpointErrorKind.AccessDenied)]
    [InlineData(1326, EndpointErrorKind.AccessDenied)]
    [InlineData(32, EndpointErrorKind.SharingViolation)]
    [InlineData(33, EndpointErrorKind.Locked)]
    [InlineData(53, EndpointErrorKind.EndpointUnavailable)]
    [InlineData(59, EndpointErrorKind.EndpointUnavailable)]
    [InlineData(64, EndpointErrorKind.EndpointUnavailable)]
    [InlineData(67, EndpointErrorKind.EndpointUnavailable)]
    [InlineData(121, EndpointErrorKind.Timeout)]
    [InlineData(10054, EndpointErrorKind.EndpointUnavailable)]
    [InlineData(10060, EndpointErrorKind.Timeout)]
    [InlineData(123, EndpointErrorKind.InvalidName)]
    [InlineData(206, EndpointErrorKind.PathTooLong)]
    [InlineData(112, EndpointErrorKind.OutOfSpace)]
    public void Classify_Maps_Observed_Win32_Errors(int win32Error, EndpointErrorKind expected)
    {
        Assert.Equal(expected, WindowsErrorClassifier.Classify(win32Error));
    }

    [Fact]
    public void BadNetPath_Is_Never_Reported_As_NotFound()
    {
        // 断线与"服务端恢复窗口内"都会报 53。若判成 NotFound，远端会被当成空目录。
        Assert.NotEqual(EndpointErrorKind.NotFound, WindowsErrorClassifier.Classify(53));
        Assert.True(WindowsErrorClassifier.IsAvailabilityLoss(53));
    }

    [Fact]
    public void LogonFailure_Is_Not_Retryable()
    {
        var kind = WindowsErrorClassifier.Classify(1326);

        Assert.Equal(EndpointErrorKind.AccessDenied, kind);
        Assert.False(new EndpointException(kind, "x").IsRetryable);
    }

    [Fact]
    public void AccessDenied_Is_Not_Retryable()
    {
        var kind = WindowsErrorClassifier.Classify(5);

        Assert.Equal(EndpointErrorKind.AccessDenied, kind);
        Assert.False(new EndpointException(kind, "x").IsRetryable);
    }

    [Fact]
    public void Unavailable_Errors_Are_Retryable_And_Pause_Averaging()
    {
        var kind = WindowsErrorClassifier.Classify(53);
        var exception = new EndpointException(kind, "x");

        Assert.True(exception.IsRetryable);
        Assert.True(exception.IsAvailabilityLoss);
    }

    [Fact]
    public void SharingViolation_Is_Retryable_But_Not_AvailabilityLoss()
    {
        var kind = WindowsErrorClassifier.Classify(32);
        var exception = new EndpointException(kind, "x");

        Assert.True(exception.IsRetryable);
        Assert.False(exception.IsAvailabilityLoss);
    }

    [Fact]
    public void Unknown_Errors_Are_Not_Retryable()
    {
        Assert.Equal(EndpointErrorKind.Unknown, WindowsErrorClassifier.Classify(9999));
        Assert.False(new EndpointException(EndpointErrorKind.Unknown, "x").IsRetryable);
    }

    [Fact]
    public void Classify_Exception_Uses_Low_Word_Of_Hresult()
    {
        var exception = new IOException("x", unchecked((int)0x80070035));

        Assert.Equal(EndpointErrorKind.EndpointUnavailable, WindowsErrorClassifier.Classify(exception));
        Assert.Equal(53, WindowsErrorClassifier.TryGetWin32Error(exception));
    }
}
