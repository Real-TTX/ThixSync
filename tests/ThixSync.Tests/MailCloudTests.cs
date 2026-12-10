using System.Text;
using ThixSync.Core.Business;
using ThixSync.Core.Models;
using ThixSync.Core.Storage;
using ThixSync.Core.Storage.Providers.Mail;
using ThixSync.Core.Storage.Providers.OAuth;

namespace ThixSync.Tests;

/// <summary>
/// The two mailboxes with a manner of their own: Gmail (only "All Mail" is read, a message is shown in one folder by its labels, its
/// labels travel as tags and come back on a restore) and Microsoft 365 (signed in with OAuth, IMAP with XOAUTH2, the account from
/// the id token) – both against <see cref="FakeImapServer"/>.
/// </summary>
public sealed class MailCloudTests : IDisposable
{
    private static readonly DateTimeOffset Received = new(2026, 3, 4, 8, 15, 0, TimeSpan.Zero);
    private readonly (string, int, MailKit.Security.SecureSocketOptions) _gmail = MailProvider.GmailServer;
    private readonly (string, int, MailKit.Security.SecureSocketOptions) _microsoft = MailProvider.MicrosoftServer;

    public void Dispose()
    {
        MailProvider.GmailServer = _gmail;
        MailProvider.MicrosoftServer = _microsoft;
    }

    private static Connection Gmail(FakeImapServer server, string name = "Gmail")
    {
        MailProvider.GmailServer = ("127.0.0.1", server.Port, MailKit.Security.SecureSocketOptions.None);
        return ConnectionService.Save(new Connection
        {
            Name = name,
            Kind = ConnectionKind.Gmail,
            Settings = new Dictionary<string, string> { [ConnectionFields.Email] = server.User },
        }, server.Password);
    }

    private static IStorage Open(Connection connection, string? secret) =>
        MailProvider.OpenImap(new StorageContext { Connection = connection, Secret = secret });

    private static async Task<List<StorageEntry>> ListAsync(IStorage storage)
    {
        var entries = new List<StorageEntry>();
        await foreach (var entry in storage.ListAsync("", null, CancellationToken.None))
        {
            entries.Add(entry);
        }

        return [.. entries.OrderBy(entry => entry.Path, StringComparer.Ordinal)];
    }

    [Fact]
    public async Task Gmail_shows_each_message_once_in_the_folder_of_its_labels()
    {
        using var data = new TestData();
        await using var server = FakeImapServer.CreateGmail();
        server.PutGmail(FakeImapServer.Mail("a1@x", "Neu"), Received, ["\\Inbox", "\\Important", "Rechnungen"], "\\Seen");
        server.PutGmail(FakeImapServer.Mail("b2@x", "Rechnung März"), Received, ["Rechnungen", "Kunden/Müller"]);
        server.PutGmail(FakeImapServer.Mail("c3@x", "Abgelegt"), Received, []);
        server.PutGmail(FakeImapServer.Mail("d4@x", "Antwort"), Received, ["\\Sent"], "\\Seen", "\\Answered");
        await using var storage = Open(Gmail(server), server.Password);
        await storage.ConnectAsync(false, CancellationToken.None);

        var entries = await ListAsync(storage);

        var files = entries.Where(entry => !entry.IsFolder).ToList();
        Assert.Equal(4, files.Count);
        Assert.Equal(["Archiv", "Gesendet", "Kunden", "Kunden/Müller", "Posteingang", "Rechnungen"],
            entries.Where(entry => entry.IsFolder).Select(entry => entry.Path).Distinct().Where(path => path != "Entwürfe"));
        Assert.Equal("label:Rechnungen;seen", Assert.Single(files, entry => entry.Path.StartsWith("Posteingang/", StringComparison.Ordinal)).Tags);
        Assert.Equal("label:Kunden/Müller;label:Rechnungen", Assert.Single(files, entry => entry.Path.StartsWith("Kunden/Müller/", StringComparison.Ordinal)).Tags);
        Assert.Single(files, entry => entry.Path.StartsWith("Archiv/", StringComparison.Ordinal));
        Assert.Equal("answered;seen", Assert.Single(files, entry => entry.Path.StartsWith("Gesendet/", StringComparison.Ordinal)).Tags);
        Assert.All(server.Commands.Where(command => command.StartsWith("SELECT", StringComparison.Ordinal) || command.StartsWith("EXAMINE", StringComparison.Ordinal)),
            command => Assert.EndsWith("[Gmail]/All Mail", command, StringComparison.Ordinal));
        Assert.Contains("EXAMINE [Gmail]/All Mail", server.Commands);
    }

