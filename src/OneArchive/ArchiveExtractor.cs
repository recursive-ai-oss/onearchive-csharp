using System.Buffers;
using System.Runtime.ExceptionServices;
using RecursiveAI.OneArchive.Tar;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive;

/// <summary>The outcome of an extraction: how many entries were created, how many were skipped and how many content bytes were written. Returned by <see cref="Archive.Extract(string, string, ArchiveExtractOptions?, System.Threading.CancellationToken)"/>; a limit or safety failure throws instead and never produces a partial result.</summary>
public sealed class ArchiveExtractResult
{
    internal const int MaxDamagedNames = 1000;

    internal ArchiveExtractResult(int extracted, int skipped, long bytes, int damaged = 0, IReadOnlyList<string>? damagedNames = null)
    {
        EntriesDamaged = damaged;
        DamagedEntryNames = damagedNames ?? [];
        EntriesExtracted = extracted;
        EntriesSkipped = skipped;
        BytesWritten = bytes;
    }

    /// <summary>Gets the number of entries that were created (directories, files and links).</summary>
    public int EntriesExtracted { get; }

    /// <summary>Gets the number of entries that were skipped by a filter or by a policy set to skip.</summary>
    public int EntriesSkipped { get; }

    /// <summary>Gets the number of file entries a recovering reader flagged as damaged, whether they were then written or skipped (see <see cref="ArchiveExtractOptions.DamagedEntries"/>). Zero when nothing was repaired.</summary>
    public int EntriesDamaged { get; }

    /// <summary>Gets the names of the first 1,000 damaged entries, in archive order.</summary>
    public IReadOnlyList<string> DamagedEntryNames { get; }

    /// <summary>Gets the number of content bytes written from the archive's entries. Sparse holes and the copies made for hard links
    /// are not counted here; the copies do count against <see cref="ArchiveLimits.MaxTotalSize"/>.</summary>
    public long BytesWritten { get; }
}

// Lets tests run the handling of Windows' two kinds of link on any platform: with it set, every link made counts as a
// file link.
internal sealed class LinkKindHook
{
    public Action? BeforeRemaking { get; init; }

    // Runs as each link made under the Safe policy is checked at the end.
    public Action<string>? Checking { get; init; }

    public List<string> Remade { get; } = [];
}

/// <summary>
/// The extraction engine shared by every container: turns the entries of an <see cref="ArchiveReader"/> into files
/// under a target directory, applying the safety rules in <see cref="ArchiveExtractOptions"/>.
/// </summary>
internal sealed class ArchiveExtractor
{
    private readonly ArchiveExtractOptions _options;
    private readonly string _format;
    private readonly string _root;
    private readonly bool _followsOut;
    private readonly int _maxResolvedLength;

    // Directories already checked to be real directories (not links), so a million files in a thousand folders cost a thousand
    // checks. Only a cache: when it grows past the cap it is emptied and the checks run again, which is slower but just as safe.
    private const int SafeDirCacheLimit = 1 << 16;

    private readonly HashSet<string> _safeDirs = new(StringComparer.Ordinal);

    // Following links on disk costs a file-system call per component, and links can chain, so the total is bounded: a fixed
    // amount plus a share for every entry, far more than archives with ordinary links use. A call costs more the deeper its
    // path is, so a component far down a tree counts for more than one step (PathRules.DepthSurcharge).
    private const string LinkStepsLimit = "LinkResolutionSteps";
    private const long LinkStepsBase = 1 << 18;
    private const long LinkStepsPerEntry = 16;
    private long _linkSteps;
    private long _entries;

    // Where links already followed lead, so that they are not followed again. Emptied whenever a link is made or removed.
    private readonly Dictionary<string, string> _linkLeadsTo = new(StringComparer.Ordinal);

    // On Windows a link says whether it leads to a file or to a directory, and only the right kind can be opened. The
    // paths where links were made, to be looked at again once nothing else will be created. Only the path is kept: the file
    // system takes several spellings for one name, so what is at a path by then may have been made under another one.
    private readonly HashSet<string> _windowsLinks = new(StringComparer.Ordinal);

    // Links made under the Safe policy, looked at again once nothing else will be created.
    private readonly List<(string Path, string Entry)> _safeLinks = [];

