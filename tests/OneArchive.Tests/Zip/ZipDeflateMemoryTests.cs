using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using RecursiveAI.OneArchive.Zip;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>Deflated zip entries share one encoder per writer, so small entries cost a few KB each, and the bytes are what a fresh encoder writes.</summary>
public class ZipDeflateMemoryTests
{
    private static readonly DateTimeOffset s_time = new(2024, 5, 17, 12, 34, 56, TimeSpan.Zero);

    private static byte[] Xml(int size, int seed)
    {
        var sb = new StringBuilder();
        int i = seed;
        while (sb.Length < size)
        {
            sb.Append(CultureInfo.InvariantCulture, $"<row r=\"{i}\"><c t=\"s\"><v>{i * 7919 % 1000}</v></c></row>\n");
            i++;
        }

        return Encoding.UTF8.GetBytes(sb.ToString(0, size));
    }

    private static long WriteEntries(List<byte[]> contents, int? level, MemoryStream sink)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        using (var w = new ZipWriter(sink, new ZipWriterOptions { Method = ZipMethod.Deflate, Level = level }, leaveOpen: true))
        {
            for (int i = 0; i < contents.Count; i++)
            {
                w.WriteEntry(new ArchiveEntry { Name = $"e{i}.xml", Size = contents[i].Length, ModifiedTime = s_time }, new MemoryStream(contents[i]));
            }
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(10 * 1024)]
    [InlineData(1024 * 1024)]
    public void EntriesAllocateLittleAfterTheFirst(int size)
    {
        const int Count = 12;
        var contents = Enumerable.Range(0, Count).Select(i => Xml(size, i)).ToList();
        WriteEntries(contents.GetRange(0, 2), null, new MemoryStream());
        long perEntry = WriteEntries(contents, null, new MemoryStream()) / Count;

        // A new encoder per entry cost about 1.3 MB each however small the entry. Now an entry costs its own copy buffers, and the
        // sink and the shared encoder grow with the data; the bound leaves room for those and still fails on the old cost.
        long bound = 300 * 1024 + 3L * size;
        Assert.True(perEntry < bound, $"{perEntry} bytes per entry of {size}, bound {bound}");
    }

    [Fact]
    public void EntryBytesEqualTheUnhintedEncoder()
    {
        var contents = new List<byte[]> { Xml(0, 0), Xml(1, 1), Xml(300, 2), Xml(33_000, 3), Xml(70_000, 4), Xml(2_000_000, 5), Xml(10, 6), Xml(1500, 7) };
        foreach (int level in new[] { 1, 3, 6, 9 })
        {
            var sink = new MemoryStream();
            WriteEntries(contents, level, sink);
            byte[] zip = sink.ToArray();
            using var reader = new ZipReader(new MemoryStream(zip));
            int i = 0;
            while (reader.GetNextEntry() is { } e)
            {
                byte[] content = contents[i];
                if (content.Length > 0)
                {
                    Assert.Equal(ZipMethod.Deflate, e.Method);
                    int offset = checked((int)e.LocalHeaderOffset);
                    int start = offset + 30 + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(offset + 26)) + BinaryPrimitives.ReadUInt16LittleEndian(zip.AsSpan(offset + 28));
                    byte[] expected = RecursiveAI.OneCompress.Deflate.Deflate.Compress(content, new RecursiveAI.OneCompress.Deflate.DeflateOptions { Level = level });
                    Assert.Equal(expected.Length, e.CompressedSize);
                    Assert.True(expected.AsSpan().SequenceEqual(zip.AsSpan(start, expected.Length)), $"level {level}, entry {i}");
                }

                using Stream s = reader.OpenEntryStream(e);
                var ms = new MemoryStream();
                s.CopyTo(ms);
                Assert.Equal(content, ms.ToArray());
                i++;
            }

            Assert.Equal(contents.Count, i);
        }
    }
}
