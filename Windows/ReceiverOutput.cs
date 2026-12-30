using System.Runtime.InteropServices;

namespace StreamSift;

internal sealed record ReceiverDevice(string Id, string Name)
{
    public override string ToString() => Name;
}

internal static class ReceiverOutput
{
    internal const int Buffers = 3;
    internal const int MaximumBuffers = 7;

    // Increase the hardware queue by one 20 ms block on starvation. A stable
    // interval reduces the ceiling again without skipping any decoded audio.
    internal sealed class Latency
    {
        internal int Target { get; private set; } = Buffers;
        private long changed = Environment.TickCount64;
        internal void Observe(bool empty, long now)
        {
            if (empty && now - changed >= 1000)
            {
                Target = Math.Min(MaximumBuffers, Target + 1);
                changed = now;
            }
            else if (!empty && now - changed >= 15000)
            {
                Target = Math.Max(Buffers, Target - 1);
                changed = now;
            }
        }
    }
    internal static int BlockSize(int rate, int channels) => rate / 50 * channels * sizeof(short);
    internal static IReceiverSink Open(int rate, int channels, string device = "")
    {
        if (OperatingSystem.IsWindows()) return new WaveOutput(rate, channels, device);
        if (OperatingSystem.IsMacOS()) return new MacOutput(rate, channels, device);
        return new PulseOutput(rate, channels, device);
    }

    internal static void Check(int status)
    {
        if (status != 0) throw new IOException($"Audio output error {status}.");
    }

    private sealed class WaveOutput : IReceiverSink
    {
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private struct Format
        {
            public ushort Tag, Channels;
            public int Rate, BytesPerSecond;
            public ushort Align, Bits, Extra;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Header
        {
            public IntPtr Data;
            public int Length, Recorded;
            public IntPtr User;
            public int Flags, Loops;
            public IntPtr Next, Reserved;
        }

        private const string WinMM = "winmm.dll";
        [DllImport(WinMM)] private static extern int waveOutOpen(out IntPtr device, uint id, ref Format format, IntPtr callback, IntPtr context, int flags);
        [DllImport(WinMM)] private static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport(WinMM)] private static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport(WinMM)] private static extern int waveOutWrite(IntPtr device, IntPtr header, int size);
        [DllImport(WinMM)] private static extern int waveOutReset(IntPtr device);
        [DllImport(WinMM)] private static extern int waveOutClose(IntPtr device);
        private static readonly int HeaderSize = Marshal.SizeOf<Header>();
        private static readonly int FlagsOffset = Marshal.OffsetOf<Header>(nameof(Header.Flags)).ToInt32();
        private const int InQueue = 0x10;
        private readonly IntPtr device;
        private readonly IntPtr[] headers = new IntPtr[MaximumBuffers];
        private readonly Latency latency = new();
        private int index;

        internal WaveOutput(int rate, int channels, string id)
        {
            var format = new Format { Tag = 1, Channels = (ushort)channels, Rate = rate,
                BytesPerSecond = rate * channels * 2, Align = (ushort)(channels * 2), Bits = 16 };
            uint indexId = uint.MaxValue;
#if WINDOWS
            if (id.Length != 0) indexId = ReceiverDevices.Find(id);
#endif
            Check(waveOutOpen(out device, indexId, ref format, IntPtr.Zero, IntPtr.Zero, 0));
            try
            {
                int size = BlockSize(rate, channels);
                for (int i = 0; i < MaximumBuffers; i++)
                {
                    IntPtr h = headers[i] = Marshal.AllocHGlobal(HeaderSize + size);
                    Marshal.StructureToPtr(new Header { Data = h + HeaderSize, Length = size }, h, false);
                    Check(waveOutPrepareHeader(device, h, HeaderSize));
                }
            }
            catch { Dispose(); throw; }
        }

        public void Write(byte[] data, int count, CancellationToken token)
        {
            IntPtr h = headers[index];
            long start = Environment.TickCount64;
            bool Queued(int age) => (Marshal.ReadInt32(headers[(index + MaximumBuffers - age) % MaximumBuffers], FlagsOffset) & InQueue) != 0;
            latency.Observe(!Queued(1), start);
            while (Queued(latency.Target) || Queued(MaximumBuffers))
            {
                if (Environment.TickCount64 - start > 2000) throw new IOException("Audio output stalled.");
                if (token.WaitHandle.WaitOne(2)) token.ThrowIfCancellationRequested();
            }
            Marshal.Copy(data, 0, h + HeaderSize, count);
            Check(waveOutWrite(device, h, HeaderSize));
            index = (index + 1) % MaximumBuffers;
        }

