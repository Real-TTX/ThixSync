using Avalonia;
using Avalonia.Controls;
using MatDesktop;

namespace ThixSync;

internal static class Program
{
    /// <summary>
    /// One program for everything (App decides): the application and - on Windows - its setup.
    /// The application ends through "Beenden" (tray / menu bar) – when its window closes only with "Anwendung ins Tray minimieren" off
    /// (TrayBehavior).
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        // a restart (the setting Language) waits until the old process has ended, so this one is the first instance
        args = MatDesktop.MatRestart.WaitForPrevious(args);
        // First of all: no error ends ThixSync without a report (and on Windows a message box).
        var isSnapshot = args.Contains(Snapshot.Argument);
        ThixSync.Core.Infrastructure.ProblemReports.Install(showMessageBox: !args.Contains(SelfTest.Argument) && !isSnapshot);

        // The self test and the snapshots work in a fresh folder of their own (before anything reads the data folder).
        if (args.Contains(SelfTest.Argument) || isSnapshot)
        {
            Environment.SetEnvironmentVariable(ThixSync.Core.Infrastructure.AppPaths.DataDirectoryVariable,
                Path.Combine(Path.GetTempPath(), isSnapshot ? "thixsync-snapshot" : "thixsync-self-test", Guid.NewGuid().ToString("N")));
        }

        // The snapshots draw the windows headless: no screen, no tray, no shortcut, no single-instance check.
        if (isSnapshot)
        {
            return Snapshot.Run(args);
        }

        // A Mac opens no window while its display sleeps (Avalonia cannot start): the start waits until somebody wakes it.
        MatDesktop.MatDisplay.WaitUntilOn(args);
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
    }

    /// <summary>Also used by the XAML previewer.</summary>
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .UseMatFonts()
            // "Anwendung ins Tray minimieren" on: it starts in the menu bar only, the Dock shows it while its window is open (TrayBehavior);
            // off: an ordinary app in the Dock.
            // DisableDefaultApplicationMenuItems: the menu of the program in German, without "About Avalonia" (MatAppMenu) – set here and
            // not with UseMatAppMenu(): Avalonia keeps only the last MacOSPlatformOptions, the two would undo each other.
            .With(new MacOSPlatformOptions
            {
                ShowInDock = !ThixSync.Core.Business.SettingsService.Get().MinimizeToTray,
                DisableDefaultApplicationMenuItems = true,
            })
            .With(new Win32PlatformOptions { OverlayPopups = true })
            .LogToTrace();
}
