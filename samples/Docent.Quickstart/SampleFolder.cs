using System.Security.Cryptography;

namespace Docent.Quickstart;

/// <summary>A copy of the sample documents that a scenario may change. It goes away with the scenario.</summary>
internal sealed class SampleFolder : IDisposable
{
    private const string HwpSamples = "https://raw.githubusercontent.com/neolord0/hwplib/db5269ff723e88626403e3f2b7335ef77213b4f9/sample_hwp/";
    private readonly string _above = Directory.CreateTempSubdirectory("docent-quickstart-").FullName;

    private SampleFolder() => Path = Directory.CreateDirectory(System.IO.Path.Combine(_above, "manuals")).FullName;

    public string Path { get; private set; }

    /// <summary>Where the sample documents are in the repository.</summary>
    public static string Source { get; } = FindSource();

    public static SampleFolder Empty() => new();

    /// <summary>The documents that can be read, in all formats.</summary>
    public static async Task<SampleFolder> ReadableAsync()
    {
        var folder = new SampleFolder();
        folder.CopyIn("readable");
        await folder.AddHwpAsync("source.hwp", "577ed53fc8a652e63485b000da0a71f733a155a4b2e067174415e27f97e41762");
        return folder;
    }

    public string At(string name) => System.IO.Path.Combine(Path, name);

    /// <summary>Copies a part of the sample documents. The copies keep their times of modification.</summary>
    public void CopyIn(string part)
    {
        var from = System.IO.Path.Combine(Source, part);
        foreach (var file in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
        {
            var to = At(System.IO.Path.GetRelativePath(from, file));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(to)!);
            File.Copy(file, to);
        }
    }

    /// <summary>Writes a file, a little in the past: a file changed just now is read again by the next synchronization, to be sure.</summary>
    public void Write(string name, string text)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(At(name))!);
        File.WriteAllText(At(name), text);
        File.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddSeconds(-5));
    }

    /// <summary>
    /// Adds a Hangul 5.0 file. No free program writes this format, so two files from the tests of hwplib (Apache-2.0)
    /// serve as samples. They are not part of this repository: they are downloaded once, and checked.
    /// </summary>
    public async Task AddHwpAsync(string name, string sha256)
    {
        var cache = System.IO.Path.Combine(Options.Downloads, name);
        if (!File.Exists(cache))
        {
            using var http = new HttpClient();
            byte[] content;
            try
            {
                content = await DownloadAsync(http, HwpSamples + name);
            }
            catch (HttpRequestException e)
            {
                throw new InvalidOperationException($"The sample {name} is downloaded once from {HwpSamples + name}, and that failed: {e.Message} Connect to the internet, or put the file at {cache}.", e);
            }

            Directory.CreateDirectory(Options.Downloads);
            await File.WriteAllBytesAsync(cache, content);
        }

        if (Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(cache))) != sha256)
            throw new InvalidOperationException($"The file {cache} is not the sample it should be. Delete it to have it downloaded again.");
        File.Copy(cache, At(name));
        File.SetLastWriteTimeUtc(At(name), DateTime.UtcNow.AddSeconds(-5)); // As in Write: it may have been downloaded just now.
    }

    /// <summary>A server that is busy for a moment is asked again, four times within half a minute.</summary>
    private static async Task<byte[]> DownloadAsync(HttpClient http, string address)
    {
        for (var wait = 2; ; wait *= 2)
        {
            try
            {
                return await http.GetByteArrayAsync(address);
            }
            catch (HttpRequestException e) when (wait <= 16 && e.StatusCode is (null or >= System.Net.HttpStatusCode.InternalServerError))
            {
                await Task.Delay(TimeSpan.FromSeconds(wait));
            }
        }
    }

    /// <summary>Moves the folder, as a person tidying up would.</summary>
    public void Move()
    {
        var to = System.IO.Path.Combine(_above, "archive");
        Directory.Move(Path, to);
        Path = to;
    }

    /// <summary>Every file with its content and time, to see whether anything was touched.</summary>
    public string Snapshot() => string.Join('\n', Directory.GetFileSystemEntries(Path, "*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true })
        .Order(StringComparer.Ordinal)
        .Select(p => $"{p} {File.GetLastWriteTimeUtc(p).Ticks} {(File.Exists(p) ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))) : "")}"));

    /// <summary>The lines of the text a document was made from, without the marks of headings and tables.</summary>
    public static string[] Manuscript(string name, int? page = null)
    {
        var lines = File.ReadAllLines(System.IO.Path.Combine(Source, "manuscripts", System.IO.Path.GetFileNameWithoutExtension(name) + ".txt"));
        if (name.EndsWith(".txt", StringComparison.Ordinal)) return [.. lines.Where(l => l.Length > 0)];
        if (page is { } wanted)
        {
            for (; wanted > 1; wanted--) lines = lines[(Array.IndexOf(lines, "[page]") + 1)..];
            if (Array.IndexOf(lines, "[page]") is >= 0 and var end) lines = lines[..end];
        }

        return [.. lines.Where(l => l.Length > 0 && l != "[page]").Select(l => l[0] switch
        {
            '#' => l.TrimStart('#').Trim(),
            '|' => string.Join(" | ", l.Trim('|').Split('|').Select(c => c.Trim())),
            _ => l,
        })];
    }

    public void Dispose() => Directory.Delete(_above, recursive: true);

    private static string FindSource()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(System.IO.Path.Combine(folder.FullName, "Docent.slnx"))) return System.IO.Path.Combine(folder.FullName, "samples", "documents");
        throw new DirectoryNotFoundException("The sample documents are part of the repository; run the sample from there.");
    }
}
