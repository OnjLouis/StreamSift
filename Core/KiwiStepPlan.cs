#if NET7_0_OR_GREATER
using System.Text.Json;

namespace StreamSift;

internal sealed class KiwiStepPlan(int region, int? broadcastStep, KiwiStepPlan.Band[] bands)
{
    internal static readonly KiwiStepPlan Default = new(0, null, []);
    internal readonly record struct Band(decimal LowKHz, decimal HighKHz, int Region, decimal StepKHz);

    internal KiwiStepPlan WithMessage(string key, string value)
    {
        if (key is not ("load_cfg" or "load_dxcfg")) return this;
        try
        {
            using var json = JsonDocument.Parse(Uri.UnescapeDataString(value));
            var root = json.RootElement;
            if (key == "load_cfg" && root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("init", out var init) && init.ValueKind == JsonValueKind.Object)
            {
                int selectedRegion = Number(init, "ITU_region") is int r and >= 0 and <= 2 ? r + 1 : region;
                int? spacing = Number(init, "AM_BCB_chan") switch { 0 => 9, 1 => 10, _ => broadcastStep };
                return new(selectedRegion, spacing, bands);
            }
            if (key == "load_dxcfg" && root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("bands", out var rows) && rows.ValueKind == JsonValueKind.Array)
            {
                var configured = new List<Band>();
                foreach (var row in rows.EnumerateArray().Take(256))
                {
                    if (row.ValueKind == JsonValueKind.Object && Value(row, "min") is decimal low &&
                        Value(row, "max") is decimal high && low >= 0 && high >= low && high <= 30000 &&
                        Value(row, "chan") is decimal step && step is >= 0.001m and <= 100 &&
                        Number(row, "itu") is int itu and >= 0 and <= 3)
                        configured.Add(new(low, high, itu, step));
                }
                return new(region, broadcastStep, configured.ToArray());
            }
        }
        catch (JsonException) { }
        return this;
    }

    internal decimal StepFor(decimal frequencyMHz, KiwiMode mode)
    {
        decimal frequencyKHz = frequencyMHz * 1000;
        bool broadcastMode = mode is KiwiMode.AM or KiwiMode.AMN or KiwiMode.AMW or
            KiwiMode.SAM or KiwiMode.SAL or KiwiMode.SAU or KiwiMode.SAS or KiwiMode.QAM;
        if (broadcastMode && frequencyKHz is (>= 148.5m and <= 283.5m) or (>= 526.5m and <= 1710))
        {
            if (broadcastStep is int selected) return selected;
            return region == 2 ? 10 : 9;
        }

        var band = Array.Find(bands, candidate => (candidate.Region == 0 || candidate.Region == region) &&
            frequencyKHz >= candidate.LowKHz && frequencyKHz <= candidate.HighKHz);
        if (band.StepKHz > 0) return band.StepKHz;
        return mode is KiwiMode.LSB or KiwiMode.LSN or KiwiMode.USB or KiwiMode.USN or
            KiwiMode.CW or KiwiMode.CWN ? 1 : 5;
    }

    private static int? Number(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out int number) ? number : null;

    private static decimal? Value(JsonElement item, string field) =>
        item.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDecimal(out decimal number) ? number : null;
}
#endif
