using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Zip;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Tests.Ppmd;

public class PpmdReadAfterFailureTests
{
    private static byte[] Archived(bool sevenZip, byte[] data)
    {
        var archive = new MemoryStream();
        if (sevenZip)
        {
            using var writer = new SevenZipWriter(archive, new SevenZipWriterOptions { Method = SevenZipMethod.Ppmd }, leaveOpen: true);
            writer.WriteEntry(new ArchiveEntry { Name = "a", Size = data.Length }, data);
        }
        else
        {
            using var writer = new ZipWriter(archive, new ZipWriterOptions { Method = ZipMethod.Ppmd }, leaveOpen: true);
            writer.WriteEntry(new ArchiveEntry { Name = "a", Size = data.Length }, data);
        }

        return archive.ToArray();
    }

    // A program that retries a failed read of a damaged entry: no attempt may raise anything but the library's own
    // exceptions (a failed checksum can leave nothing more to read, which ends the stream). A wrong
    // step through the model shows as IndexOutOfRangeException in the Checked build.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadingADamagedEntryAgainStaysSafe(bool sevenZip)
    {
        var rng = new Random(5);
        var data = new byte[20000];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)('a' + Math.Min(rng.Next(26), rng.Next(26)));
        }

        byte[] good = Archived(sevenZip, data);
        // Damage the compressed data only, which lies well before the headers at the end.
        const int first = 40;
        int length = good.Length - 300;
        var buffer = new byte[4096];
        int failures = 0;
        for (int round = 0; round < 400; round++)
        {
            byte[] bad = (byte[])good.Clone();
            bad[first + rng.Next(length - first)] ^= (byte)(1 << rng.Next(8));
            using var opened = Archive.Open(new MemoryStream(bad));
            using Stream entry = opened.OpenEntry(opened.Entries[0]);
            if (Record.Exception(() => Drain(entry, buffer)) is not { } failure)
            {
                continue;
            }

            Assert.IsAssignableFrom<CompressionException>(failure);
            failures++;
            for (int again = 0; again < 4; again++)
            {
                Exception? next = Record.Exception(() => Drain(entry, buffer));
                Assert.True(next is null or CompressionException, next?.ToString());
            }
        }

        Assert.True(failures > 100);
    }

    private static void Drain(Stream entry, byte[] buffer)
    {
        while (entry.Read(buffer, 0, buffer.Length) > 0)
        {
        }
    }
}
