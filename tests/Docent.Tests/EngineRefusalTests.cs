using Docent.Engine;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Docent.Tests;

/// <summary>What a caller is told when the engine fails: whether trying again can help.</summary>
public sealed class EngineRefusalTests
{
    [Fact]
    public void Packages_that_do_not_fit_are_told_from_an_index_that_is_down()
    {
        var mismatch = FluxIndexSearch.Refusal(new TypeInitializationException("Mapping", new MissingMethodException("Void Mapping..ctor()")), "here");
        Assert.Equal(("packages_mismatch", false), (mismatch.Rule, mismatch.IsRetryable));
        Assert.Contains("Mapping..ctor()", mismatch.Message);

        var down = FluxIndexSearch.Refusal(new InvalidOperationException("wrapped", new IOException("gone")), "here");
        Assert.Equal(("index_unavailable", true), (down.Rule, down.IsRetryable));
    }

    /// <summary>13 is SQLITE_FULL; 4874 is SQLITE_IOERR_SHMSIZE, which is what opening an instance on a full disk meets.</summary>
    [Theory]
    [InlineData(13, 13, true)]
    [InlineData(10, 4874, true)]
    [InlineData(10, 266, false)]
    public void A_full_disk_is_named(int code, int extended, bool isFull)
    {
        var refusal = FluxIndexSearch.Refusal(new InvalidOperationException("wrapped", new SqliteException("no", code, extended)), "here");
        Assert.Equal(("index_unavailable", isFull), (refusal.Rule, refusal.Message.Contains("no room left on its disk", StringComparison.Ordinal)));
    }
}
