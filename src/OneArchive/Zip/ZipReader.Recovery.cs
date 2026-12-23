using System.Buffers.Binary;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Zip;

// Recovery mode (ZipReaderOptions.Recovery): finding the next local header after damage, and reporting what was lost.
public sealed partial class ZipReader
{
    // APPNOTE 4.3.7: "PK\3\4", the local file header signature, as it appears in the byte stream.
    private static readonly byte[] s_localSignature = [0x50, 0x4B, 0x03, 0x04];

    // A candidate header is only accepted when its name and extra field fit the input buffer together with the 30 fixed
    // bytes, and its name is at most this long. The bounds keep the check per candidate small, so that a scan over data
    // full of signatures costs time proportional to its length.
    private const int MaxCandidateName = 4096;

    private readonly List<ZipDamage> _damage = [];
    private long _recoveryBytes;
    private long _dataStart;            // archive offset of the current entry's data (forward reading)
    private long _rewindTo = -1;        // where to look again if the bytes after the current entry are not a header; -1: nowhere
    private bool _entryFailed;
    private long _reached = -1;         // where decoding of the entry before got to; -1: it was not decoded
    private long _reread;               // bytes decoded that a later header turned out to lie in
    private long _nextHeader = long.MaxValue; // where decoding of the current entry has to stop
    private readonly HashSet<long> _extraLengthNoted = [];
    private Stream? _wrapper;

    /// <summary>
    /// Gets what recovery skipped or found damaged, in the order it was found. Always empty unless <see cref="ZipReaderOptions.Recovery"/> is set,
    /// and empty after a complete read of an undamaged archive. The list grows as entries are read: check it after the last
    /// <see cref="GetNextEntry"/>, and after reading an entry's content to learn whether that entry is damaged.
    /// </summary>
    public IReadOnlyList<ZipDamage> Damage => _damage;

    /// <summary>Gets a value indicating whether recovery has skipped or found anything damaged so far. See <see cref="Damage"/>.</summary>
    public bool IsRecovered => _damage.Count > 0;

    // Going back after a failed entry means the next one may decode the same bytes again, and data can be made so that
    // every entry decodes all that follows. Once that has happened over this much more than the archive's own length, each
    // entry is decoded only as far as the next header.
    private const int RereadAllowance = 128 * 1024;

    internal long CompressedBytesConsumed => _meter.Compressed;

    private void AddDamage(ZipDamageKind kind, long offset, long length, string? name, string reason)
    {
        if (_damage.Count >= Limits.MaxEntryCount)
        {
            throw new CompressionLimitException(ZipFormat.Name, nameof(ArchiveLimits.MaxEntryCount), Limits.MaxEntryCount, _damage.Count + 1L);
        }

        _damage.Add(new ZipDamage(kind, offset, Math.Max(0, length), name, reason));
    }

    private void Charge(long bytes)
    {
        _recoveryBytes += bytes;
        if (_recoveryBytes > _options.MaxRecoveryBytes)
        {
            throw new CompressionLimitException(ZipFormat.Name, nameof(ZipReaderOptions.MaxRecoveryBytes), _options.MaxRecoveryBytes, _recoveryBytes);
        }
    }

    // The end record or central directory could not be used: read the local headers instead.
    private void FallBackToForward(CompressionFormatException ex)
    {
        _entries = null;
        _byOffset = null;
        _lazy?.Buf.Dispose();
        _lazy = null;
        _comment = string.Empty;
        _useDirectory = false;
        _buf = new ZipInputBuffer(_stream, _origin, 0);
        AddDamage(ZipDamageKind.DirectoryUnusable, ex.Offset, 0, null, ex.Message);
    }

