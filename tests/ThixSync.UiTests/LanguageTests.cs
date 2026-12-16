using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MatDesktop;
using ThixSync.Core.Business;
using ThixSync.Core.Infrastructure;
using ThixSync.Core.Models;
using ThixSync.Core.Storage;
using ThixSync.Pages;

namespace ThixSync.UiTests;

/// <summary>
/// ThixSync in English (MatDesign docs/LANGUAGES.md, section 6): every section, tab and form of the main window, opened with the sample data (<see cref="SampleSync"/>), shows no
/// German text: no ä, ö, ü or ß and none of the German words of <see cref="GermanWord"/>. The texts read are what a person reads or hears: the text of a text block, the content and
/// header of a control, a watermark, a tooltip, the name for a screen reader, the title, description, label and hint of MatDesktop's rows and fields. The sample's own things (the
/// names and descriptions of connections and jobs, folders, file paths, hosts, accounts) are data and stay as they are: <see cref="IsData"/>.
/// </summary>
public sealed partial class LanguageTests : IDisposable
{
    /// <summary>Texts that are German on purpose: the name of a language in itself.</summary>
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal) { "Deutsch" };

    private readonly TestData _data;

    public LanguageTests()
    {
        // English before the test data, so what the fresh data folder makes is made in the language of the program
        App.ApplyLanguage("en");
        _data = new TestData();
    }

    public void Dispose()
    {
        App.ApplyLanguage("de");
        _data.Dispose();
    }

    [GeneratedRegex(@"[äöüÄÖÜß]|\b(?:und|oder|nicht|kein|keine|keinen|mit|ohne|für|bei|auf|von|vom|zum|zur|der|die|das|den|dem|des|ist|sind|wird|werden|alle|Auftrag|Aufträge|Synchronisation|Synchronisationen|Verbindung|Verbindungen|Geräte|Quelle|Ziel|Zeitplan|Zeitpläne|Protokoll|Protokolle|Lauf|Läufe|Konflikt|Konflikte|Fehler|Einstellungen|Speichern|Zurück|Abbrechen|Ordner|Datei|Dateien|Papierkorb|Postfach|Neu|Strg|Uhr|Anmelden|Trennen|Heute|Gestern|Sek|Min|Std|Tage)\b")]
    private static partial Regex GermanWord();

    [AvaloniaFact]
    public void Every_section_tab_and_form_speak_english()
    {
        Assert.False(MatLanguage.IsGerman);
        AppClock.Pin(Snapshot.Moment);
        SampleSync.Create();
        var data = DataTexts();
        var found = new SortedSet<string>(StringComparer.Ordinal);
        SettingsService.Remember(settings => settings with { WindowWidth = 1360, WindowHeight = 860 });
        var window = new MainWindow { Width = 1360, Height = 860 };
        window.ShowFromTray();

        void Look(string where)
        {
            Settle(window);
            foreach (var text in TextsOf(window))
            {
                if (!Allowed.Contains(text) && !IsData(text, data) && GermanWord().IsMatch(text))
                {
                    found.Add($"{where}: {text}");
                }
            }
        }

        foreach (var tab in new[] { JobsPage.JobsTab, JobsPage.ActivityTab, JobsPage.OverviewTab })
        {
            window.ShowJobs(tab);
            Look($"Jobs, {tab}");
        }

        // two jobs running: the cards, the title bar and the live panels of Aktivität
        foreach (var progress in SampleSync.RunningProgress())
        {
            RunMonitor.Show(progress);
        }

        window.ShowJobs(JobsPage.JobsTab);
        Look("Jobs, running");
        window.ShowActivity();
        Look("Activity, running");
        RunMonitor.Clear();

        foreach (var tab in new[] { JobForm.GeneralTab, JobForm.PairsTab, JobForm.FilterTab, JobForm.ScheduleTab, JobForm.OptionsTab })
        {
            window.ShowJobs();
            window.ShowJobForm(SampleSync.DocumentsJobId, tab);
            Look($"Job form, {tab}");
            window.ShowJobs();
            window.ShowJobForm(null, tab);
            Look($"New job, {tab}");
        }

        foreach (var job in JobService.List())
        {
            foreach (var tab in new[] { JobDetailsPage.PreviewTab, JobDetailsPage.HistoryTab, JobDetailsPage.RestoreTab, JobDetailsPage.SettingsTab })
            {
                window.ShowJobs();
                window.ShowJobDetails(job.Id, tab);
                Look($"Job details {job.Name}, {tab}");
            }
        }

        window.ShowJobs();
        window.ShowJobDetails(SampleSync.ProjectsJobId);
        window.JobDetailsPage.ShowPlan(SampleSync.Plan());
        Look("Job details, plan");
        window.ShowJobs();
        window.ShowJobDetails(SampleSync.PhotosJobId);
        window.JobDetailsPage.Restore.ShowItems(SampleSync.RestoreItems());
        window.JobDetailsPage.SelectTab(JobDetailsPage.RestoreTab);
        Look("Job details, restore");

        window.ShowJobs();
        window.ShowMailMigration();
        Look("Mail migration");
        window.MailMigrationPage.OldPicker.SelectedId = SampleSync.MailboxId;
        Look("Mail migration, a mailbox chosen");

        window.ShowConnections();
        Look("Connections");
        window.ShowConnectionForm(null);
        Look("Connection types");
        foreach (var kind in Enum.GetValues<ConnectionKind>())
        {
            window.ShowConnections();
            window.ShowConnectionForm(null, kind: kind);
            Look($"New connection, {kind}");
        }

        foreach (var connection in ConnectionService.List())
        {
            window.ShowConnections();
            window.ShowConnectionForm(connection.Id);
            Look($"Connection form, {connection.Name}");
        }

        window.ShowSchedules();
        Look("Schedules");
        window.ShowProtocol();
        Look("Logs");
        window.ShowRun(SampleSync.DocumentsRunId);
        Look("Run");

        foreach (var tab in new[] { SettingsPage.GeneralTab, SettingsPage.TransferTab, SettingsPage.RemoteTab, SettingsPage.CloudTab, SettingsPage.UpdatesTab, SettingsPage.AdvancedTab })
        {
            window.ShowSettings(tab);
            Look($"Settings, {tab}");
        }

        window.ShowAbout();
        Look("About");

        window.Close();
        Assert.True(found.Count == 0, "German texts in the English program:\n" + string.Join("\n", found));
    }

    [AvaloniaFact]
    public void The_setting_row_offers_the_system_deutsch_and_english_in_english()
    {
        var page = new SettingsPage();
        var row = page.FindControl<MatLanguageRow>("LanguageRow")!;
        Assert.Equal(["Deutsch", "English"], row.Choice.Items.OfType<MatLanguageChoice>().Skip(1).Select(choice => choice.Label));
        Assert.StartsWith("Like the system", row.Choice.Items.OfType<MatLanguageChoice>().First().Label, StringComparison.Ordinal);
    }

    /// <summary>The sample's own things (names, descriptions, folders, paths, hosts, accounts): data, not texts of the program.</summary>
    private static HashSet<string> DataTexts()
    {
        var words = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? part)
        {
            if (string.IsNullOrWhiteSpace(part))
            {
                return;
            }

            words.Add(part);
            foreach (var piece in part.Split('/', '\\', ' ', '.', '-', '_', '(', ')', '&'))
            {
                if (piece.Length > 2)
                {
                    words.Add(piece);
                }
            }
        }

        // the names ThixSync gives files on the disk stay German: a conflict copy "Name (Konflikt ANNA-PC …)", a restored file "Name (wiederhergestellt …)"
        words.Add("Konflikt");
        words.Add("wiederhergestellt");

        foreach (var connection in ConnectionService.List())
        {
            Add(connection.Name);
            Add(connection.DeviceName);
            foreach (var value in connection.Settings.Values)
            {
                Add(value);
            }
        }

        foreach (var job in JobService.List())
        {
            Add(job.Name);
            Add(job.Description);
            foreach (var pair in job.Pairs)
            {
                Add(pair.SourcePath);
                Add(pair.TargetPath);
            }
        }

        foreach (var item in SampleSync.Plan().Items)
        {
            Add(item.Path);
            Add(item.FromPath);
        }

        foreach (var item in SampleSync.RestoreItems())
        {
            Add(item.Path);
        }

        foreach (var progress in SampleSync.RunningProgress())
        {
            foreach (var transfer in progress.Active)
            {
                Add(transfer.Path);
            }
        }

        foreach (var entry in ProtocolService.Entries(SampleSync.DocumentsRunId, null, onlyProblems: false, pageIndex: 0, pageSize: 1000).Items)
        {
            Add(entry.Path);
        }

        return words;
    }

    private static bool IsData(string text, HashSet<string> data) =>
        data.Contains(text) || GermanWord().Matches(text).All(match => data.Any(word => word.Contains(match.Value, StringComparison.Ordinal) && text.Contains(word, StringComparison.Ordinal)));

    private static void Settle(Window window)
    {
        for (var round = 0; round < 8; round++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(15);
        }

        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    /// <summary>What a person reads or hears in a window, as it is drawn now.</summary>
    private static IEnumerable<string> TextsOf(Window window)
    {
        var controls = window.GetVisualDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible)
            .Concat(window.GetLogicalDescendants().OfType<Control>().Where(control => control.IsEffectivelyVisible))
            .Distinct();
        foreach (var control in controls)
        {
            foreach (var text in TextsOf(control))
            {
                if (!string.IsNullOrWhiteSpace(text))
                {
                    yield return text.Trim();
                }
            }
        }
    }

    private static IEnumerable<string?> TextsOf(Control control)
    {
        yield return AutomationProperties.GetName(control);
        yield return ToolTip.GetTip(control) as string;
        switch (control)
        {
            case TextBlock block:
                yield return block.Text;
                break;
            case TextBox box:
                yield return box.Watermark;
                break;
            case MatSettingRow row:
                yield return row.Title;
                yield return row.Description;
                break;
            case MatFormField field:
                yield return field.Label;
                yield return field.Hint;
                break;
            case Avalonia.Controls.Primitives.HeaderedContentControl headered:
                yield return headered.Header as string;
                yield return headered.Content as string;
                break;
            case ContentControl content:
                yield return content.Content as string;
                break;
        }
    }
}
