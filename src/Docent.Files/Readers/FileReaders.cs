using System.Reflection;
using System.Runtime.InteropServices;
using Docent.Core;

namespace Docent.Readers;

/// <summary>Reads one kind of file.</summary>
/// <param name="Version">Its name and version. A document is read again when this changes.</param>
/// <param name="Read">Reads a file's content. It throws for nothing that a file can cause.</param>
/// <param name="IsMissing">Whether this machine lacks what it takes, so that another one may do better.</param>
internal sealed record FileReader(string Version, Func<byte[], Extraction> Read, bool IsMissing = false);

/// <summary>Chooses the reader by a file's name.</summary>
internal static class FileReaders
{
    /// <summary>Raised when the way text is taken out changes, so that documents are read again.</summary>
    private const string Own = "1";

    private static readonly FileReader Pdf = With<Unpdf.UnpdfDocument>("unpdf", PdfReader.Read, () => Unpdf.UnpdfDocument.Version);
    private static readonly FileReader Word = With<Undoc.UndocDocument>("undoc", WordReader.Read, () => Undoc.UndocDocument.Version);
    private static readonly FileReader Hangul = With<Unhwp.UnhwpDocument>("unhwp", HangulReader.Read, () => Unhwp.UnhwpDocument.Version);
    private static readonly FileReader Marked = With<Markdig.MarkdownPipeline>("markdig", MarkdownReader.Read);
    private static readonly FileReader Plain = new($"text/{Own}", TextReader.Read);

    public static FileReader None { get; } = new("none/" + Own, _ => Extraction.Unreadable(DocumentReason.Unsupported, "docent does not read this kind of file"));

    /// <summary>All that read something.</summary>
    public static IReadOnlyList<FileReader> Known => [Pdf, Word, Hangul, Marked, Plain];

    public static FileReader For(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".pdf" => Pdf,
        ".docx" or ".doc" => Word,
        ".hwpx" or ".hwp" => Hangul,
        ".md" or ".markdown" => Marked,
        ".txt" => Plain,
        _ => None,
    };

    internal static FileReader With<T>(string library, Func<byte[], Extraction> read, Func<string>? native = null)
    {
        if (native is not null && !IsThere(native))
            return new FileReader($"{library} missing/{Own}", _ => Extraction.Unreadable(DocumentReason.Unsupported, $"the library '{library}' that reads this kind of file does not run on {RuntimeInformation.RuntimeIdentifier}"), IsMissing: true);
        var version = typeof(T).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0];
        return new FileReader($"{library} {version ?? typeof(T).Assembly.GetName().Version?.ToString()}/{Own}", content => content.Length == 0
            ? Extraction.Unreadable(DocumentReason.Empty, "the file is empty")
            : read(content));
    }

    private static bool IsThere(Func<string> native)
    {
        try
        {
            return native() is not null;
        }
        catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or TypeInitializationException)
        {
            return false;
        }
    }
}
