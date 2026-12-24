using System.Runtime.ExceptionServices;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Internal;

/// <summary>
/// The damage a reader has met in its folders. A folder is decoded from its start, so without this a caller that goes on
/// after an error would make the reader decode up to the damage again for every later file. Only the error is kept, and how
/// far a file has to reach to run into it.
/// </summary>
internal sealed class FolderFailures
{
    private static readonly object s_fromSource = new();

    private Dictionary<int, (long End, ExceptionDispatchInfo Error)>? _folders;

    /// <summary>Marks an error as the source stream's doing, not the data's, so that it is not remembered.</summary>
    public static CompressionFormatException FromSource(CompressionFormatException error)
    {
        error.Data[s_fromSource] = true;
        return error;
    }

    /// <summary>
    /// Remembers that decoding <paramref name="folder"/> up to <paramref name="end"/> raised <paramref name="error"/>.
    /// Errors that need not come again are ignored: I/O and cancellation, and the expansion ratio, which is measured over
    /// everything the reader has read.
    /// </summary>
    public void Record(int folder, long end, Exception error)
    {
        bool damage = error switch
        {
            CompressionFormatException e => !e.Data.Contains(s_fromSource),
            CompressionLimitException e => e.LimitName != nameof(ArchiveLimits.MaxExpansionRatio),
            ArchiveUnsupportedException => true,
            _ => false,
        };
        if (damage && !(_folders is not null && _folders.TryGetValue(folder, out var known) && known.End <= end))
        {
            (_folders ??= [])[folder] = (end, ExceptionDispatchInfo.Capture(error));
        }
    }

    /// <summary>Raises the folder's error again if a file that ends at <paramref name="end"/> would run into it.</summary>
    public void ThrowIfReached(int folder, long end)
    {
        if (_folders is not null && _folders.TryGetValue(folder, out var known) && end >= known.End)
        {
            known.Error.Throw();
        }
    }
}
