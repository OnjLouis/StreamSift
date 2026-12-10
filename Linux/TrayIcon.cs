using Tmds.DBus;

namespace StreamSift;

internal sealed class TrayIcon(Action open, Action quit) : IDisposable, IStreamSiftStatusNotifierItem
{
    private const string WatcherService = "org.kde.StatusNotifierWatcher";
    private const string WatcherPath = "/StatusNotifierWatcher";
    private const string IconName = "multimedia-player";
    private static readonly TimeSpan BusTimeout = TimeSpan.FromSeconds(3);
    private readonly TrayMenu menu = new(open, quit);
    private Connection? connection;
    private string? watcherOwner;
    private bool refreshing;
    private volatile bool disposed;
    private volatile bool isAvailable;

    public ObjectPath ObjectPath => new("/StatusNotifierItem");
    internal bool IsAvailable => isAvailable;

    internal async Task RefreshAsync()
    {
        if (refreshing || disposed) return;
        refreshing = true;
        try
        {
            // Keep D-Bus replies independent of GTK's main loop, including at startup.
            await Task.Run(RefreshConnectionAsync);
        }
        finally
        {
            refreshing = false;
            if (disposed) Disconnect();
        }
    }

    private async Task RefreshConnectionAsync()
    {
        try
        {
            var bus = connection;
            if (bus == null)
            {
                if (Address.Session is not { Length: > 0 } address) return;
                connection = bus = new Connection(address);
                await bus.ConnectAsync().WaitAsync(BusTimeout);
                if (disposed) return;
                await bus.RegisterObjectsAsync([this, menu]).WaitAsync(BusTimeout);
            }
            if (disposed) return;
            var owner = await bus.ResolveServiceOwnerAsync(WatcherService).WaitAsync(BusTimeout);
            if (disposed) return;
            if (owner == null)
            {
                isAvailable = false;
                watcherOwner = null;
                return;
            }
            var watcher = bus.CreateProxy<IStreamSiftStatusNotifierWatcher>(owner, new ObjectPath(WatcherPath));
            if (!await watcher.GetAsync<bool>("IsStatusNotifierHostRegistered").WaitAsync(BusTimeout))
            {
                isAvailable = false;
                watcherOwner = null;
                return;
            }
            if (disposed) return;
            if (owner != watcherOwner)
                await watcher.RegisterStatusNotifierItemAsync(ObjectPath.ToString()).WaitAsync(BusTimeout);
            if (disposed) return;
            watcherOwner = owner;
            isAvailable = true;
        }
        catch (Exception error) when (error is DBusException or ConnectException or DisconnectedException or IOException or TimeoutException
            or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            Disconnect();
        }
    }

    private void Disconnect()
    {
        isAvailable = false;
        watcherOwner = null;
        connection?.Dispose();
        connection = null;
    }

    public void Dispose()
    {
        disposed = true;
        menu.Dispose();
        if (!refreshing) Disconnect();
    }

    public Task ActivateAsync(int x, int y) => menu.RunAsync(open);
    public Task SecondaryActivateAsync(int x, int y) => menu.RunAsync(open);
    public Task ContextMenuAsync(int x, int y) => menu.RunAsync(open);
    public Task ScrollAsync(int delta, string orientation) => Task.CompletedTask;

    public Task<object> GetAsync(string property) => Task.FromResult(Properties[property]);
    public Task<IDictionary<string, object>> GetAllAsync() => Task.FromResult(Properties);

    private static IDictionary<string, object> Properties { get; } = new Dictionary<string, object>
    {
        ["Category"] = "ApplicationStatus",
        ["Id"] = "streamsift",
        ["Title"] = Program.Name,
        ["Status"] = "Active",
        ["IconName"] = IconName,
        ["ToolTip"] = (IconName, Array.Empty<(int, int, byte[])>(), Program.Name, "Open StreamSift or exit."),
        ["ItemIsMenu"] = false,
        ["Menu"] = new ObjectPath("/Menu")
    };

