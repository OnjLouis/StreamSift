#if NET7_0_OR_GREATER
using System.Buffers.Binary;

namespace StreamSift;

// Use FLAC verbatim frames so the HTTP player can read a live stream of unknown length.
internal sealed class KiwiFlac(int channels = 1)
{
    internal const int BlockSamples = 512;
    internal const int BlockBytes = BlockSamples * sizeof(short);
    internal const int MaximumFrameBytes = BlockBytes + 14;
    internal const int MaximumStereoFrameBytes = 2 * BlockBytes + 15;
    private const uint MaximumFrameNumber = 0x7fffffff;
    private uint frameNumber;

    internal static byte[] StreamInfo(int rate, int channels = 1)
    {
        // RFC 9639 STREAMINFO: 16-bit audio, unknown total samples, no MD5.
        var header = new byte[42];
        "fLaC"u8.CopyTo(header);
        header[4] = 0x80;
        header[7] = 34;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(8), BlockSamples);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(10), BlockSamples);
        BinaryPrimitives.WriteUInt64BigEndian(header.AsSpan(18), ((ulong)rate << 44) | ((ulong)(channels - 1) << 41) | (15UL << 36));
        return header;
    }

    internal int WriteFrame(ReadOnlySpan<byte> bigEndianSamples, Span<byte> output)
    {
        if (frameNumber > MaximumFrameNumber) throw new InvalidDataException("The KiwiSDR stream reached the FLAC frame limit.");
        // Fixed blocks with independent channels at the rate in STREAMINFO.
        output[0] = 0xff;
        output[1] = 0xf8;
        output[2] = 0x90;
        output[3] = (byte)(((channels - 1) << 4) | 0x08);
        int headerLength = 4 + WriteFrameNumber(frameNumber++, output[4..]);
        output[headerLength] = (byte)Checksum(output[..headerLength], 8, 0x07);
        int footer = headerLength + 1;
        for (int channel = 0; channel < channels; channel++)
        {
            output[footer++] = 0x02; // Verbatim subframe.
            if (channels == 1)
            {
                bigEndianSamples.CopyTo(output[footer..]);
                footer += bigEndianSamples.Length;
                continue;
            }
            int stride = channels * sizeof(short);
            for (int i = channel * sizeof(short); i < bigEndianSamples.Length; i += stride)
            {
                bigEndianSamples.Slice(i, sizeof(short)).CopyTo(output[footer..]);
                footer += sizeof(short);
            }
        }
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
