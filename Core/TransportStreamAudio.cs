namespace StreamSift;

internal static class TransportStreamAudio
{
    private const int PacketBytes = 188;
    internal const int ProbeBytes = 16 * 1024;

    internal static bool IsAudioOnly(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < PacketBytes * 3 || bytes[0] != 0x47 ||
            bytes[PacketBytes] != 0x47 || bytes[PacketBytes * 2] != 0x47) return false;

        int programNumber = 0, mapPid = -1;
        for (int offset = 0; offset + PacketBytes <= bytes.Length; offset += PacketBytes)
        {
            var packet = bytes.Slice(offset, PacketBytes);
            if (packet[0] != 0x47) return false;
            int pid = ((packet[1] & 0x1f) << 8) | packet[2];
            if (pid != 0 && pid != mapPid) continue;
            var section = ReadSection(packet, pid == 0 ? (byte)0 : (byte)2);
            if (section.IsEmpty) continue;

            if (pid == 0)
            {
                // Confirm one programme so audio cannot hide a separate video programme.
                if (section.Length < 16 || (section.Length - 12) % 4 != 0 || section[6] != 0 || section[7] != 0)
                    return false;
                int programs = 0;
                for (int entry = 8; entry < section.Length - 4; entry += 4)
                {
                    int number = (section[entry] << 8) | section[entry + 1];
                    if (number == 0) continue;
                    if (++programs > 1) return false;
                    programNumber = number;
                    mapPid = ((section[entry + 2] & 0x1f) << 8) | section[entry + 3];
                    if (mapPid is < 16 or >= 0x1fff) return false;
                }
            }
            else if (section.Length >= 16 && ((section[3] << 8) | section[4]) == programNumber)
                return HasOnlyAudio(section);
        }
        return false;
    }

    private static ReadOnlySpan<byte> ReadSection(ReadOnlySpan<byte> packet, byte table)
    {
        bool payloadStart = (packet[1] & 0xc0) == 0x40;
        if (!payloadStart || (packet[3] & 0xd0) != 0x10) return default;
        int pointer = (packet[3] & 0x20) == 0 ? 4 : 5 + packet[4];
        if (pointer >= packet.Length) return default;
        int start = pointer + 1 + packet[pointer];
        if (start + 8 > packet.Length || packet[start] != table || (packet[start + 1] & 0x80) == 0 ||
            (packet[start + 5] & 1) == 0) return default;
        int length = 3 + ((packet[start + 1] & 0x0f) << 8) + packet[start + 2];
        return length >= 8 && start + length <= packet.Length ? packet.Slice(start, length) : default;
    }

    private static bool HasOnlyAudio(ReadOnlySpan<byte> section)
    {
        int end = section.Length - 4;
        int offset = 12 + ((section[10] & 0x0f) << 8) + section[11];
        bool foundAudio = false;
        while (offset + 5 <= end)
        {
            byte streamType = section[offset];
            // MPEG audio, AAC (ADTS or LATM), and optional timed metadata.
            if (streamType is 0x03 or 0x04 or 0x0f or 0x11) foundAudio = true;
            else if (streamType != 0x15) return false;
            offset += 5 + ((section[offset + 3] & 0x0f) << 8) + section[offset + 4];
        }
        return offset == end && foundAudio;
    }
}

