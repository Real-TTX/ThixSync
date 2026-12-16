using MailKit;
using MimeKit;

namespace ThixSync.Core.Storage.Providers.Mail;

/// <summary>
/// Gmail (docs/MAIL.md, section 5): Gmail shows each label as a folder and a message with three labels three times. So only "All
/// Mail" is read, and each message is put into ONE folder: <c>Posteingang</c> when it has the label Inbox, else the folder of its
/// first own label, else <c>Entwürfe</c>/<c>Gesendet</c>, else <c>Archiv</c>. Every own label travels as a tag <c>label:&lt;name&gt;</c>.
/// Writing goes into the folder of the label (APPEND there gives the message the label); a message Gmail has already (same
/// Message-ID) only gets the label. A move is a change of labels, a delete goes to Gmail's trash.
/// </summary>
internal sealed partial class ImapStorage
{
    private const string GmailInbox = "\\Inbox";

    private MailFolderInfo AllMail => new("", _allMail ?? throw new InvalidOperationException("Die Verbindung ist noch nicht hergestellt."), true, null);

    /// <summary>The one folder a message of Gmail is shown in, by its labels.</summary>
    private string GmailFolderOf(IMessageSummary summary)
    {
        var labels = summary.GMailLabels ?? (IEnumerable<string>)[];
        var list = labels.ToList();
        if (list.Contains(GmailInbox, StringComparer.OrdinalIgnoreCase))
        {
            return MailFolders.Inbox;
        }

        if (list.Where(label => !label.StartsWith('\\')).Order(StringComparer.Ordinal).FirstOrDefault() is { } own)
        {
            return LabelFolder(own);
        }

        if (list.Contains("\\Draft", StringComparer.OrdinalIgnoreCase))
        {
            return MailFolders.Drafts;
        }

        return list.Contains("\\Sent", StringComparer.OrdinalIgnoreCase) ? MailFolders.Sent : MailFolders.Archive;
    }

    /// <summary>The folder of an own label ("Kunden/Müller" → "Kunden/Müller", cleaned like every folder).</summary>
    private string LabelFolder(string label) =>
        Folders.FindFullName(label)?.Path ?? string.Join('/', label.Split('/').Select(segment => MessageNames.Clean(segment) is { Length: > 0 } clean ? clean : "_"));

    /// <summary>The label a folder stands for (null: a folder of Gmail's own – Posteingang, Gesendet, Entwürfe, Archiv).</summary>
    private string? LabelOf(string folder) =>
        folder is MailFolders.Inbox or MailFolders.Sent or MailFolders.Drafts or MailFolders.Archive or "" ? null
        : Folders.Find(folder)?.FullName ?? folder;

    private async Task<List<StorageEntry>> ListGmailAsync(string start, Action<string, Exception>? onProblem, CancellationToken cancellationToken)
    {
        bool Below(string path) => start.Length == 0 || string.Equals(path, start, StringComparison.OrdinalIgnoreCase)
            || StoragePath.IsInside(path, start, StringComparison.OrdinalIgnoreCase);

        var entries = new List<StorageEntry>();
        var folders = new HashSet<string>(FoldersBelow(start).Select(folder => folder.Path), StringComparer.OrdinalIgnoreCase);
        try
        {
            var index = await LoadIndexAsync(AllMail, cancellationToken);
            foreach (var message in index.Messages().Where(message => Below(message.Folder)))
            {
                entries.Add(MessageEntry(message.Folder, message));
                for (var folder = message.Folder; folder.Length > 0; folder = StoragePath.ParentOf(folder))
                {
                    folders.Add(folder);
                }
            }
        }
        catch (StorageException exception) when (!exception.StopsRun && exception.Kind != StorageErrorKind.Unreachable)
        {
            onProblem?.Invoke(Relative(start), exception);
        }

        entries.AddRange(folders.Where(folder => Below(folder) && !string.Equals(folder, start, StringComparison.OrdinalIgnoreCase)).Select(FolderEntry));
        return entries;
    }

    private async Task<(MailFolderInfo Folder, MailMessage Message)?> LocateGmailAsync(string full, CancellationToken cancellationToken)
    {
        var allMail = AllMail;
        var index = await IndexOfAsync(allMail, cancellationToken);
        return index.Find(full) is { } message ? (allMail, message) : null;
    }

