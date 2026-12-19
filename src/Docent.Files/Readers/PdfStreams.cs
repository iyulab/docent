using System.Buffers;
using System.IO.Compression;

namespace Docent.Readers;

/// <summary>
/// Looks whether the compressed parts of a PDF file are whole. Each carries a checksum; the reader goes on without it and
/// gives letters that were never written, with no sign of it.
/// </summary>
/// <remarks>TODO(upstream: unpdf should count such parts as undecodable): then this goes away.</remarks>
internal static class PdfStreams
{
    private const int HeadLength = 1024;

    public static bool AreWhole(byte[] content)
    {
        ReadOnlySpan<byte> file = content;

        // What is encrypted cannot be checked from outside, and what needs a password is not read anyway.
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
                if (start < 0 || file[..keyword].EndsWith("end"u8) || !IsCompressedText(file[Math.Max(0, keyword - HeadLength)..keyword])) continue;
                try
                {
                    using var inflate = new ZLibStream(new MemoryStream(content, start, content.Length - start, false), CompressionMode.Decompress);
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
    /// Whether a part is compressed this way first of all, and is neither a picture nor a colour profile: profiles with a wrong
    /// checksum are in circulation, and no letter depends on them. A profile has the key /N, as only packs of objects do besides.
    /// </summary>
    private static bool IsCompressedText(ReadOnlySpan<byte> before)
    {
        var begin = before.LastIndexOf(" obj"u8);
        var head = begin < 0 ? before : before[begin..];
        var filter = head.IndexOf("/Filter"u8);
        if (filter < 0 || head.IndexOf("/Image"u8) >= 0 || (head.IndexOf("/N "u8) >= 0 && head.IndexOf("/ObjStm"u8) < 0)) return false;
        return head[(filter + 7)..].TrimStart(" \r\n\t["u8).StartsWith("/FlateDecode"u8);
    }
}
