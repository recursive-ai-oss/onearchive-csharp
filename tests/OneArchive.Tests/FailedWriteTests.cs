using RecursiveAI.OneArchive.Ar;
using RecursiveAI.OneArchive.Cfb;
using RecursiveAI.OneArchive.Cpio;
using RecursiveAI.OneArchive.Internal;
using RecursiveAI.OneArchive.Iso;
using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Tar;
using RecursiveAI.OneArchive.Zip;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>After a failed write, disposing the writer must not replace the error with one of its own.</summary>
public class FailedWriteTests
{
    public static TheoryData<SevenZipMethod, bool, SevenZipFilter> SevenZipShapes()
    {
        var data = new TheoryData<SevenZipMethod, bool, SevenZipFilter>();
        foreach (SevenZipMethod method in Enum.GetValues<SevenZipMethod>())
        {
            data.Add(method, true, SevenZipFilter.None);
            data.Add(method, false, SevenZipFilter.X86);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(SevenZipShapes))]
    public async Task SevenZipKeepsTheSourcesError(SevenZipMethod method, bool solid, SevenZipFilter filter)
    {
        var options = new SevenZipWriterOptions { Method = method, Solid = solid, Filter = filter, Level = 1, Password = "secret", KeyDerivationPower = 4 };
        var entry = new ArchiveEntry { Name = "a", Size = 100_000 };
        Assert.Throws<SourceFailure>(() =>
        {
            using var writer = new SevenZipWriter(new MemoryStream(), options);
            writer.WriteEntry(entry, new BrokenSource());
        });
        await Assert.ThrowsAsync<SourceFailure>(async () =>
        {
            await using var writer = new SevenZipWriter(new HostileTarget(), options);
            await writer.WriteEntryAsync(entry, new BrokenSource(), TestContext.Current.CancellationToken);
        });
    }

    public static TheoryData<string> Writers() => ["7z", "zip", "tar", "cpio", "ar", "iso", "single"];

    private static ArchiveWriter Create(string format, Stream target) => format switch
    {
        "7z" => new SevenZipWriter(target),
        "zip" => new ZipWriter(target),
        "tar" => new TarWriter(target),
        "cpio" => new CpioWriter(target),
        "ar" => new ArWriter(target),
        "iso" => new IsoWriter(target),
        "cfb" => new CompoundFileWriter(target),
        _ => new SingleStreamWriter(target),
    };

    // A compound file writer stays usable when the content cannot be read, so it is not in this list.
    [Theory]
    [MemberData(nameof(Writers))]
    public async Task ATargetThatFailsToCloseDoesNotHideTheSourcesError(string format)
    {
        var entry = new ArchiveEntry { Name = "a", Size = 100_000 };
        Assert.Throws<SourceFailure>(() =>
        {
            using ArchiveWriter writer = Create(format, new HostileTarget());
            writer.WriteEntry(entry, new BrokenSource());
        });
        await Assert.ThrowsAsync<SourceFailure>(async () =>
        {
            await using ArchiveWriter writer = Create(format, new HostileTarget());
            await writer.WriteEntryAsync(entry, new BrokenSource(), TestContext.Current.CancellationToken);
        });
    }

    [Theory]
    [MemberData(nameof(Writers))]
    [InlineData("cfb")]
    public void ATargetThatFailsToCloseDoesNotHideTheWriteError(string format)
    {
        Assert.Throws<IOException>(() =>
        {
            var target = new HostileTarget();
            using ArchiveWriter writer = Create(format, target);
            target.FailWrites = true;
            writer.WriteEntry(new ArchiveEntry { Name = "a", Size = 100_000 }, new byte[100_000]);
            writer.Finish();
        });
    }

    [Fact]
    public void AFilterDoesNotFinishTheNextCoderAfterAFailedWrite()
    {
        var filter = new FilterEncodeStream(new HostileTarget { FailWrites = true }, new OneCompress.Filters.BranchFilter(OneCompress.Filters.BranchArchitecture.X86, 0, encode: true), null);
        filter.Write(new byte[3]); // fewer than an instruction: held back until the end
        Assert.Throws<IOException>(filter.Dispose);
    }

    private sealed class SourceFailure : Exception;

    // Gives some bytes, then fails.
    private sealed class BrokenSource : MemoryStream
    {
        private int _given;

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_given >= 20_000)
            {
                throw new SourceFailure();
            }

            int n = Math.Min(count, 5000);
            buffer.AsSpan(offset, n).Fill(0x41);
            _given += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            byte[] piece = new byte[buffer.Length];
            int n = Read(piece, 0, piece.Length);
            piece.AsSpan(0, n).CopyTo(buffer.Span);
            return ValueTask.FromResult(n);
        }
    }

    // Seekable and writable, and fails when closed.
    private sealed class HostileTarget : MemoryStream
    {
        public bool FailWrites { get; set; }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (FailWrites)
            {
                throw new IOException("the disk is full");
            }

            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (FailWrites)
            {
                throw new IOException("the disk is full");
            }

            base.Write(buffer);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            throw new InvalidOperationException("closing failed");
        }
    }
}
