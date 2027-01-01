using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace StreamSift;

internal enum FmdxGuestAccess { Unknown, Allowed, Denied }
internal readonly record struct FmdxLiveState(decimal Frequency, string? StationName, bool? ForcedMono,
    decimal? SignalLevel = null);

internal static class FmdxTuner
{
    internal const decimal MinimumFm = 64m, MaximumFm = 108m;
    internal const int DefaultStepKHz = 100;
    internal const string PlayToTune = "Play this receiver to tune it.";
    private const int AcknowledgementChecks = 6;

    internal static TimeSpan FrequencyRefreshInterval { get; } = TimeSpan.FromSeconds(1);

    internal static async Task<FmdxLiveState?> ReadLiveStateAsync(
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
            string? station = RadioTitle(state);
            decimal? signal = state.TryGetProperty("sig", out var level) &&
                level.ValueKind is JsonValueKind.Number or JsonValueKind.String &&
                decimal.TryParse(level.ToString(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign,
                    CultureInfo.InvariantCulture, out var value) && value is >= -200 and <= 200 ? value : null;
            return new FmdxLiveState(Math.Round(frequency, 3), string.IsNullOrEmpty(station) ? null : station,
                ReadForcedMono(state), signal);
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

    private static bool? ReadForcedMono(JsonElement state) =>
        state.ValueKind == JsonValueKind.Object && state.TryGetProperty("stForced", out var mode) ? mode.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String or JsonValueKind.Number when mode.ToString() == "1" => true,
            JsonValueKind.String or JsonValueKind.Number when mode.ToString() == "0" => false,
            _ => null
        } : null;

    private static async Task<bool?> ReadForcedMonoAsync(HttpClient client, FmdxReceiver receiver, CancellationToken token)
    {
        using var json = await ReadStateAsync(client, receiver, token).ConfigureAwait(false);
        return ReadForcedMono(json.RootElement);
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
        return RadioTitle(json.RootElement);
    }

    internal static string? RadioTitle(JsonElement state)
    {
        string station = Field(state, "ps");
        string radioText = Field(state, "rt");
        if (radioText.Length == 0)
        {
            string flag = Field(state, "rt_flag").ToLowerInvariant();
            string first = Field(state, "rt0"), second = Field(state, "rt1");
            radioText = flag switch
            {
                "1" or "true" => second,
                "0" or "false" => first,
                _ => first.Length > 0 ? first : second
            };
        }
        if (radioText.Length == 0) return station.Length == 0 ? null : station;
        return station.Length == 0 || radioText.StartsWith(station, StringComparison.OrdinalIgnoreCase)
            ? radioText : $"{station} — {radioText}";
    }

    private static string Field(JsonElement data, string key)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(key, out var field) ||
            field.ValueKind is JsonValueKind.Null or JsonValueKind.Array or JsonValueKind.Object) return "";
        return new string(field.ToString().Take(256).Where(c => !char.IsControl(c)).ToArray()).Trim();
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Uri, (DateTimeOffset Time, string Text)> reports = new();

    internal static string? RecentReport(Uri address) =>
        reports.TryGetValue(address, out var report) && DateTimeOffset.UtcNow - report.Time < TimeSpan.FromSeconds(30)
            ? report.Text : null;

