namespace Docent.Core;

/// <summary>Counts a model's tokens.</summary>
/// <param name="Limit">The most one text may have; the model cuts off what is beyond.</param>
/// <param name="IsExact">Whether the count is the model's own. Otherwise it is an upper bound.</param>
/// <param name="Count">Counts a text as the model gets it, with everything that is put around it.</param>
internal sealed record TokenMeter(int Limit, bool IsExact, Func<string, int> Count);

/// <summary>A passage: a stretch of an extraction, and what stands above it.</summary>
internal sealed record PassageSpan(int Start, int End, int? Page, IReadOnlyList<string> Headings, int? Tokens, PassageOrigin? Origin = null, string? SearchText = null);

/// <summary>
/// Cuts an extraction into passages. A passage is a slice of the text, never a rewriting of it; it stays within one
/// section and one page, so that its heading and page hold for all of it; and only white space lies between passages.
/// </summary>
internal sealed class Splitter(int maxLength, TokenMeter? tokens)
{
    private const int LongestHeading = 200, LongestAbove = 400;

    public IReadOnlyList<PassageSpan> Split(Extraction extraction)
    {
        var passages = new List<PassageSpan>();
        var path = new List<(int Level, string Text)>();
        (int Start, int End, int? Page, int Heading, string? ReadBy, bool IsNotes)? open = null;
        var covered = new List<(int Block, CoveredPlace Place)>();
        var areSlides = extraction.Needs?.AreSlides == true;

        int? slide = null;
        void Close()
        {
            if (open is not { } section) return;
            string[] headings = [.. path.Select(h => h.Text)];
            var above = Above(headings);
            var (cuts, next) = (Cut(extraction.Text, section.Start, section.End, string.Join('\n', above)).ToList(), 0);
            foreach (var (i, (start, end)) in cuts.Index())
            {
                // A place between two passages belongs to the first of them.
                var until = i + 1 < cuts.Count ? cuts[i + 1].Start : int.MaxValue;
                var (places, guesses) = (new List<CoveredCell>(), new List<ContinuedCell>());
                for (var (line, seen) = (1, start); next < covered.Count && covered[next].Block + covered[next].Place.At < until; next++)
                {
                    var (block, place) = covered[next];
                    for (var at = Math.Min(block + place.At, end); seen < at; seen++)
                        if (extraction.Text[seen] == '\n') line++;
                    if (place.IsGuess) guesses.Add(new ContinuedCell(line, place.Column, Short(place.Text)));
                    else places.Add(new CoveredCell(line, place.Column, Short(place.Text), place.IsFromAbove));
                }

                var isPlain = section.ReadBy is null && !areSlides && places.Count == 0 && guesses.Count == 0;
                passages.Add(new PassageSpan(start, end, section.Page, headings, tokens is { IsExact: true } ? tokens.Count(extraction.Text[start..end]) : null,
                    isPlain ? null : new PassageOrigin(section.ReadBy, IsSlide: areSlides, IsNotes: section.IsNotes, CoveredCells: places.Count == 0 ? null : places, MaybeContinuedCells: guesses.Count == 0 ? null : guesses), Beside(above, extraction.Text[start..end])));
            }

            covered.Clear();
            open = null;
        }

        var sheets = new SheetSplitter(extraction, (search, text) => text.Length <= maxLength && FitsWith(search, text), (start, end, search) => Cut(extraction.Text, start, end, search));
        for (var i = 0; i < extraction.Blocks.Count; i++)
        {
            var block = extraction.Blocks[i];
            if (block.Row is { Sheet: var sheet })
            {
                Close();
                var next = i;
                while (next < extraction.Blocks.Count && extraction.Blocks[next].Row?.Sheet == sheet) next++;
                foreach (var (start, end, origin, search) in sheets.Split(i, next))
                    passages.Add(new PassageSpan(start, end, null, [], tokens is { IsExact: true } ? tokens.Count(extraction.Text[start..end]) : null, origin, search));
                i = next - 1;
                continue;
            }

            // A whole paragraph in a heading's style is text, not a title.
            var level = block.End - block.Start <= LongestHeading ? block.Heading : 0;

            // A heading starts a section, unless it stands directly below a higher heading.
            if (open is { } now && (now.Page != block.Page || now.ReadBy != block.ReadBy || now.IsNotes != block.IsNotes || (level > 0 && (now.Heading == 0 || level <= now.Heading)))) Close();

            // Which heading a picture stands under is not known. The title of a slide ends with the slide.
            if (block.ReadBy is not null || (areSlides && slide != block.Page)) path.Clear();
            slide = block.Page;
            if (level > 0)
            {
                path.RemoveAll(h => h.Level >= level);
                path.Add((level, extraction.Text[block.Start..block.End].ReplaceLineEndings(" ")));
            }

            open = (open?.Start ?? block.Start, block.End, block.Page, level, block.ReadBy, block.IsNotes);
            foreach (var place in block.Covered ?? []) covered.Add((block.Start, place));
        }

        Close();
        return passages;
    }

