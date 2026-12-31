import Foundation

enum ContextGuide {
    static let recordingSchedule = """
    Leave Start blank to record now or enter a local 24-hour time.
    Enter an end time or a duration in minutes, such as 120 for two hours.
    Earlier times roll over to tomorrow.
    Keep this item playing and the Mac awake.
    """

    static let nowPlaying = """
    Command+U: Read playback status.
    Control+Space: Play or pause.
    Command+full stop: Stop playback.
    Command+Option+R: Start or stop recording.
    Control+H: Schedule recording. Set start and end times or record for a number of minutes.
    Command+Option+R cancels a pending recording.
    Command+T: Tune the receiver when it allows tuning.
    Auto-advance files: Play the next file or episode when this one finishes.
    Unfinished files resume automatically. Completed episodes show Played.
    Command+Page Up: Previous item.
    Command+Page Down: Next item.
    Command+Up: Raise the volume.
    Command+Down: Lower the volume.
    Volume slider: Adjust with the arrow keys.
    Left or Command+Left: Skip back in a track.
    Right or Command+Right: Skip forward in a track.
    Position slider: Up or Down moves one second.
    Page Up or Page Down: Move one minute.
    Home: Go to the start.
    End: Go to the last second.
    Escape: Close Now Playing and keep listening.
    """

    static func helpLines(_ text: String) -> String {
        // Leave the shortcut and its description together, as in "Command T. Tune".
        text.replacingOccurrences(of: "\r\n", with: "\n")
            .replacingOccurrences(of: #"(?<=[.!?]) +(?=[A-Z0-9])"#, with: "\n", options: .regularExpression)
            .replacingOccurrences(of: #"(?m)^((?:(?:Command|Option|Control|Shift)[+ ])+(?:\S+|full stop|Page Up|Page Down)|F\d+|Return|Escape|Space|Delete)\.\n"#,
                                  with: "$1. ", options: .regularExpression)
    }

    static let reviewText = """
    This is the full line from the list. It cannot be edited.

    Arrow keys: Read through the text.
    Shift with arrow keys: Select text.
    Command+C: Copy the selection.
    Escape: Return to the list.
    """
    static let reviewClose = """
    Close returns you to the same list row without changing or copying it.

    Space or Escape: Close the review.
    """

    static func streams(selected: Int, tracks: Bool = false, fileColumns: Bool = false, podcasts: Bool = false) -> String {
        var lines = [
            tracks ? "Use Up and Down to move through the tracks. Command+A selects all visible tracks."
                : (selected > 1 ? "Multiple streams are selected. Select just one to play it or open its address in a browser."
                    : "Move through the results with Up and Down. Each row shows the name, format and other available information."),
            ""
        ]
        if fileColumns {
            lines.append(podcasts ? "The columns show name, format, size, duration and date published."
                : "The columns show name, format, size and date modified.")
        }
        if tracks { lines.append("Return: Play the selected tracks.") }
        else if selected == 1 { lines.append("Return: Play the selected result.") }
        if selected == 1 { lines.append("Option+Return: Open its address in the browser.") }
        lines += ["F4: Review the full current line.", "Command+C: Copy the selected addresses.",
                  "Shift+Return: Save the selection as a playlist and open it.", "Command+3: Go to Details.", "",
                  "Command+F: Find in results.", "Command+L: Filter and sort.", "Command+R: Refresh results."]
        return lines.joined(separator: "\n")
    }

    static func detail(_ row: DetailRow, canSearch: Bool) -> String {
        let description: String
        switch row.kind {
        case .streamAddress: description = "This is the address of the selected result."
        case .foundOn:
            description = row.foundOnIsStream ? "The result was found at its own address."
                : "This is the page or listing where the result was found."
        case .station:
            description = row.label == "Track" ? "This is the track name shown in the results."
                : "This is the station name shown in the results."
        case .format: description = "This is the reported audio format. HLS is a live playlist format."
        case .bitrate: description = "This is the reported bitrate in kilobits per second. Not all streams report it."
        case .listeners:
            description = "This is the listener count reported when the stream was checked. Command+R refreshes it if the server reports a new count."
        case .scanTitle:
            description = "This is the title reported by the station during the scan. Command+R checks for the current title."
        case .datePublished: description = "This is the publication date given by the podcast feed."
        case .duration: description = "This is the running time given by the podcast feed."
        case .comment where row.label == "Receiver notes": description = "Information provided by the receiver owner. F4 opens the full text."
        case .comment: description = "This is the episode description or notes. F4 opens the full comment."
        case .dateModified: description = "This is the date and time given by the directory."
        case .fileSize: description = "This is the file size given by the directory. The site may round the value."
        case .selection:
            description = "Details shows the first selected result. Playlist and copy commands in Results use the full selection."
        }
        var lines = [description, ""]
        if canSearch {
            switch row.enterCommand {
            case .savePlaylist: lines.append("Return: Open Save Playlist for this HLS stream.")
            case .scanServer: lines.append("Return: Scan the server root instead of searching this same stream again.")
            case .search:
                lines.append(row.kind == .foundOn ? "Return: Search the source page." : "Return: Search this exact address.")
            default: break
            }
            if row.kind == .streamAddress, row.server != nil {
                lines.append("Shift+Return: Scan the stream server by its scheme, host and port.")
            }
        }
        if row.sourcePlaylist != nil { lines.append("Option+Shift+Return: Save this playlist as one favourite.") }
        if row.address != nil { lines.append("Option+Return: Open this address in the browser.") }
        lines.append("F4: Review the full line.")
        lines.append(row.address == nil ? "Command+C: Copy the value." : "Command+C: Copy the address.")
        return lines.joined(separator: "\n")
    }
}
