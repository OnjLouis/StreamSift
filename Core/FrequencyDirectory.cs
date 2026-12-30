using System.Globalization;

namespace StreamSift;

public sealed class FrequencyEntry
{
    private readonly string[] fields;
    internal string Source { get; }
    private readonly FrequencyEntry[]? listings;

    private FrequencyEntry(FrequencyEntry[] matches) : this(matches[0].fields, matches[0].Source)
    {
        listings = matches;
        Label = $"Multiple listings ({matches.Length}), {Dial:0.######} MHz {Mode}";
    }

    internal static FrequencyEntry Group(IGrouping<string, FrequencyEntry> group)
    {
        var matches = group.ToArray();
        return matches.Length == 1 ? matches[0] : new FrequencyEntry(matches);
    }
    internal FrequencyEntry(string[] data, string source)
    {
        Source = source;
        fields = data;
        Dial = int.Parse(data[0], CultureInfo.InvariantCulture) / 1000000m;
        Assigned = int.Parse(data[1], CultureInfo.InvariantCulture) / 1000000m;
        Key = $"{data[0]}-{Mode}";
        var time = data[7];
        if (time.Length == 9)
        {
            start = int.Parse(time[..4], CultureInfo.InvariantCulture);
            end = int.Parse(time[5..], CultureInfo.InvariantCulture);
            from = int.Parse(data[9], CultureInfo.InvariantCulture);
            until = int.Parse(data[10], CultureInfo.InvariantCulture);
        }
        string schedule = time.Length == 9 ? $"{data[11]} {time[..2]}:{time[2..4]}–{time[5..7]}:{time[7..]} UTC" : data[11];
        Label = string.Join(", ", new[] { Name, $"{Dial:0.######} MHz {Mode}", data[5], data[6], schedule }.Where(t => t.Length > 0));
        Search = FormattableString.Invariant($" {Name} {Dial:0.######} {Assigned:0.######} {Dial*1000:0.###} {Assigned*1000:0.###} {Mode} {Category} {data[5]} {data[6]} {data[12]} {data[13]} {data[14]}");
    }

    private readonly int start, end, from, until;
    public decimal Dial { get; }
    public decimal Assigned { get; }
    public string Mode => fields[2];
    public string Category => fields[3];
    public string Name => fields[4];
    public string Country => fields[5];
    public string Key { get; }
    public string Label { get; }
    internal string Search { get; }
    public override string ToString() => Label;

    public bool Scheduled(DateTimeOffset now)
    {
        var utc = now.UtcDateTime;
        int clock = utc.Hour * 100 + utc.Minute;
        if (end < start && clock < end) utc = utc.AddDays(-1);
        else if (clock < start || (start <= end && clock >= end)) return false;
        int date = utc.Year * 10000 + utc.Month * 100 + utc.Day;
        return date >= from && date <= until && fields[8].Contains((char)('1' + ((int)utc.DayOfWeek + 6) % 7));
    }

    public string Details
    {
        get
        {
            if (listings != null)
                return string.Join(Environment.NewLine + Environment.NewLine, listings.Select(row =>
                    (row.Label + ". " + row.Category + ". " + row.fields[12]).TrimEnd()));
            var others = FrequencyDirectory.Entries.Where(x => x.Name == Name && x.Dial != Dial)
                .Select(x => x.Dial).Distinct().Take(6).Select(x => x.ToString("0.######")).ToArray();
            var state = Scheduled(DateTimeOffset.UtcNow) ? "Scheduled now." :
                fields[8].Length == 0 ? "Activity varies." : "Outside the listed schedule.";
            return string.Join(" ", new[] { Category + ".", state, fields[12],
                Assigned == Dial ? "" : $"Assigned {Assigned:0.######} MHz.",
                others.Length == 0 ? "" : $"Also on {string.Join(", ", others)} MHz.",
                from == 0 ? "" :  $"{Source}, {from:0000-00-00} to {until:0000-00-00}." }.Where(x => x.Length != 0));
        }
    }
}

public sealed class ScheduleTitle
{
    private (decimal Dial, string Mode, long Minute)? last;
    private string? title;

    public string? Read(decimal dial, string mode)
    {
        var now = DateTimeOffset.UtcNow;
        var key = (dial, mode, now.ToUnixTimeSeconds() / 60);
        if (key != last)
        {
            last = key;
            title = FrequencyDirectory.ScheduledTitle(dial, mode, now);
        }
        return title;
    }
}

