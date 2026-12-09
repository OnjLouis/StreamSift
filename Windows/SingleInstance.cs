using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace StreamSift;

internal sealed class SingleInstance : IDisposable
{
    private const int LaunchTimeoutMilliseconds = 4000;
    private readonly string name;
    private readonly Mutex mutex;
    private readonly CancellationTokenSource stopping = new();
    private bool ownsMutex;
    private Task? listener;

    internal SingleInstance()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        // Portable copies in separate folders own separate preferences and windows.
        string scope = $"{identity.User?.Value}|{process.SessionId}|{AppContext.BaseDirectory.ToUpperInvariant()}";
        name = "StreamSift-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        mutex = new(false, @"Local\" + name);
    }

    internal bool BecomePrimary()
    {
        if (TryAcquire()) return true;
        try
        {
            using var client = new NamedPipeClientStream(".", name, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(LaunchTimeoutMilliseconds);
            if (GetNamedPipeServerProcessId(client.SafePipeHandle, out uint processId))
                AllowSetForegroundWindow(processId);
            client.WriteByte(1);
            return false;
        }
        catch (Exception error) when (error is TimeoutException or IOException)
        {
            // The first process can exit while the second is connecting.
            return TryAcquire();
        }
    }

    private bool TryAcquire()
    {
        try { ownsMutex = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { ownsMutex = true; }
        return ownsMutex;
    }

    internal void Listen(MainForm window)
    {
        _ = window.Handle;
        var pipe = new NamedPipeServerStream(name, PipeDirection.In, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        listener = ListenAsync(pipe, window, stopping.Token);
    }

    private static async Task ListenAsync(NamedPipeServerStream pipe, MainForm window, CancellationToken token)
    {
        using (pipe)
        {
            byte[] request = new byte[1];
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    using var connection = CancellationTokenSource.CreateLinkedTokenSource(token);
                    connection.CancelAfter(LaunchTimeoutMilliseconds);
                    if (await pipe.ReadAsync(request.AsMemory(), connection.Token).ConfigureAwait(false) == 1 && request[0] == 1)
                        window.BeginInvoke(window.RestoreFromTray);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
                catch (InvalidOperationException) when (!window.IsHandleCreated) { }
                finally
                {
                    if (pipe.IsConnected) pipe.Disconnect();
                }
            }
        }
    }

    public void Dispose()
    {
        stopping.Cancel();
        listener?.GetAwaiter().GetResult();
        stopping.Dispose();
        if (ownsMutex) mutex.ReleaseMutex();
        mutex.Dispose();
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
