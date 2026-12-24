using System.Runtime.ExceptionServices;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Internal;

/// <summary>
/// The damage a reader has met in its folders. A folder is decoded from its start, so without this a caller that goes on
/// after an error would make the reader decode up to the damage again for every later file. Only the error is kept, and the
/// offset at or after which a file can get nothing. A file that starts before it is decoded again, as it has bytes to give.
/// </summary>
internal sealed class FolderFailures
{
    private static readonly object s_fromSource = new();

    private readonly Lock _gate = new(); // Reads of different folders may overlap after an entry stream is closed.
    private Dictionary<int, (long Point, ExceptionDispatchInfo Error)>? _folders;

    /// <summary>Marks an error as the source stream's doing, not the data's, so that it is not remembered.</summary>
    public static CompressionFormatException FromSource(CompressionFormatException error)
    {
        error.Data[s_fromSource] = true;
        return error;
    }

    /// <summary>
    /// Remembers that decoding <paramref name="folder"/> towards <paramref name="point"/> raised <paramref name="error"/>.
    /// Errors that need not come again are ignored: I/O and cancellation, and the expansion ratio, which is measured over
    /// everything the reader has read.
    /// </summary>
    public void Record(int folder, long point, Exception error)
    {
        bool damage = error switch
        {
            CompressionFormatException e => !e.Data.Contains(s_fromSource),
            CompressionLimitException e => e.LimitName != nameof(ArchiveLimits.MaxExpansionRatio),
            ArchiveUnsupportedException => true,
            CompressionDictionaryException => true,
            _ => false,
        };
        using var gate = _gate.EnterScope();
        if (damage && !(_folders is not null && _folders.TryGetValue(folder, out var known) && known.Point <= point))
        {
            (_folders ??= [])[folder] = (point, ExceptionDispatchInfo.Capture(error));
        }
    }

    /// <summary>Raises the folder's error again for a file that starts at <paramref name="start"/>, at or after the damage.</summary>
    public void ThrowIfBehind(int folder, long start)
    {
        ExceptionDispatchInfo? error = null;
        lock (_gate)
        {
            if (_folders is not null && _folders.TryGetValue(folder, out var known) && start >= known.Point)
            {
                error = known.Error;
            }
        }

        error?.Throw();
    }
}
