using System.Text.Json;

namespace Docent.Readers;

/// <summary>Looks into what a reader reports, where much is left out when there is nothing to say.</summary>
internal static class Json
{
    private static readonly JsonDocumentOptions Deep = new() { MaxDepth = 512 };

    public static JsonDocument Parse(string json) => JsonDocument.Parse(json, Deep);

    /// <summary>The items of an array; none when it is not there.</summary>
    public static IEnumerable<JsonElement> Each(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array ? array.EnumerateArray() : [];

    public static JsonElement? Part(this JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var part) && part.ValueKind != JsonValueKind.Null ? part : null;

    public static string? Word(this JsonElement element, string name) => element.Part(name) is { ValueKind: JsonValueKind.String } word ? word.GetString() : null;

    public static double Number(this JsonElement element, string name) => element.Part(name) is { ValueKind: JsonValueKind.Number } number ? number.GetDouble() : 0;

    public static bool Is(this JsonElement element, string name) => element.Part(name) is { ValueKind: JsonValueKind.True };
}
