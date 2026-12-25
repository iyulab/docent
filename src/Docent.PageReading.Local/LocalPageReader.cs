using System.Globalization;
using Docent.Core;
using Docent.Embeddings;
using Docent.Pages;
using LMSupply;
using LMSupply.Lifecycle;
using LMSupply.Ocr;
using SkiaSharp;

namespace Docent.PageReading.Local;

/// <summary>Loads a model from the disk. It never goes to the network: what is missing is named instead.</summary>
internal sealed class LocalPageReaderLoader : ILocalPageReaderLoader
{
    public async Task<IPageReader> LoadAsync(string folder, TimeSpan timeout, CancellationToken ct)
    {
        if (!Directory.Exists(folder)) throw DocentException.Invalid("page_reading_model_not_found", $"The connection string item 'Page Reading Model' names '{folder}', but there is no such folder.", "Page Reading Model");
        if (LocalPageModel.FindMissing(folder) is { } missing)
        {
            throw DocentException.Invalid("page_reading_model_incomplete",
                $"{missing} is not in the folder that the connection string item 'Page Reading Model' names. It needs {LocalPageModel.Detector}, {LocalPageModel.Recognizer} and {LocalPageModel.Letters}.", "Page Reading Model");
        }

        if (!await OnnxRuntimeArtifacts.IsAvailableOfflineAsync(ExecutionProvider.Auto, ct).ConfigureAwait(false))
        {
            throw DocentException.Invalid("page_reading_runtime_missing",
                $"The model that 'Page Reading Model' names needs the ONNX Runtime, which is not on this machine, and opening an instance downloads nothing. Run {nameof(LocalPageModel)}.{nameof(LocalPageModel.PrepareAsync)} once.", "Page Reading");
        }

        try
        {
            var files = new[] { LocalPageModel.Detector, LocalPageModel.Recognizer, LocalPageModel.Letters }.Select(name => Path.GetFullPath(Path.Combine(folder, name))).ToArray();
            var prints = new List<string>();
            foreach (var file in files) prints.Add((await ModelFiles.FingerprintAsync(file, ct).ConfigureAwait(false))[..8]);

            // Lines the model is unsure of are left out here and not by the library, which would not say so.
            var model = await LocalOcr.LoadAsync(files[0], files[1], new OcrOptions { DisableAutoDownload = true, RecognitionThreshold = 0 }, null, ct).ConfigureAwait(false);
            var name = new DirectoryInfo(folder).Name;
            return new LocalPageReader(model, name, $"local {name} {string.Join('-', prints)}/2", timeout);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new DocentException(DocentErrorKind.InvalidInput, "page_reading_model_unusable",
                $"The model in the folder that the connection string item 'Page Reading Model' names cannot be loaded ({e.GetType().Name}).", "Page Reading Model", null, e);
        }
    }
}

/// <summary>A model that runs in this process.</summary>
internal sealed class LocalPageReader(IOcr model, string name, string version, TimeSpan timeout) : IPageReader
{
    /// <summary>Below this a line is more often wrong than right.</summary>
    private const float Sure = 0.5f;

    /// <summary>On a page that stands upright the model is surer of its letters than this, on any other it is not.</summary>
    private const double Upright = 0.8;

    private readonly SemaphoreSlim _turn = new(1);

    public string Model => name;

    public string Version => version;

    /// <summary>One page uses all processors.</summary>
    public int Parallel => 1;

    public async Task<PageAnswer> ReadAsync(byte[] png, CancellationToken ct)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        using var late = CancellationTokenSource.CreateLinkedTokenSource(ct);
        late.CancelAfter(timeout);
        try
        {
            var seen = await UprightAsync(png, late.Token, ct).ConfigureAwait(false);
            var clear = seen.Regions.Where(r => r.Confidence >= Sure && !string.IsNullOrWhiteSpace(r.Text)).ToArray();
            var unclear = seen.Regions.Count(r => r.Confidence < Sure && !string.IsNullOrWhiteSpace(r.Text));
            return new PageAnswer(new OcrResult(clear, seen.ProcessingTimeMs).GetTextWithLayout().ReplaceLineEndings("\n").Trim(), unclear);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return PageAnswer.Failed(string.Create(CultureInfo.InvariantCulture, $"the model did not answer in {timeout.TotalSeconds:0.#} s"));
        }
        catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException))
        {
            return PageAnswer.Failed($"the model failed on it ({e.GetType().Name})");
        }
        finally
        {
            _turn.Release();
        }
    }

    public ValueTask DisposeAsync() => model.DisposeAsync();

    /// <summary>
    /// Reads the page, and when that looks like a page that lies on its side or its head, reads it turned as well. A scanner
    /// keeps the paper as it was laid, and the model sees nothing on a page that lies, or takes the letters for others.
    /// </summary>
    private async Task<OcrResult> UprightAsync(byte[] png, CancellationToken late, CancellationToken ct)
    {
        var seen = await Task.Run(() => model.RecognizeAsync(png, late), late).ConfigureAwait(false);
        var (sureness, weight) = Judge(seen);
        if (sureness >= Upright) return seen;
        try
        {
            foreach (var degrees in new[] { 90, 270, 180 })
            {
                var turned = await Task.Run(() => model.RecognizeAsync(Turn(png, degrees), late), late).ConfigureAwait(false);
                var (surer, more) = Judge(turned);
                if (surer >= Upright && more > 2 * weight) return turned;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // What the first look gave is better than nothing.
        }

        return seen;
    }

    /// <summary>How sure the model is of a letter on average, and how much it read, a letter it is not sure of counting less.</summary>
    private static (double Sureness, double Weight) Judge(OcrResult seen)
    {
        var (letters, sure, weight) = (0, 0.0, 0.0);
        foreach (var region in seen.Regions)
        {
            var length = region.Text.Trim().Length;
            letters += length;
            sure += length * region.Confidence;
            weight += length * region.Confidence * region.Confidence;
        }

        return (letters == 0 ? 0 : sure / letters, weight);
    }

    private static byte[] Turn(byte[] png, int degrees)
    {
        using var page = SKBitmap.Decode(png);
        var lies = degrees != 180;
        using var turned = new SKBitmap(lies ? page.Height : page.Width, lies ? page.Width : page.Height);
        using (var canvas = new SKCanvas(turned))
        {
            canvas.Translate(turned.Width / 2f, turned.Height / 2f);
            canvas.RotateDegrees(degrees);
            canvas.Translate(-page.Width / 2f, -page.Height / 2f);
            canvas.DrawBitmap(page, 0, 0, new SKSamplingOptions(SKFilterMode.Nearest));
        }

        using var image = SKImage.FromBitmap(turned);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
