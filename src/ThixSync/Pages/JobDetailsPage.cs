using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using MatDesktop;
using ThixSync.Controls;
using ThixSync.Core.Business;
using ThixSync.Core.Models;
using ThixSync.Core.Storage;

namespace ThixSync.Pages;

/// <summary>
/// The details of a job (its card's "Details" and "Verlauf") in tabs: Vorschau (Analysieren compares both sides without copying; the plan
/// as a table with toolbar – search, kind of action, sort – and pages, the totals, conflicts resolved per row; then "Synchronisieren"
/// carries the plan out, "Löschungen bestätigen" when a run stopped at the safety limit), Verlauf (the runs of the job, a double click
/// opens one), Wiederherstellen (for a backup or a job with versions: <see cref="RestoreView"/>) and Einstellungen (everything the job is set
/// to, in short).
/// </summary>
public sealed class JobDetailsPage : UserControl
{
    public const string PreviewTab = "preview";
    public const string HistoryTab = "history";
    public const string SettingsTab = "settings";
    public const string RestoreTab = "restore";

    private const int PlanPageSize = 100;
    private const int HistoryPageSize = 50;

    private static IReadOnlyList<string> Groups => [T("Alle Aktionen", "All actions"), T("Ins Ziel kopieren →", "Copy to target →"), T("In die Quelle kopieren ←", "Copy to source ←"), T("Löschen", "Delete"), T("Verschieben", "Move"), T("Konflikte", "Conflicts"), T("Ordner anlegen", "Create folders")];
    private static readonly RunFilterKind[] RunFilters = [RunFilterKind.All, RunFilterKind.Success, RunFilterKind.Problems, RunFilterKind.Failed, RunFilterKind.Analyses];
    private static readonly RunSort[] RunSorts = [RunSort.Newest, RunSort.Oldest, RunSort.Duration, RunSort.Bytes];

    private readonly ContentControl _mark = new() { Margin = new Thickness(0, 4, 14, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _title = new();
    private readonly TextBlock _subtitle = new();
    private readonly InfoBar _message = new();
    private readonly TabControl _tabs = new();
    private readonly TabItem _previewTab = new() { Header = T("Vorschau", "Preview") };
    private readonly TabItem _historyTab = new() { Header = T("Verlauf", "History") };
    private readonly TabItem _settingsTab = new() { Header = T("Einstellungen", "Settings") };
    private readonly TabItem _restoreTab = new() { Header = T("Wiederherstellen", "Restore") };
    private readonly RestoreView _restore = new();

    // ---- Vorschau
    private readonly ListToolbar _planToolbar = new(T("Pfad suchen", "Search path"));
    private readonly ComboBox _planGroup;
    private readonly ComboBox _planSort;
    private readonly DataTable<PlanItem> _planTable = new(T("Vorschau", "Preview"));
    private readonly Pager _planPager = new();
    private readonly UniformGrid _planTiles = new() { Rows = 1, Margin = new Thickness(0, 0, -12, 14) };
    private readonly TextBlock _planTotals = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) };
    private readonly ProgressBar _analysing = new() { IsIndeterminate = true, IsVisible = false, Margin = new Thickness(0, 0, 0, 12) };
    private readonly Control _planView;
    private readonly EmptyState _noPlan;
    private readonly Panel _previewHost = new();

    // ---- Verlauf
    private readonly ListToolbar _historyToolbar = new(T("Läufe suchen", "Search runs"));
    private readonly ComboBox _historyFilter;
    private readonly ComboBox _historySort;
    private readonly DataTable<SyncRun> _historyTable = new(T("Verlauf", "History"));
    private readonly Pager _historyPager = new();

    // ---- Einstellungen
    private readonly MatFacts _facts = new() { LabelWidth = 200 };

