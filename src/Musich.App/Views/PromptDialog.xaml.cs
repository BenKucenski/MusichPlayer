using System.Windows;

namespace Musich.App.Views;

public partial class PromptDialog : Window
{
    private PromptDialog(string heading, string body, string initial, string ok)
    {
        InitializeComponent();
        Title = heading;
        Heading.Text = heading;
        Body.Text = body;
        Body.Visibility = body.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Input.Text = initial;
        Ok.Content = ok;
        Loaded += (_, _) =>
        {
            Input.Focus();
            Input.SelectAll();
        };
    }

    public string Value => Input.Text.Trim();

    private void OnOk(object sender, RoutedEventArgs e) => DialogResult = true;

    /// <summary>Asks for a line of text. Null if cancelled.</summary>
    public static string? Ask(Window owner, string heading, string body, string initial, string ok = "OK")
    {
        var dialog = new PromptDialog(heading, body, initial, ok) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }
}
