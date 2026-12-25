using Docent.Core;
using Unpdf;

namespace Docent.Readers;

/// <summary>The pages of a PDF file as pictures.</summary>
internal sealed class PdfPictures(byte[] content) : IPagePictures
{
    /// <summary>At this resolution the smallest print of a page is still read, and larger pictures bring no more.</summary>
    private const float Dpi = 200;

    /// <summary>In pixels. The page of a poster or a drawing is drawn smaller, so that it fits into a model and into memory.</summary>
    private const float LongestSide = 4000;

    private UnpdfDocument? _document;

    public Task<PagePicture> DrawAsync(int page, CancellationToken ct) => Task.Run(
        () =>
        {
            try
            {
                _document ??= UnpdfDocument.ParseBytes(content);
                var size = _document.GetPageSize(page);
                var longest = Math.Max(size.Width, size.Height) / 72;
                var drawn = _document.RenderPage(page, new RenderPageOptions { Dpi = Math.Min(Dpi, LongestSide / longest) });

                // A shade that is off or a missing pattern takes no words away.
                return new PagePicture(drawn.Png, drawn.Gaps is { TextRuns: 0, Images: 0, InlineImages: 0, UndecodableContentStreams: 0 });
            }
            catch (UnpdfException)
            {
                return new PagePicture(null);
            }
        }, ct);

    public void Dispose() => _document?.Dispose();
}

/// <summary>What draws the pages of a file whose kind has none.</summary>
internal sealed class NoPictures : IPagePictures
{
    public Task<PagePicture> DrawAsync(int page, CancellationToken ct) => Task.FromResult(new PagePicture(null));

    public void Dispose()
    {
    }
}
