using Android.Content;
using Android.Provider;
using AndroidUri = Android.Net.Uri;

namespace StreamSift.Mobile;

internal sealed class FavouriteDocumentTree(ContentResolver resolver, AndroidUri tree)
{
    internal sealed record Entry(string Id, string Name, bool IsFolder, long Modified);

    private string RootId => DocumentsContract.GetTreeDocumentId(tree)!;
    private AndroidUri Address(string id) => DocumentsContract.BuildDocumentUriUsingTree(tree, id)!;

    internal string SharedRoot(out bool direct)
    {
        using var root = Address(RootId);
        using var cursor = resolver.Query(root, ["_display_name"], null, null, null);
        if (cursor == null || !cursor.MoveToFirst() || string.IsNullOrEmpty(cursor.GetString(0)))
            throw new IOException("The selected folder name is unavailable. Check your files provider and try again.");
        direct = SharedFavouriteFolder.FolderName.Equals(cursor.GetString(0), StringComparison.OrdinalIgnoreCase);
        return direct ? RootId : Folder(SharedFavouriteFolder.FolderName);
    }

    internal Entry[] Children(string? parent = null)
    {
        using var address = DocumentsContract.BuildChildDocumentsUriUsingTree(tree, parent ?? RootId);
        using var cursor = resolver.Query(address!, ["document_id", "_display_name", "mime_type", "last_modified"], null, null, null)
            ?? throw new IOException("The folder contents are unavailable.");
        var entries = new List<Entry>();
        while (cursor.MoveToNext())
            if (cursor.GetString(0) is { } id && cursor.GetString(1) is { } name)
                entries.Add(new(id, name, cursor.GetString(2) == DocumentsContract.Document.MimeTypeDir, cursor.GetLong(3)));
        return entries.ToArray();
    }

    internal string Folder(string name, string? parent = null)
    {
        var matching = Children(parent).Where(item => item.Name == name).ToArray();
        if (matching.Length > 1) throw new IOException($"More than one item is named {name} in that folder.");
        if (matching is [var match])
        {
            if (match.IsFolder) return match.Id;
            throw new IOException($"A file already uses the name {name}.");
        }
        using var root = Address(parent ?? RootId);
        using var created = DocumentsContract.CreateDocument(resolver, root, DocumentsContract.Document.MimeTypeDir, name)
            ?? throw new IOException($"Could not create the {name} folder.");
        return DocumentsContract.GetDocumentId(created)!;
    }

    internal Stream Open(Entry item)
    {
        using var address = Address(item.Id);
        return resolver.OpenInputStream(address) ?? throw new IOException("The selected file is unavailable.");
    }

    internal void Write(string parent, string name, byte[] bytes)
    {
        using var folder = Address(parent);
        using var temp = DocumentsContract.CreateDocument(resolver, folder, "application/octet-stream",
            "streamsift-" + Guid.NewGuid().ToString("N") + ".tmp")
            ?? throw new IOException("The folder is not writable.");
        bool saved = false;
        try
        {
            using (var output = resolver.OpenOutputStream(temp) ?? throw new IOException("The new file is not writable."))
                output.Write(bytes);
            using var done = DocumentsContract.RenameDocument(resolver, temp, name)
                ?? throw new IOException("The folder provider could not save the completed file.");
            saved = true;
        }
        finally
        {
            if (!saved) DocumentsContract.DeleteDocument(resolver, temp);
        }
    }

    internal void Delete(Entry item)
    {
        using var address = Address(item.Id);
        DocumentsContract.DeleteDocument(resolver, address);
    }
}
