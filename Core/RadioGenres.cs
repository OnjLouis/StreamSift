using System.Text;
using System.Text.Json;

namespace StreamSift;

public static class RadioGenres
{
    private static readonly (string Name, string Tag)[] Genres = ReadGenres();

    public static IReadOnlyList<string> Names { get; } = Array.AsReadOnly(Genres.Select(genre => genre.Name).ToArray());

    public static string[] FilterNames(string input)
    {
        string query = input.Trim();
        var compare = System.Globalization.CultureInfo.InvariantCulture.CompareInfo;
        const System.Globalization.CompareOptions options =
            System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.IgnoreNonSpace;
        return Names.Where(name => compare.IndexOf(name, query, options) >= 0).ToArray();
    }

    internal static (string Name, string Tag)? Match(string input)
    {
        var key = GenreKey(input) switch
        {
            "dnb" or "drumbass" or "drumnbass" => "drumandbass",
            "worldmusic" => "world",
            "rnb" or "randb" or "rhythmandblues" => "rb",
            var value => value
        };
        foreach (var genre in Genres)
            if (key == GenreKey(genre.Name)) return genre;
        return null;
    }

    private static string GenreKey(string value) => SearchSequence.CompactStationKey(value.Normalize(NormalizationForm.FormD));

    private static (string Name, string Tag)[] ReadGenres()
    {
        using var resource = typeof(RadioGenres).Assembly.GetManifestResourceStream("StreamSift.RadioGenres.json")!;
        using var document = JsonDocument.Parse(resource);
        return document.RootElement.EnumerateObject().Select(item => (item.Name, item.Value.GetString()!))
            .OrderBy(genre => genre.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }
}
