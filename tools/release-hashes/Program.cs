using System.Security.Cryptography;
using RecursiveAI.ReleaseBytes;

var lines = new List<string>();
foreach (Case c in Cases.All())
{
    // A case the release cannot run (content it refuses, a method it lacks) is printed and left out.
    try
    {
        lines.Add($"{Convert.ToHexStringLower(SHA256.HashData(c.Compress()))}  {c.Name}");
    }
    catch (Exception e)
    {
        Console.Error.WriteLine($"{c.Name}: {e.GetType().Name}: {e.Message}");
        Environment.ExitCode = 1;
    }

    if (c.Group is "lzma" or "xz" or "lzip")
    {
        GC.Collect();
    }
}

File.WriteAllText(args[0], string.Join('\n', lines) + "\n");
Console.WriteLine($"{lines.Count} hashes");
