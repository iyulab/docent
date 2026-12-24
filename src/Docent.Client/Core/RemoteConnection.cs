namespace Docent.Core;

/// <summary>What a connection string says about a docent server.</summary>
internal sealed record RemoteConnection(Uri Address, string Key)
{
    public const string Endpoint = "Endpoint", KeyItem = "Key";

    public static RemoteConnection From(IReadOnlyDictionary<string, string> items)
    {
        if (items.Keys.FirstOrDefault(k => !k.Equals(Endpoint, StringComparison.OrdinalIgnoreCase) && !k.Equals(KeyItem, StringComparison.OrdinalIgnoreCase)) is { } other)
            throw ConnectionItems.Bad("invalid_connection_item", other, $"does not go with '{Endpoint}': the server has its own store and model. Give '{Endpoint}' and '{KeyItem}' only");
        if (!Uri.TryCreate(items[Endpoint], UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
            throw ConnectionItems.Bad("invalid_connection_item", Endpoint, "must be an http or https address, for example http://docent:8080");
        return items.TryGetValue(KeyItem, out var key) && key.Length > 0
            ? new RemoteConnection(new Uri(address.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/"), key)
            : throw ConnectionItems.Bad("missing_connection_item", KeyItem, $"is missing. A docent server opens with a key: '{Endpoint}=…; {KeyItem}=…'");
    }
}

internal static class RemoteInstance
{
    public static Task<IDocentInstance> OpenAsync(RemoteConnection connection, CancellationToken ct) => throw new NotImplementedException();
}
