using System.Buffers.Binary;
using System.Text;
using RecursiveAI.OneArchive.Internal;
using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneCompress.Checksums;
using RecursiveAI.OneCompress.Ppmd;

namespace RecursiveAI.OneArchive.Tests.Ppmd;

/// <summary>
/// 7z folders that chain many PPMd coders, all open at once: each coder needs its own model array, and later folders reuse them.
/// </summary>
public class PpmdChainedCoderTests
{
    private const int MiB = 1 << 20;
    private const int Coders = 31;
    private const int Folders = 24;

    // What a folder may allocate besides model memory: each coder's tables and streams. Less than one model.
    private const long PerFolder = 3 * MiB;

    private static byte[] Content(int folder) => Encoding.ASCII.GetBytes($"folder {folder:D4} of many\n");

    private static void Number(MemoryStream s, long v)
    {
        if (v < 0x80)
        {
            s.WriteByte((byte)v);
            return;
        }

        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, v);
        s.WriteByte(0xFF);
        s.Write(b);
    }

    // One file per folder. Coder 0 gives the folder's output and coder i reads coder i + 1, so the content is compressed once per coder.
    private static byte[] Archive7z(Func<int, int, int> claimedMiB)
    {
        var compressOptions = new PpmdHOptions { Order = 4, MemorySize = 1 << 16, WriteEndMarker = false };
        var packed = new List<byte[]>();
        var sizes = new List<long>();
        for (int f = 0; f < Folders; f++)
        {
            byte[] data = Content(f);
            for (int c = 0; c < Coders; c++)
            {
                sizes.Add(data.Length);
                data = PpmdH.Compress(data, compressOptions);
            }

            packed.Add(data);
        }

        var h = new MemoryStream();
        h.Write([0x01, 0x04, 0x06]);
        Number(h, 0);
        Number(h, Folders);
        h.WriteByte(0x09);
        packed.ForEach(p => Number(h, p.Length));
        h.Write([0x00, 0x07, 0x0B]);
        Number(h, Folders);
        h.WriteByte(0);
        Span<byte> memory = stackalloc byte[4];
        for (int f = 0; f < Folders; f++)
        {
            Number(h, Coders);
            for (int c = 0; c < Coders; c++)
            {
                BinaryPrimitives.WriteInt32LittleEndian(memory, claimedMiB(f, c) * MiB);
                h.Write([0x23, 0x03, 0x04, 0x01, 5, 4]);
                h.Write(memory);
            }

            for (int c = 0; c + 1 < Coders; c++)
            {
                Number(h, c);
                Number(h, c + 1);
            }
        }

        h.WriteByte(0x0C);
        sizes.ForEach(s => Number(h, s));
        h.Write([0x00, 0x00, 0x05]);
        Number(h, Folders);
        var names = new MemoryStream();
        names.WriteByte(0);
        for (int f = 0; f < Folders; f++)
        {
            names.Write(Encoding.Unicode.GetBytes($"{f:D4}\0"));
        }

        h.WriteByte(0x11);
        Number(h, names.Length);
        h.Write(names.ToArray());
        h.Write([0x00, 0x00]);

        byte[] header = h.ToArray();
        byte[] body = [.. packed.SelectMany(p => p)];
        byte[] archive = [.. new byte[32], .. body, .. header];
        ReadOnlySpan<byte> signature = [0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4];
        signature.CopyTo(archive);
        BinaryPrimitives.WriteInt64LittleEndian(archive.AsSpan(12), body.Length);
        BinaryPrimitives.WriteInt64LittleEndian(archive.AsSpan(20), header.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(28), Crc32.Compute(header));
        BinaryPrimitives.WriteUInt32LittleEndian(archive.AsSpan(8), Crc32.Compute(archive.AsSpan(12, 20)));
        return archive;
    }

    private static byte[] All(Stream s)
    {
        using (s)
        {
            var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
    }

    public static TheoryData<string> Claims() => ["same", "by coder", "by folder", "growing"];

    private static int Claimed(string pattern, int folder, int coder) => pattern switch
    {
        "same" => 4,
        "by coder" => coder % 2 == folder % 2 ? 8 : 4,
        "by folder" => folder % 2 == 0 ? 4 : 8,
        _ => folder < Folders / 2 ? 4 : 8,
    };

    [Theory]
    [MemberData(nameof(Claims))]
    public void FoldersAfterTheFirstAllocateNoModel(string claims)
    {
        byte[] archive = Archive7z((f, c) => Claimed(claims, f, c));
        using var r = new SevenZipReader(new MemoryStream(archive));
        long before = GC.GetAllocatedBytesForCurrentThread();
        long afterFirst = 0;
        long afterGrowth = 0;
        int i = 0;
        while (r.GetNextEntry() is not null)
        {
            Assert.Equal(Content(i), All(r.OpenEntryStream()));

            // The arrays may grow once, in the first folders that claim more.
            if (i == 0)
            {
                afterFirst = GC.GetAllocatedBytesForCurrentThread();
            }

            if (i == Folders / 2)
            {
                afterGrowth = GC.GetAllocatedBytesForCurrentThread();
            }

            i++;
        }

        Assert.Equal(Folders, i);
        long end = GC.GetAllocatedBytesForCurrentThread();
        int largest = claims == "same" ? 4 : 8;
        Assert.InRange(end - before, 0, (2L * Coders * largest * MiB) + (Folders * PerFolder));
        if (claims == "same")
        {
            Assert.InRange(end - afterFirst, 0, (Folders - 1) * PerFolder);
        }
        else
        {
            Assert.InRange(end - afterGrowth, 0, (Folders - 1 - (Folders / 2)) * PerFolder);
        }
    }

    [Fact]
    public void RandomAccessAndExtractionReuseTheModels()
    {
        byte[] archive = Archive7z((_, _) => 4);

        // Up to three folders' decoders can be alive at once: one being read and two idle ones kept.
        long bound = (3L * Coders * 4 * MiB) + (Folders * PerFolder);
        long before = GC.GetAllocatedBytesForCurrentThread();
        using (var a = Archive.Open(new MemoryStream(archive)))
        {
            var entries = a.Entries;
            for (int i = Folders - 1; i >= 0; i--)
            {
                Assert.Equal(Content(i), All(a.OpenEntry(entries[i])));
            }
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, bound);
        string dir = Directory.CreateTempSubdirectory("ppmd-chain-").FullName;
        try
        {
            before = GC.GetAllocatedBytesForCurrentThread();
            Archive.Extract(new MemoryStream(archive), dir);
            Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, bound);
            for (int i = 0; i < Folders; i++)
            {
                Assert.Equal(Content(i), File.ReadAllBytes(Path.Combine(dir, $"{i:D4}")));
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ChainedFoldersOpenAtOnceDoNotShareModels()
    {
        byte[] archive = Archive7z((_, _) => 1);
        using var a = Archive.Open(new MemoryStream(archive));
        var entries = a.Entries;
        Stream[] open = [.. entries.Take(5).Select(a.OpenEntry)];
        var got = open.Select(_ => new MemoryStream()).ToArray();
        var piece = new byte[3];
        for (bool any = true; any;)
        {
            any = false;
            for (int i = 0; i < open.Length; i++)
            {
                int n = open[i].Read(piece);
                got[i].Write(piece, 0, n);
                any |= n > 0;
            }
        }

        for (int i = 0; i < open.Length; i++)
        {
            Assert.Equal(Content(i), got[i].ToArray());
            open[i].Dispose();
        }
    }

    [Fact]
    public void SpareMemoryNeverHandsOutAnArrayTwiceAndKeepsOnlyWhatItMay()
    {
        var spare = new SpareMemory(2);
        byte[] small = spare.Take(100, 1000);
        byte[] big = spare.Take(300, 1000);
        byte[] third = spare.Take(200, 1000);
        spare.Give(small);
        spare.Give(big);
        spare.Give(third); // full: the smallest goes

        Assert.Same(third, spare.Take(150, 1000)); // the smallest that fits
        Assert.Same(big, spare.Take(150, 1000));
        byte[] fresh = spare.Take(150, 1000);
        Assert.DoesNotContain(fresh, new[] { third, big }, ReferenceEqualityComparer.Instance);

        spare.Give(fresh);
        Assert.Equal(300, spare.Take(160, 1000).Length); // one that was too small is replaced by at least twice its length
        Assert.Equal(160, spare.Take(160, 1000).Length);
    }
}
