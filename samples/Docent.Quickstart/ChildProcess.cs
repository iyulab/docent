using System.Diagnostics;
using System.Text;

namespace Docent.Quickstart;

/// <summary>This same program in another process, stepped through its standard input and output.</summary>
internal sealed class ChildProcess : IDisposable
{
    private readonly Process _process;
    private readonly string _label;
    private readonly StringBuilder _seen = new();

    public ChildProcess(string label, IEnumerable<string> arguments)
    {
        _label = label;
        var start = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardInput = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
        if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet") start.ArgumentList.Add(typeof(ChildProcess).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        _process = Process.Start(start)!;
    }

    /// <summary>Waits for the process to print a line with this word.</summary>
    public async Task Until(string word)
    {
        while (await NextLine() is { } line)
            if (line.Trim() == word) return;
        throw new InvalidOperationException($"The {_label} process ended early.");
    }

    public void Go() => _process.StandardInput.WriteLine();

    /// <summary>Waits for the end and returns everything that was printed.</summary>
    public async Task<string> Finish()
    {
        while (await NextLine() is not null)
        {
        }

        await _process.WaitForExitAsync();
        if (_process.ExitCode != 0) Output.Check($"the {_label} process succeeded", false);
        return _seen.ToString();
    }

    /// <summary>Ends the process the hard way, as a power cut would.</summary>
    public async Task Kill()
    {
        _process.Kill();
        await _process.WaitForExitAsync();
    }

    public void Dispose()
    {
        if (!_process.HasExited) _process.Kill();
        _process.Dispose();
    }

    private async Task<string?> NextLine()
    {
        var line = await _process.StandardOutput.ReadLineAsync();
        if (line is null) return null;
        _seen.AppendLine(line);
        if (line.Length > 0) Console.WriteLine($"  [{_label} {_process.Id}] {line}");
        return line;
    }
}
