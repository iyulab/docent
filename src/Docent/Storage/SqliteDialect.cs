using System.Data.Common;
using FluxIndex.Storage.SQLite;
using Microsoft.Data.Sqlite;

namespace Docent.Storage;

/// <summary>An instance in a folder: the records in one file, the index in another.</summary>
internal sealed class SqliteDialect : SqlDialect
{
    private readonly string _folder;
    private readonly string _file;
    private readonly string _connectionString;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _closing = new();
    private Task _cutting = Task.CompletedTask;
    private bool _isCutting, _isToCut;

    public SqliteDialect(string folder)
    {
        Location = folder;
        _folder = Path.GetFullPath(folder);
        _file = Path.Combine(_folder, "records.db");
        IndexFile = Path.Combine(_folder, "index.db");
        _connectionString = ConnectionTo(_file);
    }

    private static string ConnectionTo(string file) => new SqliteConnectionStringBuilder { DataSource = file, DefaultTimeout = 30 }.ToString();

    public string IndexFile { get; }

    public override string Kind => "sqlite";

    public override string Location { get; }

    public override string Prefix => "";

    public override string Now => "unixepoch('subsec')";

    public override string ShareLock => "";

    public override string SkipLocked => "";

    public override string Bytes => "BLOB";

    public override string HasColumn(string table, string column) => $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = '{column}'";

    public override string Strings(string parameter) => $"(SELECT value FROM json_each({parameter}))";

    public override string Holds(string column, string parameter) => $"instr(lower({column}), {parameter}) > 0";

    public override async Task<bool> ExistsAsync(CancellationToken ct)
    {
        if (!File.Exists(_file)) return false;
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'instance'";
        return Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0;
    }

    public override async Task PrepareAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_folder);
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public override async Task<DbConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);

            // What is deleted is overwritten, not only marked as free.
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA secure_delete = ON";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>A little later and once for many, so that deleting one after the other costs no more.</summary>
    public override void Forget()
    {
        lock (_lock)
        {
            _isToCut = true;
            if (_isCutting || _closing.IsCancellationRequested) return;
            _isCutting = true;
            _cutting = Task.Run(CutSoonAsync, CancellationToken.None);
        }
    }

    private async Task CutSoonAsync()
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), _closing.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

            // Whoever closes the file last takes the log away.
            if (_closing.IsCancellationRequested) return;
            lock (_lock) _isToCut = false;
            var isCut = await CutAsync(_file).ConfigureAwait(false) & (!File.Exists(IndexFile) || await CutAsync(IndexFile).ConfigureAwait(false));

            lock (_lock)
            {
                _isToCut |= !isCut;
                if (_isToCut) continue;
                _isCutting = false;
                return;
            }
        }
    }

    /// <summary>
    /// Deleting has overwritten the text in the database; the log holds it until it is emptied. That does not happen while
    /// somebody reads or writes.
    /// </summary>
    private static async Task<bool> CutAsync(string file)
    {
        try
        {
            await using var connection = new SqliteConnection(ConnectionTo(file));
            await connection.OpenAsync().ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
            return Convert.ToInt64(await command.ExecuteScalarAsync().ConfigureAwait(false)) == 0;
        }
        catch (SqliteException)
        {
            // The disk is full, or the like. Later, then.
            return false;
        }
    }

    /// <summary>
    /// Earlier versions left the text of what was deleted in the files. They are written anew without it, once. That takes time
    /// and as much room again on the disk; where it cannot be done now, the next opening tries again. Call it before the index is open.
    /// </summary>
    public async Task EraseOnceAsync(CancellationToken ct)
    {
        try
        {
            await using var connection = await OpenAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT COUNT(*) FROM instance WHERE name = 'erased'";
            if (Convert.ToInt64(await command.ExecuteScalarAsync(ct).ConfigureAwait(false)) > 0) return;
            foreach (var file in new[] { _file, IndexFile }.Where(File.Exists))
                if (!await SQLiteMaintenance.PurgeDeletedContentAsync(ConnectionTo(file), ct).ConfigureAwait(false)) Forget();
            await MarkErasedAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException)
        {
            // The disk is full, or another program writes. The files are as they were.
        }
    }

    /// <summary>Notes that no earlier version has written here.</summary>
    public async Task MarkErasedAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO instance (name, value) VALUES ('erased', '1') ON CONFLICT (name) DO NOTHING";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public override async Task<IAsyncDisposable> LockCreationAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, "create.lock");
        for (var waited = 0; ; waited++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (waited < 600)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    // SQLITE_CANTOPEN, SQLITE_NOTADB, SQLITE_READONLY, SQLITE_PERM, SQLITE_CORRUPT
    public override bool IsRefusal(DbException e) => e is SqliteException { SqliteErrorCode: 14 or 26 or 8 or 3 or 11 };

    public override async ValueTask DisposeAsync()
    {
        lock (_lock) _closing.Cancel();
        await _cutting.ConfigureAwait(false);
        foreach (var file in new[] { _file, IndexFile })
        {
            await using var connection = new SqliteConnection(ConnectionTo(file));
            SqliteConnection.ClearPool(connection);
        }
    }
}
