[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace StreamSift;

internal static class Program
{
    internal const string Name = "StreamSift";
    internal const string ApplicationId = "me.onj.StreamSift";
    internal const string IconName = "me.onj.StreamSift";
    internal static string Version { get; } = typeof(Program).Assembly.GetName().Version!.ToString(3);
    internal static string AboutText => $"{Name} {Version} for Linux\nDeveloped by Andre Louis with help from GPT Codex.\nArtwork by Alice Louis";

    private static int Main(string[] args)
    {
        if (args is ["--self-test"]) return SelfTest.Run();
        if (args is ["--version"]) { Console.WriteLine($"{Name} {Version}"); return 0; }
        Gtk.Module.Initialize();
        // Screen readers and desktops list the app by this name rather than "dotnet".
        GLib.Functions.SetPrgname(Name);
        GLib.Functions.SetApplicationName(Name);
        var app = Gtk.Application.New(ApplicationId, Gio.ApplicationFlags.DefaultFlags);
        MainWindow? window = null;
        app.OnActivate += (_, _) =>
        {
            // A second launch brings the existing window forward.
            if (window != null) { window.Window.Present(); return; }
            AddIconSearchPath();
            window = new MainWindow(app);
            window.Show();
        };
        return app.RunWithSynchronizationContext([]);
    }

    private static void AddIconSearchPath()
    {
        // Lets an unpacked build find its own icon before it is installed.
        var display = Gdk.Display.GetDefault();
        if (display == null) return;
        var icons = Path.Combine(AppContext.BaseDirectory, "icons");
        if (Directory.Exists(icons)) Gtk.IconTheme.GetForDisplay(display).AddSearchPath(icons);
    }
}
