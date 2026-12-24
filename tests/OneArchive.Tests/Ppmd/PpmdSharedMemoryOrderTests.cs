using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Zip;

namespace RecursiveAI.OneArchive.Tests.Ppmd;

/// <summary>Entries that share model memory, read in orders that tempt the reader to share it too early.</summary>
public class PpmdSharedMemoryOrderTests
{
    private const int Count = 6;

    private static byte[] Content(int entry)
    {
        var random = new Random(entry);
        var data = new byte[20_000];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)random.Next(2 + (entry * 9));
        }

        return data;
    }

    private static byte[] Write(bool zip)
    {
        var ms = new MemoryStream();
        using (ArchiveWriter writer = zip
            ? new ZipWriter(ms, new ZipWriterOptions { Method = ZipMethod.Ppmd }, leaveOpen: true)
            : new SevenZipWriter(ms, new SevenZipWriterOptions { Method = SevenZipMethod.Ppmd, SolidFileCount = 1 }, leaveOpen: true))
        {
            for (int i = 0; i < Count; i++)
            {
                writer.WriteEntry(new ArchiveEntry { Name = $"{i}", Size = Content(i).Length }, Content(i));
            }
        }

        return ms.ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EntriesOpenTogetherAndReadInTurnsKeepTheirOwnModels(bool zip)
    {
        using var archive = Archive.Open(new MemoryStream(Write(zip)));

        // One entry read and closed first, so that there is memory to hand on.
        using (Stream first = archive.OpenEntry(archive.Entries[0]))
        {
            first.CopyTo(Stream.Null);
        }

        var streams = archive.Entries.Select(archive.OpenEntry).ToArray();
        var outputs = streams.Select(_ => new MemoryStream()).ToArray();
        var chunk = new byte[700];
        for (bool more = true; more;)
        {
            more = false;
            for (int i = 0; i < streams.Length; i++)
            {
                int n = streams[i].Read(chunk);
                outputs[i].Write(chunk, 0, n);
                more |= n > 0;
            }
        }

        for (int i = 0; i < streams.Length; i++)
        {
            streams[i].Dispose();
            Assert.Equal(Content(i), outputs[i].ToArray());
        }
    }

    // The end marker then arrives in pieces after the last byte of output, and the model is still needed to read it.
    [Fact]
    public void ForwardOnlyReadingOneByteAtATimeKeepsTheModelUntilTheEndMarker()
    {
        using var reader = new ZipReader(new OneByte(Write(zip: true)));
        for (int i = 0; i < Count; i++)
        {
            Assert.NotNull(reader.GetNextEntry());
            var output = new MemoryStream();
            using (Stream entry = reader.OpenEntryStream())
            {
                entry.CopyTo(output);
            }

            Assert.Equal(Content(i), output.ToArray());
        }

        Assert.Null(reader.GetNextEntry());
    }

    private sealed class OneByte(byte[] data) : MemoryStream(data, writable: false)
    {
        public override bool CanSeek => false;

        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 1));

        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 1)]);
    }
}
