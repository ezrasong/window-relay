using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;

namespace WindowRelay;

// The next video frame or layout supersedes every unfinished strip. TLS
// preserves ordering, and only the capture pump writes strips and frames.
internal sealed class StillFrame
{
    const int Block = 128 * 1024;
    const int Header = 4;
    internal const int MaxPacket = Header + Block;
    readonly byte[] pixels;
    int position;
    internal StillFrame(Size size)
    {
        if (!Video.Fits(size.Width, size.Height)) throw new InvalidDataException("Invalid still dimensions.");
        pixels = GC.AllocateUninitializedArray<byte>(size.Width * size.Height * 4);
    }

    internal static byte[] Pack(byte[] source, int offset)
    {
        var block = source.AsSpan(offset, Math.Min(Block, source.Length - offset));
        // The last block can be short. A payload the size of its output
        // is always raw, so even incompressible content has a hard limit.
        byte[] scratch = ArrayPool<byte>.Shared.Rent(Header + block.Length);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(scratch, offset);
            var dest = scratch.AsSpan(Header, block.Length);
            if (!BrotliEncoder.TryCompress(block, dest, out int count, quality: 1, window: 17) || count >= block.Length)
            {
                block.CopyTo(dest);
                count = block.Length;
            }
            return scratch[..(Header + count)];
        }
        finally { ArrayPool<byte>.Shared.Return(scratch, clearArray: true); }
    }

    internal static IEnumerable<byte[]> Packets(byte[] source)
    {
        for (int offset = 0; offset < source.Length; offset += Block)
            yield return Pack(source, offset);
    }

    internal byte[]? Append(ReadOnlySpan<byte> packet)
    {
        if (packet.Length is <= Header or > MaxPacket || position == pixels.Length ||
            BinaryPrimitives.ReadInt32LittleEndian(packet) != position)
            throw new InvalidDataException("Unexpected still offset.");
        var dest = pixels.AsSpan(position, Math.Min(Block, pixels.Length - position));
        var data = packet[Header..];
        if (data.Length == dest.Length) data.CopyTo(dest);
        else
        {
            using var decoder = new BrotliDecoder();
            if (data.Length > dest.Length ||
                decoder.Decompress(data, dest, out int read, out int written) != OperationStatus.Done ||
                read != data.Length || written != dest.Length)
                throw new InvalidDataException("Invalid still data.");
        }
        position += dest.Length;
        return position == pixels.Length ? pixels : null;
    }
}
