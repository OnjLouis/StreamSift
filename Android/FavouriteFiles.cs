using Android.App;
using Android.Content;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AndroidUri = Android.Net.Uri;

namespace StreamSift.Mobile;

internal sealed class FavouriteFiles(Context context)
{
    private const string LegacyFilesFolder = "FilesFolder";
    private const string LegacySharedFolder = "SharedFolder";
    private const string FolderKey = "PlaylistsAndFavouritesFolder";
    private const string SharedCheckpoint = "SharedCheckpoint";
    private const string BackupsKey = "AutomaticBackups";
    private const string BackupDeviceKey = "BackupDevice";
    private readonly ISharedPreferences settings = context.GetSharedPreferences("FavouriteFiles", FileCreationMode.Private)!;
    private readonly object backupLock = new();
    private (string Folder, byte[] Contents)? pendingBackup;
    private bool backingUp;

    internal string? FilesLocation => settings.GetString(FolderKey, null) ?? settings.GetString(LegacyFilesFolder, null);
    internal string? SyncLocation => settings.GetString(FolderKey, null) ??
        settings.GetString(LegacySharedFolder, null) ?? FilesLocation;
    internal string? Checkpoint => settings.GetString(SharedCheckpoint, null);
    internal bool AutomaticBackups
    {
        get => settings.GetBoolean(BackupsKey, false);
        set => settings.Edit()!.PutBoolean(BackupsKey, value)!.Apply();
    }

    internal void Remember(AndroidUri tree, ActivityFlags flags)
    {
        string value = tree.ToString()!;
        var permission = ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission;
        if ((flags & permission) != permission || context.ContentResolver == null)
            throw new IOException("Choose a folder where StreamSift can read and save files.");
        context.ContentResolver.TakePersistableUriPermission(tree, permission);
        using var change = settings.Edit()!;
        change.PutString(FolderKey, value);
        if (value != SyncLocation) change.Remove(SharedCheckpoint);
        change.Apply();
    }

    internal void SetCheckpoint(SharedFavouriteCheckpoint checkpoint) =>
        settings.Edit()!.PutString(SharedCheckpoint, SharedFavouriteFolder.WriteCheckpoint(checkpoint))!.Apply();

    internal FavouriteDocumentTree OpenTree(string folder) => new(
        context.ContentResolver ?? throw new IOException("Files is unavailable."),
        AndroidUri.Parse(folder) ?? throw new IOException("Choose the folder again to renew access."));

    internal string ImportReceipt(string folder, string id) =>
        "Imported-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder + "\n" + id)));

    internal string? Imported(string receipt) => settings.GetString(receipt, null);
    internal void RememberImport(string receipt, string digest) =>
        settings.Edit()!.PutString(receipt, digest)!.Apply();

    internal void QueueBackup(SessionStore store)
    {
        if (!AutomaticBackups || FilesLocation is not { } folder ||
            store.CaptureFavouriteBackup() is not { } data) return;
        lock (backupLock)
        {
            pendingBackup = (folder, data);
            if (backingUp) return;
            backingUp = true;
        }
        _ = Task.Run(WriteBackups);
    }

    private void WriteBackups()
    {
        while (true)
        {
            (string Folder, byte[] Contents) snapshot;
            lock (backupLock)
            {
                if (pendingBackup is not { } pending)
                {
                    backingUp = false;
                    return;
                }
                snapshot = pending;
                pendingBackup = null;
            }
            try
            {
                var folder = OpenTree(snapshot.Folder);
                var backups = folder.Folder("Backups");
                var device = settings.GetString(BackupDeviceKey, null);
                if (device == null)
                {
                    device = Guid.NewGuid().ToString("N")[..8];
                    settings.Edit()!.PutString(BackupDeviceKey, device)!.Apply();
                }
                backups = folder.Folder("Android " + device, backups);
                var snapshots = folder.Children(backups).Where(item => !item.IsFolder &&
                    SessionStore.IsFavouriteBackupName(item.Name)).OrderByDescending(item => item.Name, StringComparer.Ordinal)
                    .ToArray();
                bool unchanged = snapshots.FirstOrDefault() is { } latest &&
                    MatchesBackup(folder, latest, snapshot.Contents);
                if (!unchanged) folder.Write(backups, SessionStore.FavouriteBackupName(), snapshot.Contents);
                foreach (var old in snapshots.Skip(unchanged ? SessionStore.FavouriteBackupLimit : SessionStore.FavouriteBackupLimit - 1))
                    folder.Delete(old);
            }
            catch (Exception error) when (IsFileError(error))
            {
                settings.Edit()!.PutBoolean("BackupFailed", true)!.Apply();
            }
        }
    }

