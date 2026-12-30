using StreamSift;
using StreamSift.Mobile;

internal static class KiwiStepPlanChecks
{
    internal static int Run()
    {
        int checks = 0;
        using (var bundled = typeof(FrequencyDirectory).Assembly.GetManifestResourceStream("StreamSift.Frequencies.tsv")!)
            Check(FrequencyDirectory.Parse(bundled).Any(row => row.Country == "Switzerland" && row.Mode == "AM" &&
                row.Dial == 125.725m && row.Category == "Aviation"), "The offline directory includes Swiss airband before any download.");
        var slots = FrequencyDirectory.Find(1, 30, ["USB"], "17.919", 0, 0, false, false);
        var compact = FrequencyDirectory.Find(1, 30, ["USB"], "17.919", 0, 0, false, false, compact: true);
        Check(slots.Length > 1 && compact.Length == 1 && compact[0].Details.Contains("Barrow"), "Compact aviation listings retain details");
        Check(KiwiTuning.Browse(slots, 0, 0) == -1 && KiwiTuning.Browse(slots, 0, 1) == -1, "Do not retune the same channel");
        var other = FrequencyDirectory.Find(1, 30, ["USB"], "DDK3", 0, 0, false, false)[0];
        FrequencyEntry[] queue = [.. slots, other];
        foreach (int direction in new[] { -1, 0, 1 })
            Check(KiwiTuning.Browse(queue, 0, direction) == slots.Length, "Previous, random and next skip repeated listings");
        var copies = compact[0].DetailLines;
        Check(copies.Length == slots.Length && copies.Zip(slots).All(pair =>
            pair.First.StartsWith(pair.Second.Label) && pair.First.Contains("MHz USB") &&
            pair.First.Contains("UTC") && !pair.First.Contains('\n')), "Copy each transmitter and its schedule separately");
        Check(other.DetailLines[0] == other.Label && other.DetailLines.Any(line => line.Contains("1.9 kHz")),
            "A single listing has a copyable station and separate weather fax instructions");
        int aviation = Array.IndexOf(FrequencyDirectory.Categories, "Aviation");
        foreach (bool grouped in new[] { true, false })
        {
            var filtered = FrequencyDirectory.Find(1, 30, ["AM", "USB", "LSB"], "", aviation, 0, false, false, compact: grouped);
            int selected = -1;
            for (int i = 0; i < 100; i++)
            {
                int next = KiwiTuning.Browse(filtered, selected, 0);
                Check(next >= 0 && filtered[next].Category == "Aviation" &&
                    (selected == -1 || filtered[next].Key != filtered[selected].Key), "Random stays within Aviation");
                selected = next;
            }
        }
        var plan = KiwiStepPlan.Default;
        Check(plan.StepFor(.531m, KiwiMode.AM) == 9, "531 kHz defaults to the 9 kHz broadcast raster");
        Check(plan.StepFor(.590m, KiwiMode.AM) == 9, "An ambiguous frequency does not change the fallback step");
        var americas = Apply(plan, "load_cfg", """{"init":{"ITU_region":1}}""");
        Check(americas.StepFor(.590m, KiwiMode.AM) == 10, "Region 2 defaults to 10 kHz when no receiver override is set");
        Check(plan.StepFor(6.070m, KiwiMode.AM) == 5, "Shortwave AM uses a 5 kHz step");
        Check(plan.StepFor(7.100m, KiwiMode.LSB) == 1, "Amateur sideband uses a 1 kHz step");
        var regional = Apply(plan, "load_cfg", """{"init":{"ITU_region":1,"AM_BCB_chan":1}}""");
        Check(regional.StepFor(.531m, KiwiMode.AM) == 10, "Receiver channel spacing takes precedence over frequency inference");
        var bands = Apply(regional, "load_dxcfg", """
            {"bands":[{"min":5330,"max":5410,"itu":1,"chan":3},
                      {"min":5330,"max":5410,"itu":2,"chan":2.8}]}
            """);
        Check(bands.StepFor(5.350m, KiwiMode.USB) == 2.8m, "Custom channel spacing selects the matching ITU region");
        Check(ReferenceEquals(bands, Apply(bands, "load_dxcfg", "garbled")), "Malformed metadata preserves the previous plan");
        Check(bands.StepFor(7.100m, KiwiMode.LSB) == 1, "Custom plans do not change unrelated bands");
        Check(KiwiTuning.StepsKHz.Contains(9m), "The mobile picker offers a manual 9 kHz step");
        Check(KiwiTuning.StepsKHz.Contains(12.5m), "The SDR picker offers a manual 12.5 kHz step");
        var narrowband = new KiwiFrequencyScale(new KiwiBand(144m, 146m), 145.500m, 12.5m);
        int position = narrowband.IndexOf(145.500m);
        Check(narrowband.FrequencyAt(position + 1) == 145.5125m &&
            narrowband.FrequencyAt(position - 1) == 145.4875m, "12.5 kHz steps preserve both fractional directions");
        return checks;

        static KiwiStepPlan Apply(KiwiStepPlan plan, string key, string json) =>
            plan.WithMessage(key, Uri.EscapeDataString(json));

        void Check(bool success, string message)
        {
            if (!success) throw new Exception(message);
            checks++;
        }
    }
}
