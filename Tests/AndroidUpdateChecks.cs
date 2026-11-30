using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using StreamSift.Mobile;

internal static class AndroidUpdateChecks
{
    private const string Name = "StreamSift-Android-1.3.2.apk";
    private const string ReleasePath = "https://github.com/OnjLouis/StreamSift/releases/download/android-v1.3.2/";
    private static readonly Version Offered = new(1, 3, 2);

    internal static async Task<int> RunAsync()
    {
        var directory = Directory.CreateTempSubdirectory("StreamSift-DirectUpdateChecks-");
        string file = Path.Combine(directory.FullName, Name);
        try
        {
            using var rsa = RSA.Create(3072);
            string key = rsa.ToXmlString(false);
            byte[] apk = [1, 3, 2, 0];
            var assets = new Dictionary<string, byte[]> { [Name] = apk };
            SetMetadata();
            var handler = new ReleaseAssets(assets);
            using var client = new HttpClient(handler);
            await DownloadAsync();
            if (!File.ReadAllBytes(file).SequenceEqual(apk))
                throw new InvalidOperationException("The verified standalone APK bytes changed.");
            File.Delete(file);

            assets.Remove(Name + ".json.sig");
            await RejectAsync("Missing signature", false);
            assets[Name + ".json.sig"] = Encoding.UTF8.GetBytes("***");
            await RejectAsync("Malformed signature", false);
            SetMetadata();
            assets[Name + ".json"][^1] ^= 1;
            await RejectAsync("Changed signed metadata", false);
            SetMetadata(version: "1.3.3");
            await RejectAsync("Wrong signed version", false);
            SetMetadata(size: 512 * 1024 * 1024);
            await RejectAsync("Oversized signed APK", false);
            SetMetadata(size: apk.Length - 1);
            await RejectAsync("Wrong content length", true);
            handler.Chunked = true;
            await RejectAsync("Chunked response exceeds signed size", true);
            SetMetadata(size: apk.Length + 1);
            await RejectAsync("Truncated chunked response", true);
            handler.Chunked = false;
            SetMetadata();
            apk[^1] ^= 1;
            await RejectAsync("Wrong APK digest", true);
            apk[^1] ^= 1;
            handler.ApkRedirect = new Uri("https://example.net/untrusted.apk");
            await RejectAsync("Unexpected redirect host", true);
            handler.ApkRedirect = new Uri("https://release-assets.githubusercontent.com/github-production-release-asset/test");
            await DownloadAsync();
            if (!File.ReadAllBytes(file).SequenceEqual(apk))
                throw new InvalidOperationException("The permitted release CDN failed to deliver the exact APK.");
            return 11;

            Task DownloadAsync() =>
                AndroidUpdatePayload.DownloadApkAsync(client, Offered, key, file, CancellationToken.None);

            async Task RejectAsync(string reason, bool getsApk)
            {
                int before = handler.ApkRequests;
                try
                {
                    await DownloadAsync();
                    throw new InvalidOperationException(reason + " was accepted.");
                }
                catch (Exception error) when (error is InvalidDataException or HttpRequestException) { }

                if (handler.ApkRequests != before + (getsApk ? 1 : 0) ||
                    (!getsApk && File.Exists(file)) ||
                    (File.Exists(file) && new FileInfo(file).Length > apk.Length))
                    throw new InvalidOperationException(reason + " reached the wrong stage.");
                File.Delete(file);
            }

            void SetMetadata(string version = "1.3.2", long? size = null)
            {
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    schema = 1, product = "StreamSift", platform = "android", version,
                    size = size ?? apk.Length, sha256 = Convert.ToHexString(SHA256.HashData(apk))
                });
                assets[Name + ".json"] = bytes;
                assets[Name + ".json.sig"] = Encoding.UTF8.GetBytes(Convert.ToBase64String(
                    rsa.SignData(bytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)));
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    private sealed class ReleaseAssets(Dictionary<string, byte[]> assets) : HttpMessageHandler
    {
        internal int ApkRequests { get; private set; }
        internal Uri? ApkRedirect { get; set; }
        internal bool Chunked { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var address = request.RequestUri!;
            if (address.IdnHost == "release-assets.githubusercontent.com" && address == ApkRedirect)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(assets[Name]) });
            if (!address.AbsoluteUri.StartsWith(ReleasePath, StringComparison.Ordinal))
                throw new InvalidOperationException("The updater contacted an unexpected URL.");
            string asset = address.Segments[^1];
            if (asset == Name)
            {
                ApkRequests++;
                if (ApkRedirect != null)
                {
                    var redirect = new HttpResponseMessage(HttpStatusCode.Redirect);
                    redirect.Headers.Location = ApkRedirect;
                    return Task.FromResult(redirect);
                }
            }
            return Task.FromResult(assets.TryGetValue(asset, out var bytes)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = Chunked && asset == Name ? new StreamContent(new NonSeekableStream(bytes)) : new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