public static class FrequencyDirectory
{
    public const string Hint = "Search by station, country, language, mode, kHz or MHz. Try 7-8 for a range in MHz.";
    public static readonly string[] Orders = ["Frequency", "Station", "Country", "Mode"];
    internal static volatile FrequencyEntry[] Entries = ScheduleUpdates.ReadSaved() ?? Load();
    private static int generation;
    public static int Generation => Volatile.Read(ref generation);
    internal static void Replace(FrequencyEntry[] entries)
    {
        Entries = entries;
        Interlocked.Increment(ref generation);
    }
    public static string? ScheduledTitle(decimal dial, string mode, DateTimeOffset now)
    {
        mode = mode switch
        {
            "AMN" or "AMW" or "SAM" or "SAL" or "SAU" or "SAS" or "QAM" => "AM",
            "LSN" => "LSB", "USN" => "USB", "CWN" => "CW", "NBFM" or "NNFM" => "NFM",
            _ => mode
        };
        var names = Entries.Where(row => row.Dial == dial && row.Mode == mode && row.Scheduled(now))
            .Select(row => row.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0) return null;
        var stations = string.Join(" / ", names.Take(2)) + (names.Length > 2 ? $" and {names.Length - 2} more" : "");
        return $"Scheduled: {stations} · {dial:0.######} MHz {mode}";
    }

    public static void CheckForUpdates()
    {
        _ = Entries;
        ScheduleUpdates.Check();
    }
    public static Task<string> RefreshAsync()
    {
        _ = Entries;
        return ScheduleUpdates.RefreshAsync();
    }

