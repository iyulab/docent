namespace Docent.Reranking;

/// <summary>Leaves a reranker alone for a while that did not answer in time, so that not every search waits for it.</summary>
internal sealed class Rest
{
    private static readonly TimeSpan Length = TimeSpan.FromSeconds(30);

    private long _until;

    /// <summary>Why it is not asked now; null when it may be.</summary>
    public string? Left => Interlocked.Read(ref _until) - Environment.TickCount64 is > 0 and var left ? $"it did not answer in time a moment ago and is asked again in {left / 1000 + 1} s" : null;

    public void Begin() => Interlocked.Exchange(ref _until, Environment.TickCount64 + (long)Length.TotalMilliseconds);
}
