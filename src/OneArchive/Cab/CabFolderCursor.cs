using System.Buffers;
using System.Buffers.Binary;
using RecursiveAI.OneArchive.Internal;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Cab;

/// <summary>
/// The cabinet checksum of [MS-CAB] 3.1: the XOR of the little-endian 32-bit words, the last partial word read backwards. A data block's
/// checksum covers its data, then cbData, cbUncomp and the data reserve ([MS-CAB] 2.4). Some tools leave the reserve out, so
/// either form is accepted.
/// </summary>
internal static class CabChecksum
{
    public static uint Compute(ReadOnlySpan<byte> data, uint seed)
    {
        uint c = seed;
        int i = 0;
        for (; i + 4 <= data.Length; i += 4)
        {
            c ^= BinaryPrimitives.ReadUInt32LittleEndian(data[i..]);
        }

        // The remainder bytes, last byte lowest: ab[n-1] | ab[n-2] << 8 | ab[n-3] << 16.
        switch (data.Length - i)
        {
            case 3:
                c ^= (uint)(data[i] << 16 | data[i + 1] << 8 | data[i + 2]);
                break;
            case 2:
                c ^= (uint)(data[i] << 8 | data[i + 1]);
                break;
            case 1:
                c ^= data[i];
                break;
        }

        return c;
    }
}

/// <summary>
/// Decodes one folder's data blocks in order ([MS-CAB] 2.4). MSZIP and LZX carry history from block to block, so the cursor only
/// moves forward; asking for an earlier position starts the folder again.
/// </summary>
internal sealed class CabFolderCursor(Stream file, long origin, long fileLength, CabHeader header, CabFolder folder, bool verify, ExpansionMeter meter, FolderFailures failures) : IDisposable
{
    private const int HistorySize = 32768;

    // The buffers follow the sizes of the blocks met: a folder of one small block costs little.
    private byte[] _out = [];
    private byte[] _compressed = [];
    private CabBlockDecoder? _decoder;
    private int _block;
    private long _nextOffset = folder.DataOffset;
    private int _outPos;
    private int _outLength;

    // One read at a time: a read that is still running when its stream is closed goes on using the decoder, and the reader must
    // neither give that decoder to another stream nor free what it holds.
    private int _busy;

    public bool IsBusy => Volatile.Read(ref _busy) != 0;

    public bool TryEnter() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;

    public void Exit() => Volatile.Write(ref _busy, 0);

    /// <summary>Gets the number of uncompressed bytes of the folder that have been read.</summary>
    public long Position { get; private set; }

    /// <summary>Raises the folder's earlier error for a file that starts at <paramref name="start"/>, at or after the damage.</summary>
    public void ThrowIfBehindDamage(long start) => failures.ThrowIfBehind(folder.Index, start);

    public int Read(Span<byte> buffer)
    {
        try
        {
            if (_outPos == _outLength && !LoadBlock())
            {
                return 0;
            }

            int n = Math.Min(buffer.Length, _outLength - _outPos);
            _out.AsSpan(_outPos, n).CopyTo(buffer);
            _outPos += n;
            Position += n;
            return n;
        }
        catch (Exception ex)
        {
            // Blocks are decoded whole, so the damage is in the block that starts here: a file that starts here or later
            // gets nothing.
            failures.Record(folder.Index, Position, ex);

            // A decoder that failed cannot go on; the next use starts the folder again from its beginning.
            Restart();
            throw;
        }
    }

