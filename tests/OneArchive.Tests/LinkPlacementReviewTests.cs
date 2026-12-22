using System.Diagnostics;
using System.Globalization;
using System.Text;
using RecursiveAI.OneArchive.Cpio;
using RecursiveAI.OneArchive.Iso;
using RecursiveAI.OneArchive.SevenZip;
using RecursiveAI.OneArchive.Tar;
using RecursiveAI.OneArchive.Tests.Rar;
using RecursiveAI.OneArchive.Zip;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>
/// Further placement checks: combinations of options, containers, links already on disk and random link graphs. Each case
/// checks that nothing beside the target directory changed.
/// </summary>
public class LinkPlacementReviewTests(ITestOutputHelper output)
{
    private sealed class Box : IDisposable
    {
        private readonly TempDir _temp = new();

        public Box()
        {
            Target = _temp.Combine(Path.Combine("p", "q", "target"));
            Outside = _temp.Combine("outside");
            Directory.CreateDirectory(Target);
            Directory.CreateDirectory(Path.Combine(Outside, "dir"));
            File.WriteAllText(Path.Combine(Outside, "f"), "secret");
            File.WriteAllText(Path.Combine(Outside, "dir", "g"), "secret");
            File.WriteAllText(_temp.Combine(Path.Combine("p", "q", "sib")), "secret");
            Directory.SetLastWriteTimeUtc(Path.Combine(Outside, "dir"), new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        }

        public string Root => _temp.Root;

        public string Target { get; }

        public string Outside { get; }

        public string In(string relative) => Path.Combine(Target, relative);

        public string Snapshot()
        {
            var lines = new StringBuilder();
            // The literal form of a path lets Windows read names that end in a space or a dot.
            string prefix = OperatingSystem.IsWindows() ? @"\\?\" : string.Empty;
            string root = prefix + Root;
            string target = prefix + Target;
            Walk(root);
            return lines.ToString();

            void Walk(string directory)
            {
                foreach (string path in Directory.GetFileSystemEntries(directory).Order(StringComparer.Ordinal))
                {
                    lines.Append(Path.GetRelativePath(root, path));
                    if (new FileInfo(path).LinkTarget is { } link)
                    {
                        lines.Append(" -> ").Append(link);
                    }
                    else if (Directory.Exists(path))
                    {
                        // The target and the directories above it change when the target is filled.
                        if (!target.StartsWith(path, StringComparison.Ordinal))
                        {
                            lines.Append(" dir ").Append(Directory.GetLastWriteTimeUtc(path).Ticks);
                        }

                        lines.Append(Mode(path)).Append('\n');
                        if (path != target)
                        {
                            Walk(path);
                        }

                        continue;
                    }
                    else
                    {
                        lines.Append(' ').Append(File.ReadAllText(path)).Append(' ').Append(File.GetLastWriteTimeUtc(path).Ticks).Append(Mode(path));
                    }

                    lines.Append('\n');
                }
            }

            static string Mode(string path) => OperatingSystem.IsWindows() ? string.Empty : " " + File.GetUnixFileMode(path);
        }

        // Removes links first and restores permissions, so that the sandbox can always be deleted.
        private static void Loosen(string directory)
        {
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            foreach (string path in Directory.GetFileSystemEntries(directory))
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is not null)
                {
                    if ((info.Attributes & FileAttributes.Directory) != 0 && OperatingSystem.IsWindows())
                    {
                        Directory.Delete(path);
                    }
                    else
                    {
                        File.Delete(path);
                    }
                }
                else if (Directory.Exists(path))
                {
                    Loosen(path);
                }
                else if (OperatingSystem.IsWindows())
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                }
            }
        }

        public void Dispose()
        {
            // Names that end in a space or a dot can only be removed through the literal form of a path on Windows.
            Loosen(OperatingSystem.IsWindows() ? @"\\?\" + Root : Root);
            _temp.Dispose();
        }
    }

    private static readonly bool s_canLink = Probe();

    private static bool Probe()
    {
        using var t = new TempDir();
        try
        {
            File.CreateSymbolicLink(t.Combine("l"), "x");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void NeedsUnixLinks() => Assert.SkipUnless(s_canLink && !OperatingSystem.IsWindows(), "symbolic links to directories");

    private static void Junction(string link, string target) => Assert.True(TryJunction(link, target));

    private static bool TryJunction(string link, string target)
    {
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit();
        return p.ExitCode == 0;
    }

    // The outcome of one extraction: the safety rule, the exception type, or "ok".
    private static string Extract(string target, byte[] archive, ArchiveExtractOptions? options, bool async = false)
    {
        try
        {
            if (async)
            {
                Archive.ExtractAsync(new MemoryStream(archive), target, options).AsTask().GetAwaiter().GetResult();
            }
            else
            {
                Archive.Extract(new MemoryStream(archive), target, options);
            }

            return "ok";
        }
        catch (ArchiveSafetyException e)
        {
            return e.Rule;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or OneCompress.CompressionException)
        {
            return e.GetType().Name;
        }
    }

    // ---- an independent resolver: what the system would reach through a path, or null if it reaches nothing ----

    private static string? Resolve(string path)
    {
        var pending = new LinkedList<string>(path.Split('/', StringSplitOptions.RemoveEmptyEntries));
        string current = "/";
        int hops = 0;
        while (pending.First is { } first)
        {
            pending.RemoveFirst();
            string part = first.Value;
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                current = Path.GetDirectoryName(current) ?? "/";
                continue;
            }

            string next = Path.Combine(current, part);
            if (new FileInfo(next).LinkTarget is { } link)
            {
                if (++hops > 40)
                {
                    return null;
                }

                if (link.StartsWith('/'))
                {
                    current = "/";
                }

                string[] parts = link.Split('/', StringSplitOptions.RemoveEmptyEntries);
                for (int i = parts.Length - 1; i >= 0; i--)
                {
                    pending.AddFirst(parts[i]);
                }

                continue;
            }

            if (!Directory.Exists(next) && (pending.Count > 0 || !File.Exists(next)))
            {
                return null;
            }

            current = next;
        }

        return current;
    }

    private static List<string> LinksLeadingOut(string target)
    {
        var bad = new List<string>();
        string root = Resolve(target)!;
        Walk(target);
        return bad;

        void Walk(string directory)
        {
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(directory);
            }
            catch (UnauthorizedAccessException)
            {
                return;
            }

            foreach (string path in entries)
            {
                if (new FileInfo(path).LinkTarget is { } link)
                {
                    if (Resolve(path) is { } real && real != root && !real.StartsWith(root + "/", StringComparison.Ordinal))
                    {
                        bad.Add($"{Path.GetRelativePath(target, path)} -> {link} reaches {real}");
                    }
                }
                else if (Directory.Exists(path))
                {
                    Walk(path);
                }
            }
        }
    }

    // ---- every container that carries links ----

    [Fact]
    public void ReportWhatThisMachineCanCreate() => output.WriteLine($"symbolic links: {s_canLink}");

    private sealed record E(string Name, char Kind, string Value = "");

    private static E Dir(string name) => new(name, 'd');

    private static E File_(string name, string content = "data") => new(name, 'f', content);

    private static E Sym(string name, string target) => new(name, 's', target);

    private static E Hard(string name, string target) => new(name, 'h', target);

    private static byte[] Build(string format, params E[] entries)
    {
        if (format == "rar")
        {
            var rar = new RarTestBuilder().Main();
            foreach (E e in entries)
            {
                rar = rar.File(e.Name, e.Kind == 'f' ? Encoding.UTF8.GetBytes(e.Value) : [], o =>
                {
                    o.Directory = e.Kind == 'd';
                    if (e.Kind is 's' or 'h')
                    {
                        o.Extra = RarTestBuilder.Redirection(e.Kind == 's' ? 1UL : 4UL, e.Value);
                        o.WriteCrc = false;
                    }
                });
            }

            return rar.End().ToArray();
        }

        if (format == "gnu")
        {
            var tar = new RawTar();
            foreach (E e in entries)
            {
                if (e.Value.Length > 100 && e.Kind is 's' or 'h')
                {
                    tar.Entry("././@LongLink", 'K', Encoding.UTF8.GetBytes(e.Value + "\0"), gnu: true);
                }

                char type = e.Kind switch { 'd' => '5', 's' => '2', 'h' => '1', _ => '0' };
                tar.Entry(e.Kind == 'd' ? e.Name + "/" : e.Name, type, e.Kind == 'f' ? Encoding.UTF8.GetBytes(e.Value) : null, e.Kind is 's' or 'h' ? e.Value[..Math.Min(100, e.Value.Length)] : null, gnu: true);
            }

            return tar.End();
        }

        var bytes = new MemoryStream();
        using (ArchiveWriter writer = format switch
        {
            "zip" => new ZipWriter(bytes, leaveOpen: true),
            "cpio" => new CpioWriter(bytes, leaveOpen: true),
            "7z" => new SevenZipWriter(bytes, leaveOpen: true),
            "iso" => new IsoWriter(bytes, leaveOpen: true),
            "pax" => new TarWriter(bytes, new TarWriterOptions { Format = TarFormat.Pax }, leaveOpen: true),
            _ => new TarWriter(bytes, leaveOpen: true),
        })
        {
            foreach (E e in entries)
            {
                var entry = new ArchiveEntry
                {
                    Name = e.Kind == 'd' && format == "zip" ? e.Name + "/" : e.Name,
                    Kind = e.Kind switch
                    {
                        'd' => ArchiveEntryKind.Directory,
                        's' => ArchiveEntryKind.Symlink,
                        'h' => ArchiveEntryKind.HardLink,
                        _ => ArchiveEntryKind.File,
                    },
                    LinkTarget = e.Kind is 's' or 'h' ? e.Value : null,
                    Size = e.Kind == 'f' ? e.Value.Length : 0,
                };
                writer.WriteEntry(entry, e.Kind == 'f' ? Encoding.UTF8.GetBytes(e.Value) : default);
            }
        }

        return bytes.ToArray();
    }

    public static TheoryData<string, bool> Containers()
    {
        var data = new TheoryData<string, bool>();
        foreach (string format in new[] { "tar", "pax", "gnu", "zip", "cpio", "7z", "iso", "rar" })
        {
            data.Add(format, false);
            data.Add(format, true);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Containers))]
    public void EveryContainerAppliesThePlacementRules(string format, bool async)
    {
        Assert.SkipUnless(s_canLink, "symbolic links");

        // Long targets take the long-name records of each tar flavour.
        string up = string.Concat(Enumerable.Repeat("./", format is "pax" or "gnu" ? 80 : 0)) + "..";
        E[][] cases =
        [
            [Dir("a"), Sym("a/b", up), Sym("a/b/c", up), File_("c/zz", "x")],
            [Dir("a"), Sym("a/b", up), Sym("a/b/c", up)],
            [Sym("d", "."), Sym("d/e", up), File_("e/zz", "x")],
            [Sym("d", "."), Sym("d/d/d/e", up)],
            [Dir("a"), Sym("a/b", up), Sym("a/b/c", up), Dir("c/dir")],
        ];
        foreach (E[] entries in cases)
        {
            byte[] archive;
            try
            {
                archive = Build(format, entries);
            }
            catch (ArgumentException) when (format == "iso")
            {
                // The ISO writer cannot store a name below a link.
                continue;
            }

            foreach (bool through in new[] { false, true })
            {
                using var box = new Box();
                string before = box.Snapshot();
                string outcome = Extract(box.Target, archive, new() { AllowWriteThroughSymlinks = through }, async);
                Assert.Equal(before, box.Snapshot());
                if (!OperatingSystem.IsWindows())
                {
                    Assert.Empty(LinksLeadingOut(box.Target));
                }

                Assert.NotEqual("ok", outcome);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Containers))]
    public void EveryContainerJudgesLinksAlreadyInTheTarget(string format, bool async)
    {
        Assert.SkipUnless(s_canLink, "symbolic links");
        (E[] Entries, string Rule)[] cases =
        [
            ([File_("l/f", "x")], "link-write-through"),
            ([Sym("m", "l/f")], "link-escape"),
            ([Dir("d"), Sym("d/m", "../l")], "link-escape"),
        ];
        foreach (var (entries, rule) in cases)
        {
            using var box = new Box();
            Directory.CreateSymbolicLink(box.In("l"), Path.Combine(box.Outside, "dir"));
            byte[] archive = Build(format, entries);
            string before = box.Snapshot();
            Assert.Equal(rule, Extract(box.Target, archive, null, async));
            Assert.Equal(before, box.Snapshot());
        }
    }

    // Links as ordinary software trees have them, extracted and then extracted again over themselves.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AVersionedTreeExtractsAndExtractsAgain(bool through)
    {
        NeedsUnixLinks();
        using var box = new Box();
        E[] tree =
        [
            Sym("F/Lib", "Versions/Current/Lib"),
            Dir("F/Versions/A"),
            File_("F/Versions/A/Lib", "body"),
            Sym("F/Versions/Current", "A"),
            Sym("F/bin/tool", "../Versions/Current/Lib"),
            Sym("loop", "loop"),
            Sym("gone", "not/there"),
        ];
        E[] withHardLink = [.. tree, Hard("F/copy", "F/Versions/A/Lib")];
        foreach (var existing in new[] { ExistingFilePolicy.Fail, ExistingFilePolicy.Overwrite, ExistingFilePolicy.Skip })
        {
            // Under Skip a hard link cannot name a file that was skipped, so that round goes without it.
            byte[] archive = Build("tar", existing == ExistingFilePolicy.Skip ? tree : withHardLink);
            Assert.Equal("ok", Extract(box.Target, archive, new() { AllowWriteThroughSymlinks = through, Existing = existing }));
            Assert.Equal("body", File.ReadAllText(box.In("F/bin/tool")));
            Assert.Equal("body", File.ReadAllText(box.In("F/Lib")));
        }
    }

    // ---- links already in the target, against every kind of entry and option ----

    [Theory]
    [InlineData("out-file")]
    [InlineData("out-dir")]
    [InlineData("out-dir-relative")]
    [InlineData("out-missing")]
    [InlineData("parent")]
    [InlineData("chain")]
    [InlineData("root")]
    [InlineData("self")]
    [InlineData("junction")]
    public void EntriesAtAndBelowALinkAlreadyInTheTargetStayInside(string kind)
    {
        Assert.SkipUnless(kind == "junction" ? OperatingSystem.IsWindows() : s_canLink, "this kind of link");
        E[][] archives =
        [
            [File_("l", "new")],
            [File_("l/f", "new")],
            [File_("l/g", "new")],
            [File_("L/f", "new")],
            [Dir("l")],
            [Dir("l/dir")],
            [Dir("l"), File_("l/f", "new")],
            [Sym("l", "x")],
            [Sym("l/n", "x")],
            [Sym("m", "l")],
            [Sym("m", "l/f")],
            [File_("s", "new"), Hard("l", "s")],
            [File_("s", "new"), Hard("l/f", "s")],
            [Hard("m", "l")],
            [Hard("m", "l/f")],
            [File_("l", "new"), Hard("m", "l")],
            [Sym("l", "x"), Dir("x"), File_("l/f", "new")],
        ];
        var outcomes = new Dictionary<string, int>();
        foreach (E[] entries in archives)
        {
            byte[] archive = Build("tar", entries);
            for (int bits = 0; bits < 48; bits++)
            {
                var options = new ArchiveExtractOptions
                {
                    AllowWriteThroughSymlinks = (bits & 1) != 0,
                    Symlinks = (bits & 2) != 0 ? LinkPolicy.Unsafe : LinkPolicy.Safe,
                    Existing = (ExistingFilePolicy)(bits >> 2 & 3),
                    UnsafePaths = (bits & 16) != 0 ? UnsafePathHandling.Sanitize : UnsafePathHandling.Reject,
                };
                if ((bits >> 2 & 3) == 3 || (options.AllowWriteThroughSymlinks && options.Symlinks == LinkPolicy.Unsafe))
                {
                    continue;
                }

                using var box = new Box();
                string link = box.In("l");
                switch (kind)
                {
                    case "out-file": File.CreateSymbolicLink(link, Path.Combine(box.Outside, "f")); break;
                    case "out-dir": Directory.CreateSymbolicLink(link, Path.Combine(box.Outside, "dir")); break;
                    case "out-dir-relative": Directory.CreateSymbolicLink(link, Path.Combine("..", "..", "..", "outside")); break;
                    case "out-missing": File.CreateSymbolicLink(link, Path.Combine(box.Outside, "new")); break;
                    case "parent": Directory.CreateSymbolicLink(link, ".."); break;
                    case "chain": Directory.CreateSymbolicLink(box.In("k"), box.Outside); Directory.CreateSymbolicLink(link, "k"); break;
                    case "root": Directory.CreateSymbolicLink(link, "."); break;
                    case "self": File.CreateSymbolicLink(link, "l"); break;
                    default: Junction(link, Path.Combine(box.Outside, "dir")); break;
                }

                string before = box.Snapshot();
                string outcome = Extract(box.Target, archive, options, async: (bits & 1) != 0);
                string after = box.Snapshot();
                Assert.True(before == after, $"{kind}: {string.Join(", ", entries.AsEnumerable())} bits {bits} ({outcome}) changed:\n{before}\n{after}");
                outcomes[outcome] = outcomes.GetValueOrDefault(outcome) + 1;
            }
        }

        output.WriteLine(kind + ": " + string.Join(", ", outcomes.Select(p => $"{p.Key}={p.Value}")));
    }

    // A link is judged when it is made. Here its path goes through a name that only becomes a link afterwards.
    [Fact]
    public void ALinkIsNotLeftLeadingOutByALaterLinkAlongItsPath()
    {
        NeedsUnixLinks();
        using var box = new Box();
        Directory.CreateDirectory(box.In("sub"));
        Directory.CreateSymbolicLink(box.In("sub/ext"), box.Outside);

        // Made in the other order, "x" is refused: it would lead outside through sub/ext.
        string outcome = Extract(box.Target, Build("tar", Sym("x", "y/ext"), Sym("y", "sub")), null);

        output.WriteLine(outcome);
        Assert.DoesNotContain(LinksLeadingOut(box.Target), l => !l.StartsWith("sub/", StringComparison.Ordinal));
    }

    // ---- random link graphs ----

    private static readonly string[] s_names = ["a", "b", "c", "A", "\u00e9", "e\u0301", "a.", "a ", "..."];

    private static readonly string[] s_steps = ["a", "b", "c", "A", "\u00e9", "e\u0301", ".", "..", "..", "..", "a.", ".. ", "..."];

    private static string Pick(Random r, string[] from) => from[r.Next(r.Next(3) == 0 ? from.Length : Math.Min(3, from.Length))];

    private static string Name(Random r) => string.Join('/', Enumerable.Range(0, 1 + r.Next(r.Next(2) == 0 ? 2 : 4)).Select(_ => Pick(r, s_names)));

    private static string Target(Random r)
    {
        string path = string.Join(r.Next(12) == 0 ? "\\" : "/", Enumerable.Range(0, 1 + r.Next(4)).Select(_ => r.Next(3) == 0 ? ".." : Pick(r, s_steps)));
        return r.Next(30) == 0 ? "/" + path : path;
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void RandomLinkGraphsStayInside(int seed, bool linksAlreadyThere)
    {
        Assert.SkipUnless(s_canLink, "symbolic links");
        int rounds = int.TryParse(Environment.GetEnvironmentVariable("ONEARCHIVE_PLACEMENT_ROUNDS"), CultureInfo.InvariantCulture, out int n) ? n : 1500;
        var outcomes = new SortedDictionary<string, int>();
        for (int round = 0; round < rounds; round++)
        {
            var r = new Random(unchecked(seed * 1_000_003 + round));
            using var box = new Box();
            var already = new List<string>();
            if (linksAlreadyThere)
            {
                for (int i = r.Next(1, 4); i > 0; i--)
                {
                    string at = box.In(Name(r));
                    string to = r.Next(3) == 0 ? box.Outside : Target(r);
                    try
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(at)!);
                        if (File.Exists(at) || Directory.Exists(at) || new FileInfo(at).LinkTarget is not null)
                        {
                            continue;
                        }

                        if (r.Next(2) == 0 && OperatingSystem.IsWindows())
                        {
                            if (!TryJunction(at, r.Next(2) == 0 ? box.Outside : box.Target))
                            {
                                continue;
                            }
                        }
                        else
                        {
                            Directory.CreateSymbolicLink(at, to);
                        }

                        already.Add(at);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }

            var tar = new RawTar();
            var made = new List<string>();
            var log = new StringBuilder();
            for (int i = r.Next(2, 10); i > 0; i--)
            {
                // Later entries often go under, or on top of, earlier ones.
                string name = made.Count > 0 && r.Next(2) == 0 ? made[r.Next(made.Count)] + (r.Next(3) == 0 ? string.Empty : "/" + Pick(r, s_names)) : Name(r);
                int kind = r.Next(10);
                if (kind < 4)
                {
                    string to = Target(r);
                    tar.Entry(name, '2', link: to);
                    log.Append(CultureInfo.InvariantCulture, $"sym '{name}' -> '{to}'; ");
                }
                else if (kind < 6)
                {
                    tar.Entry(name, data: "new"u8.ToArray(), mode: r.Next(2) == 0 ? 0x1A4 : 0x100);
                    log.Append(CultureInfo.InvariantCulture, $"file '{name}'; ");
                }
                else if (kind < 8)
                {
                    int mode = r.Next(4) switch { 0 => 0x140, 1 => 0x1C0, _ => 0x1ED };
                    tar.Entry(name + "/", '5', mode: mode);
                    log.Append(CultureInfo.InvariantCulture, $"dir '{name}' {mode}; ");
                }
                else
                {
                    string to = made.Count > 0 && r.Next(4) != 0 ? made[r.Next(made.Count)] : Name(r);
                    tar.Entry(name, '1', link: to);
                    log.Append(CultureInfo.InvariantCulture, $"hard '{name}' -> '{to}'; ");
                }

                made.Add(name);
            }

            var options = new ArchiveExtractOptions
            {
                AllowWriteThroughSymlinks = r.Next(3) != 0,
                Symlinks = r.Next(8) switch { 0 => LinkPolicy.Unsafe, 1 => LinkPolicy.Skip, _ => LinkPolicy.Safe },
                HardLinks = r.Next(8) == 0 ? LinkPolicy.Skip : LinkPolicy.Safe,
                Existing = (ExistingFilePolicy)r.Next(3),
                UnsafePaths = r.Next(2) == 0 ? UnsafePathHandling.Sanitize : UnsafePathHandling.Reject,
                RestorePermissions = r.Next(4) != 0,
                RestoreTimes = r.Next(4) != 0,
            };

            // The one combination that asks for writes to leave the target.
            if (options.AllowWriteThroughSymlinks && options.Symlinks == LinkPolicy.Unsafe)
            {
                continue;
            }

            string before = box.Snapshot();
            string outcome;
            string Describe() => $"seed {seed} round {round}: {log} through={options.AllowWriteThroughSymlinks} symlinks={options.Symlinks} existing={options.Existing}";
            try
            {
                outcome = Extract(box.Target, tar.End(), options);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException(Describe(), e);
            }

            outcomes[outcome] = outcomes.GetValueOrDefault(outcome) + 1;
            Assert.True(before == box.Snapshot(), Describe() + " changed something outside");
            if (options.Symlinks == LinkPolicy.Safe && !linksAlreadyThere && !OperatingSystem.IsWindows())
            {
                List<string> leading = LinksLeadingOut(box.Target);
                Assert.True(leading.Count == 0, Describe() + " left " + string.Join("; ", leading));
            }
        }

        output.WriteLine(string.Join(", ", outcomes.Select(p => $"{p.Key}={p.Value}")));
    }

    // ---- cost ----

    [Fact]
    public void LongChainsOfLinksDoNotHang()
    {
        NeedsUnixLinks();
        const int Depth = 60;
        const int Hops = 120;
        string down = string.Concat(Enumerable.Repeat("d/", Depth));
        string up = string.Concat(Enumerable.Repeat("../", Depth));
        var entries = new List<E> { Dir(down.TrimEnd('/')) };
        for (int i = 0; i < Hops; i++)
        {
            entries.Add(Sym($"{down}l{i}", $"{up}{down}l{i + 1}"));
        }

        foreach (int links in new[] { 0, 200 })
        {
            using var fresh = new Box();
            var all = new List<E>(entries);
            for (int i = 0; i < links; i++)
            {
                all.Add(Sym("m" + i.ToString(CultureInfo.InvariantCulture), down + "l0"));
            }

            var clock = Stopwatch.StartNew();
            string outcome = Extract(fresh.Target, Build("pax", [.. all]), null);
            output.WriteLine($"{outcome}: {all.Count} entries in {clock.ElapsedMilliseconds} ms");
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), $"took {clock.Elapsed}");
        }
    }

    // ---- hard links ----

    [Theory]
    [InlineData("s", "S")]
    [InlineData("s", "d/../s")]
    [InlineData("\u00e9", "e\u0301")]
    public void AHardLinkOntoAnotherSpellingOfItsSourceKeepsTheContent(string source, string alias)
    {
        using var box = new Box();
        var options = new ArchiveExtractOptions { Existing = ExistingFilePolicy.Overwrite, UnsafePaths = UnsafePathHandling.Sanitize };
        string before = box.Snapshot();
        string outcome = Extract(box.Target, Build("tar", File_(source, "body"), Hard(alias, source)), options);
        output.WriteLine(outcome);
        Assert.Equal(before, box.Snapshot());
        Assert.Equal("body", File.ReadAllText(box.In(source)));
    }

    // ---- Windows ----

    [Theory]
    [InlineData("C:x")]
    [InlineData("C:\\x")]
    [InlineData("\\\\server\\share\\x")]
    [InlineData("\\\\?\\C:\\x")]
    [InlineData("\\??\\C:\\x")]
    [InlineData("\\x")]
    [InlineData("/x")]
    [InlineData("..\\x")]
    [InlineData("a\\..\\..\\x")]
    public void TargetsThatNameAnotherPlaceAreRefused(string target)
    {
        using var box = new Box();
        foreach (string format in new[] { "tar", "zip", "rar" })
        {
            string before = box.Snapshot();
            Assert.Equal("link-escape", Extract(box.Target, Build(format, Sym("l", target)), null));
            Assert.Equal(before, box.Snapshot());
        }
    }

    // A component of dots and spaces must not be read as ".." when the system follows the link that holds it.
    [Theory]
    [InlineData(".. ")]
    [InlineData("...")]
    [InlineData(".. .")]
    [InlineData(" ..")]
    public void ATargetWithOddDotsDoesNotReachTheParent(string dots)
    {
        Assert.SkipUnless(s_canLink, "symbolic links");
        using var box = new Box();
        string outcome = Extract(box.Target, Build("tar", Sym("l", dots + Path.DirectorySeparatorChar + "sib")), null);
        string? content = null;
        try
        {
            content = File.ReadAllText(box.In("l"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }

        output.WriteLine($"{outcome}, reads {content ?? "nothing"}");
        Assert.NotEqual("secret", content);
    }

    private static readonly string[] s_windowsNames =
    [
        "\\\\.\\{0}\\f", "\\\\?\\{0}\\f", "//?/{0}/f", "\\??\\{0}\\f", "a/\\\\?\\{0}/f", "\\\\server\\share\\f", "\\\\localhost\\c$\\f",
        "{0}/f", "C:", "C:/", "a/C:", "C:..\\f", "a/..\\..\\f", "PROGRA~1/f", "TARGET~1/f", "a/SIB~1", ".. /sib", "../sib", ".../sib", "a/.. /.. /sib",
        "a. /.. ./sib", " /sib", ". /sib", "a /f", "a./f", "CON/f", "NUL/f", "a/COM1/f", "CONIN$", "\\\\.\\NUL", "\\\\.\\PhysicalDrive0", "f::$DATA", "a/f:s", "*?<>|\"",
    ];

    [Theory]
    [InlineData(UnsafePathHandling.Reject, false)]
    [InlineData(UnsafePathHandling.Sanitize, false)]
    [InlineData(UnsafePathHandling.Reject, true)]
    [InlineData(UnsafePathHandling.Sanitize, true)]
    public void DriveDeviceAndShareNamesStayInside(UnsafePathHandling unsafePaths, bool literalPrefix)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows path forms");
        foreach (string pattern in s_windowsNames)
        {
            foreach (bool directory in new[] { false, true })
            {
                using var box = new Box();
                string name = pattern.Replace("{0}", box.Outside, StringComparison.Ordinal);
                string target = literalPrefix ? @"\\?\" + box.Target : box.Target;
                string before = box.Snapshot();
                string outcome = Extract(target, Build("pax", directory ? Dir(name) : File_(name, "body")), new() { UnsafePaths = unsafePaths });
                output.WriteLine($"{pattern} {(directory ? "dir" : "file")}: {outcome}");
                Assert.True(before == box.Snapshot(), $"{name} ({outcome}) changed something outside");
            }
        }
    }

    [Theory]
    [InlineData("\\\\.\\C:\\x")]
    [InlineData("C:")]
    [InlineData("a/C:/x")]
    [InlineData("a:b")]
    public void TargetsWithAColonOrDeviceRootAreRefusedOnWindows(string target)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows path forms");
        using var box = new Box();
        Assert.Equal("link-escape", Extract(box.Target, Build("tar", Sym("l", target)), null));
    }

    [Fact]
    public void AShortNameOfAJunctionIsStillAJunction()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "short names");
        using var box = new Box();
        Junction(box.In("longjunctionname"), Path.Combine(box.Outside, "dir"));
        Assert.SkipUnless(Directory.Exists(box.In("LONGJU~1")), "this volume makes no short names");
        foreach (bool through in new[] { false, true })
        {
            string before = box.Snapshot();
            Assert.Equal("link-write-through", Extract(box.Target, Build("tar", File_("LONGJU~1/zz", "x")), new() { AllowWriteThroughSymlinks = through }));
            Assert.Equal(before, box.Snapshot());
        }
    }

    [Theory]
    [InlineData("NUL")]
    [InlineData("nul.txt")]
    [InlineData("d/NUL")]
    [InlineData("CON")]
    [InlineData("d/AUX")]
    [InlineData("COM1")]
    [InlineData("LPT1.txt")]
    [InlineData("CONOUT$")]
    public void DeviceNamesAreFilesOrRefused(string name)
    {
        using var box = new Box();
        string outcome = Extract(box.Target, Build("tar", File_(name, "body")), null);
        bool there = Directory.GetFiles(box.Target, "*", SearchOption.AllDirectories).Length == 1;
        output.WriteLine($"{outcome}, {(there ? "a file in the target" : "no file in the target")}");
        Assert.True(outcome != "ok" || there, $"'{name}' reported success but left no file in the target");
    }
}
