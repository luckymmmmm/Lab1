using System.Buffers.Binary;
using System.Text.Json;

namespace LanChat.Contracts;

public static class Framing
{
    public const int MaxFrameBytes = 16 * 1024 * 1024;

    public static async Task WriteAsync(Stream stream, Packet packet, SemaphoreSlim gate, CancellationToken cancellationToken)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(packet, JsonDefaults.Options);
        if (body.Length > MaxFrameBytes) throw new InvalidDataException("Повідомлення завелике.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, body.Length);
        await gate.WaitAsync(cancellationToken);
        try
        {
            await stream.WriteAsync(header, cancellationToken);
            await stream.WriteAsync(body, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        finally { gate.Release(); }
    }

    public static async Task<Packet?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (!await ReadExactlyAsync(stream, header, true, cancellationToken)) return null;
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxFrameBytes) throw new InvalidDataException("Некоректний розмір пакета.");
        var body = new byte[length];
        if (!await ReadExactlyAsync(stream, body, false, cancellationToken)) throw new EndOfStreamException("З’єднання перервано під час отримання пакета.");
        return JsonSerializer.Deserialize<Packet>(body, JsonDefaults.Options)
            ?? throw new InvalidDataException("Некоректний пакет.");
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, bool allowCleanEof, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(offset), ct);
            if (count == 0)
            {
                if (allowCleanEof && offset == 0) return false;
                throw new EndOfStreamException("З’єднання перервано.");
            }
            offset += count;
        }
        return true;
    }
}
