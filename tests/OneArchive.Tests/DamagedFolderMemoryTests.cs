using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Tests.Cab;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>Only the place where decoding failed is remembered, and nothing the source stream did.</summary>
public partial class DamagedFolderTests
{
    private const string Password = "pw";

    private static byte[] Noise(int seed, int length)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static byte[] Written(SevenZipMethod method, bool encrypted, params byte[][] files)
    {
        var m = new MemoryStream();
        var options = new SevenZipWriterOptions { Method = method, Password = encrypted ? Password : default(ArchivePassword) };
        using (var writer = new SevenZipWriter(m, options, leaveOpen: true))
        {
            for (int i = 0; i < files.Length; i++)
            {
                writer.WriteEntry(new ArchiveEntry { Name = "f" + i, Kind = ArchiveEntryKind.File, Size = files[i].Length }, files[i]);
            }

            if (encrypted)
            {
                writer.WriteEntry(new ArchiveEntry { Name = "l0", Kind = ArchiveEntryKind.Symlink, LinkTarget = "a" }, Array.Empty<byte>());
                writer.WriteEntry(new ArchiveEntry { Name = "l1", Kind = ArchiveEntryKind.Symlink, LinkTarget = "b" }, Array.Empty<byte>());
            }
        }

        return m.ToArray();
    }

    private static ArchiveReader OpenWith(bool cab, bool encrypted, Stream source) =>
        encrypted ? new SevenZipReader(source, new SevenZipReaderOptions { Password = Password }) : Open(cab, source);

    private static async Task<string> Answer(Func<Stream> open, bool async)
    {
        try
        {
            return await ReadOne(open, async);
        }
        catch (CompressionException ex)
        {
            return ex.GetType().Name;
        }
    }

    private static async Task<string> AnswerAlone(bool cab, bool encrypted, byte[] archive, int i)
    {
        using ArchiveReader reader = OpenWith(cab, encrypted, new MemoryStream(archive));
        ArchiveEntry entry = Entries(reader)[i];
        return Outcome(await Answer(() => reader.OpenEntryStream(entry), false));
    }

    // The kind of outcome and the bytes, without the message.
    private static string Outcome(string answer) =>
        answer.StartsWith("ok", StringComparison.Ordinal) ? answer : answer.Split(':')[0];

    // Three files, the first sound and the other two behind the damage.
    private static async Task<byte[]> Broken(string kind)
    {
        if (kind == "cab")
        {
            return Cabinet(2, 40_000, 40_000, 40_000);
        }

        if (kind == "deflate")
        {
            return Sevenz(45_000, 40_000, 40_000, 40_000);
        }

        // The same files and links, unencrypted, show where the LZMA2 chunk headers are; CBC keeps every offset.
        bool encrypted = kind == "aes";
        byte[] plain = Written(SevenZipMethod.Lzma2, false, Noise(1, 70_000), Noise(2, 70_000), Noise(3, 70_000));
        int at = 32, unpacked = 0;
        while (unpacked < 70_000)
        {
            Assert.InRange(plain[at], (byte)1, (byte)2); // stored chunks: noise does not compress
            int n = (plain[at + 1] << 8 | plain[at + 2]) + 1;
            unpacked += n;
            at += 3 + n;
        }

        Assert.InRange(unpacked, 70_000, 140_000);
        byte[] archive = Written(SevenZipMethod.Lzma2, encrypted, Noise(1, 70_000), Noise(2, 70_000), Noise(3, 70_000));
        archive[at] ^= 0x01 ^ 0x04;
        await Task.CompletedTask;
        return archive;
    }

