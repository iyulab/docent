using System.Diagnostics;
using System.Text.Json;
using Docent.Core;

namespace Docent.Server;

/// <summary>
/// Reads a file in a process of its own. The server stopped while it read that file before, and nobody can tell whether the
/// file was the reason. Read apart, a file that takes its reader down takes nothing else with it, and is known for sure.
/// </summary>
internal sealed class ReadingApart(string? program = null, long? memory = null) : IFileApart
{
    /// <summary>The command of the server's program that does the reading: the file comes in, what was read goes out.</summary>
    public const string Command = "read";

    /// <summary>The same for a picture of one page.</summary>
    public const string DrawCommand = "draw";

    public async Task<Extraction> ReadAsync(string name, byte[] content, CancellationToken ct) =>
        await RunAsync<Extraction>([Command, name], content, ct).ConfigureAwait(false)
        ?? Extraction.Unreadable(DocumentReason.Damaged, "it ends the program that reads it: it is broken, or takes more memory than there is");

    public IPagePictures Draw(string name, byte[] content) => new PicturesApart(this, name, content);

    /// <summary>Runs the program on a file and gives its answer; null when it ended without one.</summary>
    /// <param name="arguments">The command, the document's name, which says what kind of file it is, and what else the command takes.</param>
    /// <param name="content">The file.</param>
    /// <param name="ct">Ends the program.</param>
    private async Task<T?> RunAsync<T>(string[] arguments, byte[] content, CancellationToken ct)
        where T : class
    {
        var start = new ProcessStartInfo(Environment.ProcessPath is { } own && Path.GetFileNameWithoutExtension(own) == "dotnet" ? own : "dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in arguments.Prepend(program ?? typeof(ReadingApart).Assembly.Location)) start.ArgumentList.Add(argument);
        if (memory is not null) start.Environment["DOTNET_GCHeapHardLimit"] = memory.Value.ToString("x", System.Globalization.CultureInfo.InvariantCulture);
        using var process = Process.Start(start)!;
        try
        {
            var printed = process.StandardOutput.ReadToEndAsync(ct);
            var ignored = process.StandardError.ReadToEndAsync(ct);
            try
            {
                await process.StandardInput.BaseStream.WriteAsync(content, ct).ConfigureAwait(false);
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // It has ended already.
            }

            var answer = await printed.ConfigureAwait(false);
            await ignored.ConfigureAwait(false);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            return process.ExitCode == 0 ? JsonSerializer.Deserialize<T>(answer.AsSpan(answer.TrimEnd().LastIndexOf('\n') + 1)) : null;
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    /// <summary>The other side: reads what comes in, or draws a page of it.</summary>
    public static async Task AnswerAsync(string name, int? page = null)
    {
        // When memory runs out, the system is to end this process and not the server.
        if (OperatingSystem.IsLinux()) await File.WriteAllTextAsync("/proc/self/oom_score_adj", "1000").ConfigureAwait(false);
        using var content = new MemoryStream();
        await using (var input = Console.OpenStandardInput()) await input.CopyToAsync(content).ConfigureAwait(false);
        var files = Satellite.Find<IFileReading>(LocalInstance.FilesPackage)!;
        Console.Out.WriteLine();
        if (page is null)
        {
            Console.Out.WriteLine(JsonSerializer.Serialize(files.Read(name, content.ToArray())));
            return;
        }

        using var pictures = files.Draw(name, content.ToArray());
        Console.Out.WriteLine(JsonSerializer.Serialize(await pictures.DrawAsync(page.Value, CancellationToken.None).ConfigureAwait(false)));
    }

    private sealed class PicturesApart(ReadingApart apart, string name, byte[] content) : IPagePictures
    {
        public async Task<PagePicture> DrawAsync(int page, CancellationToken ct) =>
            await apart.RunAsync<PagePicture>([DrawCommand, name, page.ToString(System.Globalization.CultureInfo.InvariantCulture)], content, ct).ConfigureAwait(false) ?? new PagePicture(null);

        public void Dispose()
        {
            // Each page has a process of its own.
        }
    }
}
