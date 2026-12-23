using System.Buffers.Binary;
using RecursiveAI.OneArchive.Zip;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>Recovery mode of <see cref="ZipReader"/>: damaged archives made from our own writer, a hand-built writer and Info-ZIP.</summary>
public class ZipRecoveryTests
{
    private sealed record Got(string Name, byte[]? Data, string? Error);

    private static ZipReaderOptions Recover(ArchiveLimits? limits = null, long? maxBytes = null) =>
        new() { Recovery = true, Limits = limits ?? ArchiveLimits.Default, MaxRecoveryBytes = maxBytes ?? (1L << 30) };

    private static (List<Got> Entries, List<ZipDamage> Damage) Run(byte[] zip, bool seekable, ZipReaderOptions? options = null)
    {
        return Run(seekable ? new MemoryStream(zip) : new ForwardOnly(new MemoryStream(zip), 997), options);
    }

    private static (List<Got> Entries, List<ZipDamage> Damage) Run(Stream s, ZipReaderOptions? options = null)
    {
        using var reader = new ZipReader(s, options ?? Recover());
        var got = new List<Got>();
        while (reader.GetNextEntry() is { } e)
        {
            if (e.Kind != ArchiveEntryKind.File)
            {
                continue;
            }

            try
            {
                using Stream c = reader.OpenEntryStream();
                var ms = new MemoryStream();
                c.CopyTo(ms);
                got.Add(new Got(e.Name, ms.ToArray(), null));
            }
            catch (CompressionFormatException ex)
            {
                got.Add(new Got(e.Name, null, ex.Message));
            }
        }

        return (got, [.. reader.Damage]);
    }

    private sealed class CountingStream(byte[] data, bool seekable) : MemoryStream(data, 0, data.Length, writable: false, publiclyVisible: true)
    {
        public long BytesRead { get; private set; }

        public override bool CanSeek => seekable;

        public override int Read(byte[] buffer, int offset, int count) => Count(base.Read(buffer, offset, count));

        public override int Read(Span<byte> buffer)
        {
            // The base method would call the array overload and count the bytes twice.
            int n = (int)Math.Min(buffer.Length, Length - Position);
            GetBuffer().AsSpan((int)Position, n).CopyTo(buffer);
            Position += n;
            return Count(n);
        }

        private int Count(int n)
        {
            BytesRead += n;
            return n;
        }
    }

    private static readonly byte[] s_endSig = [0x50, 0x4B, 5, 6], s_centralSig = [0x50, 0x4B, 1, 2];

    private static readonly byte[] s_a = ZipTests.Text(5000, 1), s_b = ZipTests.Text(7000, 2), s_c = ZipTests.Text(3000, 3);

    private static RawZip.Entry Make(string name, byte[] data, bool deflate, bool descriptor = false)
    {
        RawZip.Entry e = deflate ? RawZip.Deflated(name, data) : RawZip.Stored(name, data);
        e.Descriptor = descriptor;
        return e;
    }

    private static (byte[] Zip, RawZip.Entry A, RawZip.Entry B, RawZip.Entry C, long DirectoryStart) Build(bool deflate = false, bool descriptor = false)
    {
        var raw = new RawZip();
        RawZip.Entry a = Make("a.txt", s_a, deflate, descriptor), b = Make("b.txt", s_b, deflate, descriptor), c = Make("c.txt", s_c, deflate, descriptor);
        raw.Add(a).Add(b).Add(c);
        long dir = raw.Position;
        return (raw.Finish(), a, b, c, dir);
    }

    private static byte[] Splice(byte[] zip, long at, byte[] insert) => [.. zip.AsSpan(0, (int)at), .. insert, .. zip.AsSpan((int)at)];

    private static void AssertEntries(List<Got> got, params (string Name, byte[]? Data)[] expected)
    {
        Assert.Equal(expected.Select(x => x.Name), got.Select(g => g.Name));
        for (int i = 0; i < expected.Length; i++)
        {
            if (expected[i].Data is { } data)
            {
                Assert.True(got[i].Error is null, $"{got[i].Name}: {got[i].Error}");
                Assert.Equal(data, got[i].Data);
            }
            else
            {
                Assert.NotNull(got[i].Error);
            }
        }
    }

    public static TheoryData<bool, bool> Modes => new() { { true, false }, { false, false }, { true, true }, { false, true } };