    public static string Source => Entries.FirstOrDefault()?.Source ?? "EiBi";
    public static readonly string[] Categories = ["All types", .. Entries.Select(x => x.Category).Distinct().OrderBy(x => x)];
    private static readonly string StarPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "StreamSift", "FrequencyFavourites.txt");
    private static readonly HashSet<string> stars = ReadStars();

    private static FrequencyEntry[] Load()
    {
        using var stream = typeof(FrequencyDirectory).Assembly.GetManifestResourceStream("StreamSift.Frequencies.tsv")!;
        return Parse(stream);
    }

    internal static FrequencyEntry[] Parse(Stream stream)
    {
        using var reader = new StreamReader(stream);
        var parts = reader.ReadLine()?.Split('|');
        if (parts == null || parts.Length < 2 || parts[0].Trim() != "# StreamSift 1") throw new InvalidDataException();
        var source = parts[1].Trim();
        var rows = new List<FrequencyEntry>();
        while (reader.ReadLine() is { } line)
            if (!line.StartsWith('#') && line.Split('\t') is { Length: 15 } data) rows.Add(new(data, source));
        return rows.ToArray();
    }

    public static string? ReceiverCountry(params string[] locations)
    {
        var names = Entries.Select(row => row.Country).Where(name => name.Length > 0).Distinct()
            .OrderByDescending(name => name.Length).ToArray();
        foreach (var location in locations)
        {
            var place = new string(location.Select(c => char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : ' ').ToArray()).Trim();
            if (place.Length == 0) continue;
            var country = names.FirstOrDefault(name => place == name.ToUpperInvariant() ||
                place.EndsWith(" " + name, StringComparison.OrdinalIgnoreCase));
            if (country != null) return country;
            var alias = place.Split(' ')[^1] switch
            {
                "GB" or "UK" or "ENGLAND" or "SCOTLAND" or "WALES" => "United Kingdom",
                "USA" or "US" => "United States",
                "DE" or "DEUTSCHLAND" => "Germany",
                "NL" or "NETHERLANDS" or "NEDERLAND" => "The Netherlands",
                "BR" or "BRAZIL" => "Brasil",
                "CZ" or "CZECHIA" => "Czech Republic",
                "TAIWAN" => "Taiwan *",
                "NZ" => "New Zealand",
                "AU" => "Australia",
                _ => null
            };
            if (alias != null && names.Contains(alias)) return alias;
        }
        return null;
    }

    private static readonly string OptionFolder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "StreamSift");
    public static bool ReceiverCountryOnly
    {
        get => LocalOnly(OptionFolder);
        set => SaveLocalOnly(OptionFolder, value);
    }

    public static bool CompactView
    {
        get => CompactEnabled(OptionFolder);
        set => SaveCompact(OptionFolder, value);
    }
    public static bool CompactEnabled(string folder) => ReadOption(folder, "CompactFrequencies.txt", true);
    public static bool SaveCompact(string folder, bool enabled) => SaveOption(folder, "CompactFrequencies.txt", enabled);

    public static bool BrowseEnabled(string folder) => ReadOption(folder, "TuneAsIBrowse.txt", false);
    public static bool SaveBrowse(string folder, bool enabled) => SaveOption(folder, "TuneAsIBrowse.txt", enabled);
    public static bool LocalOnly(string folder) => ReadOption(folder, "ReceiverCountryOnly.txt", true);
    public static bool SaveLocalOnly(string folder, bool enabled) => SaveOption(folder, "ReceiverCountryOnly.txt", enabled);

    public static (int Category, int Order, bool Scheduled, bool Favourites) ReadFilters(string? folder = null)
    {
        try
        {
            var lines = File.ReadLines(Path.Combine(folder ?? OptionFolder, "FrequencyFilters.txt")).Take(4).ToArray();
            if (lines.Length != 4) return default;
            return (Math.Max(0, Array.IndexOf(Categories, lines[0])), Math.Max(0, Array.IndexOf(Orders, lines[1])),
                lines[2] == "1", lines[3] == "1");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return default; }
    }

    public static bool SaveFilters(int category, int order, bool scheduled, bool favourites, string? folder = null)
    {
        if ((uint)category >= Categories.Length || (uint)order >= Orders.Length) return false;
        folder ??= OptionFolder;
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllLines(Path.Combine(folder, "FrequencyFilters.txt"),
                new[] { Categories[category], Orders[order], scheduled ? "1" : "0", favourites ? "1" : "0" });
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool ReadOption(string folder, string name, bool fallback)
    {
        try { return File.ReadAllText(Path.Combine(folder, name)).Trim() == "1"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return fallback; }
    }

    private static bool SaveOption(string folder, string name, bool enabled)
    {
        try
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, name), enabled ? "1" : "0");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private static HashSet<string> ReadStars()
    {
        try { if (File.Exists(StarPath)) return File.ReadLines(StarPath).Take(10000).ToHashSet(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return [];
    }

    public static bool IsFavourite(FrequencyEntry entry) => stars.Contains(entry.Key);

    public static bool Toggle(FrequencyEntry entry)
    {
        var next = new HashSet<string>(stars);
        if (!next.Add(entry.Key)) next.Remove(entry.Key);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(StarPath)!);
            File.WriteAllLines(StarPath + ".tmp", next);
            File.Move(StarPath + ".tmp", StarPath, true);
            stars.Clear();
            stars.UnionWith(next);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public static int CurrentIndex(FrequencyEntry[] rows, decimal frequency, string mode, DateTimeOffset? at = null)
    {
        var now = at ?? DateTimeOffset.UtcNow;
        int best = -1, score = -1;
        for (int i = 0; i < rows.Length; i++)
        {
            var row = rows[i];
            if (row.Dial != frequency && row.Assigned != frequency) continue;
            int rank = (row.Dial == frequency ? 4 : 0) + (row.Mode == mode ? 2 : 0) + (row.Scheduled(now) ? 1 : 0);
            if (rank <= score) continue;
            best = i;
            score = rank;
        }
        return best;
    }

    public static string Identify(decimal mhz)
    {
        var now = DateTimeOffset.UtcNow;
        var hits = Entries.Where(x => (x.Dial == mhz || x.Assigned == mhz) && x.Scheduled(now))
            .Select(x => $"{x.Name} ({x.Dial:0.######} {x.Mode})").Distinct().Take(3).ToArray();
        return hits.Length == 0 ? "" : " Scheduled here: " + string.Join(", ", hits) + ".";
    }

    public static FrequencyEntry[] Find(decimal minimum, decimal maximum, IEnumerable<string> modes,
        string query, int category, int order, bool nowOnly, bool starred, DateTimeOffset? at = null, string? country = null, bool compact = false)
    {
        var supported = modes.ToHashSet();
        var terms = new List<string>();
        decimal lo = 0, hi = decimal.MaxValue;
        foreach (var part in query.Replace(',', '.').Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Split('-') is [var a, var b] && decimal.TryParse(a, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var start)
                && decimal.TryParse(b, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var end))
                (lo, hi) = (start, end);
            else if (part.Contains('.') && decimal.TryParse(part, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var number))
                terms.Add(" " + number.ToString("0.######", CultureInfo.InvariantCulture));
            else if (part.All(char.IsDigit)) terms.Add(" " + part);
            else terms.Add(part);
        }
        var now = at ?? DateTimeOffset.UtcNow;
        var results = Entries.Where(x => x.Dial >= minimum && x.Dial <= maximum && supported.Contains(x.Mode)
            && ((x.Dial >= lo && x.Dial <= hi) || (x.Assigned >= lo && x.Assigned <= hi))
            && (country == null || x.Country == country)
            && (category == 0 || x.Category == Categories[category]) && (!starred || IsFavourite(x))
            && (!nowOnly || x.Scheduled(now)) && terms.All(term => x.Search.Contains(term, StringComparison.OrdinalIgnoreCase)));
        var ordered = order switch
        {
            1 => results.OrderBy(x => x.Name),
            2 => results.OrderBy(x => x.Country),
            3 => results.OrderBy(x => x.Mode),
            _ => results
        };
        return compact ? ordered.GroupBy(row => row.Key).Select(FrequencyEntry.Group).ToArray() : ordered.ToArray();
    }
}
