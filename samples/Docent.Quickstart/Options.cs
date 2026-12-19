using System.Data.Common;

namespace Docent.Quickstart;

/// <summary>The command line. The connection string is the only thing that differs between stores and models.</summary>
internal sealed class Options
{
    public const string ModelRepository = "intfloat/multilingual-e5-small";

    public const string Help = """
        Usage: dotnet run --project samples/Docent.Quickstart -- <command> [--connection "<connection string>"]

          all               every scenario below, one after another
          put-find          store three records and find one, with its anchor
          revise            replace a record, send it unchanged, send the same text under another ID
          filter-reject     filter by attributes; undeclared attributes and ambiguous dates are refused
          isolate-delete    two tenants side by side; deleting needs the name; nothing comes back
          engine-fault      the embedding server refuses one text: the record stays safe and catches up
          two-processes     a reader that knows only the connection string follows a writer; two writers converge
          misconfigured     wrong connection strings stop at opening, by name
          openai            the same program with an OpenAI-compatible embedding server, and with that server down

          files-find        a folder of PDF, Word, Hangul, Markdown and text files; a question for each
          files-reread      read a found passage again with its neighbours, even when the folder is gone
          files-sync        only what changed is read; what was edited, renamed or deleted is followed
          files-unreadable  files that cannot be read have a reason, and every search says so
          files-attributes  a function gives documents their attributes; a wrong one changes nothing
          files-interrupt   killed half-way, run twice at once, read while writing: the result is the same
          files-long        hundreds of pages, cut to what the model takes
          files-engine-fault  the embedding server is down: files are kept, and not read again later

          describe          what the instance knows about itself
          writer, reader    the two sides of two-processes, to run in two terminals
          prepare-model     download the local model (once); without it the sample uses vectors that know no meaning
          embedding-server  the mock embedding server by itself: [--port 8089] [--refuse "<part of a text>"]

        Without --connection the sample keeps a SQLite instance beside its binaries. For PostgreSQL (with pgvector):
          --connection "Store=postgres; Host=localhost; Database=postgres; Username=postgres; Password=…; Embedding=deterministic"
        """;

    /// <summary>Where files are kept that the sample had to download.</summary>
    public static string Downloads { get; } = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(FindModelFolder()))!, "models", "samples");

    public required string Command { get; init; }

    public required string Connection { get; init; }

    public required string ModelFolder { get; init; }

    public int Port { get; init; }

    public string? Refuse { get; init; }

    public bool Step { get; init; }

    public string Name { get; init; } = "A";

    public string? Folder { get; init; }

    public static Options Parse(string[] args)
    {
        string? Value(string name) => Array.IndexOf(args, name) is >= 0 and var i && i + 1 < args.Length ? args[i + 1] : null;

        var model = FindModelFolder();
        var connection = Value("--connection");
        if (connection is null)
        {
            var prepared = File.Exists(Path.Combine(model, "model.onnx"));
            var folder = Path.Combine(AppContext.BaseDirectory, prepared ? "docent-data" : "docent-data-deterministic");
            connection = new DbConnectionStringBuilder { ["Data Source"] = folder, ["Embedding"] = prepared ? "local" : "deterministic" }.ConnectionString;
            if (prepared) connection += $";Model=\"{model}\"";
            else if (args is [not ("help" or "prepare-model" or "embedding-server"), ..])
                Console.WriteLine("note: no local model yet, so texts are compared by their characters, not their meaning. Run 'prepare-model' once to change that.\n");
        }

        return new Options
        {
            Command = args is [{ } command, ..] && !command.StartsWith("--", StringComparison.Ordinal) ? command : "help",
            Connection = connection,
            ModelFolder = model,
            Port = int.TryParse(Value("--port"), out var port) ? port : 0,
            Refuse = Value("--refuse"),
            Step = args.Contains("--step"),
            Name = Value("--name") ?? "A",
            Folder = Value("--folder"),
        };
    }

    /// <summary>The same store with another instance in it, and another embedding.</summary>
    public string Beside(string suffix, string embedding) => Edit(builder =>
    {
        if (IsPostgres(builder)) builder["Schema"] = $"{(builder.TryGetValue("Schema", out var schema) ? schema : "docent")}_{suffix}";
        else builder["Data Source"] = $"{builder["Data Source"]}-{suffix}";
    }) + ";" + embedding;

    /// <summary>The same instance with another embedding.</summary>
    public string With(string embedding) => Edit(_ => { }) + ";" + embedding;

    /// <summary>The folder of a SQLite instance; null for PostgreSQL.</summary>
    public static string? FolderOf(string connection)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connection };
        return builder.TryGetValue("Data Source", out var folder) ? (string)folder : null;
    }

    private string Edit(Action<DbConnectionStringBuilder> edit)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = Connection };
        foreach (var item in new[] { "Embedding", "Model", "Embedding Endpoint", "Embedding Key", "Dimensions" }) builder.Remove(item);
        edit(builder);
        return builder.ConnectionString;
    }

    private static bool IsPostgres(DbConnectionStringBuilder builder) => builder.TryGetValue("Store", out var store) && string.Equals((string)store, "postgres", StringComparison.OrdinalIgnoreCase);

    private static string FindModelFolder()
    {
        const string relative = "models/multilingual-e5-small";
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "Docent.slnx"))) return Path.Combine(folder.FullName, relative);
        return Path.GetFullPath(relative);
    }
}