    internal static string? Transmitter(JsonElement state)
    {
        if (state.ValueKind != JsonValueKind.Object || !state.TryGetProperty("txInfo", out var tx)) return null;
        var parts = new List<string>();
        foreach (var (key, unit) in new[] { ("tx", ""), ("city", ""), ("itu", ""), ("dist", " km"),
            ("azi", "°"), ("erp", " kW"), ("pol", " polarisation") })
        {
            var value = Field(tx, key);
            if (value.Length > 0) parts.Add(value + unit);
        }
        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    private sealed record Reading(Uri Address, decimal Frequency, long Time);
    private static volatile Reading? latest;

    internal static decimal RecentFrequency(Uri address) =>
        latest is { } reading && reading.Address == address && Environment.TickCount64 - reading.Time < 15000
            ? reading.Frequency : 0;

    private static async Task<JsonDocument> ReadStateAsync(HttpClient client, FmdxReceiver receiver, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(receiver.Address, "api"));
        request.Headers.CacheControl = new() { NoCache = true };
        using var scoped = receiver.Local ? PublicNetwork.CreateLocalClient(receiver.Address) : null;
        using var response = await (scoped ?? client).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        var data = await FmdxCatalogue.ReadDocumentAsync(response, "application/json", token).ConfigureAwait(false);
        var json = JsonDocument.Parse(data);
        try
        {
            var frequency = ReadFrequency(json.RootElement);
            if (frequency is >= MinimumFm and <= MaximumFm)
                latest = new(receiver.Address, frequency, Environment.TickCount64);
        }
        catch (InvalidDataException) { }
        if (Transmitter(json.RootElement) is { } report)
        {
            if (reports.Count >= 128) reports.Clear();
            reports[receiver.Address] = (DateTimeOffset.UtcNow, report);
        }
        else reports.TryRemove(receiver.Address, out _);
        return json;
    }

    internal static async Task<bool> VerifyGuestControlsAsync(HttpClient client, FmdxReceiver receiver, CancellationToken token)
    {
        var page = await FmdxAudio.ReadPlayerPageAsync(client, receiver, token).ConfigureAwait(false);
        if (!AllowsGuestTuning(page))
            throw new InvalidDataException("This receiver does not allow guest tuning.");
        return page.QuerySelector(".stereo-container[role=button]:not([aria-disabled=true]):not([disabled])") != null;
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
        await VerifyGuestControlsAsync(client, receiver, token).ConfigureAwait(false);
        if (await CurrentAsync(client, receiver, token).ConfigureAwait(false) == mhz) return true;
        await SendCommandAsync(receiver, TuneCommand(mhz), isPlaying, token).ConfigureAwait(false);
        return await WaitForConfirmationAsync(async () =>
            await CurrentAsync(client, receiver, token).ConfigureAwait(false) == mhz, token).ConfigureAwait(false);
    }

    internal static async Task<bool> SetForcedMonoAsync(HttpClient client, FmdxReceiver receiver, bool forceMono,
        Func<bool> isPlaying, CancellationToken token, Func<string, CancellationToken, Task>? send = null)
    {
        if (!isPlaying()) throw new InvalidDataException(PlayToTune);
        if (!await VerifyGuestControlsAsync(client, receiver, token).ConfigureAwait(false) ||
            await ReadForcedMonoAsync(client, receiver, token).ConfigureAwait(false) is not bool current)
            throw new InvalidDataException("This receiver does not expose a mono control.");
        if (current == forceMono) return true;

        // The FM-DX control channel uses B1 for forced mono and B0 for automatic stereo.
        string command = forceMono ? "B1" : "B0";
        if (!isPlaying()) throw new InvalidDataException(PlayToTune);
        token.ThrowIfCancellationRequested();
        await (send?.Invoke(command, token) ?? SendCommandAsync(receiver, command, isPlaying, token)).ConfigureAwait(false);
        return await WaitForConfirmationAsync(async () =>
            await ReadForcedMonoAsync(client, receiver, token).ConfigureAwait(false) == forceMono, token).ConfigureAwait(false);
    }

    private static async Task SendCommandAsync(FmdxReceiver receiver, string command, Func<bool> isPlaying, CancellationToken token)
    {
        if (!isPlaying()) throw new InvalidDataException(PlayToTune);
        using var connection = await FmdxConnection.OpenAsync(receiver, "text", token).ConfigureAwait(false);
        if (!isPlaying()) throw new InvalidDataException(PlayToTune);
        token.ThrowIfCancellationRequested();
        await connection.Socket.SendAsync(Encoding.ASCII.GetBytes(command).AsMemory(),
            WebSocketMessageType.Text, true, token).ConfigureAwait(false);
    }

    private static async Task<bool> WaitForConfirmationAsync(Func<Task<bool>> confirmed, CancellationToken token)
    {
        for (int attempt = 0; attempt < AcknowledgementChecks; attempt++)
        {
            await Task.Delay(350, token).ConfigureAwait(false);
            if (await confirmed().ConfigureAwait(false)) return true;
        }
        return false;
    }
}
