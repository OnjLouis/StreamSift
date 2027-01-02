namespace StreamSift;

internal static class Program
{
#if STREAMSIFT_WINDOWS7
    internal const string Name = "StreamSift for Windows 7";
#else
    internal const string Name = "StreamSift";
#endif
    internal static string Version { get; } = typeof(Program).Assembly.GetName().Version!.ToString(3);
    internal static string AboutText => $"{Name} {Version}\r\nDeveloped by Andre Louis with help from GPT Codex.\r\nArtwork by Alice Louis";

    [STAThread]
    private static int Main(string[] args)
    {
#if STREAMSIFT_WINDOWS7
        DirectoryClient.Identify("Windows7", Version);
#else
        DirectoryClient.Identify("Windows", Version);
#endif
        ApplicationConfiguration.Initialize();
        bool checkingControls = args is ["--check-controls"];
        bool updateWorker = args.FirstOrDefault() == "--apply-update";
        using var instance = checkingControls || updateWorker ? null : new SingleInstance();
        if (instance?.BecomePrimary() == false)
        {
            // An ordinary launch can win the race to reopen after an update.
            AppUpdate.CleanPreviousJobAsync(args).GetAwaiter().GetResult();
            return 0;
        }
        var preferences = checkingControls ? new Preferences() : Preferences.Load(Preferences.UserDirectory);
        WindowsAppearance.Initialize(checkingControls ? AppearanceMode.Light : preferences.Appearance);
        if (AppUpdate.Run(args)) return 0;
        _ = AppUpdate.CleanPreviousJobAsync(args);
        using var window = new MainForm(readHistory: !checkingControls, currentPreferences: preferences);
        if (checkingControls) return window.CheckControls();
        instance?.Listen(window);
        Application.Run(window);
        return 0;
    }
}
