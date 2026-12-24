using Docent.Remote;
using Microsoft.AspNetCore.Http.Features;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;

namespace Docent.Server;

/// <summary>The tools for agents over the Model Context Protocol. A key opens it as it opens the rest; whatever the key may do, the tools only read.</summary>
internal static class AgentEndpoint
{
    private const string Address = "/mcp";
    private const string KeyItem = "docent.key";

    /// <summary>The largest call. A question and an id are short.</summary>
    private const long MaxCall = 1 << 20;

    public static void Add(IServiceCollection services, LocalInstance instance, UploadStore uploads)
    {
        var tools = new AgentTools(instance, uploads);
        services.AddHttpContextAccessor();
        services.AddMcpServer(options =>
        {
            options.ServerInfo = new Implementation { Name = "docent", Title = "docent", Version = DocentServer.Version };
            options.ServerInstructions = AgentTools.Instructions;
        })
        .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
        .WithListToolsHandler((_, _) => ValueTask.FromResult(new ListToolsResult { Tools = [.. AgentTools.All], TimeToLive = TimeSpan.FromHours(1), CacheScope = CacheScope.Public }))
        .WithCallToolHandler(async (request, ct) =>
        {
            var context = request.Services!.GetRequiredService<IHttpContextAccessor>().HttpContext!;
            var tool = request.Params!.Name;
            var answer = await tools.CallAsync(((KeyRow)context.Items[KeyItem]!).Namespace, tool, request.Params.Arguments, ct).ConfigureAwait(false);
            ServerLog.Note(context, $"{(AgentTools.All.Any(t => t.Name == tool) ? tool : "(unknown tool)")} {answer.Status} · {answer.Passages.Count} passages");
            return answer.ToResult();
        });
    }

    public static void Map(WebApplication app, Gate gate)
    {
        app.UseWhen(context => context.Request.Path.StartsWithSegments(Address), branch => branch.Use(async (HttpContext context, RequestDelegate next) =>
        {
            context.Items[KeyItem] = await gate.EnterAsync(context, KeyAccess.Read).ConfigureAwait(false);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = MaxCall;
            await next(context).ConfigureAwait(false);
        }));
        app.MapMcp(Address);
    }
}
