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
/// "Postfach umziehen" (docs/MAIL.md, section 6): the old mailbox, the new one and a name; "Anlegen und analysieren" makes an
/// ordinary Backup job (<see cref="MailService.CreateMigration"/>) and opens its preview with an analysis, where it is started.
/// Nothing in the job is special afterwards. Buttons: Anlegen und analysieren, Zurück.
/// </summary>
public sealed class MailMigrationPage : UserControl
{
    private readonly FormFields _fields = new();
    private readonly InfoBar _message = new();
    private readonly TextBox _name = new() { Watermark = "Umzug altes → neues Postfach" };
    private readonly ConnectionPicker _old = new("Altes Postfach");
    private readonly ConnectionPicker _new = new("Neues Postfach");
    private readonly Button _create = Ui.Button("route", "Anlegen und analysieren", "MatButton.Primary");
    private readonly Button _back = Ui.Button("back", "Zurück");

    public MailMigrationPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _create.IsDefault = true;
        _create.Click += (_, _) => Create();
        _back.Click += (_, _) => Ui.MainOf(this)?.GoBack();

        var title = new TextBlock { Text = "Postfach umziehen" }.Themed("MatText.PageTitle");
        var subtitle = new TextBlock
        {
            Text = "Alle Ordner und Mails eines Postfachs in ein anderes – mit gelesen, markiert und dem Eingangsdatum. Im alten Postfach wird nichts gelöscht.",
            TextWrapping = TextWrapping.Wrap,
        }.Themed("MatText.Muted");
        var head = new DockPanel
        {
            Children =
            {
                Ui.Docked(Ui.IconTile("mail", 52, 26), Dock.Left),
                new StackPanel { Spacing = 4, Margin = new Thickness(16, 0, 0, 0), Children = { title, subtitle } },
            },
        };

        var steps = new TextBlock
        {
            Text = "So geht ein Umzug:\n"
                   + "1. Hier altes und neues Postfach wählen – ThixSync legt einen Auftrag „Backup“ an und zeigt, was er übertragen würde.\n"
                   + "2. Den Auftrag starten: das kann bei großen Postfächern Stunden dauern.\n"
                   + "3. Beim Anbieter der Domain die MX-Einträge auf den neuen Anbieter umstellen.\n"
                   + "4. Den Auftrag noch einige Male laufen lassen (oder einen Zeitplan geben), bis am alten Postfach nichts Neues mehr ankommt – jeder Lauf bringt nur das Neue.",
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22,
        };

        var form = new StackPanel
        {
            Children =
            {
                _fields.Add(nameof(SyncJob.SourceConnectionId), "Altes Postfach", WithNew(_old, isOld: true), "Von hier wird gelesen; hier ändert sich nichts."),
                _fields.Add(nameof(SyncJob.TargetConnectionId), "Neues Postfach", WithNew(_new, isOld: false), "Hierhin wird geschrieben; was schon da ist, kommt nicht doppelt."),
                _fields.Add(nameof(SyncJob.Name), "Name des Auftrags", _name, "Leer: „Umzug altes → neues Postfach“."),
            },
        };

        var page = new DockPanel { Margin = new Thickness(36, 28, 36, 24) };
        page.Children.Add(Ui.Docked(head, Dock.Top));
        page.Children.Add(Ui.Docked(new ActionBar { Margin = new Thickness(0, 16, 0, 0), Children = { _create, _back } }, Dock.Bottom));
        _message.Margin = new Thickness(0, 16, 0, 0);
        page.Children.Add(Ui.Docked(_message, Dock.Top));
        page.Children.Add(new ScrollViewer
        {
            Margin = new Thickness(0, 16, 0, 0),
            Content = new StackPanel { Spacing = 16, Children = { Ui.Card(form), Ui.Card(steps) } },
        });
        Content = page;
    }

    public ConnectionPicker OldPicker => _old;

    public ConnectionPicker NewPicker => _new;

    public TextBox NameBox => _name;

    public Button CreateButton => _create;

    public InfoBar Message => _message;

    public FormFields Fields => _fields;

    /// <summary>Fresh: the mailboxes of this computer, nothing chosen.</summary>
    public void Load()
    {
        _fields.Clear();
        _message.Hide();
        _name.Text = "";
        LoadMailboxes();
        _old.SelectedId = Guid.Empty;
        _new.SelectedId = Guid.Empty;
        if (ConnectionService.List().Count(connection => MailService.IsMailbox(connection.Kind)) < 2)
        {
            _message.Show("Für einen Umzug braucht es zwei Postfächer – lege sie mit „Neue Verbindung“ an (Gruppe E-Mail).", InfoSeverity.Info);
        }

        _create.IsEnabled = !AccessPolicy.IsConfigurationLocked && !AccessPolicy.IsMailDisabled;
    }

    private void LoadMailboxes()
    {
        var mailboxes = ConnectionService.List().Where(connection => MailService.IsMailbox(connection.Kind)).ToList();
        _old.Load(mailboxes);
        _new.Load(mailboxes);
    }

    private Control WithNew(ConnectionPicker picker, bool isOld)
    {
        var button = new Button { Content = new IconLabel { Icon = "plus", Text = "Neue Verbindung" }, Margin = new Thickness(8, 0, 0, 0) };
        ToolTip.SetTip(button, isOld ? "Das alte Postfach als Verbindung anlegen" : "Das neue Postfach als Verbindung anlegen");
        button.Click += (_, _) => Ui.MainOf(this)?.ShowConnectionForm(null, saved =>
        {
            LoadMailboxes();
            picker.SelectedId = saved.Id;
        });
        return new DockPanel { Children = { Ui.Docked(button, Dock.Right), picker } };
    }

    private void Create()
    {
        _fields.Clear();
        _message.Hide();
        try
        {
            var job = MailService.CreateMigration(_old.SelectedId, _new.SelectedId, _name.Text ?? "");
            Ui.MainOf(this)?.ShowJobDetails(job.Id, JobDetailsPage.PreviewTab, analyse: true);
        }
        catch (BusinessException exception)
        {
            if (!_fields.ShowError(exception.Field, exception.Message))
            {
                _message.Show(exception.Message, InfoSeverity.Error);
            }
        }
    }
}
