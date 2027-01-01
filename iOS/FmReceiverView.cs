namespace StreamSift.Mobile;

internal enum FmReceiverOrder { Name, NameDescending, Country, City, GuestTuning }

internal readonly record struct FmReceiverView(string? Country, FmdxGuestAccess? Access, FmReceiverOrder Order,
    string? Provider = null, bool HideShared = false, string? Band = null, bool ShowOffline = false)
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

    internal static readonly (string? Value, string Label)[] ProviderChoices =
        [(null, "All receiver types"), ("FM-DX", "FM-DX"), ("DAB", "DAB"), ("DAB+", "DAB+"), ("KiwiSDR", "KiwiSDR"), ("FlyDog", "FlyDog"), ("UberSDR", "UberSDR"), ("PhantomSDR", "PhantomSDR"), ("Web-888", "Web-888"), (OpenWebRxPage.Provider, OpenWebRxPage.Provider)];

    internal string? ActiveDescription(IEnumerable<FmdxReceiver> catalogue)
    {
        var labels = new List<string>();
        if (Provider != null) labels.Add(Provider);
        if (ShowOffline) labels.Add("Offline receivers included");
        if (HideShared) labels.Add("Shared tuners hidden");
        if (Band != null) labels.Add(Band);
        if (Country is { } country)
            labels.Add(catalogue.FirstOrDefault(row => row.Country == country) is { } match ? CountryName(match) : country);
        if (Access != null) labels.Add(Access switch
        {
            FmdxGuestAccess.Allowed => "Allows guest tuning",
            FmdxGuestAccess.Denied => "Does not allow guest tuning",
            _ => "Tuning access unknown"
        });
        if (Order != FmReceiverOrder.Name) labels.Add(Order switch
        {
            FmReceiverOrder.NameDescending => "Name Z to A",
            FmReceiverOrder.Country => "Country A to Z",
            FmReceiverOrder.City => "City A to Z",
            _ => "Guest tuning allowed first"
        });
        return labels.Count == 0 ? null : string.Join(". ", labels);
    }

    internal static string CountryName(FmdxReceiver row) =>
        row.CountryName.Length > 0 ? row.CountryName : row.Country.Length > 0 ? row.Country : "Country not listed";

    internal static (string Code, string Name)[] Countries(IEnumerable<FmdxReceiver> catalogue) =>
        catalogue.GroupBy(row => row.Country).Select(group => (group.Key, CountryName(group.First())))
            .OrderBy(country => country.Item2, NameComparer).ToArray();
}