    private sealed class TrayMenu(Action open, Action quit) : IStreamSiftTrayMenu, IDisposable
    {
        private const int OpenItem = 1, ExitItem = 2;
        private static readonly IDictionary<string, object> MenuProperties = new Dictionary<string, object>
        {
            ["Version"] = 4u, ["TextDirection"] = "ltr", ["Status"] = "normal", ["IconThemePath"] = Array.Empty<string>()
        };
        private static readonly Dictionary<int, IDictionary<string, object>> Items = new()
        {
            [0] = new Dictionary<string, object> { ["children-display"] = "submenu" },
            [OpenItem] = new Dictionary<string, object> { ["label"] = "Open StreamSift" },
            [ExitItem] = new Dictionary<string, object> { ["label"] = "Exit StreamSift" }
        };
        private bool disposed;

        public ObjectPath ObjectPath => new("/Menu");

        public Task<(uint Revision, (int Id, IDictionary<string, object> Properties, object[] Children) Layout)>
            GetLayoutAsync(int parentId, int recursionDepth, string[] properties)
        {
            object[] children = parentId == 0 && recursionDepth != 0
                ? [(OpenItem, ItemProperties(OpenItem, properties), Array.Empty<object>()),
                   (ExitItem, ItemProperties(ExitItem, properties), Array.Empty<object>())]
                : [];
            return Task.FromResult((1u, (parentId, ItemProperties(parentId, properties), children)));
        }

        public Task<(int Id, IDictionary<string, object> Properties)[]> GetGroupPropertiesAsync(int[] ids, string[] properties) =>
            Task.FromResult((ids.Length == 0 ? Items.Keys.AsEnumerable() : ids.Where(Items.ContainsKey))
                .Select(id => (id, ItemProperties(id, properties))).ToArray());

        public Task<bool> AboutToShowAsync(int id) => Task.FromResult(false);

        public Task EventAsync(int id, string eventId, object data, uint timestamp) =>
            eventId == "clicked" ? id switch
            {
                OpenItem => RunAsync(open),
                ExitItem => RunAsync(quit),
                _ => Task.CompletedTask
            } : Task.CompletedTask;

        public Task<object> GetAsync(string property) => Task.FromResult(MenuProperties[property]);
        public Task<IDictionary<string, object>> GetAllAsync() => Task.FromResult(MenuProperties);

        internal Task RunAsync(Action action)
        {
            GLib.Functions.IdleAdd(GLib.Constants.PRIORITY_DEFAULT_IDLE, () =>
            {
                if (!disposed) action();
                return false;
            });
            return Task.CompletedTask;
        }

        public void Dispose() => disposed = true;

        private static IDictionary<string, object> ItemProperties(int id, string[] properties) =>
            properties.Length == 0 ? Items[id] : Items[id].Where(item => properties.Contains(item.Key))
                .ToDictionary(item => item.Key, item => item.Value);
    }
}

[DBusInterface("org.kde.StatusNotifierItem")]
public interface IStreamSiftStatusNotifierItem : IDBusObject
{
    Task<object> GetAsync(string property);
    Task<IDictionary<string, object>> GetAllAsync();
    Task ActivateAsync(int x, int y);
    Task SecondaryActivateAsync(int x, int y);
    Task ContextMenuAsync(int x, int y);
    Task ScrollAsync(int delta, string orientation);
}

[DBusInterface("org.kde.StatusNotifierWatcher")]
public interface IStreamSiftStatusNotifierWatcher : IDBusObject
{
    Task<T> GetAsync<T>(string property);
    Task RegisterStatusNotifierItemAsync(string service);
}

[DBusInterface("com.canonical.dbusmenu")]
public interface IStreamSiftTrayMenu : IDBusObject
{
    Task<object> GetAsync(string property);
    Task<IDictionary<string, object>> GetAllAsync();
    Task<(uint Revision, (int Id, IDictionary<string, object> Properties, object[] Children) Layout)>
        GetLayoutAsync(int parentId, int recursionDepth, string[] properties);
    Task<(int Id, IDictionary<string, object> Properties)[]> GetGroupPropertiesAsync(int[] ids, string[] properties);
    Task<bool> AboutToShowAsync(int id);
    Task EventAsync(int id, string eventId, object data, uint timestamp);
}