    // Files extracted so far, by archive path, so that a hard link can name one. Null for formats that have no hard links
    // (zip, 7z, cab, ar, ISO, single streams): holding a path per entry would cost memory that grows with the entry count for nothing.
    private readonly Dictionary<string, string>? _files;
    private readonly List<(string Path, UnixFileMode? Mode, DateTimeOffset? Time)> _directories = [];

    // The topmost directories this run made: whatever lies under one of them was made by this run too. Only these get an
    // entry's mode and time, unless existing files are being overwritten.
    private readonly HashSet<string> _made = new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private int _extracted;
    private int _skipped;
    private long _bytes;

    // Bytes written as copies for hard links: held to MaxTotalSize with the rest, but not part of BytesWritten.
    private long _copied;

    // Directories made only because an entry's path needed them: no entry count bounds these.
    private int _impliedDirectories;
    private int _damaged;
    private readonly List<string> _damagedNames = [];

    public ArchiveExtractor(string targetDirectory, ArchiveExtractOptions options, string format, bool canHaveHardLinks = true)
    {
        _files = canHaveHardLinks ? new Dictionary<string, string>(StringComparer.Ordinal) : null;
        _options = options;
        _format = format;
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        Directory.CreateDirectory(full);

        // Work from where the target really is, so that paths reached through links can be compared with it.
        string? real = Internal.PathRules.FollowLinks(Path.GetPathRoot(full)!, full, long.MaxValue, Internal.PathRules.MaxResolvedLength, null, out _, out _);
        _root = real is not null && Directory.Exists(real) ? Path.TrimEndingDirectorySeparator(real) : full;

        // Links that lead out of the target are only followed when both options that ask for it are set.
        _followsOut = options.AllowWriteThroughSymlinks && options.Symlinks == LinkPolicy.Unsafe;

        // A link leading further than the longest name allowed below the target is refused rather than followed.
        long longest = (long)_root.Length + Math.Max(options.Limits.MaxPathLength, ArchiveLimits.DefaultMaxPathLength);
        _maxResolvedLength = (int)Math.Min(longest, Internal.PathRules.MaxResolvedLength);
    }

    public async ValueTask<ArchiveExtractResult> RunAsync(ArchiveReader reader, bool async, CancellationToken ct)
    {
        bool linksChecked = false;
        bool directoriesApplied = false;
        try
        {
            while (true)
            {
                ArchiveEntry? entry = async
                    ? await reader.GetNextEntryAsync(ct).ConfigureAwait(false)
                    : reader.GetNextEntry(ct);
                if (entry is null)
                {
                    break;
                }

                ct.ThrowIfCancellationRequested();
                _entries++;
                await ExtractEntryAsync(reader, entry, async, ct).ConfigureAwait(false);
            }

            linksChecked = true;
            var (removed, overBudget) = RemoveStrayLinks();

            // A link already found wanting is what gets reported, whatever fails while the rest is finished.
            bool failed = removed is not null || overBudget;
            BestEffort(MarkDirectoryLinks, failed);

            // Directory permissions and times go last: a read-only directory must not stop its own contents, and
            // writing files changes a directory's time. Every entry is out by now, so they are applied even when a
            // removed link is about to be reported.
            for (int i = _directories.Count - 1; i >= 0; i--)
            {
                var (path, mode, time) = _directories[i];
                BestEffort(() => ApplyMetadata(path, mode, time, isDirectory: true), failed);
            }

            directoriesApplied = true;

            if (overBudget)
            {
                throw LinkStepsExceeded();
            }

            if (removed is not null)
            {
                throw new ArchiveSafetyException(_format, "link-escape", removed, "the symbolic link leads outside the target directory through links made after it, or too far to check, and was removed");
            }
        }
        finally
        {
            // An extraction that stops early must not leave such a link either. Its own error is the one reported.
            // A link that cannot be checked within the budget is removed as well.
            if (!linksChecked)
            {
                BestEffort(() => RemoveStrayLinks(), true);
                BestEffort(MarkDirectoryLinks, true);
            }

            // Nor may it leave a directory open to more than its entry allows.
            if (!directoriesApplied)
            {
                ApplyRemainingDirectories();
            }
        }

        return new ArchiveExtractResult(_extracted, _skipped, _bytes, _damaged, _damagedNames);
    }

