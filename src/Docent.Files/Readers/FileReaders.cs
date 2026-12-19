using System.Reflection;
using System.Runtime.InteropServices;
using Docent.Core;

namespace Docent.Readers;

/// <summary>Reads one kind of file.</summary>
/// <param name="Version">Its name and version. A document is read again when this changes.</param>
/// <param name="Read">Reads a file's content. It throws for nothing that a file can cause.</param>
internal sealed record FileReader(string Version, Func<byte[], Extraction> Read);

/// <summary>Chooses the reader by a file's name.</summary>
internal static class FileReaders
{
    /// <summary>Raised when the way text is taken out changes, so that documents are read again.</summary>
    private const string Own = "1";

    private static readonly FileReader Pdf = With<Unpdf.UnpdfDocument>("unpdf", PdfReader.Read);
    private static readonly FileReader Word = With<Undoc.UndocDocument>("undoc", WordReader.Read);
    private static readonly FileReader Hangul = With<Unhwp.UnhwpDocument>("unhwp", HangulReader.Read);
    private static readonly FileReader Marked = With<Markdig.MarkdownPipeline>("markdig", MarkdownReader.Read);
    private static readonly FileReader Plain = new($"text/{Own}", TextReader.Read);

    public static FileReader None { get; } = new("none/" + Own, _ => Extraction.Unreadable(DocumentReason.Unsupported, "docent does not read this kind of file"));

    public static FileReader For(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => Pdf,
        ".docx" or ".doc" => Word,
        ".hwpx" or ".hwp" => Hangul,
        ".md" or ".markdown" => Marked,
        ".txt" => Plain,
        _ => None,
    };

    internal static FileReader With<T>(string library, Func<byte[], Extraction> read)
    {
        var version = typeof(T).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        return new FileReader($"{library} {version ?? typeof(T).Assembly.GetName().Version?.ToString()}/{Own}", content =>
        {
            if (content.Length == 0) return Extraction.Unreadable(DocumentReason.Empty, "the file is empty");
            try
            {
                return read(content);
            }
            catch (Exception e) when (e is DllNotFoundException or BadImageFormatException)
            {
                // No fault of the file: on another machine it can be read, so it is not recorded as unreadable.
                throw DocentException.NotAvailable("reader_not_available", $"The library '{library}' that reads this kind of file is not there for {RuntimeInformation.RuntimeIdentifier}. Windows and macOS are covered, and Linux on x64.", e, library);
            }
        });
    }
}