    // ---- Buttons
    private readonly Button _run = Ui.Button("refresh", T("Synchronisieren", "Sync"), "MatButton.Primary");
    private readonly Button _analyse = Ui.Button("search", T("Analysieren", "Analyze"));
    private readonly Button _confirm = Ui.Button("check", T("Löschungen bestätigen", "Confirm deletions"), "MatButton.Warning");
    private readonly Button _openRun = Ui.Button("file-text", T("Lauf öffnen", "Open run"));
    private readonly Button _edit = Ui.Button("edit", T("Bearbeiten", "Edit"));
    private readonly Button _back = Ui.Button("back", T("Zurück", "Back"));

    private Guid _jobId;
    private SyncPlan? _plan;
    private int _planPage;
    private int _historyPage;
    private bool _isBusy;

    public JobDetailsPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _title.Themed("MatText.PageTitle");
        _subtitle.Themed("MatText.Muted");
        _planTotals.Themed("MatText.Muted");
        _analysing.Themed("MatProgress");

        _planGroup = _planToolbar.AddChoice(T("Aktion", "Action"), Groups, 210);
        _planSort = _planToolbar.AddChoice(T("Sortierung", "Sort"), [T("Konflikte zuerst", "Conflicts first"), T("Sortiert nach Pfad", "Sorted by path"), T("Größte zuerst", "Largest first")], 190);
        _planToolbar.Changed += (_, _) =>
        {
            _planPage = 0;
            ShowPlanPage();
        };
        _planPager.PageChanged += (_, page) =>
        {
            _planPage = page;
            ShowPlanPage();
        };
        _planTable.EmptyText = T("Keine Aktion passt zu Suche und Filter.", "No action matches the search and filter.");
        _planTable.AddColumn(T("Aktion", "Action"), "210", item => ActionCell(item.Action))
            .AddColumn(T("Pfad", "Path"), "3*", PathCell)
            .AddColumn(T("Größe", "Size"), "100", item => DataTable<PlanItem>.TextCell(item.IsFolder || item.Bytes == 0 ? "–" : Formats.Bytes(item.Bytes), "Mat.TextMuted"), alignRight: true)
            .AddColumn(T("Grund", "Reason"), "2*", item => DataTable<PlanItem>.TextCell(item.Reason, "Mat.TextMuted"))
            .AddColumn(T("Entscheidung", "Decision"), "200", ResolutionCell);

        var analyseNow = Ui.Button("search", T("Jetzt analysieren", "Analyze now"), "MatButton.Primary");
        analyseNow.Click += (_, _) => _ = AnalyseAsync();
        _noPlan = new EmptyState("search", T("Noch keine Vorschau", "No preview yet"),
            T("„Analysieren“ vergleicht Quelle und Ziel, ohne etwas zu kopieren: du siehst vorher, was kopiert, gelöscht und verschoben würde – und entscheidest Konflikte selbst.",
                "“Analyze” compares the source and target without copying anything: you see beforehand what would be copied, deleted and moved – and decide conflicts yourself."),
            analyseNow);
        var planTop = new StackPanel { Children = { _planTiles, _planTotals, _planToolbar } };
        var planView = new DockPanel();
        planView.Children.Add(Ui.Docked(planTop, Dock.Top));
        planView.Children.Add(Ui.Docked(new Border { Child = _planPager, Margin = new Thickness(0, 10, 0, 0) }, Dock.Bottom));
        planView.Children.Add(_planTable);
        _planView = planView;
        _previewHost.Children.Add(_planView);
        _previewHost.Children.Add(_noPlan);
        _previewTab.Content = new DockPanel { Children = { Ui.Docked(_analysing, Dock.Top), _previewHost } };

