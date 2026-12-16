using System.Runtime.Versioning;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using MatDesktop;
using ThixSync.Controls;
using ThixSync.Core.Business;
using ThixSync.Core.Infrastructure;
using ThixSync.Core.Models;

namespace ThixSync.Setup;

/// <summary>
/// The Windows setup of ThixSync in MatDesktop's setup window (SETUP-01, SETUP-02): one window for install, update and
/// uninstall, 600 × 560, the footer with "Version x · channel" (SETUP-07). Install: Welcome (per user, no administrator
/// rights, where to: SETUP-03) → Options → Progress → Finish. Update: Welcome with the installed and the new version →
/// Progress → Finish. Uninstall: what goes and "Auch meine Aufträge, Verbindungen und Protokolle löschen" (off) → Progress → Finish (SETUP-04). The work
/// (InstallService, business layer) runs on a background task and reports its steps; the window only steers and cannot be
/// closed halfway through.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class ThixSyncSetup
{
    /// <summary>Shows the assistant; <paramref name="finished"/> gets true when the program folder has to be removed after this process ended.</summary>
    public static void Run(bool isUninstall, Action<bool> finished)
    {
        var removeProgramFolder = false;
        var isUpdate = !isUninstall && InstallService.IsInstalled;
        var source = App.ExecutablePath;
        MatSetupWindow? window = null;
        window = Create(isUninstall, isUpdate, InstallService.InstalledVersion, InstallService.ProgramFolder, async run =>
        {
            void Report(string step) => run.Progress.Report(new MatSetupReport(step, MatSetupStepState.Done));
            try
            {
                if (isUninstall)
                {
                    removeProgramFolder = await Task.Run(() => InstallService.Uninstall(run.DeleteData, Report));
                    window!.Steps[^1].Text = UninstalledText(run.DeleteData);
                }
                else
                {
                    var choices = isUpdate ? null : Choices(run.Options);
                    await Task.Run(() => InstallService.Install(source, choices, Report));
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
                                                  or System.Runtime.InteropServices.COMException or System.Security.SecurityException)
            {
                Log.Error(isUninstall ? "Uninstall failed" : "Setup failed", exception);
                throw new InvalidOperationException(F("{0}\n\nDetails stehen im Protokoll ({1}).", "{0}\n\nDetails are in the log ({1}).", exception.Message, AppPaths.LogDirectory), exception);
            }
        });

        window.Finished += (_, _) =>
        {
            if (window.StartNow)
            {
                InstallService.StartInstalled();
            }

            finished(removeProgramFolder);
        };
        window.Show();
        window.Activate();
    }

    /// <summary>
    /// The window for install (or update) or uninstall, with what it shows decided here once: the mode, the installed
    /// version and the program folder. <paramref name="work"/> is the work of the Install, Update or Uninstall button.
    /// The self test and the snapshots pass work that touches nothing.
    /// </summary>
    public static MatSetupWindow Create(bool isUninstall, bool isUpdate, string? installedVersion, string programFolder, Func<MatSetupRun, Task> work)
    {
        var mode = isUninstall ? MatSetupMode.Uninstall : isUpdate ? MatSetupMode.Update : MatSetupMode.Setup;
        IReadOnlyList<MatSetupStep> steps = mode switch
        {
            MatSetupMode.Uninstall =>
            [
                MatSetupStep.Uninstall(T("Programm, Startmenü-Eintrag, Desktop-Verknüpfung und Autostart werden entfernt. Deine Dateien bleiben, wo sie sind; Aufträge und Verbindungen in der MatCloud bleiben in der Cloud.", "The program, the Start menu entry, the desktop shortcut and the autostart will be removed. Your files stay where they are; jobs and connections in MatCloud stay in the cloud.")),
            ],
            MatSetupMode.Update =>
            [
                MatSetupStep.Welcome(string.Empty, Note(T("Ein laufendes ThixSync wird beendet und danach wieder gestartet. Laufende Synchronisationen setzen danach fort; Aufträge und Verbindungen bleiben erhalten.", "A running ThixSync will be closed and started again afterwards. Running syncs then continue; jobs and connections are kept."))),
            ],
            _ =>
            [
                // SETUP-03: for the user, without administrator rights, and where to. The folder on a line of its own: wrapped
                // inside a sentence the path breaks after "C:".
                MatSetupStep.Welcome(
                    T("ThixSync hält deine Ordner gleich und sichert sie – zwischen diesem Computer, externen Laufwerken, NAS, Servern, Cloud-Speichern und anderen Computern. Nach Zeitplan, bei Änderungen oder auf Knopfdruck.", "ThixSync keeps your folders in sync and backs them up – between this computer, external drives, NAS, servers, cloud storage and other computers. On a schedule, on changes or at the push of a button."),
                    Note(F("Wird für dein Benutzerkonto installiert – ohne Administratorrechte – nach\n{0}", "Will be installed for your user account – without administrator rights – to\n{0}", programFolder))),
                MatSetupStep.WithOptions(null, [.. Options()]),
            ],
        };

        var finish = isUninstall
            ? MatSetupStep.Finish(UninstalledText(deleteData: false), offersStart: false)
            : MatSetupStep.Finish(F("ThixSync {0} ist installiert. Öffne es über das Startmenü oder das Symbol im Infobereich.", "ThixSync {0} is installed. Open it from the Start menu or the icon in the notification area.", AppInfo.Version));
        var version = isUninstall ? installedVersion ?? AppInfo.Version : AppInfo.Version;
        var window = new MatSetupWindow(new MatSetup(AppInfo.ProductName, version, AppInfo.Channel, mode, steps, work)
        {
            Logo = Ui.Logo,
            WordMark = WordMark(),
            InstalledVersion = installedVersion ?? T("eine ältere Version", "an older version"),
            Finish = finish,
            DeleteDataText = T("Auch meine Aufträge, Verbindungen und Protokolle löschen", "Also delete my jobs, connections and logs"),
            DeleteDataDescription = T("Aufträge, Verbindungen, Passwörter, Protokolle und Einstellungen auf diesem Computer. Ohne Haken bleiben sie für eine spätere Installation erhalten. Deine synchronisierten Dateien werden nie gelöscht.", "Jobs, connections, passwords, logs and settings on this computer. Unchecked, they are kept for a later installation. Your synced files are never deleted."),
        });
        return window;
    }

    /// <summary>
    /// The switches of the Options step from the install options (installer.json, SETUP-08), each on as its default: the same
    /// questions MatLauncher asks before it installs quietly.
    /// </summary>
    internal static IEnumerable<MatSetupOption> Options()
    {
        var config = InstallerOptions.Config;
        if (config.Autostart is { } autostart)
        {
            yield return MatSetupOption.Autostart(T("Im Infobereich, ohne Fenster – damit Zeitpläne laufen", "In the notification area, without a window – so schedules run")) with { IsOn = autostart.Default };
        }

        if (config.MinimizeToTray is { } tray)
        {
            yield return new MatSetupOption("tray", TrayBehavior.Title, TrayBehavior.Description, tray.Default);
        }

        if (config.DesktopShortcut is { } shortcut)
        {
            yield return MatSetupOption.DesktopShortcut(T("Ein Startmenü-Eintrag wird immer angelegt", "A Start menu entry is always created")) with { IsOn = shortcut.Default };
        }

        if (config.AutomaticUpdates is { } updates)
        {
            yield return MatSetupOption.AutomaticUpdates(T("Neue Versionen ohne Rückfrage, ThixSync startet danach neu", "New versions without asking, ThixSync restarts afterwards")) with { IsOn = updates.Default };
        }

        if (config.CliPath is { } cliPath && OperatingSystem.IsWindows())
        {
            yield return new MatSetupOption(CliOptionKey, T("Befehlszeile thixsync-cli zum PATH hinzufügen", "Add the command line thixsync-cli to the PATH"),
                T("Damit „thixsync-cli“ in jeder Eingabeaufforderung und PowerShell bereitsteht", "So “thixsync-cli” is ready in every command prompt and PowerShell"), cliPath.Default);
        }

        // ThixSync opens no files: installer.json offers no file types, so there is no switch for them.
    }

    /// <summary>The answers of the Options step as install choices.</summary>
    internal static InstallChoices Choices(IReadOnlyDictionary<string, bool> options) => new(
        options.TryGetValue("shortcut", out var shortcut) ? shortcut : null,
        options.TryGetValue("autostart", out var autostart) ? autostart : null,
        options.TryGetValue("updates", out var updates) ? updates : null,
        CliPath: options.TryGetValue(CliOptionKey, out var cliPath) ? cliPath : null,
        MinimizeToTray: options.TryGetValue("tray", out var tray) ? tray : null);

    /// <summary>The key of the switch "thixsync-cli on the PATH" in the Options step.</summary>
    internal const string CliOptionKey = "cli";

    /// <summary>The word mark of the title bar ("Thix" and "Sync" in the accent text) for the header of the setup.</summary>
    private static TextBlock WordMark()
    {
        var mark = new TextBlock { FontSize = MatTokens.Type.Fs2xl, FontWeight = Avalonia.Media.FontWeight.SemiBold };
        var accent = new Run("Sync");
        accent.Bind(TextElement.ForegroundProperty, mark.GetResourceObservable("Mat.AccentText"));
        mark.Inlines = [new Run("Thix"), accent];
        return mark;
    }

    /// <summary>A note under the text of a step, in the tint of information.</summary>
    private static InfoBar Note(string text)
    {
        var note = new InfoBar { Margin = new Avalonia.Thickness(0) };
        note.Show(text, InfoSeverity.Info);
        return note;
    }

    private static string UninstalledText(bool deleteData) =>
        deleteData ? T("Programm, Aufträge und Verbindungen wurden entfernt. Deine Dateien sind unberührt.", "The program, jobs and connections were removed. Your files are untouched.") : T("Das Programm wurde entfernt. Deine Aufträge und Verbindungen bleiben erhalten.", "The program was removed. Your jobs and connections are kept.");
}
