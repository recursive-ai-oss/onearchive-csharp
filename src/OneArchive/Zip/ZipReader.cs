using System.Buffers.Binary;
using RecursiveAI.OneArchive.Internal;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Zip;

/// <summary>
/// Reads zip archives (PKWARE APPNOTE 6.3.10): zip64, data descriptors, UTF-8 and code page 437 names, Unicode path,
/// extended timestamp and NTFS time fields, Unix modes and symbolic links. Entries with the methods store, deflate and
/// zstd (93) can be read; others are listed and raise <see cref="ArchiveUnsupportedException"/> when opened.
/// </summary>
/// <remarks>
/// <para>A seekable stream is read through its central directory, which is authoritative: the directory is read and
/// checked as a whole on the first call (entries that share or overlap local headers are rejected), a local header
/// that disagrees with its directory entry is an error, and entries can be opened in any order. A stream that cannot
/// seek (or <see cref="ZipReaderOptions.ForceStreaming"/>) is read forward through the local headers; then the central
/// directory is never read, symbolic links and Unix modes are not known, and an entry whose sizes follow its data
/// (bit 3) reports <see cref="ZipEntry.IsSizeKnown"/> false.</para>
/// <para>With <see cref="ZipReaderOptions.LazyDirectory"/> the directory is checked the same way but is not kept: entries are produced one at a
/// time and the reader's memory does not depend on how many there are.</para>
/// <para>With <see cref="ZipReaderOptions.Recovery"/> the reader resynchronises on damage instead of throwing, and lists what it skipped or found damaged in <see cref="Damage"/>.</para>
/// <para>Offsets in errors count bytes from where the reader started. Spanned (multi-disk) archives are not supported.
/// Entry streams are forward-only.</para>
/// </remarks>
public sealed partial class ZipReader : ArchiveReader
{
    private sealed class Rec
    {
        public ushort VersionMadeBy, VersionNeeded, Flags, Method, InternalAttributes, DosTime, DosDate;
        public uint Crc, ExternalAttributes;
        public long CompressedSize, Size, LocalOffset;
        public byte[] RawName = [], RawComment = [];
        public List<ZipExtraField> Extra = [];
        public string Name = string.Empty, Comment = string.Empty;
        public DateTimeOffset? Modified, Accessed, Changed;
        public bool Zip64, SizeKnown = true;
        public long Boundary;
    }

    private readonly Stream _stream;
    private readonly bool _leaveOpen;
    private readonly bool _seekable;
    private readonly long _origin;
    private readonly ZipReaderOptions _options;
    private readonly ExpansionMeter _meter;
    private bool _useDirectory;

    // Central directory mode.
    private List<ZipEntry>? _entries;
    private Dictionary<long, ZipEntry>? _byOffset;
    private int _next;
    private string _comment = string.Empty;
    private readonly object _token = new();
    private LazyDirectory? _lazy;

    // Forward-only mode.
    private ZipInputBuffer? _buf;
    private bool _ended;
    private bool _first = true;
    private ZipEntryStream? _entryStream;

    // Decoder memory that entries take turns with.
    internal SpareMemory Spare { get; } = new();
    private Rec? _currentRec;
    private bool _currentZip64Descriptor;
    private long _knownTotal;
    private long _unknownTotal;
    private bool _forwardRaw;
    private long _rawTotal;
    private bool _drained;

    // Set by Archive for a zip inside a compressed stream: at the end of the entries the rest of the stream is read, so
    // that the compression format verifies its check values and reports a truncated stream.
    internal bool DrainAtEnd { get; init; }

