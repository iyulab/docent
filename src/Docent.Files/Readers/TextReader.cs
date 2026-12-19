using System.Text;
using Docent.Core;

namespace Docent.Readers;

/// <summary>Plain text, kept as it is.</summary>
internal static class TextReader
{
    private static readonly Encoding Korean = CodePagesEncodingProvider.Instance.GetEncoding(949, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    public static Extraction Read(byte[] content)
    {
        if (content.Length == 0) return Extraction.Unreadable(DocumentReason.Empty, "the file is empty");
        if (Decode(content) is not { } text) return Extraction.Unreadable(DocumentReason.Damaged, "it is not text in any encoding docent knows (UTF-8, UTF-16, CP949)");
        var blocks = new List<Block>();
        for (var start = 0; start < text.Length;)
        {
            var end = text.IndexOf('\n', start);
            if (end < 0) end = text.Length;
            if (!text.AsSpan(start, end - start).IsWhiteSpace()) blocks.Add(new Block(start, end, 0, null));
            start = end + 1;
        }

        return blocks.Count == 0 ? Extraction.Unreadable(DocumentReason.NoText, "it holds nothing but white space") : new Extraction(text, blocks);
    }

    /// <summary>
    /// The text, from its byte order mark, as UTF-8, or in the encoding older Korean programs write; null when it is none
    /// of these. Nothing is guessed: each of them refuses bytes that do not belong to it.
    /// </summary>
    public static string? Decode(byte[] content)
    {
        var text = content switch
        {
            [0xEF, 0xBB, 0xBF, ..] => Try(new UTF8Encoding(false, true), 3),
            [0xFF, 0xFE, ..] => Try(new UnicodeEncoding(false, false, true), 2),
            [0xFE, 0xFF, ..] => Try(new UnicodeEncoding(true, false, true), 2),
            _ => Try(new UTF8Encoding(false, true), 0) ?? Try(Korean, 0),
        };
        return text is null || text.Contains('\0') ? null : text;

        string? Try(Encoding encoding, int skip)
        {
            try
            {
                return encoding.GetString(content, skip, content.Length - skip);
            }
            catch (DecoderFallbackException)
            {
                return null;
            }
        }
    }
}