    // In recovery mode a directory is only trusted when every entry's local header is where it says: garbage inserted or
    // removed in the body leaves a well-formed directory whose offsets are wrong.
    private async ValueTask VerifyLocalSignaturesAsync(bool async, CancellationToken ct)
    {
        byte[] sig = new byte[4];
        foreach (ZipEntry e in _entries!)
        {
            await ReadAtAsync(e.LocalHeaderOffset, sig, async, ct).ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(sig) != ZipFormat.LocalSignature)
            {
                throw ZipFormat.Bad(e.LocalHeaderOffset, $"a local file header signature (PK\\3\\4) for entry '{Printable(e.Name)}', as the central directory says");
            }
        }
    }

    private ZipRecoveryEntryStream Wrap(ZipEntry entry, Stream inner, bool forward) => new ZipRecoveryEntryStream(this, entry, inner, forward);

    // Called by the wrapper around an entry's content stream.
    internal void EntryFailed(ZipEntry entry, CompressionFormatException ex, bool forward)
    {
        if (forward)
        {
            if (_entryFailed)
            {
                return;
            }

            _entryFailed = true;
        }

        NoteEntryDamage(entry.Name, entry.LocalHeaderOffset, ex);
    }

    internal void EntryCompleted(bool forward)
    {
        if (forward)
        {
            _rewindTo = -1; // the entry decoded and checked out, so the bytes after it are not part of it
        }
    }

    private void NoteEntryDamage(string name, long headerOffset, CompressionFormatException ex) =>
        AddDamage(ex.IsTruncated && _nextHeader == long.MaxValue ? ZipDamageKind.Truncated : ZipDamageKind.DamagedEntry, headerOffset, ex.Offset - headerOffset, name, ex.Message);

    // After an entry failed: put the input where the entry should have ended, when its size says so.
    private async ValueTask MoveToDeclaredEndAsync(Rec cur, bool async, CancellationToken ct)
    {
        ZipInputBuffer buf = _buf!;
        if (!cur.SizeKnown || (cur.Flags & ZipFormat.FlagDescriptor) != 0)
        {
            return;
        }

        long end = _dataStart + cur.CompressedSize;
        if (buf.CanSeek)
        {
            buf.SeekTo(Math.Min(end, _stream.Length - _origin));
        }
        else if (end > buf.Offset)
        {
            await buf.SkipAsync(end - buf.Offset, async, ct).ConfigureAwait(false);
        }
    }

    private void ReportSkippedToEnd(long at, long rewound, long end)
    {
        long from = at <= end ? at : (rewound >= 0 ? rewound : end);
        if (end > from)
        {
            AddDamage(ZipDamageKind.SkippedBytes, from, end - from, null, "no further local file header (PK\\3\\4) before the end of the archive");
        }
    }

    // The input is at `at`, which is not the start of a plausible local header (or is the end of the input). Finds the next
    // one. Returns false when the input ends first. Reports the bytes passed over.
    private async ValueTask<bool> RecoverAsync(ZipInputBuffer buf, long at, bool skipFirst, bool async, CancellationToken ct)
    {
        long rewound = -1;
        if (_rewindTo >= 0 && _rewindTo < at && buf.CanSeek)
        {
            // The entry before did not end at a header: its declared size may be wrong. Look through its data too.
            rewound = _rewindTo;
            Charge(at - rewound);
            buf.SeekTo(rewound);
            skipFirst = false;
        }

        _rewindTo = -1;
        if (skipFirst)
        {
            buf.Consume(1);
            Charge(1);
        }

        if (!await FindHeaderAsync(buf, async, ct).ConfigureAwait(false))
        {
            ReportSkippedToEnd(at, rewound, buf.Offset);
            return false;
        }

        long found = buf.Offset;
        if (rewound >= 0 && _reached > found)
        {
            _reread += _reached - found;
        }

        if (rewound >= 0 && found < at)
        {
            AddDamage(ZipDamageKind.SkippedBytes, rewound, found - rewound, null, "the data of the preceding entry ended before its declared size; resumed at the next local file header");
        }
        else
        {
            AddDamage(ZipDamageKind.SkippedBytes, at, found - at, null, "bytes that are not a local file header; resumed at the next one");
        }

        return true;
    }

    // Moves the input to the next position that looks like a local header. Returns false, at the end of the input, if there is none.
    private async ValueTask<bool> FindHeaderAsync(ZipInputBuffer buf, bool async, CancellationToken ct)
    {
        while (true)
        {
            if (buf.Available == 0 && !await buf.FillAsync(async, ct).ConfigureAwait(false))
            {
                return false;
            }

            int i = buf.Span.IndexOf(s_localSignature);
            if (i < 0)
            {
                // Keep the last three bytes: a signature may straddle the next read.
                int pass = Math.Max(0, buf.Available - 3);
                buf.Consume(pass);
                Charge(pass);
                if (!await buf.FillAsync(async, ct).ConfigureAwait(false))
                {
                    int rest = buf.Available;
                    buf.Consume(rest);
                    Charge(rest);
                    return false;
                }

                continue;
            }

            buf.Consume(i);
            Charge(i);
            if (await LooksLikeLocalHeaderAsync(buf, 0, async, ct).ConfigureAwait(false))
            {
                return true;
            }

            buf.Consume(1);
            Charge(1);
        }
    }

    // Called for each entry read forward: see RereadAllowance. Leaves the input where it was.
    private async ValueTask FindNextHeaderIfRereadTooMuchAsync(ZipInputBuffer buf, bool async, CancellationToken ct)
    {
        if (!buf.CanSeek || _reread <= _stream.Length - _origin + RereadAllowance)
        {
            return;
        }

        long data = buf.Offset;
        if (await FindHeaderAsync(buf, async, ct).ConfigureAwait(false))
        {
            _nextHeader = buf.Offset;
        }

        buf.SeekTo(data);
    }

    // Set by Archive while it extracts: nothing would tell the caller that a written file was never checked.
    internal bool RequireVerifiedContent { get; set; }

    private bool NoteBadDescriptor(string name, long headerOffset, bool verified, bool truncated, long at)
    {
        if (!verified && RequireVerifiedContent)
        {
            return false;
        }

        AddDamage(truncated ? ZipDamageKind.Truncated : ZipDamageKind.DamagedEntry, headerOffset, at - headerOffset, name, verified
            ? "the data descriptor is cut off or damaged; the content is whole and matches its CRC-32"
            : "the data descriptor is cut off: the compressed data is whole, but there is no CRC-32 to check the content against");
        return true;
    }

    private void NoteExtraLength(string name, long headerOffset)
    {
        const string Reason = "the local header's extra field length is wrong; the data was located by where it has to end";
        if (_extraLengthNoted.Add(headerOffset))
        {
            AddDamage(ZipDamageKind.DamagedEntry, headerOffset, 0, name, Reason);
        }
    }

    // APPNOTE 4.5.1: records of id, size and data; fewer than four bytes at the end are padding.
    private static bool IsExtraChain(ReadOnlySpan<byte> extra)
    {
        while (extra.Length >= 4)
        {
            int size = BinaryPrimitives.ReadUInt16LittleEndian(extra[2..]);
            if (size > extra.Length - 4)
            {
                return false;
            }

            extra = extra[(4 + size)..];
        }

        return true;
    }

    // Forward reading with a damaged extra field: if the data does not end at a header where the lengths say, the first
    // header (or the end of the input) that an extra field of any length would allow is where it ends. Returns where the data
    // then starts, or null to take the header as it is.
    private async ValueTask<long?> FindDataByWhatFollowsAsync(long nameEnd, int extraLength, long compressed, bool async, CancellationToken ct)
    {
        long length = _stream.Length - _origin;
        long first = nameEnd + compressed;
        if (first > length)
        {
            return null;
        }

        byte[] window = new byte[(int)Math.Min(ushort.MaxValue + 4L, length - first)];
        Charge(window.Length);
        await ReadAtAsync(first, window, async, ct).ConfigureAwait(false);
        bool Ends(int i) => first + i == length
            || (i <= window.Length - 4 && BinaryPrimitives.ReadUInt32LittleEndian(window.AsSpan(i)) is ZipFormat.LocalSignature or ZipFormat.CentralSignature or ZipFormat.EndSignature);

        if (extraLength <= window.Length && Ends(extraLength))
        {
            return null;
        }

        for (int i = 0; i <= Math.Min(window.Length, ushort.MaxValue); i++)
        {
            if (Ends(i))
            {
                return nameEnd + i;
            }
        }

        return null;
    }

    // A damaged name length can make a header's name reach over the header that follows. Returns how far from the input's
    // position such a header starts inside the name, or 0. Nothing is consumed; the search ends at the first one found.
    private async ValueTask<int> FindHeaderInNameAsync(ZipInputBuffer buf, bool async, CancellationToken ct)
    {
        if (!await buf.EnsureAsync(ZipFormat.LocalHeaderSize, async, ct).ConfigureAwait(false))
        {
            return 0;
        }

        int nameEnd = ZipFormat.LocalHeaderSize + BinaryPrimitives.ReadUInt16LittleEndian(buf.Span[26..]);
        await buf.EnsureAsync(Math.Min(nameEnd + 3, ZipInputBuffer.Size), async, ct).ConfigureAwait(false);
        int from = ZipFormat.LocalHeaderSize;
        while (true)
        {
            // A signature that starts inside the name may end after it.
            int end = Math.Min(nameEnd + 3, buf.Available);
            int i = end > from ? buf.Span[from..end].IndexOf(s_localSignature) : -1;
            if (i < 0)
            {
                return 0;
            }

            if (await LooksLikeLocalHeaderAsync(buf, from + i, async, ct).ConfigureAwait(false))
            {
                return from + i;
            }

            from += i + s_localSignature.Length;
        }
    }

    // A header whose data would run past the end of the input cannot be a whole entry. If its size would also exceed
    // MaxTotalSize, listing it would refuse the archive: when another header lies within what it claims, it is skipped.
    private bool IsOverLimitAndCannotBeWhole(ZipInputBuffer buf, Rec r, long size) =>
        buf.CanSeek && r.SizeKnown && r.CompressedSize > _stream.Length - _origin - buf.Offset
        && size > Limits.MaxTotalSize - (_knownTotal - size) - _unknownTotal;

    // Decides whether the bytes at `offset` from the input's position, which start with a local header signature, are a header. The
    // fields are checked against what writers produce (APPNOTE 4.4), so that a signature that happens to occur inside
    // compressed data is rejected. Nothing is consumed.
    private async ValueTask<bool> LooksLikeLocalHeaderAsync(ZipInputBuffer buf, int offset, bool async, CancellationToken ct)
    {
        if (offset + ZipFormat.LocalHeaderSize > ZipInputBuffer.Size || !await buf.EnsureAsync(offset + ZipFormat.LocalHeaderSize, async, ct).ConfigureAwait(false))
        {
            return false;
        }

        ReadOnlySpan<byte> h = buf.Span[offset..];
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(h[4..]);
        ushort flags = BinaryPrimitives.ReadUInt16LittleEndian(h[6..]);
        ushort method = BinaryPrimitives.ReadUInt16LittleEndian(h[8..]);
        ushort date = BinaryPrimitives.ReadUInt16LittleEndian(h[12..]);
        uint comp32 = BinaryPrimitives.ReadUInt32LittleEndian(h[18..]);
        uint size32 = BinaryPrimitives.ReadUInt32LittleEndian(h[22..]);
        int nameLen = BinaryPrimitives.ReadUInt16LittleEndian(h[26..]);
        int extraLen = BinaryPrimitives.ReadUInt16LittleEndian(h[28..]);

        // 4.4.3: the version is a number such as 20 or 45 (2.0, 4.5). 4.4.4: bits 7 to 10 are unused, 14 and 15 reserved.
        if (version > 99 || (flags & 0xC780) != 0 || !KnownMethod(method) || nameLen == 0 || nameLen > MaxCandidateName)
        {
            return false;
        }

        // 4.4.6: a zero date is common (no date known); otherwise month and day must exist.
        if (date != 0 && (((date >> 5) & 15) is < 1 or > 12 || (date & 31) is < 1))
        {
            return false;
        }

        // A stored entry that is not encrypted and has no data descriptor has equal sizes.
        if (method == 0 && (flags & (ZipFormat.FlagDescriptor | 1)) == 0 && comp32 != size32)
        {
            return false;
        }

        int need = ZipFormat.LocalHeaderSize + nameLen + extraLen;
        Charge(nameLen + extraLen); // the checks below read this much; charging it bounds the total work on any input
        if (need > ZipInputBuffer.Size - offset || !await buf.EnsureAsync(offset + need, async, ct).ConfigureAwait(false))
        {
            return false;
        }

        h = buf.Span[offset..];
        ReadOnlySpan<byte> name = h.Slice(ZipFormat.LocalHeaderSize, nameLen);
        foreach (byte b in name)
        {
            if (b < 0x20 || b == 0x7F)
            {
                return false;
            }
        }

        if ((flags & 0x800) != 0 && !System.Text.Unicode.Utf8.IsValid(name))
        {
            return false;
        }

        // 4.5.1: the extra field is a chain of (id, size, data) records, and 4.5.3 puts the sizes of a header that
        // holds 0xFFFFFFFF in the zip64 record.
        ReadOnlySpan<byte> extra = h.Slice(ZipFormat.LocalHeaderSize + nameLen, extraLen);
        bool needZip64 = size32 == ZipFormat.Max32 || comp32 == ZipFormat.Max32;
        bool haveZip64 = false;
        int p = 0;
        while (extra.Length - p >= 4)
        {
            ushort id = BinaryPrimitives.ReadUInt16LittleEndian(extra[p..]);
            int size = BinaryPrimitives.ReadUInt16LittleEndian(extra[(p + 2)..]);
            if (size > extra.Length - p - 4)
            {
                return false;
            }

            if (id == ZipFormat.ExtraZip64 && size >= 16)
            {
                haveZip64 = true;
            }

            p += 4 + size;
        }

        return !needZip64 || haveZip64;
    }

    private static bool KnownMethod(ushort method) => method is (>= 0 and <= 6) or 8 or 9 or 10 or 12 or 14 or 18 or 19 or 20 or (>= 93 and <= 99);
}

/// <summary>Wraps an entry's content stream in recovery mode: a failure while reading is recorded in the reader's damage list and still raised.</summary>
internal sealed class ZipRecoveryEntryStream(ZipReader owner, ZipEntry entry, Stream inner, bool forward) : Stream
{
    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => Note(() => inner.Read(buffer, offset, count), count);

    public override int Read(Span<byte> buffer)
    {
        try
        {
            return Done(inner.Read(buffer), buffer.Length);
        }
        catch (CompressionFormatException ex)
        {
            owner.EntryFailed(entry, ex, forward);
            throw;
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        try
        {
            return Done(await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false), buffer.Length);
        }
        catch (CompressionFormatException ex)
        {
            owner.EntryFailed(entry, ex, forward);
            throw;
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Note(Func<int> read, int requested)
    {
        try
        {
            return Done(read(), requested);
        }
        catch (CompressionFormatException ex)
        {
            owner.EntryFailed(entry, ex, forward);
            throw;
        }
    }

    private int Done(int n, int requested)
    {
        if (n == 0 && requested > 0)
        {
            owner.EntryCompleted(forward);
        }

        return n;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }
}
