using Android.Content.Res;
using Android.Views;
using Android.Widget;
using LayoutOrientation = Android.Widget.Orientation;
using static Android.Views.ViewGroup;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private enum HomePresentation { Portrait, LandscapeResults, LandscapeSpectrum }

    private const float LandscapeResultsWidth = 1.4f;
    private const int SpectrumIntervalMilliseconds = 67;
    private LinearLayout homeContent = null!, resultColumn = null!, controlsColumn = null!, searchBar = null!, searchStatus = null!;
    private ScrollView controlsScroller = null!;
    private Button spectrumSwitch = null!;
    private SpectrumPanel spectrumPanel = null!;
    private HomePresentation presentation;
    private bool homeVisible, browseLandscape, reducedMotion;
    private SpectrumInput? sampledSource;
    private Action? spectrumTick;

    private bool Landscape => Resources?.Configuration?.Orientation == Android.Content.Res.Orientation.Landscape;
    private bool LandscapeVisualiserAvailable => Landscape && preferences.LandscapeVisualiser && playback.Current != null;

    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (!Landscape) browseLandscape = false;
        UpdateHomePresentation();
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        RefreshSpectrumCapture();
    }

    private void ToggleSpectrumResults()
    {
        browseLandscape = presentation == HomePresentation.LandscapeSpectrum;
        UpdateHomePresentation();
    }

    private void UpdateHomePresentation()
    {
        if (spectrumSwitch == null) return;
        bool canShow = LandscapeVisualiserAvailable && search == null && !address.HasFocus;
        bool show = canShow && !browseLandscape;
        var mode = show ? HomePresentation.LandscapeSpectrum :
            Landscape ? HomePresentation.LandscapeResults : HomePresentation.Portrait;
        if (mode != presentation)
        {
            bool split = mode == HomePresentation.LandscapeResults;
            // Keep the same native ListView and give landscape results the full row of vertical space.
            homeContent.Orientation = split ? LayoutOrientation.Horizontal : LayoutOrientation.Vertical;
            resultColumn.LayoutParameters = split ? new LinearLayout.LayoutParams(0, LayoutParams.MatchParent, LandscapeResultsWidth)
                : new LinearLayout.LayoutParams(LayoutParams.MatchParent, 0, 1);
            controlsScroller.LayoutParameters = split ? new LinearLayout.LayoutParams(0, LayoutParams.MatchParent, 1)
                : new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent);
            var target = split ? controlsColumn : resultColumn;
            if (searchStatus.Parent is ViewGroup parent && parent != target)
            {
                parent.RemoveView(searchStatus);
                target.AddView(searchStatus, split ? 0 : 1,
                    new LinearLayout.LayoutParams(LayoutParams.MatchParent, LayoutParams.WrapContent));
            }
            presentation = mode;
        }
        bool browsing = !show && search == null && folders.Any(folder => !folder.Up);
        browseFolders.Visibility = browsing ? ViewStates.Visible : ViewStates.Gone;
        spectrumSwitch.Visibility = canShow ? ViewStates.Visible : ViewStates.Gone;
        spectrumSwitch.Text = show ? "Show Results" : "Show Visualiser";
        spectrumPanel.Visibility = show ? ViewStates.Visible : ViewStates.Gone;
        searchBar.Visibility = searchStatus.Visibility = show ? ViewStates.Gone : ViewStates.Visible;
        refreshLayout.Visibility = show || browsing && found.Length == 0 ? ViewStates.Gone : ViewStates.Visible;
        UpdateResultActions();
        RefreshSpectrumCapture();
    }

    private void UpdateResultActions()
    {
        bool parent = folders.FirstOrDefault()?.Up == true;
        upFolder.Visibility = parent ? ViewStates.Visible : ViewStates.Gone;
        upFolder.Enabled = search == null;
        SetFolderBack(parent && presentation != HomePresentation.LandscapeSpectrum);
        filter.Visibility = random.Visibility = folders.Count > 0 && found.Length == 0 ? ViewStates.Gone : ViewStates.Visible;
        resultActions.Visibility = presentation == HomePresentation.LandscapeSpectrum ||
            (found.Length == 0 && podcastBrowse == null && folders.Count == 0) ? ViewStates.Gone : ViewStates.Visible;
    }

    private void RefreshSpectrumCapture()
    {
        if (spectrumPanel == null) return;
        bool show = presentation == HomePresentation.LandscapeSpectrum && homeVisible && HasWindowFocus;
        if (show)
            reducedMotion = Android.Provider.Settings.Global.GetFloat(ContentResolver,
                Android.Provider.Settings.Global.AnimatorDurationScale, 1f) == 0;
        var source = show && !reducedMotion && playback.State == TransportState.Playing ? playback.Spectrum : null;
        if (source != sampledSource)
        {
            sampledSource?.SetEnabled(false);
            sampledSource = source;
            sampledSource?.SetEnabled(true);
            if (spectrumTick != null) main.RemoveCallbacks(spectrumTick);
            spectrumTick = null;
            spectrumPanel.ResetFrame();
        }
        if (source == null)
        {
            if (show)
                spectrumPanel.ShowMessage(reducedMotion ? "Visualiser paused by system animation settings"
                    : playback.State == TransportState.Playing ? "Spectrum unavailable for this audio"
                    : playback.DisplayTitle ?? "Nothing playing");
            return;
        }
        if (spectrumTick != null) return;
        spectrumTick = () =>
        {
            if (sampledSource != source || spectrumTick == null) return;
            spectrumPanel.DrawFrame(source);
            main.PostDelayed(spectrumTick, SpectrumIntervalMilliseconds);
        };
        spectrumPanel.ShowMessage("Waiting for audio");
        main.Post(spectrumTick);
    }
}
