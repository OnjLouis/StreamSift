using System.Runtime.InteropServices;

namespace StreamSift;

internal static class ReceiverDevices
{
    private const string Pulse = "libpulse.so.0";
    private delegate void SinkInfo(IntPtr context, IntPtr info, int end, IntPtr data);
    [DllImport(Pulse)] private static extern IntPtr pa_mainloop_new();
    [DllImport(Pulse)] private static extern IntPtr pa_mainloop_get_api(IntPtr loop);
    [DllImport(Pulse)] private static extern int pa_mainloop_iterate(IntPtr loop, int block, out int code);
    [DllImport(Pulse)] private static extern void pa_mainloop_free(IntPtr loop);
    [DllImport(Pulse)] private static extern IntPtr pa_context_new(IntPtr api, string name);
    [DllImport(Pulse)] private static extern int pa_context_connect(IntPtr context, IntPtr server, int flags, IntPtr api);
    [DllImport(Pulse)] private static extern int pa_context_get_state(IntPtr context);
    [DllImport(Pulse)] private static extern void pa_context_disconnect(IntPtr context);
    [DllImport(Pulse)] private static extern void pa_context_unref(IntPtr context);
    [DllImport(Pulse)] private static extern IntPtr pa_context_get_sink_info_list(IntPtr context, SinkInfo callback, IntPtr data);
    [DllImport(Pulse)] private static extern int pa_operation_get_state(IntPtr operation);
    [DllImport(Pulse)] private static extern void pa_operation_cancel(IntPtr operation);
    [DllImport(Pulse)] private static extern void pa_operation_unref(IntPtr operation);

    internal static List<ReceiverDevice> List()
    {
        List<ReceiverDevice> devices = [new("", "System default")];
        IntPtr loop;
        try { loop = pa_mainloop_new(); }
        catch (DllNotFoundException) { return devices; }
        if (loop == IntPtr.Zero) return devices;
        IntPtr context = IntPtr.Zero, operation = IntPtr.Zero;
        SinkInfo collect = (_, info, end, _) =>
        {
            if (end != 0 || info == IntPtr.Zero) return;
            // pa_sink_info begins with the name pointer, a uint32 index and the aligned description pointer.
            var id = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(info));
            var name = Marshal.PtrToStringUTF8(Marshal.ReadIntPtr(info, 2 * IntPtr.Size));
            if (string.IsNullOrEmpty(id)) return;
            if (devices.Any(device => device.Name == name)) name += $" ({id})";
            devices.Add(new(id, name ?? id));
        };
        try
        {
            const int noAutospawn = 1, ready = 4, running = 0;
            context = pa_context_new(pa_mainloop_get_api(loop), "StreamSift");
            if (context == IntPtr.Zero || pa_context_connect(context, IntPtr.Zero, noAutospawn, IntPtr.Zero) < 0)
                return devices;
            long deadline = Environment.TickCount64 + 500;
            while (Environment.TickCount64 < deadline && pa_mainloop_iterate(loop, 0, out _) >= 0)
            {
                int state = pa_context_get_state(context);
                if (state > ready) break;
                if (state == ready && operation == IntPtr.Zero)
                {
                    operation = pa_context_get_sink_info_list(context, collect, IntPtr.Zero);
                    if (operation == IntPtr.Zero) break;
                }
                if (operation != IntPtr.Zero && pa_operation_get_state(operation) != running) break;
                Thread.Sleep(1);
            }
        }
        finally
        {
            if (operation != IntPtr.Zero)
            {
                pa_operation_cancel(operation);
                pa_operation_unref(operation);
            }
            if (context != IntPtr.Zero)
            {
                pa_context_disconnect(context);
                pa_context_unref(context);
            }
            pa_mainloop_free(loop);
            GC.KeepAlive(collect);
        }
        return devices;
    }
}