    private async Task<StorageEntry> WriteGmailAsync(string full, MimeMessage message, long size, DateTimeOffset modified, string? tags,
        CancellationToken cancellationToken)
    {
        var name = StoragePath.NameOf(full);
        var folder = StoragePath.ParentOf(full);
        var allMail = AllMail;
        var index = await IndexOfAsync(allMail, cancellationToken);
        if (index.Find(full) is { } known)
        {
            return ItemTags.AreEqual(KeepableTags(tags), known.Tags) ? MessageEntry(folder, known) : await SetTagsAsync(Relative(full), tags, cancellationToken);
        }

        // the folder the APPEND goes into: its label is the message's
        var target = folder switch
        {
            MailFolders.Inbox => "INBOX",
            MailFolders.Archive => allMail.FullName!,
            MailFolders.Sent => Folders.Special(MailFolders.Sent)?.FullName ?? allMail.FullName!,
            MailFolders.Drafts => Folders.Special(MailFolders.Drafts)?.FullName ?? allMail.FullName!,
            _ => (await EnsureFolderAsync(folder, cancellationToken)).FullName!,
        };
        var messageId = MessageNames.NormalizeMessageId(message.MessageId);
        var written = await UseAsync(async client =>
        {
            var open = await OpenAsync(client, allMail.FullName!, FolderAccess.ReadWrite, cancellationToken);
            UniqueId? uid = messageId.Length > 0 ? await FindByMessageIdAsync(open, messageId, cancellationToken) : null;
            if (uid is null)
            {
                var (flags, keywords) = ToFlags(tags);
                var destination = await client.GetFolderAsync(target, cancellationToken);
                await destination.AppendAsync(new AppendRequest(message, flags, keywords, modified), cancellationToken);
                uid = messageId.Length > 0 ? await FindByMessageIdAsync(open, messageId, cancellationToken) : null;
            }

            if (uid is not { } found)
            {
                return null;
            }

            await SetGmailLabelsAsync(open, found, folder, tags, cancellationToken);
            if (folder == MailFolders.Inbox)
            {
                await open.StoreAsync(found, new StoreLabelsRequest(StoreAction.Add, [GmailInbox]) { Silent = true }, cancellationToken);
            }

            var (wantedFlags, wantedKeywords) = ToFlags(tags);
            await open.StoreAsync(found, new StoreFlagsRequest(StoreAction.Set, wantedFlags, wantedKeywords) { Silent = true }, cancellationToken);
            var summaries = await open.FetchAsync([found], new FetchRequest(SummaryItems), cancellationToken);
            return summaries.FirstOrDefault() is { } summary ? ToMessage(name, summary) with { Folder = folder } : null;
        }, cancellationToken);

        if (written is null)
        {
            index = await LoadIndexAsync(allMail, cancellationToken);
            var own = MessageNames.For(message.Headers, modified, size);
            written = index.Messages().FirstOrDefault(each => each.Name == own)
                ?? throw new StorageException(StorageErrorKind.Unknown, T("Die Nachricht wurde geschrieben, ist in Gmail aber nicht zu finden.", "The message was written but cannot be found in Gmail."));
            index.Rename(written.Key, name, folder);
            written = index.Find($"{folder}/{name}")!;
        }
        else
        {
            index.Put(written);
        }

        SaveCache(index);
        return MessageEntry(folder, written);
    }

    /// <summary>
    /// The own labels of a message become those of the tags, plus the label of the folder it is shown in (so it stays there); the
    /// labels of Gmail itself (Inbox, Sent, Important …) stay as they are.
    /// </summary>
    private async Task SetGmailLabelsAsync(IMailFolder open, UniqueId uid, string folder, string? tags, CancellationToken cancellationToken)
    {
        var summaries = await open.FetchAsync([uid], new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.GMailLabels), cancellationToken);
        var current = (summaries.FirstOrDefault()?.GMailLabels ?? (IEnumerable<string>)[]).Where(label => !label.StartsWith('\\')).ToHashSet(StringComparer.Ordinal);
        var wanted = Labels(tags).ToHashSet(StringComparer.Ordinal);
        if (LabelOf(folder) is { } own)
        {
            wanted.Add(own);
        }