    // Two descriptor entries and no directory. The descriptor is signature (4), CRC-32 (4), compressed size (4), size (4).
    private static (byte[] Zip, long FirstDescriptor, long SecondDescriptor) Described()
    {
        var raw = new RawZip();
        RawZip.Entry a = Make("a.txt", s_a, deflate: true, descriptor: true), c = Make("c.txt", s_c, deflate: true, descriptor: true);
        raw.Add(a);
        long first = raw.Position - 16;
        raw.Add(c);
        return (raw.WithoutDirectory(), first, raw.Position - 16);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(3, false)]
    [InlineData(5, false)]
    [InlineData(8, true)]
    [InlineData(9, true)]
    [InlineData(15, true)]
    public void ACutDescriptorKeepsTheWholeContent(int kept, bool verified)
    {
        var (zip, _, second) = Described();
        foreach (bool seekable in new[] { true, false })
        {
            var (got, damage) = Run(zip.AsSpan(0, (int)second + kept).ToArray(), seekable);
            AssertEntries(got, ("a.txt", s_a), ("c.txt", s_c));
            ZipDamage d = Assert.Single(damage, x => x.EntryName == "c.txt");
            Assert.Equal(ZipDamageKind.Truncated, d.Kind);
            Assert.Equal(verified, !d.Reason.Contains("no CRC-32", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ADescriptorWithADamagedSizeIsReportedAndTheContentKept()
    {
        var (zip, first, _) = Described();
        zip[first + 8] ^= 0x40;
        var (got, damage) = Run(zip, true);
        AssertEntries(got, ("a.txt", s_a), ("c.txt", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.DamagedEntry && d.EntryName == "a.txt" && d.Offset == 0);
    }

    [Fact]
    public void ACrcThatDisagreesIsNeverAccepted()
    {
        var (zip, first, second) = Described();
        byte[] whole = [.. zip];
        whole[first + 4] ^= 1;
        var (got, _) = Run(whole, true);
        Assert.NotNull(got[0].Error);

        // Cut inside the CRC-32, and the byte that is left is wrong.
        byte[] cut = zip.AsSpan(0, (int)second + 5).ToArray();
        cut[^1] ^= 1;
        var (partial, _) = Run(cut, true);
        Assert.NotNull(partial[1].Error);
    }

    [Fact]
    public void ExtractionRefusesContentThatNothingVerified()
    {
        var (zip, _, second) = Described();
        using var temp = new TempDir();
        var options = new ArchiveExtractOptions { Zip = new ZipReaderOptions { Recovery = true } };
        Assert.Throws<CompressionFormatException>(() => Archive.Extract(new MemoryStream(zip, 0, (int)second + 5), temp.Combine("a"), options));
        Assert.False(File.Exists(temp.Combine("a/c.txt")));
        Archive.Extract(new MemoryStream(zip, 0, (int)second + 9), temp.Combine("b"), options);
        Assert.Equal(s_c, File.ReadAllBytes(temp.Combine("b/c.txt")));
    }

    [Theory]
    [InlineData(false, false, 200)]
    [InlineData(true, false, 200)]
    [InlineData(false, true, 200)]
    [InlineData(false, false, 5)]
    [InlineData(false, true, 5)]
    public void AWrongExtraLengthInALocalHeaderDoesNotLoseTheEntry(bool lazy, bool noDirectory, int length)
    {
        var raw = new RawZip();
        RawZip.Entry a = Make("a.txt", s_a, deflate: true), b = Make("b.txt", s_b, deflate: true), c = Make("c.txt", s_c, deflate: true);
        b.LocalExtra = RawZip.Extra(0xCAFE, [1, 2, 3, 4, 5]);
        raw.Add(a).Add(b).Add(c);
        byte[] zip = noDirectory ? raw.WithoutDirectory() : raw.Finish();
        zip[b.LocalOffset + 28] = (byte)length;

        var (got, damage) = Run(zip, true, new ZipReaderOptions { Recovery = true, LazyDirectory = lazy });
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        Assert.Single(damage, d => d.Kind == ZipDamageKind.DamagedEntry && d.EntryName == "b.txt" && d.Offset == b.LocalOffset);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AStoredZipInsideACutArchiveIsNotTakenForTheArchive(bool lazy, bool cutAfterTheInnerZip)
    {
        byte[] inner = new RawZip().Add(RawZip.Stored("nested-one", s_a)).Add(RawZip.Stored("nested-two", s_b)).Finish();
        var outer = new RawZip();
        outer.Add(RawZip.Stored("outer.zip", inner));
        if (!cutAfterTheInnerZip)
        {
            outer.Add(RawZip.Stored("after.txt", s_c));
        }

        byte[] cut = outer.WithoutDirectory();

        using (var strict = new ZipReader(new MemoryStream(cut), new ZipReaderOptions { LazyDirectory = lazy }))
        {
            Assert.Throws<CompressionFormatException>(() => strict.GetNextEntry());
            Assert.Throws<CompressionFormatException>(() => strict.GetNextEntry());
        }

        var (got, damage) = Run(cut, true, new ZipReaderOptions { Recovery = true, LazyDirectory = lazy });
        Assert.Equal(cutAfterTheInnerZip ? ["outer.zip"] : ["outer.zip", "after.txt"], got.Select(g => g.Name));
        Assert.Equal(inner, got[0].Data);
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.DirectoryUnusable);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AStubHoldingAHeaderSignatureIsStillAStub(bool lazy)
    {
        byte[] stub = [.. "#!stub PK"u8, 3, 4, .. new byte[60], .. "PK"u8, 1, 2];
        byte[] zip = [.. stub, .. Build().Zip];
        using var reader = new ZipReader(new MemoryStream(zip), new ZipReaderOptions { LazyDirectory = lazy });
        Assert.Equal("a.txt", reader.GetNextEntry()!.Name);
    }

    private static byte[] FalseHeader(uint claimed)
    {
        var raw = new RawZip();
        RawZip.Entry e = RawZip.Stored("junk", []);
        e.DeclaredCompressed = claimed;
        e.DeclaredSize = claimed;
        raw.Add(e);
        return raw.WithoutDirectory();
    }

    [Fact]
    public void AFalseHeaderClaimingMoreThanTheLimitIsSkipped()
    {
        var (zip, _, b, _, dir) = Build(false);
        byte[] junk = FalseHeader(0xF0000000);
        var (got, damage) = Run(Splice(zip[..(int)dir], b.LocalOffset, junk), seekable: true);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.SkippedBytes && d.Offset == b.LocalOffset && d.Length == junk.Length);

        // The entries behind it still count against the limit.
        var limits = new ArchiveLimits { MaxTotalSize = s_a.Length + s_b.Length };
        Assert.Throws<CompressionLimitException>(() => Run(Splice(zip[..(int)dir], b.LocalOffset, junk), seekable: true, Recover(limits)));
    }

    [Fact]
    public void ACutEntryClaimingMoreThanTheLimitIsStillRefused()
    {
        byte[] zip = [.. FalseHeader(0xF0000000), .. s_a];
        Assert.Throws<CompressionLimitException>(() => Run(zip, seekable: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANameLengthReachingOverTheNextHeaderLosesOnlyItsOwnEntry(bool seekable)
    {
        var (zip, _, b, c, dir) = Build(false);
        byte[] damaged = zip[..(int)dir];
        BinaryPrimitives.WriteUInt16LittleEndian(damaged.AsSpan((int)b.LocalOffset + 26), (ushort)(c.LocalOffset - b.LocalOffset - 30 + 36));
        var (got, damage) = Run(damaged, seekable);
        AssertEntries(got, ("a.txt", s_a), ("c.txt", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.SkippedBytes && d.Offset == b.LocalOffset && d.Length == c.LocalOffset - b.LocalOffset);
    }

    // The second entry's descriptor starts 16 bytes before the third header.
    [Theory]
    [InlineData(-1, true)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public void ADamagedDescriptorSignatureKeepsTheContent(int bytesAdded, bool seekable)
    {
        var (zip, _, _, c, dir) = Build(deflate: true, descriptor: true);
        int at = (int)c.LocalOffset - 16;
        byte[] head = bytesAdded switch { -1 => [], 1 => [0x50, 0x50], _ => [0x51] };
        byte[] damaged = [.. zip.AsSpan(0, at), .. head, .. zip.AsSpan(at + 1, (int)dir - at - 1)];
        var (got, damage) = Run(damaged, seekable);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.DamagedEntry && d.EntryName == "b.txt");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AZstandardDescriptorWithAWrongCompressedSizeKeepsTheContent(bool seekable)
    {
        var raw = new RawZip();
        RawZip.Entry Zstandard(string name, byte[] data) => new() { Name = name, Method = 93, Data = RecursiveAI.OneCompress.Zstd.Zstd.Compress(data), Plain = data, Descriptor = true };
        RawZip.Entry a = Zstandard("a.txt", s_a), b = Zstandard("b.txt", s_b), c = Zstandard("c.txt", s_c);
        raw.Add(a).Add(b).Add(c);
        byte[] zip = raw.WithoutDirectory();
        zip[c.LocalOffset - 8] ^= 1;
        var (got, damage) = Run(zip, seekable);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.DamagedEntry && d.EntryName == "b.txt");
    }

    // Every entry whose size is inflated makes the reader go back over the entries it covered. However much of that
    // there is, the entries themselves are still found.
    [Fact]
    public void ManyInflatedSizesLoseNoEntry()
    {
        byte[] data = ZipTests.Text(100_000, 4);
        var raw = new RawZip();
        var names = new List<string>();
        for (int i = 0; i < 12; i++)
        {
            RawZip.Entry e = RawZip.Stored($"{i}.bin", data);
            if (i % 2 == 0)
            {
                e.DeclaredCompressed = e.DeclaredSize = data.Length + 400_000;
            }

            names.Add(e.Name);
            raw.Add(e);
        }

        var (got, _) = Run(raw.WithoutDirectory(), seekable: true);
        Assert.Equal(names, got.Select(g => g.Name));
        Assert.All(got.Where((_, i) => i % 2 == 1), g => Assert.Equal(data, g.Data));
    }

    // A streamed entry's local header (flag bit 3, no sizes) with the name "a", followed by `data`, over and over.
    private static byte[] Chain(byte method, byte[] data, int size, ushort nameLength = 1)
    {
        byte[] unit = new byte[31 + data.Length];
        "PK\u0003\u0004"u8.CopyTo(unit);
        unit[4] = 20;
        unit[6] = 8;
        unit[8] = method;
        BinaryPrimitives.WriteUInt16LittleEndian(unit.AsSpan(26), nameLength);
        unit[30] = (byte)'a';
        data.CopyTo(unit, 31);
        byte[] zip = new byte[size / unit.Length * unit.Length];
        for (int i = 0; i < zip.Length; i += unit.Length)
        {
            unit.CopyTo(zip, i);
        }

        return zip;
    }

    // Each case is data in which one false entry after another would, unchecked, cover everything that follows.
    [Theory]
    [InlineData("stored", true)]
    [InlineData("stored", false)]
    [InlineData("deflate", true)]
    [InlineData("deflate", false)]
    [InlineData("zstd", true)]
    [InlineData("zstd", false)]
    [InlineData("long names", true)]
    [InlineData("long names", false)]
    public void WorkOnFalseStreamedHeadersGrowsWithTheFile(string kind, bool seekable)
    {
        foreach (int size in new[] { 256 * 1024, 1024 * 1024 })
        {
            byte[] zip = kind switch
            {
                "stored" => Chain(0, [0, 0, 0], size),
                // A Deflate stored block, and a Zstandard skippable frame, that each span the next local header.
                "deflate" => Chain(8, [0x00, 31, 0, 0xE0, 0xFF], size),
                "zstd" => Chain(93, [0x50, 0x2A, 0x4D, 0x18, 31, 0, 0, 0], size),
                _ => Chain(0, [0, 0, 0], size, nameLength: 60_000),
            };
            var source = new CountingStream(zip, seekable);
            long output = 0;
            byte[] buffer = new byte[64 * 1024];
            using var reader = new ZipReader(source, Recover(new ArchiveLimits { MaxPathLength = 70_000 }));
            while (reader.GetNextEntry() is not null)
            {
                try
                {
                    using Stream content = reader.OpenEntryStream();
                    for (int n; (n = content.Read(buffer)) > 0;)
                    {
                        output += n;
                    }
                }
                catch (Exception ex) when (ex is CompressionFormatException or ArchiveUnsupportedException)
                {
                }
            }

            Assert.InRange(source.BytesRead + reader.CompressedBytesConsumed + output, 1, (12L * zip.Length) + (1 << 20));
        }
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void CleanArchiveReportsNothing(bool seekable, bool deflate)
    {
        var (zip, _, _, _, _) = Build(deflate);
        var (got, damage) = Run(zip, seekable);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        Assert.Empty(damage);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GarbageBetweenEntriesIsSkippedAndReported(bool seekable, bool deflate)
    {
        var (zip, a, b, _, _) = Build(deflate);
        byte[] garbage = new byte[300];
        new Random(7).NextBytes(garbage);
        garbage[10] = 0x50;
        garbage[11] = 0x4B;
        garbage[12] = 3;
        garbage[13] = 4; // a signature that is not a header
        zip = Splice(zip, b.LocalOffset, garbage);
        var (got, damage) = Run(zip, seekable);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        ZipDamage skipped = Assert.Single(damage, d => d.Kind == ZipDamageKind.SkippedBytes);
        Assert.Equal(b.LocalOffset, skipped.Offset);
        Assert.Equal(300, skipped.Length);
        Assert.Equal(seekable, damage.Any(d => d.Kind == ZipDamageKind.DirectoryUnusable));
        _ = a;
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void GarbageBeforeTheFirstEntryIsSkipped(bool seekable, bool deflate)
    {
        var (zip, _, _, _, _) = Build(deflate);
        zip = Splice(zip, 0, "#!/bin/sh\nexit 0\n"u8.ToArray());
        var (got, damage) = Run(zip, seekable);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        if (seekable)
        {
            Assert.Empty(damage); // the directory accounts for data in front of the archive
            return;
        }

        ZipDamage skipped = Assert.Single(damage, d => d.Kind == ZipDamageKind.SkippedBytes);
        Assert.Equal(0, skipped.Offset);
        Assert.Equal(17, skipped.Length);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ACorruptedLocalHeaderLosesOnlyThatEntry(bool seekable, bool deflate)
    {
        var (zip, a, b, c, _) = Build(deflate);
        zip[b.LocalOffset + 26] = 0; // a name length of zero: the header cannot be used
        zip[b.LocalOffset + 27] = 0;
        var (got, damage) = Run(zip, seekable);
        if (seekable)
        {
            // The directory is intact and is what a seekable read trusts; the entry whose local header disagrees with it is reported.
            AssertEntries(got, ("a.txt", s_a), ("b.txt", null), ("c.txt", s_c));
            Assert.Equal(b.LocalOffset, Assert.Single(damage).Offset);
            return;
        }

        AssertEntries(got, ("a.txt", s_a), ("c.txt", s_c));
        ZipDamage skipped = Assert.Single(damage, d => d.Kind == ZipDamageKind.SkippedBytes);
        Assert.Equal(b.LocalOffset, skipped.Offset);
        Assert.Equal(c.LocalOffset - b.LocalOffset, skipped.Length);
        _ = a;
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ACorruptedSignatureLosesOnlyThatEntry(bool seekable, bool deflate)
    {
        var (zip, _, b, c, _) = Build(deflate);
        zip[b.LocalOffset + 2] = 9;
        var (got, damage) = Run(zip, seekable);
        AssertEntries(got, ("a.txt", s_a), ("c.txt", s_c));
        ZipDamage skipped = Assert.Single(damage, d => d.Kind == ZipDamageKind.SkippedBytes);
        Assert.Equal(b.LocalOffset, skipped.Offset);
        Assert.Equal(c.LocalOffset - b.LocalOffset, skipped.Length);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void TruncatedLastEntryIsReportedNotTruncatedSilently(bool seekable, bool deflate)
    {
        var (zip, _, _, c, _) = Build(deflate);
        byte[] cut = zip.AsSpan(0, (int)c.LocalOffset + 30 + 5 + 100).ToArray();
        var (got, damage) = Run(cut, seekable);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", null));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.Truncated && d.EntryName == "c.txt" && d.Offset == c.LocalOffset);
        Assert.Equal(seekable, damage.Any(d => d.Kind == ZipDamageKind.DirectoryUnusable));
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void MissingCentralDirectoryKeepsEveryEntry(bool seekable, bool deflate)
    {
        var (zip, _, _, _, dir) = Build(deflate);
        var (got, damage) = Run(zip.AsSpan(0, (int)dir).ToArray(), seekable);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.Truncated && d.Offset == dir);
        Assert.Equal(seekable, damage.Any(d => d.Kind == ZipDamageKind.DirectoryUnusable));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CorruptEndRecordFallsBackToLocalHeaders(bool deflate)
    {
        var (zip, _, _, _, _) = Build(deflate);
        int end = zip.AsSpan().LastIndexOf(s_endSig);
        zip[end + 2] = 0;
        var (got, damage) = Run(zip, seekable: true);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.DirectoryUnusable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CorruptCentralDirectoryOffsetFallsBackToLocalHeaders(bool deflate)
    {
        var (zip, _, _, _, _) = Build(deflate);
        int end = zip.AsSpan().LastIndexOf(s_endSig);
        zip[end + 16] ^= 0x55; // the directory offset
        var (got, damage) = Run(zip, seekable: true);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.DirectoryUnusable);
    }

    [Theory]
    [MemberData(nameof(Modes))]
    public void ADamagedEntryIsReportedAndTheNextOneIsRead(bool seekable, bool deflate)
    {
        var (zip, _, b, c, _) = Build(deflate);
        zip[(b.LocalOffset + 30 + 5 + 50)] ^= 0xFF;
        var (got, damage) = Run(zip, seekable);
        // Stored data keeps its length, so only the CRC fails; damaged deflate data may fail anywhere.
        AssertEntries(got, ("a.txt", s_a), ("b.txt", null), ("c.txt", s_c));
        ZipDamage d = Assert.Single(damage, x => x.EntryName == "b.txt");
        Assert.Equal(b.LocalOffset, d.Offset);
        _ = c;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DataDescriptorEntriesRecoverAroundGarbageAndDamage(bool seekable)
    {
        // Deflated: a stored entry whose size is only in a descriptor cannot be read forward at all.
        var (zip, _, b, c, _) = Build(deflate: true, descriptor: true);
        zip[b.LocalOffset + 30 + 5 + 40] ^= 0xFF;
        zip = Splice(zip, c.LocalOffset, new byte[64]);
        var (got, damage) = Run(zip, seekable);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", null), ("c.txt", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.SkippedBytes);
        Assert.Contains(damage, d => d.EntryName == "b.txt");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WriterOutputWithZip64AndDescriptorsRecovers(bool seekable)
    {
        var ms = new MemoryStream();
        using (var w = new ZipWriter(new WriteOnly(ms), new ZipWriterOptions { Zip64 = ZipZip64Mode.Always, DataDescriptors = ZipDataDescriptorMode.Always }, leaveOpen: true))
        {
            w.WriteEntry(new ArchiveEntry { Name = "one.bin", Size = s_a.Length }, new MemoryStream(s_a));
            w.WriteEntry(new ArchiveEntry { Name = "two.bin", Size = s_b.Length }, new MemoryStream(s_b));
            w.WriteEntry(new ArchiveEntry { Name = "three.bin", Size = s_c.Length }, new MemoryStream(s_c));
        }

        byte[] zip = ms.ToArray();
        Assert.Empty(Run(zip, seekable).Damage);
        int second = zip.AsSpan().IndexOf("two.bin"u8) - 30;
        byte[] damaged = Splice(zip, second, "not a zip at all"u8.ToArray());
        var (got, damage) = Run(damaged, seekable);
        AssertEntries(got, ("one.bin", s_a), ("two.bin", s_b), ("three.bin", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.SkippedBytes && d.Offset == second && d.Length == 16);
    }

    [Fact]
    public void ImplausibleHeadersInsideLostDataAreNotEntries()
    {
        // The first entry's own header is damaged, so the scan walks through its data, which holds header-like bytes
        // (an unknown method, then a name with a control character). Only the real second entry is found.
        byte[] fake = new byte[200];
        "PK\u0003\u0004"u8.CopyTo(fake);
        fake[4] = 20;
        fake[8] = 0x77;
        fake[26] = 5;
        "PK\u0003\u0004"u8.CopyTo(fake.AsSpan(100));
        fake[104] = 20;
        fake[126] = 4;
        fake[130] = 7;
        var raw = new RawZip();
        RawZip.Entry x = Make("x.bin", fake, false);
        raw.Add(x).Add(Make("y.txt", s_c, false));
        byte[] zip = raw.Finish();
        zip = zip.AsSpan(0, zip.AsSpan().IndexOf(s_centralSig)).ToArray();
        zip[26] = 0;
        zip[27] = 0;
        var (got, damage) = Run(zip, seekable: false);
        AssertEntries(got, ("y.txt", s_c));
        ZipDamage skipped = Assert.Single(damage, d => d.Kind == ZipDamageKind.SkippedBytes);
        Assert.Equal(0, skipped.Offset);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SignatureDenseGarbageIsLinearAndReportedOnce(bool seekable)
    {
        var (zip, _, b, _, _) = Build(false);
        byte[] dense = new byte[8 << 20];
        for (int i = 0; i < dense.Length; i += 4)
        {
            dense[i] = 0x50;
            dense[i + 1] = 0x4B;
            dense[i + 2] = 3;
            dense[i + 3] = 4;
        }

        zip = Splice(zip, b.LocalOffset, dense);
        // Linear work means the source is read a small number of times over, however many signatures it holds.
        var source = new CountingStream(zip, seekable);
        var (got, damage) = Run(source);
        AssertEntries(got, ("a.txt", s_a), ("b.txt", s_b), ("c.txt", s_c));
        ZipDamage skipped = Assert.Single(damage, d => d.Kind == ZipDamageKind.SkippedBytes);
        Assert.Equal(dense.Length, skipped.Length);
        TestContext.Current.TestOutputHelper?.WriteLine($"{source.BytesRead} bytes read of {zip.Length}");
        Assert.InRange(source.BytesRead, dense.Length, 4L * zip.Length);
    }

    [Fact]
    public void ManyPlausibleHeadersHitTheEntryLimit()
    {
        // 30-byte header of an empty stored file named "a", repeated: each one is a real entry.
        byte[] header = new byte[31];
        "PK\u0003\u0004"u8.CopyTo(header);
        header[4] = 20;
        header[12] = 0x21;
        header[26] = 1;
        header[30] = (byte)'a';
        byte[] data = [.. Enumerable.Repeat(header, 5000).SelectMany(h => h)];
        var limits = new ArchiveLimits { MaxEntryCount = 100 };
        Assert.Throws<CompressionLimitException>(() => Run(data, seekable: false, Recover(limits)));
    }

    [Fact]
    public void RecoveryBytesLimitIsTyped()
    {
        var (zip, _, b, _, _) = Build(false);
        zip = Splice(zip, b.LocalOffset, new byte[10_000]);
        CompressionLimitException ex = Assert.Throws<CompressionLimitException>(() => Run(zip, seekable: false, Recover(maxBytes: 1000)));
        Assert.Contains(nameof(ZipReaderOptions.MaxRecoveryBytes), ex.Message);
    }

    [Fact]
    public void RecoveryIsOffByDefault()
    {
        var (zip, _, b, _, _) = Build(false);
        zip = Splice(zip, b.LocalOffset, new byte[100]);
        Assert.Throws<CompressionFormatException>(() => Run(zip, seekable: false, new ZipReaderOptions()));
        Assert.Throws<CompressionFormatException>(() => Run(zip.AsSpan(0, zip.Length - 30).ToArray(), seekable: true, new ZipReaderOptions()));
    }

    [Fact]
    public void ArchiveOpenPassesTheOption()
    {
        var (zip, _, b, _, _) = Build(false);
        zip = Splice(zip, b.LocalOffset, new byte[100]);
        string dir = Path.Combine(Path.GetTempPath(), "onearchive-rec-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var s = new ForwardOnly(new MemoryStream(zip), 500);
            Archive.Extract(s, dir, new ArchiveExtractOptions { Zip = new ZipReaderOptions { Recovery = true } });
            Assert.Equal(s_b, File.ReadAllBytes(Path.Combine(dir, "b.txt")));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InfoZipArchivesRecover(bool seekable)
    {
        string? zipTool = File.Exists("/usr/bin/zip") ? "/usr/bin/zip" : null;
        if (zipTool is null)
        {
            return;
        }

        using var temp = new TempDir();
        string src = temp.Combine("src");
        Directory.CreateDirectory(src);
        File.WriteAllBytes(Path.Combine(src, "one.txt"), s_a);
        File.WriteAllBytes(Path.Combine(src, "two.txt"), s_b);
        File.WriteAllBytes(Path.Combine(src, "three.txt"), s_c);
        string archive = temp.Combine("t.zip");
        Tools.Run(zipTool, ["-q", "-r", archive, "one.txt", "two.txt", "three.txt"], src);
        byte[] zip = File.ReadAllBytes(archive);
        int two = zip.AsSpan().IndexOf("two.txt"u8) - 30;
        zip = Splice(zip, two, new byte[77]);
        zip = zip.AsSpan(0, zip.AsSpan().IndexOf(s_centralSig)).ToArray();
        var (got, damage) = Run(zip, seekable);
        AssertEntries(got, ("one.txt", s_a), ("two.txt", s_b), ("three.txt", s_c));
        Assert.Contains(damage, d => d.Kind == ZipDamageKind.SkippedBytes && d.Offset == two && d.Length == 77);
    }
}
