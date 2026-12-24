using System.Diagnostics;
using System.Text.Json;
using Docent.Core;

namespace Docent.Server;

/// <summary>
/// Reads a file in a process of its own. The server stopped while it read that file before, and nobody can tell whether the
/// file was the reason. Read apart, a file that takes its reader down takes nothing else with it, and is known for sure.
/// </summary>
internal static class ReadingApart
{
    /// <summary>The command of the server's program that does the reading: the file comes in, what was read goes out.</summary>
    public const string Command = "read";

    /// <param name="name">The document's name, which says what kind of file it is.</param>
    /// <param name="content">The file.</param>
    /// <param name="ct">Ends the reading.</param>
    /// <param name="program">The server's program, when it is not this one.</param>
    /// <param name="memory">The most memory the reading may take, in bytes.</param>
    public static async Task<Extraction> ReadAsync(string name, byte[] content, CancellationToken ct, string? program = null, long? memory = null)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath is { } own && Path.GetFileNameWithoutExtension(own) == "dotnet" ? own : "dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { program ?? typeof(ReadingApart).Assembly.Location, Command, name }) start.ArgumentList.Add(argument);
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
            return process.ExitCode == 0 ? JsonSerializer.Deserialize<Extraction>(answer.AsSpan(answer.TrimEnd().LastIndexOf('\n') + 1))!
                : Extraction.Unreadable(DocumentReason.Damaged, "it ends the program that reads it: it is broken, or takes more memory than there is");
        }
        finally
        {
            if (!process.HasExited) process.Kill();
        }
    }

    /// <summary>The other side: reads what comes in.</summary>
    public static async Task RunAsync(string name)
    {
        // When memory runs out, the system is to end this process and not the server.
        if (OperatingSystem.IsLinux()) await File.WriteAllTextAsync("/proc/self/oom_score_adj", "1000").ConfigureAwait(false);
        using var content = new MemoryStream();
        await using (var input = Console.OpenStandardInput()) await input.CopyToAsync(content).ConfigureAwait(false);
        var files = Satellite.Find<IFileReading>(LocalInstance.FilesPackage)!;
        Console.Out.WriteLine();
        Console.Out.WriteLine(JsonSerializer.Serialize(files.Read(name, content.ToArray())));
    }
}
