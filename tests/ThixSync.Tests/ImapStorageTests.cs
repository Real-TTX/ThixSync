using System.Text;
using ThixSync.Core.Business;
using ThixSync.Core.Models;
using ThixSync.Core.Storage;
using ThixSync.Core.Storage.Providers.Mail;

namespace ThixSync.Tests;

/// <summary>
/// The mailbox storage against <see cref="FakeImapServer"/>: the special folders under fixed names, the names of the messages, the
/// flags as tags, reading without marking as read, a wrong RFC822.SIZE, writing with flags and date (never twice), flags set,
/// deleting into the trash, moving, the cache of the names, the change feed, the errors – and whole jobs: a mailbox backed up to a
/// folder, restored into a new mailbox, and moved from one provider to another.
/// </summary>
public sealed class ImapStorageTests : IDisposable
{
    private static readonly DateTimeOffset Received = new(2026, 1, 2, 9, 31, 7, TimeSpan.Zero);
    private readonly TestData _data = new();

    public void Dispose() => _data.Dispose();

    private static Connection ImapConnection(FakeImapServer server, string name = "Postfach") => new()
    {
        Name = name,
        Kind = ConnectionKind.Imap,
        Settings = new Dictionary<string, string>
        {
            [ConnectionFields.Email] = server.User,
            [ConnectionFields.Host] = "127.0.0.1",
            [ConnectionFields.Port] = server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            [ConnectionFields.MailSecurity] = "none",
        },
    };

    private static IStorage Open(FakeImapServer server, string folder = "", Connection? connection = null, string? password = null) =>
        MailProvider.OpenImap(new StorageContext { Connection = connection ?? ImapConnection(server), Secret = password ?? server.Password, Folder = folder });

    private static async Task<List<StorageEntry>> ListAsync(IStorage storage, List<string>? problems = null)
    {
        var entries = new List<StorageEntry>();
        await foreach (var entry in storage.ListAsync("", (path, _) => problems?.Add(path), CancellationToken.None))
        {
            entries.Add(entry);
        }

        return [.. entries.OrderBy(entry => entry.Path, StringComparer.Ordinal)];
    }

