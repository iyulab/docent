using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Docent.Quickstart;

/// <summary>A docent server in a container: the image of this repository, started with a connection string and a key.</summary>
internal sealed class ServerContainer : IAsyncDisposable
{
    public const string Image = "docent-quickstart", OperatorKey = "operator-key-of-the-quickstart", Tools = "alpine:3.22";

    // On Linux the container shares the network of the machine. Elsewhere Docker runs in a machine of its own, which knows this one by a name.
    private static readonly bool SharesNetwork = OperatingSystem.IsLinux();
    private static readonly Lazy<Task> Built = new(() => Docker.BuildAsync(Image, "Dockerfile"));

    /// <summary>Builds the image, unless that was done.</summary>
    public static Task BuiltAsync() => Built.Value;

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) };
    private readonly string _name;

    /// <summary>The name of the container, and of the volume with its data.</summary>
    public string Name => _name;

    private ServerContainer(string name, int port) => (_name, Address) = (name, $"http://127.0.0.1:{port}");

    /// <summary>What is not needed by most: a folder to follow, and other settings.</summary>
    internal sealed record More
    {
        public string? Folders { get; init; }

        public IReadOnlyList<string> Settings { get; init; } = [];

        /// <summary>The volume of another server, to open its data.</summary>
        public string? Volume { get; init; }

        /// <summary>A volume with models, instead of the folder the connection string names.</summary>
        public string? Models { get; init; }

        /// <summary>A network without a way out. The server is then reached through a second container, which only passes on what comes in.</summary>
        public string? Network { get; init; }
    }

    public string Address { get; }

    public static async Task<ServerContainer> StartAsync(string connection, More? more = null)
    {
        var server = await CreateAsync(connection, more);
        try
        {
            await server.ReadyAsync();
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    /// <summary>Starts a server that is expected to give up, and returns what it says.</summary>
    public static async Task<string> RefusalAsync(string connection, More? more = null)
    {
        await using var server = await CreateAsync(connection, more);
        for (var i = 0; i < 300 && await server.IsRunningAsync(); i++) await Task.Delay(200);
        return await server.IsRunningAsync() ? "(it runs)" : await server.LogAsync();
    }

    private static async Task<ServerContainer> CreateAsync(string connection, More? more)
    {
        await Built.Value;
        for (var tries = 1; ; tries++)
        {
            try
            {
                return await CreateOnceAsync(connection, more);
            }
            catch (InvalidOperationException e) when (tries < 5 && e.Message.Contains("already in use", StringComparison.Ordinal))
            {
                // Somebody took the port after it was found free.
            }
        }
    }

    /// <summary>A port nobody on this machine has. Docker in a virtual machine only knows the ports of its own containers, and gives out one that another machine's container has.</summary>
    public static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }

    private static async Task<ServerContainer> CreateOnceAsync(string connection, More? more)
    {
        var port = FreePort();
        var name = $"docent-quickstart-{Guid.NewGuid().ToString("N")[..8]}";
        var arguments = new List<string> { "run", "--detach", "--platform", Docker.Platform, "--name", name, "--read-only", "--tmpfs", "/tmp" };
        arguments.AddRange(more?.Network is { } network ? ["--network", network, "--no-healthcheck"] : SharesNetwork
            ? ["--network", "host", "--env", $"ASPNETCORE_HTTP_PORTS={port}", "--env", $"ASPNETCORE_URLS=http://127.0.0.1:{port}"]
            : ["--publish", $"127.0.0.1:{port}:8080", "--add-host", "host.docker.internal:host-gateway"]);
        arguments.AddRange(["--volume", $"{more?.Volume ?? name}:/data"]);
        if (more?.Folders is { } folders) arguments.AddRange(["--volume", $"{folders}:/folders:ro", "--env", "DOCENT_FOLDERS=/folders"]);
        var inside = Inside(connection, out var needed);
        if (more?.Models is { } models) arguments.AddRange(["--volume", $"{models}:/models:ro"]);
        else foreach (var model in needed) arguments.AddRange(["--volume", $"{Path.GetFullPath(model)}:/models/{Path.GetFileName(model)}:ro"]);
        foreach (var setting in new[] { $"DOCENT_OPERATOR_KEY={OperatorKey}", $"DOCENT_CONNECTION={inside}" }.Concat(more?.Settings ?? [])) arguments.AddRange(["--env", setting]);
        try
        {
            await Docker.RunAsync([.. arguments, Image]);
            if (more?.Network is { } shut)
            {
                await Docker.RunAsync("run", "--detach", "--name", $"{name}-door", "--publish", $"127.0.0.1:{port}:8080", Tools, "nc", "-lk", "-p", "8080", "-e", "nc", name, "8080");
                await Docker.RunAsync("network", "connect", shut, $"{name}-door");
            }

            return new ServerContainer(name, port);
        }
        catch (InvalidOperationException)
        {
            // Also when only the door failed: a server left behind keeps its volumes in use.
            await Docker.TryAsync("rm", "--force", name, $"{name}-door");
            await Docker.TryAsync("volume", "rm", name);
            throw;
        }
    }

    /// <summary>Waits until the server is ready.</summary>
    public async Task ReadyAsync()
    {
        for (var i = 0; i < 600; i++)
        {
            try
            {
                using var answer = await _http.GetAsync(Address + "/health");
                if (answer.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException)
            {
                // Not listening yet.
            }

            if (i % 10 == 9 && !await IsRunningAsync()) break;
            await Task.Delay(100);
        }

        throw new InvalidOperationException($"The server did not get ready:\n{await LogAsync()}");
    }

    /// <summary>Ends the server the hard way, as a power cut would.</summary>
    public Task KillAsync() => Docker.RunAsync("kill", _name);

    public async Task StartAgainAsync()
    {
        await Docker.RunAsync("start", _name);
        await ReadyAsync();
    }

    public Task<string> LogAsync() => Docker.RunAsync("logs", _name);

    /// <summary>A connection string for one namespace of this server.</summary>
    public async Task<string> ConnectAsync(string ns = "default", string access = "write") => $"Endpoint={Address}; Key={await IssueAsync(ns, access)}";

    public async Task<string> IssueAsync(string ns, string access) =>
        (await SendAsync(OperatorKey, HttpMethod.Post, "/v1/keys", $$"""{"namespace":"{{ns}}","access":"{{access}}"}""")).Json.GetProperty("key").GetString()!;

    /// <summary>Sends one request, and gives the answer as it came.</summary>
    public async Task<Answer> SendAsync(string? key, HttpMethod method, string path, string? json = null, byte[]? file = null)
    {
        using var request = new HttpRequestMessage(method, Address + path);
        if (key is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (file is not null) request.Content = new ByteArrayContent(file);
        using var answer = await _http.SendAsync(request);
        return new Answer((int)answer.StatusCode, await answer.Content.ReadAsStringAsync());
    }

    /// <summary>Waits until no file is on its way any more.</summary>
    public async Task<JsonElement> SettledAsync()
    {
        while (true)
        {
            var status = (await SendAsync(OperatorKey, HttpMethod.Get, "/v1/status")).Json;
            var queue = status.GetProperty("queue");
            if (queue.GetProperty("waiting").GetInt64() + queue.GetProperty("working").GetInt64() == 0 && status.GetProperty("lagging_documents").GetInt64() == 0) return status;
            await Task.Delay(100);
        }
    }

    /// <summary>Removes the container and what it kept.</summary>
    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await Docker.TryAsync("rm", "--force", _name, $"{_name}-door");
        await Docker.TryAsync("volume", "rm", _name);
    }

    /// <summary>The bytes of everything the server has written into its data folder.</summary>
    public async Task<byte[][]> DataAsync()
    {
        var folder = Directory.CreateTempSubdirectory("docent-quickstart-").FullName;
        try
        {
            await Docker.RunAsync("cp", $"{_name}:/data", folder);
            return [.. Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Select(File.ReadAllBytes)];
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    /// <summary>How many connections the container has tried to open, and how many datagrams it has sent: the kernel counts them.</summary>
    public async Task<(long Connections, long Datagrams)> OutgoingAsync()
    {
        var counters = (await Docker.RunAsync("run", "--rm", "--network", $"container:{_name}", Tools, "cat", "/proc/net/snmp")).Split('\n').Select(l => l.Split(' ')).ToArray();
        return (Of("Tcp:", "ActiveOpens"), Of("Udp:", "OutDatagrams"));

        long Of(string protocol, string name)
        {
            var lines = counters.Where(l => l[0] == protocol).ToArray();
            return long.Parse(lines[1][Array.IndexOf(lines[0], name)], System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private async Task<bool> IsRunningAsync() => await Docker.RunAsync("inspect", "--format", "{{.State.Running}}", _name) == "true";

    /// <summary>The connection string as it reads in the container: its own data folder, the models where they are mounted, and this machine by its name.</summary>
    private static string Inside(string connection, out List<string> models)
    {
        var builder = new DbConnectionStringBuilder { ConnectionString = connection };
        models = [];
        if (builder.ContainsKey("Data Source")) builder["Data Source"] = "/data";
        foreach (var (kind, item) in new[] { ("Embedding", "Model"), ("Page Reading", "Page Reading Model"), ("Rerank", "Rerank Model") })
        {
            if (!builder.TryGetValue(kind, out var where) || (string)where != "local" || !builder.TryGetValue(item, out var folder)) continue;
            models.Add((string)folder);
            builder[item] = $"/models/{Path.GetFileName((string)folder)}";
        }

        if (SharesNetwork) return builder.ConnectionString;
        foreach (var item in new[] { "Host", "Embedding Endpoint", "Rerank Endpoint", "Page Reading Endpoint" })
            if (builder.TryGetValue(item, out var value)) builder[item] = ((string)value).Replace("127.0.0.1", "host.docker.internal", StringComparison.Ordinal).Replace("localhost", "host.docker.internal", StringComparison.Ordinal);
        return builder.ConnectionString;
    }
}

/// <summary>An answer of the server.</summary>
internal sealed record Answer(int Status, string Body)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement;

    public string? Rule => Json.TryGetProperty("rule", out var rule) ? rule.GetString() : null;
}
