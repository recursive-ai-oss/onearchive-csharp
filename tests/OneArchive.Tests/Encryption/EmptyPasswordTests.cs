using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Zip;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>A writer refuses an empty password; only a null or unset one writes a plain archive.</summary>
public class EmptyPasswordTests
{
    private const string Message = "The password is empty. Pass null to write without encryption.";

    private static ArchivePassword[] Empty() => ["", Array.Empty<char>(), "abc".AsMemory(3), (ReadOnlyMemory<char>)new char[2].AsMemory(0, 0)];

    private static ArchivePassword[] None() => [default, (string?)null, (char[]?)null, ReadOnlyMemory<char>.Empty, ((string?)null).AsMemory()];

    private static void Refused(Action create) => Assert.Equal(Message, Assert.Throws<ArgumentException>(create).Message);

    [Fact]
    public void WritersRefuseAnEmptyPasswordBeforeWriting()
    {
        foreach (ArchivePassword password in Empty())
        {
            var zip = new MemoryStream();
            Refused(() => _ = new ZipWriter(zip, new ZipWriterOptions { Password = password }));
            var seven = new MemoryStream();
            Refused(() => _ = new SevenZipWriter(seven, new SevenZipWriterOptions { Password = password }));
            Assert.Equal(0, zip.Length + seven.Length);
            Assert.True(password.IsEmpty);
        }

        foreach (ArchivePassword password in None())
        {
            using var writer = new ZipWriter(new MemoryStream(), new ZipWriterOptions { Password = password });
            using var writer7z = new SevenZipWriter(new MemoryStream(), new SevenZipWriterOptions { Password = password });
        }
    }

    [Theory]
    [InlineData(ArchiveFormat.Zip)]
    [InlineData(ArchiveFormat.SevenZip)]
    [InlineData(ArchiveFormat.Tar)]
    public void TheBuilderRefusesAnEmptyPasswordWhenItIsCreated(ArchiveFormat format)
    {
        using var temp = new TempDir();
        string path = temp.Combine("out");
        Refused(() => Archive.Create(path, new ArchiveCreateOptions { Format = format, Password = "" }));
        Assert.False(File.Exists(path));

        // Given and empty, the builder's own password does not fall back to the format's.
        Refused(() => Archive.Create(new MemoryStream(), new ArchiveCreateOptions
        {
            Format = format,
            Password = "",
            Zip = new ZipWriterOptions { Password = "fake-password-1" },
            SevenZip = new SevenZipWriterOptions { Password = "fake-password-1" },
        }));

        // Not given, the builder takes the format's, which is refused when it is empty and the format is the one written.
        var fromFormat = new ArchiveCreateOptions
        {
            Format = format,
            Zip = new ZipWriterOptions { Password = "" },
            SevenZip = new SevenZipWriterOptions { Password = "" },
        };
        if (format == ArchiveFormat.Tar)
        {
            Archive.Create(new MemoryStream(), fromFormat).Save();
        }
        else
        {
            Refused(() => Archive.Create(new MemoryStream(), fromFormat));
        }

        Archive.Create(new MemoryStream(), new ArchiveCreateOptions { Format = format, Password = (string?)null }).Save();
    }

    [Fact]
    public void ReadingWithAnEmptyPasswordIsReadingWithNone()
    {
        var zip = new MemoryStream();
        using (var w = new ZipWriter(zip, leaveOpen: true))
        {
            w.WriteEntry(new ArchiveEntry { Name = "a", Size = 2 }, "hi"u8.ToArray());
        }

        using var reader = new ZipReader(new MemoryStream(zip.ToArray()), new ZipReaderOptions { Password = "" });
        Assert.NotNull(reader.GetNextEntry());
        using Stream content = reader.OpenEntryStream();
        Assert.Equal('h', content.ReadByte());
    }
}