    /// <summary>
    /// The headings a passage is searched with. Often they alone say what it is about: in reports of the same form, the title says
    /// which month. They may take a part of what the model reads, no more: the ones in the middle go first, and the title last.
    /// </summary>
    private List<string> Above(string[] headings)
    {
        var above = headings.ToList();
        while (above.Count > 0 && string.Join('\n', above) is var all && (all.Length > LongestAbove || (tokens is not null && tokens.Count(all) > tokens.Limit / 4)))
            above.RemoveAt(above.Count > 2 ? 1 : above.Count - 1);
        return above;
    }

    /// <summary>Those of the headings that the passage does not say itself; null when there are none.</summary>
    private static string? Beside(List<string> above, string text)
    {
        if (above.Count == 0) return null;
        var said = Solid(text);
        var beside = string.Join('\n', above.Where(h => !said.Contains(Solid(h), StringComparison.Ordinal)));
        return beside.Length == 0 ? null : beside;

        static string Solid(string t) => string.Concat(t.Where(c => !char.IsWhiteSpace(c)));
    }

    /// <summary>A merged cell can hold a page of text, and is told once for each place it covers.</summary>
    internal static string Short(string text) => text.Length <= LongestHeading ? text : text[..Whole(text, 0, LongestHeading)] + "…";

    private IEnumerable<(int Start, int End)> Cut(string text, int start, int end, string search = "")
    {
        while (true)
        {
            while (start < end && char.IsWhiteSpace(text[start])) start++;
            while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
            if (start == end) yield break;
            var stop = Break(text, start, end, search);
            var last = stop;
            while (last > start && char.IsWhiteSpace(text[last - 1])) last--;
            yield return (start, last);
            start = stop;
        }
    }

    /// <summary>Where the passage that starts here ends: as far as the limits allow, at the best place to stop.</summary>
    private int Break(string text, int start, int end, string search)
    {
        var furthest = Math.Min(end, start + maxLength);
        if (!Fits(text, start, furthest, search))
        {
            var fits = start;
            while (furthest - fits > 1)
            {
                var middle = fits + (furthest - fits) / 2;
                if (Fits(text, start, middle, search)) fits = middle;
                else furthest = middle;
            }

            furthest = fits;
        }

        if (furthest == end) return end;
        furthest = Math.Max(Whole(text, start, furthest), start + (char.IsHighSurrogate(text[start]) ? 2 : 1));
        var half = start + (furthest - start) / 2;
        return Last(i => text[i - 1] == '\n') ?? Last(i => char.IsWhiteSpace(text[i]) && EndsSentence(text, i - 1)) ?? Last(i => char.IsWhiteSpace(text[i])) ?? furthest;

        // A later cut may be possible, but a stop in the first half would leave a stump.
        int? Last(Func<int, bool> isStop)
        {
            for (var i = furthest; i > half; i--)
                if (isStop(i) && Fits(text, start, i, search)) return i;
            return null;
        }
    }

    private bool Fits(string text, int start, int end, string search) => end - start <= maxLength && FitsWith(search, text[start..end]);

    /// <summary>Whether the model takes a text with what it is searched with.</summary>
    private bool FitsWith(string search, string text) => tokens is null || tokens.Count(search.Length == 0 ? text : $"{search}\n{text}") <= tokens.Limit;

    /// <summary>Moves a cut back so that it does not fall inside one character as people see it.</summary>
    private static int Whole(string text, int start, int cut)
    {
        var from = Math.Max(start, cut - 64);
        if (from > start && char.IsLowSurrogate(text[from])) from++;
        var at = from;
        while (at < cut)
        {
            var next = at + System.Globalization.StringInfo.GetNextTextElementLength(text.AsSpan(at, Math.Min(text.Length - at, 128)));
            if (next > cut) return at > from ? at : cut;
            at = next;
        }

        return at;
    }

    /// <summary>Whether a sentence ends with this character. A full stop after a digit is more often part of a date or a number.</summary>
    private static bool EndsSentence(string text, int i)
    {
        while (i > 0 && text[i] is ')' or '"' or '\'' or '”' or '’' or '」' or '』') i--;
        return text[i] is '!' or '?' or '。' or '！' or '？' or '…' || (text[i] == '.' && i > 0 && !char.IsDigit(text[i - 1]));
    }
}
