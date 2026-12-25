namespace Docent.Core;

/// <summary>Takes the text out of a file: its own words by the reader for its kind, and those in pictures by a model when there is one.</summary>
internal sealed class DocumentReading(IFileReading files, PictureReading? pages)
{
    public ReaderFacts ReaderFor(string name) => files.ReaderFor(name) with { Pictures = pages?.Facts };

    /// <param name="uid">The collection.</param>
    /// <param name="name">The document's name.</param>
    /// <param name="hash">The hash of the content.</param>
    /// <param name="content">The file.</param>
    /// <param name="ct">Cancels the reading.</param>
    /// <param name="apart">Reads and draws the file elsewhere, when it may bring down who does.</param>
    public async Task<(Extraction Extraction, int PicturesRead)> ReadAsync(string uid, string name, string hash, byte[] content, CancellationToken ct, IFileApart? apart = null)
    {
        var extraction = apart is null ? await Task.Run(() => files.Read(name, content), ct).ConfigureAwait(false) : await apart.ReadAsync(name, content, ct).ConfigureAwait(false);
        if (pages is null) return (Told(extraction), 0);
        return await pages.AddAsync(uid, hash, extraction, () => apart is null ? files.Draw(name, content) : apart.Draw(name, content), ct).ConfigureAwait(false);
    }

    /// <summary>What was not read, with what would read it.</summary>
    private static Extraction Told(Extraction read) => read.Pages is { Unread.Count: > 0, Wanted: > 0 } pages
        ? read with { Detail = $"{read.Detail}; a model named as 'Page Reading' in the connection string can read {DocumentPages.Name(pages.Unread, pages.AreSlides)}" } : read;
}

/// <summary>Reads files in another process.</summary>
internal interface IFileApart
{
    Task<Extraction> ReadAsync(string name, byte[] content, CancellationToken ct);

    IPagePictures Draw(string name, byte[] content);
}
