namespace Docent.Core;

/// <summary>Reads files. Implemented by the package that brings the readers.</summary>
internal interface IFileReading
{
    ReaderFacts ReaderFor(string name);

    /// <summary>Takes the text out of a file's content. It throws for nothing that a file can cause.</summary>
    Extraction Read(string name, byte[] content);

    /// <summary>Opens a file to draw its pages, by the numbers <see cref="PageNeeds"/> gives.</summary>
    IPagePictures Draw(string name, byte[] content);
}

/// <summary>The pages of an open file as pictures. One page at a time.</summary>
internal interface IPagePictures : IDisposable
{
    /// <summary>Draws a page. It throws for nothing that a file can cause.</summary>
    Task<PagePicture> DrawAsync(int page, CancellationToken ct);
}

/// <summary>A page as a picture.</summary>
/// <param name="Png">The picture; null when the page cannot be drawn.</param>
/// <param name="IsWhole">Whether all words and pictures of the page are on it.</param>
internal sealed record PagePicture(byte[]? Png, bool IsWhole = true);