        public void Dispose()
        {
            waveOutReset(device);
            foreach (var h in headers)
                if (h != IntPtr.Zero && waveOutUnprepareHeader(device, h, HeaderSize) == 0)
                    Marshal.FreeHGlobal(h);
            waveOutClose(device);
        }
    }

    private sealed class PulseOutput : IReceiverSink
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Specification { public int Format, Rate; public byte Channels; }
        [StructLayout(LayoutKind.Sequential)]
        private struct Attributes { public int Maximum, Target, Prebuffer, Minimum, Fragment; }
        private const string Pulse = "libpulse-simple.so.0";
        [DllImport(Pulse)] private static extern IntPtr pa_simple_new(IntPtr server, string app, int direction, string? device,
            string name, ref Specification format, IntPtr map, ref Attributes attributes, out int error);
        [DllImport(Pulse)] private static extern int pa_simple_write(IntPtr stream, byte[] data, nuint size, out int error);
        [DllImport(Pulse)] private static extern int pa_simple_flush(IntPtr stream, out int error);
        [DllImport(Pulse)] private static extern void pa_simple_free(IntPtr stream);
        private readonly IntPtr stream;

        internal PulseOutput(int rate, int channels, string id)
        {
            const int signed16LittleEndian = 3, playback = 1;
            var format = new Specification { Format = signed16LittleEndian, Rate = rate, Channels = (byte)channels };
            int block = BlockSize(rate, channels);
            var attributes = new Attributes { Maximum = -1, Target = block * Buffers, Prebuffer = block,
                Minimum = block, Fragment = -1 };
            stream = pa_simple_new(IntPtr.Zero, "StreamSift", playback, id.Length == 0 ? null : id, "Radio receiver",
                ref format, IntPtr.Zero, ref attributes, out int error);
            if (stream == IntPtr.Zero) throw new IOException($"PulseAudio error {error}.");
        }
        public void Write(byte[] data, int count, CancellationToken token) =>
            Check(pa_simple_write(stream, data, (nuint)count, out _));
        public void Dispose()
        {
            pa_simple_flush(stream, out _);
            pa_simple_free(stream);
        }
    }

    private sealed class MacOutput : IReceiverSink
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct Format
        {
            public double Rate;
            public int Id, Flags, PacketBytes, PacketFrames, FrameBytes, Channels, Bits, Reserved;
        }
        [StructLayout(LayoutKind.Sequential)]
        private struct Buffer { public uint Capacity; public IntPtr Data; public uint Length; }
        private const string Toolbox = "/System/Library/Frameworks/AudioToolbox.framework/AudioToolbox";
        private delegate void Returned(IntPtr context, IntPtr queue, IntPtr buffer);
        [DllImport(Toolbox)] private static extern int AudioQueueNewOutput(ref Format format, Returned callback,
            IntPtr context, IntPtr loop, IntPtr mode, int flags, out IntPtr queue);
        [DllImport(Toolbox)] private static extern int AudioQueueAllocateBuffer(IntPtr queue, int size, out IntPtr buffer);
        [DllImport(Toolbox)] private static extern int AudioQueueEnqueueBuffer(IntPtr queue, IntPtr buffer, int count, IntPtr descriptions);
        [DllImport(Toolbox)] private static extern int AudioQueueStart(IntPtr queue, IntPtr time);
        [DllImport(Toolbox)] private static extern int AudioQueueDispose(IntPtr queue, byte immediate);
        private readonly Returned returned;
        private readonly IntPtr queue;
        private readonly System.Collections.Concurrent.BlockingCollection<IntPtr> free = new();
        private bool started;
        private readonly Latency latency = new();

        private const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
        [DllImport(Foundation)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, string text, uint encoding);
        [DllImport(Foundation)] private static extern void CFRelease(IntPtr value);
        [DllImport(Toolbox)] private static extern int AudioQueueSetProperty(IntPtr queue, uint property, ref IntPtr value, uint size);

        internal MacOutput(int rate, int channels, string id)
        {
            const int linearPcm = 0x6c70636d, signedPacked = 12;
            var format = new Format { Rate = rate, Id = linearPcm, Flags = signedPacked, PacketBytes = channels * 2,
                PacketFrames = 1, FrameBytes = channels * 2, Channels = channels, Bits = 16 };
            returned = (_, _, buffer) => free.Add(buffer);
            Check(AudioQueueNewOutput(ref format, returned, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out queue));
            try
            {
                if (id.Length != 0)
                {
                    const uint currentDevice = 0x61716364, utf8 = 0x08000100;
                    var uid = CFStringCreateWithCString(IntPtr.Zero, id, utf8);
                    if (uid == IntPtr.Zero) throw new IOException("Invalid audio device.");
                    try { Check(AudioQueueSetProperty(queue, currentDevice, ref uid, (uint)IntPtr.Size)); }
                    finally { CFRelease(uid); }
                }
                for (int i = 0; i < MaximumBuffers; i++)
                {
                    Check(AudioQueueAllocateBuffer(queue, BlockSize(rate, channels), out var buffer));
                    free.Add(buffer);
                }
            }
            catch { Dispose(); throw; }
        }

        public void Write(byte[] data, int count, CancellationToken token)
        {
            long start = Environment.TickCount64;
            latency.Observe(started && free.Count == MaximumBuffers, start);
            while (MaximumBuffers - free.Count >= latency.Target)
            {
                if (Environment.TickCount64 - start > 2000) throw new IOException("Audio output stalled.");
                if (token.WaitHandle.WaitOne(2)) token.ThrowIfCancellationRequested();
            }
            if (!free.TryTake(out var buffer, 2000, token)) throw new IOException("Audio output stalled.");
            Marshal.Copy(data, 0, Marshal.PtrToStructure<Buffer>(buffer).Data, count);
            Marshal.WriteInt32(buffer, Marshal.OffsetOf<Buffer>(nameof(Buffer.Length)).ToInt32(), count);
            Check(AudioQueueEnqueueBuffer(queue, buffer, 0, IntPtr.Zero));
            if (!started)
            {
                Check(AudioQueueStart(queue, IntPtr.Zero));
                started = true;
            }
        }
        public void Dispose()
        {
            AudioQueueDispose(queue, 1);
            GC.KeepAlive(returned);
            free.Dispose();
        }
    }
}
