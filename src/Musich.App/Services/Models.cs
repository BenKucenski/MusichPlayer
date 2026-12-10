using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;

namespace Musich.App.Services;

public abstract class Notifier : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise(params string[] names)
    {
        foreach (var name in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}

/// <summary>One line of the open folder: a subfolder or a song.</summary>
public sealed class RowItem : Notifier
{
    private static readonly Brush Accent = Freeze(new SolidColorBrush(Color.FromRgb(0xc9, 0xbc, 0xff)));
    private static readonly Brush Plain = Freeze(new SolidColorBrush(Color.FromRgb(0xea, 0xe9, 0xf2)));

    private SongState _state;
    private bool _saved;
    private string _visual = "";
    private bool _expanded;

    private static Brush Freeze(Brush b) { b.Freeze(); return b; }

    public required string Path { get; init; }
    public bool IsFolder { get; init; }
    public bool IsPlaylist { get; init; }
    public int Depth { get; init; }
    public string Name { get; init; } = "";
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string Hash { get; init; } = "";
    public int Number { get; init; }
    public string Duration { get; init; } = "";
    public string Detail { get; init; } = "";

    public double IndentWidth => Depth * 18;

    public bool Expanded
    {
        get => _expanded;
        set { if (Set(ref _expanded, value)) Raise(nameof(ToggleGlyph)); }
    }

    public SongState State
    {
        get => _state;
        set { if (Set(ref _state, value)) Raise(nameof(ToggleGlyph), nameof(TitleBrush), nameof(NumberText), nameof(ToggleTip)); }
    }

    public bool Saved
    {
        get => _saved;
        set { if (Set(ref _saved, value)) Raise(nameof(Markers)); }
    }

    public string Visual
    {
        get => _visual;
        set { if (Set(ref _visual, value)) Raise(nameof(Markers)); }
    }

    public string ToggleGlyph => IsFolder ? (Expanded ? "▾" : "▸") : State switch
    {
        SongState.Playing => "⏸",
        SongState.Loading => "…",
        SongState.Failed => "↻",
        _ => "▶",
    };

    public string ToggleTip => IsFolder ? (Expanded ? "Collapse" : "Expand") : State switch
    {
        SongState.Playing => "Pause",
        SongState.Paused => "Resume",
        SongState.Loading => "Loading",
        SongState.Failed => "Try again",
        _ => "Play",
    };

    public string NumberText => IsFolder ? (IsPlaylist ? "🎶" : "📁") : State == SongState.None ? (Number > 0 ? Number.ToString() : "") : "♪";
    public Brush TitleBrush => State != SongState.None ? Accent : Plain;
    public string Markers => (Visual.Length > 0 ? "✨ " : "") + (Saved ? "⬇" : "");
    public string MarkersTip => (Visual.Length > 0 ? $"Visualization: {Visual}. " : "") + (Saved ? "Saved for offline." : "");
}

public sealed class FolderNode : Notifier
{
    private bool _expanded;
    private string _count = "";

    public required string Path { get; init; }
    public string Name { get; init; } = "";
    public bool IsPlaylist { get; init; }
    /// <summary>The name shown in the tree, marked when the folder is a playlist.</summary>
    public string Label => IsPlaylist ? "🎶 " + Name : Name;
    public ObservableCollection<FolderNode> Children { get; } = [];

    public string Count
    {
        get => _count;
        set => Set(ref _count, value);
    }

    public bool IsExpanded
    {
        get => _expanded;
        set => Set(ref _expanded, value);
    }

    private bool _selected;

    public bool IsSelected
    {
        get => _selected;
        set => Set(ref _selected, value);
    }
}

/// <summary>Turns an indent in pixels into the left margin of a row's first cell.</summary>
public sealed class IndentConverter : System.Windows.Data.IValueConverter
{
    public static readonly IndentConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        new Thickness(value is double d ? d : 0, 0, 0, 0);

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}
