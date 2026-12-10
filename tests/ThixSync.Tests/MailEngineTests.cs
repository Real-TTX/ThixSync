using System.Text.Json;
using ThixSync.Core.Business;
using ThixSync.Core.Infrastructure;
using ThixSync.Core.Models;
using ThixSync.Core.Storage;

namespace ThixSync.Tests;

/// <summary>
/// The engine with a mailbox on one or both sides (in memory): messages are compared by name only, their flags travel as tags and
/// are kept in step without copying, the file side keeps them in <c>.mailbox.json</c>, a mailbox gets no versions but its trash.
/// </summary>
public sealed class MailEngineTests : EngineTestBase
{
    private const StorageFeatures MailboxFeatures = StorageFeatures.SetModifiedTime | StorageFeatures.Move | StorageFeatures.RealFolders
        | StorageFeatures.ImmutableFiles | StorageFeatures.OwnTrash;

    private static MemoryDrive Mailbox(string name)
    {
        var drive = Drive(name, MailboxFeatures);
        drive.IsMailbox = true;
        return drive;
    }

    private static void PutMessage(MemoryDrive mailbox, string path, string content, DateTimeOffset received, string tags = "")
    {
        mailbox.Put(path, content, received);
        mailbox.Tags[path] = ItemTags.Normalize(tags);
    }

    private static Dictionary<string, (string Tags, DateTimeOffset? Received)> Index(MemoryDrive files, string folder)
    {
        var text = files.Read(folder.Length == 0 ? MailboxIndexStorage.IndexName : $"{folder}/{MailboxIndexStorage.IndexName}");
        Assert.NotNull(text);
        using var document = JsonDocument.Parse(text);
        return document.RootElement.GetProperty("messages").EnumerateObject().ToDictionary(
            message => message.Name,
            message => (message.Value.GetProperty("tags").GetString() ?? "",
                message.Value.TryGetProperty("received", out var received) ? received.GetDateTimeOffset() : (DateTimeOffset?)null));
    }

    [Fact]
    public async Task A_mailbox_is_backed_up_as_eml_files_with_its_flags_in_the_index()
    {
        var mailbox = Mailbox("quelle");
        var files = Drive("ziel");
        PutMessage(mailbox, "Posteingang/2026-01-01 1200 Hallo ~aaaa.eml", "Subject: Hallo\r\n\r\nText", At(1), "seen;flagged");
        PutMessage(mailbox, "Gesendet/2026-01-01 1300 Antwort ~bbbb.eml", "Subject: Antwort\r\n\r\nText", At(2), "seen");
        var job = MemoryJob(SyncMode.Backup);

        var run = await RunAsync(job);

        Assert.Equal(RunOutcome.Success, run.Outcome);
        Assert.Equal(2, run.FilesCopied);
        Assert.Equal(["Gesendet/.mailbox.json", "Gesendet/2026-01-01 1300 Antwort ~bbbb.eml", "Posteingang/.mailbox.json", "Posteingang/2026-01-01 1200 Hallo ~aaaa.eml"],
            files.Files);
        Assert.Equal(("flagged;seen", At(1)), Index(files, "Posteingang")["2026-01-01 1200 Hallo ~aaaa.eml"]);
        Assert.Equal(("seen", At(2)), Index(files, "Gesendet")["2026-01-01 1300 Antwort ~bbbb.eml"]);
        Assert.Equal(0, mailbox.Count("write") + mailbox.Count("tags") + mailbox.Count("delete"));

        var again = await RunAsync(job);
        Assert.Equal((RunOutcome.Success, 0L), (again.Outcome, again.FilesCopied));
    }

    [Fact]
    public async Task A_flag_set_in_the_mailbox_changes_only_the_index_of_the_backup()
    {
        var mailbox = Mailbox("quelle");
        var files = Drive("ziel");
        const string message = "Posteingang/2026-01-01 1200 Hallo ~aaaa.eml";
        PutMessage(mailbox, message, "Subject: Hallo\r\n\r\nText", At(1));
        var job = MemoryJob(SyncMode.Backup);
        await RunAsync(job);
        Assert.Equal("", Index(files, "Posteingang")["2026-01-01 1200 Hallo ~aaaa.eml"].Tags);

        mailbox.Tags[message] = "answered;seen";
        files.ClearOperations();
        var run = await RunAsync(job);

        Assert.Equal((RunOutcome.Success, 0L), (run.Outcome, run.FilesCopied));
        Assert.Contains(Entries(run), entry => entry.Action == PlanAction.UpdateTags && entry.Path == message);
        Assert.Equal("answered;seen", Index(files, "Posteingang")["2026-01-01 1200 Hallo ~aaaa.eml"].Tags);
        Assert.Equal([("written", "Posteingang/.mailbox.json")], files.Operations.Where(operation => operation.Operation == "written").ToList());

        var quiet = await RunAsync(job, new RunRequest { AnalyseOnly = true });
        Assert.True(JobRunner.LastPlan(job.Id)!.IsInStep, quiet.Summary);
    }

