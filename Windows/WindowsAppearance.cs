using Microsoft.Win32;
using System.Security;

namespace StreamSift;

internal enum AppearanceMode { System, Light, Dark }

internal static class WindowsAppearance
{
    internal static readonly Color DarkSurface = Color.FromArgb(37, 37, 37);
    internal static readonly Color DarkField = Color.FromArgb(25, 25, 25);
    internal static readonly Color DarkText = Color.FromArgb(244, 244, 244);
    internal static readonly Color DarkSelection = Color.FromArgb(53, 82, 112);
    private static readonly Color DarkBorder = Color.FromArgb(116, 116, 116);
    private static readonly Color DarkDisabled = Color.FromArgb(169, 169, 169);
    private static readonly ToolStripRenderer DarkRenderer = new DarkStripRenderer();
    private static AppearanceMode mode;

    private static bool HasNativeDarkMode =>
#if STREAMSIFT_WINDOWS7
        false;
#else
        OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
#endif

    internal static void Initialize(AppearanceMode appearance)
    {
        mode = appearance;
#if !STREAMSIFT_WINDOWS7
        if (HasNativeDarkMode)
            Application.SetColorMode(mode switch
            {
                AppearanceMode.Light => SystemColorMode.Classic,
                AppearanceMode.Dark => SystemColorMode.Dark,
                _ => SystemColorMode.System
            });
#endif
    }

    internal static bool UseCustomDark => !HasNativeDarkMode &&
        ResolveDark(mode, SystemInformation.HighContrast, mode == AppearanceMode.System && SystemUsesDark());

    internal static bool NativeDark =>
#if STREAMSIFT_WINDOWS7
        false;
#else
        HasNativeDarkMode && Application.IsDarkModeEnabled && !SystemInformation.HighContrast;
#endif

    internal static bool ResolveDark(AppearanceMode choice, bool highContrast, bool systemDark) =>
        !highContrast && (choice == AppearanceMode.Dark || choice == AppearanceMode.System && systemDark);

    private static bool SystemUsesDark()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return false;
        try
        {
            using var personalisation = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return personalisation?.GetValue("AppsUseLightTheme") is 0;
        }
        catch (Exception e) when (e is SecurityException or UnauthorizedAccessException or IOException) { return false; }
    }

    internal static void ApplyCustom(Control control, bool dark)
    {
        var background = control is TextBoxBase or ComboBox or ListView ? DarkField : DarkSurface;
        control.BackColor = dark ? background : Color.Empty;
        control.ForeColor = dark ? DarkText : Color.Empty;
        switch (control)
        {
            case ButtonBase button:
                button.UseVisualStyleBackColor = !dark;
                break;
            case TabControl tabs:
                tabs.DrawItem -= DrawTab;
                tabs.DrawMode = dark ? TabDrawMode.OwnerDrawFixed : TabDrawMode.Normal;
                if (dark) tabs.DrawItem += DrawTab;
                break;
            case ToolStrip strip:
                ApplyStrip(strip, dark);
                break;
            case AppearanceList list:
                list.SetCustomDark(dark);
                break;
        }
        foreach (Control child in control.Controls) ApplyCustom(child, dark);
        control.Invalidate();
    }

    private static void ApplyStrip(ToolStrip strip, bool dark)
    {
        if (dark) strip.Renderer = DarkRenderer;
        else strip.RenderMode = ToolStripRenderMode.ManagerRenderMode;
        foreach (ToolStripDropDownItem item in strip.Items.OfType<ToolStripDropDownItem>())
            if (item.HasDropDownItems) ApplyStrip(item.DropDown, dark);
    }

    private static void DrawTab(object? sender, DrawItemEventArgs e)
    {
        if (sender is not TabControl tabs || e.Index < 0 || e.Index >= tabs.TabCount) return;
        var background = tabs.SelectedIndex == e.Index ? DarkSelection : DarkField;
        using var fill = new SolidBrush(background);
        e.Graphics.FillRectangle(fill, e.Bounds);
        TextRenderer.DrawText(e.Graphics, tabs.TabPages[e.Index].Text, tabs.Font, e.Bounds, DarkText,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix);
        if ((e.State & DrawItemState.Focus) != 0)
            ControlPaint.DrawFocusRectangle(e.Graphics, e.Bounds, DarkText, background);
    }

    private sealed class DarkStripRenderer() : ToolStripProfessionalRenderer(new DarkStripColors())
    {
        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? DarkText : DarkDisabled;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = e.Item?.Enabled == true ? DarkText : DarkDisabled;
            base.OnRenderArrow(e);
        }
    }

    private sealed class DarkStripColors : ProfessionalColorTable
    {
        public override Color ToolStripGradientBegin => DarkSurface;
        public override Color ToolStripGradientMiddle => DarkSurface;
        public override Color ToolStripGradientEnd => DarkSurface;
        public override Color MenuStripGradientBegin => DarkSurface;
        public override Color MenuStripGradientEnd => DarkSurface;
        public override Color ToolStripDropDownBackground => DarkSurface;
        public override Color ImageMarginGradientBegin => DarkSurface;
        public override Color ImageMarginGradientMiddle => DarkSurface;
        public override Color ImageMarginGradientEnd => DarkSurface;
        public override Color MenuItemSelected => DarkSelection;
        public override Color MenuItemSelectedGradientBegin => DarkSelection;
        public override Color MenuItemSelectedGradientEnd => DarkSelection;
        public override Color MenuItemPressedGradientBegin => DarkSelection;
        public override Color MenuItemPressedGradientMiddle => DarkSelection;
        public override Color MenuItemPressedGradientEnd => DarkSelection;
        public override Color ButtonSelectedGradientBegin => DarkSelection;
        public override Color ButtonSelectedGradientMiddle => DarkSelection;
        public override Color ButtonSelectedGradientEnd => DarkSelection;
        public override Color ButtonPressedGradientBegin => DarkSelection;
        public override Color ButtonPressedGradientMiddle => DarkSelection;
        public override Color ButtonPressedGradientEnd => DarkSelection;
        public override Color CheckBackground => DarkSelection;
        public override Color CheckSelectedBackground => DarkSelection;
        public override Color CheckPressedBackground => DarkSelection;
        public override Color MenuBorder => DarkBorder;
        public override Color MenuItemBorder => DarkBorder;
        public override Color SeparatorDark => DarkBorder;
        public override Color SeparatorLight => DarkSurface;
    }
}

