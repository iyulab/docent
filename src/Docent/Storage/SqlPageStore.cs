using Docent.Core;

namespace Docent.Storage;

/// <summary>What was read from the pictures of pages, beside the documents.</summary>
internal sealed class SqlPageStore(SqlDialect dialect) : SqlStore(dialect), IPageStore
{
    private readonly string _table = dialect.Prefix + "page_readings";

    public Task<IReadOnlyDictionary<int, PageAnswer>> ReadAsync(string uid, string hash, string reader, CancellationToken ct) => Guard<IReadOnlyDictionary<int, PageAnswer>>(async () =>
    {
        var answers = new Dictionary<int, PageAnswer>();
        await using var connection = await Dialect.OpenAsync(ct).ConfigureAwait(false);
        await foreach (var row in QueryAsync(connection, $"SELECT page, text, unclear, problem FROM {_table} WHERE collection_uid = @uid AND hash = @hash AND reader = @reader",
                           [("uid", uid), ("hash", hash), ("reader", reader)], ct).ConfigureAwait(false))
            answers[row.GetInt32(0)] = new PageAnswer(row.GetString(1), row.GetInt32(2), row.IsDBNull(3) ? null : row.GetString(3));
        return answers;
    });

    public Task SaveAsync(string uid, string hash, string reader, int page, PageAnswer answer, CancellationToken ct) => Once($"""
        INSERT INTO {_table} (collection_uid, hash, page, reader, text, unclear, problem, saved_at) VALUES (@uid, @hash, @page, @reader, @text, @unclear, @problem, @now)
        ON CONFLICT (collection_uid, hash, page, reader) DO UPDATE SET text = excluded.text, unclear = excluded.unclear, problem = excluded.problem, saved_at = excluded.saved_at
        """,
        [("uid", uid), ("hash", hash), ("page", page), ("reader", reader), ("text", answer.Text!.Replace('\0', '\uFFFD')), ("unclear", answer.Unclear), ("problem", answer.Problem), ("now", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())], ct);
}
