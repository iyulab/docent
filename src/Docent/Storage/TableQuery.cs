using System.Globalization;
using Docent.Core;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Docent.Storage;

/// <summary>
/// Answers SQL over the tables of one workbook. They are put into a database of their own, in memory and for this one query. It
/// can do nothing but read them: it opens no file, changes no setting, and is stopped when it takes too much time or memory.
/// </summary>
internal static class TableQuery
{
    public const int MostRows = 100, LongestSql = 20_000;

    public static readonly TimeSpan MostTime = TimeSpan.FromSeconds(10);

    private const int LongestCell = 2_000, LongestAnswer = 30_000, LongestValue = 1_000_000;
    private const long MostMemory = 512L << 20;

    // The numbers SQLite gives what is asked for.
    private const int Allow = 0, Deny = 1, Read = 20, Select = 21, Function = 31, Recursive = 33;
    private const int DoubleQuotedWordsInQueries = 1013, DoubleQuotedWordsInTables = 1014, LimitLength = 0, LimitAttached = 7;

    private static readonly SemaphoreSlim Turn = new(Math.Clamp(Environment.ProcessorCount / 2, 1, 4));
    private static readonly HashSet<string> Totals = new(StringComparer.OrdinalIgnoreCase) { "계", "합계", "총계", "소계", "누계", "총합계", "total", "subtotal", "grandtotal", "sum" };

