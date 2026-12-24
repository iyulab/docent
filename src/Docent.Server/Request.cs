using System.Reflection;
using System.Text;
using System.Text.Json;
using Docent.Remote;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;

namespace Docent.Server;

/// <summary>Reads what a request carries, and answers.</summary>
internal static class Request
{
    /// <summary>What a request says and the server does not know is refused: a filter with a typing error in it would let everything through.</summary>
    private static readonly JsonSerializerOptions Strict = new(Wire.Json) { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };

    /// <summary>
    /// The end of the path after a part of it, as it was sent. The framework leaves an escaped '/' in place and decodes
    /// everything else, so its own values cannot tell «a/b» from «a%2Fb»; names may hold both.
    /// </summary>
    public static string Tail(this HttpContext context, string after)
    {
        var target = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        var end = target.IndexOf('?', StringComparison.Ordinal);
        if (end >= 0) target = target[..end];

        // The collection's name comes first and holds no '/', so the first match after it is the one meant.
        var collection = target.IndexOf("/collections/", StringComparison.Ordinal) + "/collections/".Length;
        var at = target.IndexOf(after, collection, StringComparison.Ordinal);
        return at < 0 ? "" : Uri.UnescapeDataString(target[(at + after.Length)..]);
    }

    private const string DocumentedAt = $"{ApiDocument.Address} lists what it takes.";

    public static async Task<T> JsonAsync<T>(this HttpContext context)
        where T : class
    {
        using var buffer = new MemoryStream();
        await context.Request.Body.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);
        return Parse<T>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
    }

    /// <summary>A file: the body itself or, with attributes, a form with the parts «attributes» (JSON) and «file».</summary>
    public static async Task<(byte[] Content, IReadOnlyDictionary<string, object>? Attributes)> FileAsync(this HttpContext context, long most)
    {
        var ct = context.RequestAborted;
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            return (await BytesAsync(context.Request.Body, context.Request.ContentLength, most, ct).ConfigureAwait(false), null);

        byte[]? file = null;
        IReadOnlyDictionary<string, object>? attributes = null;
        try
        {
            var reader = new MultipartReader(HeaderUtilities.RemoveQuotes(type.Boundary).Value ?? "", context.Request.Body);
            while (await reader.ReadNextSectionAsync(ct).ConfigureAwait(false) is { } section)
            {
                var name = ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) ? HeaderUtilities.RemoveQuotes(disposition.Name).Value : null;
                var content = await BytesAsync(section.Body, null, most, ct).ConfigureAwait(false);
                if (name == "file") file = content;
                else if (name == "attributes") attributes = Parse<Dictionary<string, object>>(content);
                else throw DocentException.Invalid("invalid_form", "A file is sent as the body itself, or as a form with the parts 'file' and 'attributes'.", "body");
            }
        }
        catch (Exception e) when (e is InvalidDataException || (e is IOException && e is not BadHttpRequestException))
        {
            throw DocentException.Invalid("invalid_form", "The form in the body cannot be read.", "body");
        }

        return (file ?? throw DocentException.Invalid("invalid_form", "The form has no part 'file'.", "file"), attributes);
    }

    public static int? Whole(this HttpContext context, string name)
    {
        if (context.Request.Query[name] is not [{ Length: > 0 } text]) return null;
        return int.TryParse(text, out var number) ? number : throw DocentException.Invalid("invalid_parameter", $"The parameter '{name}' must be a whole number.", name);
    }

    public static Task AnswerAsync(this HttpContext context, object body, int status = StatusCodes.Status200OK)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(body, body.GetType(), Wire.Json, "application/json; charset=utf-8", CancellationToken.None);
    }

    private static T Parse<T>(ReadOnlySpan<byte> json)
        where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Strict) ?? throw DocentException.Invalid("invalid_json", "The body is empty.", "body");
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            // The message of the parser may quote the body.
            var at = e is JsonException { Path: { Length: > 1 } path } ? $" at {path}" : "";
            if (e.Message.Contains("could not be mapped", StringComparison.Ordinal)) throw DocentException.Invalid("unknown_field", $"The body has a field that this request does not take{at}. {DocumentedAt}", "body");
            var choices = e is JsonException { Path: ['$', '.', .. var field] } && typeof(T).GetProperty(field.Replace("_", "", StringComparison.Ordinal), BindingFlags.IgnoreCase | BindingFlags.Public | BindingFlags.Instance) is { } property
                && (Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType) is { IsEnum: true } type
                    ? $" It takes {string.Join(" or ", Enum.GetValues(type).Cast<object>().Select(v => JsonSerializer.Serialize(v, type, Wire.Json)))}." : "";
            throw DocentException.Invalid("invalid_json", $"The body is not the JSON this request takes{at}.{choices}", "body");
        }
    }

    private static async Task<byte[]> BytesAsync(Stream body, long? length, long most, CancellationToken ct)
    {
        if (length > most) throw Failures.TooLarge(most);
        using var buffer = new MemoryStream(length is > 0 and < 64 << 20 ? (int)length : 0);
        var part = new byte[128 << 10];
        while (await body.ReadAsync(part, ct).ConfigureAwait(false) is > 0 and var read)
        {
            // Not every sender says beforehand how much it sends.
            if (buffer.Length + read > most) throw Failures.TooLarge(most);
            buffer.Write(part, 0, read);
        }

        return buffer.Length == buffer.Capacity ? buffer.GetBuffer() : buffer.ToArray();
    }
}
