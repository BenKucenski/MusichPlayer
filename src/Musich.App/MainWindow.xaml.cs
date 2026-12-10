using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Musich.App.Services;
using Musich.App.Views;
using Musich.Core.Library;

namespace Musich.App;

public partial class MainWindow : Window
{
    private readonly PlayerController _player = App.Player;
    private readonly ObservableCollection<RowItem> _rows = [];
    private readonly HashSet<string> _expanded = [];            // folders opened within the list
    private readonly HashSet<string> _treeOpen = [""];          // folders opened in the tree
    private readonly Dictionary<string, FolderNode> _nodes = [];
    private readonly Mixer _mixer;
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private EqWindow? _eq;
    private string _folder = "";
    private string _search = "";
    private bool _syncing;
    private bool _seeking;
    private bool _updating;
    private Point _dragStart;
    private bool _dragCandidate;
    private CancellationTokenSource? _offline;

    // full screen
    private bool _full;
    private bool _fullAtVisualizerOpen;
    private WindowState _beforeState;
    private WindowStyle _beforeStyle;
    private ResizeMode _beforeResize;

    public MainWindow()
    {
        InitializeComponent();
        Rows.ItemsSource = _rows;
        _mixer = _player.Mixer;
        _mixer.Load();

        var settings = App.Settings;
        ShuffleToggle.IsChecked = _player.Queue.Shuffle;
        LoopToggle.IsChecked = _player.Queue.Loop;
        SubfoldersItem.IsChecked = _player.IncludeSubfolders;
        DragCopyItem.IsChecked = !settings.DragMoves;
        DragMoveItem.IsChecked = settings.DragMoves;
        VolumeBar.Value = settings.Volume;
        _folder = settings.Layout is { } layout && !string.IsNullOrEmpty(layout) ? layout : "";

        _player.Changed += OnPlayerChanged;
        _player.LibraryChanged += OnLibraryChanged;
        _player.Toast += ShowToast;
        Setup.Finished += () => ShowPage(library: true);
        Setup.Toast += ShowToast;
        Visualizer.CloseRequested += CloseVisualizer;
        Visualizer.FullScreenRequested += () => SetFullScreen(!_full);
        Visualizer.VisualsChanged += UpdateStates;
        _tick.Tick += (_, _) => OnTick();
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBox.Visibility = Visibility.Collapsed;
        };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _search = SearchBox.Text.Trim();
            RebuildRows();
        };

        Loaded += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource source) source.AddHook(OnMessage);
            Visualizer.LoadVisuals();
            _player.ReloadLibrary();
            _player.RestoreSession();
            if (!_player.Index.IsFolder(_folder)) _folder = "";
            ShowPage(library: App.Settings.IsConfigured);
            _tick.Start();
        };
        Closing += (_, _) =>
        {
            _offline?.Cancel();
            _tick.Stop();
            _player.SavePosition(true);
            SetKeepAwake(false);
        };
    }

    // ---- pages -----------------------------------------------------------------------------------

    private void ShowPage(bool library)
    {
        if (library && !App.Settings.IsConfigured) library = false;
        LibraryRoot.Visibility = library ? Visibility.Visible : Visibility.Collapsed;
        Setup.Visibility = library ? Visibility.Collapsed : Visibility.Visible;
        NavLibrary.IsChecked = library;
        NavSettings.IsChecked = !library;
        NavLibrary.IsEnabled = App.Settings.IsConfigured;
        NavPlaylists.IsEnabled = App.Settings.IsConfigured;
        if (!library) Setup.Refresh();
        else OnLibraryChanged();
    }

    private void OnNavLibrary(object sender, RoutedEventArgs e) => ShowPage(true);
    private void OnNavSettings(object sender, RoutedEventArgs e) => ShowPage(false);

    /// <summary>Lists the playlists, by name, with where each would pick up; choosing one opens it.</summary>
    private void OnNavPlaylists(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = NavPlaylists, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        var playlists = _player.Playlists.Keys.Where(_player.Index.IsFolder)
            .OrderBy(VirtualLibrary.NameOf, NaturalComparer.Instance).ThenBy(p => p, NaturalComparer.Instance).ToList();
        if (playlists.Count == 0)
        {
            menu.Items.Add(new MenuItem { Header = "No playlists yet. Right-click a folder and choose Make a playlist.", IsEnabled = false });
        }
        foreach (var folder in playlists)
        {
            var where = VirtualLibrary.Parent(folder);
            var status = _player.PlaylistStatus(folder);
            var header = new StackPanel();
            header.Children.Add(new TextBlock { Text = VirtualLibrary.NameOf(folder), FontWeight = FontWeights.SemiBold });
            header.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", new[] { where.Length == 0 ? "Library" : where.Replace("/", " › "), status }.Where(t => !string.IsNullOrEmpty(t))),
                FontSize = 11, Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"),
            });
            var item = new MenuItem { Header = header, Icon = new TextBlock { Text = "🎶" } };
            item.Click += (_, _) =>
            {
                ShowPage(true);
                OpenFolder(folder);
            };
            menu.Items.Add(item);
        }
        NavPlaylists.ContextMenu = menu;
        menu.IsOpen = true;
    }
    private void OnSyncMenu(object sender, RoutedEventArgs e) => ShowPage(false);

    // ---- toast -----------------------------------------------------------------------------------

    private void ShowToast(string message, bool error)
    {
        ToastText.Text = message;
        ToastBox.Background = error
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3b, 0x28, 0x37))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x20, 0x39, 0x32));
        ToastBox.BorderBrush = error
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xae, 0x73, 0x8c))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x63, 0x99, 0x87));
        ToastBox.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ---- the folder tree -----------------------------------------------------------------------------

    private void OnLibraryChanged()
    {
        var index = _player.Index;
        if (!index.IsFolder(_folder)) _folder = "";
        _expanded.RemoveWhere(p => !index.IsFolder(p));
        BuildTree();
        RebuildRows();
        UpdatePlayerBar();
    }

    private void BuildTree()
    {
        _nodes.Clear();
        var index = _player.Index;
        FolderNode Make(string path)
        {
            var node = new FolderNode { Path = path, Name = path.Length == 0 ? "Library" : VirtualLibrary.NameOf(path), IsPlaylist = _player.IsPlaylist(path), IsExpanded = _treeOpen.Contains(path) };
            node.Count = index.TracksUnder(path, true).Count.ToString();
            node.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(FolderNode.IsExpanded)) return;
                if (node.IsExpanded) _treeOpen.Add(node.Path);
                else _treeOpen.Remove(node.Path);
            };
            _nodes[path] = node;
            foreach (var child in index.ChildFolders(path)) node.Children.Add(Make(child));
            return node;
        }
        var root = Make("");
        _syncing = true;
        Tree.ItemsSource = new[] { root };
        _syncing = false;
        SelectTreeNode(_folder);
    }

    private void SelectTreeNode(string path)
    {
        if (!_nodes.TryGetValue(path, out var node)) return;
        _syncing = true;
        for (var parent = path; parent.Length > 0;)
        {
            parent = VirtualLibrary.Parent(parent);
            if (_nodes.TryGetValue(parent, out var p)) p.IsExpanded = true;
        }
        node.IsSelected = true;
        _syncing = false;
    }

    private void OnTreeSelected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (_syncing || e.NewValue is not FolderNode node) return;
        OpenFolder(node.Path, fromTree: true);
    }

    // ---- the open folder -----------------------------------------------------------------------------

    private void OpenFolder(string path, bool fromTree = false)
    {
        if (!_player.Index.IsFolder(path)) path = "";
        _folder = path;
        App.Settings.Layout = path;
        if (_search.Length > 0)
        {
            _search = "";
            SearchBox.Text = "";
        }
        RebuildRows();
        if (!fromTree) SelectTreeNode(path);
    }

    private static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
    }

    private RowItem FolderRow(string path, int depth)
    {
        var songs = _player.Index.TracksUnder(path, true).Count;
        return new RowItem
        {
            Path = path, IsFolder = true, IsPlaylist = _player.IsPlaylist(path), Depth = depth, Name = VirtualLibrary.NameOf(path), Title = VirtualLibrary.NameOf(path),
            Detail = songs == 1 ? "1 song" : $"{songs} songs", Expanded = _expanded.Contains(path),
        };
    }

    private static RowItem TrackRow(LibraryTrack t, int depth, bool showPlace = false) => new()
    {
        Path = t.Path, Hash = t.Hash, Depth = depth, Name = VirtualLibrary.NameOf(t.Path), Title = t.Title,
        Artist = t.Artist, Album = t.Album, Number = t.Number, Duration = t.Seconds > 0 ? Clock(t.Seconds) : "",
        Detail = showPlace ? VirtualLibrary.Parent(t.Path) : t.Artist,
    };

    private void AddUnder(string folder, int depth, List<RowItem> rows)
    {
        var index = _player.Index;
        foreach (var child in index.ChildFolders(folder))
        {
            rows.Add(FolderRow(child, depth));
            if (_expanded.Contains(child)) AddUnder(child, depth + 1, rows);
        }
        rows.AddRange(index.TracksIn(folder).Select(t => TrackRow(t, depth)));
    }

    private void RebuildRows()
    {
        var rows = new List<RowItem>();
        var index = _player.Index;
        if (_search.Length > 0) rows.AddRange(index.Search(_search).Select(t => TrackRow(t, 0, showPlace: true)));
        else AddUnder(_folder, 0, rows);

        _rows.Clear();
        foreach (var row in rows) _rows.Add(row);
        BuildCrumbs();
        UpdateStates();
        UpdateSelectionBar();
        UpdateEmpty();
        UpdatePlayerBar();
    }

    private void UpdateEmpty()
    {
        if (_rows.Count > 0)
        {
            EmptyText.Text = "";
            return;
        }
        EmptyText.Text = _search.Length > 0 ? "Nothing matches your search."
            : _player.Index.All.Count == 0 ? "Your library is empty. Open Settings to sync it from Immich, or import the web app's catalog.json."
            : "This folder is empty.";
    }

    private void BuildCrumbs()
    {
        Crumbs.Children.Clear();
        if (_search.Length > 0)
        {
            Crumbs.Children.Add(new TextBlock { Text = $"Search results ({_rows.Count})", FontSize = 18, FontWeight = FontWeights.SemiBold });
            return;
        }
        var parts = _folder.Length == 0 ? [] : _folder.Split('/');
        var path = "";
        void Add(string label, string target, bool last)
        {
            var button = new Button
            {
                Content = label, Tag = target, Style = (Style)FindResource("Quiet"), AllowDrop = true,
                FontSize = last ? 18 : 14, FontWeight = last ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = last ? (System.Windows.Media.Brush)FindResource("TextBrush") : (System.Windows.Media.Brush)FindResource("AccentBrush"),
            };
            button.Click += (_, _) => OpenFolder(target);
            button.DragOver += OnFolderDragOver;
            button.DragLeave += OnFolderDragLeave;
            button.Drop += OnFolderDrop;
            Crumbs.Children.Add(button);
            if (!last) Crumbs.Children.Add(new TextBlock { Text = "›", VerticalAlignment = VerticalAlignment.Center, Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush") });
        }
        Add("Library", "", parts.Length == 0);
        for (var i = 0; i < parts.Length; i++)
        {
            path = path.Length == 0 ? parts[i] : path + "/" + parts[i];
            Add(parts[i], path, i == parts.Length - 1);
        }
    }

    private string[] VisiblePaths() => _rows.Where(r => !r.IsFolder).Select(r => r.Path).ToArray();

    /// <summary>Marks the playing song, saved songs and saved visualizations in the list.</summary>
    private void UpdateStates()
    {
        var playing = _player.Current?.Path;
        var state = _player.State;
        foreach (var row in _rows)
        {
            if (row.IsFolder) continue;
            row.State = playing == row.Path ? state : SongState.None;
            row.Saved = _player.SavedHashes.Contains(row.Hash);
            row.Visual = Visualizer.SavedLabel(row.Hash) ?? "";
        }
    }

    // ---- main buttons ------------------------------------------------------------------------------

    private void OnPlayerChanged()
    {
        UpdateStates();
        UpdatePlayerBar();
    }

    private void UpdatePlayerBar()
    {
        var state = _player.State;
        var track = _player.CurrentTrack;
        var current = _player.Current;
        if (current is null)
        {
            NowTitle.Text = "Nothing playing";
            NowSource.Visibility = Visibility.Collapsed;
            Title = "Musich Player";
        }
        else
        {
            var title = track?.Title ?? VirtualLibrary.NameOf(current.Path);
            var album = _player.AlbumOf(current.Path);
            NowTitle.Text = track?.Artist is { Length: > 0 } artist ? $"{title} · {artist}" : title;
            Title = (album.Length > 0 ? $"{album} - {title}" : title) + " · musich";
            var queue = _player.Queue;
            NowSource.Visibility = Visibility.Visible;
            NowSource.Content = $"{queue.Position + 1} of {queue.Items.Count}"
                + (queue.Source is null ? "" : $" in {(queue.Source.Length == 0 ? "Library" : VirtualLibrary.NameOf(queue.Source))}{(queue.Deep ? " and subfolders" : "")}");
        }

        PlayPause.Content = state switch { SongState.Loading => "…", SongState.Playing => "⏸", _ => "▶" };
        PrevButton.IsEnabled = current is not null && _player.Queue.CanGoPrevious;
        NextButton.IsEnabled = current is not null && _player.Queue.CanGoNext;
        ShuffleToggle.IsChecked = _player.Queue.Shuffle;
        LoopToggle.IsChecked = _player.Queue.Loop;

        var controls = _player.ControlsPlayer(_folder, _search.Length > 0, VisiblePaths());
        var place = !controls && _search.Length == 0 && _player.HasPlace(_folder);
        PlayButton.Content = place ? "▶ Resume" : !controls ? "▶ Play" : state == SongState.Loading ? "Loading…" : state == SongState.Playing ? "⏸ Pause" : "▶ Resume";
        StartOverItem.IsEnabled = _search.Length == 0 && (place || _player.Queue.CanResume(_folder, _player.DeepFor(_folder), _player.Finished));
        PlaylistItem.IsEnabled = _search.Length == 0 && _folder.Length > 0;
        PlaylistItem.IsChecked = _player.IsPlaylist(_folder);
    }

    private void OnPlayFolder(object sender, RoutedEventArgs e)
    {
        var visible = VisiblePaths();
        if (_player.ControlsPlayer(_folder, _search.Length > 0, visible)) _player.TogglePlay();
        else if (_search.Length > 0)
        {
            if (visible.Length > 0) _player.PlayFrom(visible[0], _folder, _search, visible);
        }
        else _player.PlayFolder(_folder, null);
    }

    private void OnShufflePlay(object sender, RoutedEventArgs e)
    {
        var visible = VisiblePaths();
        if (_search.Length > 0)
        {
            if (visible.Length == 0) return;
            _player.SetShuffle(true);
            _player.PlayFrom(visible[Random.Shared.Next(visible.Length)], _folder, _search, visible);
        }
        else _player.PlayFolder(_folder, true);
    }

    private void OnPlaylistToggle(object sender, RoutedEventArgs e) => TogglePlaylist(_folder);

    private void TogglePlaylist(string folder)
    {
        if (folder.Length == 0) return;
        var on = !_player.IsPlaylist(folder);
        _player.SetPlaylist(folder, on);
        ShowToast(on ? $"{VirtualLibrary.NameOf(folder)} is a playlist. It will pick up where you left off." : $"{VirtualLibrary.NameOf(folder)} is a plain folder again.", false);
    }

    private void OnStartOver(object sender, RoutedEventArgs e) => _player.PlayFolder(_folder, null, fromStart: true);

    private void OnSubfolders(object sender, RoutedEventArgs e) => _player.IncludeSubfolders = SubfoldersItem.IsChecked;

    private void OnExpandAll(object sender, RoutedEventArgs e)
    {
        foreach (var path in _player.Index.FoldersUnder(_folder)) _expanded.Add(path);
        RebuildRows();
    }

    private void OnCollapseAll(object sender, RoutedEventArgs e)
    {
        _expanded.Clear();
        RebuildRows();
    }

    private void OnDragCopy(object sender, RoutedEventArgs e) => SetDragMode(false);
    private void OnDragMove(object sender, RoutedEventArgs e) => SetDragMode(true);

    private void SetDragMode(bool moves)
    {
        App.Settings.DragMoves = moves;
        DragCopyItem.IsChecked = !moves;
        DragMoveItem.IsChecked = moves;
    }

    private void OnOptions(object sender, RoutedEventArgs e)
    {
        OptionsMenu.PlacementTarget = OptionsButton;
        OptionsMenu.IsOpen = true;
    }

    // ---- searching ---------------------------------------------------------------------------------

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    // ---- selection and rows ------------------------------------------------------------------------

    private List<string> SelectedPaths() => Rows.SelectedItems.Cast<RowItem>().Select(r => r.Path).ToList();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionBar();

    private void UpdateSelectionBar()
    {
        var count = Rows.SelectedItems.Count;
        SelectionBar.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionCount.Text = count == 1 ? "1 selected" : $"{count} selected";
    }

    private void OnClearSelection(object sender, RoutedEventArgs e) => Rows.UnselectAll();

    private static T? Ancestor<T>(DependencyObject? from) where T : DependencyObject
    {
        while (from is not null && from is not T) from = System.Windows.Media.VisualTreeHelper.GetParent(from);
        return from as T;
    }

    private void OnRowsMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(null);
        var source = e.OriginalSource as DependencyObject;
        _dragCandidate = Ancestor<ListBoxItem>(source) is not null && Ancestor<ButtonBase>(source) is null;
        if (Ancestor<ButtonBase>(source) is { Tag: "toggle" } button && button.DataContext is RowItem row)
        {
            e.Handled = true;
            OnToggle(row);
        }
    }

    private void OnToggle(RowItem row)
    {
        if (row.IsFolder)
        {
            if (!_expanded.Remove(row.Path)) _expanded.Add(row.Path);
            var selected = SelectedPaths();
            RebuildRows();
            foreach (var r in _rows.Where(r => selected.Contains(r.Path))) Rows.SelectedItems.Add(r);
        }
        else
        {
            _player.PlayFrom(row.Path, _folder, _search, VisiblePaths());
        }
    }

    private void OnRowDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Ancestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null) return;
        if (sender is ListBoxItem { DataContext: RowItem row }) Activate(row);
    }

    private void Activate(RowItem row)
    {
        if (row.IsFolder) OpenFolder(row.Path);
        else _player.PlayFrom(row.Path, _folder, _search, VisiblePaths());
    }

    private void OnRowsKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Rows.SelectedItem is RowItem row)
        {
            Activate(row);
            e.Handled = true;
        }
        else if (e.Key == Key.F2)
        {
            Rename();
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && Rows.SelectedItems.Count > 0)
        {
            RemoveCopies();
            e.Handled = true;
        }
    }

    // ---- organizing --------------------------------------------------------------------------------

    private void Edit(string action, IReadOnlyList<string> items, string destination, string name = "")
    {
        if (_player.Edit(action, items, destination, name) is { } error) ShowToast(error, true);
    }

    private void OnNewFolder(object sender, RoutedEventArgs e)
    {
        if (_search.Length > 0) OpenFolder(_folder);
        var name = PromptDialog.Ask(this, "New folder", $"Create a folder in {(_folder.Length == 0 ? "Library" : VirtualLibrary.NameOf(_folder))}.", "", "Create");
        if (name is { Length: > 0 }) Edit("create", [], _folder, name);
    }

    private void Rename()
    {
        if (Rows.SelectedItems.Count != 1 || Rows.SelectedItem is not RowItem { IsFolder: true } row) return;
        var name = PromptDialog.Ask(this, "Rename folder", "", row.Name, "Rename");
        if (name is { Length: > 0 } && name != row.Name) Edit("rename", [row.Path], "", name);
    }

    private void OnCopyTo(object sender, RoutedEventArgs e) => ChooseDestination("copy");
    private void OnMoveTo(object sender, RoutedEventArgs e) => ChooseDestination("move");

    private void ChooseDestination(string action)
    {
        var items = _player.Topmost(SelectedPaths());
        if (items.Count == 0) return;
        var verb = action == "copy" ? "Copy" : "Move";
        var what = items.Count == 1 ? $"“{VirtualLibrary.NameOf(items[0])}”" : $"{items.Count} items";
        var destination = FolderPickerDialog.Choose(this, _player.Index, $"{verb} {what} to…", verb, _folder);
        if (destination is not null) Edit(action, items, destination);
    }

    private void OnRemoveCopy(object sender, RoutedEventArgs e) => RemoveCopies();

    private void RemoveCopies()
    {
        var items = _player.Topmost(SelectedPaths());
        if (items.Count == 0) return;
        var what = items.Count == 1 ? $"“{VirtualLibrary.NameOf(items[0])}”" : $"{items.Count} items";
        if (MessageBox.Show(this, $"Remove {what} from this folder?\n\nOnly extra copies and empty folders can be removed, so a song never drops out of the library.",
                "Remove copy", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        Edit("delete", items, "");
    }

    // ---- drag and drop -------------------------------------------------------------------------------

    private const string DragFormat = "musich/paths";

    private void OnRowsMouseMove(object sender, MouseEventArgs e)
    {
        if (!_dragCandidate || e.LeftButton != MouseButtonState.Pressed) return;
        var at = e.GetPosition(null);
        if (Math.Abs(at.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(at.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _dragCandidate = false;
        if (Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext is not RowItem row) return;
        if (!Rows.SelectedItems.Contains(row))
        {
            Rows.UnselectAll();
            Rows.SelectedItems.Add(row);
        }
        var items = _player.Topmost(SelectedPaths()).ToArray();
        var data = new DataObject();
        data.SetData(DragFormat, items);
        DragDrop.DoDragDrop(Rows, data, DragDropEffects.Copy | DragDropEffects.Move);
        ClearDropHighlight();
    }

    private static string? FolderOf(object sender) => sender switch
    {
        Button { Tag: string path } => path,
        FrameworkElement { DataContext: FolderNode n } => n.Path,
        FrameworkElement { DataContext: RowItem { IsFolder: true } r } => r.Path,
        _ => null,
    };

    private static DragDropEffects EffectFor(DragEventArgs e)
    {
        if ((e.KeyStates & DragDropKeyStates.ControlKey) != 0) return DragDropEffects.Copy;
        if ((e.KeyStates & DragDropKeyStates.ShiftKey) != 0) return DragDropEffects.Move;
        return App.Settings.DragMoves ? DragDropEffects.Move : DragDropEffects.Copy;
    }

    private FrameworkElement? _dropHighlight;

    private void ClearDropHighlight()
    {
        if (_dropHighlight is Control c) c.ClearValue(BackgroundProperty);
        _dropHighlight = null;
    }

    private void OnFolderDragOver(object sender, DragEventArgs e)
    {
        e.Handled = true;
        var target = FolderOf(sender);
        if (target is null || e.Data.GetData(DragFormat) is not string[] items
            || items.Any(i => target == i || (VirtualLibrary.Within(target, i) && _player.Index.IsFolder(i))))
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = EffectFor(e);
        if (sender is Control control && !ReferenceEquals(_dropHighlight, control))
        {
            ClearDropHighlight();
            control.Background = (System.Windows.Media.Brush)FindResource("DropBrush");
            _dropHighlight = control;
        }
    }

    private void OnFolderDragLeave(object sender, DragEventArgs e) => ClearDropHighlight();

    private void OnFolderDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        ClearDropHighlight();
        if (FolderOf(sender) is not { } target || e.Data.GetData(DragFormat) is not string[] items) return;
        Edit(EffectFor(e) == DragDropEffects.Move ? "move" : "copy", items, target);
    }

    // ---- context menu ----------------------------------------------------------------------------------

    private void OnRowsRightDown(object sender, MouseButtonEventArgs e)
    {
        if (Ancestor<ListBoxItem>(e.OriginalSource as DependencyObject) is { DataContext: RowItem row } && !Rows.SelectedItems.Contains(row))
        {
            Rows.UnselectAll();
            Rows.SelectedItems.Add(row);
        }
    }

    private void OnRowsContext(object sender, ContextMenuEventArgs e)
    {
        var selected = SelectedPaths();
        if (selected.Count == 0)
        {
            e.Handled = true;
            return;
        }
        var index = _player.Index;
        var items = _player.Topmost(selected);
        var menu = new ContextMenu();
        void Add(string header, Action action, bool enabled = true)
        {
            var item = new MenuItem { Header = header, IsEnabled = enabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        Add("▶ Play", () => _player.PlaySelected(items));
        if (items.Count == 1 && index.IsFolder(items[0]))
        {
            Add("Open folder", () => OpenFolder(items[0]));
            var folder = items[0];
            Add(_player.IsPlaylist(folder) ? "✓ Playlist (remembers its place)" : "Make a playlist", () => TogglePlaylist(folder));
        }
        else if (items.Count == 1 && _search.Length > 0) Add("Show its folder", () => OpenFolder(VirtualLibrary.Parent(items[0])));
        menu.Items.Add(new Separator());
        Add("Copy to…", () => ChooseDestination("copy"));
        Add("Move to…", () => ChooseDestination("move"));
        Add("Rename (F2)", Rename, items.Count == 1 && index.IsFolder(items[0]));
        Add("Remove copy (Del)", RemoveCopies);
        menu.Items.Add(new Separator());

        var visual = new MenuItem { Header = "✨ Visualization…" };
        var hashes = _player.TracksOf(items, _player.IncludeSubfolders).Select(t => t.Hash).Distinct().ToList();
        void AddVisual(string key, string text)
        {
            var current = hashes.Count > 0 && hashes.All(h => (Visualizer.Visuals.TryGetValue(h, out var v) && v.Saved ? v.Mode : "") == key);
            var entry = new MenuItem { Header = (current ? "✓ " : "") + text, IsEnabled = hashes.Count > 0 };
            entry.Click += (_, _) =>
            {
                Visualizer.Keep(hashes, key, key.Length > 0);
                ShowToast(key.Length > 0 ? $"{text} for {(hashes.Count == 1 ? "this song" : hashes.Count + " songs")}." : "No saved visualization.", false);
            };
            visual.Items.Add(entry);
        }
        AddVisual("", "Not saved (last used)");
        visual.Items.Add(new Separator());
        foreach (var (key, name) in Visuals.VisualizerRenderer.Modes) AddVisual(key, name+ (key == "hippy" ? " (needs stems)" : ""));
        menu.Items.Add(visual);

        var anySaved = hashes.Any(_player.SavedHashes.Contains);
        Add("⬇ Save offline", () => SaveOffline(items));
        Add("Remove saved copy", () => RemoveOffline(items), anySaved);
        Rows.ContextMenu = menu;
    }

    // ---- offline ---------------------------------------------------------------------------------------

    private void OnSaveOfflineMenu(object sender, RoutedEventArgs e) => SaveOffline(Rows.SelectedItems.Count > 0 ? _player.Topmost(SelectedPaths()) : [_folder]);

    private void OnRemoveOfflineMenu(object sender, RoutedEventArgs e) => RemoveOffline(Rows.SelectedItems.Count > 0 ? _player.Topmost(SelectedPaths()) : [_folder]);

    private void RemoveOffline(List<string> items)
    {
        var hashes = _player.TracksOf(items, _player.IncludeSubfolders).Select(t => t.Hash).ToList();
        var count = hashes.Count(_player.SavedHashes.Contains);
        _player.RemoveOffline(hashes);
        ShowToast(count == 0 ? "None of these songs were saved." : $"Removed {count} saved songs.", false);
    }

    private async void SaveOffline(List<string> items)
    {
        if (_offline is not null)
        {
            ShowToast("Songs are already being saved.", true);
            return;
        }
        var tracks = _player.TracksOf(items, _player.IncludeSubfolders);
        if (tracks.Count == 0)
        {
            ShowToast("There are no songs here.", true);
            return;
        }
        _offline = new CancellationTokenSource();
        var progress = new Progress<(int Done, int Total)>(p => TopStatus.Text = $"Saving offline… {p.Done} of {p.Total}");
        try
        {
            var (saved, failed) = await _player.SaveOfflineAsync(tracks, progress, _offline.Token);
            ShowToast(failed == 0 ? $"Saved {saved} songs for offline." : $"Saved {saved} songs; {failed} could not be downloaded.", failed > 0);
        }
        catch (OperationCanceledException)
        {
            // The window is closing.
        }
        finally
        {
            _offline = null;
            TopStatus.Text = "";
        }
    }

    // ---- player bar ------------------------------------------------------------------------------------

    private void OnPlayPause(object sender, RoutedEventArgs e)
    {
        if (_player.Current is null) OnPlayFolder(sender, e);
        else _player.TogglePlay();
    }

    private void OnPrevious(object sender, RoutedEventArgs e) => _player.Previous();
    private void OnNext(object sender, RoutedEventArgs e) => _player.Next();
    private void OnShuffleToggle(object sender, RoutedEventArgs e) => _player.SetShuffle(ShuffleToggle.IsChecked == true);
    private void OnLoopToggle(object sender, RoutedEventArgs e) => _player.SetLoop(LoopToggle.IsChecked == true);

    private void OnShowSource(object sender, RoutedEventArgs e)
    {
        if (_player.Current is { } current && _player.Index.HasTrack(current.Path))
        {
            ShowPage(true);
            OpenFolder(VirtualLibrary.Parent(current.Path));
        }
    }

    private void OnVolume(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsLoaded) _player.SetVolume(e.NewValue);
    }

    private void OnSeekStarted(object sender, DragStartedEventArgs e) => _seeking = true;

    private void OnSeekCompleted(object sender, DragCompletedEventArgs e)
    {
        _seeking = false;
        _player.Seek(TimeSpan.FromSeconds(SeekBar.Value));
    }

    private void OnSeekChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        TimeText.Text = Clock(e.NewValue);
        if (!_updating && !_seeking) _player.Seek(TimeSpan.FromSeconds(e.NewValue));
    }

    private void OnTick()
    {
        var ready = _player.Ready;
        var duration = ready ? _player.Audio.Duration.TotalSeconds : (_player.CurrentTrack?.Seconds ?? 0);
        var position = ready ? _player.Audio.Position.TotalSeconds : _player.RestoreTime.TotalSeconds;
        _updating = true;
        SeekBar.Maximum = Math.Max(1, duration);
        SeekBar.IsEnabled = _player.Current is not null && duration > 0;
        if (!_seeking) SeekBar.Value = Math.Min(position, SeekBar.Maximum);
        DurationText.Text = Clock(duration);
        TimeText.Text = Clock(_seeking ? SeekBar.Value : position);
        _updating = false;
        _player.SavePosition();
    }

    private void OnEq(object sender, RoutedEventArgs e)
    {
        if (_eq is { IsLoaded: true })
        {
            _eq.Activate();
            return;
        }
        _eq = new EqWindow(_mixer) { Owner = this };
        _eq.Show();
    }

    // ---- visualizer and full screen --------------------------------------------------------------------

    private void OnVisualizer(object sender, RoutedEventArgs e) => ToggleVisualizer();

    private void ToggleVisualizer()
    {
        if (Visualizer.Visibility == Visibility.Visible) CloseVisualizer();
        else OpenVisualizer();
    }

    private void OpenVisualizer()
    {
        _fullAtVisualizerOpen = _full;
        Visualizer.Open();
        SetKeepAwake(true);
        if (!_full && App.Db.Get("visualizerFull") == "1") SetFullScreen(true);
        Visualizer.SetFullScreenState(_full);
    }

    private void CloseVisualizer()
    {
        if (Visualizer.Visibility != Visibility.Visible) return;
        // Remember whether it was left full screen, so it opens that way next time.
        App.Db.Set("visualizerFull", _full ? "1" : "0");
        Visualizer.Close();
        SetKeepAwake(false);
        if (_full && !_fullAtVisualizerOpen) SetFullScreen(false);
        Focus();
    }

    private void OnFullScreenClick(object sender, RoutedEventArgs e) => SetFullScreen(!_full);

    private void SetFullScreen(bool on)
    {
        if (on == _full) return;
        _full = on;
        if (on)
        {
            _beforeState = WindowState;
            _beforeStyle = WindowStyle;
            _beforeResize = ResizeMode;
            WindowState = WindowState.Normal;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            Topmost = true;
        }
        else
        {
            Topmost = false;
            WindowStyle = _beforeStyle;
            ResizeMode = _beforeResize;
            WindowState = _beforeState;
        }
        FullScreenButton.Content = on ? "⛶ Exit full screen" : "⛶ Full screen";
        Visualizer.SetFullScreenState(on);
    }

    private const uint EsContinuous = 0x80000000, EsDisplayRequired = 0x2, EsSystemRequired = 0x1;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    /// <summary>Keeps the screen on while the visualizer shows, like the web app's wake lock.</summary>
    private static void SetKeepAwake(bool on) =>
        SetThreadExecutionState(on ? EsContinuous | EsDisplayRequired | EsSystemRequired : EsContinuous);

    // ---- keys ------------------------------------------------------------------------------------------

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var typing = Keyboard.FocusedElement is TextBox or PasswordBox or ComboBox;
        switch (e.Key)
        {
            case Key.F11:
                SetFullScreen(!_full);
                e.Handled = true;
                break;
            case Key.Escape when Visualizer.Visibility == Visibility.Visible:
                CloseVisualizer();
                e.Handled = true;
                break;
            case Key.Escape when _full:
                SetFullScreen(false);
                e.Handled = true;
                break;
            case Key.F when Keyboard.Modifiers == ModifierKeys.Control:
                ShowPage(true);
                SearchBox.Focus();
                e.Handled = true;
                break;
            case Key.V when !typing && Keyboard.Modifiers == ModifierKeys.None && Visualizer.Visibility != Visibility.Visible && LibraryRoot.IsVisible:
                OpenVisualizer();
                e.Handled = true;
                break;
            case Key.Space when !typing && Keyboard.FocusedElement is not (ButtonBase or Slider):
                _player.TogglePlay();
                e.Handled = true;
                break;
            case Key.MediaPlayPause:
                _player.TogglePlay();
                e.Handled = true;
                break;
            case Key.MediaNextTrack:
                _player.Next();
                e.Handled = true;
                break;
            case Key.MediaPreviousTrack:
                _player.Previous();
                e.Handled = true;
                break;
        }
    }

    private const int WmAppCommand = 0x0319;

    /// <summary>The keyboard's media keys, which Windows sends as app commands.</summary>
    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmAppCommand) return IntPtr.Zero;
        var command = (int)(((long)lParam >> 16) & 0xfff);
        switch (command)
        {
            case 11: _player.Next(); break;
            case 12: _player.Previous(); break;
            case 14: _player.TogglePlay(); break;
            case 46: _player.Pause(); break;
            case 47: _player.Resume(); break;
            default: return IntPtr.Zero;
        }
        handled = true;
        return (IntPtr)1;
    }
}
