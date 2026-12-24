using System.Globalization;
using System.Text.Json;

namespace Docent;

/// <summary>
/// Where in the source a record came from. An anchor is a JSON object with a <c>kind</c>; docent checks it and
/// gives it back exactly as it was sent — key order and number spelling included.
/// </summary>
/// <remarks>
/// Two kinds are known: <c>time</c> (<c>start</c> and <c>end</c>, in seconds) and <c>page</c> (<c>page</c>, from 1).
/// Further properties are kept untouched.
/// </remarks>
public sealed class Anchor : IEquatable<Anchor>
{
    /// <summary>The longest anchor accepted, in characters.</summary>
    public const int MaxLength = 4096;

    private readonly string _display;

    private Anchor(string json, string kind, string display) => (Json, Kind, _display) = (json, kind, display);

    /// <summary>The anchor exactly as it was sent.</summary>
    public string Json { get; }

    /// <summary>The anchor's kind: <c>time</c> or <c>page</c>.</summary>
    public string Kind { get; }

    /// <summary>An anchor for a span of time, in seconds.</summary>
    public static Anchor Time(double start, double end) =>
        Parse(string.Create(CultureInfo.InvariantCulture, $"{{\"kind\":\"time\",\"start\":{start},\"end\":{end}}}"));

    /// <summary>An anchor for a page, counted from 1.</summary>
    public static Anchor Page(int page) =>
        Parse(string.Create(CultureInfo.InvariantCulture, $"{{\"kind\":\"page\",\"page\":{page}}}"));

    /// <summary>Reads an anchor from its JSON text, keeping the text as it is.</summary>
    public static Anchor Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        if (json.Length > MaxLength) throw Bad($"it is {json.Length} characters long; the limit is {MaxLength}");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            throw Bad("it is not valid JSON");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Bad("it is not a JSON object");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
                if (!seen.Add(property.Name)) throw Bad($"it has the property '{property.Name}' twice");
            var kind = root.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String ? k.GetString() : null;
            switch (kind)
            {
                case "time":
                    var start = Number(root, "start");
                    var end = Number(root, "end");
                    if (start < 0) throw Bad("'start' is negative");
                    if (end < start) throw Bad("'end' is before 'start'");
                    return new Anchor(json, kind, $"time {Clock(start)}–{Clock(end)}");
                case "page":
                    var page = Number(root, "page");
                    if (page < 1 || page != Math.Floor(page)) throw Bad("'page' is not a whole number from 1");
                    return new Anchor(json, kind, string.Create(CultureInfo.InvariantCulture, $"page {page}"));
                default:
                    throw Bad("its 'kind' is not one of: time, page");
            }
        }
    }

    /// <summary>A short form for people, for example <c>time 00:12:03–00:41:01</c> or <c>page 7</c>.</summary>
    public override string ToString() => _display;

    /// <inheritdoc />
    public bool Equals(Anchor? other) => other is not null && Json == other.Json;

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as Anchor);

    /// <inheritdoc />
    public override int GetHashCode() => Json.GetHashCode(StringComparison.Ordinal);

    private static double Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) && number < 1e12
            ? number
            : throw Bad($"'{name}' is missing or is not a number in range");

    private static string Clock(double seconds)
    {
        var whole = (long)Math.Floor(seconds);
        var fraction = seconds - whole;
        var text = string.Create(CultureInfo.InvariantCulture, $"{whole / 3600:00}:{whole / 60 % 60:00}:{whole % 60:00}");
        return fraction < 0.0005 ? text : text + fraction.ToString(".###", CultureInfo.InvariantCulture);
    }

    private static DocentException Bad(string why) => DocentException.Invalid(
        "invalid_anchor",
        $"The anchor is not usable: {why}. Expected {{\"kind\":\"time\",\"start\":<seconds>,\"end\":<seconds>}} or {{\"kind\":\"page\",\"page\":<number>}}.",
        "anchor");
}
