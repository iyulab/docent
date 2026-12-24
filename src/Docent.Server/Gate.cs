using Docent.Core;
using Docent.Remote;

namespace Docent.Server;

/// <summary>Who is asking. A key belongs to one namespace, and nothing in a request can choose another.</summary>
internal sealed class Gate(string operatorKey, KeyStore keys)
{
    public const string MissingKey = "missing_key", InvalidKey = "invalid_key";
    private const string Bearer = "Bearer ";

    /// <summary>Lets a key of a namespace in.</summary>
    public async Task<KeyRow> EnterAsync(HttpContext context, KeyAccess needed)
    {
        var key = KeyOf(context);
        if (KeyStore.AreSame(key, operatorKey))
            throw DocentException.Forbidden("operator_key", "The operator key manages keys and namespaces and cannot see what they hold. Issue a key for the namespace with POST /v1/keys.", RemoteConnection.KeyItem);
        var row = await keys.FindAsync(key, context.RequestAborted).ConfigureAwait(false) ?? throw Unknown();
        ServerLog.By(context, row.Namespace);
        return needed == KeyAccess.Read || row.Access == KeyAccess.Write ? row
            : throw DocentException.Forbidden("read_only_key", "This key can read. Storing and deleting take a write key.", RemoteConnection.KeyItem);
    }

    /// <summary>Lets the operator in.</summary>
    public async Task EnterOperatorAsync(HttpContext context)
    {
        var key = KeyOf(context);
        if (KeyStore.AreSame(key, operatorKey)) return;
        if (await keys.FindAsync(key, context.RequestAborted).ConfigureAwait(false) is null) throw Unknown();
        throw DocentException.Forbidden("operator_only", "This takes the operator key.", RemoteConnection.KeyItem);
    }

    private static string KeyOf(HttpContext context) => context.Request.Headers.Authorization is [{ } header] && header.StartsWith(Bearer, StringComparison.OrdinalIgnoreCase) && header.Length > Bearer.Length
        ? header[Bearer.Length..].Trim()
        : throw DocentException.Forbidden(MissingKey, "This server opens with a key. Send it as 'Authorization: Bearer <key>'.", RemoteConnection.KeyItem);

    private static DocentException Unknown() => DocentException.Forbidden(InvalidKey, "The server does not know this key: it is mistyped, or was revoked.", RemoteConnection.KeyItem);
}
