using AndroidX.Media3.Extractor.Metadata.Id3;
using System.Net.Http.Headers;

namespace StreamSift.Mobile;

internal static class Id3TrackMetadata
{
    private const int HeaderLength = 10;
    private const int MaxTagBytes = 512 * 1024;
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(8);

    internal static async Task<TrackMetadata?> ReadAsync(Uri url, CancellationToken cancel)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        deadline.CancelAfter(ReadLimit);
        var token = deadline.Token;
        try
        {
            using var client = PublicNetwork.CreateClient();
            using var response = await PublicMediaResponse.OpenAsync(client, url, token, range: new RangeHeaderValue(0, MaxTagBytes - 1))
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            var header = new byte[HeaderLength];
            await stream.ReadExactlyAsync(header, token).ConfigureAwait(false);
            if (!header.AsSpan(0, 3).SequenceEqual("ID3"u8) || header[6..].Any(value => value > 0x7f))
                return null;
            int length = HeaderLength + (header[6] << 21 | header[7] << 14 | header[8] << 7 | header[9]);
            if (length > MaxTagBytes) return null;
            var tag = new byte[length];
            header.CopyTo(tag, 0);
            await stream.ReadExactlyAsync(tag.AsMemory(HeaderLength), token).ConfigureAwait(false);
            return Decode(tag);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or Java.Lang.Exception)
        {
            return null;
        }
    }

    private static TrackMetadata? Decode(byte[] tag)
    {
        using var decoder = new Id3Decoder();
        using var metadata = decoder.Decode(tag, tag.Length);
        if (metadata == null) return null;
        string? title = null, artist = null, album = null, comment = null;
        for (int index = 0; index < metadata.Length(); index++)
        {
            var entry = metadata.Get(index);
            if (entry is CommentFrame note && !string.IsNullOrWhiteSpace(note.Text)) comment ??= note.Text;
            if (entry is not TextInformationFrame frame) continue;
            var value = frame.Values?.Get(0)?.ToString();
            switch (frame.Id)
            {
                case "TIT2" or "TT2": title ??= value; break;
                case "TPE1" or "TP1": artist ??= value; break;
                case "TALB" or "TAL": album ??= value; break;
            }
        }
        return TrackMetadata.Create(title, artist, album, comment);
    }
}
