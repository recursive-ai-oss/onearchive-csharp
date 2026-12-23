using RecursiveAI.OneArchive.Internal;
using RecursiveAI.OneCompress;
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

    private static void NeedsLinks() => TestLinks.Require();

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
    public void ReportWhatThisMachineCanCreate() => output.WriteLine($"symbolic links: {TestLinks.CanCreate}");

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
        Assert.SkipUnless(TestLinks.CanCreate, "symbolic links");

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
        Assert.SkipUnless(TestLinks.CanCreate, "symbolic links");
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
        NeedsLinks();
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
            Assert.Equal("body", File.ReadAllText(box.In("F/Versions/A/Lib")));

            foreach (string link in new[] { "F/Lib", "F/bin/tool", "F/Versions/Current", "loop", "gone" })
            {
                Assert.NotNull(new FileInfo(box.In(link)).LinkTarget);
            }

            // Windows cannot open a link whose stored target is written with '/'.
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal("body", File.ReadAllText(box.In("F/bin/tool")));
                Assert.Equal("body", File.ReadAllText(box.In("F/Lib")));
            }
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
        Assert.SkipUnless(kind == "junction" ? OperatingSystem.IsWindows() : TestLinks.CanCreate, "this kind of link");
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
        NeedsLinks();
        using var box = new Box();
        Directory.CreateDirectory(box.In("sub"));
        Directory.CreateSymbolicLink(box.In("sub/ext"), box.Outside);

        // Made in the other order, "x" is refused: it would lead outside through sub/ext.
        string outcome = Extract(box.Target, Build("tar", Sym("x", "y/ext"), Sym("y", "sub")), null);

        output.WriteLine(outcome);
        Assert.Null(new FileInfo(box.In("x")).LinkTarget);
        if (!OperatingSystem.IsWindows())
        {
            Assert.DoesNotContain(LinksLeadingOut(box.Target), l => !l.StartsWith("sub/", StringComparison.Ordinal));
        }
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
        Assert.SkipUnless(TestLinks.CanCreate, "symbolic links");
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
            HashSet<string> linksBefore = Links(box.Target);
            byte[] bytes = tar.End();
            if (r.Next(5) == 0)
            {
                // Stop in the middle: the archive ends early.
                bytes = bytes[..(r.Next(1, bytes.Length / 512) * 512)];
            }

            string outcome;
            string Describe() => $"seed {seed} round {round}: {log} through={options.AllowWriteThroughSymlinks} symlinks={options.Symlinks} existing={options.Existing}";
            try
            {
                outcome = Extract(box.Target, bytes, options, async: round % 2 == 0);
            }
            catch (Exception e)
            {
                throw new InvalidOperationException(Describe(), e);
            }

            outcomes[outcome] = outcomes.GetValueOrDefault(outcome) + 1;
            Assert.True(before == box.Snapshot(), Describe() + " changed something outside");
            if (options.Symlinks == LinkPolicy.Safe && !OperatingSystem.IsWindows())
            {
                string root = Resolve(box.Target)!;
                foreach (string made_ in Links(box.Target).Except(linksBefore))
                {
                    string path = made_[..made_.IndexOf('\n', StringComparison.Ordinal)];
                    string? real = Resolve(path);
                    Assert.True(real is null || real == root || real.StartsWith(root + "/", StringComparison.Ordinal), $"{Describe()} made {path}, which reaches {real}");
                }
            }

            if (options.Symlinks == LinkPolicy.Safe && !linksAlreadyThere && !OperatingSystem.IsWindows())
            {
                List<string> leading = LinksLeadingOut(box.Target);
                Assert.True(leading.Count == 0, Describe() + " left " + string.Join("; ", leading));
            }
        }

        output.WriteLine(string.Join(", ", outcomes.Select(p => $"{p.Key}={p.Value}")));
    }

    // Every link under a directory, as "path newline target".
    private static HashSet<string> Links(string directory)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([directory]);
        while (pending.TryPop(out string? d))
        {
            string[] entries;
            try
            {
                entries = Directory.GetFileSystemEntries(d);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (string path in entries)
            {
                if (new FileInfo(path).LinkTarget is { } target)
                {
                    found.Add(path + "\n" + target);
                }
                else if (Directory.Exists(path))
                {
                    pending.Push(path);
                }
            }
        }

        return found;
    }

    // ---- the look at links after the last entry ----

    [Theory]
    [InlineData("end", false)]
    [InlineData("end", true)]
    [InlineData("refused", false)]
    [InlineData("refused", true)]
    [InlineData("truncated", false)]
    [InlineData("truncated", true)]
    [InlineData("filter", false)]
    [InlineData("cancel", false)]
    [InlineData("cancel", true)]
    [InlineData("total-size", true)]
    public void StrayLinksAreRemovedHoweverTheRunEndsAndNothingElseIs(string ending, bool async)
    {
        Assert.SkipUnless(TestLinks.CanCreate, "symbolic links");
        using var box = new Box();
        Directory.CreateDirectory(box.In("sub"));
        Directory.CreateSymbolicLink(box.In("sub/ext"), box.Outside);
        File.WriteAllText(box.In("keep"), "keep");
        File.CreateSymbolicLink(box.In("old"), box.Outside);
        E[] entries =
        [
            Sym("x", "y/ext"), Sym("x2", "y/ext/f"), Sym("x3", "x"), Sym("good", "keep"),
            Sym("over", "y/ext"), File_("over", "file"), Sym("y", "sub"),
            ending == "refused" ? File_("../no", "x") : File_("last", new string('z', 4000)),
        ];
        byte[] archive = Build("tar", entries);
        if (ending == "truncated")
        {
            // Cut inside the data of the last file.
            archive = archive[..(Array.LastIndexOf(archive, (byte)'z') - 1000)];
        }

        using var cancel = new CancellationTokenSource();
        var options = new ArchiveExtractOptions
        {
            Existing = ExistingFilePolicy.Overwrite,
            Limits = ending == "total-size" ? new ArchiveLimits { MaxTotalSize = 100 } : new ArchiveLimits(),
            Filter = e =>
            {
                if (e.Name == "last" && ending == "filter")
                {
                    throw new InvalidOperationException("stop");
                }

                if (e.Name == "last" && ending == "cancel")
                {
                    cancel.Cancel();
                }

                return true;
            },
        };
        string before = box.Snapshot();
        Exception? thrown = Record.Exception(() =>
        {
            if (async)
            {
                Archive.ExtractAsync(new MemoryStream(archive), box.Target, options, cancel.Token).AsTask().GetAwaiter().GetResult();
            }
            else
            {
                Archive.Extract(new MemoryStream(archive), box.Target, options, cancel.Token);
            }
        });

        output.WriteLine($"{ending}: {thrown?.GetType().Name} {(thrown as ArchiveSafetyException)?.Rule}");
        Assert.NotNull(thrown);
        Assert.Equal(before, box.Snapshot());
        foreach (string gone in new[] { "x", "x2" })
        {
            Assert.Null(new FileInfo(box.In(gone)).LinkTarget);
        }

        Assert.NotNull(new FileInfo(box.In("good")).LinkTarget);
        Assert.NotNull(new FileInfo(box.In("old")).LinkTarget);
        Assert.NotNull(new FileInfo(box.In("sub/ext")).LinkTarget);
        Assert.Equal("keep", File.ReadAllText(box.In("keep")));
        Assert.Equal("file", File.ReadAllText(box.In("over")));
    }

    // ---- remembered destinations ----

    // A link is followed, then replaced (directly, under another case, or by a hard link's copy) and followed again.
    [Theory]
    [InlineData("symlink")]
    [InlineData("other-case")]
    [InlineData("hard link")]
    [InlineData("file")]
    [InlineData("middle of a chain")]
    public void AReplacedLinkIsNotFollowedFromMemory(string how)
    {
        Assert.SkipUnless(TestLinks.CanCreate && !OperatingSystem.IsWindows(), "symbolic links written with '/'");
        using var box = new Box();
        bool insensitive = Directory.Exists(box.Target.ToUpperInvariant());
        Assert.SkipUnless(how != "other-case" || insensitive, "a case-insensitive file system");
        var entries = new List<E> { Dir("one"), Dir("two"), File_("two/seed", "seed"), Sym("m", "one"), Sym("l", "m"), File_("l/first", "1") };
        entries.Add(how switch
        {
            "symlink" => Sym("l", "two"),
            "other-case" => Sym("L", "two"),
            "hard link" => Hard("l", "two/seed"),
            "file" => File_("l", "now a file"),
            _ => Sym("m", "two"),
        });
        entries.Add(File_("l/second", "2"));
        string before = box.Snapshot();
        string outcome = Extract(box.Target, Build("tar", [.. entries]), new() { AllowWriteThroughSymlinks = true, Existing = ExistingFilePolicy.Overwrite });
        Assert.Equal(before, box.Snapshot());
        Assert.True(File.Exists(box.In("one/first")));
        if (how is "hard link" or "file")
        {
            Assert.Equal("existing-file", outcome);
        }
        else
        {
            Assert.Equal("ok", outcome);
            Assert.True(File.Exists(box.In("two/second")));
            Assert.False(File.Exists(box.In("one/second")));
        }
    }

    // ---- what one counted step can cost ----

    private static int Setting(string name, int otherwise) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), CultureInfo.InvariantCulture, out int n) ? n : otherwise;

    // The work of following links is bounded by a counted budget, so these cases check the outcome that the count gives,
    // never how long it took.
    private void Counted(string what, Box box, byte[] archive, ArchiveExtractOptions? options, string expected)
    {
        string before = box.Snapshot();
        string outcome = Extract(box.Target, archive, options);
        output.WriteLine($"cost {what}: {outcome}, {archive.Length >> 10} KiB of tar");
        Assert.Equal(before, box.Snapshot());
        Assert.Equal(expected, outcome);
    }

    // Links deep in a tree whose targets climb to the top and walk all the way down again, with default options.
    [Theory]
    [InlineData(8)]
    [InlineData(60)]
    public void WalkingDeepRealDirectoriesStaysCheap(int nameLength)
    {
        Assert.SkipUnless(TestLinks.CanCreate && !OperatingSystem.IsWindows(), "symbolic links written with '/'");
        using var box = new Box();
        string one = new('d', nameLength);
        const int Depth = 60;
        string down = string.Join('/', Enumerable.Repeat(one, Depth));
        string climbAndReturn = string.Concat(Enumerable.Repeat("../", Depth)) + down;
        Assert.SkipUnless(CanStore(box, climbAndReturn), "a link target this long");
        int total = Setting("ONEARCHIVE_PLACEMENT_ENTRIES", 8000);
        var entries = new List<E> { Dir(down) };
        while (entries.Count < total * 3 / 4)
        {
            entries.Add(Dir("."));
        }

        for (int i = 0; entries.Count < total; i++)
        {
            entries.Add(Sym($"{down}/m{i}", climbAndReturn));
        }

        Counted($"deep names of {nameLength}, {total} entries", box, Build("pax", [.. entries]), null, "ok");
    }

    // A tree much deeper than one name may be, as write-through extractions can build and as may already be there.
    [Fact]
    public void WalkingAVeryDeepTreeStaysCheap()
    {
        Assert.SkipUnless(TestLinks.CanCreate && !OperatingSystem.IsWindows(), "symbolic links written with '/'");
        using var box = new Box();
        int depth = ((OperatingSystem.IsMacOS() ? 960 : 3900) - box.Target.Length) / 2;
        string down = string.Join('/', Enumerable.Repeat("a", depth));
        Directory.CreateDirectory(box.In(down));
        int length = down.Length;
        while (!CanStore(box, down[..length]))
        {
            length = (length / 2) | 1;
        }

        string target = down[..length];
        // Enough links to spend the budget twice over if every component of every target is counted.
        int total = Setting("ONEARCHIVE_PLACEMENT_DEEP_ENTRIES", LinksPastTheBudget((length + 1) / 2));
        var entries = new List<E>();
        for (int i = 0; i < total; i++)
        {
            entries.Add(Sym("m" + i.ToString(CultureInfo.InvariantCulture), target));
        }

        Counted($"depth {(length + 1) / 2}, {total} links", box, Build("pax", [.. entries]), null, "CompressionLimitException");
    }

    // The same very deep tree, built by the archive alone through links, which write-through allows.
    [Fact]
    public void ADeepTreeBuiltThroughLinksStaysCheapToWalk()
    {
        Assert.SkipUnless(TestLinks.CanCreate && !OperatingSystem.IsWindows(), "symbolic links written with '/'");
        using var box = new Box();
        static string Chain(int n) => string.Join('/', Enumerable.Repeat("a", n));
        int limit = ((OperatingSystem.IsMacOS() ? 960 : 3900) - box.Target.Length) / 2;
        int depth = 63;
        var entries = new List<E> { Dir(Chain(depth)) };
        for (int k = 0; depth + 62 <= limit && CanStore(box, Chain(depth + 62)); k++)
        {
            entries.Add(Sym($"s{k}", Chain(depth)));
            entries.Add(Dir($"s{k}/{Chain(62)}"));
            depth += 62;
        }

        // Entries that make nothing but count towards the bound.
        for (int i = Setting("ONEARCHIVE_PLACEMENT_PADDING", 0); i > 0; i--)
        {
            entries.Add(Dir("."));
        }

        int total = Setting("ONEARCHIVE_PLACEMENT_DEEP_ENTRIES", LinksPastTheBudget(depth));
        for (int i = 0; i < total; i++)
        {
            entries.Add(Sym("m" + i.ToString(CultureInfo.InvariantCulture), Chain(depth)));
        }

        // Following those links stops at the budget, which is counted and so the same on a slow machine.
        string before = box.Snapshot();
        byte[] archive = Build("pax", [.. entries]);
        var e = Assert.Throws<CompressionLimitException>(() => Archive.Extract(new MemoryStream(archive), box.Target, new() { AllowWriteThroughSymlinks = true }));
        Assert.Equal(before, box.Snapshot());
        Assert.Equal("LinkResolutionSteps", e.LimitName);
        Assert.InRange(e.Requested, e.Limit + 1, e.Limit + PathRules.MaxLinkSteps + 1);
    }

    // Looking a name up takes as long as its path is deep, so links into a very deep tree run out sooner than their
    // components alone would: these have three quarters of the budget in components.
    [Fact]
    public void LinksIntoAVeryDeepTreeArePaidForByDepth()
    {
        Assert.SkipUnless(TestLinks.CanCreate && !OperatingSystem.IsWindows(), "symbolic links written with '/'");
        using var box = new Box();
        int depth = ((OperatingSystem.IsMacOS() ? 960 : 3900) - box.Target.Length) / 2;
        string down = string.Join('/', Enumerable.Repeat("a", depth));
        Directory.CreateDirectory(box.In(down));
        int length = down.Length;
        while (!CanStore(box, down[..length]))
        {
            length = (length / 2) | 1;
        }

        var entries = new List<E>();
        for (int i = 0; i < (3 << 16) / ((length + 1) / 2); i++)
        {
            entries.Add(Sym("m" + i.ToString(CultureInfo.InvariantCulture), down[..length]));
        }

        var e = Assert.Throws<CompressionLimitException>(() => Archive.Extract(new MemoryStream(Build("pax", [.. entries])), box.Target));
        Assert.Equal("LinkResolutionSteps", e.LimitName);
    }

    private static int LinksPastTheBudget(int depth) => ((2 << 18) / depth) + 50;

    [Theory]
    [InlineData("n")]
    [InlineData("\u20ac")]
    public void ManyDistinctLongNamesStayCheap(string letter)
    {
        Assert.SkipUnless(TestLinks.CanCreate, "symbolic links");
        using var box = new Box();

        // The longest component most file systems take is 255 bytes.
        string name = string.Concat(Enumerable.Repeat(letter, 240 / Encoding.UTF8.GetByteCount(letter)));
        var entries = new List<E>();
        for (int i = 0; i < 4000; i++)
        {
            entries.Add(Sym($"m{i}", $"{i}{name}/{name}/{name}"));
        }

        string outcomeProbe = $"{name}/{name}/{name}";
        Assert.SkipUnless(CanStore(box, outcomeProbe), "a link target this long");
        Counted($"4000 long names of {letter}", box, Build("pax", [.. entries]), null, "ok");
    }

    // Links averaging more components than an entry's share, in numbers ordinary trees do not reach.
    [Fact]
    public void ThousandsOfDeepRelativeLinksStillExtract()
    {
        Assert.SkipUnless(TestLinks.CanCreate && !OperatingSystem.IsWindows(), "symbolic links written with '/'");
        using var box = new Box();
        string deep = string.Join('/', Enumerable.Range(0, 12).Select(i => "p" + i.ToString(CultureInfo.InvariantCulture)));
        var entries = new List<E> { File_(deep + "/real", "body") };
        for (int i = 0; i < 6000; i++)
        {
            entries.Add(Sym($"{deep}/l{i}", string.Concat(Enumerable.Repeat("../", 12)) + deep + "/real"));
        }

        Assert.Equal("ok", Extract(box.Target, Build("pax", [.. entries]), null));
        Assert.Equal("body", File.ReadAllText(box.In(deep + "/l5999")));
    }

    // ---- names missing when a link is judged, and the length bound ----

    [Theory]
    [InlineData("later is a link")]
    [InlineData("later is a directory")]
    [InlineData("climbs out of a missing name")]
    [InlineData("later chain")]
    public void ANameMissingAtFirstIsLookedAtAgain(string how)
    {
        NeedsLinks();
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "links already there written with '/'");
        using var box = new Box();
        Directory.CreateDirectory(box.In("sub/inner"));
        Directory.CreateSymbolicLink(box.In("sub/inner/ext"), box.Outside);
        Directory.CreateSymbolicLink(box.In("p"), how == "climbs out of a missing name" ? "m/../sub/inner/ext" : "m/inner/ext");
        E[] entries = how switch
        {
            "later is a link" => [Sym("x", "p/f"), Sym("m", "sub")],
            "later is a directory" => [Sym("x", "p/f"), Dir("m/inner")],
            "climbs out of a missing name" => [Sym("x", "p/f")],
            _ => [Sym("x", "p/f"), Sym("m", "n"), Sym("n", "o"), Sym("o", "sub")],
        };
        string before = box.Snapshot();
        string outcome = Extract(box.Target, Build("tar", entries), null);
        Assert.Equal(before, box.Snapshot());
        Assert.Equal(how == "later is a directory" ? "ok" : "link-escape", outcome);
        if (how != "later is a directory")
        {
            Assert.Null(new FileInfo(box.In("x")).LinkTarget);
        }
        else
        {
            Assert.DoesNotContain(LinksLeadingOut(box.Target), l => l.StartsWith("x ", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void ATargetThatGrowsPastTheLengthBoundIsRefused()
    {
        NeedsLinks();
        using var box = new Box();
        string tail = string.Concat(Enumerable.Repeat(Path.DirectorySeparatorChar + new string('n', 200), 3));
        var entries = new List<E>();
        for (int i = 8; i > 0; i--)
        {
            entries.Add(Sym($"l{i}", i == 8 ? "end" : $"l{i + 1}{tail}"));
        }

        entries.Add(Sym("x", "l1"));
        Assert.Equal("link-escape", Extract(box.Target, Build("pax", [.. entries]), null));
        Assert.Null(new FileInfo(box.In("x")).LinkTarget);
    }

    [Fact]
    public void DirectoryModesAppliedBeforeTheErrorStayInside()
    {
        NeedsLinks();
        Assert.SkipUnless(!OperatingSystem.IsWindows(), "modes and links written with '/'");
        using var box = new Box();
        Directory.CreateDirectory(box.In("sub"));
        Directory.CreateSymbolicLink(box.In("sub/ext"), box.Outside);
        byte[] tar = new RawTar()
            .Entry("d/", '5', mode: 0x1C0)
            .Entry("y", '2', link: "d")
            .Entry("y/", '5', mode: 0x140)
            .Entry("x", '2', link: "z/ext")
            .Entry("x/", '5', mode: 0x100)
            .Entry("z", '2', link: "sub")
            .End();
        string before = box.Snapshot();
        string outcome = Extract(box.Target, tar, new() { AllowWriteThroughSymlinks = true });
        output.WriteLine(outcome);
        Assert.Equal(before, box.Snapshot());
        Assert.NotEqual("ok", outcome);
        Assert.Null(new FileInfo(box.In("x")).LinkTarget);
    }

    // ---- ordinary trees with many links stay under the bound ----

    [Fact]
    public void ManyOrdinaryLinksStayUnderTheBound()
    {
        Assert.SkipUnless(TestLinks.CanCreate && !OperatingSystem.IsWindows(), "symbolic links written with '/'");
        using var box = new Box();
        var entries = new List<E> { Dir("usr/lib/x86_64-linux-gnu"), Dir("usr/bin"), Sym("lib", "usr/lib"), Sym("bin", "usr/bin") };
        for (int i = 0; i < 3000; i++)
        {
            string n = i.ToString(CultureInfo.InvariantCulture);
            entries.Add(Sym($"lib/x86_64-linux-gnu/l{n}.so", $"l{n}.so.1"));
            entries.Add(Sym($"lib/x86_64-linux-gnu/l{n}.so.1", $"l{n}.so.1.0"));
            entries.Add(File_($"lib/x86_64-linux-gnu/l{n}.so.1.0", "so"));
            entries.Add(Sym($"bin/t{n}", $"../lib/x86_64-linux-gnu/l{n}.so"));
            entries.Add(Sym($"F{n}.framework/Lib", "Versions/Current/Lib"));
            entries.Add(File_($"F{n}.framework/Versions/A/Lib", "body"));
            entries.Add(Sym($"F{n}.framework/Versions/Current", "A"));
            entries.Add(File_($"F{n}.framework/Versions/Current/Info", "info"));
        }

        // A chain of thirty links, then many files written through its head with a link made between each.
        for (int i = 0; i < 30; i++)
        {
            entries.Add(Sym($"c{i}", i == 29 ? "usr/lib" : $"c{i + 1}"));
        }

        for (int i = 0; i < 2000; i++)
        {
            string n = i.ToString(CultureInfo.InvariantCulture);
            entries.Add(Sym("n" + n, "c0"));
            entries.Add(File_("c0/g" + n, "g"));
        }

        string outcome = Extract(box.Target, Build("tar", [.. entries]), new() { AllowWriteThroughSymlinks = true });
        output.WriteLine($"{outcome}: {entries.Count} entries");
        Assert.Equal("ok", outcome);
    }

    // ---- cost ----

    // Each link of a chain appends a long run of names that lead nowhere. The system refuses such a path at once, and
    // following it here has to stay cheap as well, however few steps it counts.
    [Theory]
    [InlineData(20)]
    public void ChainsThatAppendLongTailsStayCheap(int follows)
    {
        Assert.SkipUnless(TestLinks.CanCreate, "symbolic links");
        follows = int.TryParse(Environment.GetEnvironmentVariable("ONEARCHIVE_PLACEMENT_FOLLOWS"), CultureInfo.InvariantCulture, out int asked) ? asked : follows;
        using var box = new Box();
        // The longest target differs between file systems.
        int names = 2000;
        while (!CanStore(box, "l" + string.Concat(Enumerable.Repeat("/a", names))))
        {
            names /= 2;
        }
        string tail = string.Concat(Enumerable.Repeat("/a", names - 3));
        var entries = new List<E>();
        for (int i = 0; i < 127; i++)
        {
            entries.Add(Sym($"l{i}", $"l{i + 1}{tail}"));
        }

        for (int i = 0; i < follows; i++)
        {
            entries.Add(Sym("m" + i.ToString(CultureInfo.InvariantCulture), "l0"));
        }

        byte[] archive = Build("pax", [.. entries]);
        string before = box.Snapshot();

        // Extraction runs on this thread, so tests running beside it are not counted. Rebuilding the path for every name
        // would allocate hundreds of GiB here.
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        string outcome = Extract(box.Target, archive, null);
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        output.WriteLine($"{names} names a link; {outcome}: {entries.Count} entries, {archive.Length} bytes of tar, {allocated >> 20} MiB allocated");
        Assert.Equal(before, box.Snapshot());
        Assert.True(allocated < 256L << 20, $"{outcome} allocated {allocated >> 20} MiB for {entries.Count} entries");
    }

    private static bool CanStore(Box box, string target)
    {
        string probe = Path.Combine(box.Outside, "probe");
        try
        {
            File.CreateSymbolicLink(probe, target);
        }
        catch (IOException)
        {
            return false;
        }

        File.Delete(probe);
        return true;
    }

    // The most that entries can buy: padding raises the bound, then links spend it on long paths.
    [Fact]
    public void TheBoundOnFollowingLinksKeepsTheWorstCaseShort()
    {
        Assert.SkipUnless(TestLinks.CanCreate && !OperatingSystem.IsWindows(), "symbolic links written with '/'");
        using var box = new Box();
        string one = new('d', 8);
        const int Depth = 60;
        string down = string.Concat(Enumerable.Repeat(one + "/", Depth));
        string up = string.Concat(Enumerable.Repeat("../", Depth));
        var entries = new List<E> { Dir(down.TrimEnd('/')) };
        for (int i = 0; i < 40; i++)
        {
            entries.Add(Sym($"{down}l{i}", $"{up}{down}l{i + 1}"));
        }

        // Entries that make nothing but count towards the bound.
        while (entries.Count < 90_000)
        {
            entries.Add(Dir("."));
        }

        for (int i = 0; entries.Count < 100_000; i++)
        {
            entries.Add(Sym("m" + i.ToString(CultureInfo.InvariantCulture), down + "l0"));
        }

        byte[] archive = Build("pax", [.. entries]);
        string outcome = Extract(box.Target, archive, null);
        output.WriteLine($"{outcome}: {entries.Count} entries");
        Assert.Equal("CompressionLimitException", outcome);
    }

    // ---- cost of ordinary chains ----

    [Fact]
    public void LongChainsOfLinksStopAtTheBound()
    {
        NeedsLinks();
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

            // The chain ends in a missing name, so where its links lead is not remembered and following them spends the
            // budget, which is counted and so the same on a slow machine.
            string outcome = Extract(fresh.Target, Build("pax", [.. all]), null);
            output.WriteLine($"{outcome}: {all.Count} entries");
            Assert.Equal("CompressionLimitException", outcome);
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
        Assert.SkipUnless(TestLinks.CanCreate, "symbolic links");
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
