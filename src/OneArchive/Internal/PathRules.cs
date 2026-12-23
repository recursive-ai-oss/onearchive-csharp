using System.Text;

namespace RecursiveAI.OneArchive.Internal;

/// <summary>
/// The path rules shared by every container's extraction. Archive names are treated the same on every platform:
/// both <c>/</c> and <c>\</c> separate components (a zip written on Windows says <c>a\b</c>), <c>.</c> and empty
/// components are dropped, and anything that could leave the target directory is unsafe. The one difference: Windows
/// takes <c>a.</c> and <c>a </c> for <c>a</c> in most file calls but not when it makes a symbolic link, so there every
/// component is spelled without trailing dots and spaces before anything is checked or created.
/// </summary>
internal static class PathRules
{
    /// <summary>Counts the components of a name (empty and <c>.</c> components do not count).</summary>
    public static int Depth(string name)
    {
        int depth = 0;
        int start = 0;
        for (int i = 0; i <= name.Length; i++)
        {
            if (i == name.Length || name[i] == '/' || name[i] == '\\')
            {
                int len = i - start;
                if (len > 0 && !(len == 1 && name[start] == '.'))
                {
                    depth++;
                }

                start = i + 1;
            }
        }

        return depth;
    }

    private static bool StartsWithDrive(string name) =>
        name.Length >= 2 && name[1] == ':' && ((name[0] >= 'A' && name[0] <= 'Z') || (name[0] >= 'a' && name[0] <= 'z'));

    // Without the trailing dots and spaces that Windows drops; "." and ".." are what they are. Empty when nothing else
    // was there.
    private static ReadOnlySpan<char> WindowsSpelling(ReadOnlySpan<char> part) =>
        part is "." or ".." ? part : part.TrimEnd(". ");

    /// <summary>
    /// The text of a link target as it is checked and written on Windows: every component in the spelling
    /// <see cref="Resolve"/> gives names. Separators and empty components stay as they are. Returns null when a
    /// component is only dots and spaces (other than "." and "..").
    /// </summary>
    public static string? SpellTargetForWindows(string target)
    {
        var spelled = new StringBuilder(target.Length);

        // A drive is not part of the first component: "C:.." climbs.
        int start = StartsWithDrive(target) ? 2 : 0;
        spelled.Append(target, 0, start);
        for (int i = start; i <= target.Length; i++)
        {
            if (i != target.Length && target[i] != '/' && target[i] != '\\')
            {
                continue;
            }

            ReadOnlySpan<char> part = target.AsSpan(start, i - start);
            ReadOnlySpan<char> kept = WindowsSpelling(part);
            if (kept.IsEmpty && !part.IsEmpty)
            {
                return null;
            }

            spelled.Append(kept);
            if (i != target.Length)
            {
                spelled.Append(target[i]);
            }

            start = i + 1;
        }

        return spelled.ToString();
    }

    /// <summary>
    /// Turns a stored name into the relative components to create. Returns null and sets <paramref name="rule"/> and
    /// <paramref name="detail"/> when the name is unsafe and <paramref name="sanitize"/> does not repair it.
    /// An empty result means the target directory itself.
    /// </summary>
    public static List<string>? Resolve(string name, bool sanitize, out string rule, out string detail)
    {
        rule = string.Empty;
        detail = string.Empty;
        if (name.Contains('\0', StringComparison.Ordinal))
        {
            rule = "invalid-name";
            detail = "the name contains a NUL character";
            return null;
        }

        bool absolute = name.Length > 0 && (name[0] == '/' || name[0] == '\\');
        if (absolute || StartsWithDrive(name))
        {
            if (!sanitize)
            {
                rule = "absolute-path";
                detail = "the name is absolute (a root, UNC prefix or drive letter)";
                return null;
            }

            int skip = StartsWithDrive(name) ? 2 : 0;
            name = name[skip..];
        }

        var parts = new List<string>();
        int start = 0;
        for (int i = 0; i <= name.Length; i++)
        {
            if (i != name.Length && name[i] != '/' && name[i] != '\\')
            {
                continue;
            }

            string part = name[start..i];
            start = i + 1;
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (!sanitize)
                {
                    rule = "path-traversal";
                    detail = "the name contains a '..' component";
                    return null;
                }

                continue;
            }

            if (OperatingSystem.IsWindows())
            {
                part = WindowsSpelling(part).ToString();
                if (part.Length == 0)
                {
                    rule = "invalid-name";
                    detail = "a name component is only dots and spaces, which Windows drops";
                    return null;
                }
            }

            parts.Add(part);
        }

