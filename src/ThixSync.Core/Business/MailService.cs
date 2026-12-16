using ThixSync.Core.Models;
using ThixSync.Core.Storage;
using ThixSync.Core.Storage.Providers.Mail;

namespace ThixSync.Core.Business;

/// <summary>
/// What the UI and the CLI need of mailboxes (docs/MAIL.md): is a type a mailbox, the IMAP server of an address, and the assistant
/// "Postfach umziehen" (an ordinary Backup job from the old mailbox to the new one, made in one step).
/// </summary>
public static class MailService
{
    /// <summary>A connection type that is a mailbox (group E-Mail).</summary>
    public static bool IsMailbox(ConnectionKind kind) => ConnectionCatalog.All.Any(type => type.Kind == kind && type.Group == ConnectionGroup.Mail);

    /// <summary>The IMAP server of an address (null: nothing found – the server is entered by hand). Throws BusinessException for no address.</summary>
    public static async Task<MailServer?> FindServerAsync(string address, CancellationToken cancellationToken)
    {
        var text = address.Trim();
        var at = text.LastIndexOf('@');
        if (at <= 0 || at == text.Length - 1 || text.Contains(' ', StringComparison.Ordinal))
        {
            throw new BusinessException(T("Bitte eine E-Mail-Adresse eingeben (name@example.com).", "Please enter an email address (name@example.com)."), ConnectionFields.Email);
        }

        return await MailDiscovery.FindAsync(text, cancellationToken);
    }

    /// <summary>
    /// "Postfach umziehen": a Backup job from <paramref name="oldMailboxId"/> to <paramref name="newMailboxId"/> (the whole mailbox,
    /// nothing is deleted on either side, run again until no new mail arrives at the old one). Both must be mailboxes.
    /// </summary>
    public static SyncJob CreateMigration(Guid oldMailboxId, Guid newMailboxId, string name)
    {
        var oldMailbox = ConnectionService.Find(oldMailboxId) ?? throw new BusinessException(T("Bitte das alte Postfach wählen.", "Please choose the old mailbox."), nameof(SyncJob.SourceConnectionId));
        var newMailbox = ConnectionService.Find(newMailboxId) ?? throw new BusinessException(T("Bitte das neue Postfach wählen.", "Please choose the new mailbox."), nameof(SyncJob.TargetConnectionId));
        if (!IsMailbox(oldMailbox.Kind))
        {
            throw new BusinessException(T("Das alte Postfach muss eine E-Mail-Verbindung sein.", "The old mailbox must be an email connection."), nameof(SyncJob.SourceConnectionId));
        }

        if (!IsMailbox(newMailbox.Kind))
        {
            throw new BusinessException(T("Das neue Postfach muss eine E-Mail-Verbindung sein.", "The new mailbox must be an email connection."), nameof(SyncJob.TargetConnectionId));
        }

        if (oldMailbox.Id == newMailbox.Id)
        {
            throw new BusinessException(T("Altes und neues Postfach müssen verschieden sein.", "The old and the new mailbox must be different."), nameof(SyncJob.TargetConnectionId));
        }

        return JobService.Save(new SyncJob
        {
            Name = name.Trim().Length > 0 ? name.Trim() : F("Umzug {0} → {1}", "Migration {0} → {1}", oldMailbox.Name, newMailbox.Name),
            Description = T("Postfach umziehen: einmal alles, dann so oft wiederholen, bis am alten Postfach nichts Neues mehr ankommt.", "Migrate mailbox: everything once, then repeat until nothing new arrives at the old mailbox."),
            Mode = SyncMode.Backup,
            SourceConnectionId = oldMailbox.Id,
            TargetConnectionId = newMailbox.Id,
            Pairs = [new FolderPair()],
            Options = new JobOptions { KeepVersions = false, PropagateDeletes = false, DetectMoves = false },
        });
    }
}