    private void ApplyRemainingDirectories()
    {
        for (int i = _directories.Count - 1; i >= 0; i--)
        {
            var (path, mode, time) = _directories[i];
            BestEffort(() => ApplyMetadata(path, mode, time, isDirectory: true), true);
        }
    }

    // Runs a step of finishing up. With an error already on its way out, whatever the step throws is dropped: it must not
    // take that error's place.
    private static void BestEffort(Action step, bool failed)
    {
        try
        {
            step();
        }
        catch (Exception) when (failed)
        {
        }
    }

    private ArchiveSafetyException Unsafe(ArchiveEntry entry, string rule, string detail) => new(_format, rule, entry.Name, detail);

    private async ValueTask ExtractEntryAsync(ArchiveReader reader, ArchiveEntry entry, bool async, CancellationToken ct)
    {
        if (_options.Filter is { } filter && !filter(entry))
        {
            _skipped++;
            return;
        }

        if (entry is Cfb.CfbEntry { IsDamaged: true, Kind: ArchiveEntryKind.File })
        {
            _damaged++;
            if (_damagedNames.Count < ArchiveExtractResult.MaxDamagedNames)
            {
                _damagedNames.Add(entry.Name);
            }

            _options.OnDamagedEntry?.Invoke(entry);
            if (_options.DamagedEntries == DamagedEntryPolicy.Skip)
            {
                _skipped++;
                return;
            }

            if (_options.DamagedEntries == DamagedEntryPolicy.Fail)
            {
                throw new CompressionFormatException(_format, 0, $"an intact stream for '{entry.Name}' (recovery could not follow it to its declared size)");
            }
        }

        if (entry.Kind is ArchiveEntryKind.CharacterDevice or ArchiveEntryKind.BlockDevice or ArchiveEntryKind.Fifo)
        {
            if (_options.SpecialFiles == SpecialFilePolicy.Skip)
            {
                _skipped++;
                return;
            }

            throw Unsafe(entry, "special-file", $"the entry is a {entry.Kind} and device nodes and FIFOs are never created");
        }

        List<string>? parts = Internal.PathRules.Resolve(entry.Name, _options.UnsafePaths == UnsafePathHandling.Sanitize, out string rule, out string detail)
            ?? throw Unsafe(entry, rule, detail);
        if (parts.Count == 0)
        {
            if (entry.Kind == ArchiveEntryKind.Directory)
            {
                // "." names the target directory itself.
                _extracted++;
                return;
            }

            throw Unsafe(entry, "invalid-name", "the name is empty after removing '.' components");
        }

        // Windows reads a colon as a drive (which replaces everything before it) or as a stream of the named file.
        if (OperatingSystem.IsWindows() && parts.Exists(p => p.Contains(':', StringComparison.Ordinal)))
        {
            throw Unsafe(entry, "invalid-name", "a name component contains ':'");
        }

        var (parent, direct) = EnsureParents(entry, parts);
        string dest = Child(entry, parent, parts[^1]);
        if (!_followsOut)
        {
            EnsureInside(entry, dest);
        }

        string relKey = string.Join('/', parts);

        switch (entry.Kind)
        {
            case ArchiveEntryKind.Directory:
                ExtractDirectory(entry, parent, dest, relKey, direct);
                break;
            case ArchiveEntryKind.File:
                await ExtractFileAsync(reader, entry, dest, relKey, async, ct).ConfigureAwait(false);
                break;
            case ArchiveEntryKind.Symlink:
                ExtractSymlink(entry, parent, dest, relKey);
                break;
            case ArchiveEntryKind.HardLink:
                ExtractHardLink(entry, dest, relKey);
                break;
            default:
                throw Unsafe(entry, "special-file", "unknown entry kind");
        }
    }

    // Defence in depth: whatever the rules above decided, the final path must lie under the root.
    private void EnsureInside(ArchiveEntry entry, string dest)
    {
        string full = Path.GetFullPath(dest);
        if (full.Length <= _root.Length || !Internal.PathRules.IsWithin(full, _root))
        {
            throw Unsafe(entry, "path-traversal", "the resolved path is outside the target directory");
        }
    }

