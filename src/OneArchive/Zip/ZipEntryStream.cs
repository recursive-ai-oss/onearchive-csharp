using System.Buffers;
using System.Buffers.Binary;
using RecursiveAI.OneArchive.Internal;
using RecursiveAI.OneCompress;
using RecursiveAI.OneCompress.Checksums;

namespace RecursiveAI.OneArchive.Zip;

/// <summary>
/// A read buffer over the archive stream that tracks the archive offset of its next byte. In a seekable source each buffer
/// seeks before it reads, so several entry streams can share one file.
/// </summary>
internal sealed class ZipInputBuffer : IDisposable, IPoolUser
{
    private PoolUse _pool;

    ref PoolUse IPoolUser.Pool => ref _pool;

    public const int Size = 64 * 1024;

    private readonly Stream _stream;
    private readonly bool _seekable;
    private readonly long _origin;
    private byte[]? _buf;
    private int _start;
    private int _end;
    private long _fetchPos;      // archive offset of the next byte to read from the stream

    public ZipInputBuffer(Stream stream, long origin, long position)
    {
        _stream = stream;
        _seekable = stream.CanSeek;
        _origin = origin;
        _fetchPos = position;
        _buf = ArrayPool<byte>.Shared.Rent(Size);
    }

    /// <summary>Gets the archive offset of the first buffered byte.</summary>
    public long Offset => _fetchPos - (_end - _start);

    /// <summary>Gets or sets an archive offset that reading stops at, as if the input ended there.</summary>
    public long Fence { get; set; } = long.MaxValue;

    public int Available => (int)Math.Clamp(Fence - Offset, 0, _end - _start);

    /// <summary>Gets a value indicating whether <see cref="SeekTo"/> works.</summary>
    public bool CanSeek => _seekable;

    /// <summary>Drops the buffered bytes and continues reading at <paramref name="offset"/> (an archive offset). Only for seekable sources.</summary>
    public void SeekTo(long offset)
    {
        // _buf[0.._end] holds the bytes up to _fetchPos, consumed ones included: going back inside it reads nothing.
        long behind = _fetchPos - offset;
        if (behind >= 0 && behind <= _end)
        {
            _start = _end - (int)behind;
            return;
        }

        _start = _end = 0;
        _fetchPos = offset;
    }

    public ReadOnlySpan<byte> Span => _buf.AsSpan(_start, Available);

    public void Consume(int n) => _start += n;

    /// <summary>Reads more input after the buffered bytes. Returns false at the end of the stream.</summary>
    public async ValueTask<bool> FillAsync(bool async, CancellationToken ct)
    {
        byte[] buf = _buf ?? throw new ObjectDisposedException(nameof(ZipInputBuffer));
        using var hold = PoolUse.Hold(this);
        if (_fetchPos >= Fence)
        {
            return false;
        }

        // Consumed bytes are dropped only when room runs short: SeekTo can go back to them until then.
        if (_start > 0 && buf.Length - _end < buf.Length / 4)
        {
            Buffer.BlockCopy(buf, _start, buf, 0, _end - _start);
            _end -= _start;
            _start = 0;
        }

        if (_end == buf.Length)
        {
            return true; // full: the caller has unconsumed bytes to work on
        }

        if (_seekable && _stream.Position != _origin + _fetchPos)
        {
            _stream.Seek(_origin + _fetchPos, SeekOrigin.Begin);
        }

        int n = async
            ? await _stream.ReadAsync(buf.AsMemory(_end), ct).ConfigureAwait(false)
            : _stream.Read(buf, _end, buf.Length - _end);
        _end += n;
        _fetchPos += n;
        return n > 0;
    }

