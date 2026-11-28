using System.Globalization;

namespace StreamSift.Mobile;

internal static class PlaybackSpeed
{
    internal const float Normal = 1;
    internal static ReadOnlySpan<float> Options => [0.5f, 0.75f, Normal, 1.25f, 1.5f, 1.75f, 2];
    internal static float Normalize(float value) => Options.Contains(value) ? value : Normal;
    internal static string Label(float value) => value.ToString("0.##", CultureInfo.CurrentCulture) + "×";
}
