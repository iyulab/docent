using System.Security.Cryptography;
using System.Text;
using Docent.Core;
using FluxIndex.Providers.OpenAI.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Docent.Embeddings;

/// <summary>Vectors from a server that speaks the OpenAI embeddings protocol.</summary>
internal sealed class OpenAiCompatibleEmbedder : IEmbedder
{
    public const string Name = "openai-compatible";
    private readonly HttpClient _http;
    private readonly OpenAICompatibleEmbeddingService _service;
    private readonly string _queryPrefix, _passagePrefix;

    public OpenAiCompatibleEmbedder(string endpoint, string? key, string model, int dimensions, string? queryPrefix = null, string? passagePrefix = null)
    {
        // What stands in front of a passage decides its vector. What stands in front of a query is not stored anywhere, so it may change.
        Space = new EmbeddingSpace(Name, model, dimensions, passagePrefix is null ? "1" : $"1 with passage prefix {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(passagePrefix)))[..12]}");
        (_queryPrefix, _passagePrefix) = (queryPrefix ?? "", passagePrefix ?? "");
        _http = ModelServer.Connect(key);
        _http.BaseAddress = new Uri(endpoint.TrimEnd('/') + "/");
        _service = new OpenAICompatibleEmbeddingService(_http, model, dimensions, NullLogger<OpenAICompatibleEmbeddingService>.Instance);
    }

    public EmbeddingSpace Space { get; }

    public Task<float[][]> EmbedRecordsAsync(IReadOnlyList<string> texts, CancellationToken ct) =>
        Guard(async () => (await _service.GenerateEmbeddingsBatchAsync(_passagePrefix.Length == 0 ? texts : [.. texts.Select(t => _passagePrefix + t)], ct).ConfigureAwait(false)).ToArray(), texts.Count, ct);

    public async Task<float[]> EmbedQueryAsync(string query, CancellationToken ct) =>
        (await Guard(async () => new[] { await _service.GenerateQueryEmbeddingAsync(_queryPrefix + query, ct).ConfigureAwait(false) }, 1, ct).ConfigureAwait(false))[0];

    public ValueTask DisposeAsync()
    {
        _service.Dispose();
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<float[][]> Guard(Func<Task<float[][]>> call, int expected, CancellationToken ct)
    {
        float[][] vectors;
        try
        {
            vectors = await call().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            // The provider's message can quote the request, so only its kind is passed on.
            var code = (int?)(e as HttpRequestException ?? e.GetBaseException() as HttpRequestException)?.StatusCode;
            if (code is 400 or 413 or 422)
                throw DocentException.NotAvailable(IndexLoader.EmbeddingRefused, $"The embedding server refused the text (HTTP {code}) for the model '{Space.Model}'.", subject: "Embedding Endpoint");
            var status = code is { } sent && ModelServer.IsSentOn(sent) ? $"{ModelServer.SentOn}. It was asked" : code is not null ? $"answered HTTP {code}" : e is OperationCanceledException ? "did not answer in time" : "did not answer";
            throw DocentException.NotAvailable("embedding_unavailable", $"The embedding server {status} for the model '{Space.Model}'. docent does not switch to another model by itself.", subject: "Embedding Endpoint");
        }

        if (vectors.Length != expected || vectors.Any(v => v is null || v.Length != Space.Dimensions))
            throw DocentException.NotAvailable("embedding_wrong_shape", $"The embedding server returned vectors that do not match {Space.Dimensions} dimensions for the model '{Space.Model}'. Check 'Model' and 'Dimensions' in the connection string.", subject: "Dimensions");
        return vectors;
    }
}
