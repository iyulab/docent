using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Docent.Readers;

/// <summary>
/// Looks whether the compressed parts of a PDF file are whole. Each carries a checksum; the reader goes on without it and
/// gives letters that were never written, with no sign of it.
/// </summary>
/// <remarks>TODO(upstream: unpdf counts the broken content of pages, but not that of fonts): once it does, this goes away.</remarks>
internal static partial class PdfStreams
{
    private const int HeadLength = 8192;

    public static bool AreWhole(byte[] content)
    {
        ReadOnlySpan<byte> file = content;

        // What is encrypted cannot be checked from outside.
        if (file.IndexOf("/Encrypt"u8) >= 0) return true;
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            for (var at = 0; ;)
            {
                var found = file[at..].IndexOf("stream"u8);
                if (found < 0) return true;
                var keyword = at + found;
                at = keyword + 6;
                var start = file[at..].StartsWith("\r\n"u8) ? at + 2 : file[at..].StartsWith("\n"u8) ? at + 1 : -1;
                if (start < 0 || file[..keyword].EndsWith("end"u8)) continue;
                var keys = KeysOf(file[Math.Max(0, keyword - HeadLength)..keyword]);
                if (Compressed().Match(keys) is not { Success: true } way || NoLetters(keys)) continue;
                var part = new MemoryStream(content, start, content.Length - start, false);
                if (way.Groups[1].Success)
                {
                    if (FromAscii85(file[start..]) is not { } bytes) return false;
                    part = new MemoryStream(bytes, false);
                }

                try
                {
                    using var inflate = new ZLibStream(part, CompressionMode.Decompress);
                    while (inflate.Read(buffer) > 0)
                    {
                    }
                }
                catch (InvalidDataException)
                {
                    return false;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>
    /// Whether the file has its end: the last lines of a PDF file say where the table of its parts is, and it is there.
    /// The reader rebuilds that table for some whole files as well, so its word alone does not tell one that was cut short.
    /// </summary>
    public static bool HaveEnd(byte[] content)
    {
        var tail = Encoding.Latin1.GetString(content.AsSpan(Math.Max(0, content.Length - 2048)));
        if (End().Match(tail) is not { Success: true } end
            || !int.TryParse(end.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var table) || table >= content.Length) return false;
        return Table().IsMatch(Encoding.Latin1.GetString(content.AsSpan(table, Math.Min(64, content.Length - table))));
    }

    private static string KeysOf(ReadOnlySpan<byte> before)
    {
        var begin = before.LastIndexOf(" obj"u8);
        return Encoding.Latin1.GetString(begin < 0 ? before : before[begin..]);
    }

    /// <summary>
    /// Whether a part is a picture or a colour profile: profiles with a wrong checksum are in circulation, and no letter
    /// depends on them. A profile has the key /N, as only packs of objects do besides.
    /// </summary>
    private static bool NoLetters(string keys) => Picture().IsMatch(keys) || (Count().IsMatch(keys) && !keys.Contains("/ObjStm", StringComparison.Ordinal));

    /// <summary>The bytes that stand behind letters and signs, four for every five, or null when they cannot be ones.</summary>
    private static byte[]? FromAscii85(ReadOnlySpan<byte> text)
    {
        var bytes = new List<byte>();
        uint group = 0;
        var count = 0;
        foreach (var sign in text)
        {
            if (sign is (byte)' ' or (byte)'\r' or (byte)'\n' or (byte)'\t' or 0 or 12) continue;
            if (sign == (byte)'~') break;
            if (sign == (byte)'z' && count == 0)
            {
                bytes.AddRange([0, 0, 0, 0]);
                continue;
            }

            if (sign is < (byte)'!' or > (byte)'u') return null;
            group = unchecked((group * 85) + (uint)(sign - '!'));
            if (++count < 5) continue;
            for (var shift = 24; shift >= 0; shift -= 8) bytes.Add((byte)(group >> shift));
            (group, count) = (0, 0);
        }

        if (count == 1) return null;
        if (count > 1)
        {
            for (var i = count; i < 5; i++) group = unchecked((group * 85) + 84);
            for (var i = 0; i < count - 1; i++) bytes.Add((byte)(group >> (24 - (8 * i))));
        }

        return [.. bytes];
    }

    [GeneratedRegex(@"/Filter\s*\[?\s*(/(?:ASCII85Decode|A85)\s*)?/(?:FlateDecode|Fl)(?![A-Za-z])")]
    private static partial Regex Compressed();

    [GeneratedRegex(@"/Subtype\s*/Image(?![A-Za-z])")]
    private static partial Regex Picture();

    [GeneratedRegex(@"/N\s+\d")]
    private static partial Regex Count();

    [GeneratedRegex(@"startxref\s+(\d+)\s+%%EOF\s*$")]
    private static partial Regex End();

    [GeneratedRegex(@"^\s*(?:xref|\d+\s+\d+\s+obj)")]
    private static partial Regex Table();
}
