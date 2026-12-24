using RecursiveAI.OneArchive.Zip;

namespace RecursiveAI.OneArchive.Tests.Ppmd;

public class PpmdDisposeWhileReadingTests
{
    // Disposing a stream that another thread is reading is a mistake by the caller. It may make the read fail, but it must
    // not take the model away from a decoder in the middle of a symbol: that would let it read and write outside its memory.
    [Fact]
    public void DisposingAnEntryWhileAnotherThreadReadsItStaysInsideModelMemory()
    {
        var random = new Random(1);
        var data = new byte[4 << 20];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)random.Next(40);
        }

        var archive = new MemoryStream();
        using (var writer = new ZipWriter(archive, new ZipWriterOptions { Method = ZipMethod.Ppmd }, leaveOpen: true))
        {
            writer.WriteEntry(new ArchiveEntry { Name = "a", Size = data.Length }, data);
        }

        byte[] zip = archive.ToArray();
        var buffer = new byte[1 << 20];
        for (int round = 0; round < 30; round++)
        {
            using var opened = Archive.Open(new MemoryStream(zip));
            Stream entry = opened.OpenEntry(opened.Entries[0]);
            Exception? failure = null;
            var reader = new Thread(() => failure = Record.Exception(() =>
            {
                while (entry.Read(buffer, 0, buffer.Length) > 0)
                {
                }
            }));
            reader.Start();
            Thread.Sleep(1 + random.Next(40));
            entry.Dispose();
            reader.Join();

            Assert.IsNotType<IndexOutOfRangeException>(failure);
        }
    }
}
