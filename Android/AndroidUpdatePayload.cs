using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace StreamSift.Mobile;

internal static class AndroidUpdatePayload
{
    private const int MaximumAssetRedirects = 4;
    private const int MaximumMetadataBytes = 8192;
    private const int MaximumSignatureBytes = 2048;
    private const long MaximumApkBytes = 128L * 1024 * 1024;

    internal static async Task DownloadApkAsync(HttpClient client, Version version, string publicKey,
        string destination, CancellationToken token)
    {
        byte[] metadata;
        using (var response = await OpenAssetAsync(client, version, ".json", token).ConfigureAwait(false))
        {
            await response.Content.LoadIntoBufferAsync(MaximumMetadataBytes, token).ConfigureAwait(false);
            metadata = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
        }
        string signature;
        using (var response = await OpenAssetAsync(client, version, ".json.sig", token).ConfigureAwait(false))
        {
            await response.Content.LoadIntoBufferAsync(MaximumSignatureBytes, token).ConfigureAwait(false);
            signature = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
        }
        var (size, digest) = VerifyMetadata(metadata, signature, publicKey, version);

        using var apk = await OpenAssetAsync(client, version, "", token).ConfigureAwait(false);
        if (apk.Content.Headers.ContentLength is long length && length != size)
            throw new InvalidDataException("The update does not match its signed size.");
        await using var source = await apk.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 65536, useAsync: true);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[65536];
        long remaining = size;
        while (true)
        {
            int read = await source.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (read == 0) break;
            if (read > remaining)
                throw new InvalidDataException("The update exceeds its signed size.");
            remaining -= read;
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), token).ConfigureAwait(false);
        }
        if (remaining != 0 || !CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), digest))
            throw new InvalidDataException("The update does not match its signed size or hash.");
    }

    private static async Task<HttpResponseMessage> OpenAssetAsync(HttpClient client, Version version,
        string suffix, CancellationToken token)
    {
        var initial = new Uri(
            AndroidReleaseCheck.AssetUrl(version, suffix));
        var address = initial;
        for (int hop = 0; hop <= MaximumAssetRedirects; hop++)
        {
            if (address.AbsoluteUri != initial.AbsoluteUri && (address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort ||
                address.UserInfo.Length != 0 || address.Fragment.Length != 0 ||
                address.IdnHost != "release-assets.githubusercontent.com" ||
                !address.AbsolutePath.StartsWith("/github-production-release-asset/", StringComparison.Ordinal)))
                throw new InvalidDataException("The update redirected to an unexpected address.");

            var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, token)
                .ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                    response.EnsureSuccessStatusCode();
                if (response.Headers.Location is not { } location ||
                    !Uri.TryCreate(address, location, out var redirect))
                    throw new InvalidDataException("The update redirect is invalid.");
                address = redirect;
            }
        }
        throw new InvalidDataException("The update exceeded the redirect limit.");
    }

    private static (long Size, byte[] Digest) VerifyMetadata(byte[] metadata, string signature, string publicKey,
        Version version)
    {
        try
        {
            using var rsa = RSA.Create();
            rsa.FromXmlString(publicKey);
            var signed = Convert.FromBase64String(signature);
            if (signed.Length != rsa.KeySize / 8 ||
                !rsa.VerifyData(metadata, signed, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))
                throw new InvalidDataException("The update metadata signature is invalid.");

            using var document = JsonDocument.Parse(metadata, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 4 });
            var json = document.RootElement;
            if (json.ValueKind != JsonValueKind.Object ||
                !json.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number ||
                !schema.TryGetInt32(out int schemaVersion) || schemaVersion != 1 ||
                !Matches("product", "StreamSift") || !Matches("platform", "android") ||
                !Matches("version", version.ToString(3)) ||
                !json.TryGetProperty("size", out var length) || length.ValueKind != JsonValueKind.Number ||
                !length.TryGetInt64(out long size) || size is <= 0 or > MaximumApkBytes ||
                !json.TryGetProperty("sha256", out var hash) || hash.ValueKind != JsonValueKind.String ||
                hash.GetString() is not { Length: 64 } digest)
                throw new InvalidDataException("The signed update metadata does not match the Android release.");
            return (size, Convert.FromHexString(digest));

            bool Matches(string key, string value) =>
                json.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String && field.GetString() == value;
        }
        catch (Exception error) when (error is FormatException or JsonException or CryptographicException)
        {
            throw new InvalidDataException("The update signature or metadata could not be read.", error);
        }
    }
}
