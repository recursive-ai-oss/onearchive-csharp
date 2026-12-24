using System.Reflection;
using RecursiveAI.OneArchive.Cab;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>A folder decoder stays with an entry stream that was closed while one of its reads was still running.</summary>
public class CursorHandOnTests
{
    [Fact]
    public async Task ClosingACabEntryDuringItsReadDoesNotPassItsDecoderOn()
    {
        // A stored cabinet: one folder of one 1000-byte block, one file.
        var m = new MemoryStream();
        var w = new BinaryWriter(m);
        const int FilesAt = 36 + 8, DataAt = FilesAt + 18;
        w.Write("MSCF"u8); w.Write(0); w.Write(DataAt + 1008); w.Write(0); w.Write(FilesAt); w.Write(0);
        w.Write((byte)3); w.Write((byte)1); w.Write((ushort)1); w.Write((ushort)1); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0);
        w.Write(DataAt); w.Write((ushort)1); w.Write((ushort)0);
        w.Write(1000); w.Write(0); w.Write((ushort)0); w.Write((ushort)0x21); w.Write((ushort)0); w.Write((ushort)0x20); w.Write((byte)'a'); w.Write((byte)0);
        w.Write(0); w.Write((ushort)1000); w.Write((ushort)1000); w.Write(new byte[1000]);

        var source = new Gate(m.ToArray());
        using var reader = new CabReader(source);
        var entry = (CabEntry)reader.GetNextEntry()!;
        Stream first = reader.OpenEntryStream(entry);
        source.HoldAt = DataAt + 8;
        Task<int> pending = first.ReadAsync(new byte[1000], TestContext.Current.CancellationToken).AsTask();
        Assert.True(source.Entered.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        first.Dispose();
        using Stream second = reader.OpenEntryStream(entry);
        bool shared = ReferenceEquals(Cursor(first), Cursor(second));
        source.Release.Set();
        await pending;
        Assert.False(shared, "the second stream got the decoder that the first stream's read was still using");
    }

    private static object? Cursor(Stream s) =>
        s.GetType().GetFields(BindingFlags.NonPublic | BindingFlags.Instance).Single(f => f.Name.Contains("cursor")).GetValue(s);

    private sealed class Gate(byte[] data) : MemoryStream(data, false)
    {
        private readonly byte[] _data = data;

        public long HoldAt { get; set; } = -1;

        public ManualResetEventSlim Entered { get; } = new();

        public ManualResetEventSlim Release { get; } = new();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            long at = Position;
            if (at == HoldAt)
            {
                HoldAt = -1;
                Entered.Set();
                Release.Wait();
            }

            int n = (int)Math.Max(0, Math.Min(buffer.Length, Length - at));
            _data.AsSpan((int)at, n).CopyTo(buffer);
            Position = at + n;
            return n;
        }
    }
}
