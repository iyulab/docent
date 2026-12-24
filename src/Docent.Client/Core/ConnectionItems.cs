using System.Data.Common;
using System.Globalization;

namespace Docent.Core;

/// <summary>The items of a connection string, by the names they were written with. Messages name items, never their values.</summary>
internal static class ConnectionItems
{
    public static Dictionary<string, string> Parse(string connectionString)
    {
        var builder = new DbConnectionStringBuilder();
        try
        {
            builder.ConnectionString = connectionString;
        }
        catch (ArgumentException)
        {
            // The inner message can quote the string, and the string can hold a key.
            throw DocentException.Invalid("invalid_connection_string", "The connection string cannot be read. Write it as 'Item=value; Item=value', and put a value that contains ';' in quotes.");
        }

        var items = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string lowered in builder.Keys)
        {
            // The parser lowers names; messages show them as they were written.
            var at = connectionString.IndexOf(lowered, StringComparison.OrdinalIgnoreCase);
            items[at < 0 ? lowered : connectionString.Substring(at, lowered.Length)] = Convert.ToString(builder[lowered], CultureInfo.InvariantCulture) ?? "";
        }

        return items;
    }

    public static DocentException Bad(string rule, string item, string why) =>
        DocentException.Invalid(rule, $"The connection string item '{item}' {why}.", item);
}
