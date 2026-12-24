using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Docent.Core;

namespace Docent.Remote;

/// <summary>Sends requests to a docent server and turns what goes wrong into docent's own refusals.</summary>
internal sealed class Http : IDisposable
{
    private readonly RemoteConnection _connection;
    private readonly HttpClient _client;

    public Http(RemoteConnection connection)
    {
        _connection = connection;

        // How long an answer may take is the caller's to say, with a cancellation token: reading a large file takes its time.
        _client = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5), AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", connection.Key);
    }

    public Uri Address => _connection.Address;

    public async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, string? generation, CancellationToken ct)
        where T : class =>
        await SendOrNullAsync<T>(method, path, Json(body), generation, ct).ConfigureAwait(false) ?? throw NotDocent();

    /// <summary>Sends a request; null when the answer is that there is nothing.</summary>
    public async Task<T?> SendOrNullAsync<T>(HttpMethod method, string path, HttpContent? content, string? generation, CancellationToken ct)
        where T : class
    {
        // Names may hold anything, so what was escaped must reach the server as it is.
        using var request = new HttpRequestMessage(method, new Uri(_connection.Address.AbsoluteUri + path, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true })) { Content = content };
        if (generation is not null) request.Headers.Add(Wire.CollectionHeader, generation);
        HttpStatusCode status;
        byte[] answer;
        try
        {
            using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            status = response.StatusCode;
            answer = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw DocentException.NotAvailable("server_unavailable", $"The docent server at {Address} did not answer.", e, RemoteConnection.Endpoint);
        }

        if (status == HttpStatusCode.NoContent) return null;
        if ((int)status is >= 200 and < 300) return Read<T>(answer);
        throw Read<ErrorBody>(answer) is { Kind: not null, Rule: not (null or Wire.NoSuchAddress), Message: not null } error ? error.ToException() : NotDocent();
    }

    public static HttpContent? Json(object? body)
    {
        if (body is null) return null;
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, Wire.Json));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return content;
    }

    /// <summary>A file and, when there are any, its attributes.</summary>
    public static HttpContent File(byte[] content, object? attributes)
    {
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        if (attributes is null) return file;
        return new MultipartFormDataContent { { Json(attributes)!, "attributes" }, { file, "file", "file" } };
    }

    public void Dispose() => _client.Dispose();

    private T Read<T>(byte[] answer)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(answer, Wire.Json) ?? throw NotDocent();
        }
        catch (JsonException)
        {
            throw NotDocent();
        }
    }

    public DocentException NotDocent() => ConnectionItems.Bad("invalid_connection_item", RemoteConnection.Endpoint, $"names {Address}, but what answers there is not a docent server of a version this client knows");
}
