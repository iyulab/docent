using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Docent.Quickstart;

/// <summary>Calls the docker command.</summary>
internal static class Docker
{
    /// <summary>The images are made for the processor of this machine, so that what is tried here is not emulated.</summary>
    public static string Platform { get; } = RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux/arm64" : "linux/amd64";

    public static async Task<string> RunAsync(params IEnumerable<string> arguments)
    {
        var (code, output) = await TryAsync(arguments);
        return code == 0 ? output.Trim() : throw new InvalidOperationException($"'docker {string.Join(' ', arguments.Take(2))}' failed: {output.Trim()}");
    }

    public static async Task<(int Code, string Output)> TryAsync(params IEnumerable<string> arguments)
    {
        var start = new ProcessStartInfo("docker", arguments) { RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8 };
        using var process = Process.Start(start) ?? throw new InvalidOperationException("The server scenarios need Docker.");
        var output = process.StandardOutput.ReadToEndAsync();
        var problems = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        return (process.ExitCode, await output + await problems);
    }

    /// <summary>Builds an image from this repository. What did not change is not built again.</summary>
    public static async Task BuildAsync(string image, string file, params string[] more)
    {
        Console.WriteLine($"Building the image {image} from {file}…");
        await RunAsync(["build", "--quiet", "--platform", Platform, "--tag", image, "--file", Path.Combine(Options.Repository, file), .. more, Options.Repository]);
    }
}
