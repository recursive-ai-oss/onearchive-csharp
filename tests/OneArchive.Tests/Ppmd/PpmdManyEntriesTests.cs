using System.Buffers.Binary;
using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Zip;
using RecursiveAI.OneCompress;
using RecursiveAI.OneCompress.Checksums;
using RecursiveAI.OneCompress.Ppmd;

namespace RecursiveAI.OneArchive.Tests.Ppmd;

/// <summary>
/// Many PPMd entries, each claiming a large model for a little data: what reading them allocates follows the data, and entries
/// that take turns in the same memory never see each other.
/// </summary>
public class PpmdManyEntriesTests
{
    private const int MiB = 1 << 20;
    private const int Count = 200;

    // What an entry may allocate besides model memory: the model's tables, the streams and the reader's objects.
    private const long PerEntry = 200 * 1024;

    private static byte[] Content(int i) => System.Text.Encoding.ASCII.GetBytes($"entry {i:D4} of many\n");

    // The writers shrink the model of a small entry, so the claimed size is written over what they chose. A model that
    // never fills decodes the same at any size.
    private static byte[] Zip(Func<int, int> claimedMiB, int count = Count, Func<int, byte[]>? content = null)
    {
        var ms = new MemoryStream();
        using (var w = new ZipWriter(ms, new ZipWriterOptions { Method = ZipMethod.Ppmd }, leaveOpen: true))
        {
            for (int i = 0; i < count; i++)
            {
                byte[] data = (content ?? Content)(i);
                w.WriteEntry(new ArchiveEntry { Name = $"{i:D4}", Size = data.Length }, data);
            }
        }

        byte[] zip = ms.ToArray();
        int entry = 0;
        for (int at = 0; at + 30 < zip.Length && BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(at)) == 0x04034B50; entry++)
        {
            int data = at + 30 + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(at + 26)) + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(at + 28));
            ushort header = BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(data));
            header = (ushort)((header & 0xF00F) | ((claimedMiB(entry) - 1) << 4));
            BinaryPrimitives.WriteUInt16LittleEndian(zip.AsSpan(data), header);
            at = data + (int)BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(at + 18));
        }

        Assert.Equal(count, entry);
        return zip;
    }

    // One folder per entry, header not compressed, so that each coder's properties can be rewritten.
    private static byte[] Seven(Func<int, int> claimedMiB, int count = Count, Func<int, byte[]>? content = null)
    {
        var ms = new MemoryStream();
        var options = new SevenZipWriterOptions
        {
            Method = SevenZipMethod.Ppmd,
            SolidFileCount = 1,
            EncodeHeader = false,
            Filter = SevenZipFilter.None,
            Ppmd = new PpmdHOptions { Order = 6, MemorySize = MiB, WriteEndMarker = false },
        };
        using (var w = new SevenZipWriter(ms, options, leaveOpen: true))
        {
            for (int i = 0; i < count; i++)
            {
                byte[] data = (content ?? Content)(i);
                w.WriteEntry(new ArchiveEntry { Name = $"{i:D4}", Size = data.Length }, data);
            }
        }

        byte[] seven = ms.ToArray();
        int headerAt = 32 + (int)BinaryPrimitives.ReadUInt64LittleEndian(seven.AsSpan(12));
        Span<byte> header = seven.AsSpan(headerAt, (int)BinaryPrimitives.ReadUInt64LittleEndian(seven.AsSpan(20)));
        ReadOnlySpan<byte> coder = [0x23, 0x03, 0x04, 0x01, 5, 6, 0, 0, 0x10, 0]; // flags, method, property size, order, 1 MiB
        int found = 0;
        for (int at = header.IndexOf(coder); at >= 0; at = header.IndexOf(coder))
        {
            BinaryPrimitives.WriteUInt32LittleEndian(header[(at + 6)..], (uint)claimedMiB(found++) * MiB);
            header = header[(at + coder.Length)..];
        }

        Assert.Equal(count, found);
        BinaryPrimitives.WriteUInt32LittleEndian(seven.AsSpan(28), Crc32.Compute(seven.AsSpan(headerAt)));
        BinaryPrimitives.WriteUInt32LittleEndian(seven.AsSpan(8), Crc32.Compute(seven.AsSpan(12, 20)));
        return seven;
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

    private static void CheckSequential(ArchiveReader reader, int count)
    {
        int i = 0;
        while (reader.GetNextEntry() is not null)
        {
            Assert.Equal(Content(i++), All(reader.OpenEntryStream()));
        }

        Assert.Equal(count, i);
    }

    private static void CheckEveryWayOfReading(byte[] archive, bool zip, int largestMiB, int count = Count)
    {
        // The model memory may be allocated a few times (it grows), never once an entry.
        long bound = (3L * largestMiB * MiB) + (count * PerEntry);

        void Check(string way, Action read)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            read();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < bound, $"{way}: {allocated:N0} bytes allocated, more than {bound:N0}");
        }

        Check("sequential", () =>
        {
            using var a = Archive.Open(new MemoryStream(archive));
            using var r = a.OpenReader();
            CheckSequential(r, count);
        });
        Check("random access", () =>
        {
            using var a = Archive.Open(new MemoryStream(archive));
            var entries = a.Entries;
            for (int i = count - 1; i >= 0; i--)
            {
                Assert.Equal(Content(i), All(a.OpenEntry(entries[i])));
            }
        });
        Check("extract", () =>
        {
            string dir = Directory.CreateTempSubdirectory("ppmd-many-").FullName;
            try
            {
                Archive.Extract(new MemoryStream(archive), dir);
                for (int i = 0; i < count; i++)
                {
                    Assert.Equal(Content(i), File.ReadAllBytes(Path.Combine(dir, $"{i:D4}")));
                }
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        });
        if (!zip)
        {
            return;
        }

        Check("forward-only", () =>
        {
            using var r = new ZipReader(new ForwardOnly(new MemoryStream(archive), 4096));
            CheckSequential(r, count);
        });
        Check("lazy", () =>
        {
            using var r = new ZipReader(new MemoryStream(archive), new ZipReaderOptions { LazyDirectory = true });
            CheckSequential(r, count);
        });
        Check("recovery", () =>
        {
            using var r = new ZipReader(new MemoryStream(archive), new ZipReaderOptions { Recovery = true });
            CheckSequential(r, count);
        });
        Check("recovery without the directory", () =>
        {
            using var r = new ZipReader(new MemoryStream(archive[..^(22 + (count * 50))]), new ZipReaderOptions { Recovery = true });
            int i = 0;
            while (r.GetNextEntry() is not null)
            {
                Assert.Equal(Content(i++), All(r.OpenEntryStream()));
            }

            Assert.Equal(count, i);
        });
    }

    private static int Pattern(string name, int i) => name switch
    {
        "same" => 64,
        "growing" => 1 + (i / 4),
        "shrinking" => 1 + ((Count - 1 - i) / 4),
        "alternating" => i % 2 == 0 ? 64 : 1,
        "small then large" => i < Count / 2 ? 1 : 64,
        _ => i < Count / 2 ? 64 : 1,
    };

    [Theory]
    [InlineData("same")]
    [InlineData("growing")]
    [InlineData("shrinking")]
    [InlineData("alternating")]
    [InlineData("small then large")]
    [InlineData("large then small")]
    public void ReadingManyEntriesDoesNotAllocateAModelEach(string sizes)
    {
        CheckEveryWayOfReading(Zip(i => Pattern(sizes, i)), zip: true, 64);
        CheckEveryWayOfReading(Seven(i => Pattern(sizes, i)), zip: false, 64);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EntriesOpenAtOnceAreIndependentAndSurviveAnyDisposalOrder(bool zip)
    {
        static byte[] Long(int i) => ZipTests.Text(50_000 + i, i);
        byte[] archive = zip ? Zip(_ => 4, 6, Long) : Seven(_ => 4, 6, Long);
        using var a = Archive.Open(new MemoryStream(archive));
        var entries = a.Entries;
        var head = new byte[1000];

        Stream[] open = [.. entries.Select(a.OpenEntry)];
        foreach (int i in new[] { 0, 1, 2, 3, 4, 5 })
        {
            open[i].ReadExactly(head);
            Assert.Equal(Long(i)[..1000], head);
        }

        open[2].Dispose();
        open[2].Dispose();
        open[0].Dispose(); // half read, out of order
        Assert.Equal(Long(5).AsSpan(1000).ToArray(), All(open[5]));
        open[5].Dispose();
        Assert.Equal(Long(2), All(a.OpenEntry(entries[2])));
        Assert.Equal(Long(1).AsSpan(1000).ToArray(), All(open[1]));
        Assert.Equal(Long(3).AsSpan(1000).ToArray(), All(open[3]));
        Assert.Equal(Long(0), All(a.OpenEntry(entries[0])));
        open[4].Dispose();
        Assert.Equal(Long(4), All(a.OpenEntry(entries[4])));

        if (zip)
        {
            Assert.ThrowsAny<Exception>(() => open[0].Read(head));
        }
    }

    // A forward-only entry disposed half-way is still decoded to its end by the reader, which needs the model until then.
    [Fact]
    public void ForwardOnlyEntriesAbandonedHalfWayDoNotDisturbTheNext()
    {
        static byte[] Long(int i) => ZipTests.Text(50_000 + i, i);
        byte[] zip = Zip(_ => 4, 6, Long);
        using var r = new ZipReader(new ForwardOnly(new MemoryStream(zip), 777));
        var head = new byte[1000];
        for (int i = 0; r.GetNextEntry() is not null; i++)
        {
            Stream s = r.OpenEntryStream();
            if (i % 2 == 0)
            {
                s.ReadExactly(head);
                Assert.Equal(Long(i)[..1000], head);
                s.Dispose();
            }
            else
            {
                Assert.Equal(Long(i), All(s));
            }
        }
    }

    // A damaged entry read after another decodes to the same bytes and the same error as when it is read first.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ADamagedEntryNeverSeesTheOneBefore(bool zip)
    {
        static byte[] Long(int i) => ZipTests.Text(30_000, i);
        byte[] archive = zip ? Zip(_ => 8, 2, Long) : Seven(_ => 8, 2, Long);

        // Where the second entry's compressed data lies.
        int from, to;
        if (zip)
        {
            // Both entries have four-byte names; the data starts with a two-byte parameter header.
            int second = 30 + 4 + BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(28)) + (int)BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(18));
            from = second + 30 + 4 + BinaryPrimitives.ReadUInt16LittleEndian(archive.AsSpan(second + 28)) + 2;
            to = from + (int)BinaryPrimitives.ReadUInt32LittleEndian(archive.AsSpan(second + 18)) - 2;
        }
        else
        {
            to = 32 + (int)BinaryPrimitives.ReadUInt64LittleEndian(archive.AsSpan(12));
            from = 32 + ((to - 32) / 2) + 100;
        }

        var random = new Random(1);
        for (int trial = 0; trial < 30; trial++)
        {
            byte[] bad = (byte[])archive.Clone();
            bad[random.Next(from + 8, to - 8)] ^= (byte)(1 << random.Next(8));

            (byte[] Output, string Error) Second(bool readFirst)
            {
                using var a = Archive.Open(new MemoryStream(bad));
                var entries = a.Entries;
                if (readFirst)
                {
                    Assert.Equal(Long(0), All(a.OpenEntry(entries[0])));
                }

                var output = new MemoryStream();
                try
                {
                    using Stream s = a.OpenEntry(entries[1]);
                    s.CopyTo(output, 512);
                    return (output.ToArray(), string.Empty);
                }
                catch (CompressionException e)
                {
                    return (output.ToArray(), e.Message);
                }
            }

            var alone = Second(readFirst: false);
            var after = Second(readFirst: true);
            Assert.Equal(alone.Error, after.Error);
            Assert.Equal(alone.Output, after.Output);
        }
    }
}
