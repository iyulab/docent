namespace Docent.Server;

/// <summary>Asks the server in the same container whether it is ready, and answers with an exit code.</summary>
internal static class HealthCheck
{
    public static async Task<int> RunAsync()
    {
        var port = (Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS") is { Length: > 0 } ports ? ports : "8080").Split(';')[0];
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            using var answer = await http.GetAsync($"http://127.0.0.1:{port}/health").ConfigureAwait(false);
            Console.WriteLine(await answer.Content.ReadAsStringAsync().ConfigureAwait(false));
            return answer.IsSuccessStatusCode ? 0 : 1;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            Console.WriteLine($"No answer on port {port}.");
            return 1;
        }
    }
}
