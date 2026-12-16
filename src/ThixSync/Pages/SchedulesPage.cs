using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixSync.Controls;
using ThixSync.Core.Business;
using ThixSync.Core.Models;

namespace ThixSync.Pages;

/// <summary>
/// "Zeitpläne": every job with its schedule, its next and last run, whether it runs on changes and whether it is paused (toolbar: search,
/// geplant / manuell / pausiert, sort by next run or name). Below the table: Bearbeiten (the job form on its tab "Zeitplan"),
/// Pausieren/Fortsetzen and – with a gap – "Alle pausieren"/"Alle fortsetzen" for every automatic run of this computer.
/// </summary>
public sealed class SchedulesPage : UserControl
{
    private readonly ListToolbar _toolbar = new(T("Zeitpläne suchen", "Search schedules"));
    private readonly ComboBox _filter;
    private readonly ComboBox _sort;
    private readonly DataTable<SyncJob> _table = new(T("Zeitpläne", "Schedules"));
    private readonly InfoBar _message = new();
    private readonly InfoBar _pausedAll = new();
    private readonly Button _edit = Ui.Button("edit", T("Bearbeiten", "Edit"), "MatButton.Primary");
    private readonly Button _pause = Ui.Button("pause", T("Pausieren", "Pause"));
    private readonly Button _all = Ui.Button("pause", T("Alle pausieren", "Pause all"), "MatButton.Warning");
    private readonly TextBlock _count = new() { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
    private IReadOnlyDictionary<Guid, SyncRun> _latest = new Dictionary<Guid, SyncRun>();

    public SchedulesPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _filter = _toolbar.AddChoice(T("Filter", "Filter"), [T("Alle Aufträge", "All jobs"), T("Geplant", "Scheduled"), T("Manuell", "Manual"), T("Pausiert", "Paused")], 170);
        _sort = _toolbar.AddChoice(T("Sortierung", "Sort order"), [T("Nächster Lauf zuerst", "Next run first"), T("Sortiert nach Name", "Sorted by name")], 200);
        _toolbar.Changed += (_, _) => Refresh();
        _count.Themed("MatText.Muted");
        _table.EmptyText = T("Kein Auftrag passt zu Suche und Filter.", "No job matches the search and filter.");
        _table.AddColumn(T("Auftrag", "Job"), "1.6*", job => NameCell(job))
            .AddColumn(T("Zeitplan", "Schedule"), "1.4*", job => DataTable<SyncJob>.TextCell(JobService.DescribeSchedule(job.Schedule)))
            .AddColumn(T("Nächster Lauf", "Next run"), "1.1*", job => DataTable<SyncJob>.TextCell(job.IsPaused ? T("pausiert", "paused") : Formats.When(SchedulerService.NextRunOf(job)), job.IsPaused ? "Mat.TextMuted" : null, isStrong: !job.IsPaused))
            .AddColumn(T("Letzter Lauf", "Last run"), "1.1*", job => DataTable<SyncJob>.TextCell(_latest.TryGetValue(job.Id, out var run) ? Formats.When(run.StartedAt) : T("noch nie", "never"), "Mat.TextMuted"))
            .AddColumn(T("Bei Änderungen", "On changes"), "120", job => OnChangeCell(job))
            .AddColumn(T("Status", "Status"), "140", job => job.IsPaused ? new StatePill(T("Pausiert", "Paused"), "pause", Tone.Muted) { Padding = new Thickness(9, 3, 11, 3) } : new StatePill(T("Aktiv", "Active"), "check", Tone.Success) { Padding = new Thickness(9, 3, 11, 3) });
        _table.SelectionChanged += (_, _) => ApplyButtons();
        _table.ItemActivated += (_, job) => Ui.MainOf(this)?.ShowJobForm(job.Id, JobForm.ScheduleTab);

        _edit.Click += (_, _) =>
        {
            if (_table.SelectedItem is { } job)
            {
                Ui.MainOf(this)?.ShowJobForm(job.Id, JobForm.ScheduleTab);
            }
        };
        _pause.Click += (_, _) =>
        {
            if (_table.SelectedItem is { } job)
            {
                JobCommands.TogglePause(job.Id, _message.Show);
            }
        };
        ActionBar.SetSeparated(_all, true);
        _all.Click += (_, _) =>
        {
            if (SchedulerService.IsPausedAll)
            {
                SchedulerService.ResumeAll();
                _message.Show(T("Alle Aufträge laufen wieder nach ihrem Zeitplan.", "All jobs run on their schedule again."), InfoSeverity.Success);
            }
            else
            {
                SchedulerService.PauseAll();
                _message.Show(T("Alle automatischen Läufe sind pausiert, bis du sie fortsetzt. Von Hand starten geht weiter.", "All automatic runs are paused until you resume them. You can still start by hand."), InfoSeverity.Info);
            }

            Refresh();
        };

        var intro = new TextBlock
        {
            Text = T("Wann deine Synchronisationen von selbst laufen. Sie laufen nur auf dem Computer, der bei ihnen eingetragen ist – nach Zeitplan, bei Änderungen oder beim Start.", "When your syncs run by themselves. They run only on the computer set in them – on a schedule, on changes or at start-up."),
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 900,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 4, 0, 18),
        }.Themed("MatText.Muted");
        var bottom = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(0, 14, 0, 0) };
        bottom.Children.Add(new ActionBar { Children = { _edit, _pause, _all } });
        bottom.Children.Add(Ui.Cell(_count, 0, 1));
        var page = new DockPanel { Margin = new Thickness(36, 28, 36, 24) };
        page.Children.Add(Ui.Docked(new TextBlock { Text = T("Zeitpläne", "Schedules") }.Themed("MatText.PageTitle"), Dock.Top));
        page.Children.Add(Ui.Docked(intro, Dock.Top));
        page.Children.Add(Ui.Docked(_toolbar, Dock.Top));
        page.Children.Add(Ui.Docked(new StackPanel { Children = { _pausedAll, _message } }, Dock.Top));
        page.Children.Add(Ui.Docked(bottom, Dock.Bottom));
        page.Children.Add(_table);
        Content = page;

        Ui.WhileShown(this, () => JobService.Changed += OnChanged, () => JobService.Changed -= OnChanged, Refresh);
    }

    public DataTable<SyncJob> Table => _table;

    public ComboBox FilterChoice => _filter;

    public Button PauseButton => _pause;

    public Button AllButton => _all;

    public void Refresh()
    {
        var sort = _sort.SelectedIndex == 1 ? JobSort.Name : JobSort.NextRun;
        IEnumerable<SyncJob> jobs = _filter.SelectedIndex switch
        {
            1 => JobService.Query(_toolbar.SearchText, JobFilterKind.Scheduled, sort).Where(job => !job.IsPaused),
            2 => JobService.Query(_toolbar.SearchText, JobFilterKind.All, sort).Where(job => job.Schedule.Kind == ScheduleKind.Manual && !job.Schedule.RunOnChange),
            3 => JobService.Query(_toolbar.SearchText, JobFilterKind.Paused, sort),
            _ => JobService.Query(_toolbar.SearchText, JobFilterKind.All, sort),
        };
        _latest = ProtocolService.LatestRuns();
        var list = jobs.ToList();
        _table.SetItems(list, job => job.Id);
        var all = JobService.List().Count;
        _count.Text = list.Count == all ? (all == 1 ? T("1 Auftrag", "1 job") : F("{0} Aufträge", "{0} jobs", all)) : F("{0} von {1} Aufträgen", "{0} of {1} jobs", list.Count, all);
        if (SchedulerService.IsPausedAll)
        {
            _pausedAll.Show(T("Alle automatischen Läufe sind pausiert. Von Hand starten geht weiter.", "All automatic runs are paused. You can still start by hand."), InfoSeverity.Warning);
        }
        else
        {
            _pausedAll.Hide();
        }

        ApplyButtons();
    }

    private void ApplyButtons()
    {
        var job = _table.SelectedItem;
        var locked = AccessPolicy.IsConfigurationLocked;
        _edit.IsEnabled = job is not null && !locked;
        _pause.IsEnabled = job is not null && !locked;
        _pause.Content = new IconLabel { Icon = job?.IsPaused == true ? "play" : "pause", Text = job?.IsPaused == true ? T("Fortsetzen", "Resume") : T("Pausieren", "Pause") };
        var pausedAll = SchedulerService.IsPausedAll;
        _all.Content = new IconLabel { Icon = pausedAll ? "play" : "pause", Text = pausedAll ? T("Alle fortsetzen", "Resume all") : T("Alle pausieren", "Pause all") };
    }

    private void OnChanged(object? sender, EventArgs e) => Ui.Post(Refresh);

    private static Control NameCell(SyncJob job)
    {
        var mark = Ui.IconTile(job.Mode switch { SyncMode.Backup => "archive", SyncMode.Mirror => "arrow-right", _ => "refresh" }, 30, 15);
        mark.Margin = new Thickness(0, 0, 12, 0);
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = job.Name, FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = job.RunsOnDevice.Length > 0 ? F("auf {0}", "on {0}", job.RunsOnDevice) : "", FontSize = MatTokens.Type.FsXs }.Use(TextBlock.ForegroundProperty, "Mat.TextMuted"),
            },
        };
        return new DockPanel { Children = { Ui.Docked(mark, Dock.Left), text } };
    }

    private static Control OnChangeCell(SyncJob job)
    {
        if (!job.Schedule.RunOnChange)
        {
            return DataTable<SyncJob>.TextCell("–", "Mat.TextMuted");
        }

        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children =
            {
                new MatIcon { Icon = "check", Size = 16 }.Use(MatIcon.ForegroundProperty, "Mat.SuccessText"),
                new TextBlock { Text = T("Ja", "Yes"), VerticalAlignment = VerticalAlignment.Center },
            },
        };
    }
}
