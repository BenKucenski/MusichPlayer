using System.Windows;
using System.Windows.Input;
using Musich.App.Services;
using Musich.Core.Library;

namespace Musich.App.Views;

public partial class FolderPickerDialog : Window
{
    private FolderPickerDialog(LibraryIndex index, string heading, string ok, string start)
    {
        InitializeComponent();
        Title = heading;
        Heading.Text = heading;
        Ok.Content = ok;
        var root = Build(index, "", "Library", start);
        root.IsExpanded = true;
        Tree.ItemsSource = new[] { root };
        Loaded += (_, _) => SelectRoot();
    }

    public string Folder { get; private set; } = "";

    private static FolderNode Build(LibraryIndex index, string path, string name, string start)
    {
        var node = new FolderNode { Path = path, Name = name };
        foreach (var child in index.ChildFolders(path))
        {
            node.Children.Add(Build(index, child, VirtualLibrary.NameOf(child), start));
        }
        // Open the way down to where the user is, so the current place is visible.
        node.IsExpanded = path.Length == 0 || VirtualLibrary.Within(start, path);
        return node;
    }

    private void SelectRoot()
    {
        // Starts on the top of the library; the way down to the current folder is already open.
        Tree.UpdateLayout();
        if (Tree.ItemContainerGenerator.ContainerFromIndex(0) is System.Windows.Controls.TreeViewItem root) root.IsSelected = true;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        if (Tree.SelectedItem is not FolderNode node) return;
        Folder = node.Path;
        DialogResult = true;
    }

    private void OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (Tree.SelectedItem is FolderNode && e.OriginalSource is FrameworkElement { DataContext: FolderNode }) OnOk(sender, e);
    }

    /// <summary>Returns the chosen folder path ("" is the top), or null if cancelled.</summary>
    public static string? Choose(Window owner, LibraryIndex index, string heading, string ok, string start)
    {
        var dialog = new FolderPickerDialog(index, heading, ok, start) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Folder : null;
    }
}