    public static async Task<QueryAnswer> RunAsync(IReadOnlyList<DataTable> tables, string sql, TimeSpan most, CancellationToken ct)
    {
        if (sql.Length > LongestSql) throw new QueryException("too_large", $"The query has {sql.Length} characters; at most {LongestSql} are taken.");
        if (string.IsNullOrWhiteSpace(sql)) throw new QueryException("only_select", "There is no SELECT in the query.");
        await Turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Run(tables, sql, most, ct), ct).ConfigureAwait(false);
        }
        finally
        {
            Turn.Release();
        }
    }

    private static QueryAnswer Run(IReadOnlyList<DataTable> tables, string sql, TimeSpan most, CancellationToken ct)
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        var db = connection.Handle!;
        Fill(connection, tables, ct);

        // A column that is not there must be an error. By default SQLite takes its name in quotes for a text, and adds up zeros.
        foreach (var setting in new[] { DoubleQuotedWordsInQueries, DoubleQuotedWordsInTables })
            if (raw.sqlite3_db_config(db, setting, 0, out var isOn) != raw.SQLITE_OK || isOn != 0) throw new InvalidOperationException("The database cannot be told to refuse unknown columns.");
        connection.CreateAggregate("sum", new Sum(), (Sum s, object? v) => s.Add(v, "sum"), s => s.Count == 0 ? (object?)null : s.Total, isDeterministic: true);
        connection.CreateAggregate("total", new Sum(), (Sum s, object? v) => s.Add(v, "total"), s => (object?)s.Total, isDeterministic: true);
        connection.CreateAggregate("avg", new Sum(), (Sum s, object? v) => s.Add(v, "avg"), s => s.Count == 0 ? (object?)null : s.Total / s.Count, isDeterministic: true);
        raw.sqlite3_limit(db, LimitLength, LongestValue);
        raw.sqlite3_limit(db, LimitAttached, 0);

        var read = new HashSet<(string Table, string Column)>();
        var counts = false;
        raw.sqlite3_set_authorizer(db, (object _, int action, utf8z first, utf8z second, utf8z _, utf8z _) =>
        {
            switch (action)
            {
                case Read:
                    read.Add((first.utf8_to_string() ?? "", second.utf8_to_string() ?? ""));
                    return Allow;
                case Function:
                    var name = second.utf8_to_string()?.ToLowerInvariant();
                    counts |= name is "sum" or "total" or "avg" or "count" or "min" or "max";
                    return name is "load_extension" ? Deny : Allow;
                default:
                    return action is Select or Recursive ? Allow : Deny;
            }
        }, null);
        var (until, memory) = (Environment.TickCount64 + (long)most.TotalMilliseconds, raw.sqlite3_memory_used() + MostMemory);
        var stopped = "";
        raw.sqlite3_progress_handler(db, 1000, _ =>
        {
            stopped = ct.IsCancellationRequested ? "cancelled" : Environment.TickCount64 > until ? "time" : raw.sqlite3_memory_used() > memory ? "memory" : "";
            return stopped.Length > 0 ? 1 : 0;
        }, null);

        try
        {
            var answer = Answer(connection, sql);
            var asked = read.ToList();
            var isCounted = counts;
            var used = new List<UsedTable>();
            var simple = SimpleQuery.Parse(sql);
            foreach (var table in tables.Where(t => asked.Exists(r => Same(r.Table, t.Name))))
            {
                var columns = table.Columns.Where(c => asked.Exists(r => Same(r.Table, table.Name) && Same(r.Column, c.Name))).ToList();
                used.Add(new UsedTable(table, columns, simple is not null && Same(simple.Table, table.Name) ? RowsOf(connection, simple) : null));
            }

            return answer with { Used = used, TotalRows = isCounted ? [.. used.Where(u => u.Rows is not null).SelectMany(TotalsIn)] : [] };
        }
        catch (SqliteException e)
        {
            ct.ThrowIfCancellationRequested();
            throw stopped switch
            {
                "time" => new QueryException("too_slow", $"The query took longer than {most.TotalSeconds:0} seconds and was stopped. Ask for less at once."),
                "memory" => new QueryException("too_large", "The query needed too much memory and was stopped. Ask for less at once."),
                _ when e.SqliteErrorCode == raw.SQLITE_AUTH || e.Message.Contains("not authorized", StringComparison.Ordinal) => new QueryException("only_select", "Only a SELECT over the tables of this document is answered."),
                _ => new QueryException("invalid_sql", $"The database (SQLite) refused the query: {Reason(e.Message)}"),
            };
        }
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<int> TotalsIn(UsedTable used)
    {
        var rows = used.Rows!.ToHashSet();
        return used.Table.Rows.Where(r => rows.Contains(r.Row) && r.Cells.Any(c => c is not null && Totals.Contains(c.Text.Replace(" ", "", StringComparison.Ordinal)))).Select(r => r.Row);
    }

    /// <summary>What SQLite says, without the frame the library puts around it.</summary>
    private static string Reason(string message)
    {
        var from = message.IndexOf('\'');
        var to = message.LastIndexOf('\'');
        var reason = to > from ? message[(from + 1)..to] : message;
        return (reason.IndexOf(" - should this be", StringComparison.Ordinal) is > 0 and var hint ? reason[..hint] : reason) + ".";
    }

    private static void Fill(SqliteConnection connection, IReadOnlyList<DataTable> tables, CancellationToken ct)
    {
        using var transaction = connection.BeginTransaction();
        foreach (var table in tables)
        {
            var kinds = table.Columns.Select((_, i) => table.KindOf(i)).ToArray();
            using var create = connection.CreateCommand();
            create.CommandText = $"CREATE TABLE {Quote(table.Name)} ({Quote(DataTable.RowNumber)} INTEGER{string.Concat(table.Columns.Select((c, i) => $", {Quote(c.Name)} {(kinds[i] == TableColumnKind.Text ? "TEXT" : "NUMERIC")}"))})";
            create.ExecuteNonQuery();
            using var insert = connection.CreateCommand();
            insert.CommandText = $"INSERT INTO {Quote(table.Name)} VALUES ({string.Join(',', Enumerable.Range(0, kinds.Length + 1).Select(i => $"$p{i}"))})";
            var values = Enumerable.Range(0, kinds.Length + 1).Select(i => insert.Parameters.Add(new SqliteParameter { ParameterName = $"$p{i}" })).ToArray();
            insert.Prepare();
            foreach (var row in table.Rows)
            {
                ct.ThrowIfCancellationRequested();
                values[0].Value = row.Row;
                for (var i = 0; i < kinds.Length; i++)
                    values[i + 1].Value = row.Cells[i] is not { } cell ? DBNull.Value : kinds[i] == TableColumnKind.Text ? cell.Text : (object?)cell.Value ?? cell.Text;
                insert.ExecuteNonQuery();
            }
        }

        transaction.Commit();
        using var keep = connection.CreateCommand();
        keep.CommandText = "PRAGMA temp_store = MEMORY";
        keep.ExecuteNonQuery();

        static string Quote(string name) => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static QueryAnswer Answer(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        if (reader.FieldCount == 0) throw new QueryException("only_select", "There is no SELECT in the query.");
        var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
        var rows = new List<IReadOnlyList<string?>>();
        var (length, isMore) = (0, false);
        while (reader.Read())
        {
            if (rows.Count == MostRows || length > LongestAnswer)
            {
                isMore = true;
                break;
            }

            var row = Enumerable.Range(0, columns.Count).Select(i => Shown(reader.GetValue(i))).ToList();
            length += row.Sum(v => v?.Length ?? 0);
            rows.Add(row);
        }

        if (!isMore && reader.NextResult()) throw new QueryException("only_select", "Only one SELECT is answered at a time.");
        return new QueryAnswer(columns, rows, isMore, [], []);
    }

    private static string? Shown(object value) => value switch
    {
        DBNull => null,
        double number => Math.Abs(number) < 1e15 && Math.Floor(number) == number ? number.ToString("0", CultureInfo.InvariantCulture) : number.ToString("G15", CultureInfo.InvariantCulture),
        byte[] => "(bytes)",
        string text when text.Length > LongestCell => text[..LongestCell] + "…",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture),
    };

    /// <summary>The rows that meet the conditions of a query; null when that cannot be told, as when a condition names a column of the answer.</summary>
    private static List<int>? RowsOf(SqliteConnection connection, SimpleQuery query)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT {DataTable.RowNumber} FROM {query.From}{(query.Where.Length > 0 ? $" WHERE {query.Where}" : "")}\nORDER BY 1";
            using var reader = command.ExecuteReader();
            var rows = new List<int>();
            while (reader.Read()) rows.Add(reader.GetInt32(0));
            return rows;
        }
        catch (SqliteException)
        {
            return null;
        }
    }

    /// <summary>Adds numbers up, and refuses words: SQLite would take them for zero, or for the digits they begin with, and say nothing.</summary>
    private readonly record struct Sum(double Head, double Rest, long Count)
    {
        public double Total => Head + Rest;

        public Sum Add(object? value, string function)
        {
            if (value is null or DBNull) return this;
            if (value is string or byte[])
                throw new InvalidOperationException($"{function}() met words among the numbers of the column. Leave such rows out, for example with WHERE typeof(the_column) <> 'text'");
            var number = Convert.ToDouble(value, CultureInfo.InvariantCulture);
            var sum = Head + number;
            return new Sum(sum, Rest + (Math.Abs(Head) >= Math.Abs(number) ? Head - sum + number : number - sum + Head), Count + 1);
        }
    }
}

