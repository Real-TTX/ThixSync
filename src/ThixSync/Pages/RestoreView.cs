using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using MatDesktop;
using ThixSync.Controls;
using ThixSync.Core.Business;
using ThixSync.Core.Models;
using ThixSync.Dialogs;

namespace ThixSync.Pages;

/// <summary>
/// The tab "Wiederherstellen" of a job's details (docs/MAIL.md, section 7): the backup side as a table with toolbar (search, what to
/// show) and pages – each file and folder with a box to tick and its state ("Jetzt" or a kept version); below, where to (the original
/// place or another connection and folder) and what happens with files that are there. The buttons "Wiederherstellen" and "Vorschau"
/// sit in the action bar of the page (<see cref="RestoreButton"/>, <see cref="PreviewButton"/>). The listing is read when the tab is
/// opened the first time (it may take a while on a server).
/// </summary>
public sealed class RestoreView : UserControl
{
    private const int PageSize = 100;
    private static string Now => T("Jetzt", "Now");

    private static IReadOnlyList<string> Shows => [T("Alles", "Everything"), T("Nur Gelöschtes", "Only deleted"), T("Mit Versionen", "With versions")];

    private readonly ListToolbar _toolbar = new(T("Datei oder Ordner suchen", "Search file or folder"));
    private readonly ComboBox _show;
    private readonly DataTable<RestoreRow> _table = new(T("Wiederherstellen", "Restore"));
    private readonly Pager _pager = new();
    private readonly ProgressBar _busy = new() { IsIndeterminate = true, IsVisible = false, Margin = new Thickness(0, 0, 0, 12) };
    private readonly TextBlock _chosen = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly RadioButton _original = new() { Content = T("Ursprünglicher Ort (Quelle des Auftrags)", "Original place (source of the job)"), IsChecked = true, GroupName = "restore-to" };
    private readonly RadioButton _elsewhere = new() { Content = T("Woanders hin", "Somewhere else"), GroupName = "restore-to" };
    private readonly ConnectionPicker _target = new(T("Wiederherstellen nach", "Restore to"));
    private readonly TextBox _folder = new() { Watermark = T("Ordner", "Folder") };
    private readonly ComboBox _existing = new()
    {
        ItemsSource = new[] { T("Überspringen", "Skip"), T("Daneben ablegen („… (wiederhergestellt …)“)", "Put it beside (“… (wiederhergestellt …)”)"), T("Ersetzen (das Vorhandene wird zur Version)", "Replace (the existing one becomes a version)") },
        SelectedIndex = 0,
        MinWidth = 240,
    };

    private readonly Control _elsewhereFields;
    private List<RestoreRow> _rows = [];
    private Guid _jobId;
    private bool _loaded;
    private int _page;

