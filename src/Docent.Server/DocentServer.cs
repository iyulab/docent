using System.Reflection;
using Docent.Core;
using Docent.Embeddings;
using Docent.Remote;
using Docent.Storage;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging.Console;

namespace Docent.Server;

/// <summary>A running server: one instance, its keys, and the endpoints in front of them.</summary>
internal sealed class DocentServer : IAsyncDisposable
{
    /// <summary>The longest first line of a request. Names are up to 2,000 characters, and escaping makes nine out of one.</summary>
    private const int MaxRequestLine = 64 << 10;

    /// <summary>The largest JSON body. A batch of records at the standard limits fits.</summary>
    private const long MaxJson = 128L << 20;

    /// <summary>Every other address, also one that looks like a file's.</summary>
    internal const string Unknown = "{*path}";

    private const string LogCategory = "docent";

    private readonly WebApplication _app;
    private readonly LocalInstance _instance;
    private readonly SqlDialect _dialect;
    private readonly Intake _intake;
    private readonly FolderRuns _folders;

    private DocentServer(WebApplication app, LocalInstance instance, Intake intake, FolderRuns folders, SqlDialect dialect) =>
        (_app, _instance, _intake, _folders, _dialect) = (app, instance, intake, folders, dialect);

    public static string Version { get; } = typeof(DocentServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public string Address => _app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();

    public static async Task<DocentServer> StartAsync(ServerSettings settings, string? address = null, CancellationToken ct = default)
    {
        var connection = ConnectionInfo.Parse(settings.Connection);
        var turns = new Turns(settings.MaxModelCalls);
        SharedEmbedder? model = null;
        SharedReranker? reranker = null;
        SharedPageReader? pages = null;
        var instance = new LocalInstance(await InstanceOpener.OpenAsync(connection,
            async (recorded, location) => model = new SharedEmbedder(await EmbedderFactory.CreateAsync(connection, recorded, location, ct).ConfigureAwait(false), turns), ct,
            named => reranker = new SharedReranker(named, new Turns(settings.MaxModelCalls)),
            reader => pages = new SharedPageReader(reader)).ConfigureAwait(false));
        var dialect = InstanceOpener.DialectFor(connection);
        Intake? intake = null;
        FolderRuns? folders = null;
        try
        {
            var keys = new KeyStore(dialect);
            await keys.PrepareAsync(ct).ConfigureAwait(false);
            var uploads = new UploadStore(dialect);
            await uploads.PrepareAsync(ct).ConfigureAwait(false);

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();

            // Only our own lines: the framework's may quote addresses with their questions.
            builder.Logging.AddFilter((category, _) => category == LogCategory);
            if (settings.Log) builder.Logging.AddSimpleConsole(o => (o.SingleLine, o.TimestampFormat, o.ColorBehavior, o.UseUtcTimestamp) = (true, "yyyy-MM-ddTHH:mm:ssZ ", LoggerColorBehavior.Disabled, true));
            AgentEndpoint.Add(builder.Services, instance, uploads);
            if (address is not null) builder.WebHost.UseUrls(address);
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                kestrel.Limits.MaxRequestLineSize = MaxRequestLine;
                kestrel.Limits.MaxRequestBufferSize = MaxRequestLine * 16;
                kestrel.Limits.MaxRequestBodySize = Math.Max(MaxJson, settings.MaxUpload + (1 << 20));
            });
            var app = builder.Build();
            var log = new ServerLog(app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory));
            var inStep = new FoldersInStep();
            intake = new Intake(instance, uploads, inStep, settings.Workers, log);
            if (reranker is not null) reranker.Changed = log.RerankChanged;
            if (pages is not null) pages.Changed = log.PageReadingChanged;
            settings.Doubts(log.Doubt);
            var health = new Health(keys, model!, reranker, log);
            app.Use(log.WriteAsync);
            app.Use(Failures.AnswerAsync);
            var gate = new Gate(settings.OperatorKey, keys);
            health.Map(app);
            AgentEndpoint.Map(app, gate);
            new NamespaceApi(instance, gate, intake, uploads, settings.MaxUpload).Map(app);
            new FolderApi(instance, gate, inStep, settings.MaxUpload).Map(app);
            folders = new FolderRuns(instance, gate, inStep, settings.Folders, log);
            folders.Map(app);
            new OperatorApi(instance, gate, keys, intake, uploads, health).Map(app);
            ApiDocument.Map(app);
            app.MapFallback(Unknown, _ => throw DocentException.Missing(Wire.NoSuchAddress, "docent has nothing at this address and method."));
            await intake.StartAsync(ct).ConfigureAwait(false);
            await app.StartAsync(ct).ConfigureAwait(false);
            return new DocentServer(app, instance, intake, folders, dialect);
        }
        catch
        {
            if (folders is not null) await folders.DisposeAsync().ConfigureAwait(false);
            if (intake is not null) await intake.DisposeAsync().ConfigureAwait(false);
            await instance.DisposeAsync().ConfigureAwait(false);
            await dialect.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The addresses it answers, for the tests.</summary>
    internal IReadOnlyList<Endpoint> Endpoints => _app.Services.GetRequiredService<EndpointDataSource>().Endpoints;

    public Task WaitAsync() => _app.WaitForShutdownAsync();

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync().ConfigureAwait(false);
        await _folders.DisposeAsync().ConfigureAwait(false);
        await _intake.DisposeAsync().ConfigureAwait(false);
        await _instance.DisposeAsync().ConfigureAwait(false);
        await _dialect.DisposeAsync().ConfigureAwait(false);
    }
}
