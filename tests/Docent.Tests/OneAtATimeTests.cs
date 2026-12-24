using Docent.Server;
using Xunit;

namespace Docent.Tests;

public sealed class OneAtATimeTests
{
    private readonly OneAtATime<(string, string)> _names = new();

    [Fact]
    public async Task Other_keys_do_not_wait_however_many_there_are()
    {
        using var held = await _names.EnterAsync(("one", "a.txt"), default);

        for (var i = 0; i < 1000; i++) Assert.True(_names.EnterAsync(("two", $"{i}.txt"), default).IsCompletedSuccessfully);
    }

    [Fact]
    public async Task The_same_key_waits_its_turn_and_is_forgotten_after_the_last()
    {
        var first = await _names.EnterAsync(("one", "a.txt"), default);
        var second = _names.EnterAsync(("one", "a.txt"), default);
        using var impatient = new CancellationTokenSource();
        var third = _names.EnterAsync(("one", "a.txt"), impatient.Token);
        await impatient.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => third);
        Assert.False(second.IsCompleted);

        first.Dispose();
        first.Dispose();
        (await second).Dispose();

        Assert.Equal(0, _names.Count);
    }
}
