namespace StreamSift.Mobile;

internal static class ResultWebsite
{
    internal static Uri? Address(Station row)
    {
        if (PublicNetwork.TryInput(row.FoundOn.AbsoluteUri, out var page)) return page;
        return PublicNetwork.TryInput(row.Url.AbsoluteUri, out var audio) ? audio : null;
    }
}