/// <summary>
/// The parts of a query over one table: <c>SELECT … FROM one table WHERE … GROUP BY …</c>. With them the rows it was answered from
/// can be asked for as well.
/// </summary>
/// <param name="Table">The table's name.</param>
/// <param name="From">The table as the query names it, with its other name when it has one.</param>
/// <param name="Where">The conditions; empty when there are none.</param>
internal sealed record SimpleQuery(string Table, string From, string Where)
{
    /// <summary>The parts; null for any other query.</summary>
    public static SimpleQuery? Parse(string sql)
    {
        var words = Outer(sql);
        if (words is null || words.Count == 0 || !words[0].Is("SELECT")) return null;
        var from = words.FindIndex(w => w.Is("FROM"));
        if (from < 0 || words.Exists(w => w.Is("UNION") || w.Is("INTERSECT") || w.Is("EXCEPT"))) return null;
        var end = Next(from + 1, "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "WINDOW", ";");
        var table = words[(from + 1)..end];

        // A name, or a name and its other name.
        if (table.Count is 0 or > 3 || table.Exists(w => w.Text is "," or "(" or ")" or ".") || (table.Count == 3 && !table[1].Is("AS")) || (table.Count == 2 && (table[1].Is("JOIN") || table[1].Is("AS")))) return null;
        var where = "";
        if (end < words.Count && words[end].Is("WHERE"))
        {
            var last = Next(end + 1, "GROUP", "HAVING", "ORDER", "LIMIT", "WINDOW", ";");
            if (last == end + 1) return null;
            where = sql[words[end + 1].Start..words[last - 1].End];
        }

        return new SimpleQuery(table[0].Name, sql[table[0].Start..table[^1].End], where);

        int Next(int at, params string[] any) => words.FindIndex(at, w => any.Any(w.Is)) is >= 0 and var found ? found : words.Count;
    }

    private readonly record struct Word(string Text, int Start, int End)
    {
        /// <summary>A name without its quotes.</summary>
        public string Name => Text[0] switch
        {
            '"' or '`' => Text[1..^1].Replace($"{Text[0]}{Text[0]}", $"{Text[0]}", StringComparison.Ordinal),
            '[' => Text[1..^1],
            _ => Text,
        };

        public bool Is(string keyword) => string.Equals(Text, keyword, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The words that stand in no brackets; of brackets only the signs themselves. Null when a quote or bracket does not end.</summary>
    private static List<Word>? Outer(string sql)
    {
        var words = new List<Word>();
        var depth = 0;
        for (var i = 0; i < sql.Length;)
        {
            var start = i;
            var c = sql[i];
            if (char.IsWhiteSpace(c))
            {
                i++;
                continue;
            }

            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                i = sql.IndexOf('\n', i) is >= 0 and var line ? line + 1 : sql.Length;
                continue;
            }

            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                i = sql.IndexOf("*/", i + 2, StringComparison.Ordinal) is >= 0 and var over ? over + 2 : sql.Length;
                continue;
            }

            if (c is '\'' or '"' or '`' or '[')
            {
                var close = c == '[' ? ']' : c;
                for (i++; ; i++)
                {
                    if (i >= sql.Length) return null;
                    if (sql[i] != close) continue;
                    if (c == '[' || i + 1 >= sql.Length || sql[i + 1] != close) break;
                    i++;
                }

                i++;
            }
            else if (char.IsLetterOrDigit(c) || c == '_' || c > 127)
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$' || sql[i] > 127)) i++;
            }
            else
            {
                i++;
                if (c == ')' && --depth < 0) return null;
            }

            if (depth == 0) words.Add(new Word(sql[start..i], start, i));
            if (c == '(') depth++;
        }

        return depth == 0 ? words : null;
    }
}
