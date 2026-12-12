using System.Buffers.Binary;
using FileSync.Abstractions.Paths;
using FileSync.Core.Model;
using FileSync.Engine.Model;
using FileSync.Engine.Plan;

namespace FileSync.Tests;

public sealed class PlanStoreTests
{
    [Fact]
    public async Task WriterAndReader_RoundTripHeaderAndItems()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();
        var item = CreateCopyItem(epoch);

        try
        {
            using (var writer = new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-roundtrip",
                TaskId = "task-1",
                ScanEpochId = epoch,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }, batchSize: 1))
            {
                await writer.WriteAsync(item, CancellationToken.None);
                var summary = await writer.CompleteAsync(CancellationToken.None);

                Assert.True(summary.Verified);
                Assert.Equal(1, summary.ItemCount);
                Assert.Equal(path, summary.Path);
            }

            using var reader = PlanReader.Open(path);
            var actual = new List<SyncPlanItem>();
            await foreach (var entry in reader.ReadItemsAsync(CancellationToken.None))
            {
                actual.Add(entry);
            }

            Assert.True(reader.IsVerified);
            Assert.Equal("plan-roundtrip", reader.Header.PlanId);
            Assert.Equal("task-1", reader.Header.TaskId);
            var roundTripped = Assert.Single(actual);
            Assert.Equal(item.OperationId, roundTripped.OperationId);
            Assert.Equal(item.RelativePath, roundTripped.RelativePath);
            Assert.Equal(item.ExpectedSourceFingerprint, roundTripped.ExpectedSourceFingerprint);
            Assert.Equal(item.ExpectedLength, roundTripped.ExpectedLength);
            Assert.False(roundTripped.TargetExpectedToExist);
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task Reader_RejectsRecordCorruptionUsingFooterChecksum()
    {
        var path = NewPlanPath();

        try
        {
            using (var writer = new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-corrupt",
                TaskId = "task-1",
                ScanEpochId = Guid.NewGuid(),
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }))
            {
                await writer.WriteAsync(CreateCopyItem(Guid.NewGuid()), CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
            }

            var bytes = await File.ReadAllBytesAsync(path);
            var recordByte = bytes.Length - (sizeof(int) + sizeof(uint) + 8) - 1;
            Assert.True(recordByte > 0);
            bytes[recordByte] ^= 0x01;
            await File.WriteAllBytesAsync(path, bytes);

            await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(path));
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task Reader_RejectsFooterItemCountMismatch()
    {
        var path = NewPlanPath();

        try
        {
            using (var writer = new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-count",
                TaskId = "task-1",
                ScanEpochId = Guid.NewGuid(),
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }))
            {
                await writer.WriteAsync(CreateCopyItem(Guid.NewGuid()), CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
            }

            var bytes = await File.ReadAllBytesAsync(path);
            var footerOffset = bytes.Length - (sizeof(int) + sizeof(uint) + 8);
            BitConverter.GetBytes(2).CopyTo(bytes, footerOffset);
            await File.WriteAllBytesAsync(path, bytes);

            await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(path));
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task Reader_RejectsTruncatedFooter()
    {
        var path = NewPlanPath();

        try
        {
            using (var writer = new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-truncated",
                TaskId = "task-1",
                ScanEpochId = Guid.NewGuid(),
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }))
            {
                await writer.WriteAsync(CreateCopyItem(Guid.NewGuid()), CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
            }

            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                stream.SetLength(stream.Length - 3);
            }

            await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(path));
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task WriterAndReader_RoundTripUnicodeRelativePath()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();
        var item = CreateCopyItem(epoch) with { RelativePath = RelativePath.Parse("资料/年度报告.txt") };

        try
        {
            using (var writer = new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-unicode",
                TaskId = "task-1",
                ScanEpochId = epoch,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }))
            {
                await writer.WriteAsync(item, CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
            }

            var actual = await ReadAllAsync(path);
            Assert.Equal("资料/年度报告.txt", Assert.Single(actual).RelativePath.Value);
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task Reader_RejectsUnsupportedOlderAndFuturePlanVersions()
    {
        var path = NewPlanPath();

        try
        {
            using (var writer = new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-version",
                TaskId = "task-1",
                ScanEpochId = Guid.NewGuid(),
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }))
            {
                await writer.CompleteAsync(CancellationToken.None);
            }

            var bytes = await File.ReadAllBytesAsync(path);
            var versionOffset = PlanFormat.FileMagic.Length;

            BitConverter.GetBytes(PlanFormat.CurrentVersion - 1).CopyTo(bytes, versionOffset);
            await File.WriteAllBytesAsync(path, bytes);
            Assert.Throws<InvalidDataException>(() => PlanReader.Open(path));

            BitConverter.GetBytes(PlanFormat.CurrentVersion + 1).CopyTo(bytes, versionOffset);
            await File.WriteAllBytesAsync(path, bytes);
            Assert.Throws<NotSupportedException>(() => PlanReader.Open(path));
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public void Decode_RejectsUnknownActionValue()
    {
        var item = CreateCopyItem(Guid.NewGuid()) with { Action = (SyncAction)byte.MaxValue };
        var buffer = new byte[PlanFormat.MaxEncodedSize(item)];
        var length = PlanFormat.Encode(item, buffer);

        Assert.Throws<InvalidDataException>(() => PlanFormat.Decode(buffer.AsSpan(0, length), out _));
    }

    [Fact]
    public void Decode_RejectsUnknownDirectionValue()
    {
        var item = CreateCopyItem(Guid.NewGuid()) with { Direction = (PlanDirection)byte.MaxValue };
        var buffer = new byte[PlanFormat.MaxEncodedSize(item)];
        var length = PlanFormat.Encode(item, buffer);

        Assert.Throws<InvalidDataException>(() => PlanFormat.Decode(buffer.AsSpan(0, length), out _));
    }

    [Fact]
    public void Decode_RejectsUnknownRetryClassValue()
    {
        var item = CreateCopyItem(Guid.NewGuid()) with { RetryClass = (RetryClass)byte.MaxValue };
        var buffer = new byte[PlanFormat.MaxEncodedSize(item)];
        var length = PlanFormat.Encode(item, buffer);

        Assert.Throws<InvalidDataException>(() => PlanFormat.Decode(buffer.AsSpan(0, length), out _));
    }

    [Fact]
    public void Decode_RejectsNonBooleanTargetExistsFlag()
    {
        var item = CreateCopyItem(Guid.NewGuid());
        var buffer = new byte[PlanFormat.MaxEncodedSize(item)];
        var length = PlanFormat.Encode(item, buffer);

        var position = sizeof(int);
        position = SkipEncodedString(buffer, position); // OperationId
        position = SkipEncodedString(buffer, position); // TaskId
        position += 16 + sizeof(byte) + sizeof(byte); // ScanEpochId, Action, Direction
        position = SkipEncodedString(buffer, position); // RelativePath
        position = SkipEncodedString(buffer, position); // Source fingerprint
        position += sizeof(long);
        position = SkipEncodedString(buffer, position); // Source file id
        position += sizeof(long);
        position = SkipEncodedString(buffer, position); // Target fingerprint
        position += sizeof(long);
        position = SkipEncodedString(buffer, position); // Target file id

        Assert.True(position < length);
        buffer[position] = 2;

        Assert.Throws<InvalidDataException>(() => PlanFormat.Decode(buffer.AsSpan(0, length), out _));
    }

    [Fact]
    public void Decode_RejectsMissingOperationId()
    {
        var item = CreateCopyItem(Guid.NewGuid()) with { OperationId = string.Empty };
        var buffer = new byte[PlanFormat.MaxEncodedSize(item)];
        var length = PlanFormat.Encode(item, buffer);

        Assert.Throws<InvalidDataException>(() => PlanFormat.Decode(buffer.AsSpan(0, length), out _));
    }

    [Fact]
    public void Decode_RejectsMissingTaskId()
    {
        var item = CreateCopyItem(Guid.NewGuid()) with { TaskId = string.Empty };
        var buffer = new byte[PlanFormat.MaxEncodedSize(item)];
        var length = PlanFormat.Encode(item, buffer);

        Assert.Throws<InvalidDataException>(() => PlanFormat.Decode(buffer.AsSpan(0, length), out _));
    }

    [Fact]
    public void Decode_RejectsTruncatedRecordPayloadAsInvalidData()
    {
        var buffer = new byte[sizeof(int) + 1];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, 1);

        Assert.Throws<InvalidDataException>(() => PlanFormat.Decode(buffer, out _));
    }

    [Fact]
    public void Decode_RejectsTrailingBytesInsideRecordPayload()
    {
        var item = CreateCopyItem(Guid.NewGuid());
        var encoded = new byte[PlanFormat.MaxEncodedSize(item)];
        var length = PlanFormat.Encode(item, encoded);
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(encoded);
        var extended = new byte[length + 1];

        encoded.AsSpan(0, length).CopyTo(extended);
        extended[length] = 0xA5;
        BinaryPrimitives.WriteInt32LittleEndian(extended, payloadLength + 1);

        Assert.Throws<InvalidDataException>(() => PlanFormat.Decode(extended, out _));
    }

    [Fact]
    public async Task WriterAndReader_RoundTripDirectoryActionsWithoutFingerprints()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();
        var createDirectory = new SyncPlanItem
        {
            OperationId = "op-create-dir-0001",
            TaskId = "task-1",
            ScanEpochId = epoch,
            Action = SyncAction.CreateDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty"),
        };
        var adoptDirectory = createDirectory with
        {
            OperationId = "op-adopt-dir-0002",
            Action = SyncAction.AdoptBase,
            Direction = PlanDirection.None,
            RelativePath = RelativePath.Parse("shared"),
        };

        try
        {
            using (var writer = new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-directory-roundtrip",
                TaskId = "task-1",
                ScanEpochId = epoch,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }))
            {
                await writer.WriteAsync(createDirectory, CancellationToken.None);
                await writer.WriteAsync(adoptDirectory, CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
            }

            using var reader = PlanReader.Open(path);
            var items = new List<SyncPlanItem>();
            await foreach (var item in reader.ReadItemsAsync(CancellationToken.None))
            {
                items.Add(item);
            }

            Assert.Equal(2, items.Count);
            Assert.Equal(SyncAction.CreateDirectory, items[0].Action);
            Assert.Equal(PlanDirection.ToB, items[0].Direction);
            Assert.Equal("empty", items[0].RelativePath.Value);
            Assert.Null(items[0].ExpectedSourceFingerprint);
            Assert.Equal(SyncAction.AdoptBase, items[1].Action);
            Assert.Equal(PlanDirection.None, items[1].Direction);
            Assert.Equal("shared", items[1].RelativePath.Value);
            Assert.Null(items[1].ExpectedSourceFingerprint);
            Assert.True(reader.IsVerified);
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task WriterAndReader_RoundTripDirectoryDeleteAndBaseRemovalActions()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();
        var deleteDirectory = new SyncPlanItem
        {
            OperationId = "op-delete-dir-0001",
            TaskId = "task-1",
            ScanEpochId = epoch,
            Action = SyncAction.DeleteDirectory,
            Direction = PlanDirection.ToB,
            RelativePath = RelativePath.Parse("empty/nested"),
            TargetExpectedToExist = true,
            ExpectedLength = 0,
        };
        var removeDirectoryBase = deleteDirectory with
        {
            OperationId = "op-remove-dir-base-0002",
            Action = SyncAction.RemoveDirectoryBase,
            Direction = PlanDirection.None,
            RelativePath = RelativePath.Parse("gone"),
            TargetExpectedToExist = false,
        };

        try
        {
            using (var writer = new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-directory-actions",
                TaskId = "task-1",
                ScanEpochId = epoch,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }))
            {
                await writer.WriteAsync(deleteDirectory, CancellationToken.None);
                await writer.WriteAsync(removeDirectoryBase, CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
            }

            using var reader = PlanReader.Open(path);
            var items = new List<SyncPlanItem>();
            await foreach (var item in reader.ReadItemsAsync(CancellationToken.None))
            {
                items.Add(item);
            }

            Assert.Equal(2, items.Count);
            Assert.Equal(SyncAction.DeleteDirectory, items[0].Action);
            Assert.Equal(PlanDirection.ToB, items[0].Direction);
            Assert.Equal("empty/nested", items[0].RelativePath.Value);
            Assert.True(items[0].TargetExpectedToExist);
            Assert.Null(items[0].ExpectedTargetFingerprint);
            Assert.Equal(SyncAction.RemoveDirectoryBase, items[1].Action);
            Assert.Equal(PlanDirection.None, items[1].Direction);
            Assert.Equal("gone", items[1].RelativePath.Value);
            Assert.False(items[1].TargetExpectedToExist);
            Assert.True(reader.IsVerified);
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public void Decode_RejectsRecordLengthAboveConfiguredMaximum()
    {
        var invalidLength = BitConverter.GetBytes(PlanFormat.MaxRecordLength + 1);

        Assert.Throws<InvalidDataException>(() => PlanFormat.Decode(invalidLength, out _));
    }

    [Fact]
    public void DisposingIncompleteWriter_RemovesTemporaryPlan()
    {
        var path = NewPlanPath();

        try
        {
            using (new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-incomplete",
                TaskId = "task-1",
                ScanEpochId = Guid.NewGuid(),
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }))
            {
            }

            Assert.False(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }


    [Fact]
    public async Task Reader_RejectsTruncatedRecordBodyEvenWhenFooterBytesRemain()
    {
        var path = NewPlanPath();

        try
        {
            using (var writer = new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-truncated-record",
                TaskId = "task-1",
                ScanEpochId = Guid.NewGuid(),
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }))
            {
                await writer.WriteAsync(CreateCopyItem(Guid.NewGuid()), CancellationToken.None);
                await writer.CompleteAsync(CancellationToken.None);
            }

            var bytes = await File.ReadAllBytesAsync(path);
            var footerLength = sizeof(int) + sizeof(uint) + 8;
            var footerOffset = bytes.Length - footerLength;
            Assert.True(footerOffset > 1);

            // Remove the final byte of the record body but retain the intact footer.
            var truncated = new byte[bytes.Length - 1];
            Array.Copy(bytes, 0, truncated, 0, footerOffset - 1);
            Array.Copy(bytes, footerOffset, truncated, footerOffset - 1, footerLength);
            await File.WriteAllBytesAsync(path, truncated);

            await Assert.ThrowsAsync<InvalidDataException>(() => ReadAllAsync(path));
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    [Fact]
    public async Task ReaderYieldsItemsIncrementallyAcrossWriterBatchBoundaries()
    {
        var path = NewPlanPath();
        var epoch = Guid.NewGuid();
        const int itemCount = 5;

        try
        {
            using (var writer = new PlanWriter(path, new PlanHeader
            {
                PlanId = "plan-streaming",
                TaskId = "task-1",
                ScanEpochId = epoch,
                CreatedAtUtc = DateTimeOffset.UtcNow,
            }, batchSize: 2))
            {
                for (var index = 0; index < itemCount; index++)
                {
                    var item = CreateCopyItem(epoch) with
                    {
                        OperationId = $"op-stream-{index:D4}",
                        RelativePath = RelativePath.Parse($"docs/{index:D4}.txt"),
                    };
                    await writer.WriteAsync(item, CancellationToken.None);
                }

                var summary = await writer.CompleteAsync(CancellationToken.None);
                Assert.Equal(itemCount, summary.ItemCount);
                Assert.True(summary.Verified);
            }

            using var reader = PlanReader.Open(path);
            Assert.False(reader.IsVerified);

            await using var enumerator = reader.ReadItemsAsync(CancellationToken.None).GetAsyncEnumerator();
            for (var index = 0; index < itemCount; index++)
            {
                Assert.True(await enumerator.MoveNextAsync());
                Assert.Equal($"docs/{index:D4}.txt", enumerator.Current.RelativePath.Value);
                Assert.False(reader.IsVerified);
            }

            Assert.False(await enumerator.MoveNextAsync());
            Assert.True(reader.IsVerified);
            Assert.Equal(itemCount, reader.ItemCount);
        }
        finally
        {
            DeleteIfExists(path);
            DeleteIfExists(path + ".tmp");
        }
    }

    private static async Task<List<SyncPlanItem>> ReadAllAsync(string path)
    {
        using var reader = PlanReader.Open(path);
        var items = new List<SyncPlanItem>();
        await foreach (var item in reader.ReadItemsAsync(CancellationToken.None))
        {
            items.Add(item);
        }

        return items;
    }

    private static SyncPlanItem CreateCopyItem(Guid epoch) => new()
    {
        OperationId = "op-test-00000001",
        TaskId = "task-1",
        ScanEpochId = epoch,
        Action = SyncAction.Copy,
        Direction = PlanDirection.ToB,
        RelativePath = RelativePath.Parse("docs/readme.txt"),
        ExpectedSourceFingerprint = new ContentFingerprint
        {
            Kind = FingerprintKind.Full,
            Value = new string('a', 64),
            Length = 5,
        },
        ExpectedLength = 5,
        TargetExpectedToExist = false,
    };

    private static int SkipEncodedString(byte[] buffer, int position)
    {
        var length = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(position, sizeof(int)));
        return position + sizeof(int) + length;
    }

    private static string NewPlanPath() =>
        Path.Combine(Path.GetTempPath(), $"filesync-plan-{Guid.NewGuid():N}.bin");

    private static void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
