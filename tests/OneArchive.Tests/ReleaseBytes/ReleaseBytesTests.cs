using System.Collections.Concurrent;
using System.Security.Cryptography;
using RecursiveAI.ReleaseBytes;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>
/// The guide promises that each codec and level writes the same bytes in every release of a major version. The expected
/// hashes in release-hashes.txt were made from the published 1.2.2 packages by tools/release-hashes.
/// </summary>
public class ReleaseBytesTests
{
    // The only outputs allowed to differ from 1.2.2, each with its new hash. Do not add to this list to make the test pass:
    // different bytes for the same input and options are a major version.
    private const string Pieces = "LZMA and lzip bytes no longer depend on how the input is split; these are the bytes of one write";
    private const string Zstandard = "7z Zstandard folders carry the method ID and properties other tools read";
    private const string RawVersion = "a raw zip entry without a version needed takes the value APPNOTE 4.4.3.2 gives its method or encryption";
    private const string CpioInode = "inode numbers given to entries without one no longer repeat a number an entry set";
    private const string ArName = "a GNU ar name with '/' goes to the name table: inline, it was cut at the '/'";
    private const string CfbZero = "[MS-CFB] 2.6.1: a stream has no times, so the field is zero";

    private static readonly (string Name, string Hash, string Reason)[] s_exceptions =
    [
        ("7z Zstd solid, pieces", "e98787a43900b1ac1a68fa922767adce1bc19e9fc6c9958189ec29b06ed9e783", Zstandard),
        ("7z Zstd solid, whole", "e98787a43900b1ac1a68fa922767adce1bc19e9fc6c9958189ec29b06ed9e783", Zstandard),
        ("7z Zstd, pieces", "f29195b0e27a880f7b9b5450cbfaef12be081f5bd72fd37dd932b27672f1a894", Zstandard),
        ("7z Zstd, whole", "f29195b0e27a880f7b9b5450cbfaef12be081f5bd72fd37dd932b27672f1a894", Zstandard),
        ("ar Gnu, name with a slash, pieces", "05d90bf17af9b6d35b96e6a3c2c9e710b3d18752b1e3f4e31ece6ec235e4c9d9", ArName),
        ("ar Gnu, name with a slash, whole", "05d90bf17af9b6d35b96e6a3c2c9e710b3d18752b1e3f4e31ece6ec235e4c9d9", ArName),
        ("compound file, stream entry with a modified time", "93ab62d33eefca18e066a6d4ecfdcaa054dc528ba95c2f90ff71efb117c259a6", CfbZero),
        ("cpio Crc, inode set on one entry only", "bfc545a34e8f52f968cbe8ccd629ad6fcb6104f565b6d33914f10603ad221ffb", CpioInode),
        ("cpio Newc, inode set on one entry only", "60bc4c3191fa43228fd2ebfe0353729d9d2d74265c0990c289e4499aaa470f82", CpioInode),
        ("cpio Odc, inode set on one entry only", "ddfb0ae9b46cc4542405bdc94d839bbc4e35d951b18fdfe62b63a6991dcbcd2b", CpioInode),
        ("lzip level 1, far, pieces", "7c8abf2e76b479400f3fb83287baf38f8f207f9ed25271e9c5cf2de8f430abca", Pieces),
        ("lzip level 6, far, pieces", "09a5f5da0aa0473960d95e1edd21ebfbeb1441dee586e695b7f40f80d2c38cdf", Pieces),
        ("lzma level 6, far, pieces", "9cc695ece69d924e56c8a120b5c4d9b32213dfad37717269a2f818fc3c634c25", Pieces),
        ("zip raw entry, method Lzma, flags 2, version needed unset", "d941d0b217ea94c862e3821df9fbb6ee37b52f000d535f83630903be7c6d7d89", RawVersion),
        ("zip raw entry, method Store, flags 1, version needed unset", "165be6a49afd5807ec9d65693905a6a23d17c62b2e9e3b0984b26ad7f1330a53", RawVersion),
        ("zip raw entry, method Xz, flags 0, version needed unset", "db7aba3f8e0acf9744a5c225e871e8d279a8bc56ac785c4dddd586da1d15ad44", RawVersion),
        ("7z Zstd, far, pieces", "598cac29bfb79a121368bcade189d6cea4190948e4185e2eb799883baa3bddad", Zstandard),
        ("7z Zstd, far, whole", "598cac29bfb79a121368bcade189d6cea4190948e4185e2eb799883baa3bddad", Zstandard),
        ("Archive.Create Tar Lzip, far", "14733b40f086678e5fc27b76508613fe0ef4cff50d9cbe8cffc763c043af3df4", Pieces),
        ("Archive.Create single file Lzip, far", "14733b40f086678e5fc27b76508613fe0ef4cff50d9cbe8cffc763c043af3df4", Pieces),
    ];

    private static string Hash(Case c) => Convert.ToHexStringLower(SHA256.HashData(c.Compress()));

    [Fact]
    public void EveryCodecWritesTheBytesOfTheFirstReleaseOfThisMajorVersion()
    {
        var expected = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "testdata", "release", "release-hashes.txt"))
            .Select(l => l.Split("  ", 2))
            .ToDictionary(p => p[1], p => p[0]);
        var exceptions = s_exceptions.ToDictionary(e => e.Name);
        Case[] cases = [.. Cases.All()];
        var failures = new ConcurrentBag<string>();
        var oneAtATime = new Lock();
        Parallel.ForEach(cases, new ParallelOptions { MaxDegreeOfParallelism = 4 }, c =>
        {
            string actual;
            try
            {
                // The strongest LZMA levels take hundreds of megabytes each: one at a time, and freed before the next.
                if (c.Group is "lzma" or "xz" or "lzip" && (c.Name.Contains("level 7", StringComparison.Ordinal)
                    || c.Name.Contains("level 8", StringComparison.Ordinal) || c.Name.Contains("level 9", StringComparison.Ordinal)))
                {
                    lock (oneAtATime)
                    {
                        actual = Hash(c);
                        GC.Collect();
                    }
                }
                else
                {
                    actual = Hash(c);
                }
            }
            catch (Exception e)
            {
                failures.Add($"{c.Name}: {e.GetType().Name}: {e.Message}");
                return;
            }

            if (!expected.TryGetValue(c.Name, out string? release))
            {
                failures.Add($"{c.Name}: no hash from the published packages (make them again with tools/release-hashes); now {actual}");
            }
            else if (exceptions.TryGetValue(c.Name, out var exception))
            {
                if (actual != exception.Hash || actual == release)
                {
                    failures.Add($"{c.Name}: listed as an exception ({exception.Reason}) with {exception.Hash}, now {actual}, published {release}");
                }
            }
            else if (actual != release)
            {
                failures.Add($"{c.Name}: published {release}, now {actual}");
            }
        });

        var names = cases.Select(c => c.Name).ToHashSet();
        foreach (string gone in expected.Keys.Concat(exceptions.Keys).Where(n => !names.Contains(n)))
        {
            failures.Add($"{gone}: has a hash but no case");
        }

        Assert.True(failures.IsEmpty,
            "Compressed output changed. The same input and options must give the same bytes in every release of a major version; "
            + $"a change here is a major version.\n{failures.Count} of {cases.Length} cases:\n{string.Join('\n', failures.Order(StringComparer.Ordinal))}");
    }
}
