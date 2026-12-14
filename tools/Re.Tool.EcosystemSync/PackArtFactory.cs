using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Re.GameFamilies.Recipes;

namespace Re.Tool.EcosystemSync;

/// <summary>Builds the signed 32x32 sprite carried by every generated pack. The default is a
/// deterministic identicon derived from the pack id and display name; a reviewed PNG in the
/// optional art cache replaces it without introducing a runtime image URL. Both paths produce the
/// same <see cref="PackArt"/> bytes the pack signature covers.</summary>
internal static class PackArtFactory
{
    private static ReadOnlySpan<byte> Signature => [137, 80, 78, 71, 13, 10, 26, 10];

    /// <summary>Creates the cached art when supplied, otherwise the deterministic identicon.</summary>
    public static PackArt Create(string id, string displayName, byte[]? cachedPng = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayName);
        return cachedPng is { Length: > 0 }
            ? FromPng(cachedPng, id)
            : FromPng(Identicon(id, displayName), id);
    }

    /// <summary>Validates bytes as the one accepted pack-art shape and wraps them for signing.</summary>
    public static PackArt FromPng(ReadOnlySpan<byte> bytes, string id)
    {
        var art = new PackArt
        {
            Kind = PackArt.KindName,
            Width = PackArt.ExpectedSize,
            Height = PackArt.ExpectedSize,
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
            Data = Convert.ToBase64String(bytes),
        };
        var errors = art.Validate();
        if (errors.Count > 0)
        {
            throw new SyncException(
                $"{id}: art cache PNG is not a {PackArt.ExpectedSize}x{PackArt.ExpectedSize} "
                + $"RGBA image: {string.Join("; ", errors)}");
        }
        return art;
    }

    /// <summary>A symmetric 8x8 block identicon at 32x32 RGBA. It is deterministic across hosts and
    /// runtimes, so the generated supply and its fingerprint are reproducible.</summary>
    private static byte[] Identicon(string id, string displayName)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(id + "\n" + displayName));
        var foreground = (hash[0], hash[1], hash[2]);
        var background = (hash[3], hash[4], hash[5]);
        const int size = PackArt.ExpectedSize;
        const int cell = 4;
        var raw = new byte[size * (1 + size * 4)];
        var offset = 0;
        for (var y = 0; y < size; y++)
        {
            raw[offset++] = 0; // filter: none
            for (var x = 0; x < size; x++)
            {
                var gridX = Math.Min(x / cell, 7 - x / cell);
                var gridY = y / cell;
                var bit = gridY * 4 + gridX;
                var lit = ((hash[bit / 8] >> (bit % 8)) & 1) != 0;
                var (red, green, blue) = lit ? foreground : background;
                if (x == 0 || y == 0 || x == size - 1 || y == size - 1)
                    (red, green, blue) = (0x18, 0x18, 0x1b);
                raw[offset++] = red;
                raw[offset++] = green;
                raw[offset++] = blue;
                raw[offset++] = 0xff;
            }
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(raw);
        using var png = new MemoryStream();
        png.Write(Signature);
        WriteChunk(png, "IHDR"u8, Header());
        WriteChunk(png, "IDAT"u8, compressed.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static byte[] Header()
    {
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), PackArt.ExpectedSize);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), PackArt.ExpectedSize);
        header[8] = 8; // bit depth
        header[9] = 6; // RGBA
        return header;
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        stream.Write(length);
        stream.Write(type);
        stream.Write(data);
        var crcInput = new byte[type.Length + data.Length];
        type.CopyTo(crcInput);
        data.CopyTo(crcInput.AsSpan(type.Length));
        Span<byte> crc = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(crcInput));
        stream.Write(crc);
    }

    private static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xffffffffu;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ (0xedb88320u & (uint)-(int)(crc & 1));
        }
        return ~crc;
    }
}