internal class AppearanceForm : Form
{
    private bool customDark;

    protected override void OnLoad(EventArgs e)
    {
        RefreshAppearance();
        base.OnLoad(e);
    }

    protected override void OnSystemColorsChanged(EventArgs e)
    {
        base.OnSystemColorsChanged(e);
        RefreshAppearance();
    }

    private void RefreshAppearance()
    {
        bool dark = WindowsAppearance.UseCustomDark;
        if (customDark == dark) return;
        customDark = dark;
        WindowsAppearance.ApplyCustom(this, dark);
    }
}

internal class AppearanceList : ListView
{
    protected bool CustomDark { get; private set; }
    protected virtual bool NeedsOwnerDraw => CustomDark;
    protected virtual string? DisplayText(DrawListViewSubItemEventArgs e) => null;

    internal void SetCustomDark(bool dark)
    {
        CustomDark = dark;
        OwnerDraw = NeedsOwnerDraw;
    }

    protected override void OnDrawColumnHeader(DrawListViewColumnHeaderEventArgs e)
    {
        e.DrawDefault = !CustomDark;
        if (CustomDark)
            DrawCell(e.Graphics, e.Bounds, e.Header?.Text, WindowsAppearance.DarkText, WindowsAppearance.DarkSurface,
                e.Header?.TextAlign ?? HorizontalAlignment.Left);
        base.OnDrawColumnHeader(e);
    }

    protected override void OnDrawSubItem(DrawListViewSubItemEventArgs e)
    {
        var display = DisplayText(e);
        if (CustomDark || display != null)
        {
            bool selected = e.Item?.Selected == true && (Focused || !HideSelection);
            bool highlighted = selected && (Focused || SystemInformation.HighContrast);
            var background = highlighted ? SystemColors.Highlight :
                selected ? CustomDark || WindowsAppearance.NativeDark ? WindowsAppearance.DarkSelection : SystemColors.Control : BackColor;
            var foreground = highlighted ? SystemColors.HighlightText : ForeColor;
            var bounds = e.Bounds;
            bounds.Width = Math.Min(bounds.Width, e.Header?.Width ?? bounds.Width);
            DrawCell(e.Graphics, bounds, display ?? e.SubItem?.Text, foreground, background,
                e.Header?.TextAlign ?? HorizontalAlignment.Left);
            if (Focused && e.Item?.Focused == true && ShowFocusCues)
                ControlPaint.DrawFocusRectangle(e.Graphics, bounds, foreground, background);
        }
        else e.DrawDefault = true;
        base.OnDrawSubItem(e);
    }

    private void DrawCell(Graphics graphics, Rectangle bounds, string? text, Color foreground, Color background,
        HorizontalAlignment alignment)
    {
        using var fill = new SolidBrush(background);
        graphics.FillRectangle(fill, bounds);
        var textBounds = bounds.Width > 8 ? Rectangle.Inflate(bounds, -4, 0) : bounds;
        var align = alignment switch
        {
            HorizontalAlignment.Right => TextFormatFlags.Right,
            HorizontalAlignment.Center => TextFormatFlags.HorizontalCenter,
            _ => TextFormatFlags.Left
        };
        TextRenderer.DrawText(graphics, text, Font, textBounds, foreground,
            align | TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis |
            TextFormatFlags.NoPrefix | TextFormatFlags.PreserveGraphicsClipping);
    }
}