    private static bool MatchesBackup(FavouriteDocumentTree folder, FavouriteDocumentTree.Entry latest, byte[] contents)
    {
        using var input = folder.Open(latest);
        var buffer = new byte[8192];
        int offset = 0;
        while (offset < contents.Length)
        {
            int count = input.Read(buffer, 0, Math.Min(buffer.Length, contents.Length - offset));
            if (count == 0 || !buffer.AsSpan(0, count).SequenceEqual(contents.AsSpan(offset, count))) return false;
            offset += count;
        }
        return input.ReadByte() == -1;
    }

    internal bool TakeBackupFailure()
    {
        bool failed = settings.GetBoolean("BackupFailed", false);
        if (failed) settings.Edit()!.Remove("BackupFailed")!.Apply();
        return failed;
    }

    internal static bool IsFileError(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or JsonException or Java.Lang.Exception;
}

public sealed partial class MainActivity
{
    private const int FavouriteFolderPick = 711, SyncFolderPick = 712, FavouriteBackupDocument = 713;
    private bool importingFolder, syncingFavouriteFolder;
    private FavouriteFiles FilesPreferences => playback.FavouriteFiles;

    private void ChooseFavouriteFolder(bool syncAfterChoosing = false)
    {
        if (syncingFavouriteFolder || importingFolder) return;
        using var picker = new Intent(Intent.ActionOpenDocumentTree);
        picker.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantWriteUriPermission |
            ActivityFlags.GrantPersistableUriPermission);
        try { StartActivityForResult(picker, syncAfterChoosing ? SyncFolderPick : FavouriteFolderPick); }
        catch (ActivityNotFoundException) { ShowFavouriteImportReport("Favourites Folder", "No Files provider is available."); }
    }

    private void ChooseFavouriteBackup()
    {
        using var picker = new Intent(Intent.ActionOpenDocument).SetType("*/*")!;
        picker.AddCategory(Intent.CategoryOpenable);
        try { StartActivityForResult(picker, FavouriteBackupDocument); }
        catch (ActivityNotFoundException) { ShowFavouriteImportReport("Restore Favourites", "No Files provider is available."); }
    }

    private async Task UseFavouriteFolder(int request, Intent? response)
    {
        if (response?.Data is not { } tree) return;
        if (request == FavouriteBackupDocument)
        {
            await OfferRestoreBackup(tree);
            return;
        }
        try
        {
            FilesPreferences.Remember(tree, response.Flags);
            playback.FavouriteFiles.QueueBackup(playback.Store);
            await ImportFavouriteFolder();
            if (request == SyncFolderPick) await SyncFavouriteFolder();
        }
        catch (Exception error) when (FavouriteFiles.IsFileError(error))
        {
            ShowFavouriteImportReport("Favourites Folder", "Could not access that folder. Choose a writable Files folder.");
        }
    }

    private async Task ImportFavouriteFolder()
    {
        if (importingFolder || FilesPreferences.FilesLocation is not { } location) return;
        importingFolder = true;
        try
        {
            var tree = FilesPreferences.OpenTree(location);
            var files = await Task.Run(() => tree.Children(tree.Folder("Import")));
            int skipped = 0;
            foreach (var file in files.Where(item => !item.IsFolder &&
                Path.GetExtension(item.Name).ToLowerInvariant() is ".m3u" or ".m3u8" or ".pls" or ".opml")
                .OrderByDescending(item => item.Modified).Take(32))
            {
                string receipt = FilesPreferences.ImportReceipt(location, file.Id);
                string? previous = FilesPreferences.Imported(receipt);
                try
                {
                    var (digest, playlist) = await Task.Run(async () =>
                    {
                        await using var input = tree.Open(file);
                        byte[] data = await FavouritePlaylist.ReadDocumentAsync(input);
                        string hash = Convert.ToHexString(SHA256.HashData(data));
                        return (hash, hash == previous ? null : data);
                    });
                    if (IsDestroyed) return;
                    if (playlist == null) continue;
                    if (PodcastOpml.IsFile(file.Name))
                        Announce(playback.Store.ImportSubscriptions(PodcastOpml.Parse(playlist)));
                    else
                        FavouriteImporter.Import(FavouritePlaylist.Parse(playlist), file.Name, announceInitial: true);
                    FilesPreferences.RememberImport(receipt, digest);
                }
                catch (Exception error) when (FavouriteFiles.IsFileError(error)) { skipped++; }
            }
            if (skipped > 0) Announce($"Could not import {skipped} {(skipped == 1 ? "playlist" : "playlists")} from Files.");
        }
        catch (Exception error) when (FavouriteFiles.IsFileError(error)) { Announce("Could not open the Import folder."); }
        finally { importingFolder = false; }
    }

