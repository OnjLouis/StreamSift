using System.Text.RegularExpressions;

namespace StreamSift;

internal static class ContextGuide
{
    internal const string PlaybackStatus = "Read the playback state, title and any recording times.\n\n" + NowPlaying;
    internal const string PlaybackVolume = "Change StreamSift’s volume without changing system volume.\n" +
        "Arrow keys: Adjust the level.\nCtrl+Up and Ctrl+Down use one percentage point below 20% and five above.\n" +
        "Global volume shortcuts use the same steps. Both stop at 20% when crossing the boundary.";
    internal static string PlaybackPosition(int back, int forward) =>
        $"Move within this file or episode.\nUp or Down: Move one second.\nLeft: Back {back} seconds.\nRight: Forward {forward} seconds.\n" +
        "Page Up or Page Down: Move one minute.\nHome or End: Jump to the start or last second.";
    internal const string PreviousItem = "Ctrl+Page Up: Play the previous item in the playback list.";
    internal const string NextItem = "Ctrl+Page Down: Play the next item in the playback list.";
    internal static string PlayPause(bool playing) => playing
        ? "Ctrl+Space: Pause playback. Live radio resumes at the live point."
        : "Ctrl+Space: Start or resume playback. Unfinished episodes resume at their saved position.";
    internal const string StopPlayback = "Full stop or Ctrl+full stop: Stop playback and end any recording or pending schedule.";
    internal static string Record(bool recording, bool pending) => recording
        ? "Ctrl+R: Finish and save the recording. Playback continues."
        : pending ? "Ctrl+R: Cancel the scheduled recording. Playback continues."
        : "Ctrl+R: Start recording now. Press again to save. Choose the folder and format in Recording preferences.";
    internal static string Schedule(bool recording) => recording
        ? "Ctrl+H: Set an end time or the number of minutes left to record."
        : "Ctrl+H: Schedule a recording.\n" + RecordingWindow.Help;
    internal const string TunePlaying = "Ctrl+T: Open or return to the tuner for the receiver you’re listening to.";
    internal const string AdvanceFiles = "Space: Turn automatic playback of the next file or episode on or off.";
    internal const string ClosePlayer = "Escape: Close Now Playing. Playback and recording continue.";

    internal const string NowPlaying = """
        Alt+U: Read playback status.
        Ctrl+Space: Play or pause.
        Full stop or Ctrl+full stop: Stop playback.
        Ctrl+R: Start or stop recording.
        Ctrl+H: Schedule recording. Leave Start blank to record now. End accepts a time or minutes.
        Ctrl+R cancels a pending schedule. Stopping or switching playback ends the schedule.
        Ctrl+T: Tune the receiver when it allows tuning.
        Auto-advance files: Play the next file or episode when this one finishes.
        Unfinished files resume automatically. Completed episodes show Played.
        Ctrl+Page Up: Previous item.
        Ctrl+Page Down: Next item.
        Ctrl+Up: Raise the volume.
        Ctrl+Down: Lower the volume.
        Volume slider: Adjust with the arrow keys.
        Left or Ctrl+Left: Skip back in a track.
        Right or Ctrl+Right: Skip forward in a track.
        Position slider: Up or Down moves one second.
        Page Up or Page Down: Move one minute.
        Home: Go to the start.
        End: Go to the last second.
        Escape: Close Now Playing and keep listening.
        """;

    internal static string HelpLines(string text)
    {
        // Keep a shortcut such as "Alt+S. Search" with its action.
        return Regex.Replace(text.ReplaceLineEndings("\n"),
            @"(?m)^(?:(?:Ctrl|Alt|Shift)\+\S+(?: or \S+)?|F\d+|Enter|Escape|Space|Backspace)\. +|(?<=[.!?]) +(?=[A-Z0-9])",
            match => match.Value[0] == ' ' ? "\n" : match.Value);
    }

