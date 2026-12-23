using System.Text;

namespace RecursiveAI.OneArchive.Zip;

/// <summary>A zip compression method id (PKWARE APPNOTE 4.4.5). Other values may be read from an archive and are listed but not extracted.</summary>
public enum ZipMethod : ushort
{
    /// <summary>Stored without compression.</summary>
    Store = 0,

    /// <summary>Deflate (RFC 1951).</summary>
    Deflate = 8,

    /// <summary>Deflate64 (APPNOTE 5.6): Deflate with a 64 KiB window and longer matches.</summary>
    Deflate64 = 9,

    /// <summary>bzip2. Read and written.</summary>
    BZip2 = 12,

    /// <summary>LZMA with the APPNOTE 5.8 header. Read only.</summary>
    Lzma = 14,

    /// <summary>Zstandard (RFC 8878), one frame per entry.</summary>
    Zstd = 93,

    /// <summary>xz. Read only.</summary>
    Xz = 95,

    /// <summary>PPMd variant I revision 1 (APPNOTE 5.10): a two-byte parameter header, then the range-coded data.</summary>
    Ppmd = 98,

    /// <summary>WinZip AES encryption wrapper (the real method is inside the AES extra field). Read and written with a password.</summary>
    Aes = 99,
}

/// <summary>One record of an extra field area: a 16-bit header id and its data (APPNOTE 4.5.1).</summary>
/// <param name="Id">The header id, for example 0x5455 for the extended timestamp.</param>
/// <param name="Data">The record's data, without the id and size.</param>
public readonly record struct ZipExtraField(ushort Id, ReadOnlyMemory<byte> Data);

/// <summary>A zip entry with the header fields the archive carried.</summary>
/// <remarks>
/// <see cref="ArchiveEntry.Size"/> is the uncompressed size. When the archive is read forward-only and the entry's sizes
/// follow its data in a data descriptor, the size is not known at this point: <see cref="IsSizeKnown"/> is false and
/// <see cref="ArchiveEntry.Size"/> is 0; the content stream still ends at the right place.
/// </remarks>
public sealed class ZipEntry : ArchiveEntry
{
    private static readonly IReadOnlyList<ZipExtraField> s_noFields = [];

    /// <summary>Gets the compression method as the headers state it. For a WinZip AES entry this is <see cref="ZipMethod.Aes"/>; see <see cref="CompressionMethod"/>.</summary>
    public ZipMethod Method { get; init; }

    /// <summary>Gets the general purpose bit flag (APPNOTE 4.4.4).</summary>
    public ushort Flags { get; init; }

    /// <summary>Gets the CRC-32 of the uncompressed data as stored in the header. Zero while it is unknown (<see cref="IsSizeKnown"/> is false).</summary>
    public uint Crc32 { get; init; }

    /// <summary>Gets the compressed size in bytes. Zero while it is unknown (<see cref="IsSizeKnown"/> is false).</summary>
    public long CompressedSize { get; init; }

    /// <summary>Gets the "version made by" field: the host system in the high byte, the zip specification version times ten in the low byte.</summary>
    public ushort VersionMadeBy { get; init; }

    /// <summary>Gets the "version needed to extract" field.</summary>
    public ushort VersionNeeded { get; init; }

    /// <summary>Gets the host system that made the entry (0 for FAT, 3 for Unix, 10 for NTFS, and so on).</summary>
    public byte HostSystem => (byte)(VersionMadeBy >> 8);

    /// <summary>Gets the internal file attributes (bit 0: probably text).</summary>
    public ushort InternalAttributes { get; init; }

    /// <summary>Gets the external file attributes. For a Unix host the high 16 bits are the file mode, including the file type.</summary>
    public uint ExternalAttributes { get; init; }

    /// <summary>Gets the entry's comment (empty if none). Only the central directory carries comments.</summary>
    public string Comment { get; init; } = string.Empty;

    /// <summary>Gets the offset of the entry's local header from the start of the archive; -1 when the entry was read forward-only and the position is not tracked by the format.</summary>
    public long LocalHeaderOffset { get; init; }

    /// <summary>Gets the name exactly as stored, before decoding.</summary>
    public ReadOnlyMemory<byte> RawName { get; init; }

    /// <summary>Gets the comment exactly as stored, before decoding (empty if none, and always empty for entries read forward-only, which never see the central directory).</summary>
    public ReadOnlyMemory<byte> RawComment { get; init; }

    /// <summary>Gets the DOS time field of the header (APPNOTE 4.4.6) as stored: hour, minute and two-second units packed in 16 bits.</summary>
    public ushort DosTime { get; init; }

