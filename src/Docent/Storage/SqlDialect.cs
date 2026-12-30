using System.Data.Common;

namespace Docent.Storage;

/// <summary>The few places where the two databases differ. Everything else is one set of statements.</summary>
internal abstract class SqlDialect : IAsyncDisposable
{
    public abstract string Kind { get; }

    public abstract string Location { get; }

    /// <summary>Put before every table name.</summary>
    public abstract string Prefix { get; }

    /// <summary>The database's own clock in seconds, so that processes on different machines agree on leases.</summary>
    public abstract string Now { get; }

    /// <summary>Makes other writers of the collection wait while a batch is written.</summary>
    public abstract string ShareLock { get; }

    /// <summary>Passes over rows another transaction is working on.</summary>
    public abstract string SkipLocked { get; }

    /// <summary>The type of a column that holds bytes.</summary>
    public abstract string Bytes { get; }

    /// <summary>Asks for one row when the table, named without the prefix, has the column.</summary>
    public abstract string HasColumn(string table, string column);

    /// <summary>A subquery over the strings of a JSON array parameter.</summary>
    public abstract string Strings(string parameter);

    /// <summary>Whether a column holds the string of a parameter. ASCII capitals in the column count as small letters; the parameter has none.</summary>
    public abstract string Holds(string column, string parameter);

    /// <summary>Whether an instance's tables are here. Must not create anything.</summary>
    public abstract Task<bool> ExistsAsync(CancellationToken ct);

    /// <summary>Prepares the place for the tables.</summary>
    public abstract Task PrepareAsync(CancellationToken ct);

    public abstract Task<DbConnection> OpenAsync(CancellationToken ct);

    public abstract Task<IAsyncDisposable> LockCreationAsync(CancellationToken ct);

    /// <summary>Gives back the space of a table's deleted rows, where <see cref="Forget"/> does not see to it. Does nothing while the table has rows.</summary>
    public virtual Task ReclaimAsync(string table, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Hears that text was deleted or replaced. What the store still keeps of it beside its tables goes soon after.</summary>
    public virtual void Forget()
    {
    }

    /// <summary>Whether the failure is the configuration's fault rather than an outage.</summary>
    public abstract bool IsRefusal(DbException e);

    public virtual ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
