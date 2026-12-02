using Android.Content;
using Android.Graphics;
using Android.OS;
using Android.Util;
using Android.Views;

namespace StreamSift.Mobile;

internal sealed class SpectrumPanel : View
{
    private const int Segments = 12;
    private const int SilenceTimeoutMilliseconds = 2500;
    private static readonly Color PanelBackground = new(18, 27, 35), Inactive = new(41, 58, 70);
    private static readonly Color LowBand = new(83, 209, 156), MidBand = new(250, 189, 92), HighBand = new(255, 114, 111);
    private readonly float[] frame = new float[SpectrumInput.Frames];
    private readonly Spectrum spectrum = new();
    private readonly Paint paint = new(PaintFlags.AntiAlias);
    private readonly float density;
    private long lastFrame = SystemClock.UptimeMillis();
    private string? message;

    internal SpectrumPanel(Context context) : base(context)
    {
        density = Resources?.DisplayMetrics?.Density ?? 1;
        ImportantForAccessibility = ImportantForAccessibility.NoHideDescendants;
        SetBackgroundColor(PanelBackground);
        paint.TextSize = TypedValue.ApplyDimension(ComplexUnitType.Sp, 16, Resources!.DisplayMetrics);
        paint.TextAlign = Paint.Align.Center;
    }

    internal void ResetFrame()
    {
        Array.Clear(spectrum.Bands);
        lastFrame = SystemClock.UptimeMillis();
        Invalidate();
    }

    internal void DrawFrame(SpectrumInput source)
    {
        int rate = source.Read(frame);
        if (rate == 0)
        {
            if (SystemClock.UptimeMillis() - lastFrame >= SilenceTimeoutMilliseconds)
                ShowMessage("Spectrum unavailable for this audio");
            return;
        }
        lastFrame = SystemClock.UptimeMillis();
        spectrum.Calculate(frame, rate);
        message = null;
        Invalidate();
    }

    internal void ShowMessage(string text)
    {
        if (message == text) return;
        message = text;
        Invalidate();
    }

    protected override void OnDraw(Canvas canvas)
    {
        base.OnDraw(canvas);
        if (message != null)
        {
            paint.Color = Color.White;
            canvas.DrawText(message, Width / 2f, (Height - paint.Ascent() - paint.Descent()) / 2, paint);
            return;
        }
        float margin = 12 * density;
        float column = (Width - 2 * margin) / spectrum.Bands.Length;
        float row = (Height - 2 * margin) / Segments;
        float gap = 2 * density;
        if (column <= gap || row <= gap) return;
        for (int i = 0; i < spectrum.Bands.Length; i++)
        {
            int count = (int)MathF.Ceiling(spectrum.Bands[i] * Segments);
            float left = margin + i * column;
            for (int segment = 0; segment < Segments; segment++)
            {
                float bottom = Height - margin - segment * row;
                paint.Color = segment >= count ? Inactive : segment < 7 ? LowBand : segment < 10 ? MidBand : HighBand;
                canvas.DrawRect(left, bottom - row + gap, left + column - gap, bottom, paint);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) paint.Dispose();
        base.Dispose(disposing);
    }
}
