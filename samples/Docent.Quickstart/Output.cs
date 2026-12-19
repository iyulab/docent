using System.Globalization;

namespace Docent.Quickstart;

/// <summary>Prints what happened, and checks it against what should have happened.</summary>
internal static class Output
{
    private static int _checks;
    private static int _failures;

    public static void Title(string text) => Console.WriteLine($"\n=== {text}");

    public static void Say(string text) => Console.WriteLine($"\n{text}");

    public static void Show(object? value) => Console.WriteLine("  " + Convert.ToString(value, CultureInfo.InvariantCulture)!.Replace("\n", "\n  ", StringComparison.Ordinal));

    public static void Show(SearchResult result)
    {
        foreach (var hit in result.Hits) Show(hit);
        if (result.Hits.Count == 0) Show("(no results)");
        Show(result.Explanation);
    }

    public static void Show(DocumentSearchResult result)
    {
        foreach (var passage in result.Passages) Show(passage);
        if (result.Passages.Count == 0) Show("(no passages)");
        Show(result.Explanation);
    }

    public static void Check(string expectation, bool holds)
    {
        _checks++;
        if (!holds) _failures++;
        Console.WriteLine($"  {(holds ? "[ok]  " : "[FAIL]")} {expectation}");
    }

    /// <summary>Runs something that must be refused, and shows the refusal.</summary>
    public static async Task<DocentException?> Refused(string rule, Func<Task> action)
    {
        DocentException? refusal = null;
        try
        {
            await action();
        }
        catch (DocentException e)
        {
            refusal = e;
            Show(Headline(e));
        }

        Check($"refused with rule {rule}", refusal?.Rule == rule);
        return refusal;
    }

    /// <summary>The exception without its stack trace.</summary>
    public static string Headline(DocentException e)
    {
        var kind = e.ToString();
        return kind[..(kind.IndexOf('\n') + 1)] + e.Message;
    }

    public static int Summary()
    {
        if (_checks > 0) Console.WriteLine($"\n{_checks - _failures} of {_checks} checks hold.");
        return _failures == 0 ? 0 : 1;
    }
}
