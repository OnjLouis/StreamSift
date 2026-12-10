using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Onj.SignedUpdater;

namespace StreamSift;

internal static class AppUpdate
{
    private const string AppFile = "StreamSift";
    private const string Package = "package.zip", Manifest = "manifest.json", Signature = "manifest.sig";
    private const string Result = "result.txt";
    private const int StartTimeFieldAfterProcessName = 19; // Field 22 of /proc/<pid>/stat.
    internal const string TagPrefix = "linux-v";
    internal static string Platform => RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";
    internal static string AssetTemplate => $"StreamSift-Linux-{Platform[6..]}-{{version}}.zip";
    internal static string ReleasesUrl => MainWindow.ReleasesUrl;
    internal static Version Current => Version.Parse(Program.Version);
    private static string Root => Path.GetFullPath(Path.Combine(LinuxPaths.CacheDirectory, "Updates"));
    private static string Target => Path.TrimEndingDirectorySeparator(Path.GetFullPath(LinuxPaths.InstallDirectory));
    private static string InstalledApp => Path.Combine(Target, AppFile);
    private static readonly string[] ManagedFiles =
    [
        AppFile, "Install.sh", "Manual.html", "me.onj.StreamSift.desktop",
        "icons/hicolor/256x256/apps/me.onj.StreamSift.png", "LICENSE.txt",
        "AngleSharp-LICENSE.txt", "SignedUpdater-LICENSE.txt", "DotNet-LICENSE.txt", "DotNet-ThirdPartyNotices.txt"
    ];