    [Fact]
    public async Task A_backup_is_restored_into_an_empty_mailbox_with_flags_and_dates()
    {
        var mailbox = Mailbox("quelle");
        var files = Drive("ziel");
        PutMessage(mailbox, "Posteingang/2026-01-01 1200 Hallo ~aaaa.eml", "Subject: Hallo\r\n\r\nText", At(1), "seen");
        PutMessage(mailbox, "Archiv/2025/2025-06-01 0800 Alt ~cccc.eml", "Subject: Alt\r\n\r\nText", At(-300_000), "flagged");
        await RunAsync(MemoryJob(SyncMode.Backup, name: "Sicherung"));

        var empty = Mailbox("neu");
        var restore = MemoryJob(SyncMode.Backup, name: "Zurückspielen", source: "ziel", target: "neu");
        var run = await RunAsync(restore);

        Assert.Equal(RunOutcome.Success, run.Outcome);
        Assert.Equal(["Archiv/2025/2025-06-01 0800 Alt ~cccc.eml", "Posteingang/2026-01-01 1200 Hallo ~aaaa.eml"], empty.Files);
        Assert.Equal("seen", empty.Tags["Posteingang/2026-01-01 1200 Hallo ~aaaa.eml"]);
        Assert.Equal("flagged", empty.Tags["Archiv/2025/2025-06-01 0800 Alt ~cccc.eml"]);
        Assert.Equal(At(-300_000), empty.Get("Archiv/2025/2025-06-01 0800 Alt ~cccc.eml")!.Modified);
        Assert.DoesNotContain(empty.Files, path => path.Contains(MailboxIndexStorage.IndexName, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Two_mailboxes_with_the_same_message_of_different_size_are_in_step_and_the_target_gets_the_flags()
    {
        var oldBox = Mailbox("quelle");
        var newBox = Mailbox("ziel");
        const string message = "Posteingang/2026-01-01 1200 Hallo ~aaaa.eml";
        PutMessage(oldBox, message, "Subject: Hallo\r\n\r\nText", At(1), "seen");
        PutMessage(newBox, message, "Subject: Hallo\n\nText", At(1));
        PutMessage(oldBox, "Posteingang/2026-01-02 0900 Neu ~dddd.eml", "Subject: Neu\r\n\r\nText", At(2), "flagged");

        var run = await RunAsync(MemoryJob(SyncMode.Backup));

        Assert.Equal((RunOutcome.Success, 1L, 0L), (run.Outcome, run.FilesCopied, run.Conflicts));
        Assert.Equal("seen", newBox.Tags[message]);
        Assert.Equal("flagged", newBox.Tags["Posteingang/2026-01-02 0900 Neu ~dddd.eml"]);
        Assert.Equal("Subject: Hallo\n\nText", newBox.Read(message));
        Assert.Empty(newBox.Trash);
    }

    [Fact]
    public async Task Two_way_merges_the_flags_of_both_mailboxes_without_conflicts()
    {
        var left = Mailbox("quelle");
        var right = Mailbox("ziel");
        const string message = "Posteingang/2026-01-01 1200 Hallo ~aaaa.eml";
        PutMessage(left, message, "Subject: Hallo\r\n\r\nText", At(1));
        var job = MemoryJob(SyncMode.TwoWay);
        await RunAsync(job);
        Assert.Equal("", right.Tags[message]);

        left.Tags[message] = "seen";
        right.Tags[message] = "flagged";
        var merged = await RunAsync(job);
        Assert.Equal((RunOutcome.Success, 0L), (merged.Outcome, merged.Conflicts));
        Assert.Equal("flagged;seen", left.Tags[message]);
        Assert.Equal("flagged;seen", right.Tags[message]);

        left.Tags[message] = "flagged";
        await RunAsync(job);
        Assert.Equal("flagged", right.Tags[message]);

        left.Tags[message] = "seen";
        right.Tags[message] = "seen";
        await RunAsync(job); // both changed alike: only the state follows
        right.Tags[message] = "";
        await RunAsync(job);
        Assert.Equal("", left.Tags[message]);
    }

    [Fact]
    public async Task A_mirror_into_a_mailbox_deletes_into_its_trash_and_keeps_no_versions_there()
    {
        var files = Drive("quelle");
        var mailbox = Mailbox("ziel");
        files.Put("Posteingang/2026-01-01 1200 Hallo ~aaaa.eml", "Subject: Hallo\r\n\r\nText", At(1));
        PutMessage(mailbox, "Posteingang/2026-01-03 1000 Weg ~eeee.eml", "Subject: Weg\r\n\r\nText", At(3));
        var job = MemoryJob(SyncMode.Mirror, options => options with { KeepVersions = true, SafetyDeletePercent = 0 });

        var run = await RunAsync(job);

        Assert.Equal(RunOutcome.Success, run.Outcome);
        Assert.Equal(["Posteingang/2026-01-01 1200 Hallo ~aaaa.eml"], mailbox.Files);
        Assert.Equal(["Posteingang/2026-01-03 1000 Weg ~eeee.eml"], mailbox.Trash);
        Assert.DoesNotContain(mailbox.Files, path => path.StartsWith(".thixsync", StringComparison.Ordinal));
        Assert.Contains(Entries(run), entry => entry.Action == PlanAction.DeleteOnTarget && entry.Message.Contains("Papierkorb", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_message_moved_to_another_folder_of_the_mailbox_moves_in_the_backup_with_its_flags()
    {
        var mailbox = Mailbox("quelle");
        var files = Drive("ziel");
        PutMessage(mailbox, "Posteingang/2026-01-01 1200 Hallo ~aaaa.eml", "Subject: Hallo\r\n\r\nText", At(1), "seen");
        var job = MemoryJob(SyncMode.Mirror, options => options with { SafetyDeletePercent = 0 });
        await RunAsync(job);

        mailbox.Rename("Posteingang/2026-01-01 1200 Hallo ~aaaa.eml", "Archiv/2026-01-01 1200 Hallo ~aaaa.eml");
        mailbox.Tags["Archiv/2026-01-01 1200 Hallo ~aaaa.eml"] = "seen";
        files.ClearOperations();
        var run = await RunAsync(job);

        Assert.Equal((RunOutcome.Success, 1L, 0L), (run.Outcome, run.FilesMoved, run.FilesCopied));
        Assert.True(files.Exists("Archiv/2026-01-01 1200 Hallo ~aaaa.eml"));
        Assert.Equal("seen", Index(files, "Archiv")["2026-01-01 1200 Hallo ~aaaa.eml"].Tags);
        Assert.DoesNotContain("2026-01-01 1200 Hallo ~aaaa.eml", Index(files, "Posteingang").Keys);
    }

    [Theory]
    [InlineData("seen", "", "", "", true, "seen")]
    [InlineData("seen", "", "flagged", "", true, "flagged;seen")]
    [InlineData("", "seen", "seen", "seen", true, "")]
    [InlineData("seen", "seen", "", "seen", true, "")]
    [InlineData("seen", "", "seen;flagged", "", false, "flagged;seen")]
    [InlineData("label:Rechnungen;seen", "seen", "seen", "seen", true, "label:Rechnungen;seen")]
    public void Tags_merge_three_ways(string source, string sourceBase, string target, string targetBase, bool hasBase, string expected)
    {
        var merged = ItemTags.Merge(source, hasBase ? sourceBase : null, target, hasBase ? targetBase : null, hasBase);

        Assert.Equal(expected, merged);
    }

    [Fact]
    public void Tags_are_written_one_way()
    {
        Assert.Equal("answered;flagged;label:Büro", ItemTags.Normalize(" Flagged;label:Büro;;answered;flagged "));
        Assert.True(ItemTags.AreEqual(null, ""));
        Assert.True(ItemTags.Has("seen;flagged", ItemTags.Flagged));
    }

    [Fact]
    public void A_state_of_the_first_schema_gets_the_columns_of_the_tags()
    {
        var jobId = Guid.NewGuid();
        Directory.CreateDirectory(AppPaths.StateDirectory);
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={JobStateStore.FileOf(jobId)};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA user_version = 1;
                CREATE TABLE Entry (Id INTEGER PRIMARY KEY, PairIndex INTEGER NOT NULL, Path TEXT NOT NULL, IsFolder INTEGER NOT NULL,
                    SourceSize INTEGER NOT NULL, SourceModified INTEGER NOT NULL, SourceHash TEXT, TargetSize INTEGER NOT NULL,
                    TargetModified INTEGER NOT NULL, TargetHash TEXT, UNIQUE (PairIndex, Path));
                INSERT INTO Entry (PairIndex, Path, IsFolder, SourceSize, SourceModified, TargetSize, TargetModified) VALUES (0, 'a.txt', 0, 1, 0, 1, 0);
                """;
            command.ExecuteNonQuery();
        }

        using var store = JobStateStore.Open(jobId);
        var old = Assert.Single(store.LoadRows(0));
        Assert.Null(old.SourceTags);
        store.Save([old with { SourceTags = "seen", TargetTags = "seen" }], []);
        Assert.Equal("seen", Assert.Single(store.LoadRows(0)).TargetTags);
    }
}
