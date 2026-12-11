using StreamSift;
using StreamSift.Mobile;

internal static class KiwiStepPlanChecks
{
    internal static int Run()
    {
        int checks = 0;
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
