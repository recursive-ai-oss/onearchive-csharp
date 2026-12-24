using System.Buffers.Binary;
using System.Text;
using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Zip;
using RecursiveAI.OneCompress.Checksums;

namespace RecursiveAI.OneArchive.Tests.SevenZip;

/// <summary>Many tiny bzip2 entries cost what they hold, not a full block each.</summary>
public class BZip2ManyEntriesTests
{
    private const int Count = 200;

    private static byte[] Content(int i) => Encoding.ASCII.GetBytes($"entry {i:D4}\n");

    private static void Check(ArchiveReader reader, int coders)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        int n = 0;
        var buffer = new byte[64];
        while (reader.GetNextEntry() is not null)
        {
            using Stream s = reader.OpenEntryStream();
            int length = s.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            Assert.Equal(Content(n++), buffer[..length]);
        }

        Assert.Equal(Count, n);

        // A level 9 transformation vector alone is 3.6 MB.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, coders * Count * 200L * 1024);
    }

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

    // The writer does not write bzip2 folders, so the archive is put together here: one file per folder, each folder a chain of
    // bzip2 coders (coder i reads coder i + 1), so the content is compressed once per coder.
    private static byte[] Archive7z(int folders, int coders)
    {
        var packed = new List<byte[]>();
        var sizes = new List<long>();
        for (int f = 0; f < folders; f++)
        {
            byte[] data = Content(f);
            for (int c = 0; c < coders; c++)
            {
                sizes.Add(data.Length);
                data = RecursiveAI.OneCompress.BZip2.BZip2.Compress(data);
            }

            packed.Add(data);
        }

        var h = new MemoryStream();
        h.Write([0x01, 0x04, 0x06]);
        Number(h, 0);
        Number(h, folders);
        h.WriteByte(0x09);
        packed.ForEach(p => Number(h, p.Length));
        h.Write([0x00, 0x07, 0x0B]);
        Number(h, folders);
        h.WriteByte(0);
        for (int f = 0; f < folders; f++)
        {
            Number(h, coders);
            for (int c = 0; c < coders; c++)
            {
                h.Write([0x03, 0x04, 0x02, 0x02]);
            }

            for (int c = 0; c + 1 < coders; c++)
            {
                Number(h, c);
                Number(h, c + 1);
            }
        }

        h.WriteByte(0x0C);
        sizes.ForEach(s => Number(h, s));
        h.Write([0x00, 0x00, 0x05]);
        Number(h, folders);
        var names = new MemoryStream();
        names.WriteByte(0);
        for (int f = 0; f < folders; f++)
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

    [Theory]
    [InlineData(1)]
    [InlineData(31)]
    public void SevenZip(int coders)
    {
        using var reader = new SevenZipReader(new MemoryStream(Archive7z(Count, coders)));
        Check(reader, coders);
    }

    [Fact]
    public void Zip()
    {
        var ms = new MemoryStream();
        using (var w = new ZipWriter(ms, new ZipWriterOptions { Method = ZipMethod.BZip2, Level = 9 }, leaveOpen: true))
        {
            for (int i = 0; i < Count; i++)
            {
                w.WriteEntry(new ArchiveEntry { Name = $"{i:D4}", Size = Content(i).Length }, Content(i));
            }
        }

        using var reader = new ZipReader(new MemoryStream(ms.ToArray()));
        Check(reader, 1);
    }
}