    private static bool IsLink(string path) => Internal.PathRules.ReadLink(path) is not null;

    // One more component below a directory that has been checked.
    private string Child(ArchiveEntry entry, string parent, string name)
    {
        string child = Path.Combine(parent, name);
        if (OperatingSystem.IsWindows())
        {
            // Windows reads some names as a device rather than as a file in this directory.
            string from = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent));
            string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(child));
            if (full.Length <= from.Length || !Internal.PathRules.IsWithin(full, from))
            {
                throw Unsafe(entry, "path-traversal", "a name component does not stay under its directory");
            }
        }

        return child;
    }

    private long LinkStepsAllowed => LinkStepsBase + (LinkStepsPerEntry * _entries);

    private CompressionLimitException LinkStepsExceeded() => new(_format, LinkStepsLimit, LinkStepsAllowed, _linkSteps, runningTotal: true);

    // Follows a path within what is left of the budget. False when that ran out before there was an answer.
    private bool TryFollow(string start, string path, out string? real, out bool loop, string? onlyRoot = null)
    {
        long left = Math.Max(0, LinkStepsAllowed - _linkSteps);
        real = Internal.PathRules.FollowLinks(start, path, left, _maxResolvedLength, _linkLeadsTo, out long steps, out loop, onlyRoot);
        _linkSteps += steps;
        return steps <= left;
    }

    // A link is judged when it is made, but a name along its path may only become a link later, and lead through one
    // that was already on disk. Removes every link made under the Safe policy that now leads outside, or that cannot
    // be checked. Returns the first entry removed for leading outside, and whether the budget ran out.
    private (string? Removed, bool OverBudget) RemoveStrayLinks()
    {
        string? removed = null;
        bool overBudget = false;
        _linkSteps = 0;
        // Every link is looked at, whatever goes wrong with one of them: the first error waits for the others.
        ExceptionDispatchInfo? error = null;
        foreach (var (path, name) in _safeLinks)
        {
            try
            {
                // Something else may have replaced the link since.
                if (Internal.PathRules.ReadLink(path) is not { } target)
                {
                    continue;
                }

                bool checkedInTime = false;
                string? real = null;
                bool loop = false;
                try
                {
                    _options.LinkKinds?.Checking?.Invoke(path);
                    checkedInTime = TryFollow(Path.GetDirectoryName(path)!, target, out real, out loop);
                }
                catch (Exception e)
                {
                    error ??= ExceptionDispatchInfo.Capture(e);
                }

                // A link that could not be checked, for whatever reason, does not stay.
                if (!checkedInTime)
                {
                    overBudget = true;
                    RemoveLink(path);
                }
                else if (!loop && (real is null || !Internal.PathRules.IsWithin(real, _root)))
                {
                    removed ??= name;
                    RemoveLink(path);
                }
            }
            catch (Exception e)
            {
                error ??= ExceptionDispatchInfo.Capture(e);
            }
        }

        _safeLinks.Clear();
        error?.Throw();
        return (removed, overBudget);
    }

    // Makes anew, as a directory link, every link made that turns out to lead to a directory: the target may only have
    // been created after the link. The new link gets the target the old one has on disk now, so it leads where the old one
    // led, which is what was checked. A link too costly to follow stays as it is, and so does one that leads off the
    // volume of the target directory: looking there could contact another machine.
    private void MarkDirectoryLinks()
    {
        LinkKindHook? hook = _options.LinkKinds;
        hook?.BeforeRemaking?.Invoke();
        _linkSteps = 0;

        // What was remembered was followed anywhere.
        _linkLeadsTo.Clear();
        string volume = Path.GetPathRoot(_root)!;
        foreach (string path in _windowsLinks)
        {
            if (Internal.PathRules.ReadLink(path) is not { } target || (hook is null && IsDirectoryEntry(path)))
            {
                continue;
            }

            if (TryFollow(Path.GetDirectoryName(path)!, target, out string? real, out _, volume) && real is not null && Directory.Exists(real))
            {
                Delete(path);
                Directory.CreateSymbolicLink(path, target);
                hook?.Remade.Add(path);
            }
        }

        _windowsLinks.Clear();
    }

    // Whether the thing at the path, not what it may lead to, is a directory or a directory link.
    private static bool IsDirectoryEntry(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.Directory) != 0;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Removes a file or a link, never what a link leads to. Windows removes a directory link as a directory, without
    // looking inside.
    private static void Delete(string path)
    {
        if (OperatingSystem.IsWindows() && IsDirectoryEntry(path) && Internal.PathRules.ReadLink(path) is not null)
        {
            Directory.Delete(path);
        }
        else
        {
            File.Delete(path);
        }
    }

    private void RemoveLink(string path)
    {
        TryDelete(path);
        _linkLeadsTo.Clear();
    }

    // Where the link at <paramref name="link"/>, in a directory without links, really leads.
    private string FollowParentLink(ArchiveEntry entry, string directory, string link, string key)
    {
        if (!TryFollow(directory, Path.GetFileName(link), out string? real, out _))
        {
            throw LinkStepsExceeded();
        }

        if (real is null)
        {
            throw Unsafe(entry, "link-write-through", $"'{key}' is a symbolic link that leads nowhere");
        }

        if (!_followsOut && !Internal.PathRules.IsWithin(real, _root))
        {
            throw Unsafe(entry, "link-write-through", $"'{key}' is a symbolic link that leads outside the target directory");
        }

        return real;
    }

    // Creates missing parent directories. Returns the directory the entry goes in, as a path with no links in it, and
    // whether it was reached without following any (so that it is where the entry's name says).
    private (string Directory, bool Direct) EnsureParents(ArchiveEntry entry, List<string> parts)
    {
        string current = _root;
        string key = string.Empty;
        bool direct = true;
        for (int i = 0; i < parts.Count - 1; i++)
        {
            string next = Child(entry, current, parts[i]);
            key = key.Length == 0 ? parts[i] : key + "/" + parts[i];
            if (direct && _safeDirs.Contains(key))
            {
                current = next;
                continue;
            }

            // Past a link the depth is no longer that of the name, and nothing below is remembered, so depth is paid for.
            if (!direct)
            {
                _linkSteps += Internal.PathRules.DepthSurcharge(current);
                if (_linkSteps > LinkStepsAllowed)
                {
                    throw LinkStepsExceeded();
                }
            }

            if (IsLink(next))
            {
                if (!_options.AllowWriteThroughSymlinks)
                {
                    throw Unsafe(entry, "link-write-through", $"'{key}' is a symbolic link and the entry would be written through it");
                }

                // A later entry may point the link elsewhere, so nothing from here on is remembered.
                direct = false;
                current = FollowParentLink(entry, current, next, key);
                if (File.Exists(current))
                {
                    throw Unsafe(entry, "existing-file", $"'{key}' leads to a file, not a directory");
                }

                if (!Directory.Exists(current))
                {
                    throw Unsafe(entry, "link-write-through", $"'{key}' is a symbolic link that does not lead to a directory");
                }

                continue;
            }

            if (File.Exists(next))
            {
                throw Unsafe(entry, "existing-file", $"'{key}' is a file, not a directory");
            }

            if (!Directory.Exists(next))
            {
                if (_impliedDirectories >= _options.Limits.MaxEntryCount)
                {
                    throw new CompressionLimitException(_format, nameof(ArchiveLimits.MaxEntryCount), _options.Limits.MaxEntryCount, _impliedDirectories + 1L);
                }

                _impliedDirectories++;
                MakeDirectory(next);
            }

            current = next;
            if (direct)
            {
                Remember(key);
            }
        }

        return (current, direct);
    }

    private void MakeDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            return;
        }

        bool underOurs = WasMade(Path.GetDirectoryName(path));
        Directory.CreateDirectory(path);
        if (!underOurs)
        {
            _made.Add(Spelling(path));
        }
    }

    // A link already on disk may name its target with trailing dots or spaces, which Windows drops: they are dropped
    // before paths are compared.
    private static string Spelling(string path) => OperatingSystem.IsWindows() ? Path.GetFullPath(path) : path;

    // Whether the directory, or one above it, is one this run made.
    private bool WasMade(string? path)
    {
        var made = _made.GetAlternateLookup<ReadOnlySpan<char>>();
        ReadOnlySpan<char> directory = path is null ? default : Spelling(path);
        for (; !directory.IsEmpty && _made.Count > 0; directory = Path.GetDirectoryName(directory))
        {
            if (made.Contains(directory))
            {
                return true;
            }
        }

        return false;
    }

    private void Remember(string key)
    {
        if (_safeDirs.Count >= SafeDirCacheLimit)
        {
            _safeDirs.Clear();
        }

        _safeDirs.Add(key);
    }

    private void ExtractDirectory(ArchiveEntry entry, string parent, string dest, string relKey, bool direct)
    {
        // The directory that gets the entry's metadata: never a link, since a later entry could point it elsewhere.
        string? directory = dest;
        if (IsLink(dest))
        {
            if (!_options.AllowWriteThroughSymlinks)
            {
                throw Unsafe(entry, "link-write-through", $"'{relKey}' already exists as a symbolic link");
            }

            directory = FollowParentLink(entry, parent, dest, relKey);
            if (File.Exists(directory))
            {
                if (_options.Existing == ExistingFilePolicy.Skip)
                {
                    _skipped++;
                    return;
                }

                throw Unsafe(entry, "existing-file", $"'{relKey}' already exists as a link to a file");
            }

            if (!Directory.Exists(directory) || directory == _root)
            {
                directory = null;
            }
        }
        else if (File.Exists(dest))
        {
            if (_options.Existing == ExistingFilePolicy.Skip)
            {
                _skipped++;
                return;
            }

            throw Unsafe(entry, "existing-file", $"'{relKey}' already exists as a file");
        }
        else
        {
            MakeDirectory(dest);
            if (direct)
            {
                Remember(relKey);
            }
        }

        // Directory metadata is applied after all content, so it has to be remembered; skip directories that have none to apply.
        // A directory that was there before keeps its own mode and time unless existing files are to be replaced.
        if (directory is not null && WillApplyMetadata(entry.Mode, entry.ModifiedTime)
            && (_options.Existing == ExistingFilePolicy.Overwrite || WasMade(directory)))
        {
            _directories.Add((directory, entry.Mode, entry.ModifiedTime));
        }

        _extracted++;
    }

    // Applies the policy for an existing destination. Returns false when the entry is to be skipped.
    private bool PrepareDestination(ArchiveEntry entry, string dest, string relKey)
    {
        bool link = IsLink(dest);
        if (!link && !File.Exists(dest))
        {
            if (Directory.Exists(dest))
            {
                if (_options.Existing == ExistingFilePolicy.Skip)
                {
                    _skipped++;
                    return false;
                }

                throw Unsafe(entry, "existing-file", $"'{relKey}' already exists as a directory");
            }

            return true;
        }

        switch (_options.Existing)
        {
            case ExistingFilePolicy.Skip:
                _skipped++;
                return false;
            case ExistingFilePolicy.Overwrite:
                // Replace the link or file itself; never write through a link.
                Delete(dest);
                if (link)
                {
                    _linkLeadsTo.Clear();
                }

                _files?.Remove(relKey);
                return true;
            default:
                throw Unsafe(entry, "existing-file", $"'{relKey}' already exists");
        }
    }

    private async ValueTask ExtractFileAsync(ArchiveReader reader, ArchiveEntry entry, string dest, string relKey, bool async, CancellationToken ct)
    {
        if (!PrepareDestination(entry, dest, relKey))
        {
            return;
        }

        bool sparse = entry is TarEntry { SparseFormat: not TarSparseFormat.None };
        Stream content = reader.OpenEntryStream(ct);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(80 * 1024);
        try
        {
            // CreateNew never follows a link that appeared since the check above.
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                BufferSize = 64 * 1024,
                Options = async ? FileOptions.Asynchronous : FileOptions.None,
            };
            if (entry.Size > 0 && entry.Size <= _options.Limits.MaxTotalSize)
            {
                options.PreallocationSize = sparse ? 0 : entry.Size;
            }

            var file = new FileStream(dest, options);
            bool complete = false;
            try
            {
                while (true)
                {
                    int n = async
                        ? await content.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false)
                        : content.Read(buffer, 0, buffer.Length);

                    // A synchronous read takes no token. Checked before the end as well, so that a file cancelled midway is
                    // removed like any other.
                    ct.ThrowIfCancellationRequested();
                    if (n == 0)
                    {
                        break;
                    }

                    CheckTotalSize(n);

                    if (sparse && !buffer.AsSpan(0, n).ContainsAnyExcept((byte)0))
                    {
                        // A hole (or zeros that look like one): leave a gap instead of writing it.
                        file.Seek(n, SeekOrigin.Current);
                    }
                    else if (async)
                    {
                        await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                        _bytes += n;
                    }
                    else
                    {
                        file.Write(buffer, 0, n);
                        _bytes += n;
                    }
                }

                if (sparse)
                {
                    file.SetLength(entry.Size);
                }

                // Written out here, so that a full disk fails while the file still counts as incomplete.
                if (async)
                {
                    await file.FlushAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    file.Flush();
                }

                complete = true;
            }
            finally
            {
                try
                {
                    if (async)
                    {
                        await file.DisposeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        file.Dispose();
                    }
                }
                catch (Exception) when (!complete)
                {
                }

                if (!complete)
                {
                    // A failed extraction does not leave half a file that looks like a result.
                    TryDelete(dest);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        ApplyMetadata(dest, entry.Mode, entry.ModifiedTime, isDirectory: false);
        if (_files is not null)
        {
            _files[relKey] = dest;
        }

        _extracted++;
    }

    private void ExtractSymlink(ArchiveEntry entry, string parent, string dest, string relKey)
    {
        if (_options.Symlinks == LinkPolicy.Skip)
        {
            _skipped++;
            return;
        }

        string target = entry.LinkTarget ?? string.Empty;
        if (target.Length == 0 || target.Contains('\0', StringComparison.Ordinal))
        {
            throw Unsafe(entry, "link-escape", "the symbolic link has an empty target or one containing NUL");
        }

        // The spelling is settled before the check, so that what is checked is what gets written.
        if (OperatingSystem.IsWindows())
        {
            target = Internal.PathRules.SpellTargetForWindows(target)
                ?? throw Unsafe(entry, "invalid-name", $"the symbolic link points to '{Printable(target)}', which has a component of only dots and spaces");
        }

        if (_options.Symlinks == LinkPolicy.Safe)
        {
            CheckLinkTarget(entry, parent, dest, target);
        }

        if (!PrepareDestination(entry, dest, relKey))
        {
            return;
        }

        try
        {
            // Windows cannot open a link whose stored target is written with '/'.
            string written = OperatingSystem.IsWindows() ? target.Replace('/', '\\') : target;
            File.CreateSymbolicLink(dest, written);
            if (OperatingSystem.IsWindows() || _options.LinkKinds is not null)
            {
                _windowsLinks.Add(dest);
            }
        }
        catch (PlatformNotSupportedException e)
        {
            throw new ArchiveUnsupportedException("archive", "symbolic links on this platform", e);
        }

        _linkLeadsTo.Clear();
        if (_options.Symlinks == LinkPolicy.Safe)
        {
            _safeLinks.Add((dest, entry.Name));
        }

        _extracted++;
    }

    // A link made under the Safe policy stays inside the target from the directory it is really created in, which is
    // not where its name says when the parents were reached through a link.
    private void CheckLinkTarget(ArchiveEntry entry, string parent, string dest, string target)
    {
        int depth = parent[_root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries).Length;
        if (!Internal.PathRules.IsSafeSymlinkTarget(target, depth) || (OperatingSystem.IsWindows() && target.Contains(':', StringComparison.Ordinal)))
        {
            throw Unsafe(entry, "link-escape", $"the symbolic link points to '{Printable(target)}', which is absolute or could leave the target directory");
        }

        // An existing destination that stays (refused or skipped below) means no link is made.
        if (_options.Existing != ExistingFilePolicy.Overwrite && (IsLink(dest) || File.Exists(dest) || Directory.Exists(dest)))
        {
            return;
        }

        // The names in the target may be links that were already on disk.
        if (!TryFollow(parent, target, out string? real, out bool loop))
        {
            throw LinkStepsExceeded();
        }

        if (!loop && (real is null || !Internal.PathRules.IsWithin(real, _root)))
        {
            throw Unsafe(entry, "link-escape", $"the symbolic link points to '{Printable(target)}', which leads outside the target directory through a link already there, or too far to check");
        }
    }

    private void ExtractHardLink(ArchiveEntry entry, string dest, string relKey)
    {
        if (_options.HardLinks == LinkPolicy.Skip)
        {
            _skipped++;
            return;
        }

        string target = entry.LinkTarget ?? string.Empty;
        List<string>? targetParts = Internal.PathRules.Resolve(target, _options.UnsafePaths == UnsafePathHandling.Sanitize, out _, out string detail);
        if (targetParts is null || targetParts.Count == 0)
        {
            throw Unsafe(entry, "hardlink-target", $"the hard link target '{Printable(target)}' is not a safe relative path ({detail})");
        }

        string targetKey = string.Join('/', targetParts);
        if (_files is null || !_files.TryGetValue(targetKey, out string? source) || IsLink(source) || !File.Exists(source))
        {
            throw Unsafe(entry, "hardlink-target", $"the hard link target '{Printable(target)}' is not a file extracted earlier from this archive");
        }

        // A hard link is created as a copy: the platform API for real links is not available to managed code, and a
        // copy cannot be used to reach a file outside the target.
        // The destination being replaced may be the source itself, under the same name or one the file system treats as
        // the same, so the copy is made before anything is deleted.
        string? copy = null;
        if (_options.Existing == ExistingFilePolicy.Overwrite && (IsLink(dest) || File.Exists(dest)))
        {
            copy = Path.Combine(Path.GetDirectoryName(dest)!, ".link-" + Guid.NewGuid().ToString("N"));
        }

        long length = 0;
        try
        {
            if (copy is not null)
            {
                length = new FileInfo(source).Length;
                CheckTotalSize(length);
                File.Copy(source, copy, overwrite: false);
            }

            if (!PrepareDestination(entry, dest, relKey))
            {
                return;
            }

            if (copy is not null)
            {
                File.Move(copy, dest);
            }
            else
            {
                // Checked only once it is known that there will be a copy: an entry that is skipped writes nothing.
                length = new FileInfo(source).Length;
                CheckTotalSize(length);
                File.Copy(source, dest, overwrite: false);
            }

            _copied += length;
        }
        finally
        {
            if (copy is not null)
            {
                TryDelete(copy);
            }
        }

        ApplyMetadata(dest, null, entry.ModifiedTime, isDirectory: false);
        _files[relKey] = dest;
        _extracted++;
    }

    // Every byte written counts, whether it came out of the archive or was copied for a hard link.
    private void CheckTotalSize(long more)
    {
        long written = _bytes + _copied;
        if (more > _options.Limits.MaxTotalSize - written)
        {
            throw new CompressionLimitException(_format, nameof(ArchiveLimits.MaxTotalSize), _options.Limits.MaxTotalSize, written + more, runningTotal: true);
        }
    }

    private bool WillApplyMetadata(UnixFileMode? mode, DateTimeOffset? time) =>
        (_options.RestorePermissions && mode is not null && !OperatingSystem.IsWindows() && !OperatingSystem.IsBrowser())
        || (_options.RestoreTimes && time is not null);

    private void ApplyMetadata(string path, UnixFileMode? mode, DateTimeOffset? time, bool isDirectory)
    {
        if (_options.RestorePermissions && mode is { } m && !OperatingSystem.IsWindows() && !OperatingSystem.IsBrowser())
        {
            UnixFileMode keep = _options.KeepSpecialModeBits ? (UnixFileMode)0xFFF : (UnixFileMode)0x1FF;
            try
            {
                File.SetUnixFileMode(path, m & keep);
            }
            catch (PlatformNotSupportedException)
            {
            }
        }

        if (_options.RestoreTimes && time is { } t)
        {
            try
            {
                if (isDirectory)
                {
                    Directory.SetLastWriteTimeUtc(path, t.UtcDateTime);
                }
                else
                {
                    File.SetLastWriteTimeUtc(path, t.UtcDateTime);
                }
            }
            catch (PlatformNotSupportedException)
            {
            }
            catch (ArgumentOutOfRangeException)
            {
                // A time the file system cannot hold (before 1601 on Windows) is left out.
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static string Printable(string text) => text.Length > 200 ? text[..200] : text;
}
