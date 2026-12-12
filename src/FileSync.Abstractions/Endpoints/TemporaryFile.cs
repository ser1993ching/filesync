using FileSync.Abstractions.Paths;

namespace FileSync.Abstractions.Endpoints;

/// <summary>
/// 端点创建的临时文件句柄。
///
/// 临时文件与目标同目录，名称遵循 TemporaryFileNaming 约定。
/// 句柄同时给出路径（提交时需要）与可写流（复制时需要），
/// 调用方不需要知道端点如何生成临时文件名。
///
/// 提交前必须先释放本句柄：改名之后句柄仍然指向正式路径上的那个文件，
/// 别的程序再以独占方式打开它就会失败。
/// </summary>
public sealed class TemporaryFile : IDisposable
{
    public TemporaryFile(RelativePath path, Stream content)
    {
        ArgumentNullException.ThrowIfNull(content);

        Path = path;
        Content = content;
    }

    /// <summary>临时文件在端点内的相对路径。</summary>
    public RelativePath Path { get; }

    /// <summary>临时文件的可写流。释放句柄会一并关闭流。</summary>
    public Stream Content { get; }

    public void Dispose() => Content.Dispose();
}
