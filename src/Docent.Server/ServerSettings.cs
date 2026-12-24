using System.Globalization;

namespace Docent.Server;

/// <summary>What the server is told when it starts. Messages name the settings, never their values.</summary>
internal sealed record ServerSettings
{
    public const string ConnectionName = "DOCENT_CONNECTION", OperatorKeyName = "DOCENT_OPERATOR_KEY", UploadName = "DOCENT_MAX_UPLOAD_MB",
        ModelCallsName = "DOCENT_MAX_MODEL_CALLS", WorkersName = "DOCENT_READERS", FoldersName = "DOCENT_FOLDERS";
    private const int ShortestKey = 16;
    private static readonly string[] Names = [ConnectionName, OperatorKeyName, UploadName, ModelCallsName, WorkersName, FoldersName];

    /// <summary>Where the instance is and which model it uses: the same connection string a program with the instance inside it takes.</summary>
    public required string Connection { get; init; }

    /// <summary>The key that issues and revokes the others.</summary>
    public required string OperatorKey { get; init; }

    /// <summary>The largest file accepted, in bytes.</summary>
    public long MaxUpload { get; init; } = 512L << 20;

    /// <summary>The most calls to the embedding model at once.</summary>
    public int MaxModelCalls { get; init; } = 4;

    /// <summary>How many files are read at once.</summary>
    public int Workers { get; init; } = Math.Clamp(Environment.ProcessorCount / 2, 2, 8);

    /// <summary>Where the folders are that collections can follow: in it, a folder for each namespace, named like it. Null when there are none.</summary>
    public string? Folders { get; init; }

    /// <summary>Whether to write to the console what happens.</summary>
    public bool Log { get; init; }

    /// <summary>The names in the environment that look like settings and are none. They change nothing.</summary>
    public IReadOnlyList<string> Unknown { get; init; } = [];

    /// <summary>The least memory for a server with a model inside, in MB: what the model takes while it works, and room for a file.</summary>
    private const int LeastMemory = 1536;

    /// <summary>Tells what is probably not meant.</summary>
    public void Doubts(Action<string> tell)
    {
        foreach (var name in Unknown) tell($"{name} is not a setting of docent and changes nothing");
        const string Limit = "/sys/fs/cgroup/memory.max";
        if (ConnectionInfo.Parse(Connection).Provider == "local" && File.Exists(Limit) && long.TryParse(File.ReadAllText(Limit), out var limit) && limit >> 20 < LeastMemory)
            tell($"the container may use {limit >> 20} MB of memory; with a local model it needs at least {LeastMemory}, and may be ended while it works");
    }

    public static ServerSettings From(IConfiguration configuration)
    {
        string? Value(string name) => configuration[name] is { Length: > 0 } value ? value : null;

        var connection = Value(ConnectionName) ?? throw Missing(ConnectionName, "Give the connection string of the instance, for example 'Data Source=/data; Embedding=local; Model=/models/multilingual-e5-small'");
        var key = Value(OperatorKeyName) ?? throw Missing(OperatorKeyName, "It is the key that issues the keys programs connect with. Make up a long random one");
        if (key.Length < ShortestKey) throw Invalid(OperatorKeyName, $"must have at least {ShortestKey} characters");
        return new ServerSettings
        {
            Log = true,

            // An orchestrator may add names of its own for a service that is called docent.
            Unknown = [.. configuration.AsEnumerable().Select(p => p.Key).Where(k => k.StartsWith("DOCENT_", StringComparison.OrdinalIgnoreCase) && !k.StartsWith("DOCENT_PORT", StringComparison.OrdinalIgnoreCase)
                && !k.StartsWith("DOCENT_SERVICE_", StringComparison.OrdinalIgnoreCase) && !Names.Contains(k, StringComparer.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)],
            Connection = connection,
            OperatorKey = key,
            MaxUpload = Whole(UploadName, 512, 900) * (1L << 20),
            MaxModelCalls = Whole(ModelCallsName, 4, 1000),
            Folders = Value(FoldersName) is { } folders ? Directory.Exists(folders) ? Path.GetFullPath(folders) : throw Invalid(FoldersName, "names a folder that is not there") : null,
            Workers = Whole(WorkersName, Math.Clamp(Environment.ProcessorCount / 2, 2, 8), 64),
        };

        int Whole(string name, int standard, int most) => Value(name) is not { } text ? standard
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number >= 1 && number <= most ? number
            : throw Invalid(name, $"must be a whole number from 1 to {most}");
    }

    public static DocentException Invalid(string name, string why) => DocentException.Invalid("invalid_setting", $"The setting {name} {why}.", name);

    private static DocentException Missing(string name, string why) => DocentException.Invalid("missing_setting", $"The setting {name} is missing. {why}.", name);
}
