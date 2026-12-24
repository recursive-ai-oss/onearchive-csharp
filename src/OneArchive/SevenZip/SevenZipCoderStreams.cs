using System.Buffers;
using RecursiveAI.OneCompress;
using RecursiveAI.OneCompress.Filters;

namespace RecursiveAI.OneArchive.SevenZip;

/// <summary>Delegate shape of the tier-2 decoders' <c>Decompress</c> (<c>LzmaDecoder</c>, <c>Lzma2Decoder</c>).</summary>
internal delegate OperationStatus StepDecode(ReadOnlySpan<byte> source, Span<byte> destination, out int consumed, out int written);

/// <summary>Reads a bare codec stream (no container) through a tier-2 decoder: LZMA and LZMA2 as 7z stores them.</summary>
internal sealed class SevenZipDecoderStream(Stream input, StepDecode decode, Action finish, long errorOffset) : Stream, IPoolUser
{
    private PoolUse _pool;

    ref PoolUse IPoolUser.Pool => ref _pool;

    private byte[]? _in = ArrayPool<byte>.Shared.Rent(64 * 1024);
    private int _pos;
    private int _end;
    private bool _eof;
    private bool _done;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        byte[]? chunk = _in;
        if (_done || buffer.IsEmpty || chunk is null)
        {
            return 0;
        }

        using var hold = PoolUse.Hold(this);
        while (true)
        {
            OperationStatus status = decode(chunk.AsSpan(_pos, _end - _pos), buffer, out int consumed, out int written);
            _pos += consumed;
            if (written > 0)
            {
                return written;
            }

            if (status == OperationStatus.Done)
            {
                _done = true;
                return 0;
            }

            if (status == OperationStatus.DestinationTooSmall)
            {
                continue;
            }

            // NeedMoreData: refill, or report a stream that ended inside the data.
            if (_pos == _end)
            {
                _pos = _end = 0;
            }

            if (_eof)
            {
                finish();
                throw new CompressionFormatException(SevenZipFormat.Name, errorOffset, "the end of the compressed stream; the packed data ended early", true);
            }

            if (_end == chunk.Length)
            {
                System.Buffer.BlockCopy(chunk, _pos, chunk, 0, _end - _pos);
                _end -= _pos;
                _pos = 0;
            }

            int n = input.Read(chunk, _end, chunk.Length - _end);
            if (n == 0)
            {
                _eof = true;
            }

            _end += n;
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            PoolUse.Drop(ref _in, _pool.Retire());

            input.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Applies a branch/call/jump filter while reading (xz format spec 5.3.2; 7z uses the same transforms).</summary>
internal sealed class SevenZipBranchStream(Stream input, BranchFilter filter) : Stream, IPoolUser
{
    private PoolUse _pool;

    ref PoolUse IPoolUser.Pool => ref _pool;

    private byte[]? _buf = ArrayPool<byte>.Shared.Rent(64 * 1024);
    private int _pos;
    private int _ready;
    private int _filled;
    private bool _eof;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        byte[]? chunk = _buf;
        if (buffer.IsEmpty || chunk is null)
        {
            return 0;
        }

        using var hold = PoolUse.Hold(this);
        while (_pos == _ready)
        {
            if (_eof)
            {
                return 0;
            }

            // Keep the bytes the filter has not judged yet, then top the buffer up.
            int tail = _filled - _ready;
            System.Buffer.BlockCopy(chunk, _ready, chunk, 0, tail);
            _pos = _ready = 0;
            _filled = tail;
            int n = input.Read(chunk, _filled, chunk.Length - _filled);
            if (n == 0)
            {
                _eof = true;
                _ready = _filled; // What cannot start an instruction at the very end stays as it is.
            }
            else
            {
                _filled += n;
                _ready = filter.Convert(chunk.AsSpan(0, _filled));
            }
        }

        int take = Math.Min(buffer.Length, _ready - _pos);
        chunk.AsSpan(_pos, take).CopyTo(buffer);
        _pos += take;
        return take;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            PoolUse.Drop(ref _buf, _pool.Retire());

            input.Dispose();
        }

        base.Dispose(disposing);
    }
}

/// <summary>Undoes the Delta filter while reading.</summary>
internal sealed class SevenZipDeltaStream(Stream input, DeltaFilter filter) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        int n = input.Read(buffer);
        filter.Convert(buffer[..n]);
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            input.Dispose();
        }

        base.Dispose(disposing);
    }
}
