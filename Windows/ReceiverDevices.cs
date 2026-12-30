using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace StreamSift;

internal static class ReceiverDevices
{
    private const uint QueryEndpointId = 0x811, QueryEndpointSize = 0x812;
    [DllImport("winmm.dll")] private static extern uint waveOutGetNumDevs();
    [DllImport("winmm.dll")] private static extern int waveOutGetDevCapsW(nuint id, IntPtr caps, uint size);
    [DllImport("winmm.dll")] private static extern int waveOutMessage(IntPtr device, uint message, IntPtr data, IntPtr size);

    // WinMM device numbers can change when USB devices are reconnected.
    private static string? Endpoint(uint index)
    {
        IntPtr length = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            if (waveOutMessage((IntPtr)index, QueryEndpointSize, length, IntPtr.Zero) != 0) return null;
            int bytes = Marshal.ReadInt32(length);
            if (bytes is < 4 or > 8192) return null;
            IntPtr text = Marshal.AllocHGlobal(bytes);
            try
            {
                return waveOutMessage((IntPtr)index, QueryEndpointId, text, (IntPtr)bytes) == 0
                    ? Marshal.PtrToStringUni(text, bytes / 2).TrimEnd('\0') : null;
            }
            finally { Marshal.FreeHGlobal(text); }
        }
        finally { Marshal.FreeHGlobal(length); }
    }

    internal static uint Find(string id)
    {
        uint count = waveOutGetNumDevs();
        for (uint i = 0; i < count; i++)
            if (Endpoint(i) == id) return i;
        throw new IOException("Receiver output is unavailable.");
    }

    private static string Name(uint index, string id)
    {
        // The legacy WAVEOUTCAPS name can be truncated to 31 characters.
        if (Guid.TryParse(id.Split('.').Last(), out var guid))
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    $@"SOFTWARE\Microsoft\Windows\CurrentVersion\MMDevices\Audio\Render\{guid:B}\Properties");
                if (key?.GetValue("{a45c254e-df1c-4efd-8020-67d146a850e0},14") is string name && name.Length > 0)
                    return name;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        const int capsSize = 84, nameOffset = 8;
        var caps = Marshal.AllocHGlobal(capsSize);
        try
        {
            if (waveOutGetDevCapsW(index, caps, capsSize) == 0)
                return Marshal.PtrToStringUni(caps + nameOffset, 32).TrimEnd('\0');
            return $"Output {index + 1}";
        }
        finally { Marshal.FreeHGlobal(caps); }
    }

    internal static List<ReceiverDevice> List()
    {
        List<ReceiverDevice> devices = [new("", "System default")];
        uint count = waveOutGetNumDevs();
        for (uint i = 0; i < count; i++)
        {
            if (Endpoint(i) is not { Length: > 0 } id) continue;
            string name = Name(i, id);
            if (devices.Any(item => item.Name == name)) name += $" (output {i + 1})";
            devices.Add(new(id, name));
        }
        return devices;
    }
}
