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
            throw new BusinessException("Bitte eine E-Mail-Adresse eingeben (name@example.com).", ConnectionFields.Email);
        }

        return await MailDiscovery.FindAsync(text, cancellationToken);
    }

    /// <summary>
    /// "Postfach umziehen": a Backup job from <paramref name="oldMailboxId"/> to <paramref name="newMailboxId"/> (the whole mailbox,
    /// nothing is deleted on either side, run again until no new mail arrives at the old one). Both must be mailboxes.
    /// </summary>
    public static SyncJob CreateMigration(Guid oldMailboxId, Guid newMailboxId, string name)
    {
        var oldMailbox = ConnectionService.Find(oldMailboxId) ?? throw new BusinessException("Bitte das alte Postfach wählen.", nameof(SyncJob.SourceConnectionId));
        var newMailbox = ConnectionService.Find(newMailboxId) ?? throw new BusinessException("Bitte das neue Postfach wählen.", nameof(SyncJob.TargetConnectionId));
        if (!IsMailbox(oldMailbox.Kind))
        {
            throw new BusinessException("Das alte Postfach muss eine E-Mail-Verbindung sein.", nameof(SyncJob.SourceConnectionId));
        }

        if (!IsMailbox(newMailbox.Kind))
        {
            throw new BusinessException("Das neue Postfach muss eine E-Mail-Verbindung sein.", nameof(SyncJob.TargetConnectionId));
        }

        if (oldMailbox.Id == newMailbox.Id)
        {
            throw new BusinessException("Altes und neues Postfach müssen verschieden sein.", nameof(SyncJob.TargetConnectionId));
        }

        return JobService.Save(new SyncJob
        {
            Name = name.Trim().Length > 0 ? name.Trim() : $"Umzug {oldMailbox.Name} → {newMailbox.Name}",
            Description = "Postfach umziehen: einmal alles, dann so oft wiederholen, bis am alten Postfach nichts Neues mehr ankommt.",
            Mode = SyncMode.Backup,
            SourceConnectionId = oldMailbox.Id,
            TargetConnectionId = newMailbox.Id,
            Pairs = [new FolderPair()],
            Options = new JobOptions { KeepVersions = false, PropagateDeletes = false, DetectMoves = false },
        });
    }
}
