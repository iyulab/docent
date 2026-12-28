using Docent.Server;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

[assembly: AssemblyFixture(typeof(Docent.Tests.PostgresServer))]

namespace Docent.Tests;

/// <summary>One PostgreSQL server for the whole run. Started by the first test that needs it.</summary>
public sealed class PostgresServer : IAsyncDisposable
{
    private readonly Lazy<Task<PostgreSqlContainer>> _container = new(async () =>
    {
        var container = new PostgreSqlBuilder("pgvector/pgvector:pg17").WithCommand("-c", "max_connections=500").Build();
        await container.StartAsync();
        return container;
    });

    public async Task<string> ConnectionStringAsync() => (await _container.Value).GetConnectionString();

    public async ValueTask DisposeAsync()
    {
        if (_container.IsValueCreated) await (await _container.Value).DisposeAsync();
    }
}

/// <summary>Gives each test an instance of its own, in one kind of store.</summary>
public abstract class Store : IAsyncDisposable
{
    public const string Deterministic = "Embedding=deterministic";

    public abstract Task<string> PlaceAsync();

    /// <summary>Everything the instance has stored, as text, to look for things that must not be there.</summary>
    public abstract Task<string> DumpAsync();

    public abstract ValueTask DisposeAsync();

    /// <summary>Connects to the instance. A server lets a connection into one namespace only, so a test that uses another one says so here.</summary>
    public virtual async Task<DocentClient> OpenAsync(string embedding = Deterministic, string ns = DocentClient.DefaultNamespace) => await DocentClient.OpenAsync($"{await PlaceAsync()};{embedding}");
}

/// <summary>An instance in the given store with a server in front of it. Only the connection string tells the difference.</summary>
public sealed class RemoteStore(Store behind) : Store
{
    internal const string OperatorKey = "operator-key-of-the-tests";
    private readonly SemaphoreSlim _starting = new(1);
    private readonly Dictionary<string, DocentServer> _servers = [];

    public override Task<string> PlaceAsync() => behind.PlaceAsync();

    public override Task<string> DumpAsync() => behind.DumpAsync();

    public override async Task<DocentClient> OpenAsync(string embedding = Deterministic, string ns = DocentClient.DefaultNamespace)
    {
        var server = await ServerAsync(embedding);
        return await DocentClient.OpenAsync($"Endpoint={server.Address};Key={await IssueAsync(server, ns, "write")}");
    }

    internal static async Task<string> IssueAsync(DocentServer server, string ns, string access)
    {
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Authorization = new("Bearer", OperatorKey);
        using var answer = await http.PostAsync($"{server.Address}/v1/keys", System.Net.Http.Json.JsonContent.Create(new { @namespace = ns, access }));
        using var body = System.Text.Json.JsonDocument.Parse(await answer.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("key").GetString()!;
    }

    /// <summary>The server for this embedding; the first caller starts it.</summary>
    internal async Task<DocentServer> ServerAsync(string embedding = Deterministic)
    {
        await _starting.WaitAsync();
        try
        {
            if (!_servers.TryGetValue(embedding, out var server))
                _servers[embedding] = server = await DocentServer.StartAsync(new ServerSettings { Connection = $"{await PlaceAsync()};{embedding}", OperatorKey = OperatorKey }, "http://127.0.0.1:0");
            return server;
        }
        finally
        {
            _starting.Release();
        }
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var server in _servers.Values) await server.DisposeAsync();
        await behind.DisposeAsync();
    }
}

public sealed class SqliteStore : Store
{
    /// <summary>Whether a word, in any case, is anywhere in the files of the instance and their logs.</summary>
    public bool Holds(string word) => Directory.GetFiles(Folder, "*.db*").Where(f => !f.EndsWith("-shm", StringComparison.Ordinal)).Any(f =>
    {
        using var reader = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd().Contains(word, StringComparison.OrdinalIgnoreCase);
    });

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "docent-tests", Guid.NewGuid().ToString("N"));

    public string Folder => _folder;

    public override Task<string> PlaceAsync() => Task.FromResult($"Data Source={_folder}");

    // Not the «-shm» files: they hold where things are, never the things, and the store may lock them.
    public override Task<string> DumpAsync() => Task.FromResult(string.Concat(Directory.GetFiles(_folder).Where(f => !f.EndsWith("-shm", StringComparison.Ordinal)).Select(f =>
    {
        using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    })));

    public override ValueTask DisposeAsync()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
        return ValueTask.CompletedTask;
    }
}

public sealed class PostgresStore(PostgresServer server) : Store
{
    private readonly string _schema = "t" + Guid.NewGuid().ToString("N")[..12];

    public override async Task<string> PlaceAsync() => $"Store=postgres;Schema={_schema};{await server.ConnectionStringAsync()}";

    public override async Task<string> DumpAsync()
    {
        await using var source = NpgsqlDataSource.Create(await server.ConnectionStringAsync());
        var tables = new List<string>();
        await using (var list = source.CreateCommand($"SELECT schemaname || '.\"' || tablename || '\"' FROM pg_tables WHERE schemaname IN ('{_schema}', '{_schema}_engine')"))
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        var text = "";
        foreach (var table in tables)
        {
            await using var rows = source.CreateCommand($"SELECT string_agg(t::text, '\n') FROM {table} t");
            text += await rows.ExecuteScalarAsync() as string;
        }

        return text;
    }

    public override async ValueTask DisposeAsync()
    {
        await using var source = NpgsqlDataSource.Create(await server.ConnectionStringAsync());
        await using var drop = source.CreateCommand($"DROP SCHEMA IF EXISTS {_schema} CASCADE; DROP SCHEMA IF EXISTS {_schema}_engine CASCADE");
        await drop.ExecuteNonQueryAsync();
    }
}
