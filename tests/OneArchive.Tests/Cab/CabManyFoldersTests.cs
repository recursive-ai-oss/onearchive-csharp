using RecursiveAI.OneArchive.Cab;

namespace RecursiveAI.OneArchive.Tests.Cab;

/// <summary>Many folders of a few bytes each cost what they hold, not a window and full-size buffers each.</summary>
public class CabManyFoldersTests
{
    private const int Count = 200;

    private static byte[] Content(int i) => System.Text.Encoding.ASCII.GetBytes($"folder {i:D4}\n");

    [Theory]
    [InlineData(21)]
    [InlineData(15)]
    public void ReadingTinyLzxFoldersAllocatesLittleEach(int windowBits)
    {
        var builder = new CabTestBuilder();
        for (int i = 0; i < Count; i++)
        {
            var folder = new CabTestBuilder.FolderSpec { Method = CabTestBuilder.Method.Lzx, WindowBits = windowBits };
            folder.Files.Add(new CabTestBuilder.FileSpec { Name = $"{i:D4}", Data = Content(i) });
            builder.Folders.Add(folder);
        }

        byte[] cab = builder.Build();
        long before = GC.GetAllocatedBytesForCurrentThread();
        using var reader = new CabReader(new MemoryStream(cab));
        int n = 0;
        while (reader.GetNextEntry() is not null)
        {
            using Stream s = reader.OpenEntryStream();
            Assert.Equal(Content(n++), CabReaderTests.ReadAll(s));
        }

        Assert.Equal(Count, n);
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, Count * 64L * 1024);
    }
}
