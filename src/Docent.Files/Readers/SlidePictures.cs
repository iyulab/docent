using Docent.Core;
using Undoc;

namespace Docent.Readers;

/// <summary>
/// The pictures on the slides of a presentation. The slides are drawn without the words the file holds as text: those are
/// known, and what a model reads is then all from pictures, on every machine alike, whatever fonts it has.
/// </summary>
internal sealed class SlidePictures(byte[] content) : IPagePictures
{
    private const float Dpi = 200, LongestSide = 4000, Glance = 10;

    private UndocDocument? _document;

    public Task<PagePicture> DrawAsync(int page, CancellationToken ct) => Task.Run(
        () =>
        {
            try
            {
                _document ??= UndocDocument.ParseBytes(content);
                var small = Render(Glance);
                var drawn = Render(Math.Min(Dpi, LongestSide / (Math.Max(small.Width, small.Height) / Glance)));
                return new PagePicture(drawn.Png, drawn.Gaps.Images == 0);
            }
            catch (UndocException)
            {
                return new PagePicture(null);
            }

            RenderedSection Render(float dpi) => _document.RenderSection(page - 1, new RenderSectionOptions { Dpi = dpi, SystemFonts = false });
        }, ct);

    public void Dispose() => _document?.Dispose();
}