        _historyFilter = _historyToolbar.AddChoice(T("Filter", "Filter"), [T("Alle Läufe", "All runs"), T("Erfolgreich", "Successful"), T("Mit Problemen", "With problems"), T("Fehlgeschlagen", "Failed"), T("Analysen", "Analyses")], 190);
        _historySort = _historyToolbar.AddChoice(T("Sortierung", "Sort"), [T("Neueste zuerst", "Newest first"), T("Älteste zuerst", "Oldest first"), T("Längste zuerst", "Longest first"), T("Meiste Daten", "Most data")], 180);
        _historyToolbar.Changed += (_, _) =>
        {
            _historyPage = 0;
            ShowHistory();
        };
        _historyPager.PageChanged += (_, page) =>
        {
            _historyPage = page;
            ShowHistory();
        };
        _historyTable.EmptyText = T("Noch keine Läufe.", "No runs yet.");
        ProtocolPage.AddRunColumns(_historyTable, withJob: false);
        _historyTable.ItemActivated += (_, run) => Ui.MainOf(this)?.ShowRun(run.Id);
        _historyTable.SelectionChanged += (_, _) => _openRun.IsEnabled = _historyTable.SelectedItem is not null;
        var history = new DockPanel();
        history.Children.Add(Ui.Docked(_historyToolbar, Dock.Top));
        history.Children.Add(Ui.Docked(new Border { Child = _historyPager, Margin = new Thickness(0, 10, 0, 0) }, Dock.Bottom));
        history.Children.Add(_historyTable);
        _historyTab.Content = history;

        _settingsTab.Content = new ScrollViewer
        {
            Content = new Border { Child = _facts, Padding = new Thickness(22, 8), MaxWidth = 900, HorizontalAlignment = HorizontalAlignment.Left }.Themed("MatCard"),
        };

        _restoreTab.Content = _restore;
        _restore.ShowMessage = _message.Show;
        _restore.Restored = ShowHistory;

        _tabs.Items.Add(_previewTab);
        _tabs.Items.Add(_historyTab);
        _tabs.Items.Add(_restoreTab);
        _tabs.Items.Add(_settingsTab);
        _tabs.SelectionChanged += (_, e) =>
        {
            if (e.Source == _tabs)
            {
                ApplyButtons();
                if (_tabs.SelectedItem == _restoreTab)
                {
                    _ = _restore.EnsureLoadedAsync();
                }
            }
        };

        _run.Click += (_, _) => _ = RunAsync(new RunRequest { Trigger = RunTrigger.Manual, UseLastPlan = _plan is not null });
        _analyse.Click += (_, _) => _ = AnalyseAsync();
        _confirm.Click += (_, _) => _ = RunAsync(new RunRequest { Trigger = RunTrigger.Manual, ConfirmDeletes = true, UseLastPlan = _plan is not null });
        _openRun.Click += (_, _) =>
        {
            if (_historyTable.SelectedItem is { } run)
            {
                Ui.MainOf(this)?.ShowRun(run.Id);
            }
        };
        _edit.Click += (_, _) => Ui.MainOf(this)?.ShowJobForm(_jobId);
        _back.Click += (_, _) => Ui.MainOf(this)?.GoBack();

