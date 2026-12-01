using Android.App;
using Android.Content;
using Android.Views;
using Android.Widget;

namespace StreamSift.Mobile;

public sealed partial class MainActivity
{
    private void ShowFavourites() => new FavouritesPanel(this).Show();

    private sealed class FavouritesPanel
    {
        private readonly MainActivity owner;
        private readonly ListView list;
        private readonly TextView empty;
        private readonly Button edit;
        private readonly Button actions;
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
            var controls = new LinearLayout(owner) { Orientation = Orientation.Horizontal };
            var nowPlaying = new Button(owner) { Text = "Now Playing" };
            nowPlaying.Click += (_, _) => owner.ShowNowPlaying(nowPlaying);
            edit = owner.Button("Edit", ToggleEditing);
            actions = owner.Button("Actions", OpenActions);
            actions.ContentDescription = "Favourites Actions";
            foreach (var control in new[] { nowPlaying, edit, actions })
                controls.AddView(control, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WrapContent, 1));
            content.AddView(controls);
            empty = owner.Text("No favourites");
            content.AddView(empty);
            list = new ListView(owner) { ContentDescription = "Favourites", ItemsCanFocus = true };
            adapter = new FavouriteAdapter(this);
            list.Adapter = adapter;
            content.AddView(list, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, 0, 1));
        }

        internal void Show()
        {
            Refresh();
            var dialog = owner.OpenPanel("Favourites", content, owner.favouritesButton, scroll: false);
            owner.favouritesList = list;
            owner.refreshFavourites = Refresh;
            dialog.DismissEvent += (_, _) =>
            {
                owner.favouritesList = null;
                owner.refreshFavourites = null;
            };
        }

        private void Refresh()
        {
            var groups = Store.ReadFavouriteGroups();
            selected.IntersectWith(groups.SelectMany(group => group.Items));
            rows = FavouriteRow.Visible(groups, collapsed, expandAll: editing);
            empty.Visibility = rows.Length == 0 ? ViewStates.Visible : ViewStates.Gone;
            edit.Enabled = rows.Length != 0 || editing;
            adapter.NotifyDataSetChanged();
        }

        private void ToggleEditing()
        {
            editing = !editing;
            selected.Clear();
            edit.Text = editing ? "Done Editing" : "Edit";
            actions.ContentDescription = editing ? "Edit Actions" : "Favourites Actions";
            Refresh();
        }

        private void OpenActions()
        {
            if (!editing)
            {
                List<(string, Action)> choices = [];
                var entries = Store.ReadFavourites();
                if (entries.Length != 0)
                    choices.Add(("Play Random", () => owner.playback.PlayRandom(entries, Reveal, fromFavourites: true)));
                choices.Add(("Import Playlists", () => owner.ChooseFavouriteDocument(export: false)));
                choices.Add(("Import Results", () =>
                    owner.ShowFavouriteImportReport("Import Results", owner.FavouriteImporter.RecentReports)));
                if (entries.Length != 0)
                    choices.Add(("Export Favourites", () => owner.ChooseFavouriteDocument(export: true)));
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
                if (Store.CanMoveFavourite(item, -1)) edits.Add(("Move Up", () => Move(item, -1)));
                if (Store.CanMoveFavourite(item, 1)) edits.Add(("Move Down", () => Move(item, 1)));
            }
            if (selected.Count != 0) edits.Add(($"Delete Selected ({selected.Count})", DeleteSelected));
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

        private void Move(FavouriteItem item, int offset)
        {
            if (!Store.MoveFavourite(item, offset)) return;
            owner.playback.NotifyFavouriteEdits();
            RestoreRow(IndexOf(item));
        }

        private void DeleteSelected()
        {
            var deleting = selected.ToHashSet();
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
                    owner.RestorePanelFocus(actions);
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
                    panel.owner.playback.Select(current.Group.Stations, current.Index, fromFavourites: true);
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
                    for (int index = 0; index < panel.list.ChildCount; index++)
                        if (panel.list.GetChildAt(index) is GroupButton group) group.UpdateSelection(item.Group);
                };
            }

            internal void Bind(FavouriteRow row)
            {
                item = row.Item;
                Text = panel.owner.preferences.DisplayName(row.Group.Stations[row.Index].Name);
                Checked = panel.selected.Contains(item);
            }
        }
    }
}
