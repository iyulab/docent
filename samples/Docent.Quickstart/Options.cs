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

          pictures          scanned pages, read by a model inside the program; what comes from a picture says so
          pictures-later    the model comes later: only what was not read is read; then another model
          pictures-fail     pages the model refuses, misses or garbles are named, and only they are tried again
          pictures-remote   the same with a vision model behind an OpenAI-compatible address

          sheets            an Excel workbook, new and old: the row that is asked for, with its sheet, cells and headers
          sheets-large      5,000 rows and 200 columns, compared cell by cell with the workbook
          slides            a presentation: which slide, what the speaker noted, and a slide that is only a picture

          rerank            a model inside the program orders the first results; needs 'prepare-rerank-model', and is not part of 'all'

          server-all        every server scenario below; they need Docker, and build the image from this repository
          server-same       the scenarios above, once inside the program and once with a server: the same output
          server-upload     files over HTTP with curl: accepted at once, followed until they are found
          server-keys       one tenant cannot tell what another one has; keys that only read, and revoked ones
          server-restart    the server is killed on the way: no accepted file is lost, none is read twice
          server-mcp        an agent searches, reads on and looks for exact words
          server-share      300 files of one tenant do not hold up the one file of another
          server-offline    no way out of the network; the model comes from an image of its own
          server-rerank     a second model orders the first results, and may fail
          server-quiet      what is in the log, and what the health check says
          server-swap       another model, filled beside the one in use
          server-folder     a collection that follows a folder of the server
          server-reading    scanned pages, workbooks and slides without a way out of the network; a long scan does not hold up others
          server-rerank-local  the scenario «rerank» with a server; not part of 'server-all'

          describe          what the instance knows about itself
          writer, reader    the two sides of two-processes, to run in two terminals
          prepare-model     download the local models (once); without them the sample uses vectors that know no meaning, and reads no pictures
          prepare-rerank-model  download the model for «rerank» (once, about 600 MB)
          embedding-server  the mock embedding server by itself: [--port 8089] [--refuse "<part of a text>"]

        Without --connection the sample keeps a SQLite instance beside its binaries. For PostgreSQL (with pgvector):
          --connection "Store=postgres; Host=localhost; Database=postgres; Username=postgres; Password=…; Embedding=deterministic"
        """;

    /// <summary>Where files are kept that the sample had to download.</summary>
    public static string Downloads { get; } = Path.Combine(Repository, "models", "samples");

    /// <summary>The folder of the repository, or the current one outside of it.</summary>
    public static string Repository => Path.GetDirectoryName(Path.GetDirectoryName(FindModelFolder()))!;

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

        var options = new Options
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
        options.Place = new InProgram(options);
        return options;
    }

    /// <summary>Where the scenarios find their instances.</summary>
    public Place Place { get; private set; } = null!;

    /// <summary>These options with the instances somewhere else.</summary>
    public Options At(Place place)
    {
        var copy = (Options)MemberwiseClone();
        copy.Place = place;
        return copy;
    }

    /// <summary>The same store with another instance in it, and another embedding.</summary>
    public string Beside(string suffix, string embedding) => Edit(builder => Move(builder, suffix)) + ";" + embedding;

    /// <summary>The same store and embedding with another instance.</summary>
    public string Beside(string suffix)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = Connection };
        Move(builder, suffix);
        return builder.ConnectionString;
    }

    /// <summary>The same instance with another embedding.</summary>
    public string With(string embedding) => Edit(_ => { }) + ";" + embedding;

    /// <summary>The embedding of the connection string, for another instance.</summary>
    public string Embedding
    {
        get
        {
            var (all, own) = (new DbConnectionStringBuilder { ConnectionString = Connection }, new DbConnectionStringBuilder());
            foreach (var item in EmbeddingItems)
                if (all.TryGetValue(item, out var value)) own[item] = value;
            return own.ConnectionString;
        }
    }

    /// <summary>Where the model is that reads pages.</summary>
    public string PageModelFolder => Path.Combine(Path.GetDirectoryName(ModelFolder)!, "ocr-ko");

    /// <summary>Where the model is that orders results.</summary>
    public string RerankModelFolder => Path.Combine(Path.GetDirectoryName(ModelFolder)!, "bge-reranker-v2-m3");

    /// <summary>The folder of a SQLite instance; null for PostgreSQL.</summary>
    public static string? FolderOf(string connection)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connection };
        return builder.TryGetValue("Data Source", out var folder) ? (string)folder : null;
    }

    private static readonly string[] EmbeddingItems = ["Embedding", "Model", "Embedding Endpoint", "Embedding Key", "Dimensions"];

    private static void Move(DbConnectionStringBuilder builder, string suffix)
    {
        if (IsPostgres(builder)) builder["Schema"] = $"{(builder.TryGetValue("Schema", out var schema) ? schema : "docent")}_{suffix}";
        else builder["Data Source"] = $"{builder["Data Source"]}-{suffix}";
    }

    private string Edit(Action<DbConnectionStringBuilder> edit)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = Connection };
        foreach (var item in EmbeddingItems) builder.Remove(item);
        edit(builder);
        return builder.ConnectionString;
    }

    /// <summary>Whether the store is a database that is reached over the network.</summary>
    public bool HasDatabase => IsPostgres(new DbConnectionStringBuilder { ConnectionString = Connection });

    private static bool IsPostgres(DbConnectionStringBuilder builder) => builder.TryGetValue("Store", out var store) && string.Equals((string)store, "postgres", StringComparison.OrdinalIgnoreCase);

    private static string FindModelFolder()
    {
        const string relative = "models/multilingual-e5-small";
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "Docent.slnx"))) return Path.Combine(folder.FullName, relative);
        return Path.GetFullPath(relative);
    }
}
