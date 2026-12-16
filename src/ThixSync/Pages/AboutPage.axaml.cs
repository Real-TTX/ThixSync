using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Interactivity;
using MatDesktop;
using ThixSync.Core.Business;
using ThixSync.Core.Infrastructure;

namespace ThixSync.Pages;

/// <summary>What ThixSync is, version and channel ("Version 1.0.0 · release", SETUP-07), build, system, where the data lives and the licences.</summary>
public partial class AboutPage : UserControl
{
    public AboutPage()
    {
        InitializeComponent();
        VersionText.Text = MatVersion.Format(AppInfo.Version, AppInfo.Channel);
        BuildText.Text = AppInfo.BuildNumber > 0 ? $"#{AppInfo.BuildNumber}" : "–";
        ChannelText.Text = AppInfo.Channel switch { "release" => T("Release (stabil)", "Release (stable)"), "nightly" => T("Nightly (Vorschau)", "Nightly (preview)"), _ => T("Lokaler Build", "Local build") };
        SystemText.Text = $"{RuntimeInformation.OSDescription} ({UpdateService.PlatformKey}), .NET {Environment.Version}";
        DataText.Text = AppPaths.DataDirectory;
        AttachedToVisualTree += (_, _) => RefreshUpdate();
        UpdateCoordinator.Checked += (_, _) => Ui.Post(RefreshUpdate);
    }

    /// <summary>What the last update check found; the button leads to Einstellungen › Updates (install or check there).</summary>
    private void RefreshUpdate()
    {
        var result = UpdateService.LastResult;
        var available = result is { IsUpdateAvailable: true, Manifest: not null };
        UpdateTitle.Text = available ? F("Version {0} ist verfügbar", "Version {0} is available", result!.Manifest!.Version) : AppInfo.IsLocalBuild ? T("Lokaler Build", "Local build") : T("Updates", "Updates");
        UpdateText.Text = available
            ? T("Installieren dauert nur einen Moment, deine Aufträge und Verbindungen bleiben erhalten.", "Installing takes only a moment; your jobs and connections are kept.")
            : AppInfo.IsLocalBuild
                ? MatVersion.LocalNote(AppInfo.Channel)
                : result is null
                    ? T("Noch nicht geprüft.", "Not checked yet.")
                    : F("{0} Zuletzt geprüft: {1}.", "{0} Last checked: {1}.", result.Message, UpdateService.LastCheck is { } last ? Controls.Formats.When(last) : "–");
        UpdateLabel.Text = available ? T("Update installieren …", "Install update …") : T("Nach Updates suchen …", "Check for updates …");
        if (available)
        {
            UpdateButton.Themed("MatButton.Primary");
        }
        else
        {
            UpdateButton.ClearValue(ThemeProperty);
        }

        UpdateIcon.Use(MatIcon.ForegroundProperty, available ? "Mat.AccentText" : "Mat.TextMuted");
    }

    private void OnUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (Ui.WindowOf(this) is MainWindow window)
        {
            window.ShowSettings(SettingsPage.UpdatesTab);
        }
    }

    private void OnGitHubClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal($"https://github.com/{AppInfo.Repository}");

    private void OnBackClick(object? sender, RoutedEventArgs e)
    {
        if (Ui.WindowOf(this) is MainWindow window)
        {
            window.GoBack();
        }
    }
}
