using System.Collections.Concurrent;

namespace Docent.Server;

/// <summary>
/// The collections that are being brought in step with a folder right now. Whoever does it stores documents first and has
/// them loaded a little later, and counts them. The server's own catching up keeps away from them meanwhile.
/// </summary>
internal sealed class FoldersInStep
{
    /// <summary>A client may read a large file between two calls, or never call again.</summary>
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, long> _until = new(StringComparer.Ordinal);

    /// <summary>Another step of a client, which may be followed by more.</summary>
    public void Step(string uid) => _until[uid] = Environment.TickCount64 + (long)Silence.TotalMilliseconds;

    /// <summary>The server does it itself, and says when it ends.</summary>
    public void Begin(string uid) => _until[uid] = long.MaxValue;

    public void End(string uid) => _until.TryRemove(uid, out _);

    public bool Has(string uid)
    {
        if (!_until.TryGetValue(uid, out var until)) return false;
        if (until > Environment.TickCount64) return true;
        _until.TryRemove(new(uid, until));
        return false;
    }
}
