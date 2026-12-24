using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Docent.Core;

/// <summary>Checks and normalizes what callers send. Nothing is dropped or repaired silently.</summary>
internal static partial class Rules
{
    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static void Namespace(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || key.Length > DocentLimits.MaxNameLength || HasForbidden(key))
            throw DocentException.Invalid("invalid_namespace", $"A namespace key must be 1 to {DocentLimits.MaxNameLength} characters with no control characters.", "namespace");
    }

    public static void CollectionName(string name)
    {
        if (name is null || name.Length > DocentLimits.MaxNameLength || !NamePattern().IsMatch(name))
            throw DocentException.Invalid("invalid_collection_name", $"The collection name {Quote(name)} is not usable. Use 1 to {DocentLimits.MaxNameLength} letters, digits, '.', '_' or '-', starting with a letter or digit.", "collection");
    }

    public static void RecordId(string id, int? index = null)
    {
        var bad = string.IsNullOrEmpty(id) || id.Length > DocentLimits.MaxIdLength || HasForbidden(id)
            || char.IsWhiteSpace(id[0]) || char.IsWhiteSpace(id[^1]) || id.Split('/', '\\').Any(part => part is "." or "..");
        if (bad)
            throw DocentException.Invalid("invalid_record_id", $"{At(index)}The record ID {Quote(id)} is not usable. Use 1 to {DocentLimits.MaxIdLength} characters, without control characters, without spaces at either end and without '.' or '..' as a path segment.", "id", index);
    }

    /// <summary>The name of a document, or of a folder that could not be looked into: such a one is listed as «name/».</summary>
    public static void ListedName(string name) => DocumentName(name is [.. var folder, '/'] ? folder : name);

    public static void DocumentName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > DocentLimits.MaxDocumentNameLength || name[^1] == '/' || HasForbidden(name) || name.Split('/').Any(part => part is "." or ".."))
            throw DocentException.Invalid("invalid_document_name", $"The document name {Quote(name)} is not usable. Use 1 to {DocentLimits.MaxDocumentNameLength} characters, without control characters, without '/' at the end and without '.' or '..' as a path segment.", "name");
    }

    /// <summary>
    /// A file's path as a document name that breaks no rule, so that one oddly named file never stops its folder. What a
    /// name cannot have shows as «\uFFFD».
    /// </summary>
    public static string UsableDocumentName(string path)
    {
        var text = new System.Text.StringBuilder(path.Length);
        foreach (var rune in path.EnumerateRunes()) text.Append(rune.Value < char.MaxValue && char.IsControl((char)rune.Value) ? "\uFFFD" : rune.ToString());
        var name = text.ToString();
        if (string.IsNullOrWhiteSpace(name)) return "\uFFFD";
        if (name.Length <= DocentLimits.MaxDocumentNameLength) return name;
        var mark = "…" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(name)))[..16] + "…";
        var kept = DocentLimits.MaxDocumentNameLength - mark.Length;
        var (head, tail) = (kept / 2, name.Length - (kept - kept / 2));
        if (char.IsLowSurrogate(name[head])) head--;
        if (char.IsLowSurrogate(name[tail])) tail++;
        return name[..head] + mark + name[tail..];
    }

    public static void Search(SearchRequest request, InstanceLimits limits)
    {
        if (string.IsNullOrWhiteSpace(request.Query)) throw DocentException.Invalid("empty_query", "The query is empty.", "query");
        if (request.Query.Length > limits.MaxQueryLength)
            throw DocentException.Invalid("query_too_long", $"The query is {request.Query.Length} characters long; this instance accepts {limits.MaxQueryLength}.", "query");
        if (request.Top < 1 || request.Top > limits.MaxResults)
            throw DocentException.Invalid("invalid_top", $"'Top' is {request.Top}; it must be 1 to {limits.MaxResults}.", "top");
        if (request.Among is null) return;
        if (request.Among.Count == 0 || request.Among.Any(string.IsNullOrEmpty))
            throw DocentException.Invalid("empty_among", "'Among' names nothing to search in. Leave it out to search everything.", "among");
        if (request.Among.Count > DocentLimits.MaxAmong)
            throw DocentException.Invalid("too_many_among", $"'Among' names {request.Among.Count}; the limit is {DocentLimits.MaxAmong}. Give them an attribute and search by that.", "among");
    }

    public static void Dictionary(IReadOnlyCollection<AttributeDefinition> attributes)
    {
        if (attributes.Count > DocentLimits.MaxAttributes)
            throw DocentException.Invalid("too_many_attributes", $"A collection declares at most {DocentLimits.MaxAttributes} attributes; this one declares {attributes.Count}.", "attributes");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var attribute in attributes)
        {
            if (attribute.Name is null || attribute.Name.Length > DocentLimits.MaxNameLength || !NamePattern().IsMatch(attribute.Name))
                throw DocentException.Invalid("invalid_attribute_name", $"The attribute name {Quote(attribute.Name)} is not usable. Use letters, digits, '.', '_' or '-', starting with a letter or digit.", attribute.Name);
            if (!Enum.IsDefined(attribute.Type))
                throw DocentException.Invalid("invalid_attribute_type", $"The attribute '{attribute.Name}' has no known type.", attribute.Name);
            if (!seen.Add(attribute.Name))
                throw DocentException.Invalid("duplicate_attribute", $"The attribute '{attribute.Name}' is declared twice.", attribute.Name);
        }
    }

    /// <summary>Checks a batch of records and gives them the form the store keeps. The first one that breaks a rule is named.</summary>
    public static RecordDraft[] Records(CollectionRow collection, IReadOnlyList<DocentRecord> records, InstanceLimits limits)
    {
        if (records.Count > limits.MaxBatchSize)
            throw DocentException.Invalid("batch_too_large", $"The batch holds {records.Count} records; this instance accepts {limits.MaxBatchSize} at a time.", "records");
        var drafts = new RecordDraft[records.Count];
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < records.Count; i++)
        {
            int? position = records.Count == 1 ? null : i;
            var record = records[i] ?? throw DocentException.Invalid("invalid_record", $"Record #{i + 1} of the batch (index {i}) is null.", "records", i);
            RecordId(record.Id, position);
            if (!positions.TryAdd(record.Id, i))
                throw DocentException.Invalid("duplicate_id", $"Records #{positions[record.Id] + 1} and #{i + 1} of the batch have the same ID '{record.Id}', so it is unclear which one is meant.", "id", i);
            Text(record.Text, limits.MaxTextLength, position);
            if (record.SearchText is { } search) SearchText(search, limits.MaxTextLength, position);
            var attributes = ToJson(Attributes(collection, record.Attributes, position));
            var anchor = record.Anchor?.Json;
            drafts[i] = new RecordDraft(record.Id, record.Text, record.SearchText, attributes, anchor, Hash(record.Text, attributes, anchor, record.SearchText));
        }

        return drafts;
    }

    /// <summary>Checks and normalizes a document's attributes; a refusal names the document.</summary>
    public static string DocumentAttributes(CollectionRow collection, string name, IEnumerable<KeyValuePair<string, object>> attributes)
    {
        try
        {
            return ToJson(Attributes(collection, attributes, null));
        }
        catch (DocentException e)
        {
            throw DocentException.Invalid(e.Rule, $"Document '{name}': {e.Message}", e.Subject);
        }
    }

    /// <summary>Refuses a deletion that was not confirmed.</summary>
    public static void Confirmation(string name, string? confirm)
    {
        CollectionName(name);
        if (confirm != name)
            throw DocentException.Invalid("confirmation_required", $"Deleting the collection '{name}' removes all its records and documents. Pass its name again as 'confirm' to go ahead.", name);
    }

    public static DocentException MissingCollection(string name) => DocentException.Missing("collection_not_found", $"The collection '{name}' does not exist here, or was deleted.", name);

    public static void Text(string? text, int limit, int? index)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw DocentException.Invalid("empty_text", $"{At(index)}The record has no text.", "text", index);
        if (text.Length > limit)
            throw DocentException.Invalid("text_too_long", $"{At(index)}The text is {text.Length} characters long; this instance accepts {limit}. Split it into several records.", "text", index);
        if (text.Contains('\0') || HasLoneSurrogate(text))
            throw DocentException.Invalid("invalid_text", $"{At(index)}The text contains a NUL character or a broken surrogate pair, so it could not be returned as sent.", "text", index);
    }

    private static void SearchText(string text, int limit, int? index)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw DocentException.Invalid("empty_search_text", $"{At(index)}The search text is blank. Leave it out when there is none.", "search_text", index);
        if (text.Length > limit)
            throw DocentException.Invalid("search_text_too_long", $"{At(index)}The search text is {text.Length} characters long; this instance accepts {limit}.", "search_text", index);
        if (text.Contains('\0') || HasLoneSurrogate(text))
            throw DocentException.Invalid("invalid_search_text", $"{At(index)}The search text contains a NUL character or a broken surrogate pair, so it could not be returned as sent.", "search_text", index);
    }

    /// <summary>Normalizes attribute values against a collection's dictionary, ordered by name.</summary>
    public static SortedDictionary<string, string[]> Attributes(CollectionRow collection, IEnumerable<KeyValuePair<string, object>>? values, int? index) =>
        Normalize(collection, values, index, severalForOne: false);

    /// <summary>
    /// Normalizes the conditions of a search. Several values for an attribute that holds one are alternatives; for a multi
    /// attribute all of them are wanted, unless they are asked for as alternatives.
    /// </summary>
    public static SearchConditions Conditions(CollectionRow collection, SearchRequest request)
    {
        var wanted = Normalize(collection, request.Where, null, severalForOne: true);
        var alternatives = Normalize(collection, request.WhereAny, null, severalForOne: true);
        var conditions = new SearchConditions(
        [
            .. wanted.Select(c => new SearchCondition(c.Key, c.Value, AnyOf: !collection.Attributes.First(a => a.Name == c.Key).Multi)),
            .. alternatives.Select(c => new SearchCondition(c.Key, c.Value, AnyOf: true)),
        ]);
        var ways = conditions.All.Where(c => c.AnyOf).Aggregate(1L, (n, c) => Math.Min(n * c.Values.Count, int.MaxValue));
        if (ways > DocentLimits.MaxConditionCombinations)
            throw DocentException.Invalid("too_many_alternatives", $"The conditions allow {ways} combinations of values; the limit is {DocentLimits.MaxConditionCombinations}. Name fewer values, or search several times.", conditions.All.Where(c => c.AnyOf).MaxBy(c => c.Values.Count)!.Name);
        return conditions;
    }

    /// <summary>Normalizes the values a search names, where an attribute that holds one value may be given several.</summary>
    public static SortedDictionary<string, string[]> Wanted(CollectionRow collection, IEnumerable<KeyValuePair<string, object>>? values) => Normalize(collection, values, null, severalForOne: true);

    private static SortedDictionary<string, string[]> Normalize(CollectionRow collection, IEnumerable<KeyValuePair<string, object>>? values, int? index, bool severalForOne)
    {
        var result = new SortedDictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var (name, value) in values ?? [])
        {
            var definition = collection.Attributes.FirstOrDefault(a => a.Name == name)
                ?? throw DocentException.Invalid("unknown_attribute",
                    $"{At(index)}Collection '{collection.Name}' does not declare the attribute '{name}'.\nDeclared: {(collection.Attributes.Count == 0 ? "none" : string.Join(" · ", collection.Attributes))}", name, index);
            var items = Items(value).ToArray();
            if (items.Length == 0)
                throw DocentException.Invalid("empty_attribute", $"{At(index)}The attribute '{name}' has no value. Leave it out instead.", name, index);
            if (!severalForOne && !definition.Multi && (items.Length > 1 || IsSequence(value)))
                throw DocentException.Invalid("attribute_not_multi", $"{At(index)}The attribute '{name}' holds one value, but a list was given. Declare it as multi to hold several.", name, index);
            result[name] = [.. items.Select(item => Normalize(definition, item, index)).Distinct(StringComparer.Ordinal)];
        }

        return result;
    }

    public static string ToJson(SortedDictionary<string, string[]> attributes) => JsonSerializer.Serialize(attributes, Plain);

    public static Dictionary<string, string[]> FromJson(string json) => JsonSerializer.Deserialize<Dictionary<string, string[]>>(json) ?? [];

    /// <summary>Whether a record meets every condition, judged on the stored values.</summary>
    public static bool Meets(IReadOnlyDictionary<string, string[]> stored, SearchConditions conditions) =>
        conditions.All.All(c => stored.TryGetValue(c.Name, out var values)
            && (c.AnyOf ? c.Values.Any(wanted => values.Contains(wanted, StringComparer.Ordinal)) : c.Values.All(wanted => values.Contains(wanted, StringComparer.Ordinal))));

    /// <summary>Turns stored values back into typed ones.</summary>
    public static IReadOnlyDictionary<string, object> Typed(CollectionRow collection, IReadOnlyDictionary<string, string[]> stored)
    {
        var result = new SortedDictionary<string, object>(StringComparer.Ordinal);
        foreach (var definition in collection.Attributes)
        {
            if (!stored.TryGetValue(definition.Name, out var values)) continue;
            result[definition.Name] = definition.Type switch
            {
                AttributeType.Number => Shape(definition, values, v => decimal.Parse(v, CultureInfo.InvariantCulture)),
                AttributeType.Date => Shape(definition, values, v => DateTimeOffset.Parse(v, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)),
                AttributeType.Bool => Shape(definition, values, v => v == "true"),
                _ => Shape(definition, values, v => v),
            };
        }

        return result;
    }

    /// <summary>
    /// The fingerprint of a record's content. Each part carries its length, so parts cannot run into each other. A record
    /// without a search text has the fingerprint that versions gave it which knew of none.
    /// </summary>
    public static string Hash(string text, string attributes, string? anchor, string? searchText = null)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in searchText is null ? [text, attributes, anchor ?? ""] : new[] { text, attributes, anchor ?? "", searchText })
        {
            var bytes = Encoding.UTF8.GetBytes(part);
            sha.AppendData(BitConverter.GetBytes((long)bytes.Length));
            sha.AppendData(bytes);
        }

        return Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    private static object Shape<T>(AttributeDefinition definition, string[] values, Func<string, T> read)
        where T : notnull => definition.Multi ? values.Select(read).ToArray() : read(values[0]);

    private static bool IsSequence(object? value) =>
        value is System.Collections.IEnumerable and not string || value is JsonElement { ValueKind: JsonValueKind.Array };

    private static IEnumerable<object?> Items(object? value) => value switch
    {
        JsonElement { ValueKind: JsonValueKind.Array } array => array.EnumerateArray().Select(e => (object?)e),
        string text => [text],
        System.Collections.IEnumerable many => many.Cast<object?>(),
        _ => [value],
    };

    private static string Normalize(AttributeDefinition definition, object? value, int? index)
    {
        if (value is JsonElement element)
        {
            value = element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number when element.TryGetDecimal(out var number) => number,
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            };
        }

        switch (definition.Type)
        {
            case AttributeType.String when value is string text:
                if (text.Length is 0 or > DocentLimits.MaxAttributeValueLength || text.Contains('\0') || HasLoneSurrogate(text))
                    throw DocentException.Invalid("invalid_attribute_value", $"{At(index)}A value of '{definition.Name}' is empty, longer than {DocentLimits.MaxAttributeValueLength} characters, or not storable as sent.", definition.Name, index);
                return text;
            case AttributeType.Number when value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal:
                try
                {
                    return Convert.ToDecimal(value, CultureInfo.InvariantCulture).ToString("0.############################", CultureInfo.InvariantCulture);
                }
                catch (OverflowException)
                {
                    throw DocentException.Invalid("invalid_attribute_value", $"{At(index)}A value of '{definition.Name}' is outside the range of numbers docent keeps exactly.", definition.Name, index);
                }

            case AttributeType.Bool when value is bool flag:
                return flag ? "true" : "false";
            case AttributeType.Date when value is DateTimeOffset instant:
                return Utc(instant);
            case AttributeType.Date when value is DateTime { Kind: DateTimeKind.Utc } utc:
                return Utc(new DateTimeOffset(utc));
            case AttributeType.Date when value is DateTime or DateOnly:
                throw WithoutOffset(definition, index);
            case AttributeType.Date when value is string written:
                if (!DateTimeOffset.TryParse(written, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                    throw Mismatch(definition, index);
                if (!OffsetPattern().IsMatch(written)) throw WithoutOffset(definition, index);
                return Utc(parsed);
            default:
                throw Mismatch(definition, index);
        }
    }

    private static string Utc(DateTimeOffset instant) => instant.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    private static DocentException WithoutOffset(AttributeDefinition definition, int? index) => DocentException.Invalid(
        "date_without_offset", $"{At(index)}The date given for '{definition.Name}' has no UTC offset, so it does not name an instant. Write it with an offset, for example 2026-04-12T09:00:00+09:00 or 2026-04-12T00:00:00Z.", definition.Name, index);

    private static DocentException Mismatch(AttributeDefinition definition, int? index) => DocentException.Invalid(
        "attribute_type_mismatch", $"{At(index)}A value given for '{definition.Name}' is not a {definition.Type.ToString().ToLowerInvariant()}.", definition.Name, index);

    private static string At(int? index) => index is null ? "" : $"Record #{index + 1} of the batch (index {index}): ";

    private static string Quote(string? value) => value is null ? "(null)" : $"'{(value.Length > 80 ? value[..80] + "…" : value).ReplaceLineEndings("\\n")}'";

    private static bool HasForbidden(string value) => value.Any(char.IsControl) || HasLoneSurrogate(value);

    public static bool HasLoneSurrogate(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1])) i++;
            else if (char.IsSurrogate(value[i])) return true;
        }

        return false;
    }

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{M}\p{N}._-]*\z")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"([zZ]|[+-]\d{2}:?\d{2})\s*\z")]
    private static partial Regex OffsetPattern();
}
