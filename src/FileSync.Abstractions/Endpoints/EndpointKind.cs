namespace FileSync.Abstractions.Endpoints;

/// <summary>端点类型。</summary>
public enum EndpointKind
{
    Unknown = 0,
    LocalNtfs,
    SmbUnc,
    LocalFileSystem,
    InMemory,
}