    public void SkipTo(long target)
    {
        if (target < Position)
        {
            Restart();
        }

        byte[] scratch = ArrayPool<byte>.Shared.Rent(CabReader.MaxBlockUncompressed);
        try
        {
            while (Position < target)
            {
                int want = (int)Math.Min(scratch.Length, target - Position);
                if (Read(scratch.AsSpan(0, want)) == 0)
                {
                    throw new CompressionFormatException(CabReader.Name, _nextOffset, $"the folder's data up to offset {target}; the folder ends after {Position} bytes", true);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    // A busy cursor is left to the garbage collector, with its decoder.
    public void Dispose()
    {
        if (TryEnter())
        {
            _decoder = null;
            Exit();
        }
    }

    private void Restart()
    {
        _block = 0;
        _nextOffset = folder.DataOffset;
        _outPos = _outLength = 0;
        Position = 0;
        _decoder = null;
    }

    private static CompressionFormatException Bad(long offset, string expected, bool truncated = false) => new(CabReader.Name, offset, expected, truncated);

    private bool LoadBlock()
    {
        if (_block >= folder.BlockCount)
        {
            return false;
        }

        // CFDATA: csum (4), cbData (2), cbUncomp (2), the data reserve, then cbData bytes.
        long at = _nextOffset;
        int headerLength = 8 + header.DataReserveSize;
        if (at + headerLength > fileLength)
        {
            throw Bad(fileLength, $"the header of data block {_block} of folder {folder.Index} (offset {at})", true);
        }

        Span<byte> h = stackalloc byte[8 + 255];
        h = h[..headerLength];
        ReadAt(at, h);
        uint csum = BinaryPrimitives.ReadUInt32LittleEndian(h);
        int compressedLength = BinaryPrimitives.ReadUInt16LittleEndian(h[4..]);
        int uncompressedLength = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);
        if (uncompressedLength == 0)
        {
            throw new ArchiveUnsupportedException(CabReader.Name, $"data block {_block} of folder {folder.Index} continues in the next cabinet; blocks that span cabinets cannot be read from one cabinet");
        }

        if (uncompressedLength > CabReader.MaxBlockUncompressed)
        {
            throw Bad(at + 6, $"an uncompressed block size of at most {CabReader.MaxBlockUncompressed} (found {uncompressedLength})");
        }

        long dataAt = at + headerLength;
        if (dataAt + compressedLength > fileLength)
        {
            throw Bad(fileLength, $"{compressedLength} bytes of data for block {_block} of folder {folder.Index} at offset {dataAt}", true);
        }

        byte[] data = Fit(ref _compressed, compressedLength, ushort.MaxValue);
        ReadAt(dataAt, data.AsSpan(0, compressedLength));
        if (verify && csum != 0)
        {
            uint dataSum = CabChecksum.Compute(data.AsSpan(0, compressedLength), 0);
            uint computed = CabChecksum.Compute(h[4..], dataSum);
            if (computed != csum && (header.DataReserveSize == 0 || CabChecksum.Compute(h.Slice(4, 4), dataSum) != csum))
            {
                throw Bad(at, $"checksum {csum:X8} for data block {_block} of folder {folder.Index}; the data gives {computed:X8}");
            }
        }

        meter.AddCompressed(headerLength + compressedLength);
        Span<byte> output = Fit(ref _out, uncompressedLength, CabReader.MaxBlockUncompressed).AsSpan(0, uncompressedLength);
        bool last = _block == folder.BlockCount - 1;
        switch (folder.Compression)
        {
            case CabCompression.None:
                if (compressedLength != uncompressedLength)
                {
                    throw Bad(at + 4, $"equal compressed and uncompressed sizes in a stored block (found {compressedLength} and {uncompressedLength})");
                }

                data.AsSpan(0, compressedLength).CopyTo(output);
                break;
            case CabCompression.MsZip:
                _decoder ??= CodecRegistry.Require(CodecId.Deflate, CabReader.Name, "MSZIP folders").CreateCabDecoder(folder.WindowBits);
                _decoder.Decode(data.AsSpan(0, compressedLength), output, dataAt);
                break;
            case CabCompression.Lzx:
                if (!last && uncompressedLength != CabReader.MaxBlockUncompressed)
                {
                    throw Bad(at + 6, $"32768 uncompressed bytes in every LZX block but the last (found {uncompressedLength} in block {_block} of {folder.BlockCount})");
                }

                _decoder ??= CodecRegistry.Require(CodecId.Lzx, CabReader.Name, "LZX folders").CreateCabDecoder(folder.WindowBits);
                _decoder.Decode(data.AsSpan(0, compressedLength), output, dataAt);
                break;
            default:
                throw new ArchiveUnsupportedException(CabReader.Name, $"compression type 0x{folder.RawCompressionType:X4} (folder {folder.Index})");
        }

        meter.AddProduced(uncompressedLength);
        _block++;
        _nextOffset = dataAt + compressedLength;
        _outPos = 0;
        _outLength = uncompressedLength;
        return true;
    }

    private static byte[] Fit(ref byte[] buffer, int need, int most)
    {
        if (buffer.Length < need)
        {
            buffer = new byte[Math.Min(most, Math.Max(need, 2 * buffer.Length))];
        }

        return buffer;
    }

    private void ReadAt(long offset, Span<byte> destination)
    {
        using var gate = meter.SourceGate.EnterScope();
        file.Seek(origin + offset, SeekOrigin.Begin);
        int done = 0;
        while (done < destination.Length)
        {
            int n = file.Read(destination[done..]);
            if (n == 0)
            {
                throw FolderFailures.FromSource(Bad(offset + done, "more data; the cabinet ends early", true));
            }

            done += n;
        }
    }
}

/// <summary>The content of one entry: a window of its folder's uncompressed stream.</summary>
internal sealed class CabEntryStream(CabFolderCursor cursor, Action<CabFolderCursor>? release, CabEntry entry) : Stream, IPoolUser
{
    // Retired by Dispose. A read that has not returned by then keeps the cursor to itself.
    private PoolUse _pool;

    ref PoolUse IPoolUser.Pool => ref _pool;

    private long _pos;

    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length => entry.Size;

    public override long Position
    {
        get => _pos;
        set => Seek(value, SeekOrigin.Begin);
    }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        long left = entry.Size - _pos;
        if (left <= 0 || buffer.IsEmpty)
        {
            return 0;
        }

        if (buffer.Length > left)
        {
            buffer = buffer[..(int)left];
        }

        using var call = PoolUse.Hold(this);
        if (!cursor.TryEnter())
        {
            throw new InvalidOperationException("Another read on this reader is still running.");
        }

        try
        {
            cursor.ThrowIfBehindDamage(entry.FolderOffset);
            cursor.SkipTo(entry.FolderOffset + _pos);
            int n = cursor.Read(buffer);
            if (n == 0)
            {
                throw new CompressionFormatException(CabReader.Name, 0, $"{left} more bytes of '{entry.Name}'; the folder ended", true);
            }

            _pos += n;
            return n;
        }
        finally
        {
            cursor.Exit();
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _pos + offset,
            _ => entry.Size + offset,
        };
        if (target < 0 || target > entry.Size)
        {
            throw new ArgumentOutOfRangeException(nameof(offset));
        }

        _pos = target;
        return _pos;
    }

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        // Not handed back while a read is running, so that no other stream gets the decoder that read is in.
        if (disposing && _pool.Retire())
        {
            release?.Invoke(cursor);
        }

        base.Dispose(disposing);
    }
}
