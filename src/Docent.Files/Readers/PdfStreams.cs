using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Docent.Readers;

/// <summary>
/// Looks whether the compressed parts of a PDF file are whole. Each carries a checksum; the reader goes on when it is
/// wrong and gives letters that were never written, with no sign of it.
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
                var length = file[start..].IndexOf("endstream"u8);
                if (length < 0) return false;
                if (!way.Groups[1].Success)
                {
                    if (!IsWhole(content, start, length, buffer)) return false;
                }
                else if (FromAscii85(file.Slice(start, length)) is not { } bytes || !IsWhole(bytes, 0, bytes.Length, buffer))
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

    /// <summary>
    /// Whether a compressed part holds all it was given. The checksum of what comes out of it must stand in it: data that
    /// is cut short comes out without an error, only shorter. Some programs leave the checksum or its last bytes away, or
    /// write a part with nothing in it at all; every letter is there all the same, so that is whole too.
    /// </summary>
    private static bool IsWhole(byte[] content, int start, int length, byte[] buffer)
    {
        var part = content.AsSpan(start, length);
        if (part.TrimEnd("\r\n"u8).IsEmpty) return true;
        if (length < 3 || (part[0] & 0x0F) != 8 || ((part[0] << 8) | part[1]) % 31 != 0) return false;
        if (ChecksumOf(new MemoryStream(content, start + 2, length - 2, false), buffer) is not { } checksum) return false;
        if (part[2..].IndexOf(checksum) >= 0) return true;

        // The line break before «endstream» may be there or not, and the checksum's own bytes may look like one.
        for (var end = length; end > 2 && end >= length - 2; end--)
        {
            if (end < length && part[end] is not ((byte)'\r' or (byte)'\n')) break;
            for (var kept = 0; kept < 4 && end - kept > 2; kept++)
            {
                var data = part[2..(end - kept)];
                if (part[(end - kept)..end].SequenceEqual(checksum.AsSpan(0, kept)) && Ends(data, buffer) && !Ends(data[..^1], buffer)) return true;
            }
        }

        return false;
    }

    /// <summary>Whether compressed data comes to its end: then what stands after it changes nothing.</summary>
    private static bool Ends(ReadOnlySpan<byte> deflated, byte[] buffer)
    {
        var after = new byte[deflated.Length + 64];
        deflated.CopyTo(after);
        if (ChecksumOf(new MemoryStream(after, false), buffer) is not { } one) return false;
        after.AsSpan(deflated.Length).Fill(0xFF);
        return ChecksumOf(new MemoryStream(after, false), buffer) is { } other && one.AsSpan().SequenceEqual(other);
    }

    /// <summary>The Adler-32 checksum of what the data holds, or null when it is no compressed data.</summary>
    private static byte[]? ChecksumOf(Stream deflated, byte[] buffer)
    {
        // As many bytes as can be added up before the sums must be cut back to stay in 32 bits.
        const int Run = 5552;
        const uint Modulus = 65521;
        var (low, high) = (1u, 0u);
        try
        {
            using var inflate = new DeflateStream(deflated, CompressionMode.Decompress);
            for (int read; (read = inflate.Read(buffer)) > 0;)
            {
                for (var at = 0; at < read; at += Run)
                {
                    foreach (var value in buffer.AsSpan(at, Math.Min(Run, read - at)))
                    {
                        low += value;
                        high += low;
                    }

                    low %= Modulus;
                    high %= Modulus;
                }
            }
        }
        catch (InvalidDataException)
        {
            return null;
        }

        return [(byte)(high >> 8), (byte)high, (byte)(low >> 8), (byte)low];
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
