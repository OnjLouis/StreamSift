#if NET7_0_OR_GREATER
using System.Buffers.Binary;

namespace StreamSift;

// Use FLAC verbatim frames so the HTTP player can read a live stream of unknown length.
internal sealed class KiwiFlac
{
    internal const int BlockSamples = 512;
    internal const int BlockBytes = BlockSamples * sizeof(short);
    internal const int MaximumFrameBytes = BlockBytes + 14;
    private const uint MaximumFrameNumber = 0x7fffffff;
    private uint frameNumber;

    internal static byte[] StreamInfo(int rate)
    {
        // RFC 9639 STREAMINFO: 16-bit mono, unknown total samples, no MD5.
        var header = new byte[42];
        "fLaC"u8.CopyTo(header);
        header[4] = 0x80;
        header[7] = 34;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(8), BlockSamples);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(10), BlockSamples);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(18), ((ulong)rate << 44) | (15UL << 36));
        return header;
    }

    internal int WriteFrame(ReadOnlySpan<byte> bigEndianSamples, Span<byte> output)
    {
        if (frameNumber > MaximumFrameNumber) throw new InvalidDataException("The KiwiSDR stream reached the FLAC frame limit.");
        // Fixed blocks, 16-bit mono, sample rate from STREAMINFO.
        output[0] = 0xff;
        output[1] = 0xf8;
        output[2] = 0x90;
        output[3] = 0x08;
        int headerLength = 4 + WriteFrameNumber(frameNumber++, output[4..]);
        output[headerLength] = (byte)Checksum(output[..headerLength], 8, 0x07);
        output[headerLength + 1] = 0x02; // Verbatim subframe.
        bigEndianSamples.CopyTo(output[(headerLength + 2)..]);
        int footer = headerLength + 2 + bigEndianSamples.Length;
        BinaryPrimitives.WriteUInt16BigEndian(output[footer..], (ushort)Checksum(output[..footer], 16, 0x8005));
        return footer + 2;
    }

    private static int WriteFrameNumber(uint value, Span<byte> output)
    {
        if (value < 0x80)
        {
            output[0] = (byte)value;
            return 1;
        }
        int length = 2;
        while (value >= 1U << (5 * length + 1)) length++;
        for (int i = length - 1; i > 0; i--)
        {
            output[i] = (byte)(0x80 | (value & 0x3f));
            value >>= 6;
        }
        output[0] = (byte)((0xffU << (8 - length)) | value);
        return length;
    }

    private static uint Checksum(ReadOnlySpan<byte> data, int bits, uint polynomial)
    {
        uint crc = 0;
        uint topBit = 1U << (bits - 1);
        foreach (byte value in data)
        {
            crc ^= (uint)value << (bits - 8);
            for (int bit = 0; bit < 8; bit++)
                crc = (crc << 1) ^ ((crc & topBit) == 0 ? 0 : polynomial);
        }
        return crc & ((1U << bits) - 1);
    }
}
#endif
