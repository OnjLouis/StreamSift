using System.Security.Cryptography;
using System.Text;

namespace StreamSift;

// Only used for the signed directory files on onj.me.
public static class DirectoryClient
{
    public static string UserAgent { get; private set; } = "StreamSift";

    public static void Identify(string platform, string? release)
    {
        UserAgent = platform is ("Windows" or "Windows7" or "macOS" or "Linux" or "Android" or "iOS")
            && Version.TryParse(release, out var version) && version.Build >= 0
            ? $"StreamSift/{version.ToString(3)} ({platform})" : "StreamSift";
    }
}

internal static class ScheduleUpdates
{
    internal const long BundledRevision = 2026123001;
    private const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEaNQ96Miia5tln8k1rPT5SYHKG0Fz4MFA/IAcEyqumnVdffXQohPzn4ncGGZgMv92r5y5QtA8NT/5ENUsthIwxw==";
    private const string Site = "https://onj.me/streamsift/frequencies.";
    private const int MaximumBytes = 10_000_000;
    private const int MaximumRows = 100_000;
    private const int MaximumHeader = 256;
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StreamSift", "Schedule");
    private static readonly string FileName = Path.Combine(Folder, "schedule.dat");
    private static readonly string LastCheck = Path.Combine(Folder, "check");
    private static long revision = BundledRevision;
    private static readonly object Gate = new();
    private static Task<string?>? pending;
    private static readonly TimeSpan ManualInterval = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan AutomaticInterval = TimeSpan.FromDays(1);

    internal static bool CheckDue(TimeSpan age, bool manual) =>
        age < TimeSpan.Zero || age >= (manual ? ManualInterval : AutomaticInterval);

    internal static long Validate(string manifest, byte[]? bytes = null)
    {
        if (manifest.Length > MaximumHeader || manifest.Split(' ') is not ["StreamSift-1", var version, var hash, var signature] ||
            version.Length != 10 || !long.TryParse(version, out long number) || number < BundledRevision ||
            hash.Length != 64 || (bytes != null && (bytes.Length > MaximumBytes ||
            Convert.ToHexString(SHA256.HashData(bytes)) != hash))) return 0;
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(Convert.FromBase64String(PublicKey), out _);
        var message = Encoding.ASCII.GetBytes(manifest[..manifest.LastIndexOf(' ')]);
        Span<byte> decoded = stackalloc byte[64];
        return Convert.TryFromBase64String(signature, decoded, out int count) && count == decoded.Length &&
            verifier.VerifyData(message, decoded, HashAlgorithmName.SHA256) ? number : 0;
    }

    internal static FrequencyEntry[]? ReadSaved()
    {
        try
        {
            if (!File.Exists(FileName) || new FileInfo(FileName).Length > MaximumBytes + MaximumHeader + 1) return null;
            byte[] file = File.ReadAllBytes(FileName);
            int index = Array.IndexOf(file, (byte)'\n');
            if (index <= 0 || index > MaximumHeader) return null;
            byte[] data = file[(index + 1)..];
            long version = Validate(Encoding.ASCII.GetString(file, 0, index), data);
            if (version <= BundledRevision) return null;
            var rows = Parse(data);
            revision = version;
            return rows;
        }
        catch (Exception error) when (Expected(error)) { return null; }
    }

    private static FrequencyEntry[] Parse(byte[] data)
    {
        using var stream = new MemoryStream(data);
        var result = FrequencyDirectory.Parse(stream);
        if (result.Length is < 1000 or > MaximumRows) throw new InvalidDataException();
        return result;
    }

    internal static void Check() => _ = StartCheck(manual: false);

    internal static async Task<string> RefreshAsync()
    {
        // A concurrent automatic check can finish without contacting the server.
        var result = await StartCheck(manual: true).ConfigureAwait(false);
        return result ?? (await StartCheck(manual: true).ConfigureAwait(false) ?? "Directory check deferred.");
    }

    private static Task<string?> StartCheck(bool manual)
    {
        lock (Gate)
        {
            if (pending is { IsCompleted: false }) return pending;
            return pending = Task.Run(() => CheckAsync(manual));
        }
    }

    private static async Task<string?> CheckAsync(bool manual)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var last = File.GetLastWriteTimeUtc(LastCheck);
            if (!CheckDue(DateTime.UtcNow - last, manual))
                return manual ? "Please allow 12 seconds between directory checks." : null;
            File.WriteAllText(LastCheck, "");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var client = PublicNetwork.CreateClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd(DirectoryClient.UserAgent);
            async Task<byte[]> Download(string suffix, int limit)
            {
                using var reply = await client.GetAsync(Site + suffix, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                reply.EnsureSuccessStatusCode();
                await reply.Content.LoadIntoBufferAsync(limit).WaitAsync(timeout.Token);
                return await reply.Content.ReadAsByteArrayAsync(timeout.Token);
            }
            var manifest = Encoding.ASCII.GetString(await Download("txt", MaximumHeader));
            long latest = Validate(manifest);
            if (latest == 0 || latest < revision) throw new InvalidDataException();
            if (latest == revision) return "Frequency Directory is up to date.";
            var data = await Download("tsv", MaximumBytes);
            if (Validate(manifest, data) != latest) throw new InvalidDataException();
            var rows = Parse(data);
            var temp = FileName + ".part";
            using (var file = File.Create(temp))
            {
                file.Write(Encoding.ASCII.GetBytes(manifest + "\n"));
                file.Write(data);
            }
            File.Move(temp, FileName, true);
            revision = latest;
            FrequencyDirectory.Replace(rows);
            return "Frequency Directory updated.";
        }
        catch (Exception error) when (Expected(error))
        {
            return "Could not update the Frequency Directory. Your existing listings are still available.";
        }
    }

    private static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or
        OperationCanceledException or HttpRequestException or CryptographicException or InvalidDataException or
        FormatException or OverflowException or NotSupportedException;
}
