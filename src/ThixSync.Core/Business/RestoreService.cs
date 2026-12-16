using System.Collections.Concurrent;
using System.Globalization;
using ThixSync.Core.Business.Engine;
using ThixSync.Core.Infrastructure;
using ThixSync.Core.Models;
using ThixSync.Core.Storage;

namespace ThixSync.Core.Business;

/// <summary>
/// Restoring from a backup (docs/MAIL.md, section 7), for every job that has one: a job of mode Backup, or one that keeps versions.
/// The backup side is the target of the job; what it has now and the versions in <c>.thixsync/versions/&lt;run&gt;/</c> are listed,
/// chosen files and folders (as they are now, or as a version) go back to the original place (the source of the job, the folder of
/// each pair) or to another connection and folder. A file that is there already is never overwritten without asking
/// (<see cref="RestoreExisting"/>). A mailbox on either side brings the flags along (<see cref="MailboxIndexStorage"/>). Every
/// restore is a run of the job in the protocol (<see cref="RunTrigger.Restore"/>).
/// </summary>
public static class RestoreService
{
    private const string VersionsRoot = ".thixsync/versions";
    private const string StampFormat = "yyyyMMdd-HHmmss";
    private const int MaxAttempts = 3;

    /// <summary>Whether a job has something to restore from: a Backup, or kept versions.</summary>
    public static bool CanRestore(SyncJob job) => job.Mode == SyncMode.Backup || job.Options.KeepVersions;

    /// <summary>Everything of the backup side of a job (every pair), with the kept versions of each file, folders first.</summary>
    public static async Task<IReadOnlyList<RestoreItem>> ListAsync(Guid jobId, CancellationToken cancellationToken)
    {
        var job = JobService.Get(jobId);
        EnsureRestorable(job);
        var backup = ConnectionService.Get(job.TargetConnectionId);
        AccessPolicy.EnsureConnectionKindAllowed(backup.Kind);
        var items = new List<RestoreItem>();
        for (var index = 0; index < job.Pairs.Count; index++)
        {
            await using var storage = ConnectionService.Open(backup, job.Pairs[index].TargetPath);
            await storage.ConnectAsync(createRoot: false, cancellationToken);
            items.AddRange(await ListPairAsync(storage, index, cancellationToken));
        }

        return items;
    }