    /// <summary>Gets the DOS date field of the header (APPNOTE 4.4.6) as stored: year since 1980, month and day packed in 16 bits.</summary>
    public ushort DosDate { get; init; }

    /// <summary>Gets the uncompressed size the header declares, for every kind of entry (<see cref="ArchiveEntry.Size"/> is 0 for directories and links). Zero while it is unknown (<see cref="IsSizeKnown"/> is false).</summary>
    public long UncompressedSize => DeclaredSize;

    /// <summary>Gets the records of the extra field (central directory copy when the archive was read from its directory, the local header's otherwise).</summary>
    public IReadOnlyList<ZipExtraField> ExtraFields { get; init; } = s_noFields;

    /// <summary>Gets a value indicating whether the name is flagged as UTF-8 (bit 11).</summary>
    public bool IsUtf8Name => (Flags & 0x800) != 0;

    /// <summary>Gets a value indicating whether the sizes and CRC follow the data in a data descriptor (bit 3).</summary>
    public bool HasDataDescriptor => (Flags & 8) != 0;

    /// <summary>Gets a value indicating whether the entry is encrypted (bit 0, strong encryption, or the AES wrapper method).</summary>
    public bool IsEncrypted => (Flags & 0x41) != 0 || Method == ZipMethod.Aes;

    /// <summary>Gets how the entry's data is encrypted. Listing an encrypted archive needs no password; reading the data does.</summary>
    public ZipEncryption Encryption => ZipEncryptionInfo.Inspect(Flags, (ushort)Method, ExtraFields).Kind;

    /// <summary>Gets the WinZip AES version (1 for AE-1, 2 for AE-2) of an AES-encrypted entry, otherwise 0.</summary>
    public int AesVersion => ZipEncryptionInfo.Inspect(Flags, (ushort)Method, ExtraFields).AesVersion;

    /// <summary>Gets the compression method of the data inside the encryption. For an AES entry <see cref="Method"/> is <see cref="ZipMethod.Aes"/> and this is the real method; otherwise it equals <see cref="Method"/>.</summary>
    public ZipMethod CompressionMethod => (ZipMethod)ZipEncryptionInfo.Inspect(Flags, (ushort)Method, ExtraFields).ActualMethod;

    /// <summary>Gets a value indicating whether the entry has a zip64 extended information field.</summary>
    public bool UsesZip64 { get; init; }

    /// <summary>Gets a value indicating whether <see cref="ArchiveEntry.Size"/> and <see cref="CompressedSize"/> are known when the entry is listed. False only for forward-only reads of entries with a data descriptor.</summary>
    public bool IsSizeKnown { get; init; } = true;

    // The first byte after this entry's data that belongs to something else (the next local header, or the central
    // directory). A local header whose data would run past it is an overlap.
    internal long Boundary { get; init; }

    // The uncompressed size the header declares, kept for entries (links, directories) whose public Size is zero.
    internal long DeclaredSize { get; init; }

    // Set by a reader in lazy directory mode, which keeps no table of its entries: the token says which reader made this one.
    internal object? Owner { get; init; }
}

/// <summary>Options for <see cref="ZipReader"/> and the zip part of <see cref="ArchiveOpenOptions"/>.</summary>
public sealed class ZipReaderOptions
{
    /// <summary>Gets a shared instance with every option at its default.</summary>
    public static ZipReaderOptions Default { get; } = new();

    /// <summary>Gets the limits applied while reading. Default: <see cref="ArchiveLimits.Default"/>.</summary>
    public ArchiveLimits Limits { get; init; } = ArchiveLimits.Default;

    /// <summary>
    /// Gets the password for encrypted entries (WinZip AES and traditional zip encryption); passwords are encoded as UTF-8.
    /// Default empty: encrypted entries can be listed but opening one raises <see cref="ArchivePasswordException"/>.
    /// A string or a char array converts to it.
    /// </summary>
    public ArchivePassword Password { get; init; }

    /// <summary>Gets a value indicating whether entry data is checked against the CRC-32 and sizes in the headers. Default true. A mismatch raises <see cref="RecursiveAI.OneCompress.CompressionFormatException"/> when the last byte is read.</summary>
    public bool VerifyChecksum { get; init; } = true;

    /// <summary>
    /// Gets a value indicating whether the reader walks local headers from the start even when the stream can seek.
    /// Default false: a seekable stream is read through its central directory, which is authoritative.
    /// </summary>
    public bool ForceStreaming { get; init; }

    /// <summary>
    /// Gets the most bytes of central directory the reader holds in memory (names, extra fields and comments of every entry).
    /// Default 128 MiB. Not applied with <see cref="LazyDirectory"/>. A larger directory raises <see cref="RecursiveAI.OneCompress.CompressionLimitException"/>.
    /// </summary>
    public long MaxCentralDirectorySize { get; init; } = 128L << 20;

