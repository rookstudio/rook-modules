using System.Buffers.Binary;

namespace Re.Module.Discord;

/// <summary>Discord's local RPC framing: a little-endian opcode, a little-endian payload length,
/// then a UTF-8 JSON object. It is intentionally not the Discord Social SDK; only the local
/// presence opcodes are implemented.</summary>
internal readonly record struct DiscordFrame(int Opcode, byte[] Payload);

internal static class DiscordOpcodes
{
    internal const int Handshake = 0;
    internal const int Frame = 1;
    internal const int Close = 2;
    internal const int Ping = 3;
    internal const int Pong = 4;
}

internal static class DiscordFrameCodec
{
    internal const int HeaderLength = 8;
    internal const int MaximumPayloadLength = 1024 * 1024;

    internal static byte[] Encode(int opcode, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaximumPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payload), "Discord frame is too large.");

        var frame = new byte[HeaderLength + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderLength));
        return frame;
    }

    internal static async ValueTask<DiscordFrame> ReadAsync(
        IDiscordTransport transport,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(transport);
        var header = new byte[HeaderLength];
        await ReadExactlyAsync(transport, header, ct).ConfigureAwait(false);

        var opcode = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
        if (length is < 0 or > MaximumPayloadLength)
            throw new InvalidDataException($"Discord frame length {length} is out of bounds.");

        var payload = new byte[length];
        await ReadExactlyAsync(transport, payload, ct).ConfigureAwait(false);
        return new DiscordFrame(opcode, payload);
    }

    private static async ValueTask ReadExactlyAsync(
        IDiscordTransport transport,
        Memory<byte> buffer,
        CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var count = await transport.ReadAsync(buffer[read..], ct).ConfigureAwait(false);
            if (count <= 0)
                throw new EndOfStreamException("Discord closed the local RPC pipe.");
            read += count;
        }
    }
}