    private async Task OfferRestoreBackup(AndroidUri document)
    {
        try
        {
            var backup = await Task.Run(() =>
            {
                using var input = ContentResolver!.OpenInputStream(document) ?? throw new IOException();
                using var result = new MemoryStream();
                byte[] buffer = new byte[16384];
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (result.Length + count > 4L * 1024 * 1024)
                        throw new InvalidDataException("The favourites backup is too large.");
                    result.Write(buffer, 0, count);
                }
                return SessionStore.ReadFavouriteBackup(result.ToArray());
            });
            if (IsDestroyed) return;
            new AlertDialog.Builder(this).SetTitle("Restore Favourites Backup")!
                .SetMessage("Replace the current favourites library with the selected backup?")!
                .SetNegativeButton("Cancel", (_, _) => { })!
                .SetPositiveButton("Restore", (_, _) =>
                {
                    bool restored = playback.Store.RestoreFavouriteBackup(backup);
                    if (restored) playback.NotifyFavouriteEdits();
                    ShowFavouriteImportReport("Restore Favourites", restored ? "Favourites restored." : "Could not restore the backup.");
                })!.Show();
        }
        catch (Exception error) when (FavouriteFiles.IsFileError(error))
        {
            ShowFavouriteImportReport("Restore Favourites", "Could not read a valid StreamSift favourites backup.");
        }
    }

    private async Task RefreshFavouriteFiles()
    {
        await ImportFavouriteFolder();
        await SyncFavouriteFolder(automatic: true);
    }

    private async Task SyncFavouriteFolder(bool merge = false, bool automatic = false, bool reportSuccess = true)
    {
        if (IsDestroyed || automatic && (!homeVisible || editingFavourites)) return;
        if (syncingFavouriteFolder)
        {
            if (!automatic) Announce("Favourites are already syncing.");
            return;
        }
        if (FilesPreferences.SyncLocation is not { } location)
        {
            if (!automatic) ChooseFavouriteFolder(syncAfterChoosing: true);
            return;
        }
        syncingFavouriteFolder = true;
        try
        {
            var previous = SharedFavouriteFolder.ReadCheckpoint(FilesPreferences.Checkpoint);
            if (automatic && previous == null) return;
            var groups = playback.Store.ReadFavouriteGroupsForSync();
            var local = groups.Select(group => new SharedFavouriteGroup(group.Key, group.Stations)).ToArray();
            var result = await Task.Run(() =>
            {
                var tree = FilesPreferences.OpenTree(location);
                var folder = tree.SharedRoot(out bool direct);
                var contents = tree.Children(folder);
                if (direct && previous != null && contents.FirstOrDefault(f => f.IsFolder &&
                    f.Name == SharedFavouriteFolder.FolderName) is { } nested &&
                    tree.Children(nested.Id).Any(f => f.Name == previous.Revision.ToString("N") + ".json"))
                    previous = null;
                var files = contents.Where(file => !file.IsFolder)
                    .Select(file => (file.Name, (Func<Stream>)(() => tree.Open(file))));
                return SharedFavouriteFolder.Sync(files, (name, bytes) => tree.Write(folder, name, bytes), local, previous, merge);
            });
            if (IsDestroyed || location != FilesPreferences.SyncLocation) return;
            if (!SharedFavouriteFolder.Matches(local, result.Checkpoint))
            {
                if (automatic && editingFavourites) return;
                if (!ReferenceEquals(groups, playback.Store.ReadFavouriteGroups()))
                    throw new IOException("Favourites changed during sync. Run sync again to reconcile the copies.");
                if (!playback.Store.ApplySharedFavourites(result.Groups)) throw new IOException("Could not save shared favourites.");
                playback.NotifyFavouriteEdits();
            }
            if (result.Checkpoint != previous) FilesPreferences.SetCheckpoint(result.Checkpoint);
            if (!automatic && homeVisible)
            {
                string summary = SharedFavouriteFolder.SyncSummary(local);
                if (reportSuccess) ShowFavouriteImportReport("Shared Favourites", summary);
                else Announce(summary);
            }
        }
        catch (SharedFavouriteConflictException)
        {
            if (automatic || IsDestroyed || !homeVisible || location != FilesPreferences.SyncLocation) return;
            new AlertDialog.Builder(this).SetTitle("Favourites Changed on Both Devices")!
                .SetMessage("Merge both copies? This device’s names and order take priority. A favourite deleted on one device may return.")!
                .SetNegativeButton("Cancel", (_, _) => { })!
                .SetPositiveButton("Merge and Sync", (_, _) => _ = SyncFavouriteFolder(merge: true))!.Show();
        }
        catch (Exception error) when (FavouriteFiles.IsFileError(error))
        {
            if (automatic || IsDestroyed || !homeVisible || location != FilesPreferences.SyncLocation) return;
            ShowFavouriteImportReport("Shared Favourites", error is IOException or InvalidDataException ? error.Message :
                "Could not access the shared folder. Choose it again to renew access.");
        }
        finally { syncingFavouriteFolder = false; }
    }
}
