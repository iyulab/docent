using System.Net.Http.Headers;

namespace Docent;

/// <summary>Speaks to a server that the connection string names, and to no other: what docent sends holds the documents' text or their pages.</summary>
internal static class ModelServer
{
    /// <summary>Why a request that was sent on to another address ends there.</summary>
    public const string SentOn = "sends requests on to another address, and docent follows none; give the address where the model answers";

    /// <param name="key">The server's key; null for a server without one.</param>
    /// <param name="timeout">The longest wait for an answer; null for the usual one.</param>
    public static HttpClient Connect(string? key, TimeSpan? timeout = null)
    {
        var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        if (timeout is { } longest) http.Timeout = longest;
        if (key is not null) http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return http;
    }

    public static bool IsSentOn(int status) => status is >= 300 and < 400;
}