    internal const string ReviewText = "This is the full line from the list. It cannot be edited.\r\n\r\n" +
        "Arrow keys: Read through the text.\r\nShift with arrow keys: Select text.\r\n" +
        "Ctrl+C: Copy the selection.\r\nEscape: Return to the list.";
    internal const string ReviewClose = "Close returns you to the same list row without changing or copying it.\r\n\r\n" +
        "Space or Escape: Close the review.";

    internal static string Streams(int selected, bool tracks = false, bool fileColumns = false, bool podcasts = false)
    {
        var lines = new List<string>
        {
            tracks ? "Use Up and Down to move through the tracks. Ctrl+A selects all visible tracks."
                : selected > 1 ? "Multiple streams are selected. Select just one to play it or open its address in a browser."
                : "Move through the results with Up and Down. Each row shows the name, format and other available information.",
            ""
        };
        if (fileColumns) lines.Add(podcasts
            ? "The columns show name, format, size, duration and date published."
            : "The columns show name, format, size and date modified.");
        if (tracks) lines.Add("Enter: Play the selected tracks.");
        else if (selected == 1) lines.Add("Enter: Play the selected result.");
        if (selected == 1) lines.Add("Alt+Enter: Open its address in the browser.");
        lines.AddRange(["F4: Review the full current line.", "Ctrl+C: Copy the selected addresses.",
            "Shift+Enter: Save the selection as a playlist and open it.", "Alt+D: Go to Details.", "",
            "Ctrl+F: Find in results.", "Ctrl+L: Filter and sort.", "F5: Refresh results."]);
        return string.Join("\r\n", lines);
    }

    internal static string Detail(DetailRow row, bool canSearch)
    {
        var description = row.Kind switch
        {
            DetailKind.StreamAddress => "This is the address of the selected result.",
            DetailKind.FoundOn => row.FoundOnIsStream
                ? "The result was found at its own address."
                : "This is the page or listing where the result was found.",
            DetailKind.Station when row.Label == "Track" => "This is the track name shown in the results.",
            DetailKind.Station => "This is the station name shown in the results.",
            DetailKind.Format => "This is the reported audio format. HLS is a live playlist format.",
            DetailKind.Bitrate => "This is the reported bitrate in kilobits per second. Not all streams report it.",
            DetailKind.Listeners => "This is the listener count reported when the stream was checked. F5 refreshes it if the server reports a new count.",
            DetailKind.ScanTitle => "This is the title reported by the station during the scan. F5 checks for the current title.",
            DetailKind.DateModified => "This is the date and time given by the directory.",
            DetailKind.DatePublished => "This is the publication date given by the podcast feed.",
            DetailKind.Duration => "This is the running time given by the podcast feed.",
            DetailKind.Comment when row.Label == "Receiver notes" => "Information provided by the receiver owner. F4 opens the full text.",
            DetailKind.Comment => "This is the episode description or notes. F4 opens the full comment.",
            DetailKind.FileSize => "This is the file size given by the directory. The site may round the value.",
            _ => "Details shows the first selected result. Playlist and copy commands in Results use the full selection."
        };
        var lines = new List<string> { description, "" };
        if (canSearch)
        {
            var enter = row.EnterAction switch
            {
                DetailAction.SavePlaylist => "Enter: Open Save Playlist for this HLS stream.",
                DetailAction.ScanServer => "Enter: Scan the server root instead of searching this same stream again.",
                DetailAction.Search when row.Kind == DetailKind.FoundOn => "Enter: Search the source page.",
                DetailAction.Search => "Enter: Search this exact address.",
                _ => null
            };
            if (enter != null) lines.Add(enter);
            if (row.Kind == DetailKind.StreamAddress && row.Server != null)
                lines.Add("Shift+Enter: Scan the stream server by its scheme, host and port.");
        }
        if (row.SourcePlaylist != null) lines.Add("Alt+Shift+Enter: Save this playlist as one favourite.");
        if (row.Address != null) lines.Add("Alt+Enter: Open this address in the browser.");
        lines.Add("F4: Review the full line.");
        lines.Add(row.Address == null ? "Ctrl+C: Copy the value." : "Ctrl+C: Copy the address.");
        return string.Join("\r\n", lines);
    }
}
