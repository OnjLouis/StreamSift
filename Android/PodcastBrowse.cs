using Android.App;
using System.Threading;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private PodcastShow? displayedPodcast;

    private void UpdateResultOptionsTitle()
    {
        string label = SubscriptionAction()?.Title switch
        {
            "Subscribe" => "Filter, Sort & Subscribe",
            "Unsubscribe" => "Sort & Subscription",
            _ => "Filter and Sort"
        };
        string? active = view.ActiveDescription(defaultView, found.Any(row => row.IsTrack));
        filter.Text = active == null ? label : "✓ " + label;
        filter.ContentDescription = active == null ? label : $"{label}. {active}";
        filter.TooltipText = filter.ContentDescription;
        filter.BackgroundTintList = active == null ? filterBackground : GetColorStateList(Resource.Color.transport_fill);
        filter.SetTextColor(active == null ? filterText! : GetColorStateList(Resource.Color.transport_text));
    }

    private void OpenSubscribedPodcast(PodcastShow show)
    {
        address.Text = show.Feed.AbsoluteUri;
        podcastBrowse = (show.Feed.AbsoluteUri, [show], show);
        _ = Find(show.Feed.AbsoluteUri, show);
    }

    private (string Title, Action Apply)? SubscriptionAction()
    {
        if (displayedPodcast is not { } show || !SessionStore.CanSubscribe(show) ||
            !found.Any(row => row.IsPodcastEpisode)) return null;
        bool subscribed = playback.Store.ReadSubscriptions().Any(entry => entry.Feed == show.Feed);
        return (subscribed ? "Unsubscribe" : "Subscribe", () =>
        {
            var message = playback.Store.UpdateSubscription(show, !subscribed)
                ? subscribed ? $"Unsubscribed from {show.Title}." : $"Subscribed to {show.Title}."
                : "Could not update subscriptions.";
            Announce(message);
            UpdateResultOptionsTitle();
        });
    }

    private async Task ChooseAnotherPodcastAsync()
    {
        if (search != null || podcastBrowse is not { } browse) return;
        var choice = await PickPodcastAsync(browse.Shows, browse.Selected, CancellationToken.None);
        if (choice != null && (choice != browse.Selected || rows.Length == 0))
            await Find(browse.Query, choice);
    }

    private async Task<PodcastShow?> PickPodcastAsync(IReadOnlyList<PodcastShow> shows, PodcastShow? selected, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IsFinishing || IsDestroyed) return null;
        var picked = new TaskCompletionSource<PodcastShow?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var choices = shows.Select(show => show.Publisher is { } publisher ? $"{show.Title}, {publisher}" : show.Title).ToArray();
        int index = Array.FindIndex(shows.ToArray(), show => show == selected);
        using var dialog = new AlertDialog.Builder(this).SetTitle("Choose a Podcast")!
            .SetSingleChoiceItems(choices, index, (_, args) => picked.TrySetResult(shows[args.Which]))!
            .SetNegativeButton("Cancel", (_, _) => picked.TrySetResult(null))!.Create()!;
        dialog.DismissEvent += (_, _) => picked.TrySetResult(null);
        using var registration = token.Register(() => picked.TrySetCanceled(token));
        dialog.Show();
        try { return await picked.Task; }
        finally { dialog.Dismiss(); }
    }

    private void ShowEpisodeDetails(Station row)
    {
        string message = string.Join("\n\n", new[]
        {
            preferences.DisplayName(row.Name),
            row.EpisodeDurationLabel is { } duration ? $"Duration {duration}" : null,
            row.DatePublishedLabel is { } date ? $"Date published {date}" : null,
            row.PodcastComment ?? "No episode comment listed."
        }.OfType<string>());
        new AlertDialog.Builder(this).SetTitle("Episode Details")!.SetMessage(message)!
            .SetPositiveButton("Done", (_, _) => { })!.Show();
    }
}