    [Fact]
    public async Task A_gmail_backup_comes_back_with_its_labels_into_another_gmail()
    {
        using var data = new TestData();
        await using var oldGmail = FakeImapServer.CreateGmail();
        oldGmail.PutGmail(FakeImapServer.Mail("a1@x", "Neu"), Received, ["\\Inbox", "Rechnungen"], "\\Seen");
        oldGmail.PutGmail(FakeImapServer.Mail("b2@x", "Rechnung März"), Received.AddDays(-30), ["Rechnungen", "Steuer"], "\\Flagged");
        oldGmail.PutGmail(FakeImapServer.Mail("c3@x", "Abgelegt"), Received.AddDays(-90), [], "\\Seen");
        var folder = Path.Combine(data.Folder, "Gmail-Sicherung");
        Directory.CreateDirectory(folder);
        var files = ConnectionService.EnsureThisComputer();
        var backup = JobService.Save(new SyncJob
        {
            Name = "Gmail sichern",
            Mode = SyncMode.Backup,
            SourceConnectionId = Gmail(oldGmail, "Altes Gmail").Id,
            TargetConnectionId = files.Id,
            Pairs = [new FolderPair { TargetPath = folder }],
        });
        Assert.Equal((RunOutcome.Success, 3L), Outcome(await JobRunner.RunAsync(backup.Id, new RunRequest(), CancellationToken.None)));
        Assert.Contains("label:Steuer", await File.ReadAllTextAsync(Path.Combine(folder, "Rechnungen", ".mailbox.json")));

        await using var newGmail = FakeImapServer.CreateGmail("ben@gmail.com", "anderes");
        var restore = JobService.Save(new SyncJob
        {
            Name = "Zurückspielen",
            Mode = SyncMode.Backup,
            SourceConnectionId = files.Id,
            TargetConnectionId = Gmail(newGmail, "Neues Gmail").Id,
            Pairs = [new FolderPair { SourcePath = folder }],
        });
        var run = await JobRunner.RunAsync(restore.Id, new RunRequest(), CancellationToken.None);

        Assert.Equal((RunOutcome.Success, 3L), Outcome(run));
        var all = newGmail.Folder("[Gmail]/All Mail")!.Messages;
        Assert.Equal(3, all.Count);
        Assert.Equal(["Rechnungen", "\\Inbox"], Labels(all, "Neu"));
        Assert.Equal(["Rechnungen", "Steuer"], Labels(all, "Rechnung März"));
        Assert.Empty(Labels(all, "Abgelegt"));
        Assert.Contains("\\Flagged", all.Single(message => message.Text.Contains("Rechnung März", StringComparison.Ordinal)).Flags);
        Assert.Equal(Received.AddDays(-90), all.Single(message => message.Text.Contains("Abgelegt", StringComparison.Ordinal)).Received);

        var again = await JobRunner.RunAsync(restore.Id, new RunRequest { AnalyseOnly = true }, CancellationToken.None);
        Assert.True(JobRunner.LastPlan(restore.Id)!.IsInStep, again.Summary);
    }

