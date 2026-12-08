# StreamSift for iPhone and Android

StreamSift finds live radio, podcasts and public audio files. It plays results in the app and works with VoiceOver and TalkBack.

## Find and play audio

1. Enter a station name, call sign, music genre, podcast title or public HTTPS address in the search field.
2. Press **Search** on your phone’s keyboard. Use **Cancel** to end an active search.
3. The spinner and **Searching…** show that a search is running. You can select verified results while StreamSift keeps checking. Select the playing item again to pause or resume it.

Use the music-note icon in the main toolbar to **Genres and FM** alphabetically. Type a few letters in **Filter genres** to narrow the list as you type. Type **Afrobeats**, **Drum and Bass**, **Soca**, or **Hindustani** to search for that genre directly. A recognised genre searches live radio.

You can search a direct audio link, a media directory, a podcast feed or a webpage with supported audio. For example, paste the [Sounds of Changes catalogue](https://www.soundsofchanges.eu/sounds/) to find named recordings. You can also paste a filtered or paginated catalogue URL, or a single recording page. Each search scans the catalogue page you asked for.

**Filter and Sort** changes which results are shown and their order. **Play Random** picks from the results you’re viewing. Open **Searches and Podcasts** to rerun a recent search or open a subscribed podcast. Tap either tab or swipe horizontally between pages. StreamSift remembers the selected page.

Open a show's episodes and choose **Subscribe** at the top of the podcast’s filter and sort panel to keep it in **Podcasts**. Opening a subscription loads its latest episodes. To remove it, choose **Unsubscribe** from the Podcasts page.

Search for **fmdx.org** or open **FM Receivers** in **Genres and FM**. The top of the FM Receivers screen has **Filter and Sort Receivers**, **Play Random**, **Now Playing**, and **Tune**. Use **Filter and Sort Receivers** to filter by country or guest access and change the sort order. Choose **Check Tuning Access** before filtering by guest access. **Play Random** picks from the filtered list. Play a receiver to make **Tune** available when the receiver permits guest tuning. Use the **Frequency step** and **Frequency** pickers to tune, or enter a frequency directly with the decimal keypad. **Now Playing** is also at the top of the Tune screen. The frequency and available station name update while Tune is open. Frequency changes affect everyone listening to that receiver.

On supported receivers, **Force mono** can reduce noise on a weak FM signal. Turn it off to return to automatic stereo. Read the audio mode status for the confirmed mode or an unconfirmed request. Mode changes affect everyone listening to that receiver.

Pull down from the top of the results to repeat the last search, or choose **Refresh Results** under **Filter and Sort**. Refresh keeps the format, order and current row where available. Playback continues, and cancelling a refresh keeps the previous results.

On Android, turn on **Landscape visualiser** under **Display** in Settings and rotate your device while listening. The audio spectrum uses decoded audio from radio and supported files. Turn it on before starting a file to use the spectrum with that file. **Show Results** brings the list back alongside the transport in landscape. **Show Visualiser** returns to the playback display. The player continues when an audio format cannot supply spectrum data. Android's system animation setting also applies to the spectrum.

Use **Add to Favourites** in **Now Playing** to save your current audio. Use **Remove from Favourites** in the same place to remove a saved item. The **Play Random** button uses the current playback queue.

If several podcasts match, **Choose a Podcast** lists titles and publishers. Open a show to see its episodes. Open **Filter and Sort** and choose **Choose Another Podcast** to return to the picker. Refresh reloads the selected show's feed while that show is open. Episode results include duration and publication date where supplied. Both are available as sort options. Finished episodes show a checkmark and TalkBack says **Played**. Use **Played first** or **Unplayed first** to group episodes by listening status. Use **Episode Details** in a result's VoiceOver or TalkBack actions, or its touch-and-hold menu, to read the full episode comment.

## Playback and timers

Use **Previous**, **Play/Pause** and **Next** in StreamSift or from your phone’s media controls. **Now Playing** provides more controls for the current item. For audio files you can seek, change playback speed or volume, repeat the current file or turn on auto-advance. In **Settings → Playback**, set separate **Skip forward** and **Skip back** amounts of 5, 10, 15, 30 or 60 seconds. The amounts apply in Now Playing and to headphone and system controls when **Headphone skip for podcasts** is enabled. In-app Previous and Next still navigate episodes. You can also choose whether playback resumes on launch and whether the next item buffers before switching.

StreamSift remembers where you stopped in up to 100 unfinished audio files and podcast episodes on this device. Select one again to resume it. Finishing an item clears its saved position. Live radio starts at the current broadcast.

When a file supplies title, artist or album tags, StreamSift shows them in **Now Playing** and your phone’s media controls. If a title tag is missing, StreamSift uses the result name. Expand **Comment** in **Now Playing** to read an embedded ID3 comment when available. StreamSift remembers the speed for files and plays live radio at normal speed.

Use **Sleep Timer** on iPhone or **Timers** on Android to set a duration. The player fades out before it stops. Android also offers a radio alarm from your live-radio favourites.

## Favourites and result actions

Use a result’s accessibility actions in VoiceOver or TalkBack to add it to **Favourites** or copy its address. **Open in Browser** opens the source page or the audio address. Touch and hold a result to open its menu. Android also offers **Download** for finite audio files.

Open **Favourites** from the toolbar. Items you add in the app appear under **Saved in StreamSift**. Imported playlists appear under the file name. Importing another playlist with the same name adds its new entries to that group. Activate a group's heading to expand or collapse it.

Choose a favourite to play it within its group, or use **Favourites Actions** to play a random item from the whole library. **Now Playing** opens the player without closing Favourites.

Choose **Edit** to select favourites. All playlists expand while you edit. Activate a playlist heading to select all of its favourites, or activate it again to clear that playlist's selection. For the whole library, choose **Edit Actions**, then **Select All**. Use **Delete Selected** at the bottom and confirm. Use **Move to Position** or **Delete Favourite** from an item's accessibility actions or long-press menu to edit one item directly.

Use **Info** on a result or favourite to read individual details and open its links. Activate the **Playing** or **Title** row to copy the displayed title. Use **Clear Results** next to the results controls to remove the displayed and saved list.

On Android, open **Settings → Playlists and Favourites** and tap **Choose Playlists and Favourites Folder**. Place M3U, M3U8 or PLS files in its **Import** folder. StreamSift imports new or changed playlists when you return to the app. Turn on **Automatic favourites backups** to keep up to 20 grouped snapshots for this installation in **Backups**. To replace your favourites, choose **Restore Favourites Backup** under **Favourites Actions**, then pick a backup and confirm.

To sync with another device, choose the same folder there and on Android. Use **Sync Favourites Now** on the device you edited, wait for your folder provider to finish syncing, then run it on the other device. The first sync combines libraries. If there are changes on both devices, StreamSift asks before merging. If you previously chose separate Files and sync folders, StreamSift keeps using them until you choose one folder in Settings. Files in your previous locations remain available through your file browser.

Use **Favourites Actions** to import M3U, M3U8 or PLS files, or export **StreamSift Favourites.m3u8**. The exported playlist combines the groups into a single list for use on other devices and in other apps.

StreamSift saves supported HTTPS entries immediately. It checks legacy HTTP addresses in the background and adds verified HTTPS replacements to the same playlist. Open **Favourites Actions → Import Results** for progress and reasons why entries were skipped. Deleting favourites cancels pending checks.

When you import a playlist exported by StreamSift, only addresses missing from all your groups are added to **Saved in StreamSift**. Other playlists keep their own membership, so one station can still appear in more than one named playlist.

## Settings and appearance

**Open Manual** is the first button in Settings on iPhone and Android.

Under **Display**, choose **System**, **Light**, or **Dark**. **System** follows your phone’s appearance. You can also display underscores as spaces in result names. **Search Feedback** controls sounds and haptics.

Under **About**, expand **About StreamSift** to find the developer credit, app version and build number. **Privacy** explains what the app stores on your phone and what it sends when you search or play audio.

On iPhone, expand **Tip Jar** under **Support StreamSift** to see the optional tips in Settings. Select **Tip Jar** again to collapse it.

## iPhone shortcuts

Touch and hold the StreamSift icon for **Search**, **Resume Last Played**, or **Sleep Timer**. To use Siri, say **“Search in StreamSift”** and give the station name, podcast title or web address when asked.

## Android media controls

Expand the system media controls to add the selected station to Favourites or remove it, even while paused. If your assistant sends Android’s media search command to StreamSift, you can request a station by name or ask for a favourite station. Voice command routing depends on your assistant.

You can also share an M3U, M3U8 or PLS file to StreamSift and confirm the import. If your file app does not show StreamSift in the share list, use Import Favourites in StreamSift.

## Android updates

Turn on **Check for updates at startup** under **Settings → App Updates** to see an update offer when you open StreamSift. The switch starts off. You can also use **Check for Updates** any time.

Go to **Settings → App Updates → Check for Updates**. When **Download Update** is offered on Android 10 or later, choose it to save a verified update to Downloads. Choose **Open Downloads**, select the StreamSift APK and confirm the update in Android. **Open Release Page** lets you download it in your browser and also works on Android 8 and 9.

## Credits

StreamSift was developed by Andre Louis with help from GPT Codex. The [StreamSift repository](https://github.com/OnjLouis/StreamSift) has source code, releases and issue reporting.
