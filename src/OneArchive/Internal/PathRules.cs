using System.Text;

namespace RecursiveAI.OneArchive.Internal;

/// <summary>
/// The path rules shared by every container's extraction. Archive names are treated the same on every platform:
/// both <c>/</c> and <c>\</c> separate components (a zip written on Windows says <c>a\b</c>), <c>.</c> and empty
/// components are dropped, and anything that could leave the target directory is unsafe.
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

    // Bounds the work one path can cause when links point at long chains of other links.
    private const int MaxLinkSteps = 1 << 16;

    /// <summary>
    /// Finds where <paramref name="path"/>, taken from the directory <paramref name="start"/>, really is: links on disk are
    /// followed one component at a time, and <c>..</c> climbs from wherever the links before it led. <paramref name="start"/>
    /// must be fully qualified and have no links in it. Components that do not exist are kept as written. Returns null when
    /// there is no answer: <paramref name="loop"/> says the links go round (opening the path would fail too), and is false
    /// when the path was simply too much work to follow.
    /// </summary>
    public static string? FollowLinks(string start, string path, out bool loop)
    {
        loop = false;
        var pending = new Stack<string>();
        string current = Push(pending, start, path);
        int hops = 0;
        int steps = 0;
        while (pending.TryPop(out string? part))
        {
            if (++steps > MaxLinkSteps)
            {
                return null;
            }

            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                current = System.IO.Path.GetDirectoryName(current) ?? current;
                continue;
            }

            string next = System.IO.Path.Combine(current, part);
            if (ReadLink(next) is not { } target)
            {
                // Nothing below a name that is not a directory can be a link, so unless something climbs back out, the
                // rest is taken as written, in one step: a long path that leads nowhere then costs no more than its length.
                if (!Directory.Exists(next) && !pending.Contains(".."))
                {
                    return System.IO.Path.Combine([next, .. pending.Where(p => p != ".")]);
                }

                current = next;
                continue;
            }

            if (++hops > MaxLinkHops)
            {
                loop = true;
                return null;
            }

            current = Push(pending, current, target);
        }

        return current;
    }

    // Queues the components of a path ahead of those still pending, and returns the directory they start from.
    private static string Push(Stack<string> pending, string current, string path)
    {
        // A junction to a volume is reported without its prefix, which would read as a relative path.
        if (OperatingSystem.IsWindows() && path.StartsWith("Volume{", StringComparison.OrdinalIgnoreCase))
        {
            path = @"\\?\" + path;
        }

        if (System.IO.Path.IsPathRooted(path))
        {
            string root = System.IO.Path.GetPathRoot(path)!;
            current = System.IO.Path.GetPathRoot(System.IO.Path.GetFullPath(root, current))!;
            path = path[root.Length..];

            // Drive letters are compared as text later.
            if (current.Length >= 2 && current[1] == ':')
            {
                current = char.ToUpperInvariant(current[0]) + current[1..];
            }
        }

        string[] parts = path.Split([System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        for (int i = parts.Length - 1; i >= 0; i--)
        {
            pending.Push(parts[i]);
        }

        return current;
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