        var head = new DockPanel { Children = { Ui.Docked(_mark, Dock.Left), new StackPanel { Spacing = 4, Children = { _title, _subtitle } } } };
        var actions = new ActionBar { Margin = new Thickness(0, 16, 0, 0), Children = { _run, _analyse, _confirm, _restore.RestoreButton, _restore.PreviewButton, _openRun, _edit, _back } };
        var page = new DockPanel { Margin = new Thickness(36, 28, 36, 24) };
        page.Children.Add(Ui.Docked(head, Dock.Top));
        page.Children.Add(Ui.Docked(actions, Dock.Bottom));
        _message.Margin = new Thickness(0, 14, 0, 0);
        page.Children.Add(Ui.Docked(_message, Dock.Top));
        _tabs.Margin = new Thickness(0, 14, 0, 0);
        page.Children.Add(_tabs);
        Content = page;
    }

    public Guid JobId => _jobId;

    public DataTable<PlanItem> PlanTable => _planTable;

    public DataTable<SyncRun> HistoryTable => _historyTable;

    public ListToolbar PlanToolbar => _planToolbar;

    public ComboBox PlanGroup => _planGroup;

    public Pager PlanPager => _planPager;

    public Pager HistoryPager => _historyPager;

    public InfoBar Message => _message;

    public SyncPlan? Plan => _plan;

    /// <summary>The tab Wiederherstellen (tests, snapshots).</summary>
    public RestoreView Restore => _restore;

    public TabItem RestoreTabItem => _restoreTab;

    /// <summary>Opens a tab (<see cref="PreviewTab"/>, <see cref="HistoryTab"/>, <see cref="RestoreTab"/>, <see cref="SettingsTab"/>).</summary>
    public void SelectTab(string tab) => _tabs.SelectedItem = tab switch
    {
        HistoryTab => _historyTab,
        SettingsTab => _settingsTab,
        RestoreTab => _restoreTab,
        _ => _previewTab,
    };

    /// <summary>Shows a job on a tab; <paramref name="analyse"/> starts an analysis at once.</summary>
    public void Load(Guid jobId, string? tab = null, bool analyse = false)
    {
        _jobId = jobId;
        _message.Hide();
        _planPage = _historyPage = 0;
        _planToolbar.SearchBox.Text = "";
        _historyToolbar.SearchBox.Text = "";
        _planGroup.SelectedIndex = 0;
        if (JobService.Find(jobId) is not { } job)
        {
            _message.Show(T("Diesen Auftrag gibt es nicht mehr.", "This job no longer exists."), InfoSeverity.Error);
            return;
        }

        var status = JobStatus.Of(job, ProtocolService.LatestRuns());
        _mark.Content = JobCard.StateMark(status, 34);
        _title.Text = job.Name;
        var source = ConnectionService.Find(job.SourceConnectionId);
        var target = ConnectionService.Find(job.TargetConnectionId);
        _subtitle.Text = $"{JobService.DescribeMode(job.Mode)} · {source?.Name ?? "?"} {(job.Mode == SyncMode.TwoWay ? "⇄" : "→")} {target?.Name ?? "?"} · {status.Text}";
        if (status.State == JobState.NeedsConfirmation)
        {
            _message.Show(F("Der letzte Lauf hat angehalten: {0} Prüfe die Vorschau und bestätige die Löschungen, wenn sie richtig sind.", "The last run stopped: {0} Check the preview and confirm the deletions if they are right.", status.LastRun?.Summary), InfoSeverity.Warning);
        }

        ShowPlan(JobStatus.LastPlan(jobId));
        ShowHistory();
        ShowSettings(job, source, target);
        _restore.Load(jobId);
        _restoreTab.IsVisible = RestoreService.CanRestore(job);
        _tabs.SelectedItem = tab switch
        {
            HistoryTab => _historyTab,
            SettingsTab => _settingsTab,
            RestoreTab when _restoreTab.IsVisible => _restoreTab,
            _ => _previewTab,
        };
        ApplyButtons();
        if (_tabs.SelectedItem == _restoreTab)
        {
            _ = _restore.EnsureLoadedAsync();
        }
        if (analyse)
        {
            _ = AnalyseAsync();
        }
    }

    /// <summary>Shows a plan (the kept one of the engine; the snapshots and tests give their own).</summary>
    public void ShowPlan(SyncPlan? plan)
    {
        _plan = plan;
        _planPage = 0;
        _noPlan.IsVisible = plan is null;
        _planView.IsVisible = plan is not null;
        if (plan is null)
        {
            ApplyButtons();
            return;
        }

        _planTiles.Children.Clear();
        var copyTarget = plan.Items.Where(item => item.Action == PlanAction.CopyToTarget).ToList();
        var copySource = plan.Items.Where(item => item.Action == PlanAction.CopyToSource).ToList();
        AddTile("arrow-right", T("Ins Ziel", "To target"), Formats.Count(copyTarget.Count), Formats.Bytes(copyTarget.Sum(item => item.Bytes)), Tone.Accent);
        AddTile("back", T("In die Quelle", "To source"), Formats.Count(copySource.Count), Formats.Bytes(copySource.Sum(item => item.Bytes)), Tone.Accent);
        AddTile("trash", T("Löschen", "Delete"), Formats.Count(plan.Count(PlanAction.DeleteOnTarget) + plan.Count(PlanAction.DeleteOnSource)), T("in die Versionen", "into the versions"), Tone.Danger);
        AddTile("route", T("Verschieben", "Move"), Formats.Count(plan.Count(PlanAction.MoveOnTarget) + plan.Count(PlanAction.MoveOnSource)), T("statt neu kopieren", "instead of copying again"), Tone.Info);
        var conflicts = plan.Count(PlanAction.Conflict);
        AddTile("alert", T("Konflikte", "Conflicts"), Formats.Count(conflicts), plan.OpenConflicts == 0 ? T("alle entschieden", "all decided") : F("{0} offen", "{0} open", plan.OpenConflicts), plan.OpenConflicts > 0 ? Tone.Warning : Tone.Success);

        var work = plan.Items.Count(item => item.Action != PlanAction.InStep);
        _planTotals.Text = plan.IsInStep
            ? F("Beide Seiten sind gleich – nichts zu tun. Analysiert {0}.", "Both sides are the same – nothing to do. Analyzed {0}.", Formats.When(plan.CreatedAt))
            : F("{0} zu bearbeiten, {1} zu übertragen · Quelle {2} ({3}), Ziel {4} ({5})", "{0} to process, {1} to transfer · source {2} ({3}), target {4} ({5})",
                  Formats.Files(work), Formats.Bytes(plan.BytesToCopy), Formats.Files(plan.SourceFiles), Formats.Bytes(plan.SourceBytes), Formats.Files(plan.TargetFiles), Formats.Bytes(plan.TargetBytes))
              + (plan.Skipped > 0 ? F(" · {0} ausgelassen", " · {0} skipped", Formats.Count(plan.Skipped)) : "") + F(" · analysiert {0}", " · analyzed {0}", Formats.When(plan.CreatedAt));
        ShowPlanPage();
        ApplyButtons();
    }

    private void AddTile(string icon, string label, string value, string detail, Tone tone)
    {
        var tile = new StatTile(icon, label, tone, isCompact: true) { Margin = new Thickness(0, 0, 12, 0) };
        tile.Show(value, detail);
        _planTiles.Children.Add(tile);
    }

    private void ShowPlanPage()
    {
        if (_plan is null)
        {
            return;
        }

        IEnumerable<PlanItem> items = _plan.Items.Where(item => item.Action != PlanAction.InStep);
        var search = _planToolbar.SearchText;
        if (search.Length > 0)
        {
            items = items.Where(item => item.Path.Contains(search, StringComparison.CurrentCultureIgnoreCase) || (item.FromPath?.Contains(search, StringComparison.CurrentCultureIgnoreCase) ?? false));
        }

        items = _planGroup.SelectedIndex switch
        {
            1 => items.Where(item => item.Action == PlanAction.CopyToTarget),
            2 => items.Where(item => item.Action == PlanAction.CopyToSource),
            3 => items.Where(item => item.Action is PlanAction.DeleteOnTarget or PlanAction.DeleteOnSource),
            4 => items.Where(item => item.Action is PlanAction.MoveOnTarget or PlanAction.MoveOnSource),
            5 => items.Where(item => item.Action == PlanAction.Conflict),
            6 => items.Where(item => item.Action is PlanAction.CreateFolderOnTarget or PlanAction.CreateFolderOnSource),
            _ => items,
        };
        items = _planSort.SelectedIndex switch
        {
            1 => items.OrderBy(item => item.Path, StringComparer.CurrentCultureIgnoreCase),
            2 => items.OrderByDescending(item => item.Bytes),
            _ => items.OrderBy(item => item.Action == PlanAction.Conflict ? -1 : (int)item.Action).ThenBy(item => item.Path, StringComparer.CurrentCultureIgnoreCase),
        };

        var all = items.ToList();
        var pageCount = Math.Max(1, (all.Count + PlanPageSize - 1) / PlanPageSize);
        _planPage = Math.Clamp(_planPage, 0, pageCount - 1);
        _planTable.SetItems([.. all.Skip(_planPage * PlanPageSize).Take(PlanPageSize)], item => (item.PairIndex, item.Path), selectFirst: false);
        _planPager.Show(_planPage, pageCount, all.Count, PlanPageSize);
    }

    private void ShowHistory()
    {
        var page = ProtocolService.Query(_historyToolbar.SearchText, RunFilters[Math.Max(0, _historyFilter.SelectedIndex)], RunSorts[Math.Max(0, _historySort.SelectedIndex)], _jobId, _historyPage, HistoryPageSize);
        _historyPage = page.PageIndex;
        _historyTable.SetItems(page.Items, run => run.Id);
        _historyPager.Show(page.PageIndex, page.PageCount, page.TotalCount, page.PageSize);
        ApplyButtons();
    }

    private void ShowSettings(SyncJob job, Connection? source, Connection? target)
    {
        string Side(Connection? connection) => connection is null ? T("Verbindung fehlt", "Connection missing") : $"{connection.Name} ({ConnectionCatalog.Get(connection.Kind).Name}, {ConnectionService.Address(connection)})";
        var options = job.Options;
        var filter = job.Filter;
        var next = SchedulerService.NextRunOf(job);
        var policy = options.Conflicts switch
        {
            ConflictPolicy.Ask => T("Mich fragen", "Ask me"),
            ConflictPolicy.NewerWins => T("Neuere Datei gewinnt", "Newer file wins"),
            ConflictPolicy.SourceWins => T("Quelle gewinnt", "Source wins"),
            ConflictPolicy.TargetWins => T("Ziel gewinnt", "Target wins"),
            _ => T("Beide behalten (umbenennen)", "Keep both (rename)"),
        };
        var filterText = new List<string>();
        if (filter.Include.Count > 0)
        {
            filterText.Add(F("nur {0}", "only {0}", string.Join(", ", filter.Include)));
        }

        filterText.Add(filter.Exclude.Count == 0 ? T("nichts ausgeschlossen", "nothing excluded") : F("ohne {0}{1}", "without {0}{1}", string.Join(", ", filter.Exclude.Take(6)), filter.Exclude.Count > 6 ? $" (+{filter.Exclude.Count - 6})" : ""));
        if (filter.MaxFileSizeBytes > 0)
        {
            filterText.Add(F("höchstens {0}", "at most {0}", Formats.Bytes(filter.MaxFileSizeBytes)));
        }

        if (filter.MaxAgeDays > 0)
        {
            filterText.Add(F("höchstens {0} Tage alt", "at most {0} days old", filter.MaxAgeDays));
        }

        _facts.Facts =
        [
            new MatFact(T("Art", "Kind"), JobService.DescribeMode(job.Mode)),
            new MatFact(T("Quelle", "Source"), Side(source)),
            new MatFact(T("Ziel", "Target"), Side(target)),
            new MatFact(T("Ordnerpaare", "Folder pairs"), string.Join(Environment.NewLine, job.Pairs.Select(pair => $"{Show(pair.SourcePath)}  {(job.Mode == SyncMode.TwoWay ? "⇄" : "→")}  {Show(pair.TargetPath)}"))),
            new MatFact(T("Filter", "Filter"), string.Join(" · ", filterText)),
            new MatFact(T("Zeitplan", "Schedule"), JobService.DescribeSchedule(job.Schedule) + (job.IsPaused ? T(" (pausiert)", " (paused)") : "")),
            new MatFact(T("Nächster Lauf", "Next run"), Formats.When(next)),
            new MatFact(T("Läuft automatisch auf", "Runs automatically on"), job.RunsOnDevice),
            new MatFact(T("Konflikte", "Conflicts"), policy),
            new MatFact(T("Löschungen", "Deletions"), job.Mode == SyncMode.Backup ? T("Ein Backup löscht nie im Ziel", "A backup never deletes in the target")
                : options.PropagateDeletes ? F("werden übertragen, Sicherheitsgrenze {0} %", "are transferred, safety limit {0}%", options.SafetyDeletePercent) : T("werden nicht übertragen", "are not transferred")),
            new MatFact(T("Versionen", "Versions"), options.KeepVersions
                ? F("behalten, {0}, {1}", "kept, {0}, {1}",
                    options.KeepVersionsDays == 0 ? T("für immer", "forever") : F("{0} Tage", "{0} days", options.KeepVersionsDays),
                    options.KeepVersionsCount == 0 ? T("ohne Grenze", "no limit") : F("höchstens {0} je Datei", "at most {0} per file", options.KeepVersionsCount))
                : T("keine", "none")),
            new MatFact(T("Übertragung", "Transfers"), F("{0} gleichzeitig{1}{2}{3}", "{0} at a time{1}{2}{3}",
                options.Parallelism == 0 ? T("automatisch viele", "an automatic number") : $"{options.Parallelism}",
                options.DetectMoves ? T(" · Verschiebungen erkennen", " · detect moves") : "",
                options.VerifyAfterCopy ? T(" · danach prüfen", " · verify afterwards") : "",
                options.CompareContent ? T(" · Inhalt vergleichen", " · compare content") : "")),
        ];
    }

    private static string Show(string path) => path.Length == 0 ? T("(Basisordner)", "(base folder)") : path;

    private void ApplyButtons()
    {
        var tab = _tabs.SelectedItem;
        var job = JobService.Find(_jobId);
        var running = RunMonitor.IsRunning(_jobId);
        var canRun = job is not null && JobService.CanRunHere(job, out _);
        var status = job is null ? null : JobStatus.Of(job, ProtocolService.LatestRuns());
        _run.IsVisible = _analyse.IsVisible = tab == _previewTab;
        _confirm.IsVisible = tab == _previewTab && status?.State == JobState.NeedsConfirmation;
        _openRun.IsVisible = tab == _historyTab;
        _restore.RestoreButton.IsVisible = _restore.PreviewButton.IsVisible = tab == _restoreTab;
        _openRun.IsEnabled = _historyTable.SelectedItem is not null;
        _edit.IsVisible = tab != _historyTab && tab != _restoreTab;
        _edit.IsEnabled = !AccessPolicy.IsConfigurationLocked;
        _run.IsEnabled = _analyse.IsEnabled = _confirm.IsEnabled = canRun && !running && !_isBusy;
        ((IconLabel)_run.Content!).Text = _plan is null ? T("Synchronisieren", "Sync") : T("Vorschau synchronisieren", "Sync preview");
    }

    private async Task AnalyseAsync()
    {
        _isBusy = true;
        _analysing.IsVisible = true;
        ApplyButtons();
        _message.Show(T("Analysiere beide Seiten – es wird nichts kopiert …", "Analyzing both sides – nothing is copied …"), InfoSeverity.Info);
        var (run, error) = await RunMonitor.RunAsync(_jobId, new RunRequest { Trigger = RunTrigger.Manual, AnalyseOnly = true });
        _isBusy = false;
        _analysing.IsVisible = false;
        if (error is not null)
        {
            _message.Show(error, InfoSeverity.Error);
            ApplyButtons();
            return;
        }

        ShowPlan(JobStatus.LastPlan(_jobId));
        ShowHistory();
        _message.Show(run?.Summary is { Length: > 0 } summary ? summary : T("Analyse fertig.", "Analysis done."), run?.Outcome == RunOutcome.Failed ? InfoSeverity.Error : InfoSeverity.Success);
    }

    private async Task RunAsync(RunRequest request)
    {
        _isBusy = true;
        ApplyButtons();
        await JobCommands.RunAsync(this, _jobId, _message.Show, request);
        _isBusy = false;
        ShowPlan(JobStatus.LastPlan(_jobId));
        ShowHistory();
    }

    private static Control ActionCell(PlanAction action)
    {
        var (text, icon, tone) = action switch
        {
            PlanAction.CopyToTarget => (T("Ins Ziel kopieren", "Copy to target"), "arrow-right", Tone.Accent),
            PlanAction.CopyToSource => (T("In die Quelle kopieren", "Copy to source"), "back", Tone.Accent),
            PlanAction.DeleteOnTarget => (T("Im Ziel löschen", "Delete in target"), "trash", Tone.Danger),
            PlanAction.DeleteOnSource => (T("In der Quelle löschen", "Delete in source"), "trash", Tone.Danger),
            PlanAction.CreateFolderOnTarget => (T("Ordner im Ziel", "Folder in target"), "folder", Tone.Muted),
            PlanAction.CreateFolderOnSource => (T("Ordner in der Quelle", "Folder in source"), "folder", Tone.Muted),
            PlanAction.MoveOnTarget => (T("Im Ziel verschieben", "Move in target"), "route", Tone.Info),
            PlanAction.MoveOnSource => (T("In der Quelle verschieben", "Move in source"), "route", Tone.Info),
            PlanAction.Conflict => (T("Konflikt", "Conflict"), "alert", Tone.Warning),
            PlanAction.UpdateTags => (T("Markierungen", "Flags"), "tag", Tone.Info),
            _ => (T("Gleich", "Same"), "check", Tone.Success),
        };
        return new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children =
            {
                Ui.IconTile(icon, 26, 14, Tones.Background(tone), Tones.Text(tone)),
                new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
            },
        };
    }

    private static Control PathCell(PlanItem item)
    {
        var path = new TextBlock { Text = item.Path, TextTrimming = TextTrimming.PathSegmentEllipsis, FontWeight = item.Action == PlanAction.Conflict ? FontWeight.SemiBold : FontWeight.Normal };
        ToolTip.SetTip(path, item.Path);
        if (item.FromPath is null)
        {
            return path;
        }

        var from = new TextBlock { Text = F("von {0}", "from {0}", item.FromPath), FontSize = MatTokens.Type.FsXs, TextTrimming = TextTrimming.PathSegmentEllipsis }.Use(TextBlock.ForegroundProperty, "Mat.TextMuted");
        return new StackPanel { Children = { path, from } };
    }

    /// <summary>A conflict is decided right in its row: Quelle behalten, Ziel behalten, Beide behalten, Überspringen.</summary>
    private Control ResolutionCell(PlanItem item)
    {
        if (item.Action != PlanAction.Conflict)
        {
            return new Panel();
        }

        var choice = new ComboBox
        {
            ItemsSource = new[] { T("Offen – bitte wählen", "Open – please choose"), T("Quelle behalten", "Keep source"), T("Ziel behalten", "Keep target"), T("Beide behalten", "Keep both"), T("Überspringen", "Skip") },
            SelectedIndex = item.Resolution is { } resolution ? (int)resolution + 1 : 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        AutomationProperties.SetName(choice, F("Entscheidung für {0}", "Decision for {0}", item.Path));
        choice.SelectionChanged += (_, _) =>
        {
            if (choice.SelectedIndex <= 0)
            {
                return;
            }

            var chosen = (ConflictChoice)(choice.SelectedIndex - 1);
            Avalonia.Threading.Dispatcher.UIThread.Post(() => Resolve(item, chosen));
        };
        return choice;
    }

    /// <summary>Keeps the decision in the plan of the engine (the next "Synchronisieren" carries it out) and in the table.</summary>
    internal void Resolve(PlanItem item, ConflictChoice choice)
    {
        try
        {
            JobRunner.Resolve(_jobId, item.PairIndex, item.Path, choice);
        }
        catch (NotImplementedException)
        {
        }
        catch (BusinessException exception)
        {
            _message.Show(exception.Message, InfoSeverity.Error);
            return;
        }

        if (_plan is null)
        {
            return;
        }

        var kept = JobStatus.LastPlan(_jobId);
        _plan = kept ?? _plan with
        {
            Items = [.. _plan.Items.Select(candidate => candidate.PairIndex == item.PairIndex && candidate.Path == item.Path && candidate.Action == PlanAction.Conflict ? candidate with { Resolution = choice } : candidate)],
        };
        var page = _planPage;
        ShowPlan(_plan);
        _planPage = page;
        ShowPlanPage();
    }
}
