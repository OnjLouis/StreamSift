using Android.App;
using Android.Content;
using Android.OS;
using Android.Views;
using Android.Views.Accessibility;
using Android.Widget;
using AndroidX.SwipeRefreshLayout.Widget;
using Action = System.Action;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private bool editingFavourites;

    private void ShowFavourites() => new FavouritesPanel(this).Show();

    private sealed class FavouritesPanel
    {
        private AlertDialog? favouritesDialog;
        private readonly MainActivity owner;
        private readonly ListView list;
        private readonly SwipeRefreshLayout refresh;
        private readonly TextView empty;
        private readonly Button edit, tune;
        private readonly ImageButton actions;
        private readonly Button deleteSelected;
        private readonly LinearLayout content;
        private readonly HashSet<string> collapsed = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<FavouriteItem> selected = [];
        private readonly FavouriteAdapter adapter;
        private FavouriteRow[] rows = [];
        private bool editing;
        private SessionStore Store => owner.playback.Store;

        internal FavouritesPanel(MainActivity owner)
        {
            this.owner = owner;
            content = owner.PanelContent();
            var controls = new LinearLayout(owner) { Orientation = Orientation.Horizontal, BaselineAligned = false };
            var nowPlaying = owner.ToolbarButton(Resource.Drawable.fm_playing, "Now Playing", () => { });
            nowPlaying.Click += (_, _) => owner.ShowNowPlaying(nowPlaying);
            tune = owner.Button("Tune", () =>
            {
                if (FmdxReceiver.FromStation(owner.playback.Current) is { } receiver)
                    owner.ShowTuneReceiver(receiver, tune!);
            });

            edit = owner.Button("Edit", ToggleEditing);
            actions = owner.ToolbarButton(Resource.Drawable.toolbar_more, "Favourites Actions", OpenActions);
            foreach (View control in new View[] { actions, nowPlaying, tune, edit })
                controls.AddView(control, control is ImageButton
                    ? new LinearLayout.LayoutParams(owner.Dp(48), ViewGroup.LayoutParams.MatchParent)
                    : new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.MatchParent, 1));
            content.AddView(controls);
            empty = owner.Text("No favourites");
            content.AddView(empty);
            list = new ListView(owner) { FastScrollEnabled = true, ContentDescription = "Favourites", ItemsCanFocus = true };
            adapter = new FavouriteAdapter(this);
            list.Adapter = adapter;
            refresh = new SwipeRefreshLayout(owner);
            refresh.AddView(list, new ViewGroup.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.MatchParent));
            refresh.Refresh += async (_, _) =>
            {
                try { await owner.SyncFavouriteFolder(reportSuccess: false); }
                finally { refresh.Refreshing = false; }
            };
            content.AddView(refresh, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
            deleteSelected = owner.Button("Delete Selected", () => DeleteSelected());
            deleteSelected.TooltipText = "Asks you to confirm before deleting the selected favourites.";
            content.AddView(deleteSelected);
        }

        internal void Show()
        {
            Refresh();
            var dialog = favouritesDialog = owner.OpenPanel("Favourites", content, owner.favouritesButton, scroll: false, closeTitle: "Close");
            owner.favouritesList = list;
            owner.refreshFavourites = Refresh;
            owner.playback.Changed += UpdateTune;
            owner.FmAccessChanged += UpdateTune;
            dialog.DismissEvent += (_, _) =>
            {
                owner.playback.Changed -= UpdateTune;
                owner.FmAccessChanged -= UpdateTune;
                owner.favouritesList = null;
                owner.refreshFavourites = null;
                owner.editingFavourites = false;
            };
            _ = owner.SyncFavouriteFolder(automatic: true);
        }

        private void Refresh()
        {
            var groups = Store.ReadFavouriteGroups();
            selected.IntersectWith(groups.SelectMany(group => group.Items));
            rows = FavouriteRow.Visible(groups, collapsed, expandAll: editing);
            empty.Visibility = rows.Length == 0 ? ViewStates.Visible : ViewStates.Gone;
            edit.Enabled = rows.Length != 0 || editing;
            UpdateDeleteButton();
            UpdateTune();
            adapter.NotifyDataSetChanged();
        }

        private void UpdateTune()
        {
            var receiver = FmdxReceiver.FromStation(owner.playback.Current);
            tune.Visibility = !editing && receiver != null ? ViewStates.Visible : ViewStates.Gone;
            tune.Enabled = receiver != null && owner.CanTune(receiver);
        }

        private void ToggleEditing()
        {
            editing = !editing;
            owner.editingFavourites = editing;
            refresh.Enabled = !editing;
            selected.Clear();
            edit.Text = editing ? "Done" : "Edit";
            edit.ContentDescription = editing ? "Done Editing" : "Edit";
            actions.TooltipText = actions.ContentDescription = editing ? "Edit Actions" : "Favourites Actions";
            Refresh();
        }

        private void OpenActions()
        {
            if (!editing)
            {
                List<(string, Action)> choices = [];
                var entries = Store.ReadFavourites();
                var playable = entries.Where(item => !FavouritePlaylist.IsPlaylist(item)).ToArray();
                if (playable.Length != 0)
                    choices.Add(("Play Random", () => owner.playback.PlayRandom(playable, Reveal, fromFavourites: true)));
                choices.Add(("Sync Favourites Now", () => _ = owner.SyncFavouriteFolder()));
                choices.Add(("Import Playlists", () => owner.ChooseFavouriteDocument(export: false)));
                choices.Add(("Import Results", () =>
                    owner.ShowFavouriteImportReport("Import Results", owner.FavouriteImporter.RecentReports)));
                if (entries.Length != 0 || Store.ReadSubscriptions().Length != 0)
                    choices.Add(("Export Favourites", () => owner.ChooseFavouriteDocument(export: true)));
                choices.Add(("Restore Favourites Backup", owner.ChooseFavouriteBackup));
                ShowActions("Favourites Actions", choices);
                return;
            }

            List<(string, Action)> edits = [];
            var groups = Store.ReadFavouriteGroups();
            if (selected.Count < groups.Sum(group => group.Stations.Length))
                edits.Add(("Select All", () =>
                {
                    selected.UnionWith(groups.SelectMany(group => group.Items));
                    Refresh();
                }));
            if (selected.Count != 0)
                edits.Add(("Clear Selection", () =>
                {
                    selected.Clear();
                    Refresh();
                }));
            if (selected.Count == 1)
            {
                var item = selected.Single();
                edits.Add(("Rename", () => Rename(item)));
                if (CanMove(item)) edits.Add(("Move to Position", () => ChoosePosition(item)));
            }
            if (selected.Count != 0) edits.Add(($"Delete Selected ({selected.Count})", () => DeleteSelected()));
            if (edits.Count != 0) ShowActions("Edit Actions", edits);
            else owner.ReportFavouriteTransfer("Select one or more favourites to edit.");
        }

        private void ShowActions(string title, List<(string Label, Action Run)> choices) =>
            new AlertDialog.Builder(owner).SetTitle(title)!
                .SetItems(choices.Select(choice => choice.Label).ToArray(), (_, args) => choices[args.Which].Run())!
                .SetNegativeButton("Cancel", (_, _) => { })!.Show();

        private void Reveal(Station station)
        {
            var group = Store.ReadFavouriteGroups().FirstOrDefault(group =>
                group.Stations.Any(item => item.Url == station.Url && item.IsTrack == station.IsTrack));
            if (group == null) return;
            if (collapsed.Remove(group.Key)) Refresh();
            var item = new FavouriteItem(group.Key, station.Url);
            int index = IndexOf(item);
            if (index >= 0)
                owner.FocusListRow(list, index, station.Url, () => list.HasWindowFocus &&
                    owner.playingResult == (station.Url, station.IsTrack), focusKeyboard: true);
        }

        private int IndexOf(FavouriteItem item) => Array.FindIndex(rows, row => !row.IsHeader && row.Item == item);

        private void RestoreRow(int index)
        {
            if (index < 0) return;
            if (list.GetChildAt(index - list.FirstVisiblePosition) is not { } visible ||
                visible.Top < list.PaddingTop || visible.Bottom > list.Height - list.PaddingBottom)
                list.SetSelectionFromTop(index, owner.Dp(12));
            list.Post(() =>
            {
                if (list.GetChildAt(index - list.FirstVisiblePosition) is { } row)
                    owner.RestorePanelFocus(row);
            });
        }

        private void ToggleGroup(FavouriteGroup group)
        {
            if (editing) group.ToggleSelection(selected);
            else if (!collapsed.Add(group.Key)) collapsed.Remove(group.Key);
            Refresh();
            RestoreRow(Array.FindIndex(rows, row => row.IsHeader && row.Group.Key == group.Key));
        }

        private void Rename(FavouriteItem item)
        {
            var station = Store.ReadFavouriteGroups().FirstOrDefault(group => group.Key == item.Group)?
                .Stations.FirstOrDefault(row => row.Url == item.Url);
            if (station == null) return;
            var input = new EditText(owner) { Text = station.Name, Hint = "Favourite name" };
            input.SetSingleLine();
            input.SelectAll();
            var dialog = new AlertDialog.Builder(owner).SetTitle("Rename Favourite")!.SetView(input)!
                .SetNegativeButton("Cancel", (_, _) => { })!.SetPositiveButton("Save", (_, _) => { })!.Show()!;
            dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
            {
                if (!Store.RenameFavourite(item, input.Text))
                {
                    input.Error = "Enter a valid name.";
                    return;
                }
                dialog.Dismiss();
                owner.playback.NotifyFavouriteEdits();
                RestoreRow(IndexOf(item));
            };
            input.RequestFocus();
        }

        private bool CanMove(FavouriteItem item) => Store.CanMoveFavourite(item, -1) || Store.CanMoveFavourite(item, 1);

        private bool ChoosePosition(FavouriteItem item)
        {
            var group = Store.ReadFavouriteGroups().FirstOrDefault(group => group.Key == item.Group);
            if (group == null || group.Stations.Length < 2) return false;
            int position = Array.FindIndex(group.Stations, station => station.Url == item.Url);
            if (position < 0) return false;
            int size = group.Stations.Length;
            var input = new EditText(owner)
            {
                Hint = $"New position, 1 to {size}",
                InputType = Android.Text.InputTypes.ClassNumber
            };
            input.SetSingleLine(true);
            var dialog = new AlertDialog.Builder(owner).SetTitle("Move to Position")!
                .SetMessage($"{owner.preferences.DisplayName(group.Stations[position].Name)} is at position {position + 1} of {size}.")!
                .SetView(input)!.SetNegativeButton("Cancel", (_, _) => { })!
                .SetPositiveButton("Move", (_, _) => { })!.Show()!;
            var move = dialog.GetButton((int)DialogButtonType.Positive)!;
            move.Enabled = false;
            input.TextChanged += (_, _) => move.Enabled =
                int.TryParse(input.Text, out var value) && value > 0 && value <= size;
            move.Click += (_, _) =>
            {
                if (!int.TryParse(input.Text, out int destination) ||
                    !Store.MoveFavouriteTo(item, destination - 1))
                {
                    input.Error = "Enter a position in this playlist.";
                    return;
                }
                dialog.Dismiss();
                owner.playback.NotifyFavouriteEdits();
                RestoreRow(IndexOf(item));
                owner.Announce($"Moved to position {destination}.");
            };
            input.RequestFocus();
            return true;
        }

        private void UpdateDeleteButton()
        {
            deleteSelected.Visibility = editing ? ViewStates.Visible : ViewStates.Gone;
            deleteSelected.Enabled = selected.Count > 0;
            deleteSelected.Text = selected.Count == 0 ? "Delete Selected" : $"Delete Selected ({selected.Count})";
        }

        private void DeleteSelected(FavouriteItem? item = null)
        {
            var deleting = item is { } single ? new HashSet<FavouriteItem> { single } : selected.ToHashSet();
            if (deleting.Count == 0) return;
            new AlertDialog.Builder(owner).SetTitle("Delete Selected Favourites")!
                .SetMessage($"Remove {deleting.Count} selected {(deleting.Count == 1 ? "favourite" : "favourites")}?")!
                .SetNegativeButton("Cancel", (_, _) => { })!
                .SetPositiveButton("Delete", (_, _) =>
                {
                    if (!Store.RemoveFavouriteItems(deleting))
                    {
                        owner.ReportFavouriteTransfer("Could not delete the selected favourites.");
                        return;
                    }
                    owner.playback.NotifyFavouriteEdits();
                    owner.RestorePanelFocus(deleteSelected.Enabled ? deleteSelected : actions);
                })!.Show();
        }

        private sealed class FavouriteAdapter(FavouritesPanel panel) : BaseAdapter<FavouriteRow>
        {
            public override int Count => panel.rows.Length;
            public override FavouriteRow this[int position] => panel.rows[position];
            public override long GetItemId(int position) => position;
            public override int ViewTypeCount => 3;
            public override int GetItemViewType(int position) => this[position].IsHeader ? 0 : panel.editing ? 1 : 2;

            public override View GetView(int position, View? convertView, ViewGroup? parent)
            {
                var row = this[position];
                if (row.IsHeader)
                {
                    var heading = convertView as GroupButton ?? new GroupButton(panel);
                    heading.Bind(row.Group);
                    return heading;
                }
                if (panel.editing)
                {
                    var check = convertView as EditRow ?? new EditRow(panel);
                    check.Bind(row);
                    return check;
                }
                var result = convertView as ResultRow ?? new ResultRow(panel.owner, (station, index) =>
                {
                    if (index >= panel.rows.Length || panel.rows[index] is not { IsHeader: false } current ||
                        current.Group.Stations[current.Index] != station) return;
                    if (FavouritePlaylist.IsPlaylist(station))
                    {
                        if (panel.owner.search != null)
                        {
                            Toast.MakeText(panel.owner, "A search is already running.", ToastLength.Short)?.Show();
                            return;
                        }
                        panel.favouritesDialog?.Dismiss();
                        _ = panel.owner.SearchFor(station.Url.AbsoluteUri);
                        return;
                    }
                    var playable = current.Group.Stations.Where(item => !FavouritePlaylist.IsPlaylist(item)).ToArray();
                    panel.owner.playback.Select(playable, Array.IndexOf(playable, station), fromFavourites: true);
                }, remember: null, includeFavourite: false);
                result.Bind(row.Group.Stations[row.Index], position);
                return result;
            }
        }

        private sealed class GroupButton : Button
        {
            private FavouriteGroup? group;
            private readonly FavouritesPanel panel;

            internal GroupButton(FavouritesPanel panel) : base(panel.owner)
            {
                this.panel = panel;
                if (OperatingSystem.IsAndroidVersionAtLeast(28)) AccessibilityHeading = true;
                SetAllCaps(false);
                Click += (_, _) => { if (group != null) panel.ToggleGroup(group); };
            }

            internal void Bind(FavouriteGroup group)
            {
                this.group = group;
                UpdateSelection();
            }

            internal void UpdateSelection(string? key = null)
            {
                if (group == null || (key != null && group.Key != key)) return;
                if (panel.editing)
                {
                    int count = group.Items.Count(panel.selected.Contains);
                    Text = ContentDescription = $"{group.Title}, {count} of {group.Stations.Length} selected";
                    return;
                }
                string state = panel.collapsed.Contains(group.Key) ? "Collapsed" : "Expanded";
                Text = $"{group.Title}, {group.Stations.Length} · {state}";
                ContentDescription = $"{group.Title}, {group.Stations.Length} {(group.Stations.Length == 1 ? "favourite" : "favourites")}, {state}";
            }
        }

        private sealed class EditRow : CheckBox
        {
            private FavouriteItem item;
            private readonly FavouritesPanel panel;

            internal EditRow(FavouritesPanel panel) : base(panel.owner)
            {
                this.panel = panel;
                Click += (_, _) =>
                {
                    if (Checked) panel.selected.Add(item);
                    else panel.selected.Remove(item);
                    panel.UpdateDeleteButton();
                    for (int index = 0; index < panel.list.ChildCount; index++)
                        if (panel.list.GetChildAt(index) is GroupButton group) group.UpdateSelection(item.Group);
                };
                LongClick += (_, args) =>
                {
                    args.Handled = true;
                    List<(string, Action)> edits = [("Delete Favourite", () => panel.DeleteSelected(item))];
                    if (panel.CanMove(item)) edits.Insert(0, ("Move to Position", () => panel.ChoosePosition(item)));
                    panel.ShowActions("Edit Favourite", edits);
                };
            }

            internal void Bind(FavouriteRow row)
            {
                item = row.Item;
                Text = panel.owner.preferences.DisplayName(row.Group.Stations[row.Index].Name);
                Checked = panel.selected.Contains(item);
            }

            public override void OnInitializeAccessibilityNodeInfo(AccessibilityNodeInfo? node)
            {
                base.OnInitializeAccessibilityNodeInfo(node);
                if (node == null) return;
                node.AddAction(new AccessibilityNodeInfo.AccessibilityAction(Resource.Id.delete_favourite_item,
                    new Java.Lang.String("Delete Favourite")));
                if (panel.CanMove(item))
                    node.AddAction(new AccessibilityNodeInfo.AccessibilityAction(Resource.Id.move_favourite_position,
                        new Java.Lang.String("Move to Position")));
            }

            public override bool PerformAccessibilityAction(Android.Views.Accessibility.Action action, Bundle? arguments)
            {
                if ((int)action == Resource.Id.move_favourite_position) return panel.ChoosePosition(item);
                if ((int)action == Resource.Id.delete_favourite_item)
                {
                    panel.DeleteSelected(item);
                    return true;
                }
                return base.PerformAccessibilityAction(action, arguments);
            }
        }
    }
}
