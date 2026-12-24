namespace Docent.Server;

/// <summary>
/// Lets one caller at a time in for each key. Callers with different keys never wait for each other, whoever they belong to.
/// A key that nobody holds or waits for takes no room.
/// </summary>
internal sealed class OneAtATime<TKey> where TKey : notnull
{
    private readonly Dictionary<TKey, Gate> _gates = [];

    /// <summary>How many keys are held or waited for.</summary>
    public int Count
    {
        get
        {
            lock (_gates) return _gates.Count;
        }
    }

    /// <summary>Waits until nobody else holds the key; dispose the result to let the next one in.</summary>
    public async Task<IDisposable> EnterAsync(TKey key, CancellationToken ct)
    {
        Gate? gate;
        lock (_gates)
        {
            if (!_gates.TryGetValue(key, out gate)) _gates[key] = gate = new Gate();
            gate.Users++;
        }

        try
        {
            await gate.Turn.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Forget(key, gate);
            throw;
        }

        return new Leave(this, key, gate);
    }

    private void Forget(TKey key, Gate gate)
    {
        lock (_gates)
            if (--gate.Users == 0) _gates.Remove(key);
    }

    private sealed class Gate
    {
        public SemaphoreSlim Turn { get; } = new(1);

        public int Users { get; set; }
    }

    private sealed class Leave(OneAtATime<TKey> owner, TKey key, Gate gate) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 1) return;
            gate.Turn.Release();
            owner.Forget(key, gate);
        }
    }
}
