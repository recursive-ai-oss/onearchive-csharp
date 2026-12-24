namespace RecursiveAI.OneArchive.Internal;

/// <summary>
/// Decoding that no entry accounts for: a file can make a reader decode far more than the content it declares. Readers hold
/// such bytes to <see cref="ArchiveLimits.MaxTotalSize"/>, those that go into a decompressor counted <see cref="Weight"/> times.
/// </summary>
internal static class HiddenWork
{
    /// <summary>
    /// A byte of compressed data can cost tens of times what a byte of content does (a run of empty Deflate blocks, each
    /// building its own code tables), so it counts this many times.
    /// </summary>
    public const long Weight = 32;
}
