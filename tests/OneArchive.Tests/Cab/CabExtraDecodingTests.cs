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
    private static byte[] Shared(int folders, int blocks, int blockSize, List<(int Folder, long Offset, int Size)> files)
    {
        var cab = new MemoryStream();
        var w = new BinaryWriter(cab);
        string[] names = [.. Enumerable.Range(0, files.Count).Select(i => "f" + i + "\0")];
        int filesAt = 36 + (8 * folders);
        int dataAt = filesAt + names.Sum(n => 16 + n.Length);
        w.Write("MSCF"u8);
        w.Write(0);
        w.Write(dataAt + (blocks * (8 + blockSize)));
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
            w.Write(dataAt);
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
        BinaryPrimitives.WriteUInt16LittleEndian(block.AsSpan(6), (ushort)blockSize);
        block.AsSpan(8).Fill((byte)'a');
        for (int i = 0; i < blocks; i++)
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
        byte[] cab = Shared(2, 4, Block, [.. files.Select(f => (f[0], (long)f[1], f[2]))]);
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
        byte[] cab = Shared(folders, blocks, Block, [.. Enumerable.Range(0, folders).Select(i => (i, end, 1))]);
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

        Refused(List(Shared(500, 1000, Block, files)), 63, (32 * (End - 1)) + (31 * 1024 * 1000));
    }

    [Fact]
    public void TinyBlocksCountAsAKilobyteEach()
    {
        byte[] cab = Shared(1, 65535, 1, [.. Enumerable.Repeat((0, 65534L, 1), 100)]);
        Refused(List(cab), 16, 65534 + (16 * 1024 * 65535L));
    }

    [Fact]
    public void FoldersSharingTinyBlocksWithAFileThatSpansThemAreRefused()
    {
        byte[] cab = Shared(1000, 65535, 1, [.. Enumerable.Range(0, 1000).Select(i => (i, 0L, 65535))]);
        Refused(List(cab), 17, 17 * 1024 * 65535L);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void FilesThatFollowEachOtherCostNothingAndSharedDataIsRead(int folders)
    {
        // Every folder reads the same blocks, one file after another: nothing is passed over, and each folder's pass costs
        // 1,024 for each of its 16 blocks, which is what its files declare.
        var files = new List<(int, long, int)>();
        for (int f = 0; f < folders; f++)
        {
            files.Add((f, 0, 5000));
            files.Add((f, 5000, 0));
            files.Add((f, 5000, 11_384));
        }

        byte[] cab = Shared(folders, 16, 1024, files);
        using var reader = new CabReader(new MemoryStream(cab), new CabReaderOptions { Limits = new ArchiveLimits { MaxTotalSize = folders * 16384 } });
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
        Assert.Null(List(Shared(2, 4, Block, [(1, 0, 0), (0xFFFE, 0, 10), (0, 3000, 10)]), 3000).Refusal);

        // Between two files that follow each other: one that goes on into the next cabinet (folder index 0xFFFE) and empty
        // ones, in this folder and another. Had any of them moved the position, the last file would start a second pass.
        byte[] cab = Shared(2, 4, Block, [(0, 0, 4000), (0xFFFE, 5000, 10), (0, 5000, 0), (1, 0, 0), (0, 4000, 10)]);
        (int listed, CompressionLimitException? refusal) = List(cab, 4020);
        Assert.Null(refusal);
        Assert.Equal(5, listed);
    }

    [Fact]
    public void ARefusalStandsForEveryLaterFileListedOrOpened()
    {
        // The second file goes back and takes the sum past the limit; the third, the empty one after it, adds nothing.
        byte[] cab = Shared(1, 4, Block, [(0, 0, 4000), (0, 3000, 10), (0, 0, 0)]);
        var options = new CabReaderOptions { Limits = new ArchiveLimits { MaxTotalSize = 4095 } };
        using var reader = new CabReader(new MemoryStream(cab), options);
        CabEntry first = reader.GetNextEntry()!;
        Assert.Throws<CompressionLimitException>(() => reader.GetNextEntry());
        Assert.Throws<CompressionLimitException>(() => reader.GetNextEntry());
        Assert.Null(reader.GetNextEntry());
        using (Stream s = reader.OpenEntryStream(first))
        {
            s.CopyTo(Stream.Null);
        }

        Assert.Throws<CompressionLimitException>(() => reader.OpenEntryStream(reader.Items[1]));
    }
}