    [Fact]
    public async Task A_message_moved_to_another_folder_in_gmail_changes_its_labels()
    {
        using var data = new TestData();
        await using var server = FakeImapServer.CreateGmail();
        var message = server.PutGmail(FakeImapServer.Mail("a1@x", "Ablegen"), Received, ["\\Inbox"]);
        await using var storage = Open(Gmail(server), server.Password);
        await storage.ConnectAsync(false, CancellationToken.None);
        var entry = (await ListAsync(storage)).Single(item => !item.IsFolder);

        await storage.MoveAsync(entry.Path, "Projekte/" + StoragePath.NameOf(entry.Path), CancellationToken.None);

        Assert.Equal(["Projekte"], message.Labels.Order(StringComparer.Ordinal));
        Assert.Contains("Projekte", server.FolderNames);
        Assert.Equal("Projekte/" + StoragePath.NameOf(entry.Path), (await storage.GetAsync("Projekte/" + StoragePath.NameOf(entry.Path), CancellationToken.None))?.Path);
    }

    [Fact]
    public async Task Microsoft_365_signs_in_in_the_browser_and_reads_the_mailbox_with_xoauth2()
    {
        using var test = new CloudTest(answerRefreshes: false);
        await using var server = new FakeImapServer("anna@contoso.com", "kein Passwort") { AccessToken = "outlook-token" };
        server.AddFolder("Gesendete Elemente", "\\Sent");
        server.AddFolder("Gelöschte Elemente", "\\Trash");
        server.Put("INBOX", FakeImapServer.Mail("a1@contoso.com", "Hallo aus Exchange"), Received, "\\Seen");
        MailProvider.MicrosoftServer = ("127.0.0.1", server.Port, MailKit.Security.SecureSocketOptions.None);
        var connection = ConnectionService.Save(new Connection { Name = "Firma", Kind = ConnectionKind.Microsoft365Mail }, null);
        Dictionary<string, string> authorize = [];
        Task? browser = null;
        OAuthService.OpenBrowser = url =>
        {
            authorize = new Uri(url).Query.TrimStart('?').Split('&').Select(part => part.Split('=', 2))
                .ToDictionary(pair => pair[0], pair => Uri.UnescapeDataString(pair[1]));
            var redirect = $"{authorize["redirect_uri"]}?code=the-code&state={Uri.EscapeDataString(authorize["state"])}";
            browser = Task.Run(async () =>
            {
                using var client = new HttpClient();
                await client.GetStringAsync(redirect);
            });
        };
        var idToken = $"e30.{Convert.ToBase64String(Encoding.UTF8.GetBytes("""{"preferred_username":"anna@contoso.com"}""")).TrimEnd('=').Replace('+', '-').Replace('/', '_')}.sig";
        test.Http.On(request => request.Url.StartsWith("https://login.microsoftonline.com/common/oauth2/v2.0/token", StringComparison.Ordinal), request =>
            request.Text.Contains("grant_type=refresh_token", StringComparison.Ordinal)
                ? FakeHttp.Json("""{"access_token":"outlook-token","expires_in":3600}""")
                : FakeHttp.Json($$"""{"access_token":"outlook-token","refresh_token":"the-refresh-token","id_token":"{{idToken}}","expires_in":3600}"""));

        var account = await OAuthService.SignInAsync(connection.Id, CancellationToken.None);
        await browser!;

        Assert.Equal("anna@contoso.com", account);
        Assert.Equal(OAuthApp.MicrosoftMailScope, authorize["scope"]);
        var saved = ConnectionService.Get(connection.Id);
        await using var storage = Open(saved, ConnectionService.ReadSecret(connection.Id));
        await storage.ConnectAsync(false, CancellationToken.None);
        var entry = Assert.Single(await ListAsync(storage), item => !item.IsFolder);
        Assert.StartsWith("Posteingang/2026-01-02 0930 Hallo aus Exchange ~", entry.Path, StringComparison.Ordinal);
        Assert.Equal("seen", entry.Tags);
        Assert.Contains("AUTHENTICATE", server.Commands);
        Assert.DoesNotContain("LOGIN", server.Commands);
    }

    private static (RunOutcome, long) Outcome(SyncRun run) => (run.Outcome, run.FilesCopied);

    private static List<string> Labels(List<FakeImapMessage> messages, string subject) =>
        [.. messages.Single(message => message.Text.Contains($"Subject: {subject}", StringComparison.Ordinal)).Labels.Order(StringComparer.Ordinal)];
}
