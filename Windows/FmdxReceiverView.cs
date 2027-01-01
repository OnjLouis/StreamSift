namespace StreamSift;

internal enum FmReceiverOrder { Name, NameDescending, Country, City, GuestTuning }

internal sealed record FmPickerState(string Query, FmReceiverView View, Uri? Selected)
{
    internal static FmPickerState Empty { get; } = new("", default, null);

    internal static int Selection(FmdxReceiver[] matches, Uri? preferred, Uri? fallback = null)
    {
        int index = Array.FindIndex(matches, receiver => receiver.Address == preferred);
        return index >= 0 ? index : Array.FindIndex(matches, receiver => receiver.Address == fallback);
    }
}

internal readonly record struct FmReceiverView(string? Country, FmdxGuestAccess? Access, FmReceiverOrder Order, string? Provider = null, bool HideShared = false, string? Band = null, bool ShowOffline = false)
{
    internal static readonly string[] Bands = ["All bands", "Airband", "PMR446", "GMRS"];
    private static readonly StringComparer NameComparer = StringComparer.CurrentCultureIgnoreCase;

    internal IEnumerable<FmdxReceiver> MatchesLocation(IEnumerable<FmdxReceiver> catalogue, string query)
    {
        string? country = Country;
        string? provider = Provider;
        bool hideShared = HideShared;
        string? band = Band;
        bool includeOffline = ShowOffline;
        return catalogue.Where(row => (includeOffline || !row.Offline) && (country == null || row.Country == country) &&
            (provider == null || row.Provider == provider) && (!hideShared || !row.SharedTuner) &&
            (band == null || row.Coverage.Contains(band, StringComparison.Ordinal)) && row.Matches(query));
    }

    internal FmdxReceiver[] Apply(IEnumerable<FmdxReceiver> catalogue, string query, Func<FmdxReceiver, FmdxGuestAccess> access)
    {
        var requested = Access;
        var matching = MatchesLocation(catalogue, query).Where(row => requested == null || access(row) == requested);
        var ordered = Order switch
        {
            FmReceiverOrder.NameDescending => matching.OrderByDescending(row => row.Name, NameComparer),
            FmReceiverOrder.Country => matching.OrderBy(CountryName, NameComparer).ThenBy(row => row.Name, NameComparer),
            FmReceiverOrder.City => matching.OrderBy(row => row.City, NameComparer).ThenBy(row => row.Name, NameComparer),
            FmReceiverOrder.GuestTuning => matching.OrderBy(row => access(row) switch
            {
                FmdxGuestAccess.Allowed => 0,
                FmdxGuestAccess.Denied => 1,
                _ => 2
            }).ThenBy(row => row.Name, NameComparer),
            _ => matching.OrderBy(row => row.Name, NameComparer)
        };
        return ordered.ToArray();
    }

    internal static string CountryName(FmdxReceiver row) =>
        row.CountryName.Length > 0 ? row.CountryName : row.Country.Length > 0 ? row.Country : "Country not listed";

    internal static (string Code, string Name)[] Countries(IEnumerable<FmdxReceiver> catalogue) =>
        catalogue.GroupBy(row => row.Country).Select(group => (group.Key, CountryName(group.First())))
            .OrderBy(country => country.Item2, NameComparer).ToArray();

    internal static string[] Providers(IEnumerable<FmdxReceiver> catalogue) =>
        catalogue.Select(row => row.Provider).Append(OpenWebRxPage.Provider).Distinct().OrderBy(name => name, NameComparer).ToArray();
}

internal sealed class FmdxGuestChecks
{
    private const int BatchSize = 36, Concurrency = 4;
    private readonly Dictionary<Uri, (FmdxGuestAccess Access, DateTimeOffset Expires)> results = [];
    private readonly HashSet<Uri> checking = [];

    private bool IsCached(FmdxReceiver receiver, out FmdxGuestAccess access)
    {
        if (results.TryGetValue(receiver.Address, out var found) && found.Expires > DateTimeOffset.UtcNow)
        {
            access = found.Access;
            return true;
        }
        access = FmdxGuestAccess.Unknown;
        return false;
    }

    internal FmdxGuestAccess Access(FmdxReceiver receiver)
    {
        if (receiver.IsDab) return FmdxGuestAccess.Denied;
        if (receiver.HasSessionTuning) return FmdxGuestAccess.Allowed;
        IsCached(receiver, out var access);
        return access;
    }

    internal bool CanTune(FmdxReceiver receiver) => Access(receiver) != FmdxGuestAccess.Denied && !checking.Contains(receiver.Address);

    internal async Task CheckAsync(HttpClient client, FmdxReceiver receiver, CancellationToken token, Action changed)
    {
        if (receiver.IsDab || receiver.HasSessionTuning || IsCached(receiver, out _) || !checking.Add(receiver.Address)) return;
        try
        {
            var result = await FmdxTuner.ReadGuestAccessAsync(client, receiver, token);
            results[receiver.Address] = (result, DateTimeOffset.UtcNow.AddMinutes(result == FmdxGuestAccess.Unknown ? 1 : 15));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        finally { checking.Remove(receiver.Address); }
        changed();
    }

    internal async Task<int> CheckAsync(HttpClient client, IEnumerable<FmdxReceiver> receivers,
        CancellationToken token, Action changed)
    {
        var pending = receivers.Where(row => !row.IsDab && !row.HasSessionTuning && !IsCached(row, out _) && !checking.Contains(row.Address)).Take(BatchSize).ToArray();
        foreach (var chunk in pending.Chunk(Concurrency))
        {
            if (token.IsCancellationRequested) break;
            await Task.WhenAll(chunk.Select(row => CheckAsync(client, row, token, changed)));
        }
        return pending.Length;
    }
}