    public RestoreView()
    {
        _show = _toolbar.AddChoice(T("Zeigen", "Show"), Shows, 180);
        _toolbar.Changed += (_, _) =>
        {
            _page = 0;
            ShowPage();
        };
        _pager.PageChanged += (_, page) =>
        {
            _page = page;
            ShowPage();
        };
        _busy.Themed("MatProgress");
        _chosen.Themed("MatText.Muted");
        AutomationProperties.SetName(_existing, T("Wenn die Datei schon da ist", "If the file is already there"));
        _table.EmptyText = T("Nichts gefunden.", "Nothing found.");
        _table.AddColumn("", "44", TickCell)
            .AddColumn(T("Datei oder Ordner", "File or folder"), "3*", PathCell)
            .AddColumn(T("Größe", "Size"), "100", row => DataTable<RestoreRow>.TextCell(row.Item.IsFolder || !row.Item.Exists ? "–" : Formats.Bytes(row.Item.Size), "Mat.TextMuted"), alignRight: true)
            .AddColumn(T("Stand", "Version"), "240", StateCell);

        _elsewhereFields = FormFields.Pair(
            new MatFormField { Label = T("Verbindung", "Connection"), Content = _target },
            new MatFormField { Label = T("Ordner", "Folder"), Content = _folder, Hint = T("Die Dateien kommen mit ihren Unterordnern hierhin.", "The files go here with their subfolders.") });
        _elsewhereFields.IsVisible = false;
        _original.IsCheckedChanged += (_, _) => _elsewhereFields.IsVisible = _elsewhere.IsChecked == true;

        // one line: where to (two choices) and what happens with what is there; the other place's fields below it when chosen
        var where = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 18,
            Children = { new TextBlock { Text = T("Wohin:", "Where to:"), FontWeight = Avalonia.Media.FontWeight.SemiBold, VerticalAlignment = VerticalAlignment.Center }, _original, _elsewhere },
        };
        var existingRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            Children = { new TextBlock { Text = T("Wenn sie dort schon liegt:", "If it’s already there:"), VerticalAlignment = VerticalAlignment.Center }, _existing },
        };
        var destination = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(0, 14, 0, 0),
            Children = { new DockPanel { Children = { Ui.Docked(existingRow, Dock.Right), where } }, _elsewhereFields },
        };
        var top = new StackPanel { Children = { _busy, _toolbar } };
        var bottom = new StackPanel { Margin = new Thickness(0, 10, 0, 0), Children = { new DockPanel { Children = { Ui.Docked(_pager, Dock.Right), _chosen } }, destination } };
        var view = new DockPanel();
        view.Children.Add(Ui.Docked(top, Dock.Top));
        view.Children.Add(Ui.Docked(bottom, Dock.Bottom));
        view.Children.Add(_table);
        Content = view;

        RestoreButton.Click += async (_, _) => await RestoreAsync(preview: false);
        PreviewButton.Click += async (_, _) => await RestoreAsync(preview: true);
        UpdateChosen();
    }

    /// <summary>"Wiederherstellen" (in the action bar of the page).</summary>
    public Button RestoreButton { get; } = Ui.Button("restore", T("Wiederherstellen", "Restore"), "MatButton.Primary");

    /// <summary>"Vorschau": what would be restored, nothing is written.</summary>
    public Button PreviewButton { get; } = Ui.Button("search", T("Vorschau", "Preview"));

    /// <summary>Messages of the view go to the page's message bar.</summary>
    public Action<string, InfoSeverity> ShowMessage { get; set; } = (_, _) => { };

    /// <summary>Called after a restore (the page shows the history again).</summary>
    public Action? Restored { get; set; }

    public DataTable<RestoreRow> Table => _table;

    public ListToolbar Toolbar => _toolbar;

    public RadioButton ElsewhereButton => _elsewhere;

    public ConnectionPicker TargetPicker => _target;

    public TextBox FolderBox => _folder;

    public ComboBox ExistingChoice => _existing;

    public IReadOnlyList<RestoreRow> Rows => _rows;

    /// <summary>A job (not read yet: <see cref="EnsureLoadedAsync"/> reads it when the tab is opened).</summary>
    public void Load(Guid jobId)
    {
        _jobId = jobId;
        _loaded = false;
        _rows = [];
        _page = 0;
        _toolbar.SearchBox.Text = "";
        _show.SelectedIndex = 0;
        _original.IsChecked = true;
        _folder.Text = "";
        _existing.SelectedIndex = 0;
        _target.Load(ConnectionService.List());
        _table.SetItems([]);
        UpdateChosen();
    }

    /// <summary>Reads the backup side once (the tab was opened).</summary>
    public async Task EnsureLoadedAsync()
    {
        if (_loaded || _jobId == Guid.Empty)
        {
            return;
        }

        _loaded = true;
        _busy.IsVisible = true;
        RestoreButton.IsEnabled = PreviewButton.IsEnabled = false;
        try
        {
            var items = await RestoreService.ListAsync(_jobId, CancellationToken.None);
            _rows = [.. items.Select(item => new RestoreRow(item) { Stamp = item.Exists || item.IsFolder ? null : item.Versions.FirstOrDefault()?.Stamp })];
            ShowPage();
        }
        catch (Exception exception) when (exception is BusinessException or Core.Storage.StorageException)
        {
            _loaded = false;
            ShowMessage(F("Die Sicherung ließ sich nicht lesen: {0}", "The backup couldn’t be read: {0}", exception.Message), InfoSeverity.Error);
        }
        finally
        {
            _busy.IsVisible = false;
            UpdateChosen();
        }
    }

    /// <summary>Shows items without reading the backup (the snapshots and tests give their own).</summary>
    public void ShowItems(IReadOnlyList<RestoreItem> items)
    {
        _loaded = true;
        _rows = [.. items.Select(item => new RestoreRow(item) { Stamp = item.Exists || item.IsFolder ? null : item.Versions.FirstOrDefault()?.Stamp })];
        _page = 0;
        ShowPage();
        UpdateChosen();
    }

    /// <summary>Ticks rows (tests): every row whose path is one of <paramref name="paths"/>.</summary>
    public void Tick(params string[] paths)
    {
        foreach (var row in _rows.Where(row => paths.Contains(row.Item.Path, StringComparer.OrdinalIgnoreCase)))
        {
            row.IsChecked = true;
        }

        ShowPage();
        UpdateChosen();
    }

    private void ShowPage()
    {
        var search = _toolbar.SearchText;
        IEnumerable<RestoreRow> rows = _rows;
        if (search.Length > 0)
        {
            rows = rows.Where(row => row.Item.Path.Contains(search, StringComparison.CurrentCultureIgnoreCase));
        }

        rows = _show.SelectedIndex switch
        {
            1 => rows.Where(row => !row.Item.Exists && !row.Item.IsFolder),
            2 => rows.Where(row => row.Item.Versions.Count > 0),
            _ => rows,
        };
        var list = rows.ToList();
        var pages = Math.Max(1, (list.Count + PageSize - 1) / PageSize);
        _page = Math.Clamp(_page, 0, pages - 1);
        _pager.Show(_page, pages, list.Count, PageSize);
        _table.SetItems([.. list.Skip(_page * PageSize).Take(PageSize)], row => row, selectFirst: false);
    }

    private Control TickCell(RestoreRow row)
    {
        var box = new CheckBox { IsChecked = row.IsChecked, HorizontalAlignment = HorizontalAlignment.Center };
        AutomationProperties.SetName(box, F("{0} wiederherstellen", "Restore {0}", row.Item.Path));
        box.IsCheckedChanged += (_, _) =>
        {
            row.IsChecked = box.IsChecked == true;
            UpdateChosen();
        };
        return box;
    }

    private static Control PathCell(RestoreRow row)
    {
        var icon = new MatIcon { Icon = row.Item.IsFolder ? "folder" : "file", Size = 16 }.Use(MatIcon.ForegroundProperty, row.Item.Exists ? "Mat.AccentText" : "Mat.TextMuted");
        var text = DataTable<RestoreRow>.TextCell(row.Item.Path, row.Item.Exists ? null : "Mat.TextMuted");
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { icon, text } };
        if (!row.Item.Exists && !row.Item.IsFolder)
        {
            panel.Children.Add(DataTable<RestoreRow>.TextCell(T("gelöscht", "deleted"), "Mat.TextMuted"));
        }

        return panel;
    }

    private Control StateCell(RestoreRow row)
    {
        if (row.Item.IsFolder || row.Item.Versions.Count == 0)
        {
            return DataTable<RestoreRow>.TextCell(row.Item.IsFolder ? T("Inhalt wie jetzt", "Content as now") : Now, "Mat.TextMuted");
        }

        var choices = new List<string>();
        if (row.Item.Exists)
        {
            choices.Add(Now);
        }

        choices.AddRange(row.Item.Versions.Select(VersionText));
        var combo = new ComboBox { ItemsSource = choices, MinWidth = 220 };
        AutomationProperties.SetName(combo, F("Stand von {0}", "Version of {0}", row.Item.Path));
        var index = row.Stamp is null ? 0 : row.Item.Versions.ToList().FindIndex(version => version.Stamp == row.Stamp) + (row.Item.Exists ? 1 : 0);
        combo.SelectedIndex = Math.Max(0, index);
        combo.SelectionChanged += (_, _) =>
        {
            var chosen = combo.SelectedIndex - (row.Item.Exists ? 1 : 0);
            row.Stamp = chosen < 0 ? null : row.Item.Versions[chosen].Stamp;
        };
        return combo;
    }

    private static string VersionText(RestoreVersion version) =>
        F("Version vom {0}", "Version from {0}", version.TakenAt.ToLocalTime().ToString("g", MatLanguage.Culture));

    private void UpdateChosen()
    {
        var count = _rows.Count(row => row.IsChecked);
        _chosen.Text = count == 0 ? T("Nichts gewählt – hake an, was zurückkommen soll.", "Nothing chosen – tick what should come back.") : F("{0} gewählt.", "{0} chosen.", Formats.Count(count));
        RestoreButton.IsEnabled = PreviewButton.IsEnabled = count > 0 && _loaded;
    }

    private RestoreRequest Request(bool preview) => new()
    {
        JobId = _jobId,
        Items = [.. _rows.Where(row => row.IsChecked).Select(row => new RestoreSelection(row.Item.PairIndex, row.Item.Path, row.Stamp))],
        TargetConnectionId = _elsewhere.IsChecked == true ? _target.SelectedConnection?.Id ?? Guid.Empty : null,
        TargetFolder = _folder.Text?.Trim() ?? "",
        Existing = (RestoreExisting)Math.Max(0, _existing.SelectedIndex),
        PreviewOnly = preview,
    };

    private async Task RestoreAsync(bool preview)
    {
        var request = Request(preview);
        if (!preview && !await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Wiederherstellen", "Restore"),
                F("{0} gewählte {1} {2} zurückholen? ", "Bring back {0} chosen {1} {2}? ",
                    Formats.Count(request.Items.Count),
                    request.Items.Count == 1 ? T("Eintrag", "item") : T("Einträge", "items"),
                    request.TargetConnectionId is null ? T("an den ursprünglichen Ort", "to the original place") : T("an den gewählten Ort", "to the chosen place"))
                + (request.Existing switch
                {
                    RestoreExisting.Replace => T("Vorhandene Dateien werden ersetzt und als Version aufbewahrt.", "Existing files are replaced and kept as a version."),
                    RestoreExisting.KeepBoth => T("Vorhandene Dateien bleiben, die wiederhergestellten kommen daneben.", "Existing files stay, the restored ones go beside them."),
                    _ => T("Vorhandene Dateien bleiben unverändert.", "Existing files stay unchanged."),
                }),
                T("Wiederherstellen", "Restore")))
        {
            return;
        }

        RestoreButton.IsEnabled = PreviewButton.IsEnabled = false;
        _busy.IsVisible = true;
        ShowMessage(preview ? T("Prüfe, was wiederhergestellt würde …", "Checking what would be restored …") : T("Stelle wieder her …", "Restoring …"), InfoSeverity.Info);
        try
        {
            var progress = new Progress<(int Done, int Total)>(value => ShowMessage(F("Stelle wieder her … {0} von {1}", "Restoring … {0} of {1}", Formats.Count(value.Done), Formats.Count(value.Total)), InfoSeverity.Info));
            var result = await Task.Run(() => RestoreService.RestoreAsync(request, preview ? null : progress, CancellationToken.None));
            ShowMessage(result.Run.Summary, result.Run.Outcome switch
            {
                RunOutcome.Success or RunOutcome.Analysed => InfoSeverity.Success,
                RunOutcome.Warnings => InfoSeverity.Warning,
                _ => InfoSeverity.Error,
            });
            if (!preview)
            {
                Restored?.Invoke();
            }
        }
        catch (BusinessException exception)
        {
            ShowMessage(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            _busy.IsVisible = false;
            UpdateChosen();
        }
    }
}

/// <summary>A line of the restore table: the item, whether it is ticked, and the version chosen (null: as it is now).</summary>
public sealed class RestoreRow(RestoreItem item)
{
    public RestoreItem Item { get; } = item;

    public bool IsChecked { get; set; }

    public string? Stamp { get; set; }
}
