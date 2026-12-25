namespace Docent.Quickstart;

/// <summary>
/// Where the scenarios find their instances. They ask for connection strings and use what they get, so the same code
/// runs with the instance inside the program and with a server.
/// </summary>
internal abstract class Place
{
    /// <summary>The instance most scenarios use.</summary>
    public abstract string Connection { get; }

    /// <summary>The same instance, with a model that reads pages.</summary>
    /// <param name="items">What the connection string says about that model.</param>
    public abstract Task<string> ReadingAsync(string items);

    /// <summary>A connection for one tenant. A key of a server opens one namespace only; an instance in the program has them all.</summary>
    public abstract Task<string> ForTenantAsync(string ns);

    /// <summary>Another instance, with another embedding.</summary>
    public abstract Task<string> BesideAsync(string suffix, string embedding);
}

/// <summary>Instances inside this program.</summary>
internal sealed class InProgram(Options options) : Place
{
    public override string Connection => options.Connection;

    public override Task<string> ReadingAsync(string items) => Task.FromResult($"{options.Connection};{items}");

    public override Task<string> ForTenantAsync(string ns) => Task.FromResult(options.Connection);

    public override Task<string> BesideAsync(string suffix, string embedding) => Task.FromResult(options.Beside(suffix, embedding));
}
