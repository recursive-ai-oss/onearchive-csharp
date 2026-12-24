using System.Buffers.Binary;
using System.Text;
using RecursiveAI.OneArchive.Cab;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Tests.Cab;

/// <summary>
/// What a file table can make a reader decode in passing is held to MaxTotalSize: files out of order or behind gaps, and
/// folders that share data blocks. The refusals follow from the table alone, so no block is decoded here to get them.
/// </summary>
public class CabExtraDecodingTests
{
    private const int Block = 32768;

    // Stored folders that all point at one chain of equal blocks. Each file is (folder, offset, size).
    private static byte[] Shared(int folders, int blocks, int blockSize, List<(int Folder, long Offset, int Size)> files, int? unpacked = null, int stagger = 0)
    {
        var cab = new MemoryStream();
        var w = new BinaryWriter(cab);
        string[] names = [.. Enumerable.Range(0, files.Count).Select(i => "f" + i + "\0")];
        int filesAt = 36 + (8 * folders);
        int dataAt = filesAt + names.Sum(n => 16 + n.Length);
        w.Write("MSCF"u8);
        w.Write(0);
        int chain = blocks + (stagger * (folders - 1));
        w.Write(dataAt + (chain * (8 + blockSize)));
        w.Write(0);
        w.Write(filesAt);
        w.Write(0);
        w.Write((byte)3);
        w.Write((byte)1);
        w.Write((ushort)folders);
        w.Write((ushort)files.Count);
        w.Write((ushort)0);
        w.Write(0);
        for (int i = 0; i < folders; i++)
        {
            w.Write(dataAt + (i * stagger * (8 + blockSize)));
            w.Write((ushort)blocks);
            w.Write((ushort)0);
        }

        for (int i = 0; i < files.Count; i++)
        {
            w.Write(files[i].Size);
            w.Write((uint)files[i].Offset);
            w.Write((ushort)files[i].Folder);
            w.Write((ushort)0x21);
            w.Write(0);
            w.Write(Encoding.ASCII.GetBytes(names[i]));
        }

        byte[] block = new byte[8 + blockSize];
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(4), (ushort)blockSize);
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(6), (ushort)(unpacked ?? blockSize));
        block.AsSpan(8).Fill((byte)'a');
        for (int i = 0; i < chain; i++)
        {
            w.Write(block);
        }

        return cab.ToArray();
    }

    // Lists the files and opens each without reading it; returns how many were listed before the first refusal.
    private static (int Listed, CompressionLimitException? Refusal) List(byte[] cab, long maxTotal = ArchiveLimits.DefaultMaxTotalSize)
    {
        var options = new CabReaderOptions { Limits = new ArchiveLimits { MaxTotalSize = maxTotal } };
        using var reader = new CabReader(new MemoryStream(cab), options);
        int listed = 0;
        while (true)
        {
            try
            {
                if (reader.GetNextEntry() is not CabEntry e)
                {
                    return (listed, null);
                }

                if (e.Continuation == CabContinuation.None)
                {
                    using Stream s = reader.OpenEntryStream();
                }

                listed++;
            }
            catch (CompressionLimitException ex)
            {
                return (listed, ex);
            }
        }
    }

    private static void Refused((int Listed, CompressionLimitException? Refusal) result, int index, long requested)
    {
        Assert.NotNull(result.Refusal);
        Assert.Equal(index, result.Listed);
        Assert.Equal(nameof(ArchiveLimits.MaxTotalSize), result.Refusal.LimitName);
        Assert.Equal(requested, result.Refusal.Requested);
    }

    // Four blocks of 32 KiB a folder, so a new pass costs at least 4,096.
    public static TheoryData<int[][], long, int> Sums => new()
    {
        // The position starts at the beginning of the first file's folder, so that file adds only its offset.
        { [[0, 3000, 1]], 3000, 0 },
        { [[0, 10000, 1]], 10000, 0 },
        { [[1, 3000, 1]], 3000, 0 },

        // At or after the position, the pass goes on: only what is passed over.
        { [[0, 3000, 100], [0, 3100, 1]], 3000, 0 },
        { [[0, 3000, 100], [0, 3500, 1]], 3400, 1 },

        // Going back, and another folder, start a new pass: the offset, or 1,024 a block if that is more. So does coming
        // back to a folder further on.
        { [[0, 3000, 100], [0, 3099, 1]], 7096, 1 },
        { [[0, 3000, 100], [0, 0, 1]], 7096, 1 },
        { [[0, 3000, 10], [1, 0, 10]], 7096, 1 },
        { [[0, 3000, 10], [1, 9000, 10]], 12000, 1 },
        { [[0, 3000, 10], [1, 0, 10], [0, 3010, 10]], 11192, 2 },
        { [[0, 3000, 10], [1, 0, 10], [0, 9000, 10]], 16096, 2 },
    };

    [Theory]
    [MemberData(nameof(Sums))]
    public void TheSumMayReachTheLimitAndNotPassIt(int[][] files, long sum, int passesAt)
    {
        // Blocks without stored bytes leave the sum of compressed data at nothing; nothing here is read.
        byte[] cab = Shared(2, 4, 0, [.. files.Select(f => (f[0], (long)f[1], f[2]))], unpacked: Block);
        (int listed, CompressionLimitException? refusal) = List(cab, sum);
        Assert.Null(refusal);
        Assert.Equal(files.Length, listed);
        // With one byte less, the refusal is at the file that brought the sum to its final value.
        Refused(List(cab, sum - 1), passesAt, sum);
    }

    [Theory]
    [InlineData(1000, 500, 32)]
    [InlineData(8000, 50, 4)]
    public void FoldersSharingBlocksWithAFileAtTheEndAreRefused(int blocks, int folders, int index)
    {
        long end = (blocks * (long)Block) - 1;
        byte[] cab = Shared(folders, blocks, 0, [.. Enumerable.Range(0, folders).Select(i => (i, end, 1))], unpacked: Block);
        Refused(List(cab), index, (index + 1) * end);
    }

    [Fact]
    public void TheGapBeforeAFileThatContinuesCounts()
    {
        // In each folder a file at the start, then one at the end: nothing goes backwards, and all of the folder is passed over.
        const long End = (1000L * Block) - 1;
        var files = new List<(int, long, int)>();
        for (int i = 0; i < 500; i++)
        {
            files.Add((i, 0, 1));
            files.Add((i, End, 1));
        }

        Refused(List(Shared(500, 1000, 0, files, unpacked: Block)), 63, (32 * (End - 1)) + (31 * 1024 * 1000));
    }

    [Fact]
    public void TinyBlocksCountAsAKilobyteEach()
    {
        byte[] cab = Shared(1, 65535, 0, [.. Enumerable.Repeat((0, 65534L, 1), 100)], unpacked: 1);
        Refused(List(cab), 16, 65534 + (16 * 1024 * 65535L));
    }

    [Fact]
    public void FoldersSharingTinyBlocksWithAFileThatSpansThemAreRefused()
    {
        byte[] cab = Shared(1000, 65535, 0, [.. Enumerable.Range(0, 1000).Select(i => (i, 0L, 65535))], unpacked: 1);
        Refused(List(cab), 17, 17 * 1024 * 65535L);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void FilesThatFollowEachOtherCostNothingAndSharedDataIsRead(int folders)
    {
        // Every folder reads the same blocks, one file after another: nothing is passed over. Shared data is read as long as
        // what it adds to both sums stays within the limit.
        var files = new List<(int, long, int)>();
        for (int f = 0; f < folders; f++)
        {
            files.Add((f, 0, 5000));
            files.Add((f, 5000, 0));
            files.Add((f, 5000, 11_384));
        }

        byte[] cab = Shared(folders, 16, 1024, files);
        using var reader = new CabReader(new MemoryStream(cab), new CabReaderOptions { Limits = new ArchiveLimits { MaxTotalSize = 4 << 20 } });
        int n = 0;
        while (reader.GetNextEntry() is { } e)
        {
            var content = new MemoryStream();
            using (Stream s = reader.OpenEntryStream())
            {
                s.CopyTo(content);
            }

            Assert.Equal(e.Size, content.Length);
            Assert.All(content.ToArray(), b => Assert.Equal((byte)'a', b));
            n++;
        }

        Assert.Equal(files.Count, n);
    }

    [Fact]
    public void EmptyAndSpanningFilesDoNotMoveThePosition()
    {
        // Nor do they decide where it starts: the file at 3000 is the first that counts, so it adds its offset alone.
        Assert.Null(List(Shared(2, 4, 0, [(1, 0, 0), (0xFFFE, 0, 10), (0, 3000, 10)], unpacked: Block), 3000).Refusal);

        // Between two files that follow each other: one that goes on into the next cabinet (folder index 0xFFFE) and empty
        // ones, in this folder and another. Had any of them moved the position, the last file would start a second pass.
        byte[] cab = Shared(2, 4, 0, [(0, 0, 4000), (0xFFFE, 5000, 10), (0, 5000, 0), (1, 0, 0), (0, 4000, 10)], unpacked: Block);
        (int listed, CompressionLimitException? refusal) = List(cab, 4020);
        Assert.Null(refusal);
        Assert.Equal(5, listed);
    }

    [Fact]
    public void ARefusalStandsForEveryLaterFileListedOrOpened()
    {
        // The second file goes back and takes the sum past the limit; the third, the empty one after it, adds nothing.
        byte[] cab = Shared(1, 4, 0, [(0, 0, 4000), (0, 3000, 10), (0, 0, 0)], unpacked: Block);
        var options = new CabReaderOptions { Limits = new ArchiveLimits { MaxTotalSize = 4095 } };
        using var reader = new CabReader(new MemoryStream(cab), options);
        CabEntry first = reader.GetNextEntry()!;
        Assert.Throws<CompressionLimitException>(() => reader.GetNextEntry());
        Assert.Throws<CompressionLimitException>(() => reader.GetNextEntry());
        Assert.Null(reader.GetNextEntry());
        reader.OpenEntryStream(first).Dispose();

        Assert.Throws<CompressionLimitException>(() => reader.OpenEntryStream(reader.Items[1]));
    }

    // One block of 60,000 stored bytes that gives one byte, and files at offset 0: each starts a pass over it.
    private static byte[] Padded(int files) => Shared(1, 1, 60_000, [.. Enumerable.Repeat((0, 0L, 1), files)], unpacked: 1);

    [Fact]
    public void CompressedDataBeyondTheCabinetsLengthCountsManyTimes()
    {
        byte[] cab = Padded(100);

        // The total at file i: 1,024 for each pass after the first, and 32 times the passes' data beyond four cabinet lengths.
        long Total(int i) => (1024L * i) + (32 * Math.Max(0, (60_000L * (i + 1)) - (4 * cab.Length)));
        (int listed, CompressionLimitException? refusal) = List(cab, Total(20));
        Assert.Equal(21, listed);
        Assert.Equal(Total(21), refusal!.Requested);
        Refused(List(cab, Total(20) - 1), 20, Total(20));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void ALargeFolderMayBeGoneBackOverAFewTimes(int outOfOrder)
    {
        // One folder storing 36 MiB, and files that each lie before the one listed ahead of them.
        byte[] cab = Shared(1, 1152, Block, [.. Enumerable.Range(0, outOfOrder + 1).Select(i => (0, 100L * (outOfOrder - i), 1))]);
        (int listed, CompressionLimitException? refusal) = List(cab);
        Assert.Null(refusal);
        Assert.Equal(outOfOrder + 1, listed);
    }

    [Fact]
    public void ManyPassesOverPaddedBlocksAreRefusedAtTheDefaultLimit()
    {
        (int listed, CompressionLimitException? refusal) = List(Padded(65535));
        Assert.NotNull(refusal);
        Assert.InRange(listed, 600, 700);
    }

    [Fact]
    public void OnePassOverEachFolderNeverCounts()
    {
        // Folders with data of their own, listed in order: the limit that the first sum needs is enough.
        var b = new CabTestBuilder();
        for (int i = 0; i < 20; i++)
        {
            var f = new CabTestBuilder.FolderSpec { Method = CabTestBuilder.Method.Mszip };
            f.Files.Add(new CabTestBuilder.FileSpec { Name = "a" + i, Data = TestData.Mixed(40_000, i) });
            f.Files.Add(new CabTestBuilder.FileSpec { Name = "b" + i, Data = TestData.Mixed(100, i) });
            b.Folders.Add(f);
        }

        (int listed, CompressionLimitException? refusal) = List(b.Build(), 20 * 40_100);
        Assert.Null(refusal);
        Assert.Equal(40, listed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32769)]
    public void AHeaderThatReadingWouldRefuseEndsTheCount(int unpacked)
    {
        byte[] cab = Shared(1, 1, 60_000, [.. Enumerable.Repeat((0, 0L, 1), 500)], unpacked: unpacked);
        var options = new CabReaderOptions { Limits = new ArchiveLimits { MaxTotalSize = 1 << 20 } };
        using var reader = new CabReader(new MemoryStream(cab), options);
        Assert.Equal(500, reader.Items.Count);
        int listed = 0;
        while (reader.GetNextEntry() is not null)
        {
            listed++;
        }

        Assert.Equal(500, listed);
        Stream content = reader.OpenEntryStream(reader.Items[0]);
        Exception error = Assert.ThrowsAny<Exception>(() => content.CopyTo(Stream.Null));
        Assert.True(error is CompressionFormatException or RecursiveAI.OneArchive.ArchiveUnsupportedException, error.ToString());
    }

    private sealed class CountingSource(byte[] data) : MemoryStream(data)
    {
        public long BytesRead { get; private set; }

        public override int Read(byte[] buffer, int offset, int count) => Count(base.Read(buffer, offset, count));

        private int Count(int n)
        {
            BytesRead += n;
            return n;
        }
    }

    // Every folder with 65,535 blocks over one chain, and folders that start one block further along the chain each.
    [Theory]
    [InlineData(65535, 65535, 0)]
    [InlineData(2000, 2000, 1)]
    [InlineData(65535, 16, 0)]
    [InlineData(65535, 16, 1)]
    public void CountingTheCompressedDataReadsABoundedNumberOfHeaders(int folders, int blocks, int stagger)
    {
        byte[] cab = Shared(folders, blocks, 1, [.. Enumerable.Range(0, folders).Select(i => (i, 0L, 1))], stagger: stagger);
        var source = new CountingSource(cab);
        using var reader = new CabReader(source);
        try
        {
            while (reader.GetNextEntry() is not null)
            {
            }
        }
        catch (CompressionLimitException)
        {
        }

        // The tables, and at most 8 bytes of header for every 1,024 of the limit and for the first folder's blocks.
        Assert.InRange(source.BytesRead, 1, cab.Length + (8 * ((ArchiveLimits.DefaultMaxTotalSize / 1024) + 65535)));
    }
}
