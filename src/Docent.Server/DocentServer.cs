using System.Reflection;
using Docent.Core;
using Docent.Embeddings;
using Docent.Remote;
using Docent.Storage;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;

namespace Docent.Server;

/// <summary>A running server: one instance, its keys, and the endpoints in front of them.</summary>
internal sealed class DocentServer : IAsyncDisposable
{
    /// <summary>The longest first line of a request. Names are up to 2,000 characters, and escaping makes nine out of one.</summary>
    private const int MaxRequestLine = 64 << 10;

    /// <summary>The largest JSON body. A batch of records at the standard limits fits.</summary>
    private const long MaxJson = 128L << 20;

    private readonly WebApplication _app;
    private readonly LocalInstance _instance;
    private readonly SqlDialect _dialect;
    private readonly Intake _intake;

    private DocentServer(WebApplication app, LocalInstance instance, Intake intake, SqlDialect dialect) => (_app, _instance, _intake, _dialect) = (app, instance, intake, dialect);

    public static string Version { get; } = typeof(DocentServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public string Address => _app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();

    public static async Task<DocentServer> StartAsync(ServerSettings settings, string? address = null, CancellationToken ct = default)
    {
        var connection = ConnectionInfo.Parse(settings.Connection);
        var turns = new Turns(settings.MaxModelCalls);
        var instance = new LocalInstance(await InstanceOpener.OpenAsync(connection,
            async (recorded, location) => new SharedEmbedder(await EmbedderFactory.CreateAsync(connection, recorded, location, ct).ConfigureAwait(false), turns), ct).ConfigureAwait(false));
        var dialect = InstanceOpener.DialectFor(connection);
        Intake? intake = null;
        try
        {
            var keys = new KeyStore(dialect);
            await keys.PrepareAsync(ct).ConfigureAwait(false);
            var uploads = new UploadStore(dialect);
            await uploads.PrepareAsync(ct).ConfigureAwait(false);
            intake = new Intake(instance, uploads, settings.Workers);

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            if (address is not null) builder.WebHost.UseUrls(address);
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                kestrel.Limits.MaxRequestLineSize = MaxRequestLine;
                kestrel.Limits.MaxRequestBufferSize = MaxRequestLine * 16;
                kestrel.Limits.MaxRequestBodySize = Math.Max(MaxJson, settings.MaxUpload + (1 << 20));
            });
            var app = builder.Build();
            app.Use(Failures.AnswerAsync);
            var gate = new Gate(settings.OperatorKey, keys);
            app.MapGet("/health", () => Results.Text("ok"));
            new NamespaceApi(instance, gate, intake, uploads, settings.MaxUpload).Map(app);
            new FolderApi(instance, gate, settings.MaxUpload).Map(app);
            new OperatorApi(instance, gate, keys, intake, uploads).Map(app);
            app.MapFallback(_ => throw DocentException.Missing("no_such_address", "docent has nothing at this address and method."));
            await intake.StartAsync(ct).ConfigureAwait(false);
            await app.StartAsync(ct).ConfigureAwait(false);
            return new DocentServer(app, instance, intake, dialect);
        }
        catch
        {
            if (intake is not null) await intake.DisposeAsync().ConfigureAwait(false);
            await instance.DisposeAsync().ConfigureAwait(false);
            await dialect.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task WaitAsync() => _app.WaitForShutdownAsync();

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync().ConfigureAwait(false);
        await _intake.DisposeAsync().ConfigureAwait(false);
        await _instance.DisposeAsync().ConfigureAwait(false);
        await _dialect.DisposeAsync().ConfigureAwait(false);
    }
}
