using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Docent.Core;

namespace Docent.Pages;

/// <summary>
/// A model behind the chat address of the OpenAI protocol that takes pictures. The pages go to this address and nowhere else.
/// </summary>
internal sealed partial class HttpPageReader : IPageReader
{
    /// <summary>
    /// A large model writes a full page for a minute or more, and a server that takes fewer pages at once than it is sent
    /// lets the others wait, which counts as well.
    /// </summary>
    public static readonly TimeSpan StandardTimeout = TimeSpan.FromMinutes(5);

    private const string NoText = "NO TEXT";

    /// <summary>Raise the number in <see cref="Version"/> when this changes what a model answers.</summary>
    private const string Prompt = $"""
        Copy all text in this picture of a page exactly as it is written, in the order a person reads it, one line of text per line.
        Write each row of a table on one line, its cells separated by " | ".
        Do not translate, correct, describe or add anything. When there is no text in the picture, answer only: {NoText}
        """;

    /// <summary>In tokens. A page of small print has about half as many.</summary>
    private const int LongestAnswer = 8192;

    /// <summary>After so many calls in a row without an answer the server is left alone for a while, so that a long document does not wait for each of its pages.</summary>
    private const int MostSilent = 3;

    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(30), Pause = TimeSpan.FromSeconds(1);

    private readonly HttpClient _http;
    private readonly string _address;
    private readonly double _seconds;
    private int _silent;
    private long _restUntil;

    public HttpPageReader(string endpoint, string? key, string model, TimeSpan timeout)
    {
        (_address, Model, _seconds) = (endpoint.TrimEnd('/'), model, timeout.TotalSeconds);
        _http = ModelServer.Connect(key, timeout);
    }

    public string Model { get; }

    public string Version => $"openai {Model}/1";

    public int Parallel => 4;

    /// <summary>
    /// Refuses an address or a key that is wrong for certain. A server that does not answer now may do so later, and most
    /// of what an instance does goes without it.
    /// </summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            using var soon = CancellationTokenSource.CreateLinkedTokenSource(ct);
            soon.CancelAfter(TimeSpan.FromSeconds(5));
            using var answer = await _http.GetAsync(_address + "/models", HttpCompletionOption.ResponseHeadersRead, soon.Token).ConfigureAwait(false);
            if (answer.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                throw ConnectionItems.Bad("page_reading_key_refused", "Page Reading Key", $"was refused by the server that 'Page Reading Endpoint' names (HTTP {(int)answer.StatusCode})");
            if (ModelServer.IsSentOn((int)answer.StatusCode))
                throw ConnectionItems.Bad("page_reading_endpoint_wrong", "Page Reading Endpoint", $"names a server that {ModelServer.SentOn}");
            if (answer.StatusCode is HttpStatusCode.NotFound)
                throw ConnectionItems.Bad("page_reading_endpoint_wrong", "Page Reading Endpoint", "names a server that does not speak the OpenAI protocol at this address: it has no 'models' there. The address usually ends with /v1");
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // See above.
        }
    }

    public async Task<PageAnswer> ReadAsync(byte[] png, CancellationToken ct)
    {
        for (var again = false; ; again = true)
        {
            if (Interlocked.Read(ref _restUntil) > Environment.TickCount64) return PageAnswer.Failed("the server that 'Page Reading Endpoint' names did not answer several times in a row, so it was not asked");
            var (answer, isPassing) = await AskAsync(png, ct).ConfigureAwait(false);
            if (!isPassing || again) return answer;
            await Task.Delay(Pause, ct).ConfigureAwait(false);
        }
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>One try, and whether its failure may be over in a moment.</summary>
    private async Task<(PageAnswer Answer, bool IsPassing)> AskAsync(byte[] png, CancellationToken ct)
    {
        try
        {
            object[] content = [new { type = "text", text = Prompt }, new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(png) } }];
            using var answer = await _http.PostAsJsonAsync(_address + "/chat/completions", new { model = Model, temperature = 0, max_tokens = LongestAnswer, messages = new[] { new { role = "user", content } } }, ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _silent, 0);
            if (!answer.IsSuccessStatusCode)
                return (PageAnswer.Failed(ModelServer.IsSentOn((int)answer.StatusCode) ? $"the server that 'Page Reading Endpoint' names {ModelServer.SentOn}" : $"the model's server answered HTTP {(int)answer.StatusCode}"), answer.StatusCode == HttpStatusCode.TooManyRequests || (int)answer.StatusCode >= 500);
            await using var body = await answer.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct).ConfigureAwait(false);
            return (Read(json.RootElement), false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            CountSilent();
            return (PageAnswer.Failed(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"the model did not answer in {_seconds:0.#} s")), false);
        }
        catch (Exception e) when (e is HttpRequestException or IOException)
        {
            CountSilent();
            return (PageAnswer.Failed("the server that 'Page Reading Endpoint' names did not answer"), true);
        }
        catch (JsonException)
        {
            return (PageAnswer.Failed("the answer of the model's server is not JSON"), false);
        }
    }

    private void CountSilent()
    {
        if (Interlocked.Increment(ref _silent) < MostSilent) return;
        Interlocked.Exchange(ref _silent, 0);
        Interlocked.Exchange(ref _restUntil, Environment.TickCount64 + (long)Rest.TotalMilliseconds);
    }

    private static PageAnswer Read(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0
            || choices[0].ValueKind != JsonValueKind.Object || !choices[0].TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
            || !message.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.String)
            return PageAnswer.Failed("the answer of the model's server holds no text");

        // Some models wrap whatever they copy into a block of code.
        var text = Fence().Replace(content.GetString()!.ReplaceLineEndings("\n").Trim(), "$1").Trim();
        if (IsLoop(text)) return PageAnswer.Failed("the model repeated itself instead of reading on");
        if (choices[0].TryGetProperty("finish_reason", out var end) && end.ValueKind == JsonValueKind.String && end.GetString() == "length")
            return PageAnswer.Failed("the model's answer was cut off before its end");
        if (text.Trim('.', ' ', '"').Equals(NoText, StringComparison.OrdinalIgnoreCase)) return new PageAnswer("");
        return text.Length == 0 ? PageAnswer.Failed("the model gave an empty answer") : new PageAnswer(text);
    }

    /// <summary>Whether a stretch comes again and again without anything between, as models do that lose their place. Lines of dots and the like are not meant.</summary>
    internal static bool IsLoop(string text)
    {
        const int Longest = 200, Least = 300, Times = 10;
        for (var unit = 1; unit <= Longest; unit++)
        {
            var same = 0;
            for (var at = unit; at < text.Length; at++)
            {
                same = text[at] == text[at - unit] ? same + 1 : 0;
                if (same + unit >= Math.Max(Least, unit * Times) && HasLetter(text.AsSpan(at - unit + 1, unit))) return true;
            }
        }

        return false;

        static bool HasLetter(ReadOnlySpan<char> unit)
        {
            foreach (var c in unit)
                if (char.IsLetter(c)) return true;
            return false;
        }
    }

    [GeneratedRegex(@"\A```[a-zA-Z]*\n(.*)\n```\z", RegexOptions.Singleline)]
    private static partial Regex Fence();
}