    /// <summary>
    /// Gets a value indicating whether a seekable stream's central directory is read as the entries are asked for, instead of
    /// being loaded whole. Default false. When true the reader's memory does not grow with the number of entries (archives with
    /// hundreds of thousands of them, such as mail exports): it holds the record being returned and one more, and
    /// <see cref="ZipReader.OpenEntryStream(ArchiveEntry)"/> opens any entry it returned earlier by seeking to its local header.
    /// </summary>
    /// <remarks>
    /// <para>The directory is still checked as a whole before the first entry is returned (every record parses, the offsets and sizes are
    /// consistent, no two entries share or overlap data, and with <see cref="Recovery"/> every local header is where the directory says),
    /// by reading it once without keeping it; the entries, their order and the errors are those of the default mode. What differs:
    /// <list type="bullet">
    /// <item><see cref="MaxCentralDirectorySize"/> does not apply, since the directory is never held;</item>
    /// <item>a symbolic link's target is read when its entry is returned rather than when the archive is opened, so a link whose data is damaged fails at that entry;</item>
    /// <item>when the directory lists the local headers out of offset order, the reader keeps their offsets (8 bytes per entry) to find each entry's neighbour;</item>
    /// <item>the reader walks the directory once, as before; an entry it returned stays openable with <see cref="ZipReader.OpenEntryStream(ArchiveEntry)"/> at any later time, for as long as the caller keeps the <see cref="ZipEntry"/> (the reader itself keeps none).</item>
    /// </list>
    /// It has no effect on a stream that cannot seek or with <see cref="ForceStreaming"/>.</para>
    /// </remarks>
    public bool LazyDirectory { get; init; }

    /// <summary>Gets the encoding for names that are not flagged UTF-8 and have no Unicode path field. Default <see langword="null"/>: IBM code page 437, as APPNOTE 4.4.17 says.</summary>
    public Encoding? LegacyNameEncoding { get; init; }

    /// <summary>
    /// Gets a value indicating whether the reader recovers what it can from a damaged archive. Default false: every
    /// malformation is a typed error. When true, the reader
    /// <list type="bullet">
    /// <item>scans forward for the next local file header (APPNOTE 4.3.7) when it finds other bytes where a header is expected, and resumes at the first candidate whose fields are plausible;</item>
    /// <item>falls back to reading the local headers when a seekable stream has no usable end record or central directory;</item>
    /// <item>reports an entry whose data is truncated or fails its checks, and goes on with the next entry.</item>
    /// </list>
    /// Everything it skipped or found damaged is listed in <see cref="ZipReader.Damage"/>. All other limits still apply. Damage inside a
    /// compressed stream is not repaired: that entry stays damaged (reading it raises <see cref="RecursiveAI.OneCompress.CompressionFormatException"/>).
    /// An entry that is skipped without being read is not checked. A header is only recognized when its name and extra field are
    /// together at most 64 KiB minus 30 bytes and its name at most 4096 bytes.
    /// </summary>
    public bool Recovery { get; init; }

    /// <summary>
    /// Gets the most bytes recovery may skip over, scan a second time, or examine as names and extra fields of candidate headers, in total. Default 1 GiB. The scan is linear in the input; this bounds
    /// its work. Exceeding it raises <see cref="RecursiveAI.OneCompress.CompressionLimitException"/>. Only used when <see cref="Recovery"/> is true.
    /// </summary>
    public long MaxRecoveryBytes { get; init; } = 1L << 30;
}

/// <summary>What <see cref="ZipDamage"/> describes.</summary>
public enum ZipDamageKind
{
    /// <summary>Bytes that are not part of any entry were skipped to reach the next local header.</summary>
    SkippedBytes = 0,

    /// <summary>The end record or central directory is missing or unusable; the archive was read through its local headers.</summary>
    DirectoryUnusable = 1,

    /// <summary>
    /// Something of an entry is damaged. Its data may not decode, or have the wrong size or CRC-32, and then reading it raises
    /// <see cref="OneCompress.CompressionFormatException"/>; or a header field or data descriptor is damaged and the content
    /// is still delivered (see <see cref="ZipDamage.Reason"/>).
    /// </summary>
    DamagedEntry = 2,

    /// <summary>The archive ends inside an entry, or before the central directory.</summary>
    Truncated = 3,
}

