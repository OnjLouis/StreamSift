#if !STREAMSIFT_WINDOWS7
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace StreamSift;

internal enum FmdxGuestAccess { Unknown, Allowed, Denied }

internal static class FmdxTuner
{
    internal const decimal MinimumFm = 64m, MaximumFm = 108m;
    internal const int DefaultStepKHz = 100;
    internal const string PlayToTune = "Play this receiver to tune it.";
    private const int AcknowledgementChecks = 6;

    internal static TimeSpan FrequencyRefreshInterval { get; } = TimeSpan.FromSeconds(1);

    internal static async Task<(decimal Frequency, string? StationName)?> ReadLiveStateAsync(
        HttpClient client, FmdxReceiver receiver, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        request.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var json = await ReadStateAsync(client, receiver, request.Token).ConfigureAwait(false);
            var state = json.RootElement;
            decimal frequency = ReadFrequency(state);
            if (frequency is < MinimumFm or > MaximumFm) return null;
            string? station = state.TryGetProperty("ps", out var ps) && ps.ValueKind == JsonValueKind.String
                ? new string(ps.GetString()!.Where(character => !char.IsControl(character)).Take(64).ToArray()).Trim()
                : null;
            return (Math.Round(frequency, 3), string.IsNullOrEmpty(station) ? null : station);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException or JsonException)
        {
            return null;
        }
    }

    internal static bool TryFrequency(string input, out decimal mhz)
    {
        const NumberStyles style = NumberStyles.AllowDecimalPoint;
        input = input.Trim();
        return (decimal.TryParse(input, style, CultureInfo.CurrentCulture, out mhz) ||
            decimal.TryParse(input, style, CultureInfo.InvariantCulture, out mhz)) &&
            mhz is >= MinimumFm and <= MaximumFm && mhz * 1000 == decimal.Truncate(mhz * 1000);
    }

    internal static string TuneCommand(decimal mhz) => "T" + (mhz * 1000).ToString("0", CultureInfo.InvariantCulture);

    internal static async Task<decimal> CurrentAsync(HttpClient client, FmdxReceiver receiver, CancellationToken token)
    {
        using var json = await ReadStateAsync(client, receiver, token).ConfigureAwait(false);
        return ReadFrequency(json.RootElement);
    }

    private static decimal ReadFrequency(JsonElement state)
    {
        if (state.ValueKind == JsonValueKind.Object &&
            state.TryGetProperty("freq", out var field) &&
            (field.ValueKind is JsonValueKind.String or JsonValueKind.Number) &&
            decimal.TryParse(field.ToString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var mhz))
            return mhz;

        throw new InvalidDataException("The receiver did not report its current frequency.");
    }

    internal static async Task<string?> TitleAsync(HttpClient client, FmdxReceiver receiver, CancellationToken token)
    {
        using var json = await ReadStateAsync(client, receiver, token).ConfigureAwait(false);
        var state = json.RootElement;
        if (state.ValueKind != JsonValueKind.Object) return null;
        string station = ReadText("ps");
        string radioText = ReadText("rt");
        if (radioText.Length == 0) return station.Length == 0 ? null : station;
        return station.Length == 0 || radioText.StartsWith(station, StringComparison.OrdinalIgnoreCase)
            ? radioText : $"{station} — {radioText}";

        string ReadText(string key) => state.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()!.Trim() : "";
    }

    private static async Task<JsonDocument> ReadStateAsync(HttpClient client, FmdxReceiver receiver, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(receiver.Address, "api"));
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var data = await FmdxCatalogue.ReadDocumentAsync(response, "application/json", token).ConfigureAwait(false);
        return JsonDocument.Parse(data);
    }

    internal static async Task EnsureTuningAllowedAsync(HttpClient client, FmdxReceiver receiver, CancellationToken token)
    {
        var page = await FmdxAudio.ReadPlayerPageAsync(client, receiver, token).ConfigureAwait(false);
        if (!AllowsGuestTuning(page))
            throw new InvalidDataException("This receiver does not allow guest tuning.");
    }

    private static bool AllowsGuestTuning(AngleSharp.Dom.IDocument page) =>
        page.QuerySelector(".tuner-status") == null &&
        page.QuerySelector("input#commandinput:not([disabled]):not([readonly])") != null;

    internal static async Task<FmdxGuestAccess> ReadGuestAccessAsync(HttpClient client, FmdxReceiver receiver, CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token);
        request.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var page = await FmdxAudio.ReadPlayerPageAsync(client, receiver, request.Token).ConfigureAwait(false);
            return AllowsGuestTuning(page) ? FmdxGuestAccess.Allowed : FmdxGuestAccess.Denied;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return FmdxGuestAccess.Unknown; }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException)
        {
            return FmdxGuestAccess.Unknown;
        }
    }

    internal static async Task<bool> TuneAsync(HttpClient client, FmdxReceiver receiver, decimal mhz,
        Func<bool> isPlaying, CancellationToken token)
    {
        if (!isPlaying()) throw new InvalidDataException(PlayToTune);
        // Recheck the published guest controls just before sending a single frequency change.
        await EnsureTuningAllowedAsync(client, receiver, token).ConfigureAwait(false);
        if (await CurrentAsync(client, receiver, token).ConfigureAwait(false) == mhz) return true;
        using var transport = PublicNetwork.CreateWebSocketInvoker();
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Origin", receiver.Address.GetLeftPart(UriPartial.Authority));
        await socket.ConnectAsync(FmdxAudio.SocketAddress(receiver, "text"), transport, token).ConfigureAwait(false);
        if (!isPlaying()) throw new InvalidDataException(PlayToTune);
        token.ThrowIfCancellationRequested();
        await socket.SendAsync(Encoding.ASCII.GetBytes(TuneCommand(mhz)).AsMemory(),
            WebSocketMessageType.Text, true, token).ConfigureAwait(false);
        for (int attempt = 0; attempt < AcknowledgementChecks; attempt++)
        {
            await Task.Delay(350, token).ConfigureAwait(false);
            if (await CurrentAsync(client, receiver, token).ConfigureAwait(false) == mhz) return true;
        }
        return false;
    }
}
#endif
