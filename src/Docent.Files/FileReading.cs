using Docent.Core;
using Docent.Readers;

namespace Docent;

/// <summary>Gives an instance inside the process its readers.</summary>
internal sealed class FileReading : IFileReading
{
    public ReaderFacts ReaderFor(string name)
    {
        var reader = FileReaders.For(name);
        return new ReaderFacts(reader.Version, reader.IsMissing, ReferenceEquals(reader, FileReaders.None));
    }

    public Extraction Read(string name, byte[] content) => FileReaders.For(name).Read(content);

    public IPagePictures Draw(string name, byte[] content) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => new PdfPictures(content),
        ".pptx" or ".pptm" or ".ppsx" => new SlidePictures(content),
        _ => new NoPictures(),
    };
}