    /// <summary>Makes at least <paramref name="n"/> (at most <see cref="Size"/>) bytes available if the stream has them.</summary>
    public async ValueTask<bool> EnsureAsync(int n, bool async, CancellationToken ct)
    {
        while (Available < n)
        {
            if (!await FillAsync(async, ct).ConfigureAwait(false))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Copies the next <paramref name="dest"/>.Length bytes out. Returns false when the stream ends first.</summary>
    public async ValueTask<bool> ReadExactAsync(byte[] dest, bool async, CancellationToken ct)
    {
        int done = 0;
        while (done < dest.Length)
        {
            if (Available == 0 && !await FillAsync(async, ct).ConfigureAwait(false))
            {
                return false;
            }

            int n = Math.Min(Available, dest.Length - done);
            Span.Slice(0, n).CopyTo(dest.AsSpan(done));
            Consume(n);
            done += n;
        }

        return true;
    }

    /// <summary>Discards <paramref name="count"/> bytes. Returns false when the stream ends first.</summary>
    public async ValueTask<bool> SkipAsync(long count, bool async, CancellationToken ct)
    {
        while (count > 0)
        {
            if (Available == 0)
            {
                if (_seekable && count > Size)
                {
                    // No need to read what is skipped; the next fill seeks. The end is checked by the next read.
                    _fetchPos += count;
                    _start = _end = 0;
                    return _fetchPos <= _stream.Length - _origin;
                }

                if (!await FillAsync(async, ct).ConfigureAwait(false))
                {
                    return false;
                }
            }

            int n = (int)Math.Min(Available, count);
            Consume(n);
            count -= n;
        }

        return true;
    }

    // While a call holds the buffer it stays where it is, unreturned, so that the call never reads someone else's bytes.
    public void Dispose()
    {
        if (_pool.Retire())
        {
            PoolUse.Drop(ref _buf, alone: true);
        }
    }
}

/// <summary>
/// The content of one zip entry: decodes the entry's data as it is read, checks the declared size and CRC-32, meters the
/// expansion, and, for an entry read forward-only, consumes the data descriptor so that the reader finds the next header.
/// </summary>
internal sealed class ZipEntryStream : Stream, IPoolUser
{
    private PoolUse _pool;

    ref PoolUse IPoolUser.Pool => ref _pool;

    private readonly ZipInputBuffer _input;
    private readonly bool _ownsInput;
    private readonly ZipMethod _method;
    private readonly long _size;             // declared uncompressed size, -1 when unknown
    private readonly uint _expectedCrc;
    private readonly bool _verify;
    private readonly bool _descriptor;       // read a data descriptor at the end
    private readonly bool _descriptorZip64;
    private readonly ExpansionMeter _meter;
    private readonly ZipReader _owner;
    private readonly ZipBlockDecoder? _decoder;     // null for stored entries
    private long _compRemaining;             // -1 when the compressed size is unknown (the decoder finds the end)
    private long _consumed;
    private long _produced;
    private Crc32 _crc;
    private bool _done;
    private bool _invalid;

    // Encrypted entries: the decryptor, a buffer of decrypted bytes the decoder has not consumed yet, and the ciphertext
    // still in the input. _compRemaining counts the decrypted bytes the decoder has yet to consume plus _cipherLeft.
    private readonly ZipDecryptor? _crypt;
    private readonly int _overhead;         // header and authentication code bytes around the data
    private byte[]? _plain;
    private int _pStart;
    private int _pEnd;
    private long _cipherLeft;
    private bool _cryptStarted;
    private bool _trailerDone;

    public ZipEntryStream(
        ZipInputBuffer input, bool ownsInput, ZipMethod method, long compressedSize, long size, uint crc, bool verify,
        bool descriptor, bool descriptorZip64, ExpansionMeter meter, ZipReader owner, ArchiveLimits limits, ZipDecryptor? crypt = null)
    {
        _input = input;
        _ownsInput = ownsInput;
        _method = method;
        _compRemaining = compressedSize;
        _size = size;
        _expectedCrc = crc;
        _verify = verify;
        _descriptor = descriptor;
        _descriptorZip64 = descriptorZip64;
        _meter = meter;
        _owner = owner;
        if (crypt is not null)
        {
            _crypt = crypt;
            _overhead = crypt.HeaderLength + crypt.TrailerLength;
            if (compressedSize < 0)
            {
                crypt.Dispose();
                throw new ArchiveUnsupportedException(ZipFormat.Name, "encrypted entries whose compressed size is only in a data descriptor (open a seekable stream)");
            }

            if (compressedSize < _overhead)
            {
                crypt.Dispose();
                throw ZipFormat.Bad(input.Offset, $"an encrypted entry of at least {_overhead} bytes (its header and authentication code), found {compressedSize}");
            }

            _compRemaining = _cipherLeft = compressedSize - _overhead;
            _plain = ArrayPool<byte>.Shared.Rent(ZipInputBuffer.Size);
        }

        switch (method)
        {
            case ZipMethod.Store:
                break;
            case ZipMethod.Deflate:
            case ZipMethod.Deflate64:
            case ZipMethod.BZip2:
            case ZipMethod.Zstd:
            case ZipMethod.Lzma:
            case ZipMethod.Xz:
            case ZipMethod.Ppmd:
                _decoder = CodecRegistry.Require(CodecOf(method), ZipFormat.Name, $"compression method {(int)method} ({ZipFormat.MethodName((int)method)})")
                    .CreateZipDecoder(size, _compRemaining, input.Offset, limits, owner.Spare);
                break;
            default:
                throw new ArchiveUnsupportedException(ZipFormat.Name, $"compression method {(int)method} ({ZipFormat.MethodName((int)method)})");
        }
    }

    private static CodecId CodecOf(ZipMethod method) => method switch
    {
        ZipMethod.Deflate => CodecId.Deflate,
        ZipMethod.Deflate64 => CodecId.Deflate64,
        ZipMethod.BZip2 => CodecId.BZip2,
        ZipMethod.Zstd => CodecId.Zstd,
        ZipMethod.Lzma => CodecId.Lzma,
        ZipMethod.Ppmd => CodecId.Ppmd,
        _ => CodecId.Xz,
    };

    public bool Completed => _done;

    // Recovery: asked, when the data is whole but no data descriptor matches it, whether to deliver the content anyway
    // (contentVerified: a CRC-32 that survived matches; truncated: the input ended inside the descriptor).
    public Func<bool, bool, long, bool>? AcceptBadDescriptor { get; set; }

    public void Invalidate()
    {
        _invalid = true;
        _decoder?.Release();
    }

    public override bool CanRead => !_invalid;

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

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Sync.Result(ReadCoreAsync(buffer.AsMemory(offset, count), false, default));
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        ReadCoreAsync(buffer, true, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
    {
        ValidateBufferArguments(buffer, offset, count);
        return ReadCoreAsync(buffer.AsMemory(offset, count), true, cancellationToken).AsTask();
    }

    private CompressionFormatException Truncated() =>
        ZipFormat.Bad(_input.Offset, "the entry's data (the archive ended inside it)", truncated: true);

    private void Account(Span<byte> data)
    {
        int n = data.Length;
        if (_verify)
        {
            _crc.Append(data);
        }

        _produced += n;
        if (_size >= 0)
        {
            if (_produced > _size)
            {
                throw ZipFormat.Bad(_input.Offset, $"entry data of the declared {_size} bytes (it decodes to more)");
            }
        }
        else
        {
            _owner.NoteUnannouncedBytes(n);
        }

        _meter.AddProduced(n);
    }

    private void AccountCompressed(int n)
    {
        _consumed += n;
        if (_compRemaining >= 0)
        {
            _compRemaining -= n;
        }

        _meter.AddCompressed(n);
    }

    private async ValueTask<int> ReadCoreAsync(Memory<byte> dest, bool async, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_invalid, this);
        if (dest.Length == 0 || _done)
        {
            return 0;
        }

        PoolUse.Call<ZipInputBuffer> input = PoolUse.Hold(_input);
        PoolUse.Call<ZipEntryStream> plain = default;
        try
        {
            if (_crypt is not null)
            {
                plain = PoolUse.Hold(this);
            }

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (_crypt is not null)
                {
                    if (!_cryptStarted)
                    {
                        await StartCryptAsync(async, ct).ConfigureAwait(false);
                    }

                    if (_pStart == _pEnd && _cipherLeft > 0)
                    {
                        await FillPlainAsync(async, ct).ConfigureAwait(false);
                    }
                }

                if (_method == ZipMethod.Store)
                {
                    if (_compRemaining == 0)
                    {
                        await FinishAsync(async, ct).ConfigureAwait(false);
                        return 0;
                    }

                    if (_crypt is null && _input.Available == 0 && !await _input.FillAsync(async, ct).ConfigureAwait(false))
                    {
                        throw Truncated();
                    }

                    int avail = _crypt is null ? _input.Available : _pEnd - _pStart;
                    int n = (int)Math.Min(Math.Min(dest.Length, avail), _compRemaining);
                    if (_crypt is null)
                    {
                        _input.Span[..n].CopyTo(dest.Span);
                        _input.Consume(n);
                    }
                    else
                    {
                        _plain.AsSpan(_pStart, n).CopyTo(dest.Span);
                        _pStart += n;
                    }

                    AccountCompressed(n);
                    Account(dest.Span[..n]);
                    if (_compRemaining == 0)
                    {
                        await FinishAsync(async, ct).ConfigureAwait(false);
                    }

                    return n;
                }

                int cap = dest.Length;
                if (_size >= 0 && _size - _produced + 1 < cap)
                {
                    cap = (int)(_size - _produced + 1);
                }

                ReadOnlySpan<byte> src = _crypt is null ? _input.Span : _plain.AsSpan(_pStart, _pEnd - _pStart);
                if (_compRemaining >= 0 && src.Length > _compRemaining)
                {
                    src = src[..(int)_compRemaining];
                }

                System.Buffers.OperationStatus status;
                int consumed, written;
                status = _decoder!.Decode(src, dest.Span[..cap], out consumed, out written);

                if (_crypt is null)
                {
                    _input.Consume(consumed);
                }
                else
                {
                    _pStart += consumed;
                }

                AccountCompressed(consumed);
                Account(dest.Span[..written]);

                if (status == System.Buffers.OperationStatus.Done)
                {
                    if (_compRemaining > 0)
                    {
                        if (!_decoder!.MultiFrame)
                        {
                            throw ZipFormat.Bad(_input.Offset, "the entry's compressed data to end with the compressed stream");
                        }

                        // zstd: another frame (or a skippable frame) follows within the entry.
                        if (written > 0)
                        {
                            return written;
                        }

                        continue;
                    }

                    await FinishAsync(async, ct).ConfigureAwait(false);
                    return written;
                }

                if (written > 0)
                {
                    return written;
                }

                if (status == System.Buffers.OperationStatus.NeedMoreData)
                {
                    if (_compRemaining == 0)
                    {
                        throw ZipFormat.Bad(_input.Offset, "the end of the compressed stream (the entry's data ended inside it)", truncated: true);
                    }

                    if (consumed == 0 && src.Length > 0)
                    {
                        throw ZipFormat.Bad(_input.Offset, "progress in the compressed stream");
                    }

                    if (_crypt is not null)
                    {
                        if (_cipherLeft == 0)
                        {
                            throw Truncated();
                        }

                        await FillPlainAsync(async, ct).ConfigureAwait(false);
                    }
                    else if (_input.Available == 0 && !await _input.FillAsync(async, ct).ConfigureAwait(false))
                    {
                        throw Truncated();
                    }
                }
                else if (consumed == 0)
                {
                    throw ZipFormat.Bad(_input.Offset, "progress in the compressed stream");
                }
            }
        }
        finally
        {
            plain.Dispose();
            input.Dispose();
            if (_done)
            {
                ReleaseCrypt();
                if (_ownsInput)
                {
                    _input.Dispose();
                }
            }
        }
    }

    private async ValueTask FinishAsync(bool async, CancellationToken ct)
    {
        if (_done)
        {
            return;
        }

        if (_crypt is not null)
        {
            await StartCryptAsync(async, ct).ConfigureAwait(false);
            await ReadTrailerAsync(async, ct).ConfigureAwait(false);
        }

        if (_size >= 0 && _produced != _size)
        {
            throw ZipFormat.Bad(_input.Offset, $"entry data of the declared {_size} bytes, but it decodes to {_produced}");
        }

        if (_descriptor)
        {
            await ReadDescriptorAsync(async, ct).ConfigureAwait(false);
        }
        else if (_verify && _crc.GetCurrentValue() != _expectedCrc)
        {
            throw ZipFormat.Bad(_input.Offset, $"entry data with CRC-32 0x{_expectedCrc:X8}, found 0x{_crc.GetCurrentValue():X8}");
        }

        _done = true;
    }

    // APPNOTE 4.3.9: crc-32, compressed size, uncompressed size, with an optional leading signature; the sizes are 8
    // bytes when the local header has a zip64 field. Writers differ, so every layout is tried against the values we
    // know from decoding; the one that matches is the descriptor.
    private async ValueTask ReadDescriptorAsync(bool async, CancellationToken ct)
    {
        await _input.EnsureAsync(24, async, ct).ConfigureAwait(false);
        ReadOnlySpan<byte> d = _input.Span;
        uint crc = _crc.GetCurrentValue();
        (bool sig, bool wide)[] layouts = _descriptorZip64
            ? [(true, true), (false, true), (true, false), (false, false)]
            : [(true, false), (false, false), (true, true), (false, true)];
        foreach ((bool sig, bool wide) in layouts)
        {
            int p = 0;
            if (sig)
            {
                if (d.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(d) != ZipFormat.DescriptorSignature)
                {
                    continue;
                }

                p = 4;
            }

            int len = p + 4 + (wide ? 16 : 8);
            if (d.Length < len)
            {
                continue;
            }

            uint c = BinaryPrimitives.ReadUInt32LittleEndian(d[p..]);
            ulong comp = wide ? BinaryPrimitives.ReadUInt64LittleEndian(d[(p + 4)..]) : BinaryPrimitives.ReadUInt32LittleEndian(d[(p + 4)..]);
            ulong size = wide ? BinaryPrimitives.ReadUInt64LittleEndian(d[(p + 12)..]) : BinaryPrimitives.ReadUInt32LittleEndian(d[(p + 8)..]);
            bool matches = comp == (ulong)(_consumed + _overhead) && size == (ulong)_produced && (!_verify || c == crc);
            if (matches || (!_verify && sig))
            {
                _input.Consume(len);
                return;
            }
        }

        if (AcceptBadDescriptor is null || !AcceptDamagedDescriptor(d, crc))
        {
            throw ZipFormat.Bad(_input.Offset, $"a data descriptor with CRC-32 0x{crc:X8}, compressed size {_consumed + _overhead} and size {_produced}");
        }
    }

    // The compressed data ended by itself (or at the size the local header gives), so the content is whole unless its CRC-32
    // says otherwise. A CRC-32 that is there and disagrees is never accepted. The input holds less than 24 bytes only at
    // its end, so a descriptor shorter than its layout was cut off.
    private bool AcceptDamagedDescriptor(ReadOnlySpan<byte> d, uint crc)
    {
        Span<byte> signature = stackalloc byte[4];
        Span<byte> expected = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(signature, ZipFormat.DescriptorSignature);
        BinaryPrimitives.WriteUInt32LittleEndian(expected, crc);
        bool signed = d.Length >= 4 ? d[..4].SequenceEqual(signature) : signature.StartsWith(d);
        int length = (signed ? 4 : 0) + (_descriptorZip64 ? 20 : 12);
        bool truncated = d.Length < length;
        ReadOnlySpan<byte> field = signed ? d[Math.Min(4, d.Length)..] : d;
        bool verified = _verify && field.Length >= 4 && field[..4].SequenceEqual(expected);

        if (!verified && _verify && FindShiftedDescriptor(d, crc))
        {
            return AcceptBadDescriptor!(true, false, _input.Offset);
        }

        // Without the whole CRC-32, only a cut explains the mismatch, and what is left of the field has to agree.
        if (!verified && !(truncated && field.Length < 4 && expected.StartsWith(field)))
        {
            return false;
        }

        if (!AcceptBadDescriptor!(verified, truncated, _input.Offset))
        {
            return false;
        }

        // What is left of a cut descriptor is the end of the input; a damaged one is passed over by the search for a header.
        if (truncated)
        {
            _input.Consume(d.Length);
        }

        return true;
    }

    // A byte lost from, added to or changed in the signature moves the fields or hides that they are signed. CRC-32 and
    // both sizes agreeing a few bytes further on still identify the descriptor of this entry's content.
    private bool FindShiftedDescriptor(ReadOnlySpan<byte> d, uint crc)
    {
        int size = _descriptorZip64 ? 8 : 4;
        for (int p = 1; p <= 5 && p + 4 + (2 * size) <= d.Length; p++)
        {
            ReadOnlySpan<byte> f = d[p..];
            ulong comp = size == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(f[4..]) : BinaryPrimitives.ReadUInt32LittleEndian(f[4..]);
            ulong length = size == 8 ? BinaryPrimitives.ReadUInt64LittleEndian(f[12..]) : BinaryPrimitives.ReadUInt32LittleEndian(f[8..]);
            if (BinaryPrimitives.ReadUInt32LittleEndian(f) == crc && comp == (ulong)(_consumed + _overhead) && length == (ulong)_produced)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Moves the input to the end of the entry without delivering its content.</summary>
    public async ValueTask DrainAsync(bool async, CancellationToken ct)
    {
        if (_done)
        {
            return;
        }

        if (!_descriptor && _compRemaining >= 0)
        {
            // Encrypted: skip what is still in the input, the header and authentication code included, unread.
            long skip = _crypt is null ? _compRemaining : _cipherLeft + (_cryptStarted ? 0 : _crypt.HeaderLength) + (_trailerDone ? 0 : _crypt.TrailerLength);
            if (!await _input.SkipAsync(skip, async, ct).ConfigureAwait(false))
            {
                throw Truncated();
            }

            _meter.AddCompressed(_compRemaining);
            _compRemaining = 0;
            _cipherLeft = 0;
            _done = true;
            ReleaseCrypt();
            return;
        }

        byte[] scratch = ArrayPool<byte>.Shared.Rent(32 * 1024);
        try
        {
            while (await ReadCoreAsync(scratch, async, ct).ConfigureAwait(false) > 0)
            {
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private async ValueTask StartCryptAsync(bool async, CancellationToken ct)
    {
        if (_cryptStarted)
        {
            return;
        }

        int length = _crypt!.HeaderLength;
        if (!await _input.EnsureAsync(length, async, ct).ConfigureAwait(false))
        {
            throw Truncated();
        }

        _crypt.Start(_input.Span[..length]);
        _input.Consume(length);
        _cryptStarted = true;
    }

    // Pulls more ciphertext from the input into the plain buffer and decrypts it there.
    private async ValueTask FillPlainAsync(bool async, CancellationToken ct)
    {
        byte[] plain = _plain!;
        if (_pStart == _pEnd)
        {
            _pStart = _pEnd = 0;
        }
        else if (_pStart > 0)
        {
            Buffer.BlockCopy(plain, _pStart, plain, 0, _pEnd - _pStart);
            _pEnd -= _pStart;
            _pStart = 0;
        }

        if (_pEnd == plain.Length || _cipherLeft == 0)
        {
            return;
        }

        if (_input.Available == 0 && !await _input.FillAsync(async, ct).ConfigureAwait(false))
        {
            throw Truncated();
        }

        int n = (int)Math.Min(Math.Min(_input.Available, plain.Length - _pEnd), _cipherLeft);
        _input.Span[..n].CopyTo(plain.AsSpan(_pEnd));
        _input.Consume(n);
        _crypt!.Decrypt(plain.AsSpan(_pEnd, n));
        _pEnd += n;
        _cipherLeft -= n;
    }

    // The authentication code follows the last byte of data. It is checked when the data has been delivered, so a reader
    // sees decrypted bytes before the code is known to match; an altered entry ends in a CompressionFormatException.
    private async ValueTask ReadTrailerAsync(bool async, CancellationToken ct)
    {
        int length = _crypt!.TrailerLength;
        if (_trailerDone || length == 0)
        {
            _trailerDone = true;
            return;
        }

        if (!await _input.EnsureAsync(length, async, ct).ConfigureAwait(false))
        {
            throw Truncated();
        }

        if (!_crypt.Verify(_input.Span[..length]))
        {
            throw ZipFormat.Bad(_input.Offset, "an authentication code that matches the encrypted data (the data was altered or damaged)");
        }

        _input.Consume(length);
        _trailerDone = true;
    }

    private void ReleaseCrypt()
    {
        bool alone = _pool.Retire();
        _crypt?.Dispose();
        if (_plain is { } p)
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(p);
            PoolUse.Drop(ref _plain, alone);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            ReleaseCrypt();
        }

        // A forward-only entry stays readable after this (the reader may still have to decode to its end), until the reader moves on.
        if (disposing && _ownsInput)
        {
            _decoder?.Release();
            _input.Dispose();
        }

        base.Dispose(disposing);
    }
}
