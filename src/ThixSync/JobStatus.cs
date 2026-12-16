using ThixSync.Controls;
using ThixSync.Core.Business;
using ThixSync.Core.Models;

namespace ThixSync;

/// <summary>The state of a job in one word (the pill of a card, the schedules, the tray).</summary>
public enum JobState
{
    UpToDate,
    Running,
    Failed,
    Conflicts,
    Warnings,
    NeedsConfirmation,
    Cancelled,
    Paused,
    Never,
}

/// <summary>
/// What a job's card and list rows say about it: the state (from the running progress, the pause and the newest run), its word, icon
/// and tone, the newest run and the conflicts that wait (of the kept plan, else of the newest run).
/// </summary>
public sealed record JobStatus(JobState State, string Text, string Icon, Tone Tone, SyncRun? LastRun, int OpenConflicts)
{
    /// <summary>The state of a job; <paramref name="latest"/> is <see cref="ProtocolService.LatestRuns"/> (asked once per list).</summary>
    public static JobStatus Of(SyncJob job, IReadOnlyDictionary<Guid, SyncRun> latest)
    {
        var lastRun = latest.GetValueOrDefault(job.Id);
        var plan = LastPlan(job.Id);
        var conflicts = plan?.OpenConflicts ?? (int)(lastRun?.Conflicts ?? 0);
        if (RunMonitor.IsRunning(job.Id))
        {
            return new JobStatus(JobState.Running, T("Läuft …", "Running …"), "refresh", Tone.Accent, lastRun, conflicts);
        }

        if (job.IsPaused)
        {
            return new JobStatus(JobState.Paused, T("Pausiert", "Paused"), "pause", Tone.Muted, lastRun, conflicts);
        }

        return lastRun?.Outcome switch
        {
            null => new JobStatus(JobState.Never, T("Nie synchronisiert", "Never synced"), "circle", Tone.Muted, null, conflicts),
            RunOutcome.Failed => new JobStatus(JobState.Failed, T("Fehler", "Error"), "x-circle", Tone.Danger, lastRun, conflicts),
            RunOutcome.NeedsConfirmation => new JobStatus(JobState.NeedsConfirmation, T("Bestätigung nötig", "Needs confirmation"), "alert", Tone.Warning, lastRun, conflicts),
            RunOutcome.Cancelled => new JobStatus(JobState.Cancelled, T("Abgebrochen", "Cancelled"), "stop", Tone.Muted, lastRun, conflicts),
            _ when conflicts > 0 => new JobStatus(JobState.Conflicts, T("Konflikte", "Conflicts"), "alert", Tone.Warning, lastRun, conflicts),
            RunOutcome.Warnings => new JobStatus(JobState.Warnings, T("Mit Warnungen", "With warnings"), "alert", Tone.Warning, lastRun, conflicts),
            _ => new JobStatus(JobState.UpToDate, T("Aktuell", "Up to date"), "check", Tone.Success, lastRun, conflicts),
        };
    }

    /// <summary>The word and tone of how a run ended (the protocol).</summary>
    public static (string Text, string Icon, Tone Tone) OfOutcome(RunOutcome outcome) => outcome switch
    {
        RunOutcome.Running => (T("Läuft", "Running"), "refresh", Tone.Accent),
        RunOutcome.Success => (T("Erfolgreich", "Succeeded"), "check-circle", Tone.Success),
        RunOutcome.Warnings => (T("Mit Warnungen", "With warnings"), "alert", Tone.Warning),
        RunOutcome.Failed => (T("Fehlgeschlagen", "Failed"), "x-circle", Tone.Danger),
        RunOutcome.Cancelled => (T("Abgebrochen", "Cancelled"), "stop", Tone.Muted),
        RunOutcome.Analysed => (T("Analyse", "Analysis"), "search", Tone.Info),
        RunOutcome.NeedsConfirmation => (T("Bestätigung nötig", "Needs confirmation"), "alert", Tone.Warning),
        _ => (outcome.ToString(), "info", Tone.Muted),
    };

    /// <summary>Why a run started, in words.</summary>
    public static string OfTrigger(RunTrigger trigger) => trigger switch
    {
        RunTrigger.Manual => T("Von Hand", "Manual"),
        RunTrigger.Schedule => T("Zeitplan", "Schedule"),
        RunTrigger.Change => T("Änderung erkannt", "Change detected"),
        RunTrigger.Startup => T("Beim Start", "At startup"),
        RunTrigger.Cli => T("Kommandozeile", "Command line"),
        RunTrigger.Restore => T("Wiederherstellen", "Restore"),
        _ => trigger.ToString(),
    };

    /// <summary>The kept plan of a job (null: none, or no engine yet).</summary>
    public static SyncPlan? LastPlan(Guid jobId)
    {
        try
        {
            return JobRunner.LastPlan(jobId);
        }
        catch (NotImplementedException)
        {
            return null;
        }
    }
}
