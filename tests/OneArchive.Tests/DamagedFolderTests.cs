using System.Buffers.Binary;
using RecursiveAI.OneArchive.Cab;
using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Tests.Cab;
using RecursiveAI.OneCompress;
using static RecursiveAI.OneArchive.Tests.SevenZip.SevenZipFixtures;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>
/// A folder that is damaged part of the way through: every file gives the bytes and the error that a reader of its own gives,
/// and the files that start at or after the damage do not have the folder decoded again.
/// </summary>
public partial class DamagedFolderTests
{
    public enum Order
    {
        Sequential,
        Forwards,
        Backwards,
    }

    private sealed class Source(byte[] data) : MemoryStream(data, writable: false)
    {
        public long BytesRead { get; private set; }

        // Raised, or if null returned as an end of the stream, by the next read once Armed.
        public Exception? Fault { get; set; }

        public bool Armed { get; set; }

        // MemoryStream sends a derived class's span reads here too.
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (Armed)
            {
                Armed = false;
                return Fault is null ? 0 : throw Fault;
            }

            int n = base.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }
    }

    private static ArchiveReader Open(bool cab, Stream source) => cab ? new CabReader(source) : new SevenZipReader(source);

    private static IReadOnlyList<ArchiveEntry> Entries(ArchiveReader reader) =>
        reader is CabReader c ? c.Items : ((SevenZipReader)reader).Items;

    // Files of the given sizes in one MSZIP folder whose block `bad` has lost its signature.
    private static byte[] Cabinet(int bad, params int[] sizes)
    {
        var builder = new CabTestBuilder { OmitChecksums = true };
        var folder = new CabTestBuilder.FolderSpec();
        for (int i = 0; i < sizes.Length; i++)
        {
            folder.Files.Add(new CabTestBuilder.FileSpec { Name = "f" + i, Data = Lcg(i + 1, sizes[i]) });
        }

        builder.Folders.Add(folder);
        byte[] cab = builder.Build();
        int at = BinaryPrimitives.ReadInt32LittleEndian(cab.AsSpan(36));
        for (int b = 0; b < bad; b++)
        {
            at += 8 + BinaryPrimitives.ReadUInt16LittleEndian(cab.AsSpan(at + 4));
        }

        cab[at + 8] = (byte)'X';
        return cab;
    }

    // Files of the given sizes in one Deflate folder of stored blocks, with a reserved block type after `good` bytes.
    private static byte[] Sevenz(int good, params int[] sizes)
    {
        var packed = new List<byte>();
        byte[] data = Lcg(1, good);
        for (int at = 0; at < good; at += 1000)
        {
            int n = Math.Min(1000, good - at);
            packed.AddRange([0, (byte)n, (byte)(n >> 8), (byte)~n, (byte)(~n >> 8)]);
            packed.AddRange(data.AsSpan(at, n));
        }

        packed.Add(0x07);
        var streams = new List<byte>(Cat(
            0x06, 0UL, 1UL, 0x09, (ulong)packed.Count, 0x00,
            0x07, 0x0B, 1UL, 0, 1UL, 0x03, 0x04, 0x01, 0x08, 0x0C, (ulong)sizes.Sum(), 0x00,
            0x08, 0x0D, (ulong)sizes.Length, 0x09));
        foreach (int size in sizes[..^1])
        {
            streams.AddRange(Num((ulong)size));
        }

        streams.AddRange([0x00, 0x00]);
        string[] names = [.. sizes.Select((_, i) => "f" + i)];
        return Build([.. packed], Header([.. streams], sizes.Length, Names(names)));
    }

    // The outcome and the bytes delivered, which for a file that fails are those before the damage.
    private static async Task<string> ReadOne(Func<Stream> open, bool async)
    {
        var content = new MemoryStream();
        string outcome = "ok";
        try
        {
            using Stream s = open();
            if (async)
            {
                await s.CopyToAsync(content, 1000, TestContext.Current.CancellationToken);
            }
            else
            {
                s.CopyTo(content, 1000);
            }
        }
        catch (CompressionException ex)
        {
            outcome = ex.GetType().Name + ": " + ex.Message;
        }

        return $"{outcome} | {content.Length} {Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content.ToArray()))}";
    }

    // Each file's answer from a reader that has read nothing else.
    private static async Task<string[]> Alone(bool cab, byte[] archive, int files)
    {
        var answers = new string[files];
        for (int i = 0; i < files; i++)
        {
            using ArchiveReader reader = Open(cab, new MemoryStream(archive));
            ArchiveEntry entry = Entries(reader)[i];
            answers[i] = await ReadOne(() => reader.OpenEntryStream(entry), false);
        }

        return answers;
    }

    public static TheoryData<bool, int, Order, bool> Cases()
    {
        var data = new TheoryData<bool, int, Order, bool>();
        foreach (bool cab in new[] { true, false })
        {
            foreach (int damage in cab ? new[] { 0, 1 } : [0, 1, 2])
            {
                foreach (Order order in Enum.GetValues<Order>())
                {
                    data.Add(cab, damage, order, false);
                    data.Add(cab, damage, order, true);
                }
            }
        }

        return data;
    }

    // Damage at 32768, at 65536, or just past it. The second file crosses the first of these and ends at the second.
    private static byte[] Damaged(bool cab, int damage)
    {
        int[] sizes = [30_000, 35_536, 1, 100, 5000];
        return cab ? Cabinet(damage + 1, sizes) : Sevenz(damage == 0 ? 32768 : damage == 1 ? 65536 : 65544, sizes);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task EveryAnswerIsThatOfAReaderThatReadNothingElse(bool cab, int damage, Order order, bool async)
    {
        byte[] archive = Damaged(cab, damage);
        string[] expected = await Alone(cab, archive, 5);
        // How much is readable before the damage is the decoder's business; it has to be a first part of the files.
        int readable = expected.TakeWhile(a => a.StartsWith("ok |", StringComparison.Ordinal)).Count();
        Assert.InRange(readable, 1, 3);
        Assert.All(expected.Skip(readable), a => Assert.StartsWith(nameof(CompressionFormatException), a));

        using ArchiveReader reader = Open(cab, new MemoryStream(archive));
        for (int round = 0; round < 2; round++)
        {
            if (order == Order.Sequential && round == 0)
            {
                for (int i = 0; i < 5; i++)
                {
                    Assert.NotNull(async ? await reader.GetNextEntryAsync(TestContext.Current.CancellationToken) : reader.GetNextEntry());
                    Assert.Equal(expected[i], await ReadOne(reader.OpenEntryStream, async));
                }
            }

            foreach (int i in order == Order.Backwards ? new[] { 4, 3, 2, 1, 0 } : [0, 1, 2, 3, 4])
            {
                ArchiveEntry entry = Entries(reader)[i];
                Assert.Equal(expected[i], await ReadOne(() => reader.OpenEntryStream(entry), async));
            }
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task TheDamageIsReachedOnlyOnce(bool cab, bool random)
    {
        var source = new Source(Damaged(cab, 0));
        using ArchiveReader reader = Open(cab, source);
        var answers = new List<string>();
        long after = 0;
        for (int i = 0; i < 5; i++)
        {
            ArchiveEntry entry = random ? Entries(reader)[i] : reader.GetNextEntry()!;
            answers.Add(await ReadOne(random ? () => reader.OpenEntryStream(entry) : reader.OpenEntryStream, false));
            if (i == 1)
            {
                after = source.BytesRead;
            }
        }

        // The second file met the damage; the three after it start past it, get the same error and read nothing.
        Assert.Equal(after, source.BytesRead);
        Assert.All(answers.Skip(2), a => Assert.Equal(answers[2], a));
        Assert.Equal(answers[1].Split('|')[0], answers[2].Split('|')[0]);
        Assert.Contains("| 0 ", answers[2], StringComparison.Ordinal);

        // The second file starts before the damage: it gives its good bytes every time, and the first is still read.
        Assert.DoesNotContain("| 0 ", answers[1], StringComparison.Ordinal);
        for (int again = 0; again < 2; again++)
        {
            Assert.Equal(answers[1], await ReadOne(() => reader.OpenEntryStream(Entries(reader)[1]), false));
        }

        Assert.Equal(answers[0], await ReadOne(() => reader.OpenEntryStream(Entries(reader)[0]), false));
    }

    [Fact]
    public void AFrameThatNeedsADictionaryIsDecodedUpToOnce()
    {
        // A Zstandard folder of two frames; the second names dictionary 7, which an archive cannot supply.
        byte[] packed = [.. RecursiveAI.OneCompress.Zstd.Zstd.Compress(Lcg(1, 30_000)), 0x28, 0xB5, 0x2F, 0xFD, 0x01, 0x00, 0x07, 0x09, 0x00, 0x00, (byte)'x'];
        byte[] streams = Cat(
            0x06, 0UL, 1UL, 0x09, (ulong)packed.Length, 0x00,
            0x07, 0x0B, 1UL, 0, 1UL, 0x04, 0x04, 0xF7, 0x11, 0x01, 0x0C, 30_002UL, 0x00,
            0x08, 0x0D, 3UL, 0x09, 30_000UL, 1UL, 0x00, 0x00);
        var source = new Source(Build(packed, Header(streams, 3, Names("a", "b", "c"))));
        using var reader = new SevenZipReader(source);
        SevenZipEntry second = reader.Items[1];
        SevenZipEntry third = reader.Items[2];
        CompressionDictionaryException first = Assert.Throws<CompressionDictionaryException>(() => reader.OpenEntryStream(second).CopyTo(Stream.Null));
        long read = source.BytesRead;
        CompressionDictionaryException later = Assert.Throws<CompressionDictionaryException>(() => reader.OpenEntryStream(third).CopyTo(Stream.Null));
        Assert.Equal(first.Message, later.Message);
        Assert.Equal(read, source.BytesRead);
    }

    public static TheoryData<bool, string> Faults()
    {
        var data = new TheoryData<bool, string>();
        foreach (bool cab in new[] { true, false })
        {
            data.Add(cab, "io");
            data.Add(cab, "cancelled");
            data.Add(cab, "ended");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Faults))]
    public void AFailureOfTheSourceIsNotRemembered(bool cab, string kind)
    {
        var source = new Source(Damaged(cab, 0))
        {
            Fault = kind == "io" ? new IOException("gone") : kind == "cancelled" ? new OperationCanceledException() : null,
        };
        using ArchiveReader reader = Open(cab, source);
        ArchiveEntry first = Entries(reader)[0];
        source.Armed = true;
        using (Stream s = reader.OpenEntryStream(first))
        {
            Exception ex = Assert.ThrowsAny<Exception>(() => s.CopyTo(Stream.Null));
            Assert.Equal(source.Fault?.GetType() ?? typeof(CompressionFormatException), ex.GetType());
        }

        using Stream again = reader.OpenEntryStream(first);
        var content = new MemoryStream();
        again.CopyTo(content);
        Assert.Equal(Lcg(1, 30_000), content.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AWrongFolderCrcTakesNoBytesAway(bool random)
    {
        byte[] packed = Lcg(1, 5000);
        byte[] streams = Cat(
            0x06, 0UL, 1UL, 0x09, 5000UL, 0x00,
            0x07, 0x0B, 1UL, 0, 1UL, 0x01, 0x00, 0x0C, 5000UL, 0x0A, 1, new byte[4], 0x00,
            0x08, 0x0D, 2UL, 0x09, 2000UL, 0x00, 0x00);
        byte[] archive = Build(packed, Header(streams, 2, Names("a", "b")));
        string[] expected = await Alone(false, archive, 2);
        Assert.StartsWith("ok |", expected[0]);
        Assert.StartsWith(nameof(CompressionFormatException), expected[1]);
        Assert.DoesNotContain("| 0 ", expected[1], StringComparison.Ordinal);

        using var reader = new SevenZipReader(new MemoryStream(archive));
        if (!random)
        {
            for (int i = 0; i < 2; i++)
            {
                Assert.NotNull(reader.GetNextEntry());
                Assert.Equal(expected[i], await ReadOne(reader.OpenEntryStream, false));
            }
        }

        foreach (int i in new[] { 1, 1, 0, 1 })
        {
            SevenZipEntry entry = reader.Items[i];
            Assert.Equal(expected[i], await ReadOne(() => reader.OpenEntryStream(entry), false));
        }
    }
}
