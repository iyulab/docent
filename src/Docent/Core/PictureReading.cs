namespace Docent.Core;

/// <summary>What came of a look at a page: its words, that it has none, or why nobody knows. The three are never mixed up.</summary>
/// <param name="Text">The words; empty when there are none on the page; null when it could not be read.</param>
/// <param name="Unclear">How many lines were seen and could not be made out.</param>
/// <param name="Problem">Why it could not be read.</param>
internal sealed record PageAnswer(string? Text, int Unclear = 0, string? Problem = null)
{
    public static PageAnswer Failed(string problem) => new(null, 0, problem);
}

/// <summary>Reads the words in a picture of a page. A failure is an answer, for the rest of the document is there without it.</summary>
internal interface IPageReader : IAsyncDisposable
{
    /// <summary>The model, as people call it.</summary>
    string Model { get; }

    /// <summary>The model and everything that decides what it reads.</summary>
    string Version { get; }

    /// <summary>How many pages it takes at once.</summary>
    int Parallel { get; }

    /// <param name="png">The page.</param>
    /// <param name="ct">Cancels the reading.</param>
    Task<PageAnswer> ReadAsync(byte[] png, CancellationToken ct);
}

/// <summary>Keeps what was read from pictures, by the content of the file, so that no page is read twice by the same model.</summary>
internal interface IPageStore
{
    Task<IReadOnlyDictionary<int, PageAnswer>> ReadAsync(string uid, string hash, string reader, CancellationToken ct);

    Task SaveAsync(string uid, string hash, string reader, int page, PageAnswer answer, CancellationToken ct);
}

/// <summary>
/// Adds to an extraction what a model reads from the pictures of its pages. The file's own words stay as they are, with
/// their places; what was read comes after them, and says so.
/// </summary>
internal sealed class PictureReading(IPageReader reader, IPageStore store, int limit) : IAsyncDisposable
{
    public const int StandardLimit = 200;

    /// <summary>How long a model in this process may take for a page.</summary>
    public static readonly TimeSpan StandardLocalTimeout = TimeSpan.FromMinutes(1);

    public PictureReaderFacts Facts { get; } = new(reader.Version, limit);

    /// <summary>Reads the pages that need it and gives the whole, with how many pages the model read now.</summary>
    /// <param name="uid">The collection.</param>
    /// <param name="hash">The hash of the file's content.</param>
    /// <param name="read">What the file's reader gave.</param>
    /// <param name="open">Opens the file to draw its pages; not called when there is nothing to draw.</param>
    /// <param name="ct">Cancels the reading. What was read until then is kept.</param>
    public async Task<(Extraction Extraction, int Read)> AddAsync(string uid, string hash, Extraction read, Func<IPagePictures> open, CancellationToken ct)
    {
        if (read.Needs is not { } needs || needs.Wanted() is not { Count: > 0 } wanted) return (read, 0);
        var given = wanted.Take(limit).ToArray();
        var answers = new Dictionary<int, PageAnswer>(await store.ReadAsync(uid, hash, reader.Version, ct).ConfigureAwait(false));
        var unasked = given.Where(page => !answers.ContainsKey(page)).ToArray();
        if (unasked.Length > 0)
        {
            using var pictures = open();
            using var drawing = new SemaphoreSlim(1);
            await Parallel.ForEachAsync(unasked, new ParallelOptions { MaxDegreeOfParallelism = reader.Parallel, CancellationToken = ct }, async (page, stop) =>
            {
                PagePicture picture;
                await drawing.WaitAsync(stop).ConfigureAwait(false);
                try
                {
                    picture = await pictures.DrawAsync(page, stop).ConfigureAwait(false);
                }
                finally
                {
                    drawing.Release();
                }

                var answer = picture.Png is null ? PageAnswer.Failed(NotDrawn) : await reader.ReadAsync(picture.Png, stop).ConfigureAwait(false);
                if (answer.Text is not null && !picture.IsWhole) answer = answer with { Problem = NotWhole };
                if (answer.Text is not null) await store.SaveAsync(uid, hash, reader.Version, page, answer, stop).ConfigureAwait(false);
                lock (answers) answers[page] = answer;
            }).ConfigureAwait(false);
        }

        return (Together(read, needs, wanted, given, answers), unasked.Count(page => answers[page].Text is not null));
    }

    public ValueTask DisposeAsync() => reader.DisposeAsync();

    private const string NotDrawn = "it cannot be drawn", NotWhole = "parts of it cannot be drawn";

    private Extraction Together(Extraction read, PageNeeds needs, IReadOnlyList<int> wanted, IReadOnlyList<int> given, Dictionary<int, PageAnswer> answers)
    {
        var builder = new ExtractionBuilder(read);
        var (fromPictures, unclear) = (0, 0);
        var problems = new List<(int Page, string Problem)>();
        foreach (var page in given)
        {
            var answer = answers[page];
            unclear += answer.Unclear;
            if (answer.Problem is not null) problems.Add((page, answer.Problem));

            // Letters on a page whose fonts are broken are not proven absent by a picture that lacks them too.
            else if (answer.Text is not { Length: > 0 } && needs.Broken.Contains(page)) problems.Add((page, "its fonts or parts are broken, and its picture shows no words"));
            if (answer.Text is not { Length: > 0 } text) continue;
            fromPictures++;
            if (IsKnown(read, page, text)) continue;
            foreach (var line in text.Split('\n')) builder.Add(line, 0, page, reader.Model);
        }

        var details = problems.GroupBy(p => p.Problem).Select(g => $"{needs.Name([.. g.Select(p => p.Page)])} could not be read from {(g.Count() == 1 ? "its picture" : "their pictures")}{(g.Key == NotWhole ? " wholly" : "")}: {g.Key}").ToList();
        var over = wanted.Skip(given.Count).ToArray();
        if (over.Length > 0) details.Add($"{needs.Name(over)} {(over.Length == 1 ? "was not read from its picture" : "were not read from their pictures")}: the limit is {limit} pages in a document");
        details.AddRange(needs.Others);

        var unread = problems.Select(p => p.Page).Concat(over).Order().ToArray();
        var reason = builder.Count > 0 ? (details.Count == 0 ? null : DocumentReason.Partial) : unread.Length > 0 ? DocumentReason.PicturesNotRead : DocumentReason.NoText;
        var detail = details.Count > 0 ? string.Join("; ", details) : builder.Count > 0 ? null : $"it holds no text, and {reader.Model} saw none in the pictures of its pages";
        var facts = new PageFacts(needs.Count, wanted.Count, fromPictures, reader.Model, reader.Version, problems.Count(p => p.Problem != NotDrawn && answers[p.Page].Text is null), over.Length > 0 ? limit : null, unread, unclear, needs.AreSlides);
        return builder.Build(reason, detail) with { Needs = needs, Pages = facts };
    }

    /// <summary>Whether the file's own words on the page already say all of it. Then the page would only be found twice.</summary>
    private static bool IsKnown(Extraction read, int page, string text)
    {
        var own = Letters(string.Concat(read.Blocks.Where(b => b.Page == page).Select(b => read.Text[b.Start..b.End])));
        return own.Length > 0 && text.Split('\n').All(line => own.Contains(Letters(line), StringComparison.Ordinal));
    }

    private static string Letters(string text) => string.Concat(text.Normalize(System.Text.NormalizationForm.FormC).Where(char.IsLetterOrDigit));
}
