using System.Buffers.Binary;
using System.IO.Compression;

namespace Docent.Readers;

/// <summary>Looks into a drawn page.</summary>
internal static class Picture
{
    /// <summary>Whether a PNG picture is of one color, but for its edge. False also for a kind of PNG this does not know.</summary>
    public static bool IsPlain(ReadOnlySpan<byte> png)
    {
        const int Signature = 8;
        if (png.Length < Signature + 25) return false;
        var header = png[(Signature + 8)..];
        var (width, height) = (BinaryPrimitives.ReadInt32BigEndian(header), BinaryPrimitives.ReadInt32BigEndian(header[4..]));
        var size = (depth: header[8], kind: header[9], interlaced: header[12]) switch
        {
            (8, 0, 0) => 1,
            (8, 2, 0) => 3,
            (8, 4, 0) => 2,
            (8, 6, 0) => 4,
            _ => 0,
        };
        if (size == 0 || width < 3 || height < 3) return false;

        using var packed = new MemoryStream();
        for (var at = Signature; at + 12 <= png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png[at..]);
            if (length < 0 || length > png.Length - at - 12) return false;
            if (png.Slice(at + 4, 4).SequenceEqual("IDAT"u8)) packed.Write(png.Slice(at + 8, length));
            at += length + 12;
        }
        packed.Position = 0;

        using var rows = new ZLibStream(packed, CompressionMode.Decompress);
        var stride = checked(width * size);
        var (above, row) = (new byte[stride], new byte[stride]);
        byte[]? color = null;
        for (var y = 0; y < height; y++)
        {
            var filter = rows.ReadByte();
            if (filter is < 0 or > 4 || rows.ReadAtLeast(row, stride, throwOnEndOfStream: false) < stride) return false;
            for (var x = 0; x < stride; x++)
            {
                var (left, up, corner) = x < size ? (0, above[x], 0) : (row[x - size], above[x], above[x - size]);
                row[x] += (byte)(filter switch { 1 => left, 2 => up, 3 => (left + up) / 2, 4 => Nearest(left, up, corner), _ => 0 });
            }

            // A background ends within the pixels at the edge, which are of another shade then.
            if (y > 0 && y < height - 1)
            {
                color ??= row.AsSpan(size, size).ToArray();
                for (var x = size; x < stride - size; x++)
                    if (row[x] != color[x % size]) return false;
            }
            (above, row) = (row, above);
        }
        return true;
    }

    private static int Nearest(int left, int up, int corner)
    {
        var guess = left + up - corner;
        var (toLeft, toUp, toCorner) = (Math.Abs(guess - left), Math.Abs(guess - up), Math.Abs(guess - corner));
        return toLeft <= toUp && toLeft <= toCorner ? left : toUp <= toCorner ? up : corner;
    }
}