        var add = wanted.Except(current).ToList();
        var remove = current.Except(wanted).ToList();
        if (add.Count > 0)
        {
            await open.StoreAsync(uid, new StoreLabelsRequest(StoreAction.Add, add) { Silent = true }, cancellationToken);
        }

        if (remove.Count > 0)
        {
            await open.StoreAsync(uid, new StoreLabelsRequest(StoreAction.Remove, remove) { Silent = true }, cancellationToken);
        }
    }

    /// <summary>A message moves from one folder to another: the label of the old folder goes, the one of the new folder comes.</summary>
    private async Task MoveGmailAsync(string from, string to, CancellationToken cancellationToken)
    {
        var (allMail, message) = await LocateGmailAsync(from, cancellationToken)
            ?? throw new StorageException(StorageErrorKind.NotFound, T("Die Nachricht ist nicht mehr im Postfach.", "The message is no longer in the mailbox."));
        var index = _indexes[allMail.FullName!];
        var fromFolder = StoragePath.ParentOf(from);
        var toFolder = StoragePath.ParentOf(to);
        if (LabelOf(toFolder) is not null)
        {
            await EnsureFolderAsync(toFolder, cancellationToken);
        }

        await UseAsync(async client =>
        {
            var open = await OpenAsync(client, allMail.FullName!, FolderAccess.ReadWrite, cancellationToken);
            var uid = new UniqueId(index.UidValidity, message.Uid);
            var removed = fromFolder == MailFolders.Inbox ? GmailInbox : LabelOf(fromFolder);
            var added = toFolder == MailFolders.Inbox ? GmailInbox : LabelOf(toFolder);
            if (removed is not null && removed != added)
            {
                await open.StoreAsync(uid, new StoreLabelsRequest(StoreAction.Remove, [removed]) { Silent = true }, cancellationToken);
            }

            if (added is not null)
            {
                await open.StoreAsync(uid, new StoreLabelsRequest(StoreAction.Add, [added]) { Silent = true }, cancellationToken);
            }

            return true;
        }, cancellationToken);

        index.Rename(message.Key, StoragePath.NameOf(to), toFolder);
        SaveCache(index);
    }

    /// <summary>A folder of Gmail goes: its messages into the trash, its labels away. The folders of Gmail itself stay.</summary>
    private async Task DeleteGmailFolderAsync(string path, CancellationToken cancellationToken)
    {
        if (LabelOf(path) is null)
        {
            throw new StorageException(StorageErrorKind.AccessDenied, F("Den Ordner „{0}“ des Postfachs löscht ThixSync nicht.", "ThixSync does not delete the mailbox folder “{0}”.", path));
        }

        var allMail = AllMail;
        var index = await IndexOfAsync(allMail, cancellationToken);
        var messages = index.Messages().Where(message => string.Equals(message.Folder, path, StringComparison.OrdinalIgnoreCase)
            || StoragePath.IsInside(message.Folder, path, StringComparison.OrdinalIgnoreCase)).ToList();
        var labels = Folders.All.Where(folder => folder.FullName is not null && folder.Special is null
                && (string.Equals(folder.Path, path, StringComparison.OrdinalIgnoreCase) || StoragePath.IsInside(folder.Path, path, StringComparison.OrdinalIgnoreCase)))
            .OrderByDescending(folder => StoragePath.DepthOf(folder.Path))
            .ToList();
        var trash = await EnsureTrashAsync(cancellationToken);
        await UseAsync(async client =>
        {
            var open = await OpenAsync(client, allMail.FullName!, FolderAccess.ReadWrite, cancellationToken);
            if (messages.Count > 0)
            {
                var uids = messages.Select(message => new UniqueId(index.UidValidity, message.Uid)).ToList();
                await open.MoveToAsync(uids, await client.GetFolderAsync(trash.FullName!, cancellationToken), cancellationToken);
            }

            foreach (var label in labels)
            {
                var folder = await client.GetFolderAsync(label.FullName!, cancellationToken);
                await folder.DeleteAsync(cancellationToken);
            }

            return true;
        }, cancellationToken);

        foreach (var message in messages)
        {
            index.Remove(message.Key);
        }

        SaveCache(index);
        await RefreshFoldersAsync(cancellationToken);
    }
}