    private static async Task<string> ReadAsync(IStorage storage, string path)
    {
        await using var stream = await storage.OpenReadAsync(path, CancellationToken.None);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private static FakeImapServer Server()
    {
        var server = new FakeImapServer();
        server.AddFolder("Sent", "\\Sent");
        server.AddFolder("Trash", "\\Trash");
        server.AddFolder("Kunden");
        server.AddFolder("Kunden/Müller & Söhne: 2026");
        return server;
    }

    [Fact]
    public async Task A_mailbox_is_listed_with_fixed_folder_names_named_messages_and_their_flags()
    {
        await using var server = Server();
        server.AddFolder("[Gmail]", noSelect: true);
        server.AddFolder("[Gmail]/All Mail", "\\All").Messages.Add(new FakeImapMessage(1, Encoding.UTF8.GetBytes(FakeImapServer.Mail("x@1", "Doppelt")), Received));
        server.Put("INBOX", FakeImapServer.Mail("a1@example.com", "Angebot: Heizung/Wartung"), Received, "\\Seen", "$Forwarded");
        server.Put("Sent", FakeImapServer.Mail("b2@example.com", "Re: Angebot"), Received.AddHours(1), "\\Seen", "\\Answered");
        server.Put("Trash", FakeImapServer.Mail("c3@example.com", "Weg"), Received);
        server.Put("Kunden/Müller & Söhne: 2026", FakeImapServer.Mail("d4@example.com", "Auftrag"), Received, "\\Flagged");
        server.Put("INBOX", FakeImapServer.Mail("e5@example.com", "Gelöscht"), Received, "\\Deleted");
        await using var storage = Open(server);
        await storage.ConnectAsync(createRoot: false, CancellationToken.None);

        var entries = await ListAsync(storage);

        var files = entries.Where(entry => !entry.IsFolder).ToList();
        Assert.Equal(["Gesendet", "Kunden", "Kunden/Müller & Söhne 2026", "Posteingang"], entries.Where(entry => entry.IsFolder).Select(entry => entry.Path));
        Assert.Equal(3, files.Count);
        var inbox = Assert.Single(files, entry => entry.Path.StartsWith("Posteingang/", StringComparison.Ordinal));
        Assert.Matches(@"^Posteingang/2026-01-02 0930 Angebot Heizung Wartung ~[0-9a-f]{10}\.eml$", inbox.Path);
        Assert.Equal("forwarded;seen", inbox.Tags);
        Assert.Equal(Received, inbox.Modified);
        Assert.Equal("answered;seen", Assert.Single(files, entry => entry.Path.StartsWith("Gesendet/", StringComparison.Ordinal)).Tags);
        Assert.Equal("flagged", Assert.Single(files, entry => entry.Path.StartsWith("Kunden/", StringComparison.Ordinal)).Tags);
        Assert.True(storage.Capabilities.Has(StorageFeatures.ImmutableFiles | StorageFeatures.OwnTrash));
    }

    [Fact]
    public async Task The_same_message_has_the_same_name_in_every_mailbox()
    {
        await using var first = Server();
        await using var second = new FakeImapServer();
        first.Put("INBOX", FakeImapServer.Mail("same@example.com", "Gleich"), Received);
        second.Put("INBOX", FakeImapServer.Mail("same@example.com", "Gleich", body: "anders umgebrochen\r\nund länger"), Received.AddDays(3));
        await using var one = Open(first);
        await using var two = Open(second);
        await one.ConnectAsync(false, CancellationToken.None);
        await two.ConnectAsync(false, CancellationToken.None);

        var a = (await ListAsync(one)).Single(entry => !entry.IsFolder);
        var b = (await ListAsync(two)).Single(entry => !entry.IsFolder);

        Assert.Equal(a.Path, b.Path);
        Assert.NotEqual(a.Size, b.Size);
    }

    [Fact]
    public async Task Reading_gives_the_exact_bytes_and_never_marks_a_message_as_read()
    {
        await using var server = Server();
        var message = server.Put("INBOX", FakeImapServer.Mail("a1@example.com", "Lesen", "Grüße\r\naus Köln"), Received);
        await using var storage = Open(server);
        await storage.ConnectAsync(false, CancellationToken.None);
        var entry = (await ListAsync(storage)).Single(item => !item.IsFolder);

        var text = await ReadAsync(storage, entry.Path);

        Assert.Equal(message.Text, text);
        Assert.Equal(message.Content.Length, entry.Size);
        Assert.DoesNotContain("\\Seen", message.Flags);
    }

    [Fact]
    public async Task A_wrong_size_of_the_server_is_learned_on_the_first_read()
    {
        await using var server = Server();
        server.SizeError = 7;
        var message = server.Put("INBOX", FakeImapServer.Mail("a1@example.com", "Größe"), Received);
        var connection = ImapConnection(server);
        await using var storage = Open(server, connection: connection);
        await storage.ConnectAsync(false, CancellationToken.None);
        var entry = (await ListAsync(storage)).Single(item => !item.IsFolder);
        Assert.Equal(message.Content.Length + 7, entry.Size);

        var failure = await Assert.ThrowsAsync<StorageException>(() => storage.OpenReadAsync(entry.Path, CancellationToken.None));
        Assert.Equal(StorageErrorKind.ChangedWhileReading, failure.Kind);
        Assert.True(failure.IsRetryable);
        Assert.Equal(message.Content.Length, (await storage.GetAsync(entry.Path, CancellationToken.None))!.Value.Size);
        Assert.Equal(message.Text, await ReadAsync(storage, entry.Path));

        await using var later = Open(server, connection: connection);
        await later.ConnectAsync(false, CancellationToken.None);
        Assert.Equal(message.Content.Length, (await ListAsync(later)).Single(item => !item.IsFolder).Size);
    }

    [Fact]
    public async Task Writing_appends_with_flags_and_date_into_a_new_folder_and_never_twice()
    {
        await using var server = Server();
        await using var store = Open(server);
        var storage = (IItemTags)store;
        await store.ConnectAsync(false, CancellationToken.None);
        var content = Encoding.UTF8.GetBytes(FakeImapServer.Mail("neu@example.com", "Neu"));
        const string path = "Archiv/2025/2026-01-02 0930 Neu ~0123456789.eml";

        var written = await storage.WriteAsync(path, new MemoryStream(content), content.Length, Received, "seen;flagged;kw:Projekt", null, CancellationToken.None);
        var again = await storage.WriteAsync(path, new MemoryStream(content), content.Length, Received, "seen;flagged;kw:Projekt", null, CancellationToken.None);

        var folder = server.Folder("Archiv/2025");
        var message = Assert.Single(folder!.Messages);
        Assert.Equal(Received, message.Received);
        Assert.Equal(["Projekt", "\\Flagged", "\\Seen"], message.Flags.Order(StringComparer.Ordinal));
        Assert.Equal(path, written.Path);
        Assert.Equal("flagged;kw:Projekt;seen", written.Tags);
        Assert.Equal(written.Path, again.Path);
        Assert.Equal(1, server.CountCommands("APPEND"));

        // the answer of an APPEND was lost: the next try finds the message by its Message-ID
        await using var other = Open(server);
        await other.ConnectAsync(false, CancellationToken.None);
        await ((IItemTags)other).WriteAsync("Archiv/2025/anders benannt.eml", new MemoryStream(content), content.Length, Received, "seen", null, CancellationToken.None);
        Assert.Single(folder.Messages);
        Assert.Equal("Archiv/2025/anders benannt.eml", (await other.GetAsync("Archiv/2025/anders benannt.eml", CancellationToken.None))?.Path);
    }

    [Fact]
    public async Task Flags_are_set_and_keywords_left_out_where_the_server_has_none()
    {
        await using var server = Server();
        server.NoKeywords = true;
        var message = server.Put("INBOX", FakeImapServer.Mail("a1@example.com", "Flaggen"), Received, "\\Seen");
        await using var storage = Open(server);
        await storage.ConnectAsync(false, CancellationToken.None);
        var entry = (await ListAsync(storage)).Single(item => !item.IsFolder);

        var updated = await ((IItemTags)storage).SetTagsAsync(entry.Path, "flagged;answered;kw:Projekt;label:Büro", CancellationToken.None);

        Assert.Equal(["\\Answered", "\\Flagged"], message.Flags.Order(StringComparer.Ordinal));
        Assert.Equal("answered;flagged", updated.Tags);
        Assert.Equal("answered;flagged;seen", ((IItemTags)storage).KeepableTags("seen;answered;flagged;kw:Projekt;label:Büro;forwarded"));
    }

    [Fact]
    public async Task Deleting_moves_into_the_trash_and_special_folders_stay()
    {
        await using var server = Server();
        server.Put("INBOX", FakeImapServer.Mail("a1@example.com", "Weg"), Received, "\\Seen");
        server.Put("Kunden/Müller & Söhne: 2026", FakeImapServer.Mail("d4@example.com", "Auftrag"), Received);
        await using var storage = Open(server);
        await storage.ConnectAsync(false, CancellationToken.None);
        var entries = await ListAsync(storage);

        await storage.DeleteAsync(entries.Single(entry => entry.Path.StartsWith("Posteingang/", StringComparison.Ordinal) && !entry.IsFolder).Path, false, CancellationToken.None);
        await storage.DeleteAsync("Kunden", true, CancellationToken.None);
        var refused = await Assert.ThrowsAsync<StorageException>(() => storage.DeleteAsync("Gesendet", true, CancellationToken.None));

        Assert.Empty(server.Folder("INBOX")!.Messages);
        Assert.Equal(2, server.Folder("Trash")!.Messages.Count);
        Assert.Contains("\\Seen", server.Folder("Trash")!.Messages[0].Flags);
        Assert.DoesNotContain("Kunden", server.FolderNames);
        Assert.DoesNotContain("Kunden/Müller & Söhne: 2026", server.FolderNames);
        Assert.Equal(StorageErrorKind.AccessDenied, refused.Kind);
        Assert.DoesNotContain(await ListAsync(storage), entry => entry.Path.StartsWith("Papierkorb", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_message_moves_to_another_folder_with_its_flags()
    {
        await using var server = Server();
        server.Put("INBOX", FakeImapServer.Mail("a1@example.com", "Ablegen"), Received, "\\Seen", "\\Flagged");
        await using var storage = Open(server);
        await storage.ConnectAsync(false, CancellationToken.None);
        var entry = (await ListAsync(storage)).Single(item => !item.IsFolder);
        var name = StoragePath.NameOf(entry.Path);

        await storage.MoveAsync(entry.Path, $"Kunden/Neu/{name}", CancellationToken.None);

        Assert.Empty(server.Folder("INBOX")!.Messages);
        Assert.Equal(["\\Flagged", "\\Seen"], Assert.Single(server.Folder("Kunden/Neu")!.Messages).Flags.Order(StringComparer.Ordinal));
        Assert.Equal("flagged;seen", (await storage.GetAsync($"Kunden/Neu/{name}", CancellationToken.None))?.Tags);
    }

    [Fact]
    public async Task A_later_listing_reads_the_headers_only_of_new_messages()
    {
        await using var server = Server();
        for (var number = 0; number < 30; number++)
        {
            server.Put("INBOX", FakeImapServer.Mail($"m{number}@example.com", $"Nachricht {number}"), Received.AddMinutes(number));
        }

        var connection = ImapConnection(server);
        await using (var first = Open(server, connection: connection))
        {
            await first.ConnectAsync(false, CancellationToken.None);
            Assert.Equal(30, (await ListAsync(first)).Count(entry => !entry.IsFolder));
        }

        Assert.Equal(30, server.HeaderReads);
        server.Put("INBOX", FakeImapServer.Mail("m30@example.com", "Nachricht 30"), Received.AddHours(2));
        await using var second = Open(server, connection: connection);
        await second.ConnectAsync(false, CancellationToken.None);

        Assert.Equal(31, (await ListAsync(second)).Count(entry => !entry.IsFolder));
        Assert.Equal(31, server.HeaderReads);
    }

    [Fact]
    public async Task The_change_feed_sees_new_mail()
    {
        await using var server = Server();
        server.Put("INBOX", FakeImapServer.Mail("a1@example.com", "Eins"), Received);
        await using var storage = Open(server);
        await storage.ConnectAsync(false, CancellationToken.None);
        var feed = (IChangeFeed)storage;
        var cursor = await feed.GetCursorAsync(CancellationToken.None);

        Assert.False(await feed.HasChangesAsync(cursor, CancellationToken.None));
        server.Put("INBOX", FakeImapServer.Mail("a2@example.com", "Zwei"), Received);
        Assert.True(await feed.HasChangesAsync(cursor, CancellationToken.None));
    }

    [Fact]
    public async Task A_wrong_password_and_a_missing_folder_are_told_apart()
    {
        await using var server = Server();
        await using var wrong = Open(server, password: "falsch");
        var refused = await Assert.ThrowsAsync<StorageException>(() => wrong.ConnectAsync(false, CancellationToken.None));
        Assert.Equal(StorageErrorKind.Authentication, refused.Kind);

        await using var missing = Open(server, "Gibt es nicht");
        Assert.Equal(StorageErrorKind.NotFound, (await Assert.ThrowsAsync<StorageException>(() => missing.ConnectAsync(false, CancellationToken.None))).Kind);

        await using var made = Open(server, "Posteingang/Neu");
        await made.ConnectAsync(true, CancellationToken.None);
        Assert.Contains("INBOX/Neu", server.FolderNames);
    }

    // ---- Whole jobs ------------------------------------------------------------------------------------------------

    private static Connection Save(Connection connection, string secret) => ConnectionService.Save(connection, secret);

    private static Connection FolderConnection() => ConnectionService.EnsureThisComputer();

    private static SyncJob Job(Connection source, Connection target, SyncMode mode, string sourcePath = "", string targetPath = "") => JobService.Save(new SyncJob
    {
        Name = $"{source.Name} → {target.Name}",
        Mode = mode,
        SourceConnectionId = source.Id,
        TargetConnectionId = target.Id,
        Pairs = [new FolderPair { SourcePath = sourcePath, TargetPath = targetPath }],
        Options = new JobOptions { KeepVersions = false, SafetyDeletePercent = 0 },
    });

    [Fact]
    public async Task A_mailbox_is_backed_up_to_a_folder_and_restored_into_a_new_mailbox()
    {
        await using var oldBox = Server();
        oldBox.Put("INBOX", FakeImapServer.Mail("a1@example.com", "Willkommen"), Received, "\\Seen");
        oldBox.Put("Sent", FakeImapServer.Mail("b2@example.com", "Antwort"), Received.AddHours(1), "\\Seen", "\\Answered");
        oldBox.Put("Kunden/Müller & Söhne: 2026", FakeImapServer.Mail("d4@example.com", "Auftrag"), Received.AddDays(-400), "\\Flagged");
        var folder = Path.Combine(_data.Folder, "Sicherung");
        Directory.CreateDirectory(folder);
        var mailbox = Save(ImapConnection(oldBox, "Altes Postfach"), oldBox.Password);
        var files = FolderConnection();

        var backup = await JobRunner.RunAsync(Job(mailbox, files, SyncMode.Backup, targetPath: folder).Id, new RunRequest(), CancellationToken.None);

        Assert.Equal((RunOutcome.Success, 3L), (backup.Outcome, backup.FilesCopied));
        var saved = Directory.GetFiles(folder, "*.eml", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(folder, file).Replace('\\', '/')).Order().ToList();
        Assert.Equal(3, saved.Count);
        Assert.Contains(saved, file => file.StartsWith("Kunden/Müller & Söhne 2026/", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(folder, "Gesendet", ".mailbox.json")));
        Assert.Contains("answered;seen", await File.ReadAllTextAsync(Path.Combine(folder, "Gesendet", ".mailbox.json")));
        Assert.DoesNotContain("\\Seen", oldBox.Folder("Kunden/Müller & Söhne: 2026")!.Messages[0].Flags);

        await using var newBox = new FakeImapServer();
        newBox.AddFolder("Gesendete Elemente", "\\Sent");
        newBox.AddFolder("Gelöschte Elemente", "\\Trash");
        var fresh = Save(ImapConnection(newBox, "Neues Postfach"), newBox.Password);
        var restore = await JobRunner.RunAsync(Job(files, fresh, SyncMode.Backup, sourcePath: folder).Id, new RunRequest(), CancellationToken.None);

        Assert.Equal((RunOutcome.Success, 3L), (restore.Outcome, restore.FilesCopied));
        var sent = Assert.Single(newBox.Folder("Gesendete Elemente")!.Messages);
        Assert.Equal(["\\Answered", "\\Seen"], sent.Flags.Order(StringComparer.Ordinal));
        Assert.Equal(Received.AddHours(1), sent.Received);
        var old = Assert.Single(newBox.Folder("Kunden/Müller & Söhne 2026")!.Messages);
        Assert.Equal(Received.AddDays(-400), old.Received);
        Assert.Contains("\\Flagged", old.Flags);
        Assert.DoesNotContain(newBox.FolderNames, name => name.Contains("mailbox", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_mailbox_moves_to_another_provider_and_later_runs_only_bring_what_is_new()
    {
        await using var oldBox = Server();
        oldBox.Put("INBOX", FakeImapServer.Mail("a1@example.com", "Eins"), Received, "\\Seen");
        oldBox.Put("Sent", FakeImapServer.Mail("b2@example.com", "Zwei"), Received, "\\Seen");
        await using var newBox = new FakeImapServer("anna@neu.example", "anderes");
        newBox.AddFolder("Gesendete Elemente", "\\Sent");
        newBox.AddFolder("Gelöschte Elemente", "\\Trash");
        newBox.SizeError = 3;
        var job = Job(Save(ImapConnection(oldBox, "Alt"), oldBox.Password), Save(ImapConnection(newBox, "Neu"), newBox.Password), SyncMode.Backup);

        var first = await JobRunner.RunAsync(job.Id, new RunRequest(), CancellationToken.None);

        Assert.Equal((RunOutcome.Success, 2L), (first.Outcome, first.FilesCopied));
        Assert.Single(newBox.Folder("INBOX")!.Messages);
        Assert.Single(newBox.Folder("Gesendete Elemente")!.Messages);

        oldBox.Put("INBOX", FakeImapServer.Mail("a3@example.com", "Drei, nach dem Umzug der MX-Einträge"), Received.AddDays(1));
        oldBox.Folder("INBOX")!.Messages[0].Flags.Add("\\Flagged");
        var second = await JobRunner.RunAsync(job.Id, new RunRequest(), CancellationToken.None);

        Assert.Equal((RunOutcome.Success, 1L), (second.Outcome, second.FilesCopied));
        Assert.Equal(2, newBox.Folder("INBOX")!.Messages.Count);
        Assert.Contains("\\Flagged", newBox.Folder("INBOX")!.Messages[0].Flags);
        Assert.Equal(3, newBox.CountCommands("APPEND"));

        var third = await JobRunner.RunAsync(job.Id, new RunRequest { AnalyseOnly = true }, CancellationToken.None);
        Assert.True(JobRunner.LastPlan(job.Id)!.IsInStep, third.Summary);
    }
}
