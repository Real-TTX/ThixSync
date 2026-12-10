using System.Net;
using ThixSync.Core.Business;
using ThixSync.Core.Models;
using ThixSync.Core.Storage;
using ThixSync.Core.Storage.Providers.Mail;

namespace ThixSync.Tests;

/// <summary>
/// What the UI asks of mailboxes: the server of an address (known providers without the network, the autoconfig of the domain,
/// Thunderbird's database, a guess), the assistant "Postfach umziehen", the policy DisableMail and the names of messages.
/// </summary>
public sealed class MailServiceTests : IDisposable
{
    private readonly TestData _data = new();

    public void Dispose()
    {
        MailDiscovery.HandlerForTests = null;
        MailDiscovery.ProbeForTests = null;
        _data.Dispose();
    }

    [Fact]
    public async Task Known_providers_are_found_without_the_network_and_gmail_points_to_its_own_type()
    {
        var http = new FakeHttp();
        MailDiscovery.HandlerForTests = http;

        var gmx = await MailService.FindServerAsync("anna@gmx.de", CancellationToken.None);
        var gmail = await MailService.FindServerAsync(" ben@googlemail.com ", CancellationToken.None);
        var outlook = await MailService.FindServerAsync("carla@hotmail.de", CancellationToken.None);

        Assert.Equal(new MailServer("imap.gmx.net", 993, "ssl", "", "bekannt"), gmx);
        Assert.Equal(ConnectionKind.Gmail, gmail?.BetterKind);
        Assert.Equal(ConnectionKind.Microsoft365Mail, outlook?.BetterKind);
        Assert.Empty(http.Requests);
        Assert.Equal(ConnectionFields.Email, (await Assert.ThrowsAsync<BusinessException>(() => MailService.FindServerAsync("keine Adresse", CancellationToken.None))).Field);
    }

    [Fact]
    public async Task The_autoconfig_of_the_domain_comes_first_then_thunderbird_then_a_guess()
    {
        var http = new FakeHttp();
        MailDiscovery.HandlerForTests = http;
        http.On(request => request.Url == "https://autoconfig.firma.example/mail/config-v1.1.xml", _ => FakeHttp.Status(HttpStatusCode.NotFound));
        http.On(request => request.Url == "https://firma.example/.well-known/autoconfig/mail/config-v1.1.xml", _ => FakeHttp.Json("""
            <clientConfig version="1.1"><emailProvider id="firma.example"><domain>firma.example</domain>
              <incomingServer type="pop3"><hostname>pop.firma.example</hostname><port>995</port></incomingServer>
              <incomingServer type="imap"><hostname>mail.%EMAILDOMAIN%</hostname><port>143</port><socketType>STARTTLS</socketType>
                <username>%EMAILLOCALPART%</username></incomingServer>
            </emailProvider></clientConfig>
            """));
        http.On(request => request.Url.StartsWith("https://autoconfig.thunderbird.net/v1.1/", StringComparison.Ordinal), _ => FakeHttp.Status(HttpStatusCode.NotFound));
        http.On(request => request.Url.Contains("verein.example", StringComparison.Ordinal), _ => FakeHttp.Status(HttpStatusCode.NotFound));
        var probed = new List<string>();
        MailDiscovery.ProbeForTests = (host, port, _) =>
        {
            probed.Add($"{host}:{port}");
            return Task.FromResult(host == "mail.verein.example");
        };

        var found = await MailService.FindServerAsync("anna@firma.example", CancellationToken.None);
        var guessed = await MailService.FindServerAsync("ben@verein.example", CancellationToken.None);

        Assert.Equal(new MailServer("mail.firma.example", 143, "starttls", "anna", "firma.example"), found);
        Assert.Equal(new MailServer("mail.verein.example", 993, "ssl", "", "geraten"), guessed);
        Assert.Equal(["imap.verein.example:993", "mail.verein.example:993"], probed);
        Assert.DoesNotContain(http.Requests, request => request.Url.Contains("anna", StringComparison.Ordinal) || request.Url.Contains("ben", StringComparison.Ordinal));
    }

