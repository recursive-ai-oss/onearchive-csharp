using System.Buffers;
using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Zip;
using RecursiveAI.OneCompress.Filters;
using RecursiveAI.OneCompress.Tests;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>The archive streams keep a pooled buffer out of the pool while a call on them may still be using it.</summary>
public class PooledBufferTests
{
    public static TheoryData<string> Readers => new() { "7z decoder", "7z branch", "7z aes" };

    public static TheoryData<string> Writers => new() { "7z encoder", "7z filter", "7z aes", "zip aes" };

    private static Stream Reader(string kind, Stream inner) => kind switch
    {
        "7z decoder" => new SevenZipDecoderStream(inner, Pass, () => { }, 0),
        "7z branch" => new SevenZipBranchStream(inner, new BranchFilter(BranchArchitecture.X86)),
        _ => new SevenZipAesDecryptStream(inner, new byte[32], new byte[16], 0),
    };

    private static Stream Writer(string kind, Stream inner) => kind switch
    {
        "7z encoder" => new EncodeStepStream(inner, Copy, 0),
        "7z filter" => new FilterEncodeStream(inner, new BranchFilter(BranchArchitecture.X86, 0, encode: true), null),
        "7z aes" => new SevenZipAesEncryptStream(inner, new byte[32], new byte[16]),
        _ => new ZipAesEncryptStream(inner, "fake-password-1".AsMemory(), 32, null),
    };

    private static System.Buffers.OperationStatus Pass(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written)
    {
        consumed = written = Math.Min(source.Length, destination.Length);
        source[..written].CopyTo(destination);
        return written == 0 ? System.Buffers.OperationStatus.NeedMoreData : System.Buffers.OperationStatus.Done;
    }

    private static System.Buffers.OperationStatus Copy(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written, bool isFinalBlock)
    {
        consumed = written = Math.Min(source.Length, destination.Length);
        source[..written].CopyTo(destination);
        return consumed < source.Length ? System.Buffers.OperationStatus.DestinationTooSmall : System.Buffers.OperationStatus.Done;
    }

    [Theory]
    [MemberData(nameof(Readers))]
    public void DisposeWhileAnotherThreadReads(string kind)
    {
        var inner = new HeldStream { BlockCalls = true };
        Stream stream = Reader(kind, inner);
        var thread = new Thread(() => Record.Exception(() => stream.ReadByte()));
        thread.Start();
        inner.WaitForCall();
        stream.Dispose();
        inner.AssertNotInPool();
        inner.Release();
        thread.Join();
    }

    [Theory]
    [MemberData(nameof(Writers))]
    public async Task DisposeWithAWritePending(string kind)
    {
        var inner = new HeldStream();
        Stream stream = Writer(kind, inner);
        Task write = Task.CompletedTask;
        write = stream.WriteAsync(new byte[1 << 17], TestContext.Current.CancellationToken).AsTask();
        if (kind == "7z aes")
        {
            // This one writes synchronously, from the base stream's worker thread.
            await write.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            return;
        }

        Assert.False(write.IsCompleted);
        stream.Dispose();
        if (kind != "zip aes")
        {
            inner.AssertNotInPool();
        }
        else
        {
            // The salt goes out first, from its own array.
            inner.Release();
        }

        inner.Release();
        await Record.ExceptionAsync(() => write);
    }

    [Fact]
    public void SevenZipAesDisposeWhileAnotherThreadWrites()
    {
        var inner = new HeldStream { BlockCalls = true };
        var stream = new SevenZipAesEncryptStream(inner, new byte[32], new byte[16]);
        var thread = new Thread(() => Record.Exception(() => stream.Write(new byte[1 << 17])));
        thread.Start();
        inner.WaitForCall();
        stream.Dispose();
        inner.Release();
        thread.Join();
        Assert.Equal(2, inner.Writes);
    }

    [Fact]
    public async Task ZipReaderDisposedWithAReadPending()
    {
        var zip = new MemoryStream();
        using (var writer = new ZipWriter(zip, new ZipWriterOptions { Method = ZipMethod.Store }, leaveOpen: true))
        {
            writer.WriteEntry(new ArchiveEntry { Name = "a", Size = 200_000 }, new byte[200_000]);
        }

        var gate = new GateStream(zip.ToArray());
        using var reader = new ZipReader(gate);
        Assert.NotNull(reader.GetNextEntry());
        Stream entry = reader.OpenEntryStream();
        gate.Held = true;
        byte[] destination = new byte[100_000];
        Task<int> read = Task.CompletedTask.ContinueWith(_ => 0, TestContext.Current.CancellationToken);
        for (int i = 0; i < 10; i++)
        {
            read = entry.ReadAsync(destination, TestContext.Current.CancellationToken).AsTask();
            if (!read.IsCompleted)
            {
                break;
            }
        }

        Assert.False(read.IsCompleted);
        reader.Dispose();
        byte[] rented = ArrayPool<byte>.Shared.Rent(64 * 1024);
        Assert.NotSame(gate.Seen, rented);
        ArrayPool<byte>.Shared.Return(rented);
        gate.Release.SetResult();
        await Record.ExceptionAsync(() => read);
    }

    private sealed class GateStream(byte[] data) : MemoryStream(data)
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Held { get; set; }

        public byte[]? Seen { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Held)
            {
                System.Runtime.InteropServices.MemoryMarshal.TryGetArray<byte>(buffer, out ArraySegment<byte> segment);
                Seen = segment.Array;
                await Release.Task;
            }

            return base.Read(buffer.Span);
        }
    }
}
