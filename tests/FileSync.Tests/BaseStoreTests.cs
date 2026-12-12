using FileSync.Abstractions.Endpoints;
using FileSync.Abstractions.Paths;
using FileSync.Abstractions.Scans;
using FileSync.Engine.State;

namespace FileSync.Tests;

public sealed class BaseStoreTests
{
    [Fact]
    public async Task WriteAsync_MergesChangesAndLetsNewValuesWin()
    {
        var path = NewBasePath();
        var store = new BaseStore(path);

        try
        {
            await store.WriteAsync(Many(
                Entry("a.txt", 1, "old-a"),
                Entry("b.txt", 2, "old-b")), CancellationToken.None);

            await store.WriteAsync(Many(
                Entry("b.txt", 20, "new-b"),
                Entry("c.txt", 3, "new-c")), CancellationToken.None);

            var entries = await ReadAllAsync(store);
            Assert.Equal(new[] { "a.txt", "b.txt", "c.txt" }, entries.Select(x => x.Path.Value));
            Assert.Equal(20, Assert.Single(entries, x => x.Path.Value == "b.txt").Length);
            Assert.Equal("new-b", Assert.Single(entries, x => x.Path.Value == "b.txt").LastOperationId);
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    [Fact]
    public async Task WriteAsync_IsIdempotentWhenSameChangesAreAppliedTwice()
    {
        var path = NewBasePath();
        var store = new BaseStore(path);
        var changes = new[]
        {
            Entry("a.txt", 10, "op-a"),
            Entry("b.txt", 20, "op-b"),
        };

        try
        {
            await store.WriteAsync(Many(changes), CancellationToken.None);
            await store.WriteAsync(Many(changes), CancellationToken.None);

            var entries = await ReadAllAsync(store);
            Assert.Equal(2, entries.Count);
            Assert.Equal(new[] { "a.txt", "b.txt" }, entries.Select(x => x.Path.Value));
            Assert.Equal(new[] { "op-a", "op-b" }, entries.Select(x => x.LastOperationId));
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    [Fact]
    public async Task WriteAsync_PreservesTombstones()
    {
        var path = NewBasePath();
        var store = new BaseStore(path);
        var tombstone = Entry("deleted.txt", 0, "op-delete") with { IsTombstone = true };

        try
        {
            await store.WriteAsync(Many(tombstone), CancellationToken.None);

            var actual = Assert.Single(await ReadAllAsync(store));
            Assert.True(actual.IsTombstone);
            Assert.Equal("op-delete", actual.LastOperationId);
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    [Fact]
    public async Task WriteAsync_RejectsUnsortedChangesAndKeepsPreviousBase()
    {
        var path = NewBasePath();
        var store = new BaseStore(path);

        try
        {
            await store.WriteAsync(Many(Entry("existing.txt", 1, "old")), CancellationToken.None);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.WriteAsync(Many(
                    Entry("z.txt", 1, "z"),
                    Entry("a.txt", 1, "a")), CancellationToken.None));

            var entries = await ReadAllAsync(store);
            var existing = Assert.Single(entries);
            Assert.Equal("existing.txt", existing.Path.Value);
            Assert.Equal("old", existing.LastOperationId);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    [Fact]
    public async Task WriteAsync_MergesPathsUsingConfiguredCaseComparison()
    {
        var path = NewBasePath();
        var store = new BaseStore(path, StringComparison.OrdinalIgnoreCase);

        try
        {
            await store.WriteAsync(Many(Entry("File.txt", 1, "old")), CancellationToken.None);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.WriteAsync(Many(Entry("file.txt", 2, "new")), CancellationToken.None));

            var actual = Assert.Single(await ReadAllAsync(store));
            Assert.Equal("File.txt", actual.Path.Value);
            Assert.Equal(1, actual.Length);
            Assert.Equal("old", actual.LastOperationId);
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    [Fact]
    public async Task WriteAsync_CoalescesDuplicateChangesAndKeepsLastValue()
    {
        var path = NewBasePath();
        var store = new BaseStore(path);

        try
        {
            await store.WriteAsync(Many(
                Entry("same.txt", 1, "first"),
                Entry("same.txt", 2, "last")), CancellationToken.None);

            var actual = Assert.Single(await ReadAllAsync(store));
            Assert.Equal(2, actual.Length);
            Assert.Equal("last", actual.LastOperationId);
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    [Fact]
    public async Task WriteAsync_RejectsChangingAnExistingBasePathBetweenFileAndDirectory()
    {
        var path = NewBasePath();
        var store = new BaseStore(path);
        var directory = new ScanEntry
        {
            Path = RelativePath.Parse("same"),
            Kind = EntryKind.Directory,
            Length = 0,
            LastWriteTimeUtc = DateTimeOffset.UnixEpoch,
            Attributes = FileAttributes.Directory,
            LastOperationId = "dir",
        };

        try
        {
            await store.WriteAsync(Many(directory), CancellationToken.None);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.WriteAsync(Many(Entry("same", 1, "file")), CancellationToken.None));

            var actual = Assert.Single(await ReadAllAsync(store));
            Assert.Equal(EntryKind.Directory, actual.Kind);
            Assert.Null(actual.FullHash);
            Assert.Equal("dir", actual.LastOperationId);
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    [Fact]
    public async Task WriteAsync_PreservesDirectoryBaseWithoutFingerprint()
    {
        var path = NewBasePath();
        var store = new BaseStore(path);
        var directory = Directory("empty/nested", "op-directory");

        try
        {
            await store.WriteAsync(Many(directory), CancellationToken.None);

            var actual = Assert.Single(await ReadAllAsync(store));
            Assert.Equal(EntryKind.Directory, actual.Kind);
            Assert.Equal(0, actual.Length);
            Assert.Null(actual.FullHash);
            Assert.False(actual.HasFullHash);
            Assert.Equal("op-directory", actual.LastOperationId);
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(0, "not-a-directory-fingerprint")]
    [InlineData(0, "")]
    public async Task WriteAsync_RejectsDirectoryWithLengthOrFingerprint(long length, string? fullHash)
    {
        var path = NewBasePath();
        var store = new BaseStore(path);

        try
        {
            await store.WriteAsync(Many(Entry("stable.txt", 5, "stable")), CancellationToken.None);

            var invalidDirectory = Directory("invalid", "op-invalid") with
            {
                Length = length,
                FullHash = fullHash,
            };

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.WriteAsync(Many(invalidDirectory), CancellationToken.None));

            var actual = Assert.Single(await ReadAllAsync(store));
            Assert.Equal("stable.txt", actual.Path.Value);
            Assert.Equal("stable", actual.LastOperationId);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    [Fact]
    public async Task WriteAsync_RejectsDirectoryToFileTypeChangeWhileBaseEntryIsActive()
    {
        var path = NewBasePath();
        var store = new BaseStore(path);

        try
        {
            await store.WriteAsync(Many(Directory("same", "directory")), CancellationToken.None);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.WriteAsync(Many(Entry("same", 4, "file")), CancellationToken.None));

            var actual = Assert.Single(await ReadAllAsync(store));
            Assert.Equal(EntryKind.Directory, actual.Kind);
            Assert.Null(actual.FullHash);
            Assert.Equal("directory", actual.LastOperationId);
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    [Fact]
    public async Task WriteAsync_AllowsPathKindReuseAfterDirectoryTombstone()
    {
        var path = NewBasePath();
        var store = new BaseStore(path);
        var tombstone = Directory("reused", "directory-deleted") with { IsTombstone = true };

        try
        {
            await store.WriteAsync(Many(Directory("reused", "directory-created")), CancellationToken.None);
            await store.WriteAsync(Many(tombstone), CancellationToken.None);

            var deleted = Assert.Single(await ReadAllAsync(store));
            Assert.True(deleted.IsTombstone);
            Assert.Equal(EntryKind.Directory, deleted.Kind);
            Assert.Null(deleted.FullHash);

            await store.WriteAsync(Many(Entry("reused", 12, "file-created")), CancellationToken.None);

            var recreated = Assert.Single(await ReadAllAsync(store));
            Assert.False(recreated.IsTombstone);
            Assert.Equal(EntryKind.File, recreated.Kind);
            Assert.Equal("file-created", recreated.LastOperationId);
        }
        finally
        {
            DeleteBaseFiles(path);
        }
    }

    private static ScanEntry Entry(string path, long length, string operationId) => new()
    {
        Path = RelativePath.Parse(path),
        Kind = EntryKind.File,
        Length = length,
        LastWriteTimeUtc = DateTimeOffset.UnixEpoch,
        Attributes = FileAttributes.Normal,
        FullHash = new string('a', 64),
        LastOperationId = operationId,
    };

    private static ScanEntry Directory(string path, string operationId) => new()
    {
        Path = RelativePath.Parse(path),
        Kind = EntryKind.Directory,
        Length = 0,
        LastWriteTimeUtc = DateTimeOffset.UnixEpoch,
        Attributes = FileAttributes.Directory,
        FullHash = null,
        LastOperationId = operationId,
    };

    private static async IAsyncEnumerable<ScanEntry> Many(params ScanEntry[] entries)
    {
        foreach (var entry in entries)
        {
            yield return entry;
            await Task.CompletedTask;
        }
    }

    private static async Task<List<ScanEntry>> ReadAllAsync(BaseStore store)
    {
        var entries = new List<ScanEntry>();
        await foreach (var entry in store.ReadAsync(CancellationToken.None))
        {
            entries.Add(entry);
        }

        return entries;
    }

    private static string NewBasePath() =>
        Path.Combine(Path.GetTempPath(), $"filesync-base-{Guid.NewGuid():N}.idx");

    private static void DeleteBaseFiles(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        if (File.Exists(path + ".tmp"))
        {
            File.Delete(path + ".tmp");
        }
    }
}