    [Fact]
    public void The_migration_assistant_makes_a_backup_job_between_two_mailboxes()
    {
        var oldBox = ConnectionService.Save(Imap("Altes Postfach", "anna@alt.example"), "geheim");
        var newBox = ConnectionService.Save(Imap("Neues Postfach", "anna@neu.example"), "geheim");
        var folder = ConnectionService.EnsureThisComputer();

        var job = MailService.CreateMigration(oldBox.Id, newBox.Id, "");

        Assert.Equal("Umzug Altes Postfach → Neues Postfach", job.Name);
        Assert.Equal(SyncMode.Backup, job.Mode);
        Assert.Equal((oldBox.Id, newBox.Id), (job.SourceConnectionId, job.TargetConnectionId));
        Assert.Equal(new FolderPair(), Assert.Single(job.Pairs));
        Assert.Equal(nameof(SyncJob.TargetConnectionId), Assert.Throws<BusinessException>(() => MailService.CreateMigration(oldBox.Id, oldBox.Id, "x")).Field);
        Assert.Equal(nameof(SyncJob.TargetConnectionId), Assert.Throws<BusinessException>(() => MailService.CreateMigration(oldBox.Id, folder.Id, "y")).Field);
        Assert.Equal(nameof(SyncJob.SourceConnectionId), Assert.Throws<BusinessException>(() => MailService.CreateMigration(Guid.NewGuid(), newBox.Id, "z")).Field);
    }

    [Fact]
    public void Mailboxes_can_be_switched_off_by_policy()
    {
        AccessPolicy.UsePolicyReaderForTests(name => name == "DisableMail");

        Assert.False(AccessPolicy.IsConnectionKindAllowed(ConnectionKind.Imap));
        Assert.False(AccessPolicy.IsConnectionKindAllowed(ConnectionKind.Microsoft365Mail));
        Assert.True(AccessPolicy.IsConnectionKindAllowed(ConnectionKind.OneDrive));
        var refused = Assert.Throws<BusinessException>(() => AccessPolicy.EnsureConnectionKindAllowed(ConnectionKind.Gmail));
        Assert.Contains("DisableMail", refused.Message, StringComparison.Ordinal);
        Assert.Throws<BusinessException>(() => ConnectionService.Save(Imap("Gesperrt", "x@y.example"), "geheim"));
    }

    [Fact]
    public void A_message_is_named_by_its_date_subject_and_message_id_and_the_name_is_valid_everywhere()
    {
        var headers = MimeKit.HeaderList.Load(new MemoryStream("Message-ID: <ABC@Example.com>\r\nDate: Tue, 9 Dec 2026 14:32:10 +0100\r\nSubject: =?utf-8?q?Angebot:_Heizung/Wartung_*dringend*?=\r\n\r\n"u8.ToArray()));
        var same = MimeKit.HeaderList.Load(new MemoryStream("Message-ID:   abc@example.com \r\nDate: Tue, 9 Dec 2026 14:32:10 +0100\r\nSubject: anders\r\n\r\n"u8.ToArray()));
        var none = MimeKit.HeaderList.Load(new MemoryStream("Subject: Ohne Datum und ID\r\n\r\n"u8.ToArray()));

        var name = MessageNames.For(headers, DateTimeOffset.UnixEpoch, 100);

        Assert.Matches(@"^2026-12-09 1332 Angebot Heizung Wartung dringend ~[0-9a-f]{10}\.eml$", name);
        Assert.Equal(MessageNames.IdOfName(name), MessageNames.IdOfName(MessageNames.For(same, DateTimeOffset.UnixEpoch, 5)));
        Assert.StartsWith("2026-03-04 0815 Ohne Datum und ID ~", MessageNames.For(none, new DateTimeOffset(2026, 3, 4, 8, 15, 0, TimeSpan.Zero), 10), StringComparison.Ordinal);
        Assert.Equal(new string('x', 60), MessageNames.Clean(new string('x', 80), 60));
    }

    private static Connection Imap(string name, string email) => new()
    {
        Name = name,
        Kind = ConnectionKind.Imap,
        Settings = new Dictionary<string, string> { [ConnectionFields.Email] = email, [ConnectionFields.Host] = "imap.example.com" },
    };
}
