# StreamSift mobile manual

StreamSift finds live radio, podcasts and public audio files and plays them in the app. It works with VoiceOver and TalkBack.

[Open the mobile manual on onj.me](https://onj.me/streamsift/manual.html) to jump to your device guide or any shared topic.

## Find and play audio

On iPhone, iPad and Android, StreamSift checks for a new Radio Browser catalogue in the background when you open the app. It reuses a copy less than a day old. If the download fails, it can still check stations from the previous catalogue for up to 30 days. Playing radio always needs an internet connection.

A checkmark and a change of colour on **Filter and Sort** mean you have changed the format or order. VoiceOver and TalkBack read the choices. Use **Reset Filters and Sort** to show all formats in the original order. Radio Receivers has a separate reset for receiver type, country, guest tuning and order. It leaves the search text alone.

1. Enter a station name, call sign, genre, podcast title or public HTTPS address in the search field.
2. Press **Search** on your phone's keyboard. Use **Cancel** to stop an active search.
3. Choose a verified result to play it. The spinner and **Searching…** show that StreamSift is still checking for more. Tap the playing item again to pause or resume.

Type a genre such as **Afrobeats**, **Drum and Bass**, **Soca** or **Hindustani** to find live radio. Open **Genres** in the toolbar for the alphabetical list. Type in **Filter genres** to narrow the list, then choose a genre. To find a specific station, try its full name or call sign, such as **Jazz FM**, **FIP** or **BBC Radio 4**.

Try **StroongeCast** for a podcast. StreamSift checks radio directories in parallel and can also look for public podcast feeds using [Podcast Index](https://podcastindex.org/) and Apple Podcasts. An exact podcast title can come back while station checks continue. You can also type part of a title, such as **Casefile True Crim**. If several shows match, **Choose a Podcast** lists their titles and publishers. Choose a show to open its feed. Use **Filter and Sort → Choose Another Podcast** to return to the picker.

You can also search a direct audio link, a media directory, a podcast feed or a webpage with supported audio. Try a hashtag such as **#StroongeCast**. If a website scan finds nothing, StreamSift automatically checks the public radio directory for that site. Try [Global's public radio directory](https://media-ice.musicradio.com/) for a list of live streams, or the [Sounds of Changes catalogue](https://www.soundsofchanges.eu/sounds/) for named recordings. For Sounds of Changes, you can use a filtered catalogue page or an individual recording page.

Use **Filter and Sort** to choose a format or change the order. A new sort brings the first result into view. Podcast episodes show their duration and publication date when the feed provides them. You can sort by either value, or choose **Played first** or **Unplayed first**. Finished episodes get a checkmark and are announced as **Played**. Open **Episode Details** from a result's actions to read a longer episode comment.

**Play Random** picks from the results you're viewing. **Recent Searches** lets you repeat a successful search. Pull down from the top of the results, or choose **Refresh Results** in Filter and Sort, to refresh the current search or podcast feed. Refresh keeps the existing list visible while it runs. **Clear Results** removes the displayed and saved list, even when a folder contains only subfolders.

## Radio Receivers and podcast subscriptions

Open **Radio Receivers** on the main toolbar or search for **fmdx.org**. Use **Filter and Sort Receivers** to filter by receiver type, country or guest tuning access and to change the order. **Play Random** uses the filtered list. Search by name or location, or paste a supported receiver address directly, including one on your own network.

Show offline receivers includes listings that have stopped reporting to the directory. StreamSift normally hides them after two checks more than a day after their last report. If the status service is unavailable, the normal listings remain available. Your favourites are unaffected.

FM-DX can show RadioText in Now Playing. Open Info for transmitter details when the receiver supplies them. Transmitter matches are estimates.

Filter receivers by Airband, PMR446 or GMRS to find advertised coverage. A matching receiver may cover only part of the band or have a different profile active. Reception depends on the antenna and location. Hide shared tuners excludes FM-DX and OpenWebRX, where a change can affect other listeners.

On OpenWebRX, a profile sets the band you can tune. You can change it in **More Tuning Options** under **Receiver profile**, or directly in the Frequency Directory.

While a receiver is playing, open **Tune** from its picker or **Now Playing** when guest tuning is available. For a saved receiver, Tune is also beside Now Playing in **Favourites**. Use the **Frequency step** and **Frequency** wheels or enter a frequency with the decimal keypad. The tuner shows the live frequency and any available station name. **Force mono** can help with weak FM-DX reception on receivers that support it. FM-DX changes apply to everyone listening to that receiver.

To use a receiver's own web player, touch and hold its row in **Radio Receivers**, then choose **Open Receiver Website** on iPhone and iPad or **Open in Browser** on Android. VoiceOver and TalkBack offer the same commands as row actions.

Choose **KiwiSDR** under **Receiver Type** for shortwave receivers. Tune includes a **Mode** wheel for AM, SSB, CW and narrowband FM. SAS and QAM play both stereo channels. Enter exact frequencies in MHz. Choose **Automatic** under **Frequency step** to use the receiver's band spacing where available, or select a manual step such as 9 kHz or 12.5 kHz. KiwiSDR tuning applies to your own listening session. StreamSift checks whether the operator allows external playback before connecting.

See the [KiwiSDR mode glossary](https://onj.me/streamsift/kiwisdr.html) for what each mode means and when to use it.

OpenWebRX squelch mutes signals below your chosen radio signal level. StreamSift remembers the threshold when you resume or reopen the same receiver on the same band. Switching receivers or changing bands clears it. Set squelch to its lowest value to hear weak signals again.

On iOS, **Read Signal Level** is at the top right of Tune for FM-DX receivers that report signal strength. For OpenWebRX and KiwiSDR, it is at the top right of **More Tuning Options**. Press it to hear the latest reading in VoiceOver. **Narrow bandwidth** changes the filter immediately, or as soon as the receiver reconnects. OpenWebRX keeps the full filter while a decoder is active. Use the Apply button for squelch, decoder and tone changes.

Open a podcast feed and choose **Subscribe** at the top of its filter and sort panel. Open **Searches and Podcasts → Podcasts** to return to it. The **Searches** tab keeps your recent queries. Both tabs remember where you left off.

In **Now Playing**, use **Remove from Favourites** to remove a saved item. **Play Random** uses the active playback queue, which StreamSift can restore after relaunch.

Choose **UberSDR** or **PhantomSDR** in the receiver type filter, or search the receiver list by name. Tune uses the receiver’s frequency range and available modes. UberSDR needs guest access and PhantomSDR needs its Kiwi bridge enabled. If a receiver is busy or unavailable, try another one.

When playing a podcast on iPhone, iPad or Android, open **Now Playing** to see the episode artwork. StreamSift uses the show's cover if the episode has no suitable image.

## Move through long lists

Drag the scroll bar to move quickly through long results, radio receivers or frequency listings. With VoiceOver, find **Scroll position** and swipe up or down to move ten percentage points at a time. In Genres, use the alphabetical index to jump to a letter.

## Browse folders

On public file indexes, shared Dropbox pages and public Google Drive folders, open a folder above the tracks. Choose **Up one level** beside Random to return, or use a two-finger scrub with VoiceOver on iPhone and iPad or Back on Android. The button stays visible while you scroll. A partial listing means more files may be available on the website. Playback and Random skip folders. For Google Drive, use a public folder or file link that allows downloads without signing in. Browsing inside a folder leaves your recent searches unchanged. StreamSift can remember the last file and position on this device for supported Dropbox and Google Drive links. Turn on **Resume playback on launch** to continue automatically if the file was playing. The share must still work and support seeking.

## Frequency Directory

The directory only shows frequencies within the receiver’s **active band**. For example, a receiver listed under Airband might open on shortwave. Searching for 121.5 MHz there will find nothing until you switch to a profile that covers 121.5 MHz.

If OpenWebRX offers several profiles, choose **Change band** in the directory. Select a profile and confirm the change. This can affect everyone using the tuner. The directory updates in place and keeps your search and filters.

Still missing a listing? Check the active range, clear the search and try All types. Turn off Scheduled now, Favourites only and Receiver country only. Reception depends on location, time and the antenna.

On a KiwiSDR, Web-888, UberSDR, compatible PhantomSDR or OpenWebRX receiver, choose **Tune**, then **Frequency Directory**. Search by name, mode, country, language, MHz or kHz. Try **7-8** to browse a range in MHz, or **7880 Germany** to hear weather fax tones. Selecting that listing sets 7.8781 MHz USB. Some signals are data, so you may hear tones rather than voices.

The directory selects the current frequency when it matches a listing. **Receiver country only** starts on for recognised locations and follows you between receivers. Clear it in **Filter and sort** to search worldwide. StreamSift remembers your choice. Relayed broadcasts use the transmitter country when known.

StreamSift remembers the signal type, sort order, Scheduled now and Favourites only. Now Playing can show a scheduled transmission when the frequency, mode and UTC time match. The schedule cannot confirm which station you can hear.

**Compact view** combines listings on the same frequency and mode. Details include the individual stations and times. Previous, Random and Next move between different tunings in the filtered list on the same receiver.

Use **Filter and sort** to choose a type, see scheduled signals or show only favourite frequencies. Tap a listing to tune its frequency and mode together. On iPhone and iPad, choose More Info to read the notes. VoiceOver also has a shortcut to add or remove a favourite. On Android, touch and hold a row for details and favourites. Tap a listing in Details to copy just that station and its schedule. With VoiceOver or TalkBack, double-tap. The top-right favourite button saves or removes the frequency and mode. Use Back to return to the directory. Frequency favourites are local to this device and separate from favourite receivers.

Personal SDRs share the last successfully chosen frequency and mode on this device. Try tuning a Kiwi to 7.1 MHz LSB, then opening a Web-888. If it supports those settings, it starts there too. Unsupported settings leave the saved choice intact. FM-DX is shared, so connecting never retunes it.

Listings use [EiBi](http://www.eibispace.de/) schedules and selected amateur frequencies. Times are UTC. The schedule tells you what may be on air. Reception depends on the receiver and local conditions. StreamSift checks onj.me for a signed schedule at most once a day. You can browse the saved listings offline. Listening still needs an internet connection. Your searches, saved frequencies and tuning history stay on your device.

## Playback and timers

Use **Previous**, **Play/Pause** and **Next**. Open **Now Playing** for the current item, or choose **Add to Favourites** there to save it while browsing other results. For audio files, you can seek, change speed or volume, repeat the file or turn on auto-advance.

Under **Settings → Playback**, you can resume playback on launch or keep the current audio playing while the next item buffers. Set **Skip forward** and **Skip back** separately to 5, 10, 15, 30 or 60 seconds. With **Headphone skip for podcasts** enabled, the headphones and system Previous and Next controls seek by those amounts during a podcast. Previous and Next in StreamSift still change episodes.

StreamSift remembers your position in up to 100 unfinished audio files and podcast episodes on the device. Select the episode again to resume it. Episode progress and Played status can survive changes to the audio link when the podcast feed provides a stable episode ID. Finishing an item clears its saved position. Live radio rejoins the current broadcast.

**Now Playing** and your phone's media controls show available title, artist and album tags. StreamSift uses the result name when there is no title tag. Expand **Comment** in Now Playing to read an embedded ID3 comment when available. File playback speed is remembered. Live radio plays at normal speed.

Set a duration under **Sleep Timer** on iPhone or **Timers** on Android. StreamSift fades the audio out before stopping.

## Favourites and playlists

Use a result's VoiceOver or TalkBack actions to add it to **Favourites**, copy its address, or choose **Open in Browser**. You can also touch and hold a result to open its menu. **Info** shows the source page, playback address and available metadata. Select the **Playing** or **Title** row in Info to copy the title.

Open **Favourites** from the toolbar. Items you add appear under **Saved in StreamSift**. Imported playlists appear under their file names. Importing a playlist with the same name adds its new entries to that group. Use a group's heading to expand or collapse it.

When you play a favourite, Previous and Next use its playlist group. Use **Favourites Actions** to play a random item from the whole library. You can open **Now Playing** while browsing Favourites.

Choose **Edit** to expand the groups and select items. Activate a group heading to select its items or clear the selection. For the whole library, choose **Edit Actions → Select All**. Use **Delete Selected** at the bottom to remove the selection after confirming. With one item selected, **Edit Actions** also offers **Rename**. Use **Move to Position** in an item's accessibility actions or long-press menu for a longer move. **Delete Favourite** removes an individual item after confirmation.

To save a public M3U, M3U8, PLS or XSPF playlist as one favourite, open a result’s Info and choose **Add Playlist to Favourites** below **Found on**. Saved playlist links appear first in each group while browsing. Tap one to load its latest stations in search results. Edit shows the original order. Random and Next skip saved playlists.

Public live radio links can use HTTP or HTTPS, including stable HLS addresses ending in **.m3u8**. Save the station link itself. Individual audio segments cannot be saved as stations. StreamSift skips temporary links, credentials and unknown parameters. Shared folders and manual exports include stable public HTTP and HTTPS radio stations and receivers. Update each device to sync HTTP stations. Apple Watch and Apple TV still require HTTPS for ordinary radio playback. A station that moves or goes offline can stay in Favourites. Search again for its new address if it stops playing.

Use **Favourites Actions** to import M3U, M3U8 or PLS, or export **StreamSift Favourites.m3u8**. The export includes all groups as one list. StreamSift adds supported HTTPS entries immediately and looks for verified HTTPS replacements for legacy HTTP links in the background. Choose **Import Results** for progress and reasons why entries were skipped. Deleting favourites cancels pending checks.

Use the same import command for an OPML file from another podcast app. StreamSift adds public HTTPS feeds under **Searches and Podcasts → Podcasts**, keeps your existing subscriptions and reports skipped feeds. You can also put an OPML file in the **Import** folder. Use **Export Favourites** to save **StreamSift Podcasts.opml**. On Android, select the podcast format when both kinds of export are available. On iPhone and iPad, the file picker saves both lists together when you have favourites and subscriptions.

On Apple Watch and Apple TV, enter a public HTTPS address ending in .opml in Search. Select a feed to see available episodes. The imported list is saved on that device and appears when you reopen Search.

Reimporting a StreamSift export adds only addresses missing from all your groups to **Saved in StreamSift**. Named playlist imports keep their own membership. An address can appear in more than one group, with duplicates skipped within each group.

To share favourites between devices, go to **Settings → Playlists and Favourites → Choose Playlists and Favourites Folder** and select the same synced folder on each device. If you see **StreamSift Shared Favourites** inside it, choose the parent folder to keep imports and backups together. Selecting **StreamSift Shared Favourites** itself also works for favourites sync.

After an edit, choose **Sync Favourites Now** on that device. Once the file provider has transferred the changes, do the same on the other device. The first sync combines the libraries. Later syncs ask before merging edits made on both devices. Automatic backups and playlist import folders are described under each device below.

## Settings and appearance

**Open Manual** is the first button in Settings. Under **Display**, choose **System**, **Light** or **Dark**, and choose whether to display underscores as spaces in result names. **Search Feedback** has separate settings for sounds and haptics.

Under **About**, expand **About StreamSift** for the app version, build number and credits. **Privacy** describes the information saved on your device and what gets sent when you search or play audio.

## iPhone and iPad

### Using StreamSift with Siri

Say **Siri**, then one of the phrases below. Include **StreamSift** to help Siri pick the right app. Replace the sample station with the station you want.

- **Play a station in one request.** “Play Smooth Lounge Global Radio with StreamSift”. For a call sign such as FIP, saying the letters **F I P** separately can help.
- **Play a station when prompted.** “Play radio in StreamSift” or “Play a radio station in StreamSift”. Give the station name when Siri asks.
- **Play a random favourite.** “Play a favourite station in StreamSift” or “Pick a favourite station in StreamSift”. StreamSift picks from your saved live radio stations.
- **Resume the last item.** “Resume StreamSift” or “Keep listening in StreamSift”. Live stations rejoin the broadcast. Files and podcasts resume at the saved position when available.
- **Save the current station.** “Favourite the current station in StreamSift” or “Save this station in StreamSift”. You can also say “Favourite this stream in StreamSift”. This works while a station is playing or paused. The system Now Playing controls can also offer **Favourite**.
- **Search for a station, podcast or public audio.** “Search in StreamSift”. Give the name or web address when prompted. StreamSift opens to show the search results. Siri may ask you to unlock the device.

If Siri picks another app or mishears a station, try **Play radio in StreamSift** and give the station name in a separate reply. Open Apple's **Shortcuts** app and find **StreamSift** to see its app shortcuts.

### Home Screen and external keyboard

Touch and hold the StreamSift Home Screen icon for **Search**, **Resume Last Played** or **Sleep Timer**.

- **Command+1** focuses Search. **Command+Return** searches. **Command+R** refreshes. **Command+L** opens Filter and Sort.
- **Command+Option+G** opens Genres. **Command+B** opens Favourites. **Command+Shift+R** plays a random result. **Command+Comma** opens Settings.
- **Space** plays or pauses from the main screen when you aren't editing Search. **Command+3** opens Now Playing. **Command+D** saves the current item. **Command+W** closes Now Playing.
- **Command+Period** cancels editing or a running search. The on-screen **Cancel** is below the search field. Cancelling an edit restores the previous text and dismisses the keyboard.

### Display and playback

On iPhone, turn on **Landscape visualiser** under **Settings → Display**. On iPad, choose **Sideways** or **Always**. While audio plays, **Show Results** switches back to the list and **Show Visualiser** switches to the spectrum. Starting a search opens its results. Rotation keeps the audio and search in place. **Reduce Motion** turns off the animation.

After an audio interruption, StreamSift can resume when iOS returns control. A manual pause is preserved. On iPhone and iPad, StreamSift can play live Ogg Opus streams as well as supported MP2, MP3 and AAC radio.

### Files, backups and Tip Jar

Share an M3U, M3U8 or PLS playlist from Files or another app using **Open in StreamSift**. StreamSift asks before adding the entries. You can also drop the file into **Files → On My iPhone → StreamSift → Import**. On iPad, use **On My iPad**. StreamSift checks this folder on return to the app and imports new or changed playlists. Use **Import Favourites** to import an unchanged file again.

To reorder a favourite, enter **Edit** and use its drag handle or **Move to Position**. Turn on **Automatic favourites backups** under **Settings → Playlists and Favourites**. The most recent 20 backups are under **StreamSift → Backups** in Files and preserve groups, names and order. Use **Favourites Actions → Restore Favourites Backup** to replace the library from a backup. Copy a backup to iCloud Drive or another location to keep it separately from the app.

Expand **Tip Jar** under **Settings → Support StreamSift** for optional tips.

### CarPlay

Look for the playing indicator beside the active item in Favourites. Choose **Now Playing** to see the title and playback controls.

Open **StreamSift** on the CarPlay display. Choose **Resume** to return to the last item, or open a playlist in **Favourites** and pick an item. CarPlay's **Now Playing** screen provides the playback controls. Previous and Next move through the selected playlist.

### Apple Watch

When a public folder includes subfolders, open one to browse its contents. Choose **Up one level** to return to the previous listing.

In the Watch app on your iPhone, choose a face and a compatible complication slot, then select **StreamSift**. Tap the radio symbol or the StreamSift label on your watch face to open the app. Circular, corner, inline and rectangular slots are supported.

After installing StreamSift on your Watch, open the app on the paired iPhone to sync favourites. Each group shows how many favourites are available on the Watch out of the total saved on your iPhone. Open receivers, playlist links and HTTP stations on the iPhone. On the Watch, open a playlist or choose **Find Stations** or **Genres**. Search by typing or dictating. Audio plays directly from the Watch on the output selected by watchOS, including the built-in speaker on supported models.

Current audio continues while a new station buffers. The Watch supports live MPEG Layer II radio. Pausing live radio closes the connection so Play rejoins the current broadcast. Paused files keep their position. Open **Now Playing** to see the station and any track title it supplies, or the podcast cover when available. Adjust StreamSift volume with the Digital Crown there, or use the **Playback volume** control. Use **Add to Favourites** to save a station to your paired iPhone. The Watch can queue that request until it reconnects.

Watch **Settings** offers **Search sounds** and **Search haptics**. During a search, you can use **Cancel Search**. **Device Playback Controls** opens Apple's controls for the active audio source, including your paired iPhone.

On iPhone, turn on **Sync recent searches with Apple Watch** in **Settings → Search Feedback**. Open **Recent Searches**, next to **Find Stations** on the Watch, to see playable results from recent iPhone searches. Your current search can appear when you turn the setting on. New searches are shared after they finish. The Watch shows supported public links. For larger result lists or links that expire, use the iPhone. Clearing Recent Searches on the iPhone or turning the setting off clears the shared list when the devices reconnect.

In **Settings → Playback**, enable **Sync podcast positions with Apple Watch** if you want to continue supported episodes between devices. **Continue Podcast** opens the most recent eligible episode on the Watch. Saved positions sync when the devices reconnect. Open the episode again to use the latest position. A supported episode needs a public HTTPS playback link the Watch can keep. Pause playback on the first device before continuing on the other.

On the Watch, you can tell Siri **“Play radio in StreamSift”** or **“Play a radio station in StreamSift”**, then give a station name. Say **“Play a favourite with StreamSift”** to choose a saved item by name, **“Play a random favourite in StreamSift”** to pick one at random, or **“Resume StreamSift”** to return to the last item.

## Android

### Listening and downloads

Use a result's TalkBack actions or touch-and-hold menu to **Download** a finite audio file. The notification playback controls can offer **Add to Favourites** or **Remove from Favourites** for the current radio station.

An Android assistant that supports sending media search requests to StreamSift can open a named radio station or pick a saved live station. Try asking it to play a named station using StreamSift. Availability depends on your assistant and its Android media support. You can also use keyboard dictation in StreamSift's search field.

Under **Settings → Display**, turn on **Landscape visualiser**, then rotate the phone while listening. For supported files, enable it before starting the file. **Show Results** puts the list and controls side by side. **Show Visualiser** returns to the spectrum. Android's system animation setting applies to the bars. Use **Timers** for the sleep timer or to set a radio alarm from your saved live stations.

### Playlist folders and support

Choose a folder under **Settings → Playlists and Favourites**. Drop playlists into **Import** inside that folder. With **Automatic favourites backups** on, look in **Backups** in the same folder. Use **Favourites Actions → Restore Favourites Backup** to restore a saved library. To reorder a favourite in Edit mode, touch and hold it or use its TalkBack actions and choose **Move to Position**.

**Donate** is under **Settings → Support StreamSift**.

### Android updates

If you installed StreamSift from Google Play, use Google Play to manage updates.

For the version downloaded from GitHub, go to **Settings → App Updates** and enable **Check for updates at startup** to get an update offer when you open StreamSift. You can also choose **Check for Updates** manually.

On Android 10 or later, choose **Download Update** to save a verified update to Downloads. Choose **Open Downloads**, select the StreamSift APK and confirm the update in Android. **Open Release Page** lets you download it in your browser and also works on Android 8 and 9.

## Apple TV

In Radio Receivers, start a compatible personal receiver and open **Tune → Frequency Directory**. Search for a station or frequency. Turn on **Compact view** to group listings, or turn off **Receiver country only** to browse worldwide. Choose a listing to tune its frequency and mode. Save a frequency as a favourite to find it again.

## Credits

StreamSift includes selected station listings from [OpenStations by niftyopen](https://github.com/niftyopen/OpenStations), adapted for local search under [CC BY 4.0](https://creativecommons.org/licenses/by/4.0/).

Developed by Andre Louis with help from GPT Codex. Artwork by Alice Louis. The [StreamSift repository](https://github.com/OnjLouis/StreamSift) has the source code, releases and issue tracker.

## KiwiSDR bandwidth

From Tune, open More Tuning Options. Choose a bandwidth preset for AM, or adjust the Lower cutoff and Upper cutoff separately. Negative offsets are below the tuned frequency and positive offsets are above it. Apply Bandwidth sends the two settings together while the receiver keeps playing. Choose Mode default and apply to restore the mode’s usual filter. Changing mode restores the new mode’s default filter.

## Google Cast on Android, iPhone and iPad

Play a public MP3, AAC or live HLS radio station. Open **Now Playing**, choose **Cast**, then choose a speaker or TV on your Wi-Fi network. On iPhone or iPad, allow local network access when prompted. Android needs Google Play services.

The button names the connected device. Use Play, Pause, Previous, Next or another radio result to control playback. **Stop casting** brings a playing station back to this device. Use the speaker's own volume controls. The speaker opens the public address itself, so a station that works on your phone may still fail there. If that happens, press Play to try locally.

Podcasts, files, tunable receivers and private links play locally. Choosing one ends casting. AirPlay remains available separately through Apple's audio output controls.

## Podcast covers and receiver notes

Now Playing shows the episode cover or the show cover when the feed supplies a supported public image. If no image is available, playback and controls work as usual.

In Radio Receivers, use the **Info** action on a receiver to read the owner's description, antenna or equipment details when supplied. Use the screen reader's actions menu or press and hold the receiver.