    internal static bool IsInstalled => Environment.ProcessPath == InstalledApp &&
        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory) == Target;

    internal static UpdatePolicy Policy(string? key = null)
    {
        if (key == null)
        {
            using var stream = typeof(AppUpdate).Assembly.GetManifestResourceStream("StreamSift.UpdatePublicKey.xml")
                ?? throw new InvalidDataException("The update verification key is missing.");
            using var reader = new StreamReader(stream);
            key = reader.ReadToEnd();
        }
        return new UpdatePolicy
        {
            Product = AppFile,
            Platform = Platform,
            PublicKeyXml = key,
            ManagedPaths = ManagedFiles,
            RequiredFiles = ManagedFiles,
            MaximumPackageBytes = 128L * 1024 * 1024,
            MaximumExtractedBytes = 192L * 1024 * 1024,
            MaximumEntries = ManagedFiles.Length
        };
    }

    internal static GitHubUpdates Client() => new(new ReleaseTransport(), TimeSpan.FromSeconds(40));
    internal static Task<UpdateOffer> CheckAsync(GitHubUpdates client, CancellationToken token) =>
        client.CheckAsync("OnjLouis", AppFile, TagPrefix, AssetTemplate, Current, token);

    internal static async Task StageAsync(GitHubUpdates client, UpdateOffer offer, CancellationToken token)
    {
        if (!IsInstalled) throw new InvalidOperationException("Install StreamSift from its download before using automatic updates.");
        NoLinks(InstalledApp);
        string release = $"{ReleasesUrl}/download/{TagPrefix}{offer.Version.ToString(3)}/";
        string assetName = AssetTemplate.Replace("{version}", offer.Version.ToString(3), StringComparison.Ordinal);
        foreach (var (asset, name) in new[] { (offer.Package, assetName), (offer.Manifest, assetName + ".json"),
                     (offer.Signature, assetName + ".json.sig") })
        {
            if (asset.Name != name || asset.Url != release + name)
                throw new InvalidDataException("The update asset does not belong to the Linux release.");
        }

        string job = Path.Combine(Root, "job-" + Guid.NewGuid().ToString("N"));
        NoLinks(job);
        LinuxPaths.CreatePrivateDirectory(Root);
        LinuxPaths.CreatePrivateDirectory(job);
        try
        {
            var download = await client.DownloadAsync(offer, Policy(), Path.Combine(job, "download"), token).ConfigureAwait(false);
            File.Move(download.PackagePath, Path.Combine(job, Package));
            File.WriteAllBytes(Path.Combine(job, Manifest), download.ManifestBytes);
            File.WriteAllText(Path.Combine(job, Signature), download.Signature);
            var executable = Path.Combine(job, AppFile);
            File.Copy(InstalledApp, executable);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            ulong marker = ProcessStartMarker(Environment.ProcessId)
                ?? throw new IOException("Could not identify the running app for the update.");
            token.ThrowIfCancellationRequested();
            Start(executable, "--apply-update", Environment.ProcessId.ToString(CultureInfo.InvariantCulture),
                marker.ToString(CultureInfo.InvariantCulture), offer.Version.ToString(3));
        }
        catch { Clean(job); throw; }
    }

    internal static int Apply(string[] args)
    {
        string job = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        string jobName = Path.GetFileName(job);
        bool reopen = false;
        string? error = null;
        try
        {
            if (args is not [_, var processId, var started, var version] ||
                Path.GetDirectoryName(job) != Root || !IsJobName(jobName) ||
                Environment.ProcessPath != Path.Combine(job, AppFile))
                throw new InvalidDataException("The update helper is outside its staging folder.");
            NoLinks(job);
            NoLinks(InstalledApp);
            WaitForAppExit(int.Parse(processId, CultureInfo.InvariantCulture), ulong.Parse(started, CultureInfo.InvariantCulture));
            if (!SameFileContents(InstalledApp, Path.Combine(job, AppFile)))
                throw new InvalidDataException("The installed program changed before the update.");
            reopen = true;
            var metadata = ReadSmall(Path.Combine(job, Manifest), 1024 * 1024);
            var signature = System.Text.Encoding.UTF8.GetString(ReadSmall(Path.Combine(job, Signature), 8192));
            string backups = Path.Combine(Root, "Backups", Convert.ToHexString(
                SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Target)))[..24]);
            Install(job, backups, metadata, signature, Version.Parse(version), Policy());
        }
        catch (Exception problem)
        {
            if (problem is UpdateRecoveryException) reopen = false;
            error = problem.Message;
        }

        if (!reopen)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
        try
        {
            if (error != null) File.WriteAllText(Path.Combine(job, Result), error.Length > 2048 ? error[..2048] : error);
            Start(InstalledApp, "--update-finished", jobName);
            return error == null ? 0 : 1;
        }
        catch (Exception problem)
        {
            Console.Error.WriteLine(problem.Message);
            return 1;
        }
    }

    internal static void Install(string job, string backups, byte[] manifest, string signature, Version expected, UpdatePolicy policy)
    {
        var package = Path.Combine(job, Package);
        var verified = PackageVerifier.VerifyManifest(manifest, signature, policy, expected);
        NoLinks(package);
        using (var file = File.OpenRead(package))
        {
            if (file.Length != verified.Size || Convert.ToHexString(SHA256.HashData(file)) != verified.Sha256.ToUpperInvariant())
                throw new InvalidDataException("The staged update package changed.");
        }
        var scratch = Path.Combine(job, "install");
        UpdateInstaller.Recover(Target, scratch, backups, policy);
        UpdateInstaller.Install(package, manifest, signature, Current, expected, policy, Target, scratch, backups);
    }

    internal static string? Finish(string jobName)
    {
        if (!IsInstalled || !IsJobName(jobName)) return null;
        var job = Path.Combine(Root, jobName);
        try
        {
            NoLinks(job);
            if (File.Exists(Path.Combine(job, Result)))
                return System.Text.Encoding.UTF8.GetString(ReadSmall(Path.Combine(job, Result), 8192));
            return null;
        }
        catch (IOException) { return null; }
        finally { Clean(job); }
    }

    private static bool IsJobName(string name) => name.StartsWith("job-", StringComparison.Ordinal) &&
        Guid.TryParseExact(name[4..], "N", out _);

    private static void NoLinks(string path)
    {
        for (string? item = Path.GetFullPath(path); item != null; item = Path.GetDirectoryName(item))
        {
            var entry = new FileInfo(item);
            if (entry.LinkTarget != null || (entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new IOException("The updater cannot follow a symbolic link in its install or staging path.");
        }
    }

    private static bool SameFileContents(string first, string second)
    {
        using var a = File.OpenRead(first);
        using var b = File.OpenRead(second);
        return a.Length == b.Length && CryptographicOperations.FixedTimeEquals(SHA256.HashData(a), SHA256.HashData(b));
    }

    private static ulong? ProcessStartMarker(int processId)
    {
        if (processId <= 0) throw new ArgumentException("Invalid process ID.");
        try
        {
            string stat = File.ReadAllText($"/proc/{processId}/stat");
            // The parenthesised process name may contain spaces or closing parentheses.
            int endOfName = stat.LastIndexOf(')');
            if (endOfName < 0) throw new IOException("Could not read the process identity.");
            var fields = stat[(endOfName + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length <= StartTimeFieldAfterProcessName ||
                !ulong.TryParse(fields[StartTimeFieldAfterProcessName], NumberStyles.None, CultureInfo.InvariantCulture, out ulong start))
                throw new IOException("Could not read the process identity.");
            return fields[0] is "Z" or "X" ? null : start;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
    }

    private static void WaitForAppExit(int processId, ulong expected)
    {
        ulong? start = ProcessStartMarker(processId);
        if (start == null) return;
        if (start != expected) throw new IOException("The running app process has changed.");
        string? executable = new FileInfo($"/proc/{processId}/exe").LinkTarget;
        if (ProcessStartMarker(processId) != expected) return;
        if (executable != InstalledApp) throw new IOException("The update cannot identify the running app.");
        var watch = Stopwatch.StartNew();
        while (ProcessStartMarker(processId) == expected)
        {
            if (watch.Elapsed >= TimeSpan.FromSeconds(30))
                throw new TimeoutException("StreamSift did not exit in time to install the update.");
            Thread.Sleep(100);
        }
    }

    private static byte[] ReadSmall(string path, int limit)
    {
        NoLinks(path);
        using var file = File.OpenRead(path);
        if (file.Length is < 1 || file.Length > limit) throw new InvalidDataException("Invalid update metadata size.");
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        return bytes;
    }

    private static void Start(string executable, params string[] args)
    {
        var start = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)!, UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("StreamSift could not reopen.");
    }

    private static void Clean(string job)
    {
        try
        {
            NoLinks(job);
            if (Directory.Exists(job)) Directory.Delete(job, recursive: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private sealed class ReleaseTransport() : DelegatingHandler(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri is not { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true } url ||
                url.UserInfo.Length != 0 || url.Fragment.Length != 0 ||
                !(url.Host == "api.github.com" && url.AbsolutePath == "/repos/OnjLouis/StreamSift/releases" ||
                  url.Host == "github.com" && url.Query.Length == 0 &&
                  url.AbsolutePath.StartsWith("/OnjLouis/StreamSift/releases/download/linux-v", StringComparison.Ordinal) ||
                  url.Host == "release-assets.githubusercontent.com" &&
                  url.AbsolutePath.StartsWith("/github-production-release-asset/", StringComparison.Ordinal)))
                throw new InvalidDataException("The update redirected to an unexpected address.");
            return base.SendAsync(request, token);
        }
    }
}
