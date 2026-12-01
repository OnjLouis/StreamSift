# StreamSift for iPhone and Android

StreamSift finds live radio, podcasts and public audio files. It plays results in the app and works with VoiceOver and TalkBack.

## Find and play audio

1. Enter a station name, call sign, podcast title or public HTTPS address in the search field.
2. Press **Search** on your phone’s keyboard. Use **Cancel** to end an active search. On iPhone, **Cancel** while typing restores the previous search text and closes the keyboard.
3. Select a result to start playback. Select the playing item again to pause or resume it.

Try typing **StroongeCast** to find its episodes. When there is no playable radio match, StreamSift sends the name to [Podcast Index](https://podcastindex.org/) and lists public episodes from the matching show in feed order.

You can search a direct audio link, a media directory, a podcast feed or a webpage with supported audio. For example, paste the [Sounds of Changes catalogue](https://www.soundsofchanges.eu/sounds/) to find named recordings. You can also paste a filtered or paginated catalogue URL, or a single recording page. Each search scans the catalogue page you asked for.

**Filter and Sort** changes which results are shown and their order. **Play Random** picks from the results you’re viewing. **Recent Searches** lets you rerun a successful search.

Pull down from the top of the results to repeat the last search, or choose **Refresh Results** under **Filter and Sort**. Refresh keeps the format, order and current row where available. Playback continues, and cancelling a refresh keeps the previous results.

If several podcasts match, **Choose a Podcast** lists titles and publishers. Open a show to see its episodes. Open **Filter and Sort** and choose **Choose Another Podcast** to return to the picker. Refresh reloads the selected show's feed while that show is open. Episode results include duration and publication date where supplied. Both are available as sort options. Use **Episode Details** in a result's VoiceOver or TalkBack actions, or its touch-and-hold menu, to read the full episode comment.

## Playback and timers

Use **Previous**, **Play/Pause** and **Next** in StreamSift or from your phone’s media controls. **Now Playing** provides more controls for the current item. For audio files you can seek, change playback speed or volume, repeat the current file or turn on auto-advance. In **Settings → Playback**, set the skip interval, choose whether playback resumes on launch and choose whether the next item buffers before switching.

StreamSift remembers where you stopped in up to 100 unfinished audio files and podcast episodes on this device. Select one again to resume it. Finishing an item clears its saved position. Live radio starts at the current broadcast.

On iPhone, StreamSift can resume after an audio interruption when iOS returns control. If you pause playback yourself, it stays paused.

When a file supplies title, artist or album tags, StreamSift shows them in **Now Playing** and your phone’s media controls. If a title tag is missing, StreamSift uses the result name. Expand **Comment** in **Now Playing** to read an embedded ID3 comment when available. StreamSift remembers the speed for files and plays live radio at normal speed.

Use **Sleep Timer** on iPhone or **Timers** on Android to set a duration. The player fades out before it stops. Android also offers a radio alarm from your live-radio favourites.

## Favourites and result actions

Use a result’s accessibility actions in VoiceOver or TalkBack to add it to **Favourites** or copy its address. **Open in Browser** opens the source page or the audio address. Touch and hold a result to open its menu. Android also offers **Download** for finite audio files.

Open **Favourites** from the toolbar. Items you add in the app appear under **Saved in StreamSift**. Imported playlists appear under the file name. Importing another playlist with the same name adds its new entries to that group. Activate a group's heading to expand or collapse it.

Choose a favourite to play it within its group, or use **Favourites Actions** to play a random item from the whole library. **Now Playing** opens the player without closing Favourites.

Choose **Edit** to select favourites. All playlists expand while you edit. Activate a playlist heading to select all of its favourites, or activate it again to clear that playlist's selection. For the whole library, choose **Edit Actions**, then **Select All**. Use **Delete Selected** and confirm to delete the selection. With one favourite selected, **Edit Actions** also offers **Rename**.
In Edit mode, drag an iPhone reorder handle to move an item. For a longer move, use **Move to Position** from an item's accessibility actions or Android long-press menu. **Delete Favourite** removes a single item after confirmation. **Delete Selected** appears at the bottom for bulk deletion.

Open **Info** on a result or favourite through its accessibility actions or by touching and holding it. Info includes the source page, playback address and available stream or file metadata. Activate the **Playing** or **Title** row to copy the title to the clipboard. Use **Clear Results** next to the results controls to remove the displayed and saved list.

Use **Favourites Actions** to import M3U, M3U8 or PLS files, or export **StreamSift Favourites.m3u8**. The exported playlist combines the groups into a single list for use on other devices and in other apps.

StreamSift saves supported HTTPS entries immediately. It checks legacy HTTP addresses in the background and adds verified HTTPS replacements to the same playlist. Open **Favourites Actions → Import Results** for progress and reasons why entries were skipped. Deleting favourites cancels pending checks.

When you import a playlist exported by StreamSift, only addresses missing from all your groups are added to **Saved in StreamSift**. Other playlists keep their own membership, so one station can still appear in more than one named playlist.

The mobile apps accept public HTTPS addresses in playlists and skip duplicate addresses within each group.

On iPhone, you can also share a playlist file from Files or another app that offers **Open in StreamSift**. StreamSift asks before adding the entries to Favourites.

On iPhone, open **Files**, then **On My iPhone**, **StreamSift**, and **Import**. Drop M3U, M3U8 or PLS files there. StreamSift checks that folder when it comes to the foreground and imports new or changed playlists. Files stay in Import. To import an unchanged playlist again, use **Import Favourites**.

Turn on **Automatic favourites backups** in **Settings → Playlists and Favourites**. StreamSift keeps the most recent 20 backups in **On My iPhone**, **StreamSift**, **Backups**. The backups keep your playlist groups, names and order. To replace the library from a backup, choose **Restore Favourites Backup** under **Favourites Actions**, select a backup and confirm. Copy a backup to iCloud Drive or another location if you want to keep it after deleting the app.

For manual sync, go to **Settings → Playlists and Favourites** and tap or click **Choose Playlists and Favourites Folder**. Select the same synced folder on each device. StreamSift syncs favourites and their playlist groups there. On Android, use **Import** and **Backups** inside your chosen folder. On iPhone and iPad, those two folders are in the local StreamSift folder in Files. Use **Sync Favourites Now** after editing on one device, then on the other device once the provider has transferred the files. The first sync brings libraries together. Later sync checks for edits on both devices and asks before merging.

## Settings and appearance

**Open Manual** is the first button in Settings on iPhone and Android.

Under **Display**, choose **System**, **Light**, or **Dark**. **System** follows your phone’s appearance. You can also display underscores as spaces in result names. **Search Feedback** controls sounds and haptics.

Under **About**, expand **About StreamSift** to find the developer credit, app version and build number. **Privacy** explains what the app stores on your phone and what it sends when you search or play audio.

On iPhone, expand **Tip Jar** under **Support StreamSift** to see the optional tips in Settings. Select **Tip Jar** again to collapse it.

## iPhone shortcuts

Touch and hold the StreamSift icon for **Search**, **Resume Last Played**, or **Sleep Timer**.

To play a station hands-free, say **“Siri, play Smooth Lounge Global Radio with StreamSift”**, using the name of the station you want. For short names like FIP, say each letter separately. You can also say **“Tune in with StreamSift”** and give the station name when asked.

Say **“Siri, play a favourite station in StreamSift”** to pick a saved live station at random.

Say **“Siri, resume StreamSift”** to return to the last station or resume a file or podcast from its saved position.

To save the current station, say **“Siri, favourite this stream”** or **“Save this station in StreamSift.”** You can also use **Favourite** in the system Now Playing controls. The station can be playing or paused. To look for a station, podcast or web address, say **“Search in StreamSift.”**

## Android updates

Turn on **Check for updates at startup** under **Settings → App Updates** to see an update offer when you open StreamSift. The switch starts off. You can also use **Check for Updates** any time.

Go to **Settings → App Updates → Check for Updates**. If a newer Android release is available, open its GitHub release page in your browser. Download the signed APK, open it, and confirm the update in Android.

## Credits

StreamSift was developed by Andre Louis with help from GPT Codex. The [StreamSift repository](https://github.com/OnjLouis/StreamSift) has source code, releases and issue reporting.
