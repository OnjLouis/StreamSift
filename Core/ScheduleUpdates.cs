using System.Security.Cryptography;
using System.Text;

namespace StreamSift;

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
    private static int checking;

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

    internal static void Check()
    {
        if (Interlocked.Exchange(ref checking, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                Directory.CreateDirectory(Folder);
                var last = File.GetLastWriteTimeUtc(LastCheck);
                if (last <= DateTime.UtcNow && last > DateTime.UtcNow.AddDays(-1)) return;
                File.WriteAllText(LastCheck, "");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                using var client = PublicNetwork.CreateClient();
                client.DefaultRequestHeaders.UserAgent.ParseAdd("StreamSift");
                async Task<byte[]> Download(string suffix, int limit)
                {
                    using var reply = await client.GetAsync(Site + suffix, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    reply.EnsureSuccessStatusCode();
                    await reply.Content.LoadIntoBufferAsync(limit).WaitAsync(timeout.Token);
                    return await reply.Content.ReadAsByteArrayAsync(timeout.Token);
                }
                var manifest = Encoding.ASCII.GetString(await Download("txt", MaximumHeader));
                long latest = Validate(manifest);
                if (latest <= revision) return;
                var data = await Download("tsv", MaximumBytes);
                if (Validate(manifest, data) != latest) return;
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
            }
            catch (Exception error) when (Expected(error)) { }
            finally { Volatile.Write(ref checking, 0); }
        });
    }

    private static bool Expected(Exception error) => error is IOException or UnauthorizedAccessException or
        OperationCanceledException or HttpRequestException or CryptographicException or InvalidDataException or
        FormatException or OverflowException or NotSupportedException;
}
