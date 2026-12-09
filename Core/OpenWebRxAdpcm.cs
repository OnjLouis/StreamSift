using System.Buffers.Binary;

namespace StreamSift;

internal sealed class OpenWebRxAdpcm
{
    private static readonly int[] Steps =
    [
        7, 8, 9, 10, 11, 12, 13, 14, 16, 17, 19, 21, 23, 25, 28, 31, 34, 37,
        41, 45, 50, 55, 60, 66, 73, 80, 88, 97, 107, 118, 130, 143, 157, 173, 190,
        209, 230, 253, 279, 307, 337, 371, 408, 449, 494, 544, 598, 658, 724, 796,
        876, 963, 1060, 1166, 1282, 1411, 1552, 1707, 1878, 2066, 2272, 2499,
        2749, 3024, 3327, 3660, 4026, 4428, 4871, 5358, 5894, 6484, 7132, 7845,
        8630, 9493, 10442, 11487, 12635, 13899, 15289, 16818, 18500, 20350,
        22385, 24623, 27086, 29794, 32767
    ];
    private static readonly int[] IndexChanges = [-1, -1, -1, -1, 2, 4, 6, 8];
    private const int BytesBeforeNextSync = 1001;
    private readonly byte[] state = new byte[4];
    private int markerBytes, stateBytes, remaining, index, sample;

    internal int Decode(ReadOnlySpan<byte> input, Span<byte> pcm)
    {
        int written = 0;
        foreach (byte value in input)
        {
            if (remaining != 0)
            {
                BinaryPrimitives.WriteInt16BigEndian(pcm[written..], Sample(value & 15));
                BinaryPrimitives.WriteInt16BigEndian(pcm[(written + 2)..], Sample(value >> 4));
                written += 4;
                remaining--;
                continue;
            }
            if (markerBytes == 4)
            {
                state[stateBytes++] = value;
                if (stateBytes != state.Length) continue;
                index = BinaryPrimitives.ReadInt16LittleEndian(state);
                if (index is < 0 or > 88) throw new InvalidDataException("Invalid OpenWebRX audio sync.");
                sample = BinaryPrimitives.ReadInt16LittleEndian(state.AsSpan(2));
                remaining = BytesBeforeNextSync;
                markerBytes = stateBytes = 0;
                continue;
            }
            markerBytes = value == "SYNC"u8[markerBytes] ? markerBytes + 1 : value == (byte)'S' ? 1 : 0;
        }
        return written;
    }

    private short Sample(int code)
    {
        int step = Steps[index];
        int delta = (step >> 3) + ((code & 4) != 0 ? step : 0) +
            ((code & 2) != 0 ? step >> 1 : 0) + ((code & 1) != 0 ? step >> 2 : 0);
        sample = Math.Clamp(sample + ((code & 8) != 0 ? -delta : delta), short.MinValue, short.MaxValue);
        index = Math.Clamp(index + IndexChanges[code & 7], 0, 88);
        return (short)sample;
    }
}
