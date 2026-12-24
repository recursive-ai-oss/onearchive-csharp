using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneCompress;
using static RecursiveAI.OneArchive.Tests.SevenZip.SevenZipFixtures;

namespace RecursiveAI.OneArchive.Tests.SevenZip;

/// <summary>The file chooses every folder's salt and cost, so the work of deriving keys is bounded per archive.</summary>
public class SevenZipKeyBudgetTests
{
    // One AES folder and one file of five bytes for each salt. The bytes are whatever the key makes of 16 zeros; there is no
    // CRC, so any password reads them.
    private static byte[] Encrypted(int power, int[] salts)
    {
        int n = salts.Length;
        var folders = new List<object>();
        foreach (int salt in salts)
        {
            byte[] props = [(byte)(0xC0 | power), 0x1F, (byte)salt, (byte)(salt >> 8), .. new byte[16]];
            folders.Add(Cat(1UL, 0x24, 0x06, 0xF1, 0x07, 0x01, (ulong)props.Length, props));
        }

        byte[] streams = Cat(
            0x06, 0UL, (ulong)n, 0x09, Cat(Enumerable.Repeat<object>(16UL, n).ToArray()), 0x00,
            0x07, 0x0B, (ulong)n, 0, Cat(folders.ToArray()),
            0x0C, Cat(Enumerable.Repeat<object>(5UL, n).ToArray()), 0x00, 0x00);
        string[] names = Enumerable.Range(0, n).Select(i => "f" + i).ToArray();
        return Build(new byte[16 * n], Header(streams, n, Names(names)));
    }

    // Reads entries in order and says how many were read before the first refusal.
    private static (int Read, CompressionLimitException? Refusal) ReadAll(byte[] archive, int maxPower)
    {
        var options = new SevenZipReaderOptions { Password = "fake-password-1", MaxKeyDerivationPower = maxPower };
        using var reader = new SevenZipReader(new MemoryStream(archive), options);
        int read = 0;
        while (reader.GetNextEntry() is not null)
        {
            try
            {
                using Stream s = reader.OpenEntryStream();
                s.CopyTo(Stream.Null);
                read++;
            }
            catch (CompressionLimitException ex)
            {
                return (read, ex);
            }
        }

        return (read, null);
    }

    [Fact]
    public void DistinctSaltsStopAtTheBudgetAndTheErrorNamesTheOption()
    {
        // Power 8 allows 16 * 256 + 65,536 = 69,632 rounds, and each key here costs 256 + 64: 217 keys.
        byte[] archive = Encrypted(8, Enumerable.Range(0, 1000).ToArray());
        (int read, CompressionLimitException? refusal) = ReadAll(archive, 8);
        Assert.Equal(217, read);
        Assert.NotNull(refusal);
        Assert.Equal(nameof(SevenZipReaderOptions.MaxKeyDerivationPower), refusal.LimitName);
        Assert.Equal(8, refusal.Limit);
        Assert.Equal(9, refusal.Requested);
        Assert.DoesNotContain("fake-password-1", refusal.ToString());

        // Raising the option raises the total.
        Assert.True(ReadAll(archive, 9).Read is > 217 and < 1000);
        Assert.Equal(1000, ReadAll(archive, 14).Read);
    }

    [Fact]
    public void KeptKeysCostNothingAndOnlySixtyFourAreKept()
    {
        byte[] two = Encrypted(8, Enumerable.Range(0, 1000).Select(i => i % 2).ToArray());
        Assert.Equal(1000, ReadAll(two, 8).Read);
        byte[] kept = Encrypted(8, Enumerable.Range(0, 1000).Select(i => i % 64).ToArray());
        Assert.Equal(1000, ReadAll(kept, 8).Read);

        // One salt more than is kept, in rotation, derives a key for every folder.
        byte[] rotating = Encrypted(8, Enumerable.Range(0, 1000).Select(i => i % 65).ToArray());
        Assert.Equal(217, ReadAll(rotating, 8).Read);
    }

    [Theory]
    [InlineData(25, 25)]
    [InlineData(4, 62)]
    [InlineData(4, int.MaxValue)]
    public void PowersAboveTheDefaultWork(int power, int maxPower)
    {
        Assert.Equal(2, ReadAll(Encrypted(power, [0, 0]), maxPower).Read);
    }
}