    /// <summary>Creates a reader over <paramref name="stream"/>, starting at its current position.</summary>
    /// <param name="stream">A readable stream of zip data. If it can seek, the central directory is used.</param>
    /// <param name="options">Reading options; <see langword="null"/> for the defaults.</param>
    /// <param name="leaveOpen">True to leave <paramref name="stream"/> open when the reader is disposed.</param>
    /// <exception cref="ArgumentException"><paramref name="stream"/> cannot be read.</exception>
    public ZipReader(Stream stream, ZipReaderOptions? options = null, bool leaveOpen = false)
        : base(ArchiveFormat.Zip, (options ?? ZipReaderOptions.Default).Limits)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanRead)
        {
            throw new ArgumentException("The stream must be readable.", nameof(stream));
        }

        _stream = stream;
        _leaveOpen = leaveOpen;
        _options = options ?? ZipReaderOptions.Default;
        _seekable = stream.CanSeek;
        _origin = _seekable ? stream.Position : 0;
        _useDirectory = _seekable && !_options.ForceStreaming;
        _meter = new ExpansionMeter(Limits, ZipFormat.Name);
    }

    /// <inheritdoc />
    protected override string FormatName => ZipFormat.Name;

    /// <inheritdoc />
    public override bool SupportsRandomAccess => _useDirectory;

    /// <summary>Gets the archive comment. Available after the first <see cref="GetNextEntry"/>; empty for forward-only reads, which never see the end record.</summary>
    public string ArchiveComment => _comment;

    /// <summary>Advances to the next entry, skipping the rest of the current one.</summary>
    /// <returns>The entry, or <see langword="null"/> at the end of the archive.</returns>
    /// <exception cref="CompressionFormatException">The archive is malformed or truncated.</exception>
    /// <exception cref="CompressionLimitException">A limit was exceeded.</exception>
    /// <exception cref="ArchiveUnsupportedException">The archive is spanned over several files.</exception>
    public new ZipEntry? GetNextEntry() => (ZipEntry?)base.GetNextEntry();

    /// <summary>Advances to the next entry, skipping the rest of the current one.</summary>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <returns>The entry, or <see langword="null"/> at the end of the archive.</returns>
    public new async ValueTask<ZipEntry?> GetNextEntryAsync(CancellationToken cancellationToken = default) =>
        (ZipEntry?)await base.GetNextEntryAsync(cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    /// <exception cref="ArchiveUnsupportedException">The entry is encrypted or uses a method that is not supported.</exception>
    public override Stream OpenEntryStream()
    {
        ThrowIfDisposed();
        ZipEntry entry = (ZipEntry?)CurrentEntry ?? throw new InvalidOperationException("There is no current entry; call GetNextEntry first.");
        if (_useDirectory)
        {
            return OpenDirectoryEntry(entry);
        }

        if (_forwardRaw)
        {
            throw new InvalidOperationException("The current entry was opened with OpenRawEntryStream.");
        }

        if (!_options.Recovery)
        {
            return _entryStream ??= BuildForwardStream(entry);
        }

        try
        {
            _entryStream ??= BuildForwardStream(entry);
        }
        catch (CompressionFormatException ex)
        {
            EntryFailed(entry, ex, forward: true);
            throw;
        }

        return _wrapper ??= Wrap(entry, _entryStream, forward: true);
    }

    /// <inheritdoc />
    public override Stream OpenEntryStream(ArchiveEntry entry)
    {
        ThrowIfDisposed();
        if (!_useDirectory)
        {
            throw new NotSupportedException("The zip stream is read forward-only, so entries can only be read in order.");
        }

        // The lazy mode keeps no table of entries: an entry is this reader's if it carries the reader's token, and every
        // field the open needs is on the entry itself.
        bool mine = entry is ZipEntry z
            && (_options.LazyDirectory
                ? ReferenceEquals(z.Owner, _token)
                : _byOffset is not null && _byOffset.TryGetValue(z.LocalHeaderOffset, out ZipEntry? known) && ReferenceEquals(known, z));
        if (!mine)
        {
            throw new ArgumentException("The entry was not read by this ZipReader.", nameof(entry));
        }

        return OpenDirectoryEntry((ZipEntry)entry);
    }

    private Stream OpenDirectoryEntry(ZipEntry entry)
    {
        if (!_options.Recovery)
        {
            return Sync.Result(OpenFromDirectoryAsync(entry, false, default));
        }

        try
        {
            return Wrap(entry, Sync.Result(OpenFromDirectoryAsync(entry, false, default)), forward: false);
        }
        catch (CompressionFormatException ex)
        {
            EntryFailed(entry, ex, forward: false);
            throw;
        }
    }

    /// <summary>
    /// Opens the entry's stored bytes exactly as the archive holds them: the compressed data, preceded and followed by the
    /// encryption header and authentication code if the entry is encrypted (the 12-byte traditional header, or the WinZip AES
    /// salt and password verifier with the 10-byte authentication code after the data). Nothing is decompressed, decrypted or
    /// checked against the CRC-32, whatever the method, so this also works for methods this library cannot decode and for
    /// encrypted entries without a password.
    /// </summary>
    /// <param name="entry">An entry this reader returned. With a seekable stream it may be any such entry; for a stream read forward-only it must be <see cref="ArchiveReader.CurrentEntry"/>, not yet opened.</param>
    /// <returns>A read-only stream of <see cref="ZipEntry.CompressedSize"/> bytes (the encryption overhead included). Disposing it does not close the archive.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The entry was not read by this reader, or (forward-only) is not the current entry.</exception>
    /// <exception cref="InvalidOperationException">Forward-only: the current entry was already opened.</exception>
    /// <exception cref="ArchiveUnsupportedException">Forward-only: the entry's sizes follow its data in a data descriptor (bit 3), so its length and CRC-32 are not known when it is listed; open a seekable stream.</exception>
    /// <exception cref="CompressionFormatException">The local header disagrees with the central directory, or the archive ends inside the data (reported when the stream is read).</exception>
    /// <exception cref="CompressionLimitException">The raw bytes opened so far would pass <see cref="ArchiveLimits.MaxTotalSize"/>.</exception>
    /// <remarks>
    /// The raw length of every entry opened counts against <see cref="ArchiveLimits.MaxTotalSize"/> (a running total kept by the reader, separate from the declared sizes that <see cref="GetNextEntry()"/> adds up).
    /// With <see cref="ZipReaderOptions.Recovery"/> a read error is not added to <see cref="Damage"/>.
    /// To copy the entry into another archive, build the header with <see cref="ZipRawEntry.FromEntry(ZipEntry)"/> and pass both to <see cref="ZipWriter.WriteRawEntry(ZipRawEntry, Stream)"/>.
    /// </remarks>
    public Stream OpenRawEntryStream(ZipEntry entry)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(entry);
        if (_useDirectory)
        {
            bool mine = _options.LazyDirectory
                ? ReferenceEquals(entry.Owner, _token)
                : _byOffset is not null && _byOffset.TryGetValue(entry.LocalHeaderOffset, out ZipEntry? known) && ReferenceEquals(known, entry);
            if (!mine)
            {
                throw new ArgumentException("The entry was not read by this ZipReader.", nameof(entry));
            }

            ChargeRaw(entry.CompressedSize);
            return Sync.Result(OpenFromDirectoryAsync(entry, false, default, raw: true));
        }

        if (!ReferenceEquals(entry, CurrentEntry) || _currentRec is not { } rec)
        {
            throw new ArgumentException("The zip stream is read forward-only, so only the current entry can be opened.", nameof(entry));
        }

        if (_entryStream is not null)
        {
            throw new InvalidOperationException("The current entry was already opened.");
        }

        if ((rec.Flags & ZipFormat.FlagDescriptor) != 0 || !rec.SizeKnown)
        {
            throw new ArchiveUnsupportedException(ZipFormat.Name, $"raw access to entry '{Printable(rec.Name)}' read forward-only: its sizes and CRC-32 follow the data in a data descriptor (open a seekable stream)");
        }

        ChargeRaw(rec.CompressedSize);
        _forwardRaw = true;
        return _entryStream = new ZipEntryStream(_buf!, false, ZipMethod.Store, rec.CompressedSize, rec.CompressedSize, 0, false, false, false, _meter, this, Limits);
    }

    private void ChargeRaw(long bytes)
    {
        if (bytes > Limits.MaxTotalSize - _rawTotal)
        {
            throw new CompressionLimitException(ZipFormat.Name, nameof(ArchiveLimits.MaxTotalSize), Limits.MaxTotalSize, _rawTotal + bytes, runningTotal: true);
        }

        _rawTotal += bytes;
    }

    internal void NoteUnannouncedBytes(int n)
    {
        _unknownTotal += n;
        if (_knownTotal + _unknownTotal > Limits.MaxTotalSize)
        {
            throw new CompressionLimitException(ZipFormat.Name, nameof(ArchiveLimits.MaxTotalSize), Limits.MaxTotalSize, _knownTotal + _unknownTotal, runningTotal: true);
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            _entryStream?.Invalidate();
            _buf?.Dispose();
            _lazy?.Buf.Dispose();
            ReleaseDirectory();
            if (!_leaveOpen)
            {
                _stream.Dispose();
            }
        }

        base.Dispose(disposing);
    }

    // A disposed reader cannot return or open entries; an enumerable that outlives it must not keep the directory alive.
    private void ReleaseDirectory()
    {
        _entries = null;
        _byOffset = null;
        _lazy = null;
        _currentRec = null;
    }

    /// <inheritdoc />
    protected override async ValueTask DisposeAsyncCore()
    {
        if (!IsDisposed)
        {
            _entryStream?.Invalidate();
            _buf?.Dispose();
            _lazy?.Buf.Dispose();
            ReleaseDirectory();
            if (!_leaveOpen)
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
        }

        await base.DisposeAsyncCore().ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override async ValueTask<ArchiveEntry?> ReadNextEntryAsync(bool async, CancellationToken cancellationToken)
    {
        if (_useDirectory)
        {
            if (_entries is null && _lazy is null)
            {
                try
                {
                    await LoadDirectoryAsync(async, cancellationToken).ConfigureAwait(false);
                    if (_options.Recovery && _lazy is null)
                    {
                        await VerifyLocalSignaturesAsync(async, cancellationToken).ConfigureAwait(false);
                    }
                }
                catch (CompressionFormatException ex) when (_options.Recovery)
                {
                    FallBackToForward(ex);
                }
            }

            if (_useDirectory)
            {
                if (_lazy is not null)
                {
                    return await ReadNextLazyAsync(async, cancellationToken).ConfigureAwait(false);
                }

                return _next < _entries!.Count ? _entries[_next++] : null;
            }
        }

        ArchiveEntry? next = await ReadNextForwardAsync(async, cancellationToken).ConfigureAwait(false);
        if (next is null && DrainAtEnd && !_drained)
        {
            // A call that was cancelled part way resumes on the next one.
            byte[] scratch = new byte[8192];
            while ((async ? await _stream.ReadAsync(scratch, cancellationToken).ConfigureAwait(false) : _stream.Read(scratch, 0, scratch.Length)) != 0)
            {
            }

            _drained = true;
        }

        return next;
    }

    // ---- entries from the central directory ----

    private async ValueTask ReadAtAsync(long position, byte[] dest, bool async, CancellationToken ct)
    {
        _stream.Seek(_origin + position, SeekOrigin.Begin);
        int got = async
            ? await _stream.ReadAtLeastAsync(dest, dest.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false)
            : _stream.ReadAtLeast(dest, dest.Length, throwOnEndOfStream: false);
        if (got < dest.Length)
        {
            throw ZipFormat.Bad(position + got, "more data (the archive ended early)", truncated: true);
        }
    }

    private async ValueTask LoadDirectoryAsync(bool async, CancellationToken ct)
    {
        long length = _stream.Length - _origin;
        if (length < ZipFormat.EndRecordSize)
        {
            throw ZipFormat.Bad(0, "an end of central directory record (the data is too short to be a zip archive)", truncated: true);
        }

        // APPNOTE 4.3.16: the end record is the last structure; only its comment (up to 65535 bytes) may follow it.
        int scan = (int)Math.Min(length, ZipFormat.EndRecordSize + 65535);
        long scanStart = length - scan;
        byte[] tail = new byte[scan];
        await ReadAtAsync(scanStart, tail, async, ct).ConfigureAwait(false);
        int found = -1;
        int fallback = -1;
        for (int i = scan - ZipFormat.EndRecordSize; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) != ZipFormat.EndSignature)
            {
                continue;
            }

            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20));
            if (i + ZipFormat.EndRecordSize + commentLength == scan)
            {
                found = i;
                break;
            }

            if (i + ZipFormat.EndRecordSize + commentLength < scan && fallback < 0)
            {
                fallback = i;
            }
        }

        if (found < 0)
        {
            found = fallback;
        }

        if (found < 0)
        {
            throw ZipFormat.Bad(0, "an end of central directory record (PK\\5\\6) in the last 65557 bytes; this is not a zip archive, or it is truncated");
        }

        long endPos = scanStart + found;
        ReadOnlySpan<byte> e = tail.AsSpan(found);
        uint disk = BinaryPrimitives.ReadUInt16LittleEndian(e[4..]);
        uint dirDisk = BinaryPrimitives.ReadUInt16LittleEndian(e[6..]);
        ulong entriesOnDisk = BinaryPrimitives.ReadUInt16LittleEndian(e[8..]);
        ulong total = BinaryPrimitives.ReadUInt16LittleEndian(e[10..]);
        ulong dirSize = BinaryPrimitives.ReadUInt32LittleEndian(e[12..]);
        ulong dirOffset = BinaryPrimitives.ReadUInt32LittleEndian(e[16..]);
        int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(e[20..]);
        // The end record has no encoding flag: take UTF-8 when the bytes are valid UTF-8, otherwise the legacy encoding.
        _comment = System.Text.Unicode.Utf8.IsValid(e.Slice(22, commentLen))
            ? System.Text.Encoding.UTF8.GetString(e.Slice(22, commentLen))
            : ZipFormat.DecodeName(e.Slice(22, commentLen), 0, default, _options.LegacyNameEncoding);

        // An entry count of 0xFFFF alone is not a marker: without a zip64 record it is a count (65535 entries, or more that
        // wrapped), and the directory's records are counted against it below.
        bool sentinel = disk == ZipFormat.Max16 || dirDisk == ZipFormat.Max16
            || dirSize == ZipFormat.Max32 || dirOffset == ZipFormat.Max32;
        long dirEnd = endPos;
        bool zip64 = false;
        if (endPos >= ZipFormat.Zip64LocatorSize)
        {
            byte[] loc = new byte[ZipFormat.Zip64LocatorSize];
            await ReadAtAsync(endPos - ZipFormat.Zip64LocatorSize, loc, async, ct).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(loc) == ZipFormat.Zip64LocatorSignature)
            {
                // APPNOTE 4.3.15: the locator names the disk and the offset of the zip64 end record.
                ulong recordOffset = BinaryPrimitives.ReadUInt64LittleEndian(loc.AsSpan(8));
                long recordPos = recordOffset <= (ulong)length ? (long)recordOffset : -1;
                byte[] rec = new byte[ZipFormat.Zip64EndRecordSize];
                bool ok = false;
                // The offset may be off by the length of data prepended to the archive; the record also sits right before the locator.
                foreach (long candidate in new[] { recordPos, endPos - ZipFormat.Zip64LocatorSize - ZipFormat.Zip64EndRecordSize })
                {
                    if (candidate >= 0 && candidate + ZipFormat.Zip64EndRecordSize <= length)
                    {
                        await ReadAtAsync(candidate, rec, async, ct).ConfigureAwait(false);
                        if (BinaryPrimitives.ReadUInt32LittleEndian(rec) == ZipFormat.Zip64EndSignature)
                        {
                            dirEnd = candidate;
                            ok = true;
                            break;
                        }
                    }
                }

                if (ok)
                {
                    // APPNOTE 4.3.14.
                    zip64 = true;
                    disk = BinaryPrimitives.ReadUInt32LittleEndian(rec.AsSpan(16));
                    dirDisk = BinaryPrimitives.ReadUInt32LittleEndian(rec.AsSpan(20));
                    entriesOnDisk = BinaryPrimitives.ReadUInt64LittleEndian(rec.AsSpan(24));
                    total = BinaryPrimitives.ReadUInt64LittleEndian(rec.AsSpan(32));
                    dirSize = BinaryPrimitives.ReadUInt64LittleEndian(rec.AsSpan(40));
                    dirOffset = BinaryPrimitives.ReadUInt64LittleEndian(rec.AsSpan(48));
                }
            }
        }

        if (sentinel && !zip64)
        {
            throw ZipFormat.Bad(endPos, "a zip64 end of central directory record and locator (the end record holds 0xFFFF/0xFFFFFFFF markers)");
        }

        if (disk != 0 || dirDisk != 0 || entriesOnDisk != total)
        {
            throw new ArchiveUnsupportedException(ZipFormat.Name, "archives spanned over several files");
        }

        if (total > (ulong)Limits.MaxEntryCount)
        {
            throw new CompressionLimitException(ZipFormat.Name, nameof(ArchiveLimits.MaxEntryCount), Limits.MaxEntryCount, total > long.MaxValue ? long.MaxValue : (long)total);
        }

        if (dirSize > (ulong)dirEnd || total > dirSize / ZipFormat.CentralHeaderSize)
        {
            throw ZipFormat.Bad(endPos, $"a central directory of {dirSize} bytes that fits before the end record and holds {total} entries");
        }

        // The limit bounds the memory the directory takes; the lazy mode never holds it.
        if (!_options.LazyDirectory && dirSize > (ulong)_options.MaxCentralDirectorySize)
        {
            throw new CompressionLimitException(ZipFormat.Name, nameof(ZipReaderOptions.MaxCentralDirectorySize), _options.MaxCentralDirectorySize, (long)dirSize);
        }

        // Data may precede the archive (a self-extractor stub): the stored offsets are then relative to the archive's own start.
        long adjust = 0;
        if (dirOffset > (ulong)dirEnd)
        {
            throw ZipFormat.Bad(endPos, "a central directory offset inside the archive");
        }

        if ((long)dirOffset + (long)dirSize != dirEnd)
        {
            byte[] probe = new byte[4];
            await ReadAtAsync((long)dirOffset, probe, async, ct).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(probe) != ZipFormat.CentralSignature && dirEnd - (long)dirSize - (long)dirOffset > 0)
            {
                adjust = dirEnd - (long)dirSize - (long)dirOffset;
            }
        }

        long dirStart = (long)dirOffset + adjust;
        var shape = new DirectoryShape(total, dirStart, (long)dirSize, dirEnd, zip64);
        if (_options.LazyDirectory)
        {
            await StartLazyDirectoryAsync(shape, adjust, endPos, async, ct).ConfigureAwait(false);
            return;
        }

        var raws = new List<Rec>((int)total);
        using (var buf = new ZipInputBuffer(_stream, _origin, dirStart))
        {
            for (ulong i = 0; await HasRecordAsync(buf, i, shape, endPos, async, ct).ConfigureAwait(false); i++)
            {
                if (buf.Offset - dirStart > (long)dirSize - ZipFormat.CentralHeaderSize)
                {
                    throw ZipFormat.Bad(buf.Offset, "the central directory to hold all its entries");
                }

                raws.Add(await ReadDirectoryRecordAsync(buf, adjust, dirStart, async, ct).ConfigureAwait(false));
            }
        }

        long first = dirStart;
        foreach (Rec r in raws)
        {
            first = Math.Min(first, r.LocalOffset);
        }

        await CheckEndRecordNotInsideAnEntryAsync(first, endPos, async, ct).ConfigureAwait(false);
        BuildEntries(raws, dirStart);
        await ResolveLinksAsync(async, ct).ConfigureAwait(false);
    }

    // Where the end record says the directory is and how many records it holds.
    private readonly record struct DirectoryShape(ulong Declared, long Start, long Size, long End, bool Zip64);

    // Whether the directory holds a record number index (from 0). The end record's count does not stop the reading: a count
    // that is too low would hide entries. Without zip64 the count has 16 bits and wraps in archives of more than 65535
    // entries, so further records are read and their number has to agree with it modulo 65536.
    private async ValueTask<bool> HasRecordAsync(ZipInputBuffer buf, ulong index, DirectoryShape shape, long endPos, bool async, CancellationToken ct)
    {
        if (index < shape.Declared)
        {
            return true;
        }

        bool more = buf.Offset <= shape.End - 4 && await buf.EnsureAsync(4, async, ct).ConfigureAwait(false)
            && BinaryPrimitives.ReadUInt32LittleEndian(buf.Span) == ZipFormat.CentralSignature;
        if (more ? shape.Zip64 || buf.Offset >= shape.Start + shape.Size : ((index - shape.Declared) & ZipFormat.Max16) != 0)
        {
            throw ZipFormat.Bad(endPos, $"an end record whose entry count ({shape.Declared}) is the number of records in the central directory");
        }

        if (more && index >= (ulong)Limits.MaxEntryCount)
        {
            throw new CompressionLimitException(ZipFormat.Name, nameof(ArchiveLimits.MaxEntryCount), Limits.MaxEntryCount, (long)index + 1);
        }

        return more;
    }

    // An archive cut before its central directory can still end in the end record of a zip stored inside it, which reads as
    // that inner archive with other data in front. Data in front of an archive (a self-extractor stub) is allowed, but not an
    // entry whose data reaches over the end record: then the record is that entry's content, not the archive's.
    private async ValueTask CheckEndRecordNotInsideAnEntryAsync(long first, long endPos, bool async, CancellationToken ct)
    {
        if (first <= 0)
        {
            return;
        }

        using var buf = new ZipInputBuffer(_stream, _origin, 0);
        long open = -1; // a header whose data length follows its data, with no signature seen since
        while (buf.Offset < first)
        {
            if (!await buf.EnsureAsync(4, async, ct).ConfigureAwait(false))
            {
                break;
            }

            int at = buf.Span.IndexOf((byte)'P');
            if (at != 0)
            {
                buf.Consume(at < 0 ? buf.Available : at);
                continue;
            }

            uint signature = BinaryPrimitives.ReadUInt32LittleEndian(buf.Span);
            if (signature is ZipFormat.DescriptorSignature or ZipFormat.CentralSignature or ZipFormat.EndSignature)
            {
                open = -1;
            }
            else if (signature == ZipFormat.LocalSignature && await buf.EnsureAsync(ZipFormat.LocalHeaderSize, async, ct).ConfigureAwait(false))
            {
                open = -1;
                long header = buf.Offset;
                ReadOnlySpan<byte> h = buf.Span;
                ushort version = BinaryPrimitives.ReadUInt16LittleEndian(h[4..]);
                ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);
                ushort method = BinaryPrimitives.ReadUInt16LittleEndian(h[8..]);
                ulong comp = BinaryPrimitives.ReadUInt32LittleEndian(h[18..]);
                int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(h[26..]);
                int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(h[28..]);
                long data = header + ZipFormat.LocalHeaderSize + nameLen + extraLen;
                if (version <= 99 && (flags & 0xC780) == 0 && KnownMethod(method) && nameLen is > 0 and <= MaxCandidateName && data <= first)
                {
                    int need = ZipFormat.LocalHeaderSize + nameLen + extraLen;
                    if (comp == ZipFormat.Max32 && need <= ZipInputBuffer.Size && await buf.EnsureAsync(need, async, ct).ConfigureAwait(false))
                    {
                        // APPNOTE 4.5.3: a local header's zip64 field holds the size, then the compressed size.
                        var fields = ZipFormat.ParseExtra(buf.Span.Slice(ZipFormat.LocalHeaderSize + nameLen, extraLen), header);
                        ReadOnlySpan<byte> z = ZipFormat.Find(fields, ZipFormat.ExtraZip64);
                        comp = z.Length >= 16 ? BinaryPrimitives.ReadUInt64LittleEndian(z[8..]) : 0;
                    }

                    if (comp == 0 && (flags & ZipFormat.FlagDescriptor) != 0)
                    {
                        open = header;
                    }
                    else if (comp >= (ulong)(endPos + ZipFormat.EndRecordSize - data))
                    {
                        throw InnerEndRecord(endPos, header);
                    }
                }
            }

            buf.Consume(1);
        }

        if (open >= 0)
        {
            throw InnerEndRecord(endPos, open);
        }
    }

    private static CompressionFormatException InnerEndRecord(long endPos, long header) =>
        ZipFormat.Bad(endPos, $"the archive's own end record: the one found lies inside the data of the entry at offset {header} (a stored zip, in an archive that lost its central directory)", truncated: true);

    private async ValueTask<Rec> ReadDirectoryRecordAsync(ZipInputBuffer buf, long adjust, long dirStart, bool async, CancellationToken ct, bool decode = true)
    {
        long at = buf.Offset;
        if (!await buf.EnsureAsync(ZipFormat.CentralHeaderSize, async, ct).ConfigureAwait(false))
        {
            throw ZipFormat.Bad(at, "a central directory header (the archive ended inside the directory)", truncated: true);
        }

        ReadOnlySpan<byte> h = buf.Span;
        if (BinaryPrimitives.ReadUInt32LittleEndian(h) != ZipFormat.CentralSignature)
        {
            throw ZipFormat.Bad(at, "a central directory header signature (PK\\1\\2)");
        }

        var r = new Rec
        {
            VersionMadeBy = BinaryPrimitives.ReadUInt16LittleEndian(h[4..]),
            VersionNeeded = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]),
            Flags = BinaryPrimitives.ReadUInt16LittleEndian(h[8..]),
            Method = BinaryPrimitives.ReadUInt16LittleEndian(h[10..]),
            Crc = BinaryPrimitives.ReadUInt32LittleEndian(h[16..]),
            InternalAttributes = BinaryPrimitives.ReadUInt16LittleEndian(h[36..]),
            ExternalAttributes = BinaryPrimitives.ReadUInt32LittleEndian(h[38..]),
        };
        ushort dosTime = BinaryPrimitives.ReadUInt16LittleEndian(h[12..]);
        ushort dosDate = BinaryPrimitives.ReadUInt16LittleEndian(h[14..]);
        uint comp32 = BinaryPrimitives.ReadUInt32LittleEndian(h[20..]);
        uint size32 = BinaryPrimitives.ReadUInt32LittleEndian(h[24..]);
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(h[28..]);
        int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(h[30..]);
        int commentLen = BinaryPrimitives.ReadUInt16LittleEndian(h[32..]);
        ushort diskStart = BinaryPrimitives.ReadUInt16LittleEndian(h[34..]);
        uint offset32 = BinaryPrimitives.ReadUInt32LittleEndian(h[42..]);
        buf.Consume(ZipFormat.CentralHeaderSize);

        byte[] name = new byte[nameLen];
        byte[] extra = new byte[extraLen];
        byte[] comment = decode ? new byte[commentLen] : [];
        if (!await buf.ReadExactAsync(name, async, ct).ConfigureAwait(false) || !await buf.ReadExactAsync(extra, async, ct).ConfigureAwait(false)
            || !(decode ? await buf.ReadExactAsync(comment, async, ct).ConfigureAwait(false) : await buf.SkipAsync(commentLen, async, ct).ConfigureAwait(false)))
        {
            throw ZipFormat.Bad(at, "the name, extra field and comment of a central directory header (the archive ended inside them)", truncated: true);
        }

        r.RawName = name;
        r.RawComment = comment;
        r.DosTime = dosTime;
        r.DosDate = dosDate;
        r.Extra = ZipFormat.ParseExtra(extra, at + ZipFormat.CentralHeaderSize + nameLen);

        // APPNOTE 4.5.3: the zip64 field holds, in this order, exactly those of size, compressed size, offset and disk
        // whose header field is saturated.
        ulong size = size32, comp = comp32, offset = offset32;
        if (size32 == ZipFormat.Max32 || comp32 == ZipFormat.Max32 || offset32 == ZipFormat.Max32 || diskStart == ZipFormat.Max16)
        {
            ReadOnlySpan<byte> z = ZipFormat.Find(r.Extra, ZipFormat.ExtraZip64);
            int p = 0;
            r.Zip64 = ZipFormat.Has(r.Extra, ZipFormat.ExtraZip64);
            if (size32 == ZipFormat.Max32)
            {
                size = NextU64(z, ref p, at);
            }

            if (comp32 == ZipFormat.Max32)
            {
                comp = NextU64(z, ref p, at);
            }

            if (offset32 == ZipFormat.Max32)
            {
                offset = NextU64(z, ref p, at);
            }

            if (diskStart == ZipFormat.Max16)
            {
                if (z.Length - p < 4)
                {
                    throw ZipFormat.Bad(at, "the 4-byte disk number in the zip64 extra field");
                }

                diskStart = 0;
                if (BinaryPrimitives.ReadUInt32LittleEndian(z[p..]) != 0)
                {
                    throw new ArchiveUnsupportedException(ZipFormat.Name, "archives spanned over several files");
                }
            }
        }
        else
        {
            r.Zip64 = ZipFormat.Has(r.Extra, ZipFormat.ExtraZip64);
        }

        if (diskStart != 0)
        {
            throw new ArchiveUnsupportedException(ZipFormat.Name, "archives spanned over several files");
        }

        if (size > long.MaxValue || comp > long.MaxValue || offset > (ulong)(long.MaxValue - adjust))
        {
            throw ZipFormat.Bad(at, "sizes and an offset that fit in 63 bits");
        }

        r.Size = (long)size;
        r.CompressedSize = (long)comp;
        r.LocalOffset = (long)offset + adjust;
        if (r.LocalOffset >= dirStart)
        {
            throw ZipFormat.Bad(at, "a local header offset before the central directory");
        }

        if (!decode)
        {
            return r;
        }

        r.Modified = ZipFormat.FromDos(dosDate, dosTime);
        ZipFormat.ReadTimes(r.Extra, ref r.Modified, ref r.Accessed, ref r.Changed);
        r.Name = ZipFormat.DecodeName(name, r.Flags, ZipFormat.Find(r.Extra, ZipFormat.ExtraUnicodePath), _options.LegacyNameEncoding);
        r.Comment = ZipFormat.DecodeName(comment, r.Flags, ZipFormat.Find(r.Extra, ZipFormat.ExtraUnicodeComment), _options.LegacyNameEncoding);
        return r;
    }

    private static ulong NextU64(ReadOnlySpan<byte> data, ref int p, long at)
    {
        if (data.Length - p < 8)
        {
            throw ZipFormat.Bad(at, "a zip64 extra field holding every value the header marks as 0xFFFFFFFF");
        }

        ulong v = BinaryPrimitives.ReadUInt64LittleEndian(data[p..]);
        p += 8;
        return v;
    }

    // Orders entries by where their local headers are, rejects shared or overlapping ones, and gives each entry the offset
    // where its data must end.
    private void BuildEntries(List<Rec> raws, long dirStart)
    {
        int[] order = new int[raws.Count];
        for (int i = 0; i < order.Length; i++)
        {
            order[i] = i;
        }

        Array.Sort(order, (a, b) => raws[a].LocalOffset.CompareTo(raws[b].LocalOffset));
        for (int i = 0; i < order.Length; i++)
        {
            Rec r = raws[order[i]];
            long next = i + 1 < order.Length ? raws[order[i + 1]].LocalOffset : dirStart;
            if (next == r.LocalOffset)
            {
                throw ZipFormat.Bad(r.LocalOffset, "entries with different local header offsets (two entries share one, so their data overlaps)");
            }

            r.Boundary = next;
            long minimum = r.LocalOffset + ZipFormat.LocalHeaderSize + r.RawName.Length;
            if (r.CompressedSize > next - minimum)
            {
                throw ZipFormat.Bad(r.LocalOffset, $"entry '{Printable(r.Name)}' to end before the next local header or the central directory (its compressed size of {r.CompressedSize} overlaps what follows)");
            }
        }

        _entries = new List<ZipEntry>(raws.Count);
        _byOffset = new Dictionary<long, ZipEntry>(raws.Count);
        foreach (Rec r in raws)
        {
            ZipEntry entry = Make(r, null);
            _entries.Add(entry);
            _byOffset[entry.LocalHeaderOffset] = entry;
        }
    }

    private static string Printable(string name) => name.Length > 100 ? name[..100] : name;

    private static bool IsUnixHost(ushort versionMadeBy) => (versionMadeBy >> 8) is 3 or 19;

    private static ZipEntry Make(Rec r, string? linkTarget, object? owner = null)
    {
        string name = r.Name;
        bool slash = name.Length > 0 && (name[^1] is '/' or '\\');
        ArchiveEntryKind kind = slash ? ArchiveEntryKind.Directory : ArchiveEntryKind.File;
        UnixFileMode? mode = null;
        if (IsUnixHost(r.VersionMadeBy))
        {
            uint unix = r.ExternalAttributes >> 16;
            if (!slash)
            {
                kind = ZipFormat.KindFromUnixMode(unix, kind);
            }

            if ((unix & 0xFFF) != 0)
            {
                mode = (UnixFileMode)(int)(unix & 0xFFF);
            }
        }
        else if ((r.ExternalAttributes & 0x10) != 0)
        {
            kind = ArchiveEntryKind.Directory;
        }

        if (name.Length == 0)
        {
            throw ZipFormat.Bad(r.LocalOffset, "a non-empty entry name");
        }

        string trimmed = name.TrimEnd('/', '\\');
        if (trimmed.Length == 0)
        {
            trimmed = "/";
        }

        long size = kind == ArchiveEntryKind.File && r.SizeKnown ? r.Size : 0;
        return new ZipEntry
        {
            Name = trimmed,
            Kind = kind,
            Size = size,
            ModifiedTime = r.Modified,
            AccessTime = r.Accessed,
            ChangeTime = r.Changed,
            Mode = mode,
            LinkTarget = kind == ArchiveEntryKind.Symlink ? linkTarget ?? string.Empty : null,
            Method = (ZipMethod)r.Method,
            Flags = r.Flags,
            Crc32 = r.Crc,
            CompressedSize = r.CompressedSize,
            VersionMadeBy = r.VersionMadeBy,
            VersionNeeded = r.VersionNeeded,
            InternalAttributes = r.InternalAttributes,
            ExternalAttributes = r.ExternalAttributes,
            Comment = r.Comment,
            LocalHeaderOffset = r.LocalOffset,
            RawName = r.RawName,
            RawComment = r.RawComment,
            DosTime = r.DosTime,
            DosDate = r.DosDate,
            ExtraFields = r.Extra,
            UsesZip64 = r.Zip64,
            IsSizeKnown = r.SizeKnown,
            Boundary = r.Boundary,
            DeclaredSize = r.Size,
            Owner = owner,
        };
    }

    // A symbolic link's target is the entry's data. It is read when the directory is loaded (or, in the lazy mode, when the
    // entry is handed out) so that the entry is complete.
    private async ValueTask ResolveLinksAsync(bool async, CancellationToken ct)
    {
        for (int i = 0; i < _entries!.Count; i++)
        {
            ZipEntry e = _entries[i];
            if (e.Kind != ArchiveEntryKind.Symlink)
            {
                continue;
            }

            ZipEntry linked = await ResolveLinkAsync(e, async, ct).ConfigureAwait(false);
            _entries[i] = linked;
            _byOffset![linked.LocalHeaderOffset] = linked;
        }
    }

    private async ValueTask<ZipEntry> ResolveLinkAsync(ZipEntry e, bool async, CancellationToken ct)
    {
        string target = string.Empty;
        long cap = (long)Limits.MaxPathLength * 4;
        if (e.DeclaredSize > cap)
        {
            throw new CompressionLimitException(ZipFormat.Name, nameof(ArchiveLimits.MaxPathLength), Limits.MaxPathLength, e.DeclaredSize);
        }

        try
        {
            using Stream s = await OpenFromDirectoryAsync(e, async, ct).ConfigureAwait(false);
            byte[] data = new byte[e.DeclaredSize];
            int got = 0;
            while (got < data.Length)
            {
                int n = async ? await s.ReadAsync(data.AsMemory(got), ct).ConfigureAwait(false) : s.Read(data, got, data.Length - got);
                if (n == 0)
                {
                    break;
                }

                got += n;
            }

            target = PathRules.DecodeName(data.AsSpan(0, got));
        }
        catch (Exception ex) when (ex is ArchiveUnsupportedException or ArchivePasswordException)
        {
            // An encrypted (without or with the wrong password) or unsupported link is listed with an empty target, which extraction refuses.
        }

        return Make(RecFrom(e), target, e.Owner);
    }

    private static Rec RecFrom(ZipEntry e) => new()
    {
        VersionMadeBy = e.VersionMadeBy,
        VersionNeeded = e.VersionNeeded,
        Flags = e.Flags,
        Method = (ushort)e.Method,
        InternalAttributes = e.InternalAttributes,
        Crc = e.Crc32,
        ExternalAttributes = e.ExternalAttributes,
        CompressedSize = e.CompressedSize,
        Size = e.DeclaredSize,
        LocalOffset = e.LocalHeaderOffset,
        RawName = e.RawName.ToArray(),
        RawComment = e.RawComment.ToArray(),
        DosTime = e.DosTime,
        DosDate = e.DosDate,
        Extra = [.. e.ExtraFields],
        Name = e.Name,
        Comment = e.Comment,
        Modified = e.ModifiedTime,
        Accessed = e.AccessTime,
        Changed = e.ChangeTime,
        Zip64 = e.UsesZip64,
        SizeKnown = e.IsSizeKnown,
        Boundary = e.Boundary,
    };

    // Returns what the headers say about the entry's encryption, after checking that this reader can open the entry.
    private ZipEncryptionInfo CheckSupported(ZipEntry e) => CheckSupported(e.Name, e.Flags, (ushort)e.Method, e.ExtraFields, e.LocalHeaderOffset);

    private ZipEncryptionInfo CheckSupported(string name, ushort flags, ushort method, IReadOnlyList<ZipExtraField> extra, long offset)
    {
        ZipEncryptionInfo info = ZipEncryptionInfo.Inspect(flags, method, extra);
        if (info.Problem is { } problem)
        {
            throw info.Unsupported
                ? new ArchiveUnsupportedException(ZipFormat.Name, $"{problem} (entry '{Printable(name)}')")
                : ZipFormat.Bad(offset, $"{problem} (entry '{Printable(name)}')");
        }

        if (info.ActualMethod is not ((ushort)ZipMethod.Store or (ushort)ZipMethod.Deflate or (ushort)ZipMethod.Deflate64 or (ushort)ZipMethod.BZip2 or (ushort)ZipMethod.Zstd or (ushort)ZipMethod.Lzma or (ushort)ZipMethod.Xz or (ushort)ZipMethod.Ppmd))
        {
            throw new ArchiveUnsupportedException(ZipFormat.Name, $"compression method {info.ActualMethod} ({ZipFormat.MethodName(info.ActualMethod)}) of entry '{Printable(name)}'");
        }

        if (info.Kind != ZipEncryption.None && _options.Password.IsEmpty)
        {
            throw new ArchivePasswordException(ZipFormat.Name, name, ArchivePasswordProblem.Required);
        }

        return info;
    }

    private ZipDecryptor? CreateDecryptor(in ZipEncryptionInfo info, string name, uint crc, ushort dosTime, bool descriptor) => info.Kind switch
    {
        ZipEncryption.None => null,
        ZipEncryption.ZipCrypto => new ZipCryptoDecryptor(_options.Password, name, crc, dosTime, descriptor),
        _ => new ZipAesDecryptor(_options.Password, info.AesKeyBytes, name),
    };

    // Opens an entry through the directory: reads its local header, checks it against the directory entry, and returns the
    // decoding stream positioned at the data.
    private async ValueTask<Stream> OpenFromDirectoryAsync(ZipEntry e, bool async, CancellationToken ct, bool raw = false)
    {
        // A raw open hands out the stored bytes whatever the method and encryption are, so it checks neither.
        ZipEncryptionInfo info = raw ? default : CheckSupported(e);
        if (raw ? e.CompressedSize == 0 : e.CompressedSize == 0 && e.DeclaredSize == 0 && e.Method == ZipMethod.Store)
        {
            return new MemoryReadStream(ReadOnlyMemory<byte>.Empty);
        }

        var buf = new ZipInputBuffer(_stream, _origin, e.LocalHeaderOffset);
        try
        {
            long at = e.LocalHeaderOffset;
            if (!await buf.EnsureAsync(ZipFormat.LocalHeaderSize, async, ct).ConfigureAwait(false))
            {
                throw ZipFormat.Bad(at, "a local file header (the archive ended before it)", truncated: true);
            }

            ReadOnlySpan<byte> h = buf.Span;
            if (BinaryPrimitives.ReadUInt32LittleEndian(h) != ZipFormat.LocalSignature)
            {
                throw ZipFormat.Bad(at, $"a local file header signature (PK\\3\\4) for entry '{Printable(e.Name)}', as the central directory says");
            }

            ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);
            ushort method = BinaryPrimitives.ReadUInt16LittleEndian(h[8..]);
            ushort dosTime = BinaryPrimitives.ReadUInt16LittleEndian(h[10..]);
            uint crc = BinaryPrimitives.ReadUInt32LittleEndian(h[14..]);
            uint comp32 = BinaryPrimitives.ReadUInt32LittleEndian(h[18..]);
            uint size32 = BinaryPrimitives.ReadUInt32LittleEndian(h[22..]);
            int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(h[26..]);
            int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(h[28..]);
            buf.Consume(ZipFormat.LocalHeaderSize);
            if (method != (ushort)e.Method || nameLen != e.RawName.Length || (flags & 0x41) != (e.Flags & 0x41))
            {
                throw ZipFormat.Bad(at, $"a local header that agrees with the central directory entry '{Printable(e.Name)}' (method, name length or encryption flag differ)");
            }

            byte[] name = new byte[nameLen];
            byte[] extra = new byte[extraLen];
            if (!await buf.ReadExactAsync(name, async, ct).ConfigureAwait(false) || !await buf.ReadExactAsync(extra, async, ct).ConfigureAwait(false))
            {
                throw ZipFormat.Bad(at, "the name and extra field of a local header (the archive ended inside them)", truncated: true);
            }

            if (!name.AsSpan().SequenceEqual(e.RawName.Span))
            {
                throw ZipFormat.Bad(at, $"a local header whose name is that of the central directory entry '{Printable(e.Name)}'");
            }

            // With bit 3 clear the local header repeats the sizes and CRC; a disagreement means the two structures describe different data.
            if ((flags & ZipFormat.FlagDescriptor) == 0)
            {
                ulong size = size32, comp = comp32;
                if (size32 == ZipFormat.Max32 || comp32 == ZipFormat.Max32)
                {
                    ReadOnlySpan<byte> z = ZipFormat.Find(ZipFormat.ParseExtra(extra, at + ZipFormat.LocalHeaderSize + nameLen), ZipFormat.ExtraZip64);
                    int p = 0;
                    if (size32 == ZipFormat.Max32)
                    {
                        size = NextU64(z, ref p, at);
                    }

                    if (comp32 == ZipFormat.Max32)
                    {
                        comp = NextU64(z, ref p, at);
                    }
                }

                if (size != (ulong)e.DeclaredSize || comp != (ulong)e.CompressedSize || crc != e.Crc32)
                {
                    throw ZipFormat.Bad(at, $"a local header whose sizes and CRC-32 match the central directory entry '{Printable(e.Name)}'");
                }
            }

            long dataStart = at + ZipFormat.LocalHeaderSize + nameLen + extraLen;

            // Recovery: a local header whose extra field length is wrong puts the data in the wrong place. The directory gives
            // its length, and it ends where the next thing starts. The CRC-32 is what shows the guess right.
            long atEnd = e.Boundary - e.CompressedSize;
            if (_options.Recovery && !raw && _options.VerifyChecksum && info.Kind == ZipEncryption.None && !e.HasDataDescriptor
                && dataStart != atEnd && atEnd >= at + ZipFormat.LocalHeaderSize + nameLen && (dataStart > atEnd || !IsExtraChain(extra)))
            {
                NoteExtraLength(e.Name, at);
                dataStart = atEnd;
                buf.SeekTo(dataStart);
            }

            if (dataStart > e.Boundary || e.CompressedSize > e.Boundary - dataStart)
            {
                throw ZipFormat.Bad(at, $"the data of entry '{Printable(e.Name)}' to end before the next entry or the central directory (the local header's extra field or the compressed size overlaps it)");
            }

            if (raw)
            {
                return new ZipEntryStream(buf, true, ZipMethod.Store, e.CompressedSize, e.CompressedSize, 0, false, false, false, _meter, this, Limits);
            }

            ZipDecryptor? crypt = CreateDecryptor(info, e.Name, e.Crc32, dosTime, e.HasDataDescriptor);
            long overhead = crypt is null ? 0 : crypt.HeaderLength + crypt.TrailerLength;
            if (info.ActualMethod == (ushort)ZipMethod.Store && e.CompressedSize - overhead != e.DeclaredSize)
            {
                crypt?.Dispose();
                throw ZipFormat.Bad(at, $"a stored entry whose compressed size equals its size ({e.DeclaredSize}), found {e.CompressedSize - overhead}");
            }

            // AE-2 stores no CRC-32; the authentication code replaces it.
            return new ZipEntryStream(
                buf, true, (ZipMethod)info.ActualMethod, e.CompressedSize, e.DeclaredSize, e.Crc32, _options.VerifyChecksum && info.AesVersion != 2,
                false, false, _meter, this, Limits, crypt);
        }
        catch
        {
            buf.Dispose();
            throw;
        }
    }

    // ---- forward-only reading ----

    private async ValueTask<ArchiveEntry?> ReadNextForwardAsync(bool async, CancellationToken ct)
    {
        _buf ??= new ZipInputBuffer(_stream, _origin, _seekable ? _stream.Position - _origin : 0);
        ZipInputBuffer buf = _buf;
        using var hold = PoolUse.Hold(buf);
        bool recover = _options.Recovery;
        Rec? cur = _currentRec;
        bool failed = _entryFailed;
        _entryFailed = false;
        _wrapper = null;
        _forwardRaw = false;
        bool decoded = _entryStream is not null;
        if (_entryStream is not null)
        {
            if (!failed)
            {
                try
                {
                    await _entryStream.DrainAsync(async, ct).ConfigureAwait(false);
                    _rewindTo = -1;
                }
                catch (CompressionFormatException ex) when (recover && cur is not null)
                {
                    NoteEntryDamage(cur.Name, cur.LocalOffset, ex);
                    failed = true;
                }
            }

            _entryStream.Invalidate();
            _entryStream = null;
        }
        else if (_currentRec is { } skipped)
        {
            // Never opened: skip the data without decoding it, if its length is known.
            _currentRec = null;
            try
            {
                if (skipped.SizeKnown && (skipped.Flags & ZipFormat.FlagDescriptor) == 0)
                {
                    if (!await buf.SkipAsync(skipped.CompressedSize, async, ct).ConfigureAwait(false))
                    {
                        throw ZipFormat.Bad(buf.Offset, "the entry's data (the archive ended inside it)", truncated: true);
                    }

                    _meter.AddCompressed(skipped.CompressedSize);
                }
                else
                {
                    CheckForwardStreamable(skipped);
                    decoded = true;
                    using var drain = BuildForwardStream(skippedEntry: null, skipped);
                    await drain.DrainAsync(async, ct).ConfigureAwait(false);
                    _rewindTo = -1;
                }
            }
            catch (Exception ex) when (recover && ex is CompressionFormatException or ArchiveUnsupportedException or ArchivePasswordException)
            {
                AddDamage(ex is CompressionFormatException { IsTruncated: true } ? ZipDamageKind.Truncated : ZipDamageKind.DamagedEntry, skipped.LocalOffset, buf.Offset - skipped.LocalOffset, skipped.Name, ex.Message);
                failed = true;
            }
        }

        _reached = decoded ? buf.Offset : -1;
        _nextHeader = buf.Fence = long.MaxValue;
        if (failed && cur is not null)
        {
            await MoveToDeclaredEndAsync(cur, async, ct).ConfigureAwait(false);
        }

        _currentRec = null;
        if (_ended)
        {
            return null;
        }

        while (true)
        {
            long at = buf.Offset;
            if (!await buf.EnsureAsync(4, async, ct).ConfigureAwait(false))
            {
                if (!recover)
                {
                    throw ZipFormat.Bad(at, "a local file header or the central directory (the archive ended without an end record)", truncated: true);
                }

                // The end of the input. If the entry before did not end at a header, its declared size may be wrong: look again.
                if (_rewindTo >= 0 && _rewindTo < at && buf.CanSeek)
                {
                    if (await RecoverAsync(buf, at, false, async, ct).ConfigureAwait(false))
                    {
                        continue;
                    }

                    _ended = true;
                    return null;
                }

                AddDamage(ZipDamageKind.Truncated, at, buf.Available, null, "the archive ended without a central directory");
                _ended = true;
                return null;
            }

            uint sig = BinaryPrimitives.ReadUInt32LittleEndian(buf.Span);
            if (_first && (sig == ZipFormat.SpanMarker || sig == ZipFormat.DescriptorSignature))
            {
                // APPNOTE 8.5.3 and 8.5.4: a marker some writers put at the start of an archive.
                buf.Consume(4);
                _first = false;
                continue;
            }

            _first = false;
            if (sig is ZipFormat.CentralSignature or ZipFormat.EndSignature or ZipFormat.Zip64EndSignature)
            {
                _ended = true;
                return null;
            }

            if (sig != ZipFormat.LocalSignature)
            {
                if (!recover)
                {
                    throw ZipFormat.Bad(at, "a local file header signature (PK\\3\\4), a central directory header or an end record");
                }

                if (!await RecoverAsync(buf, at, false, async, ct).ConfigureAwait(false))
                {
                    _ended = true;
                    return null;
                }

                continue;
            }

            if (recover)
            {
                int inName = await FindHeaderInNameAsync(buf, async, ct).ConfigureAwait(false);
                if (inName > 0)
                {
                    buf.Consume(inName);
                    Charge(inName);
                    _rewindTo = -1;
                    AddDamage(ZipDamageKind.SkippedBytes, at, inName, null, "a local file header whose name length reaches over another local file header; resumed at that one");
                    continue;
                }

                // A header where one is expected is taken as it is, if it parses; the plausibility checks are for
                // signatures found by scanning, which may be anything.
                ArchiveEntry? entry = null;
                try
                {
                    entry = await ReadLocalHeaderAsync(buf, at, async, ct).ConfigureAwait(false);
                }
                catch (CompressionFormatException) when (recover)
                {
                    // A header that passed the check but cannot be used (an unusable zip64 field, for example).
                    _rewindTo = -1;
                    if (buf.CanSeek)
                    {
                        // Look again from the byte after the signature that did not lead to a usable header.
                        buf.SeekTo(at + 1);
                        Charge(1);
                    }

                    if (!await RecoverAsync(buf, at, false, async, ct).ConfigureAwait(false))
                    {
                        _ended = true;
                        return null;
                    }
                }

                if (entry is null)
                {
                    continue;
                }

                if (IsOverLimitAndCannotBeWhole(buf, _currentRec!, entry.Size))
                {
                    Rec claimed = _currentRec!;
                    long data = buf.Offset;
                    _rewindTo = -1;
                    buf.SeekTo(at);
                    if (await RecoverAsync(buf, at, true, async, ct).ConfigureAwait(false))
                    {
                        _knownTotal -= entry.Size;
                        _currentRec = null;
                        continue;
                    }

                    // Nothing else in there: a cut entry that claims too much, which the limit refuses.
                    buf.SeekTo(data);
                    _currentRec = claimed;
                }

                _dataStart = buf.Offset;
                _rewindTo = buf.CanSeek ? _dataStart : -1;
                await FindNextHeaderIfRereadTooMuchAsync(buf, async, ct).ConfigureAwait(false);
                return entry;
            }

            return await ReadLocalHeaderAsync(buf, at, async, ct).ConfigureAwait(false);
        }
    }

    private async ValueTask<ArchiveEntry> ReadLocalHeaderAsync(ZipInputBuffer buf, long at, bool async, CancellationToken ct)
    {
        if (!await buf.EnsureAsync(ZipFormat.LocalHeaderSize, async, ct).ConfigureAwait(false))
        {
            throw ZipFormat.Bad(at, "a local file header (the archive ended inside it)", truncated: true);
        }

        ReadOnlySpan<byte> h = buf.Span;
        var r = new Rec
        {
            VersionNeeded = BinaryPrimitives.ReadUInt16LittleEndian(h[4..]),
            Flags = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]),
            Method = BinaryPrimitives.ReadUInt16LittleEndian(h[8..]),
            Crc = BinaryPrimitives.ReadUInt32LittleEndian(h[14..]),
            LocalOffset = at,
        };
        ushort dosTime = BinaryPrimitives.ReadUInt16LittleEndian(h[10..]);
        ushort dosDate = BinaryPrimitives.ReadUInt16LittleEndian(h[12..]);
        uint comp32 = BinaryPrimitives.ReadUInt32LittleEndian(h[18..]);
        uint size32 = BinaryPrimitives.ReadUInt32LittleEndian(h[22..]);
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(h[26..]);
        int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(h[28..]);
        buf.Consume(ZipFormat.LocalHeaderSize);
        byte[] name = new byte[nameLen];
        byte[] extra = new byte[extraLen];
        if (!await buf.ReadExactAsync(name, async, ct).ConfigureAwait(false) || !await buf.ReadExactAsync(extra, async, ct).ConfigureAwait(false))
        {
            throw ZipFormat.Bad(at, "the name and extra field of a local header (the archive ended inside them)", truncated: true);
        }

        if (nameLen == 0)
        {
            throw ZipFormat.Bad(at + ZipFormat.LocalHeaderSize, "a non-empty entry name");
        }

        r.RawName = name;
        long? moved = null;
        if (_options.Recovery && buf.CanSeek && _options.VerifyChecksum && (r.Flags & (ZipFormat.FlagDescriptor | ZipFormat.FlagEncrypted)) == 0
            && comp32 != ZipFormat.Max32 && size32 != ZipFormat.Max32 && !IsExtraChain(extra))
        {
            moved = await FindDataByWhatFollowsAsync(at + ZipFormat.LocalHeaderSize + nameLen, extraLen, comp32, async, ct).ConfigureAwait(false);
        }

        r.Extra = moved is null ? ZipFormat.ParseExtra(extra, at + ZipFormat.LocalHeaderSize + nameLen) : [];
        r.Zip64 = ZipFormat.Has(r.Extra, ZipFormat.ExtraZip64);
        r.Name = ZipFormat.DecodeName(name, r.Flags, ZipFormat.Find(r.Extra, ZipFormat.ExtraUnicodePath), _options.LegacyNameEncoding);
        r.Modified = ZipFormat.FromDos(dosDate, dosTime);
        r.DosTime = dosTime;
        r.DosDate = dosDate;
        ZipFormat.ReadTimes(r.Extra, ref r.Modified, ref r.Accessed, ref r.Changed);
        _currentZip64Descriptor = r.Zip64;

        ulong size = size32, comp = comp32;
        if (size32 == ZipFormat.Max32 || comp32 == ZipFormat.Max32)
        {
            // APPNOTE 4.5.3: in a local header the zip64 field holds both sizes.
            ReadOnlySpan<byte> z = ZipFormat.Find(r.Extra, ZipFormat.ExtraZip64);
            int p = 0;
            size = NextU64(z, ref p, at);
            comp = NextU64(z, ref p, at);
        }

        if (size > long.MaxValue || comp > long.MaxValue)
        {
            throw ZipFormat.Bad(at, "sizes that fit in 63 bits");
        }

        if ((r.Flags & ZipFormat.FlagDescriptor) == 0)
        {
            r.Size = (long)size;
            r.CompressedSize = (long)comp;
        }
        else if (ZipEncryptionInfo.Inspect(r.Flags, r.Method, r.Extra).ActualMethod == (ushort)ZipMethod.Store && comp != 0)
        {
            // A stored entry cannot find its own end; a writer that sets bit 3 and still fills in the size is believed.
            // Encrypted, the size covers the encryption header (and authentication code) too.
            ZipEncryptionInfo enc = ZipEncryptionInfo.Inspect(r.Flags, r.Method, r.Extra);
            long overhead = enc.Kind switch { ZipEncryption.ZipCrypto => 12, ZipEncryption.None => 0, ZipEncryption.Other => 0, _ => (enc.AesKeyBytes / 2) + 2 + ZipAesCore.TagLength };
            if (overhead > (long)comp)
            {
                throw ZipFormat.Bad(at, "a stored encrypted entry large enough for its encryption header");
            }

            r.CompressedSize = (long)comp;
            r.Size = (long)comp - overhead;
            r.Crc = 0;
        }
        else
        {
            r.SizeKnown = false;
            r.Crc = 0;
        }

        ZipEntry entry = Make(r, null);
        if (moved is { } data)
        {
            NoteExtraLength(r.Name, at);
            buf.SeekTo(data);
        }

        _currentRec = r;
        _entryStream = null;
        if (r.SizeKnown)
        {
            _knownTotal += entry.Size;
        }

        return entry;
    }

    private static void CheckForwardStreamable(Rec r)
    {
        if (r.Method == (ushort)ZipMethod.Store && !r.SizeKnown)
        {
            throw new ArchiveUnsupportedException(ZipFormat.Name, $"stored entry '{Printable(r.Name)}' whose size is only in a data descriptor (needs the central directory; open a seekable stream)");
        }
    }

    private ZipEntryStream BuildForwardStream(ZipEntry entry) => BuildForwardStream(entry, _currentRec ?? throw new InvalidOperationException("There is no current entry."));

    private ZipEntryStream BuildForwardStream(ZipEntry? skippedEntry, Rec r)
    {
        _ = skippedEntry;
        ZipEncryptionInfo info = CheckSupported(r.Name, r.Flags, r.Method, r.Extra, r.LocalOffset);
        CheckForwardStreamable(r);
        bool descriptor = (r.Flags & ZipFormat.FlagDescriptor) != 0;
        _buf!.Fence = _nextHeader;
        ZipDecryptor? crypt = CreateDecryptor(info, r.Name, r.Crc, r.DosTime, descriptor);
        var stream = new ZipEntryStream(
            _buf!, false, (ZipMethod)info.ActualMethod, r.SizeKnown ? r.CompressedSize : -1, r.SizeKnown ? r.Size : -1, r.Crc, _options.VerifyChecksum && info.AesVersion != 2,
            descriptor, _currentZip64Descriptor, _meter, this, Limits, crypt);
        if (_options.Recovery && descriptor)
        {
            stream.AcceptBadDescriptor = (verified, truncated, at) => NoteBadDescriptor(r.Name, r.LocalOffset, verified, truncated, at);
        }

        return stream;
    }
}