    [Theory]
    [InlineData("cab", false)]
    [InlineData("cab", true)]
    [InlineData("deflate", false)]
    [InlineData("deflate", true)]
    [InlineData("lzma2", false)]
    [InlineData("lzma2", true)]
    [InlineData("aes", false)]
    [InlineData("aes", true)]
    public async Task AnErrorFromMemoryIsNotRememberedAgain(string kind, bool async)
    {
        bool cab = kind == "cab", encrypted = kind == "aes";
        byte[] archive = await Broken(kind);
        var expected = new string[3];
        for (int i = 0; i < 3; i++)
        {
            expected[i] = await AnswerAlone(cab, encrypted, archive, i);
        }

        Assert.StartsWith("ok", expected[0]);
        Assert.DoesNotContain("ok", expected[2]);
        string[] orders = ["1220", "12200", "2210", "21220", "02120", "102", "201", "012210"];
        foreach (string order in orders)
        {
            foreach (bool openFirst in new[] { false, true })
            {
                using ArchiveReader reader = OpenWith(cab, encrypted, new MemoryStream(archive));
                Stream[] opened = openFirst ? [.. Entries(reader).Take(3).Select(reader.OpenEntryStream)] : [];
                foreach (char c in order)
                {
                    int i = c - '0';
                    ArchiveEntry entry = Entries(reader)[i];
                    // A stream opened before the damage was met, then fresh ones.
                    if (openFirst)
                    {
                        Stream early = opened[i];
                        opened[i] = Stream.Null;
                        if (early != Stream.Null)
                        {
                            string first = Outcome(await Answer(() => early, async));
                            Assert.True(expected[i] == first, $"{kind} order {order}, early f{i}: {first}");
                            continue;
                        }
                    }

                    string got = Outcome(await Answer(() => reader.OpenEntryStream(entry), async));
                    Assert.True(expected[i] == got, $"{kind} order {order}, f{i}: {got}");
                }
            }
        }

        if (encrypted)
        {
            using ArchiveReader listed = OpenWith(cab, encrypted, new MemoryStream(archive));
            Assert.Equal(["", ""], Entries(listed).Skip(3).Select(e => e.LinkTarget!));
            Assert.Equal(expected[0], Outcome(await Answer(() => listed.OpenEntryStream(Entries(listed)[0]), async)));
        }

        // Forward, then back by random access.
        using ArchiveReader forward = OpenWith(cab, encrypted, new MemoryStream(archive));
        Assert.NotNull(forward.GetNextEntry());
        Assert.NotNull(forward.GetNextEntry());
        using Stream later = forward.OpenEntryStream(Entries(forward)[2]);
        Assert.Equal(expected[1], Outcome(await Answer(forward.OpenEntryStream, async)));
        Assert.NotNull(forward.GetNextEntry());
        Assert.Equal(expected[2], Outcome(await Answer(forward.OpenEntryStream, async)));
        Assert.Equal(expected[2], Outcome(await Answer(forward.OpenEntryStream, async)));
        Assert.Equal(expected[2], Outcome(await Answer(() => later, async)));
        Assert.Equal(expected[0], Outcome(await Answer(() => forward.OpenEntryStream(Entries(forward)[0]), async)));
    }

    [Theory]
    [InlineData("cab", false)]
    [InlineData("cab", true)]
    [InlineData("lzma2", false)]
    [InlineData("lzma2", true)]
    [InlineData("aes", false)]
    [InlineData("aes", true)]
    [InlineData("ppmd", false)]
    [InlineData("ppmd", true)]
    public async Task AFaultOfTheSourceIsNotRemembered(string kind, bool async)
    {
        bool cab = kind == "cab", encrypted = kind == "aes";
        byte[][] files = [Noise(1, 90_000), Noise(2, 90_000), Noise(3, 90_000)];
        byte[] archive;
        if (cab)
        {
            var builder = new CabTestBuilder();
            var folder = new CabTestBuilder.FolderSpec();
            for (int i = 0; i < 3; i++)
            {
                folder.Files.Add(new CabTestBuilder.FileSpec { Name = "f" + i, Data = files[i] });
            }

            builder.Folders.Add(folder);
            archive = builder.Build();
        }
        else
        {
            archive = Written(kind == "ppmd" ? SevenZipMethod.Ppmd : SevenZipMethod.Lzma2, encrypted, files);
        }

        foreach (Exception fault in new Exception[] { new OperationCanceledException(), new TimeoutException(), new IOException() })
        {
            // The first call meets the fault while it decodes f0, or while it skips to f2.
            foreach ((int victim, double where) in new[] { (0, 0.15), (2, 0.5), (1, 0.45) })
            {
                var source = new FailingOnce(archive);
                using ArchiveReader reader = OpenWith(cab, encrypted, source);
                _ = Entries(reader);
                source.FailPast((long)(archive.Length * where), fault);
                Exception? met = await Record.ExceptionAsync(async () => await ReadOne(() => reader.OpenEntryStream(Entries(reader)[victim]), async));
                Assert.True(met is not null, $"{kind} {fault.GetType().Name} f{victim}: the fault was not raised");
                Assert.True(fault.GetType().IsInstanceOfType(met), $"{kind} {fault.GetType().Name} f{victim}: raised {met}");
                for (int round = 0; round < 2; round++)
                {
                    foreach (int i in new[] { victim, 0, 2, 1 })
                    {
                        var content = new MemoryStream();
                        using (Stream s = reader.OpenEntryStream(Entries(reader)[i]))
                        {
                            s.CopyTo(content);
                        }

                        Assert.True(files[i].AsSpan().SequenceEqual(content.ToArray()), $"{kind} {fault.GetType().Name}: f{i} is wrong");
                    }
                }
            }
        }
    }

    private sealed class FailingOnce(byte[] data) : MemoryStream(data, writable: false)
    {
        private long _at = long.MaxValue;
        private Exception? _fault;

        public void FailPast(long at, Exception fault) => (_at, _fault) = (at, fault);

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_fault is { } fault && Position >= _at)
            {
                _fault = null;
                throw fault;
            }

            return base.Read(buffer, offset, count);
        }
    }
}
