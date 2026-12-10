using ThixSync.Core.Business;
using ThixSync.Core.Infrastructure;
using ThixSync.Core.Models;
using ThixSync.Core.Storage;

namespace ThixSync.Tests;

/// <summary>
/// Restoring from a backup (<see cref="RestoreService"/>): the listing with versions and deleted files, putting back to the original
/// place and elsewhere, files that are there already (skip, beside, replace), a version of a run, the preview, the protocol – and
/// messages of a mailbox with their flags.
/// </summary>
public sealed class RestoreTests : EngineTestBase
{
    private static async Task<SyncJob> BackedUpAsync()
    {
        var source = Drive("quelle");
        Drive("ziel");
        source.Put("Briefe/a.txt", "a eins", At(1));
        source.Put("Briefe/b.txt", "b", At(2));
        source.Put("c.txt", "c", At(3));
        var job = MemoryJob(SyncMode.Mirror, options => options with { KeepVersions = true, KeepVersionsDays = 0, KeepVersionsCount = 0, SafetyDeletePercent = 0 });
        AppClock.Pin(At(10));
        await RunAsync(job);
        source.Put("Briefe/a.txt", "a zwei", At(20));
        source.Remove("c.txt");
        AppClock.Pin(At(30));
        await RunAsync(job);
        AppClock.Pin(null);
        return job;
    }

