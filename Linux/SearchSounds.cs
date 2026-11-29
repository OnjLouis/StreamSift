using System.Diagnostics;
using System.Reflection;

namespace StreamSift;

/// <summary>Plays the search cues through the first available PipeWire, PulseAudio or ALSA player.</summary>
internal sealed class SearchSounds : IDisposable
{
    internal const string SearchResource = "StreamSift.Sounds.search.wav";
    internal const string DoneResource = "StreamSift.Sounds.done.wav";
    internal const string FailureResource = "StreamSift.Sounds.error.wav";
    private const uint RepeatIntervalMilliseconds = 2000;
    private static readonly (string Program, string[] Arguments)[] Backends =
        [("pw-play", []), ("paplay", []), ("aplay", ["-q"])];
    private readonly (string Program, string[] Arguments)? backend;
    private readonly Dictionary<string, string> files = new();
    private uint repeat;
    private CancellationToken search;
    internal bool Enabled { get; set; } = true;

    internal SearchSounds()
    {
        foreach (var candidate in Backends)
            if (LinuxPaths.FindExecutable(candidate.Program) is string path) { backend = (path, candidate.Arguments); break; }
    }

    internal void SearchStarted(CancellationToken cancellation)
    {
        search = cancellation;
        Play(SearchResource);
        if (!Enabled || backend == null || repeat != 0) return;
        repeat = GLib.Functions.TimeoutAdd(GLib.Constants.PRIORITY_DEFAULT, RepeatIntervalMilliseconds, () =>
        {
            if (search.IsCancellationRequested) { repeat = 0; return false; }
            Play(SearchResource);
            return true;
        });
    }

    internal void SearchStopped()
    {
        if (repeat == 0) return;
        GLib.Functions.SourceRemove(repeat);
        repeat = 0;
    }

    internal static string CompletionResource(int verifiedStreams) => verifiedStreams > 0 ? DoneResource : FailureResource;

    internal void SearchCompleted(int verifiedStreams)
    {
        SearchStopped();
        Play(CompletionResource(verifiedStreams));
    }

    private void Play(string resource)
    {
        if (!Enabled || backend is not { } player || File(resource) is not string path) return;
        try
        {
            var start = new ProcessStartInfo(player.Program) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var arg in player.Arguments) start.ArgumentList.Add(arg);
            start.ArgumentList.Add(path);
            using var process = Process.Start(start);
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException) { }
    }

    private string? File(string resource)
    {
        if (files.TryGetValue(resource, out var known)) return known;
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resource);
            if (stream == null) return null;
            var folder = Path.Combine(LinuxPaths.CacheDirectory, "Sounds");
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, resource["StreamSift.Sounds.".Length..]);
            using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read)) stream.CopyTo(output);
            files[resource] = path;
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Dispose() => SearchStopped();
}