    /// <summary>
    /// Restores (or, with <see cref="RestoreRequest.PreviewOnly"/>, only tells what it would restore). Throws BusinessException for
    /// a wrong request (nothing chosen, the job running, a destination that is not usable); problems with single files end up in
    /// the steps and the protocol, problems with a whole side make the run Failed.
    /// </summary>
    public static async Task<RestoreResult> RestoreAsync(RestoreRequest request, IProgress<(int Done, int Total)>? progress, CancellationToken cancellationToken)
    {
        var job = JobService.Get(request.JobId);
        EnsureRestorable(job);
        if (request.Items.Count == 0)
        {
            throw new BusinessException(T("Bitte wählen, was wiederhergestellt werden soll.", "Please choose what to restore."), nameof(RestoreRequest.Items));
        }

        if (JobRunner.IsRunning(job.Id))
        {
            throw new BusinessException(T("Der Auftrag läuft gerade – bitte warten, bis er fertig ist.", "The job is running – please wait until it has finished."));
        }

        var backup = ConnectionService.Get(job.TargetConnectionId);
        var destination = request.TargetConnectionId is { } otherId
            ? ConnectionService.Find(otherId) ?? throw new BusinessException(T("Bitte wählen, wohin wiederhergestellt wird.", "Please choose where to restore to."), nameof(RestoreRequest.TargetConnectionId))
            : ConnectionService.Get(job.SourceConnectionId);
        AccessPolicy.EnsureConnectionKindAllowed(backup.Kind);
        AccessPolicy.EnsureConnectionKindAllowed(destination.Kind);
        if (request.TargetConnectionId is not null && destination.Kind == ConnectionKind.Local && !Path.IsPathFullyQualified(request.TargetFolder))
        {
            throw new BusinessException(T("Bitte einen vollständigen Ordner dieses Computers angeben.", "Please enter a full folder of this computer."), nameof(RestoreRequest.TargetFolder));
        }

        var started = AppClock.UtcNow;
        var run = new SyncRun
        {
            JobId = job.Id,
            JobName = job.Name,
            Trigger = request.Trigger,
            Outcome = RunOutcome.Running,
            StartedAt = started,
            DeviceName = AppInfo.MachineName,
        };
        if (!request.PreviewOnly)
        {
            SyncStore.SaveRun(run);
            ProtocolService.Notify(run);
        }

        var log = new RunLog(run.Id);
        var steps = new ConcurrentQueue<RestoreStep>();
        long copied = 0, bytes = 0, errors = 0, skipped = 0;
        var outcome = RunOutcome.Success;
        var summary = "";
        try
        {
            foreach (var pairGroup in request.Items.GroupBy(item => item.PairIndex).OrderBy(group => group.Key))
            {
                if (pairGroup.Key < 0 || pairGroup.Key >= job.Pairs.Count)
                {
                    throw new BusinessException(T("Diesen Ordner gibt es in dem Auftrag nicht mehr.", "This folder no longer exists in the job."), nameof(RestoreRequest.Items));
                }

                var pair = job.Pairs[pairGroup.Key];
                await using var from = ConnectionService.Open(backup, pair.TargetPath);
                IStorage to = ConnectionService.Open(destination, request.TargetConnectionId is null ? pair.SourcePath : request.TargetFolder);
                IStorage source = from;
                if (to is IItemTags && from is not IItemTags)
                {
                    source = MailboxIndexStorage.Wrap(from);
                }
                else if (from is IItemTags && to is not IItemTags)
                {
                    to = MailboxIndexStorage.Wrap(to);
                }

                await using (to)
                {
                    await source.ConnectAsync(createRoot: false, cancellationToken);
                    await to.ConnectAsync(createRoot: true, cancellationToken);
                    var listing = await ListRawAsync(source, cancellationToken);
                    var files = Expand(pairGroup, listing, includeIndexes: to is not IItemTags);
                    var done = 0;
                    var parallelism = Math.Clamp(Math.Min(source.Capabilities.MaxParallelism, to.Capabilities.MaxParallelism), 1, 8);
                    await Parallel.ForEachAsync(files, new ParallelOptions { MaxDegreeOfParallelism = parallelism, CancellationToken = cancellationToken },
                        async (file, token) =>
                        {
                            var step = await RestoreFileAsync(source, to, pairGroup.Key, file.From, file.To, request, started, token);
                            steps.Enqueue(step);
                            // the texts are properties (German or English): compared with the same pair, no switch with constants
                            if (step.What == Restored || step.What == WouldRestore || step.What == RestoredBeside || step.What == Replaced)
                            {
                                Interlocked.Increment(ref copied);
                                Interlocked.Add(ref bytes, step.Size);
                                log.Info(PlanAction.CopyToSource, step.To, step.Size, step.What);
                            }
                            else if (step.What == Present)
                            {
                                Interlocked.Increment(ref skipped);
                                log.Info(null, step.To, 0, step.What);
                            }
                            else
                            {
                                Interlocked.Increment(ref errors);
                                log.Error(PlanAction.CopyToSource, step.To, step.What);
                            }

                            progress?.Report((Interlocked.Increment(ref done), files.Count));
                        });
                }
            }

            outcome = request.PreviewOnly ? RunOutcome.Analysed : errors > 0 || skipped > 0 ? RunOutcome.Warnings : RunOutcome.Success;
            summary = Summary(request.PreviewOnly, copied, skipped, errors);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            outcome = RunOutcome.Cancelled;
            summary = F("Abgebrochen – {0} wiederhergestellt.", "Cancelled – {0} restored.", Format.Files(copied));
        }
        catch (StorageException exception)
        {
            outcome = RunOutcome.Failed;
            summary = F("Fehlgeschlagen: {0}", "Failed: {0}", exception.Message);
            log.Error(null, "", exception.Message);
        }

        run = run with
        {
            Outcome = outcome,
            FinishedAt = AppClock.UtcNow,
            FilesCopied = copied,
            BytesCopied = bytes,
            Errors = errors,
            Summary = summary,
        };
        if (!request.PreviewOnly)
        {
            log.Info(null, "", 0, summary);
            log.Flush();
            SyncStore.SaveRun(run);
            ProtocolService.Notify(run);
        }

        return new RestoreResult(run, [.. steps.OrderBy(step => step.PairIndex).ThenBy(step => step.To, StringComparer.Ordinal)]);
    }

