using System.Text;
using System.Text.RegularExpressions;
using static Docent.Quickstart.Output;

namespace Docent.Quickstart;

/// <summary>docent as a server in a container: for many programs, other languages, and agents.</summary>
internal sealed partial class ServerScenarios(Options options)
{
    public async Task Same()
    {
        Title("server-same — the same program, with another connection string");
        await using var servers = new Servers(options, await ServerContainer.StartAsync(options.Beside("server")));
        await servers.OpenAsync();
        foreach (var (name, isRace, run) in new (string, bool, Func<Options, Task>)[]
                 {
                     ("put-find", false, o => new Scenarios(o).PutFind()),
                     ("revise", false, o => new Scenarios(o).Revise()),
                     ("filter-reject", false, o => new Scenarios(o).FilterReject()),
                     ("isolate-delete", false, o => new Scenarios(o).IsolateDelete()),
                     ("engine-fault", false, o => new Scenarios(o).EngineFault()),
                     ("two-processes", true, o => new Scenarios(o).TwoProcesses()),
                     ("files-find", false, o => new FileScenarios(o).Find()),
                     ("files-reread", false, o => new FileScenarios(o).Reread()),
                     ("files-sync", false, o => new FileScenarios(o).Sync()),
                     ("files-unreadable", false, o => new FileScenarios(o).Unreadable()),
                     ("files-attributes", false, o => new FileScenarios(o).Attributes()),
                     ("files-long", false, o => new FileScenarios(o).Long()),
                     ("files-engine-fault", false, o => new FileScenarios(o).EngineFault()),
                     ("files-interrupt", true, o => new FileScenarios(o).Interrupt()),
                 })
        {
            var inside = await CaptureAsync(() => run(options), isShown: false);
            var remote = await CaptureAsync(() => run(options.At(servers)), isShown: true);

            // Where processes race, how far each of them got differs from run to run, wherever the instance is.
            var expected = Comparable(inside, isRace);
            var seen = Comparable(remote, isRace);
            foreach (var line in expected.Except(seen).Take(5)) Show($"- {line}");
            foreach (var line in seen.Except(expected).Take(5)) Show($"+ {line}");
            Check($"{name}: {(isRace ? "the same checks hold" : "the same output")} as with the instance inside the program ({expected.Length} lines)", expected.SequenceEqual(seen));
        }

        Title("server-same — wrong connection strings");
        var parts = servers.Connection.Split("; ");
        var refusal = await Refused("server_unavailable", () => DocentClient.OpenAsync($"Endpoint=http://127.0.0.1:9; {parts[1]}"));
        Check("the refusal names the item Endpoint", refusal?.Subject == "Endpoint");
        refusal = await Refused("invalid_key", () => DocentClient.OpenAsync($"{parts[0]}; Key=not-the-key"));
        Check("the refusal names the item Key", refusal?.Subject == "Key");
    }

    /// <summary>Runs something and keeps what it prints.</summary>
    private static async Task<string> CaptureAsync(Func<Task> run, bool isShown)
    {
        var console = Console.Out;
        var kept = new StringWriter();
        Console.SetOut(new Tee(isShown ? [kept, console] : [kept]));
        try
        {
            await run();
        }
        finally
        {
            Console.SetOut(console);
        }

        return kept.ToString();
    }

    /// <summary>The printed lines without what differs from run to run: numbers of processes, times, scores and places on the disk.</summary>
    private static string[] Comparable(string printed, bool onlyChecks) =>
        [.. printed.Split('\n').Where(l => !onlyChecks || l.Contains("[ok]") || l.Contains("[FAIL]")).Select(l => Passing().Replace(l.TrimEnd(), "…"))];

    [GeneratedRegex(@"docent-quickstart-\w+|(?<=^location: |^  location: )\S+|(?<=took )[\d.]+ s|(?<=synced |finished )\d{4}-\S+( \S+)?|\d{4}-\d\d-\d\d[T ]\d\d(:\d\d)+\S*")]
    private static partial Regex Passing();

    private sealed class Tee(TextWriter[] writers) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            lock (writers)
                foreach (var writer in writers) writer.Write(value);
        }

        public override void Write(string? value)
        {
            lock (writers)
                foreach (var writer in writers) writer.Write(value);
        }

        public override void WriteLine(string? value) => Write(value + "\n");
    }

    /// <summary>Instances behind servers. Where a scenario wants another instance, another server is started for it.</summary>
    private sealed class Servers(Options options, ServerContainer main, string suffix = "", ServerContainer.More? more = null) : Place, IAsyncDisposable
    {
        private readonly List<ServerContainer> _beside = [];
        private string _connection = "";

        /// <summary>The server that was started last.</summary>
        public ServerContainer Current => _beside.LastOrDefault() ?? main;

        public override string Connection => _connection;

        public async Task OpenAsync() => _connection = await main.ConnectAsync();

        /// <summary>What a server reads pages with is set when it starts, so another one takes over the data.</summary>
        public override async Task<string> ReadingAsync(string items)
        {
            await Current.KillAsync();
            var server = await ServerContainer.StartAsync(options.Beside("server_" + suffix, $"{options.Embedding};{items}"), (more ?? new()) with { Volume = main.Name });
            _beside.Add(server);
            return await server.ConnectAsync();
        }

        public override Task<string> ForTenantAsync(string ns) => main.ConnectAsync(ns);

        public override async Task<string> BesideAsync(string suffix, string embedding)
        {
            var server = await ServerContainer.StartAsync(options.Beside("server_" + suffix, embedding));
            _beside.Add(server);
            return await server.ConnectAsync();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var server in Enumerable.Reverse(_beside).Append(main)) await server.DisposeAsync();
        }
    }
}