    [Fact]
    public async Task The_backup_is_listed_with_its_versions_and_what_was_deleted()
    {
        var job = await BackedUpAsync();

        var items = await RestoreService.ListAsync(job.Id, CancellationToken.None);

        Assert.Equal(["Briefe", "Briefe/a.txt", "Briefe/b.txt", "c.txt"], items.Select(item => item.Path));
        var a = items.Single(item => item.Path == "Briefe/a.txt");
        Assert.True(a.Exists);
        var version = Assert.Single(a.Versions);
        Assert.Equal(At(30).ToLocalTime().ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture), version.Stamp);
        Assert.Equal(At(1), version.Modified);
        var c = items.Single(item => item.Path == "c.txt");
        Assert.False(c.Exists);
        Assert.Single(c.Versions);
        Assert.True(items.Single(item => item.Path == "Briefe").IsFolder);
    }

    [Fact]
    public async Task Files_go_back_to_the_original_place_and_nothing_is_overwritten_without_asking()
    {
        var job = await BackedUpAsync();
        var source = MemoryProvider.Drives["quelle"];
        source.Remove("Briefe/b.txt");
        source.Put("Briefe/a.txt", "a drei – neuer als die Sicherung", At(40));
        var items = await RestoreService.ListAsync(job.Id, CancellationToken.None);
        var stamp = items.Single(item => item.Path == "c.txt").Versions[0].Stamp;

        var result = await RestoreService.RestoreAsync(new RestoreRequest
        {
            JobId = job.Id,
            Items = [new RestoreSelection(0, "Briefe"), new RestoreSelection(0, "c.txt", stamp)],
        }, null, CancellationToken.None);

        Assert.Equal(RunOutcome.Warnings, result.Run.Outcome);
        Assert.Equal(2, result.Run.FilesCopied);
        Assert.Equal("b", source.Read("Briefe/b.txt"));
        Assert.Equal("c", source.Read("c.txt"));
        Assert.Equal(At(3), source.Get("c.txt")!.Modified);
        Assert.Equal("a drei – neuer als die Sicherung", source.Read("Briefe/a.txt"));
        Assert.Equal(RestoreService.Present, result.Steps.Single(step => step.To == "Briefe/a.txt").What);
        var run = ProtocolService.Find(result.Run.Id);
        Assert.Equal((RunTrigger.Restore, job.Id), (run!.Trigger, run.JobId));
        Assert.Contains(Entries(run), entry => entry.Path == "c.txt" && entry.Message == RestoreService.Restored);

        var beside = await RestoreService.RestoreAsync(new RestoreRequest { JobId = job.Id, Items = [new RestoreSelection(0, "Briefe/a.txt")], Existing = RestoreExisting.KeepBoth },
            null, CancellationToken.None);
        var day = DateTimeOffset.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal($"Briefe/a (wiederhergestellt {day}).txt", Assert.Single(beside.Steps).To);
        Assert.Equal("a zwei", source.Read($"Briefe/a (wiederhergestellt {day}).txt"));

        var replaced = await RestoreService.RestoreAsync(new RestoreRequest { JobId = job.Id, Items = [new RestoreSelection(0, "Briefe/a.txt")], Existing = RestoreExisting.Replace },
            null, CancellationToken.None);
        Assert.Equal(RestoreService.Replaced, Assert.Single(replaced.Steps).What);
        Assert.Equal("a zwei", source.Read("Briefe/a.txt"));
        Assert.Contains(source.Files, path => path.StartsWith(".thixsync/versions/", StringComparison.Ordinal) && path.EndsWith("/Briefe/a.txt", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_restore_goes_elsewhere_and_a_preview_writes_nothing()
    {
        var job = await BackedUpAsync();
        var elsewhere = Drive("anderswo");
        var connection = MemoryConnection("anderswo");
        var runsBefore = ProtocolService.Query(null, RunFilterKind.All, RunSort.Newest, job.Id, 0).TotalCount;

        var preview = await RestoreService.RestoreAsync(new RestoreRequest
        {
            JobId = job.Id, Items = [new RestoreSelection(0, "")], TargetConnectionId = connection.Id, TargetFolder = "Zurück", PreviewOnly = true,
        }, null, CancellationToken.None);

        Assert.Equal(RunOutcome.Analysed, preview.Run.Outcome);
        Assert.Equal(["Briefe/a.txt", "Briefe/b.txt"], preview.Steps.Select(step => step.To));
        Assert.All(preview.Steps, step => Assert.Equal(RestoreService.WouldRestore, step.What));
        Assert.Empty(elsewhere.Files);
        Assert.Equal(runsBefore, ProtocolService.Query(null, RunFilterKind.All, RunSort.Newest, job.Id, 0).TotalCount);

        var progress = new System.Collections.Concurrent.ConcurrentQueue<(int, int)>();
        var done = await RestoreService.RestoreAsync(new RestoreRequest
        {
            JobId = job.Id, Items = [new RestoreSelection(0, "")], TargetConnectionId = connection.Id, TargetFolder = "Zurück",
        }, new Reports(progress), CancellationToken.None);

        Assert.Equal(RunOutcome.Success, done.Run.Outcome);
        Assert.Equal(["Zurück/Briefe/a.txt", "Zurück/Briefe/b.txt"], elsewhere.Files);
        Assert.Equal([(1, 2), (2, 2)], progress.Order());
    }

    [Fact]
    public async Task Nothing_chosen_a_running_job_and_a_job_without_backup_are_refused()
    {
        var job = await BackedUpAsync();
        Assert.Equal(nameof(RestoreRequest.Items), (await Assert.ThrowsAsync<BusinessException>(() =>
            RestoreService.RestoreAsync(new RestoreRequest { JobId = job.Id }, null, CancellationToken.None))).Field);

        var twoWay = MemoryJob(SyncMode.TwoWay, name: "Ohne Versionen");
        Assert.False(RestoreService.CanRestore(twoWay));
        await Assert.ThrowsAsync<BusinessException>(() => RestoreService.ListAsync(twoWay.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Messages_come_back_into_a_mailbox_with_their_flags()
    {
        var mailbox = Drive("quelle", StorageFeatures.SetModifiedTime | StorageFeatures.Move | StorageFeatures.RealFolders | StorageFeatures.ImmutableFiles | StorageFeatures.OwnTrash);
        mailbox.IsMailbox = true;
        Drive("ziel");
        mailbox.Put("Posteingang/2026-01-01 1200 Hallo ~aaaa.eml", "Subject: Hallo\r\n\r\nText", At(1));
        mailbox.Tags["Posteingang/2026-01-01 1200 Hallo ~aaaa.eml"] = "flagged;seen";
        var job = MemoryJob(SyncMode.Backup);
        await RunAsync(job);
        mailbox.Remove("Posteingang/2026-01-01 1200 Hallo ~aaaa.eml");
        mailbox.Tags.Clear();

        var items = await RestoreService.ListAsync(job.Id, CancellationToken.None);
        var result = await RestoreService.RestoreAsync(new RestoreRequest { JobId = job.Id, Items = [new RestoreSelection(0, "Posteingang")] }, null, CancellationToken.None);

        Assert.DoesNotContain(items, item => item.Name == MailboxIndexStorage.IndexName);
        Assert.Equal((RunOutcome.Success, 1L), (result.Run.Outcome, result.Run.FilesCopied));
        Assert.Equal(["Posteingang/2026-01-01 1200 Hallo ~aaaa.eml"], mailbox.Files);
        Assert.Equal("flagged;seen", mailbox.Tags["Posteingang/2026-01-01 1200 Hallo ~aaaa.eml"]);
        Assert.Equal(At(1), mailbox.Get("Posteingang/2026-01-01 1200 Hallo ~aaaa.eml")!.Modified);
    }

    [Fact]
    public async Task The_command_line_previews_and_restores()
    {
        var job = await BackedUpAsync();
        var source = MemoryProvider.Drives["quelle"];
        source.Remove("Briefe/b.txt");
        var output = new StringWriter();
        var host = new ThixSync.Cli.CliHost { Out = output, Error = new StringWriter() };

        Assert.Equal(0, await ThixSync.Cli.CliApp.RunAsync(["restore", job.Name, "Briefe/b.txt", "--preview"], host));
        Assert.Contains(RestoreService.WouldRestore, output.ToString(), StringComparison.Ordinal);
        Assert.False(source.Exists("Briefe/b.txt"));

        Assert.Equal(1, await ThixSync.Cli.CliApp.RunAsync(["restore", job.Name, "Briefe"], host));
        Assert.Equal("b", source.Read("Briefe/b.txt"));
        Assert.Contains("1 Datei wiederhergestellt, 1 Datei schon vorhanden.", output.ToString(), StringComparison.Ordinal);
        Assert.Equal(3, await ThixSync.Cli.CliApp.RunAsync(["restore", job.Name, "--existing", "alles"], host));
    }
}

/// <summary>Progress taken at once, on the thread that reports it (no synchronisation context).</summary>
internal sealed class Reports(System.Collections.Concurrent.ConcurrentQueue<(int, int)> queue) : IProgress<(int Done, int Total)>
{
    public void Report((int Done, int Total) value) => queue.Enqueue(value);
}
