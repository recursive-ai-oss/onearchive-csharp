
namespace RecursiveAI.OneArchive;

/// <summary>
/// Limits that bound what a hostile archive can make a reader or extractor do. All are on by default; raise them
/// knowingly. A limit that is hit raises <see cref="RecursiveAI.OneCompress.CompressionLimitException"/> with
/// <c>LimitName</c> set to the property's name, never a truncated result.
/// </summary>
public sealed class ArchiveLimits
{
    // What a byte of compressed data decoded over and above CompressedDataAllowance times the archive's own length counts for
    // against MaxTotalSize: a block can spend far more compressed data than it gives, and takes time for all of it. The
    // allowance lets an ordinary archive go back over a large part of itself a few times.
    internal const long CompressedDataWeight = 32;
    internal const long CompressedDataAllowance = 4;

    /// <summary>The default for <see cref="MaxTotalSize"/>: 1 GiB.</summary>
    public const long DefaultMaxTotalSize = 1L << 30;

    /// <summary>The default for <see cref="MaxEntryCount"/>: 100,000.</summary>
    public const int DefaultMaxEntryCount = 100_000;

    /// <summary>The default for <see cref="MaxPathLength"/>: 4096 characters.</summary>
    public const int DefaultMaxPathLength = 4096;

    /// <summary>The default for <see cref="MaxPathDepth"/>: 64 components.</summary>
    public const int DefaultMaxPathDepth = 64;

    /// <summary>The default for <see cref="MaxExpansionRatio"/>: 1000.</summary>
    public const long DefaultMaxExpansionRatio = 1000;

    /// <summary>The default for <see cref="MaxWindowSize"/>: 128 MiB.</summary>
    public const long DefaultMaxWindowSize = 128L << 20;

    /// <summary>The default for <see cref="MaxPpmdMemorySize"/>: 256 MiB.</summary>
    public const long DefaultMaxPpmdMemorySize = 256L << 20;

    /// <summary>
    /// The number of produced bytes below which the expansion ratio is not checked: 32 MiB. A tiny archive that
    /// legitimately expands a lot is not a threat until it has expanded a lot.
    /// </summary>
    public const long ExpansionRatioGraceBytes = 32L << 20;

    /// <summary>Gets the shared default limits.</summary>
    public static ArchiveLimits Default { get; } = new();

    /// <summary>
    /// Gets shared limits for very large archives, such as mail or backup exports with a million entries and tens of gigabytes of
    /// content: <see cref="MaxEntryCount"/> 4,000,000 and <see cref="MaxTotalSize"/> 256 GiB. Every other limit keeps its default,
    /// so the expansion-ratio, path length, path depth, window and PPMd memory protections stay on and a decompression bomb is
    /// still refused once it has expanded past <see cref="ExpansionRatioGraceBytes"/> at more than <see cref="MaxExpansionRatio"/> to one.
    /// <para>Raising the entry count is only safe for memory when the reader does not keep an object per entry. For zip that means
    /// <see cref="Zip.ZipReaderOptions.LazyDirectory"/>; the default zip reader holds about 600 bytes per entry, so 4,000,000 entries
    /// would be about 2.4 GB. Extraction holds no per-entry state except the directories it has made (and, for tar, the files a hard
    /// link may name). Keep <see cref="Default"/> for archives from untrusted sources that are not expected to be large.</para>
    /// </summary>
    public static ArchiveLimits LargeArchive { get; } = new() { MaxEntryCount = LargeArchiveMaxEntryCount, MaxTotalSize = LargeArchiveMaxTotalSize };

    /// <summary>The <see cref="MaxEntryCount"/> of <see cref="LargeArchive"/>: 4,000,000, four times a million-entry export.</summary>
    public const int LargeArchiveMaxEntryCount = 4_000_000;

    /// <summary>The <see cref="MaxTotalSize"/> of <see cref="LargeArchive"/>: 256 GiB.</summary>
    public const long LargeArchiveMaxTotalSize = 256L << 30;

    /// <summary>
    /// Gets the most content bytes all entries together may declare, counting a sparse file at its full size.
    /// The sum of declared sizes is checked as each header is read, before any data is. Extraction also holds every byte it
    /// writes to this limit, including the copies it makes for hard links (tar, and RAR5 hard link and file copy records),
    /// which declare no size of their own; a copy that would pass it is not started. The cab, 7z and tar readers also hold to
    /// it, in sums of their own, work that no entry accounts for: data decoded again or in passing, the middle streams of
    /// coder chains, and long extended headers. Default 1 GiB.
    /// </summary>
    public long MaxTotalSize { get; init; } = DefaultMaxTotalSize;

    /// <summary>
    /// Gets the most entries an archive may hold. The 7z reader also holds its folders to it, and its packed streams to four
    /// times it. Extraction also holds to this number, counted apart from the entries, the directories it creates only because
    /// an entry's path needs them (counted as each is created, also when a later entry names it). Default 100,000.
    /// </summary>
    public int MaxEntryCount { get; init; } = DefaultMaxEntryCount;

    /// <summary>Gets the longest entry name or link target, in characters. Default 4096.</summary>
    public int MaxPathLength { get; init; } = DefaultMaxPathLength;

    /// <summary>Gets the most components (directory levels plus the final name) an entry name may have. Default 64.</summary>
    public int MaxPathDepth { get; init; } = DefaultMaxPathDepth;

    /// <summary>
    /// Gets the most bytes the reader may produce per byte of compressed input (tar bytes plus the holes of sparse
    /// files, against bytes read from the archive file). Checked only once more than
    /// <see cref="ExpansionRatioGraceBytes"/> were produced. Default 1000. Applies to archives opened through
    /// <see cref="Archive"/>; zero or negative turns the check off.
    /// </summary>
    public long MaxExpansionRatio { get; init; } = DefaultMaxExpansionRatio;

    /// <summary>
    /// Gets the largest decompression window a compressed archive may declare, which bounds the decoder's memory: a decoder's window
    /// grows with the data it has produced, up to what the stream declares, and is not reserved from the header.
    /// Default 128 MiB (every Zstandard level, xz preset 9 and brotli window). 7z LZMA and LZMA2 folders are bounded by
    /// <see cref="SevenZip.SevenZipReaderOptions.MaxDictionarySize"/> instead.
    /// </summary>
    public long MaxWindowSize { get; init; } = DefaultMaxWindowSize;

    /// <summary>
    /// Gets the largest PPMd model an archive may declare, which bounds the decoder's memory: the decoder allocates all of it before it reads data.
    /// An entry that declares more raises <see cref="RecursiveAI.OneCompress.CompressionLimitException"/> and nothing is allocated.
    /// Default 256 MiB, the most a zip method 98 header can state and above 7-Zip's highest 7z level (64 MiB).
    /// </summary>
    public long MaxPpmdMemorySize { get; init; } = DefaultMaxPpmdMemorySize;
}