        return parts;
    }

    /// <summary>
    /// True if a symbolic link whose own directory has <paramref name="linkDirDepth"/> components may point at
    /// <paramref name="target"/>: it is relative, and any <c>..</c> components come first and do not climb above the
    /// target directory. A <c>..</c> after a name is refused, because a name earlier in the path may itself be a
    /// link and make the lexical result wrong.
    /// </summary>
    public static bool IsSafeSymlinkTarget(string target, int linkDirDepth)
    {
        if (target.Length == 0 || target.Contains('\0', StringComparison.Ordinal) || target[0] == '/' || target[0] == '\\' || StartsWithDrive(target))
        {
            return false;
        }

        int climbs = 0;
        bool seenName = false;
        int start = 0;
        for (int i = 0; i <= target.Length; i++)
        {
            if (i != target.Length && target[i] != '/' && target[i] != '\\')
            {
                continue;
            }

            string part = target[start..i];
            start = i + 1;
            if (part.Length == 0 || part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (seenName)
                {
                    return false;
                }

                climbs++;
            }
            else
            {
                seenName = true;
            }
        }

        return climbs <= linkDirDepth;
    }

    // Far above what any platform follows (Linux 40, macOS 32, Windows 63), so a chain given up on here also fails there.
    private const int MaxLinkHops = 128;

    /// <summary>The most components one path is followed through, so that links pointing at long chains of other links cost a bounded amount.</summary>
    public const int MaxLinkSteps = 1 << 16;

    // Components per extra step: a file-system call takes time in proportion to the depth of its path.
    private const int DepthPerStep = 32;

    /// <summary>The steps a file-system call below <paramref name="directory"/> costs on top of one: none until it is 32 components deep, so ordinary trees pay nothing.</summary>
    public static int DepthSurcharge(string directory) => directory.AsSpan().Count(System.IO.Path.DirectorySeparatorChar) / DepthPerStep;

    /// <summary>The longest path, in characters, that any platform opens.</summary>
    public const int MaxResolvedLength = 32_767;

    // Longer results are followed again instead of remembered, so that the memory held stays small.
    private const int MaxRememberedLength = 1024;

    // Marks a queued entry that is not a component: no name can contain NUL.
    private const char LinkEnd = '\0';

    /// <summary>
    /// Finds where <paramref name="path"/>, taken from the directory <paramref name="start"/>, really is: links on disk are
    /// followed one component at a time, and <c>..</c> climbs from wherever the links before it led. <paramref name="start"/>
    /// must be fully qualified and have no links in it. Components that do not exist are kept as written. Returns null when
    /// there is no answer: <paramref name="loop"/> says the links go round (opening the path would fail too), and is false
    /// when the path grew past <paramref name="maxLength"/> or was too much work to follow.
    /// <paramref name="steps"/> counts every component taken from <paramref name="path"/> and from each link's target, plus
    /// the <see cref="DepthSurcharge"/> of every component looked up on disk. A count above <paramref name="budget"/> says the
    /// path needed more than that; no more than <see cref="MaxLinkSteps"/> components are taken whatever the budget. The work
    /// done is proportional to the count, each step costing no more than <paramref name="maxLength"/>.
    /// <paramref name="known"/>, if given, remembers where each link followed leads and is used instead of following it
    /// again: the caller empties it whenever a link is made or removed.
    /// <paramref name="onlyRoot"/>, if given, is the one root (a drive, or a share) the path may stay on: a link's target that
    /// names another ends the walk with no answer, before anything there is looked at, so no other machine is contacted.
    /// </summary>
    public static string? FollowLinks(string start, string path, long budget, int maxLength, IDictionary<string, string>? known, out long steps, out bool loop, string? onlyRoot = null)
    {
        loop = false;
        int components = 0;
        long deep = 0;
        var pending = new Stack<string>();
        string current = start;
        if (!TryPush(pending, ref current, path, (int)Math.Min(MaxLinkSteps, budget), ref components, onlyRoot))
        {
            steps = components;
            return null;
        }

        // The names below current that are not on disk. Nothing under them can be a link, so they are only listed
        // until a ".." climbs back out.
        var missing = new List<string>();
        int length = current.Length;
        int hops = 0;
        while (pending.TryPop(out string? part))
        {
            // The end of a link's target: this is where that link leads.
            if (part[0] == LinkEnd)
            {
                if (missing.Count == 0 && current.Length <= MaxRememberedLength)
                {
                    known![part[1..]] = current;
                }

                continue;
            }

            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (missing.Count > 0)
                {
                    length -= missing[^1].Length + 1;
                    missing.RemoveAt(missing.Count - 1);
                }
                else
                {
                    current = System.IO.Path.GetDirectoryName(current) ?? current;
                    length = current.Length;
                }

                continue;
            }

            length += part.Length + 1;
            if (length > maxLength)
            {
                steps = components + deep;
                return null;
            }

            if (missing.Count > 0)
            {
                missing.Add(part);
                continue;
            }

            string next = System.IO.Path.Combine(current, part);
            if (known is not null && known.TryGetValue(next, out string? leadsTo))
            {
                current = leadsTo;
                length = current.Length;
                continue;
            }

            deep += DepthSurcharge(current);
            if (components + deep > budget)
            {
                steps = components + deep;
                return null;
            }

            if (ReadLink(next) is not { } target)
            {
                if (Directory.Exists(next))
                {
                    current = next;
                }
                else
                {
                    missing.Add(part);
                }

                continue;
            }

            if (++hops > MaxLinkHops)
            {
                loop = true;
                steps = components + deep;
                return null;
            }

            if (known is not null && next.Length <= MaxRememberedLength)
            {
                pending.Push(LinkEnd + next);
            }

            if (!TryPush(pending, ref current, target, (int)Math.Min(MaxLinkSteps, budget - deep), ref components, onlyRoot))
            {
                steps = components + deep;
                return null;
            }

            length = current.Length;
        }

        steps = components + deep;
        return missing.Count == 0 ? current : System.IO.Path.Combine(current, string.Join(System.IO.Path.DirectorySeparatorChar, missing));
    }

    // Queues the components of a path ahead of those still pending, moving current to the root the path names, if any.
    // False, with nothing split, when there are more components than steps left or the path leaves the one root allowed.
    private static bool TryPush(Stack<string> pending, ref string current, string path, int maxSteps, ref int steps, string? onlyRoot)
    {
        // A junction to a volume is reported without its prefix, which would read as a relative path.
        if (OperatingSystem.IsWindows() && path.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase))
        {
            path = @"\\?\" + path;
        }

        char separator = System.IO.Path.DirectorySeparatorChar;
        char other = System.IO.Path.AltDirectorySeparatorChar;
        int count = 1 + path.AsSpan().Count(separator) + (other == separator ? 0 : path.AsSpan().Count(other));
        if (count > maxSteps - steps)
        {
            steps = maxSteps + 1;
            return false;
        }

        steps += count;
        if (System.IO.Path.IsPathRooted(path))
        {
            string root = System.IO.Path.GetPathRoot(path)!;
            current = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(root, current))!;
            if (onlyRoot is not null && !string.Equals(current, onlyRoot, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            path = path[root.Length..];

            // Drive letters are compared as text later.
            if (current.Length >= 2 && current[1] == ':')
            {
                current = char.ToUpperInvariant(current[0]) + current[1..];
            }
        }

        string[] parts = path.Split([separator, other], StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            pending.Push(parts[i]);
        }

        return true;
    }

    /// <summary>The target of the link at <paramref name="path"/> (a symbolic link or a junction), or null if it is not a link or cannot be examined.</summary>
    public static string? ReadLink(string path)
    {
        try
        {
            return new FileInfo(path).LinkTarget;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>True if <paramref name="path"/> is <paramref name="directory"/> or lies under it, comparing the text of two full paths.</summary>
    public static bool IsWithin(string path, string directory) =>
        path.StartsWith(directory, StringComparison.Ordinal)
        && (path.Length == directory.Length || System.IO.Path.EndsInDirectorySeparator(directory) || path[directory.Length] == System.IO.Path.DirectorySeparatorChar);

    /// <summary>Decodes archive name bytes: UTF-8 when valid, otherwise Latin-1 (one char per byte).</summary>
    public static string DecodeName(ReadOnlySpan<byte> bytes)
    {
        if (System.Text.Unicode.Utf8.IsValid(bytes))
        {
            return Encoding.UTF8.GetString(bytes);
        }

        return Encoding.Latin1.GetString(bytes);
    }
}
