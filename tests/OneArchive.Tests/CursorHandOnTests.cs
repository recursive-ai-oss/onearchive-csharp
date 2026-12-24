using System.Reflection;
using RecursiveAI.OneArchive.Cab;
using RecursiveAI.OneArchive.SevenZip;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>A folder decoder stays with an entry stream whose read is still running; other entries get their own.</summary>
public class CursorHandOnTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task CabEntryDuringARunningReadGetsItsOwnDecoder(bool randomAccess, bool close)
    {
        byte[][] files = Files();
        var source = new Gate(Cabinet(files));
        using var reader = new CabReader(source);
        await HandOn(reader, source, files, randomAccess, close);
    }

    [Theory]
    [InlineData(SevenZipMethod.Lzma2, false, true)]
    [InlineData(SevenZipMethod.Lzma2, true, true)]
    [InlineData(SevenZipMethod.Lzma2, false, false)]
    [InlineData(SevenZipMethod.Ppmd, false, true)]
    [InlineData(SevenZipMethod.Ppmd, true, true)]
    [InlineData(SevenZipMethod.Ppmd, false, false)]
    [InlineData(SevenZipMethod.Copy, false, true)]
    public async Task SevenZipEntryDuringARunningReadGetsItsOwnDecoder(SevenZipMethod method, bool randomAccess, bool close)
    {
        byte[][] files = Files();
        var source = new Gate(SevenZip(method, files));
        using var reader = new SevenZipReader(source);
        await HandOn(reader, source, files, randomAccess, close);
        Assert.Single(reader.Folders);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void IdleDecoderIsStillReused(bool sevenZip, bool randomAccess)
    {
        byte[][] files = Files();
        using ArchiveReader reader = sevenZip
            ? new SevenZipReader(new MemoryStream(SevenZip(SevenZipMethod.Lzma2, files)))
            : new CabReader(new MemoryStream(Cabinet(files)));
        object? decoder = null;
        for (int i = 0; i < files.Length; i++)
        {
            ArchiveEntry entry = reader.GetNextEntry()!;
            Stream stream = randomAccess ? reader.OpenEntryStream(entry) : reader.OpenEntryStream();
            using (stream)
            {
                Assert.Equal(files[i], ReadAll(stream));
                Assert.True(decoder is null || ReferenceEquals(decoder, Cursor(stream)));
                decoder = Cursor(stream);
            }

            // Also what a read queued before the close meets when it gets to run.
            Assert.Throws<ObjectDisposedException>(() => stream.Seek(0, SeekOrigin.Begin) + stream.Read(new byte[1]));
        }
    }

    private static async Task HandOn(ArchiveReader reader, Gate source, byte[][] files, bool randomAccess, bool close)
    {
        ArchiveEntry a = reader.GetNextEntry()!;
        Stream first = randomAccess ? reader.OpenEntryStream(a) : reader.OpenEntryStream();
        var head = new byte[1000];
        source.HoldNextRead();
        Task<int> pending = first.ReadAsync(head, Token).AsTask();
        Assert.True(source.Entered.Wait(TimeSpan.FromSeconds(30), Token));
        if (close)
        {
            first.Dispose(); // Returns while the read is held.
        }

        ArchiveEntry b = reader.GetNextEntry()!;
        using Stream second = randomAccess ? reader.OpenEntryStream(b) : reader.OpenEntryStream();
        Assert.NotSame(Cursor(first), Cursor(second));
        Task<byte[]> next = Task.Run(() => ReadAll(second), Token); // Waits for the source, which the held read is in.
        source.Release.Set();
        Assert.Equal(files[1], await next);
        int n = await pending;
        Assert.Equal(files[0].AsSpan(0, n).ToArray(), head.AsSpan(0, n).ToArray());
        if (!close)
        {
            first.Dispose();
        }
    }

    private static byte[] ReadAll(Stream stream)
    {
        var all = new MemoryStream();
        stream.CopyTo(all);
        return all.ToArray();
    }

    private static byte[][] Files()
    {
        var random = new Random(7);
        return [.. Enumerable.Range(0, 3).Select(_ => Enumerable.Range(0, 9000).Select(_ => (byte)('a' + random.Next(20))).ToArray())];
    }

    private static byte[] SevenZip(SevenZipMethod method, byte[][] files)
    {
        var m = new MemoryStream();
        using (var writer = new SevenZipWriter(m, new SevenZipWriterOptions { Method = method }, leaveOpen: true))
        {
            for (int i = 0; i < files.Length; i++)
            {
                writer.WriteEntry(new ArchiveEntry { Name = $"{i}", Kind = ArchiveEntryKind.File, Size = files[i].Length }, files[i]);
            }
        }

        return m.ToArray();
    }

    // One stored folder, one data block per file.
    private static byte[] Cabinet(byte[][] files)
    {
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        const int FilesAt = 36 + 8;
        int dataAt = FilesAt + files.Length * 18;
        w.Write("MSCF"u8); w.Write(0); w.Write(dataAt + files.Sum(f => f.Length + 8)); w.Write(0); w.Write(FilesAt); w.Write(0);
        w.Write((byte)3); w.Write((byte)1); w.Write((ushort)1); w.Write((ushort)files.Length); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0);
        w.Write(dataAt); w.Write((ushort)files.Length); w.Write((ushort)0);
        int offset = 0;
        for (int i = 0; i < files.Length; i++)
        {
            w.Write(files[i].Length); w.Write(offset); w.Write((ushort)0); w.Write((ushort)0x21); w.Write((ushort)0); w.Write((ushort)0x20); w.Write((byte)('a' + i)); w.Write((byte)0);
            offset += files[i].Length;
        }

        foreach (byte[] file in files)
        {
            w.Write(0); w.Write((ushort)file.Length); w.Write((ushort)file.Length); w.Write(file);
        }

        return m.ToArray();
    }

    private static object? Cursor(Stream s) =>
        s.GetType().GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Single(f => f.Name.Contains("cursor")).GetValue(s);

    private sealed class Gate(byte[] data) : MemoryStream(data, false)
    {
        private readonly byte[] _data = data;
        private int _hold;

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public void HoldNextRead() => Volatile.Write(ref _hold, 1);

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long at = Position;
            if (Interlocked.Exchange(ref _hold, 0) == 1)
            {
                Entered.Set();
                Assert.True(Release.Wait(TimeSpan.FromSeconds(60)));
            }

            int n = (int)Math.Max(0, Math.Min(buffer.Length, Length - at));
            _data.AsSpan((int)at, n).CopyTo(buffer);
            Position = at + n;
            return n;
        }
    }
}