/// <summary>One thing recovery skipped or found damaged. See <see cref="ZipReaderOptions.Recovery"/>.</summary>
/// <param name="Kind">What happened.</param>
/// <param name="Offset">The archive offset where it starts (the entry's local header for a damaged entry).</param>
/// <param name="Length">The bytes it covers; zero when it marks a place (the end of a truncated archive, an unusable directory).</param>
/// <param name="EntryName">The name of the damaged entry; <see langword="null"/> when no entry is involved.</param>
/// <param name="Reason">A short description of what was expected and not found.</param>
public readonly record struct ZipDamage(ZipDamageKind Kind, long Offset, long Length, string? EntryName, string Reason);

/// <summary>When the writer uses zip64 structures.</summary>
public enum ZipZip64Mode
{
    /// <summary>Only where a value does not fit: an entry of 3.75 GiB or more gets a zip64 field in its local header; the directory gets zip64 fields for the values that overflow; the zip64 end record is written when the entry count is 65535 or more or an offset or size overflows.</summary>
    Auto = 0,

    /// <summary>Every local header carries a zip64 field and the zip64 end record is always written.</summary>
    Always = 1,

    /// <summary>Never; an entry or archive that does not fit raises <see cref="ArgumentException"/>.</summary>
    Never = 2,
}

/// <summary>Whether the writer puts sizes and CRC in the local header or after the data.</summary>
public enum ZipDataDescriptorMode
{
    /// <summary>Descriptors when the output cannot seek, and local headers patched in place when it can.</summary>
    Auto = 0,

    /// <summary>Always write a data descriptor after the data (bit 3). The bytes are the same for any output stream.</summary>
    Always = 1,

    /// <summary>Never; needs an output that can seek.</summary>
    Never = 2,
}

/// <summary>Options for <see cref="ZipWriter"/>.</summary>
public sealed class ZipWriterOptions
{
    /// <summary>Gets the method for file entries with content. Default <see cref="ZipMethod.Deflate"/>. Store, Deflate, Deflate64 and Zstd can be written. Directories, links and empty files are stored.</summary>
    public ZipMethod Method { get; init; } = ZipMethod.Deflate;

    /// <summary>
    /// Gets the PPMd parameters for <see cref="ZipMethod.Ppmd"/> entries: order, model memory (a whole number of MiB from 1 to 256) and restore method.
    /// Default <see langword="null"/>: the parameters of 7-Zip's level (<see cref="Level"/>, default 5). As 7-Zip does, a small entry gets a smaller model than asked for
    /// (the smallest power of two that is at least 16 times the entry's size, rounded up to whole MiB), which does not change the compressed bytes' meaning but keeps small entries cheap. Documented in <c>docs/ppmd.md</c>.
    /// </summary>
    public RecursiveAI.OneCompress.Ppmd.PpmdIOptions? Ppmd { get; init; }

    /// <summary>Gets the compression level in the numbering of the reference tool. Default <see langword="null"/>: Deflate 6, Deflate64 6, Zstandard 3. Deflate64 has levels 0 to 9; higher values mean 9.</summary>
    public int? Level { get; init; }

    /// <summary>Gets when zip64 structures are used. Default <see cref="ZipZip64Mode.Auto"/>.</summary>
    public ZipZip64Mode Zip64 { get; init; }

    /// <summary>Gets whether data descriptors are used. Default <see cref="ZipDataDescriptorMode.Auto"/>.</summary>
    public ZipDataDescriptorMode DataDescriptors { get; init; }

    /// <summary>Gets the archive comment, written UTF-8 encoded; at most 65535 bytes. Default none.</summary>
    public string? Comment { get; init; }

    /// <summary>
    /// Gets the password. When it is not empty, every file and symbolic link entry is encrypted with WinZip AES (directories
    /// are not). Passwords are encoded as UTF-8. Traditional zip encryption is never written. Default none: no encryption.
    /// An empty string, array or block is refused by the <see cref="ZipWriter"/> constructor with <see cref="ArgumentException"/>.
    /// </summary>
    public ArchivePassword Password { get; init; }

    /// <summary>Gets the AES key size used with <see cref="Password"/>. Default <see cref="ZipAesStrength.Aes256"/>.</summary>
    public ZipAesStrength AesStrength { get; init; } = ZipAesStrength.Aes256;

    /// <summary>Gets the AES format version used with <see cref="Password"/>. Default <see cref="ZipAesVersion.Ae2"/>.</summary>
    public ZipAesVersion AesVersion { get; init; } = ZipAesVersion.Ae2;

    /// <summary>
    /// Gets a function that fills the span it is given with the salt of one entry's encryption. Default <see langword="null"/>:
    /// cryptographically random bytes. This exists so tests and cross-platform comparisons can make encrypted output
    /// reproducible; a fixed or repeated salt weakens the encryption and must not be used for real archives.
    /// </summary>
    public Action<Span<byte>>? RandomBytes { get; init; }
}
