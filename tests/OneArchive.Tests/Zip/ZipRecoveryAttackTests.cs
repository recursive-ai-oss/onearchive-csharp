using RecursiveAI.OneArchive.Zip;
using RecursiveAI.OneCompress;

namespace RecursiveAI.OneArchive.Tests;

/// <summary>Random damage to the headers of archives that hold other archives, read in recovery mode.</summary>
public class ZipRecoveryAttackTests
{
    private static byte[] Make(bool descriptors, ZipMethod method, int depth)
    {
        var output = new MemoryStream();
        var options = new ZipWriterOptions { DataDescriptors = descriptors ? ZipDataDescriptorMode.Always : ZipDataDescriptorMode.Auto, Method = method };
        using (var writer = new ZipWriter(output, options, leaveOpen: true))
        {
            for (int i = 0; i < 4; i++)
            {
                byte[] body = i == 2 && depth > 0
                    ? Make(descriptors, method, depth - 1)
                    : Enumerable.Range(0, 40 + (i * 700)).Select(n => (byte)((n * (i + 3)) % 251)).ToArray();
                writer.WriteEntry(new ArchiveEntry { Name = $"e{depth}-{i}", Kind = ArchiveEntryKind.File, Size = body.Length }, body);
            }
        }

        return output.ToArray();
    }

    private sealed class Counted(byte[] data, bool seekable) : MemoryStream(data, writable: false)
    {
        public long BytesRead { get; private set; }

        public override bool CanSeek => seekable;

        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = base.Read(buffer, offset, count);
            BytesRead += n;
            return n;
        }

        public override int Read(Span<byte> buffer)
        {
            int n = base.Read(buffer);
            BytesRead += n;
            return n;
        }
    }

    [Theory]
    [InlineData(false, ZipMethod.Store)]
    [InlineData(true, ZipMethod.Store)]
    [InlineData(false, ZipMethod.Deflate)]
    [InlineData(true, ZipMethod.Deflate)]
    public void DamagedHeadersGiveTypedErrorsAndBoundedWork(bool descriptors, ZipMethod method)
    {
        byte[] clean = Make(descriptors, method, 2);
        List<int> headers = Enumerable.Range(0, clean.Length - 4).Where(i => clean[i] == 'P' && clean[i + 1] == 'K' && clean[i + 2] < 9).ToList();
        var random = new Random((int)method * 2 + (descriptors ? 1 : 0) + 77);
        var problems = new SortedDictionary<string, string>();
        for (int round = 0; round < 1500; round++)
        {
            byte[] data = round % 4 == 0 ? clean[..random.Next(clean.Length)] : [.. clean];
            for (int n = random.Next(1, 7); n > 0; n--)
            {
                int at = headers[random.Next(headers.Count)] + random.Next(48);
                if (at + 4 > data.Length)
                {
                    continue;
                }

                switch (random.Next(5))
                {
                    case 0: data[at] = (byte)random.Next(256); break;
                    case 1: data[at] = 0xFF; data[at + 1] = 0xFF; break;
                    case 2: data[at] = 0; data[at + 1] = 0; break;
                    case 3: data[at] ^= (byte)(1 << random.Next(8)); break;
                    default: clean.AsSpan(headers[random.Next(headers.Count)], 4).CopyTo(data.AsSpan(at)); break;
                }
            }

            bool seekable = round % 2 == 0;
            var source = new Counted(data, seekable);
            long output = 0;
            long consumed = 0;
            try
            {
                using var reader = new ZipReader(source, new ZipReaderOptions { Recovery = true });
                byte[] buffer = new byte[4096];
                int entries = 0;
                while (reader.GetNextEntry() is not null && ++entries < 2000)
                {
                    if (random.Next(5) == 0)
                    {
                        continue;
                    }

                    try
                    {
                        using Stream content = reader.OpenEntryStream();
                        for (int n; (n = content.Read(buffer)) > 0;)
                        {
                            output += n;
                        }
                    }
                    catch (Exception e) when (e is CompressionException)
                    {
                    }
                }

                consumed = reader.CompressedBytesConsumed;
                if (entries >= 2000)
                {
                    problems.TryAdd("endless", $"round {round}");
                }
            }
            catch (CompressionException)
            {
            }
            catch (Exception e)
            {
                problems.TryAdd(e.GetType().Name + " " + e.TargetSite?.Name, $"round {round}, seekable {seekable}: {e.Message}");
            }

            long work = source.BytesRead + consumed + output;
            if (work > (12L * data.Length) + (1 << 20))
            {
                problems.TryAdd("work", $"round {round}: {work} for {data.Length} bytes");
            }
        }

        Assert.Equal(string.Empty, string.Join('\n', problems.Select(p => p.Key + ": " + p.Value)));
    }
}
