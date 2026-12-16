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
    private readonly TextBox _name = new() { Watermark = T("Umzug altes → neues Postfach", "Migration old → new mailbox") };
    private readonly ConnectionPicker _old = new(T("Altes Postfach", "Old mailbox"));
    private readonly ConnectionPicker _new = new(T("Neues Postfach", "New mailbox"));
    private readonly Button _create = Ui.Button("route", T("Anlegen und analysieren", "Create and analyze"), "MatButton.Primary");
    private readonly Button _back = Ui.Button("back", T("Zurück", "Back"));

    public MailMigrationPage()
    {
        this.Use(BackgroundProperty, "Mat.Surface");
        _create.IsDefault = true;
        _create.Click += (_, _) => Create();
        _back.Click += (_, _) => Ui.MainOf(this)?.GoBack();

        var title = new TextBlock { Text = T("Postfach umziehen", "Migrate mailbox") }.Themed("MatText.PageTitle");
        var subtitle = new TextBlock
        {
            Text = T("Alle Ordner und Mails eines Postfachs in ein anderes – mit gelesen, markiert und dem Eingangsdatum. Im alten Postfach wird nichts gelöscht.",
                "All folders and mails of one mailbox into another – with read, flagged and the date received. Nothing is deleted in the old mailbox."),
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
            Text = T("So geht ein Umzug:\n"
                   + "1. Hier altes und neues Postfach wählen – ThixSync legt einen Auftrag „Backup“ an und zeigt, was er übertragen würde.\n"
                   + "2. Den Auftrag starten: das kann bei großen Postfächern Stunden dauern.\n"
                   + "3. Beim Anbieter der Domain die MX-Einträge auf den neuen Anbieter umstellen.\n"
                   + "4. Den Auftrag noch einige Male laufen lassen (oder einen Zeitplan geben), bis am alten Postfach nichts Neues mehr ankommt – jeder Lauf bringt nur das Neue.",
                "How a migration works:\n"
                   + "1. Choose the old and the new mailbox here – ThixSync creates a “Backup” job and shows what it would transfer.\n"
                   + "2. Start the job: with large mailboxes this can take hours.\n"
                   + "3. At the provider of the domain, switch the MX records to the new provider.\n"
                   + "4. Run the job a few more times (or give it a schedule) until nothing new arrives at the old mailbox – each run brings only what is new."),
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 22,
        };

        var form = new StackPanel
        {
            Children =
            {
                _fields.Add(nameof(SyncJob.SourceConnectionId), T("Altes Postfach", "Old mailbox"), WithNew(_old, isOld: true), T("Von hier wird gelesen; hier ändert sich nichts.", "Read from here; nothing changes here.")),
                _fields.Add(nameof(SyncJob.TargetConnectionId), T("Neues Postfach", "New mailbox"), WithNew(_new, isOld: false), T("Hierhin wird geschrieben; was schon da ist, kommt nicht doppelt.", "Written to here; what is already there isn’t copied twice.")),
                _fields.Add(nameof(SyncJob.Name), T("Name des Auftrags", "Name of the job"), _name, T("Leer: „Umzug altes → neues Postfach“.", "Empty: “Migration old → new mailbox”.")),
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
            _message.Show(T("Für einen Umzug braucht es zwei Postfächer – lege sie mit „Neue Verbindung“ an (Gruppe E-Mail).", "A migration needs two mailboxes – create them with “New connection” (group Email)."), InfoSeverity.Info);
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
        var button = new Button { Content = new IconLabel { Icon = "plus", Text = T("Neue Verbindung", "New connection") }, Margin = new Thickness(8, 0, 0, 0) };
        ToolTip.SetTip(button, isOld ? T("Das alte Postfach als Verbindung anlegen", "Create the old mailbox as a connection") : T("Das neue Postfach als Verbindung anlegen", "Create the new mailbox as a connection"));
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
