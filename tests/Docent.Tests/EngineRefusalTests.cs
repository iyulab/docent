using Docent.Engine;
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
}
