namespace StreamSift.Mobile;

internal static class PrivacyNotice
{
    internal const string PolicyUrl = "https://github.com/OnjLouis/StreamSift/blob/main/iOS-Privacy.md";

    internal const string Text =
        "StreamSift does not require an account and does not send usage analytics to its developer. " +
        "Settings, recent successful searches, saved results, playback position and favourites are kept on your device.\n\n" +
        "Searches and playback connect to the sites, station directory services and media hosts they use. " +
        "Those services can see ordinary connection information such as your IP address and the address requested. " +
        "When a name search finds no playable radio station, the search term goes to Podcast Index. " +
        "Each provider has its own privacy policy.\n\n" +
        "Use Recent Searches to clear saved searches. Remove individual favourites in Favourites. " +
        "Deleting StreamSift removes its app data from this device. " + FilesNotice;

#if IOS
    private const string FilesNotice = "You manage exported playlists in the Files app.";
#else
    private const string FilesNotice = "You manage exported playlists and downloads in your files app.";
#endif
}