    // ---- What a step did ---------------------------------------------------------------------------------------------

    public static string Restored => T("Wiederhergestellt", "Restored");
    public static string WouldRestore => T("Wird wiederhergestellt", "Will be restored");
    public static string RestoredBeside => T("Daneben wiederhergestellt", "Restored beside it");
    public static string Replaced => T("Ersetzt (das Vorhandene als Version aufbewahrt)", "Replaced (the existing one kept as a version)");
    public static string Present => T("Schon vorhanden – übersprungen", "Already there – skipped");

    // ---- Listing -----------------------------------------------------------------------------------------------------

    private static void EnsureRestorable(SyncJob job)
    {
        if (!CanRestore(job))
        {
            throw new BusinessException(T("Dieser Auftrag hat keine Sicherung: er ist kein Backup und behält keine Versionen.", "This job has no backup: it is not a backup and keeps no versions."));
        }
    }

    private static async Task<List<StorageEntry>> ListRawAsync(IStorage storage, CancellationToken cancellationToken)
    {
        var entries = new List<StorageEntry>();
        await foreach (var entry in storage.ListAsync("", null, cancellationToken))
        {
            entries.Add(entry with { Path = StoragePath.Normalize(entry.Path) });
        }

        return entries;
    }

    private static async Task<List<RestoreItem>> ListPairAsync(IStorage storage, int pairIndex, CancellationToken cancellationToken)
    {
        var entries = await ListRawAsync(storage, cancellationToken);
        var current = new Dictionary<string, StorageEntry>(StringComparer.OrdinalIgnoreCase);
        var versions = new Dictionary<string, List<RestoreVersion>>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
        {
            if (VersionOf(entry) is ({ } stamp, var takenAt, { } original))
            {
                if (!entry.IsFolder)
                {
                    if (!versions.TryGetValue(original, out var list))
                    {
                        versions[original] = list = [];
                    }

                    list.Add(new RestoreVersion(stamp, takenAt, entry.Path, entry.Size, entry.Modified));
                }

                continue;
            }

            if (!IsHidden(entry.Path))
            {
                current[entry.Path] = entry;
            }
        }

        var items = new Dictionary<string, RestoreItem>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, entry) in current)
        {
            items[path] = new RestoreItem(pairIndex, path, entry.IsFolder, entry.IsFolder ? 0 : entry.Size, entry.Modified)
            {
                Versions = versions.TryGetValue(path, out var kept) ? [.. kept.OrderByDescending(version => version.Stamp, StringComparer.Ordinal)] : [],
            };
        }

        foreach (var (path, kept) in versions.Where(pair => !current.ContainsKey(pair.Key)))
        {
            items[path] = new RestoreItem(pairIndex, path, false, 0, default, Exists: false) { Versions = [.. kept.OrderByDescending(version => version.Stamp, StringComparer.Ordinal)] };
        }

        foreach (var path in items.Keys.ToList())
        {
            for (var parent = StoragePath.ParentOf(path); parent.Length > 0; parent = StoragePath.ParentOf(parent))
            {
                items.TryAdd(parent, new RestoreItem(pairIndex, parent, true, 0, default, Exists: current.ContainsKey(parent)));
            }
        }

        return [.. items.Values.OrderBy(item => item.Path, StringComparer.CurrentCultureIgnoreCase)];
    }

    /// <summary>".thixsync/versions/20261210-143200/Fotos/a.jpg" → (stamp, its time, "Fotos/a.jpg"); null for anything else.</summary>
    private static (string Stamp, DateTimeOffset TakenAt, string Original)? VersionOf(StorageEntry entry)
    {
        if (entry.Path.Length <= VersionsRoot.Length + 1 || !StoragePath.IsInside(entry.Path, VersionsRoot, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = entry.Path[(VersionsRoot.Length + 1)..];
        var slash = rest.IndexOf('/');
        if (slash <= 0)
        {
            return null;
        }

        var stamp = rest[..slash];
        if (!DateTime.TryParseExact(stamp.Length >= StampFormat.Length ? stamp[..StampFormat.Length] : stamp, StampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal, out var local))
        {
            return null;
        }

        return (stamp, new DateTimeOffset(local), rest[(slash + 1)..]);
    }

    /// <summary>What the page never shows: the engine's own folder and the mailbox indexes.</summary>
    private static bool IsHidden(string path) =>
        StoragePath.IsInside(path, ".thixsync", StringComparison.OrdinalIgnoreCase) || string.Equals(path, ".thixsync", StringComparison.OrdinalIgnoreCase)
        || string.Equals(StoragePath.NameOf(path), MailboxIndexStorage.IndexName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The files a selection means: a file (now or one version), or everything below a folder (now, or of one version).</summary>
    private static List<(string From, string To)> Expand(IEnumerable<RestoreSelection> selections, List<StorageEntry> listing, bool includeIndexes)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); // to → from
        foreach (var selection in selections)
        {
            var path = StoragePath.Normalize(selection.Path);
            bool Below(string candidate) => path.Length == 0 || string.Equals(candidate, path, StringComparison.OrdinalIgnoreCase)
                || StoragePath.IsInside(candidate, path, StringComparison.OrdinalIgnoreCase);

            foreach (var entry in listing.Where(entry => !entry.IsFolder))
            {
                if (selection.Stamp is { } stamp)
                {
                    if (VersionOf(entry) is ({ } entryStamp, _, { } original) && entryStamp == stamp && Below(original))
                    {
                        files[original] = entry.Path;
                    }

                    continue;
                }

                var isIndex = string.Equals(StoragePath.NameOf(entry.Path), MailboxIndexStorage.IndexName, StringComparison.OrdinalIgnoreCase);
                if (VersionOf(entry) is null && Below(entry.Path) && (!IsHidden(entry.Path) || (includeIndexes && isIndex && !entry.Path.StartsWith(".thixsync", StringComparison.OrdinalIgnoreCase))))
                {
                    files[entry.Path] = entry.Path;
                }
            }
        }

        return [.. files.Select(pair => (pair.Value, pair.Key))];
    }

    // ---- One file ----------------------------------------------------------------------------------------------------

    private static async Task<RestoreStep> RestoreFileAsync(IStorage from, IStorage to, int pairIndex, string fromPath, string toPath, RestoreRequest request,
        DateTimeOffset started, CancellationToken cancellationToken)
    {
        try
        {
            var source = await from.GetAsync(fromPath, cancellationToken)
                ?? throw new StorageException(StorageErrorKind.NotFound, T("Die Datei ist in der Sicherung nicht mehr da.", "The file is no longer in the backup."));
            var what = request.PreviewOnly ? WouldRestore : Restored;
            if (await to.GetAsync(toPath, cancellationToken) is { IsFolder: false })
            {
                switch (request.Existing)
                {
                    case RestoreExisting.Skip:
                        return new RestoreStep(pairIndex, fromPath, toPath, 0, Present);
                    case RestoreExisting.KeepBoth:
                        toPath = await FreeBesideAsync(to, toPath, started, cancellationToken);
                        what = request.PreviewOnly ? WouldRestore : RestoredBeside;
                        break;
                    case RestoreExisting.Replace:
                        if (!request.PreviewOnly)
                        {
                            await KeepAsVersionAsync(to, toPath, started, cancellationToken);
                        }

                        what = request.PreviewOnly ? WouldRestore : Replaced;
                        break;
                }
            }

            if (request.PreviewOnly)
            {
                return new RestoreStep(pairIndex, fromPath, toPath, source.Size, what);
            }

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await using var input = await from.OpenReadAsync(fromPath, cancellationToken);
                    if (to is IItemTags tagged)
                    {
                        await tagged.WriteAsync(toPath, input, source.Size, source.Modified, source.Tags, null, cancellationToken);
                    }
                    else
                    {
                        await to.WriteAsync(toPath, input, source.Size, source.Modified, null, cancellationToken);
                    }

                    return new RestoreStep(pairIndex, fromPath, toPath, source.Size, what);
                }
                catch (StorageException exception) when (exception.IsRetryable && attempt < MaxAttempts)
                {
                    source = await from.GetAsync(fromPath, cancellationToken) ?? throw new StorageException(StorageErrorKind.NotFound, T("Die Datei ist in der Sicherung nicht mehr da.", "The file is no longer in the backup."));
                }
            }
        }
        catch (StorageException exception) when (!exception.StopsRun)
        {
            return new RestoreStep(pairIndex, fromPath, toPath, 0, F("Fehler: {0}", "Error: {0}", exception.Message));
        }
    }

    /// <summary>"name (wiederhergestellt 2026-12-10).ext", with a number when that is taken too.</summary>
    private static async Task<string> FreeBesideAsync(IStorage storage, string path, DateTimeOffset started, CancellationToken cancellationToken)
    {
        var parent = StoragePath.ParentOf(path);
        var name = StoragePath.NameOf(path);
        var dot = name.LastIndexOf('.');
        var (stem, extension) = dot > 0 ? (name[..dot], name[dot..]) : (name, "");
        var day = started.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        for (var number = 1; ; number++)
        {
            var label = number == 1 ? $"{stem} (wiederhergestellt {day}){extension}" : $"{stem} (wiederhergestellt {day} {number}){extension}";
            var candidate = parent.Length == 0 ? label : $"{parent}/{label}";
            if (await storage.GetAsync(candidate, cancellationToken) is null)
            {
                return candidate;
            }
        }
    }

    /// <summary>The file that is replaced goes into the versions of its side (a mailbox keeps it in its trash by itself).</summary>
    private static async Task KeepAsVersionAsync(IStorage storage, string path, DateTimeOffset started, CancellationToken cancellationToken)
    {
        if (storage.Capabilities.Has(StorageFeatures.OwnTrash) || AccessPolicy.IsDeleteDisabled && !storage.Capabilities.Has(StorageFeatures.Move))
        {
            return;
        }

        var stamp = started.ToLocalTime().ToString(StampFormat, CultureInfo.InvariantCulture);
        var versionPath = $"{VersionsRoot}/{stamp}/{path}";
        if (storage.Capabilities.Has(StorageFeatures.Move))
        {
            await storage.MoveAsync(path, versionPath, cancellationToken);
            return;
        }

        var existing = await storage.GetAsync(path, cancellationToken);
        if (existing is not { IsFolder: false } file)
        {
            return;
        }

        await using var input = await storage.OpenReadAsync(path, cancellationToken);
        await storage.WriteAsync(versionPath, input, file.Size, file.Modified, null, cancellationToken);
    }

    private static string Summary(bool preview, long copied, long skipped, long errors)
    {
        var text = preview ? F("{0} würden wiederhergestellt", "{0} would be restored", Format.Files(copied)) : F("{0} wiederhergestellt", "{0} restored", Format.Files(copied));
        if (skipped > 0)
        {
            text += F(", {0} schon vorhanden", ", {0} already there", Format.Files(skipped));
        }

        if (errors > 0)
        {
            text += F(", {0} mit Fehlern", ", {0} with errors", Format.Files(errors));
        }

        return text + ".";
    }
}
