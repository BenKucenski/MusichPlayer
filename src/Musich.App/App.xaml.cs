using System.IO;
using System.Windows;
using Musich.Core.Data;
using Musich.App.Services;

namespace Musich.App;

public partial class App : Application
{
    public static MusichDb Db { get; private set; } = null!;
    public static AppSettings Settings { get; private set; } = null!;
    public static PlayerController Player { get; private set; } = null!;

    /// <summary>Where the catalog, settings and offline songs live. MUSICH_DATA moves it (handy for testing).</summary>
    public static string DataFolder { get; } = Environment.GetEnvironmentVariable("MUSICH_DATA")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MusichPlayer");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            LogCrash(args.Exception);
            MessageBox.Show(args.Exception.Message, "Musich Player", MessageBoxButton.OK, MessageBoxImage.Error);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) => LogCrash(args.ExceptionObject as Exception);

        try
        {
            Db = new MusichDb(Path.Combine(DataFolder, "musich.db"));
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not open the library database in " + DataFolder + ".\n\n" + ex.Message,
                "Musich Player", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
            return;
        }
        Settings = new AppSettings(Db);
        Db.PurgeCachedOlderThan(Settings.KeepDays);
        Player = new PlayerController(Db, Settings);
        Player.StemService.Prune(Settings.StemDays);
        new MainWindow().Show();
    }

    /// <summary>Keeps the last error next to the database, so a failure can be reported with its details.</summary>
    private static void LogCrash(Exception? error)
    {
        try
        {
            Directory.CreateDirectory(DataFolder);
            File.AppendAllText(Path.Combine(DataFolder, "error.log"), $"{DateTime.Now:u}\n{error}\n\n");
        }
        catch (IOException)
        {
            // Nowhere to write it; the message box still shows.
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Player?.Dispose();
        Db?.Dispose();
        base.OnExit(e);
    }
}
