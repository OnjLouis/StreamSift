using Android.OS;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private void ShowKiwiTuning(FmdxReceiver receiver, View anchor)
    {
        ISessionReceiverAudio? Listening() => playback.ConnectedReceiver(receiver);
        if (Listening() == null) return;
        var body = PanelContent();
        var status = Text("");
        System.Action? render = null;
        System.Action? haptic = null;
        var tuning = new KiwiTuning(Listening, () => render?.Invoke(), Report, () => haptic?.Invoke());
        var step = new TunePicker(this, "Frequency step")
        {
            MaxValue = KiwiTuning.StepsKHz.Length - 1, FormatValue = tuning.StepAt
        };
        var frequency = new TunePicker(this, "Frequency")
        {
            FormatValue = index => tuning.Available ? tuning.FrequencyAt(index) : "Unavailable"
        };
        var mode = new TunePicker(this, "Mode")
        {
            FormatValue = tuning.ModeAt
        };
        UpdateStepLabels();
        frequency.FormatWheel();
        var wheels = new LinearLayout(this) { Orientation = Orientation.Horizontal, BaselineAligned = false };
        AddWheel(wheels, step, "Frequency step");
        AddWheel(wheels, frequency, "Frequency");
        body.AddView(wheels);
        var field = new TuningFrequencyEntry(this)
        {
            Hint = "Frequency in megahertz",
            ImeOptions = ImeAction.Done,
            InputType = global::Android.Text.InputTypes.ClassNumber | global::Android.Text.InputTypes.NumberFlagDecimal
        };
        field.SetSingleLine(true);
        field.SetSelectAllOnFocus(true);
        body.AddView(field);
        var modeColumn = AddWheel(body, mode, "Mode");
        body.AddView(status);
        var now = ToolbarButton(Resource.Drawable.fm_playing, "Now Playing", () => { });
        var more = ToolbarButton(Resource.Drawable.toolbar_more, "More Tuning Options", () => { });
        more.Click += (_, _) =>
        {
            if (Listening() is { } current) ShowReceiverListening(receiver, current, more);
        };
        var dialog = OpenFmPage("Tune " + receiver.Name, Scroll(body), anchor, out _, more, now);
        string lastFrequency = "";
        int gridRevision = -1;
        string[] modes = [];
        bool movingFrequency = false;
        bool movingMode = false;
        var commitFrequency = new Java.Lang.Runnable(() => tuning.SelectFrequency(frequency.Value));
        var commitMode = new Java.Lang.Runnable(() => tuning.SelectMode(mode.Value));
        step.SelectionChanged += value =>
        {
            main.RemoveCallbacks(commitFrequency);
            tuning.SelectStep(value);
        };
        CommitWhenSettled(frequency, commitFrequency, value => movingFrequency = value, () => movingFrequency);
        CommitWhenSettled(mode, commitMode, value => movingMode = value, () => movingMode);
        now.Click += (_, _) => ShowNowPlaying(now);
        playback.Changed += tuning.Refresh;
        dialog.DismissEvent += (_, _) =>
        {
            playback.Changed -= tuning.Refresh;
            main.RemoveCallbacks(commitFrequency);
            main.RemoveCallbacks(commitMode);
            tuning.Detach();
        };
        field.EditorAction += (_, args) =>
        {
            if (args.ActionId != ImeAction.Done) return;
            args.Handled = true;
            if (!tuning.EnterFrequency(field.Text ?? "")) return;
            main.RemoveCallbacks(commitFrequency);
            (GetSystemService(InputMethodService) as InputMethodManager)?.HideSoftInputFromWindow(field.WindowToken, HideSoftInputFlags.None);
            field.ClearFocus();
            field.ShowTunedValue(tuning.FrequencyText);
        };
        render = Render;
        haptic = () =>
        {
            if (dialog.IsShowing && dialog.Window?.DecorView?.HasWindowFocus == true)
                frequency.PerformHapticFeedback(OperatingSystem.IsAndroidVersionAtLeast(30)
                    ? FeedbackConstants.Confirm : FeedbackConstants.ClockTick);
        };
        tuning.Attach();

        void UpdateStepLabels() => step.SetDisplayedValues(
            Enumerable.Range(0, KiwiTuning.StepsKHz.Length).Select(tuning.StepAt).ToArray());

        LinearLayout AddWheel(LinearLayout parent, TunePicker wheel, string title)
        {
            var column = Column();
            var caption = Text(title);
            caption.Gravity = GravityFlags.Center;
            caption.ImportantForAccessibility = ImportantForAccessibility.No;
            column.AddView(caption);
            column.AddView(wheel, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, Dp(138)));
            parent.AddView(column, parent.Orientation == Orientation.Horizontal
                ? new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1)
                    { MarginStart = Dp(3), MarginEnd = Dp(3) }
                : new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
            return column;
        }

        void CommitWhenSettled(TunePicker wheel, Java.Lang.Runnable commit, System.Action<bool> setMoving, Func<bool> moving)
        {
            void Queue()
            {
                main.RemoveCallbacks(commit);
                main.PostDelayed(commit, FrequencyWheelSettleMilliseconds);
            }
            wheel.SelectionChanged += _ =>
            {
                if (!moving()) Queue();
            };
            wheel.Scroll += (_, args) =>
            {
                bool active = args.ScrollState != NumberPickerScrollState.Idle;
                setMoving(active);
                if (active) main.RemoveCallbacks(commit);
                else Queue();
            };
        }

        void Render()
        {
            status.Text = $"{receiver.Name}\n{tuning.ReceiverStatus}";
            more.Enabled = tuning.Available;
            var names = Enumerable.Range(0, tuning.ModeCount).Select(tuning.ModeAt).ToArray();
            if (!modes.SequenceEqual(names))
            {
                modes = names;
                mode.SetDisplayedValues(null);
                mode.MaxValue = modes.Length - 1;
                mode.SetDisplayedValues(modes);
            }
            wheels.Visibility = modeColumn.Visibility = field.Visibility = tuning.Available ? ViewStates.Visible : ViewStates.Gone;
            if (gridRevision != tuning.GridRevision)
            {
                gridRevision = tuning.GridRevision;
                UpdateStepLabels();
                frequency.MaxValue = tuning.FrequencyPositions - 1;
                frequency.FormatWheel();
            }
            step.Value = tuning.Step;
            if (!movingFrequency) frequency.Value = tuning.FrequencyPosition;
            if (!movingMode) mode.Value = tuning.ModePosition;
            step.UpdateAccessibleValue();
            frequency.UpdateAccessibleValue();
            mode.UpdateAccessibleValue();
            field.Enabled = tuning.Available;
            if (lastFrequency != tuning.FrequencyText && !field.HasFocus) field.ShowTunedValue(tuning.FrequencyText);
            lastFrequency = tuning.FrequencyText;
        }

        void Report(string text)
        {
            status.Text = text;
            Announce(text);
        }
    }
}
