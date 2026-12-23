using System.Text;
using RecursiveAI.OneArchive.Zip;

namespace RecursiveAI.OneArchive.Internal;

// What a writer does with content passed beside an entry that has no room for it.
internal static class EntryContent
{
    // Throws ArgumentException when the content would be lost. Call it before anything is written, so the writer stays usable.
    // A symbolic link's data is its target, so content that is that same target loses nothing: another format's reader may
    // hand it over that way, in UTF-8 or (in zip) Latin-1.
    public static async ValueTask RefuseDroppedAsync(ArchiveEntry entry, Stream? content, bool async, CancellationToken cancellationToken)
    {
        string? what = entry.Kind switch
        {
            ArchiveEntryKind.Directory => "a directory, which has no content",
            ArchiveEntryKind.Symlink => "a symbolic link; its only content is the target given in LinkTarget",
            ArchiveEntryKind.HardLink => "a hard link, which has no content of its own",
            ArchiveEntryKind.CharacterDevice or ArchiveEntryKind.BlockDevice => "a device, which has no content",
            ArchiveEntryKind.Fifo => "a FIFO, which has no content",
            _ => null,
        };

        // A zip can hold data under a directory's name although APPNOTE 4.3.8 forbids it. The zip reader hands that data
        // over, and copying such an archive has always worked, so it is left behind rather than refused.
        bool emptyFile = entry.Kind == ArchiveEntryKind.File && entry.Size == 0;
        if ((what is null && !emptyFile) || content is not { CanRead: true } || entry is ZipEntry { Kind: ArchiveEntryKind.Directory })
        {
            return;
        }

        string? target = entry.Kind == ArchiveEntryKind.Symlink ? entry.LinkTarget : null;
        int limit = target is null ? 0 : Encoding.UTF8.GetByteCount(target); // no encoding of the target is longer
        byte[] data = new byte[limit + 1];
        int got = 0;
        while (got < data.Length)
        {
            int n = async
                ? await content.ReadAsync(data.AsMemory(got), cancellationToken).ConfigureAwait(false)
                : content.Read(data, got, data.Length - got);
            if (n <= 0)
            {
                break;
            }

            got += n;
        }

        if (got > 0 && (got > limit || PathRules.DecodeName(data.AsSpan(0, got)) != target))
        {
            // Some readers report 0 for a length they do not know (a compressed single file, a zip read forward-only).
            throw new ArgumentException(
                what is null
                    ? $"The content of '{entry.Name}' is longer than the entry's size of 0; set Size to the content's length, reading the content first if its source does not state it."
                    : $"'{entry.Name}' is {what}.",
                nameof(content));
        }
    }
}
