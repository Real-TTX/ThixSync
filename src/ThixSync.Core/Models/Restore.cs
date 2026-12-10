namespace ThixSync.Core.Models;

/// <summary>What happens when a file to restore is at its destination already. The numbers are stored: never change one.</summary>
public enum RestoreExisting
{
    /// <summary>It stays; the file of the backup is not put back (the default: nothing is overwritten without asking).</summary>
    Skip = 0,

    /// <summary>The file of the backup is put next to it: "name (wiederhergestellt 2026-12-10).ext".</summary>
    KeepBoth = 1,

    /// <summary>It is replaced; the replaced one goes into the versions there (or the trash of a mailbox).</summary>
    Replace = 2,
}

/// <summary>A file or folder of the backup side of a job (the page Wiederherstellen), with its kept versions.</summary>
/// <param name="PairIndex">The folder pair it belongs to.</param>
/// <param name="Path">Its path in the pair ('/').</param>
/// <param name="IsFolder">A folder (restoring it restores what is in it).</param>
/// <param name="Size">The size of the current file (0 for a folder, or when only versions are left).</param>
/// <param name="Modified">The time of the current file.</param>
/// <param name="Exists">The backup has the file now (false: only kept versions are left – it was deleted).</param>
public sealed record RestoreItem(int PairIndex, string Path, bool IsFolder, long Size, DateTimeOffset Modified, bool Exists = true)
{
    /// <summary>The kept versions, newest first.</summary>
    public IReadOnlyList<RestoreVersion> Versions { get; init; } = [];

    public string Name => Path.Contains('/') ? Path[(Path.LastIndexOf('/') + 1)..] : Path;
}

/// <summary>One kept version of a file: the run it was taken in (its stamp, <c>yyyyMMdd-HHmmss</c>) and where it lies.</summary>
public sealed record RestoreVersion(string Stamp, DateTimeOffset TakenAt, string VersionPath, long Size, DateTimeOffset Modified);

/// <summary>A choice of the page: a file or a folder of a pair, as it is now or as one version (stamp).</summary>
public sealed record RestoreSelection(int PairIndex, string Path, string? Stamp = null);

/// <summary>What to restore, where to, and what to do with files that are there.</summary>
public sealed record RestoreRequest
{
    public Guid JobId { get; init; }

    public IReadOnlyList<RestoreSelection> Items { get; init; } = [];

    /// <summary>Another connection to restore into (null: the original place – the source of the job, the folder of each pair).</summary>
    public Guid? TargetConnectionId { get; init; }

    /// <summary>The folder in <see cref="TargetConnectionId"/> (written like the folders of a pair).</summary>
    public string TargetFolder { get; init; } = "";

    public RestoreExisting Existing { get; init; } = RestoreExisting.Skip;

    /// <summary>Only look: what would be restored, nothing is written (the run is kept as "Analysed").</summary>
    public bool PreviewOnly { get; init; }

    public RunTrigger Trigger { get; init; } = RunTrigger.Restore;
}

/// <summary>One file of a restore: from where in the backup, to where, and what happened (or would happen).</summary>
public sealed record RestoreStep(int PairIndex, string From, string To, long Size, string What);

/// <summary>The result of a restore: its run (in the protocol) and its steps.</summary>
public sealed record RestoreResult(SyncRun Run, IReadOnlyList<RestoreStep> Steps);
