using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Search;
using MailKit.Security;
using MimeKit;
using ThixSync.Core.Infrastructure;
using ThixSync.Core.Models;
using ThixSync.Core.Storage.Providers.Network;

namespace ThixSync.Core.Storage.Providers.Mail;

/// <summary>The server and sign-in of a mailbox.</summary>
internal sealed record MailSettings
{
    public required ConnectionKind Kind { get; init; }

    public required Guid ConnectionId { get; init; }

    public required string Host { get; init; }

    public required int Port { get; init; }

    public required SecureSocketOptions Security { get; init; }

    public required string UserName { get; init; }

    public string? Password { get; init; }

    /// <summary>An OAuth access token (XOAUTH2) instead of a password (Microsoft 365, Gmail with OAuth).</summary>
    public Func<CancellationToken, Task<string>>? AccessToken { get; init; }

    public string TrustedCertificate { get; init; } = "";

    public int Parallelism { get; init; } = 4;

    /// <summary>Gmail: labels instead of folders (X-GM-EXT-1).</summary>
    public bool IsGmail { get; init; }
}

/// <summary>
/// A mailbox over IMAP as a storage (docs/MAIL.md). A folder of the mailbox is a folder (<see cref="MailFolders"/>: the special
/// folders under fixed names), a message an <c>.eml</c> file named by <see cref="MessageNames"/>, its flags the tags of the entry,
/// its arrival (INTERNALDATE) the modification time. Messages never change (<see cref="StorageFeatures.ImmutableFiles"/>); what is
/// deleted goes to the trash of the mailbox (<see cref="StorageFeatures.OwnTrash"/>), which is therefore not listed. Reading never
/// marks a message as read (BODY.PEEK). Writing is APPEND with the flags and the arrival time; a message that is there already (same
/// Message-ID) is not written twice. The names of the UIDs are kept in <see cref="MailCache"/>, so a later run reads the headers
/// only of new messages. Connections are pooled (4: providers allow few per account).
/// </summary>
internal sealed partial class ImapStorage : IStorage, IItemTags, IChangeFeed
{
    private static readonly HeaderId[] NameHeaders = [HeaderId.MessageId, HeaderId.Date, HeaderId.Subject, HeaderId.From, HeaderId.To];
    private const int HeaderBatch = 500;

    private readonly MailSettings _settings;
    private readonly TlsTrust _trust;
    private readonly ConnectionPool<ImapClient> _pool;
    private readonly string _root;
    private readonly SemaphoreSlim _folderGate = new(1, 1);
    private readonly ConcurrentDictionary<string, FolderIndex> _indexes = new(StringComparer.Ordinal);
    private MailFolders? _folders;
    private string? _allMail;
    private volatile bool _keywordsAllowed = true;

    public ImapStorage(MailSettings settings, string root, string displayName, Func<string, string, CancellationToken, Task> saveSetting)
    {
        _settings = settings;
        _root = StoragePath.Normalize(root);
        _trust = new TlsTrust(settings.TrustedCertificate, saveSetting);
        _pool = new ConnectionPool<ImapClient>(settings.Parallelism, CreateClientAsync, client => client.IsConnected && client.IsAuthenticated,
            DestroyAsync);
        DisplayName = displayName;
        Capabilities = new StorageCapabilities
        {
            Features = StorageFeatures.SetModifiedTime | StorageFeatures.Move | StorageFeatures.RealFolders | StorageFeatures.ImmutableFiles
                | StorageFeatures.OwnTrash | StorageFeatures.ChangeFeed | StorageFeatures.CoarseTime,
            MaxParallelism = settings.Parallelism,
        };
    }

    public ConnectionKind Kind => _settings.Kind;

    public StorageCapabilities Capabilities { get; }

    public string DisplayName { get; }

    private MailFolders Folders => _folders ?? throw new InvalidOperationException("Die Verbindung ist noch nicht hergestellt.");

    public async Task ConnectAsync(bool createRoot, CancellationToken cancellationToken)
    {
        await RefreshFoldersAsync(cancellationToken);
        await _trust.SaveLearnedAsync(cancellationToken);
        if (_root.Length == 0 || Folders.Find(_root) is not null)
        {
            return;
        }

        if (!createRoot)
        {
            throw new StorageException(StorageErrorKind.NotFound, F("Den Ordner „{0}“ gibt es in dem Postfach nicht.", "The folder “{0}” does not exist in the mailbox.", _root));
        }

        await EnsureFolderAsync(_root, cancellationToken);
    }

    // ---- Listing ---------------------------------------------------------------------------------------------------

    public async IAsyncEnumerable<StorageEntry> ListAsync(string folder, Action<string, Exception>? onProblem,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var start = Full(folder);
        if (_settings.IsGmail)
        {
            foreach (var entry in await ListGmailAsync(start, onProblem, cancellationToken))
            {
                yield return entry;
            }

            yield break;
        }

        var folders = FoldersBelow(start).ToList();
        var found = new ConcurrentQueue<StorageEntry>();
        foreach (var each in folders.Where(each => !string.Equals(each.Path, start, StringComparison.OrdinalIgnoreCase)))
        {
            found.Enqueue(FolderEntry(each.Path));
        }

        await Parallel.ForEachAsync(folders.Where(each => each.Selectable && each.FullName is not null),
            new ParallelOptions { MaxDegreeOfParallelism = Capabilities.MaxParallelism, CancellationToken = cancellationToken },
            async (each, token) =>
            {
                try
                {
                    var index = await LoadIndexAsync(each, token);
                    foreach (var message in index.Messages())
                    {
                        found.Enqueue(MessageEntry(each.Path, message));
                    }
                }
                catch (StorageException exception) when (!exception.StopsRun && exception.Kind != StorageErrorKind.Unreachable)
                {
                    onProblem?.Invoke(Relative(each.Path), exception);
                }
            });

        foreach (var entry in found)
        {
            yield return entry;
        }
    }

    /// <summary>The folders directly below the root (the folder picker), without reading any message.</summary>
    internal async IAsyncEnumerable<string> ListFoldersOnlyAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Yield();
        foreach (var folder in FoldersBelow(_root))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Relative(folder.Path);
            if (relative.Length > 0 && !relative.Contains('/'))
            {
                yield return relative;
            }
        }
    }

    public async Task<StorageEntry?> GetAsync(string path, CancellationToken cancellationToken)
    {
        var full = Full(path);
        if (full.Length == 0 || Folders.Find(full) is not null && !IsTrash(full))
        {
            return FolderEntry(full);
        }

        var located = await LocateAsync(full, cancellationToken);
        return located is { } found ? MessageEntry(found.Folder.Path, found.Message) : null;
    }

    // ---- Reading and writing ---------------------------------------------------------------------------------------

    public async Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken)
    {
        var full = Full(path);
        var (folder, message) = await LocateAsync(full, cancellationToken)
            ?? throw new StorageException(StorageErrorKind.NotFound, T("Die Nachricht ist nicht mehr im Postfach.", "The message is no longer in the mailbox."));
        var index = _indexes[folder.FullName!];
        var buffer = await UseAsync(async client =>
        {
            var open = await OpenAsync(client, folder.FullName!, FolderAccess.ReadOnly, cancellationToken);
            await using var stream = await open.GetStreamAsync(new UniqueId(index.UidValidity, message.Uid), cancellationToken);
            var memory = new MemoryStream();
            await stream.CopyToAsync(memory, cancellationToken);
            memory.Position = 0;
            return memory;
        }, cancellationToken);

        if (buffer.Length != message.Size)
        {
            // the server states another size than it sends (RFC822.SIZE of some servers): learn the real one, the copy starts again
            index.SetRealSize(message.Key, buffer.Length);
            SaveCache(index);
            await buffer.DisposeAsync();
            throw new StorageException(StorageErrorKind.ChangedWhileReading, T("Das Postfach nennt für die Nachricht eine andere Größe, als es sendet.", "The mailbox states a different size for the message than it sends."));
        }

        return buffer;
    }

    public Task<StorageEntry> WriteAsync(string path, Stream content, long length, DateTimeOffset modified, IProgress<long>? progress,
        CancellationToken cancellationToken) => WriteAsync(path, content, length, modified, null, progress, cancellationToken);

    public async Task<StorageEntry> WriteAsync(string path, Stream content, long length, DateTimeOffset modified, string? tags, IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var full = Full(path);
        var name = StoragePath.NameOf(full);
        var folderPath = StoragePath.ParentOf(full);
        if (!name.EndsWith(MessageNames.Extension, StringComparison.OrdinalIgnoreCase))
        {
            throw new StorageException(StorageErrorKind.InvalidName, T("In ein Postfach können nur E-Mails (.eml) geschrieben werden.", "Only emails (.eml) can be written to a mailbox."));
        }

        if (folderPath.Length == 0)
        {
            throw new StorageException(StorageErrorKind.InvalidName, T("Nachrichten liegen in einem Ordner des Postfachs, nicht ganz oben.", "Messages are in a folder of the mailbox, not at the top."));
        }

        using var bytes = new MemoryStream();
        await content.CopyToAsync(bytes, cancellationToken);
        progress?.Report(bytes.Length);
        bytes.Position = 0;
        MimeMessage message;
        try
        {
            message = await MimeMessage.LoadAsync(bytes, cancellationToken);
        }
        catch (FormatException)
        {
            throw new StorageException(StorageErrorKind.InvalidName, T("Die Datei ist keine gültige E-Mail.", "The file is not a valid email."));
        }

        if (_settings.IsGmail)
        {
            return await WriteGmailAsync(full, message, bytes.Length, modified, tags, cancellationToken);
        }

        var folder = await EnsureFolderAsync(folderPath, cancellationToken);
        var index = await IndexOfAsync(folder, cancellationToken);
        if (index.Find(name) is { } known)
        {
            return ItemTags.AreEqual(KeepableTags(tags), known.Tags) ? MessageEntry(folder.Path, known) : await SetTagsAsync(path, tags, cancellationToken);
        }

        var messageId = MessageNames.NormalizeMessageId(message.MessageId);
        var written = await UseAsync(async client =>
        {
            var open = await OpenAsync(client, folder.FullName!, FolderAccess.ReadWrite, cancellationToken);
            UniqueId? uid = messageId.Length > 0 ? await FindByMessageIdAsync(open, messageId, cancellationToken) : null;
            if (uid is null)
            {
                var (flags, keywords) = ToFlags(tags);
                uid = await open.AppendAsync(new AppendRequest(message, flags, keywords, modified), cancellationToken);
                if (uid is null && messageId.Length > 0)
                {
                    uid = await FindByMessageIdAsync(open, messageId, cancellationToken);
                }
            }

            if (uid is not { } appended)
            {
                return null;
            }

            if (_settings.IsGmail && Labels(tags) is { Count: > 0 } labels)
            {
                await open.StoreAsync(appended, new StoreLabelsRequest(StoreAction.Add, labels) { Silent = true }, cancellationToken);
            }

            var summaries = await open.FetchAsync([appended], new FetchRequest(SummaryItems), cancellationToken);
            return summaries.FirstOrDefault() is { } summary ? ToMessage(name, summary) : null;
        }, cancellationToken);

        if (written is null)
        {
            // the server told no UID (no UIDPLUS, no Message-ID): read the folder again and find the message by its own name
            index = await LoadIndexAsync(folder, cancellationToken);
            var own = MessageNames.For(message.Headers, modified, bytes.Length);
            written = index.Find(own) ?? throw new StorageException(StorageErrorKind.Unknown, T("Die Nachricht wurde geschrieben, ist im Postfach aber nicht zu finden.", "The message was written but cannot be found in the mailbox."));
            index.Rename(own, name);
        }
        else
        {
            index.Put(written);
        }

        SaveCache(index);
        return MessageEntry(folder.Path, written);
    }

    public async Task<StorageEntry> SetTagsAsync(string path, string? tags, CancellationToken cancellationToken)
    {
        var full = Full(path);
        var (folder, message) = await LocateAsync(full, cancellationToken)
            ?? throw new StorageException(StorageErrorKind.NotFound, T("Die Nachricht ist nicht mehr im Postfach.", "The message is no longer in the mailbox."));
        var index = _indexes[folder.FullName!];
        var updated = await UseAsync(async client =>
        {
            var open = await OpenAsync(client, folder.FullName!, FolderAccess.ReadWrite, cancellationToken);
            var uid = new UniqueId(index.UidValidity, message.Uid);
            var (flags, keywords) = ToFlags(tags);
            await open.StoreAsync(uid, new StoreFlagsRequest(StoreAction.Set, flags, keywords) { Silent = true }, cancellationToken);
            if (_settings.IsGmail)
            {
                await SetGmailLabelsAsync(open, uid, message.Folder, tags, cancellationToken);
            }

            var summaries = await open.FetchAsync([uid], new FetchRequest(SummaryItems), cancellationToken);
            return summaries.FirstOrDefault() is { } summary ? ToMessage(message.Name, summary) with { Size = message.Size, Folder = message.Folder } : message with { Tags = KeepableTags(tags) };
        }, cancellationToken);

        index.Put(updated);
        return MessageEntry(folder.Path, updated);
    }

    public string KeepableTags(string? tags)
    {
        var kept = ItemTags.Split(tags).Where(tag =>
            tag.StartsWith(ItemTags.LabelPrefix, StringComparison.Ordinal) ? _settings.IsGmail
            : tag.StartsWith(ItemTags.KeywordPrefix, StringComparison.Ordinal) || tag == ItemTags.Forwarded ? _keywordsAllowed
            : tag is ItemTags.Seen or ItemTags.Flagged or ItemTags.Answered or ItemTags.Draft);
        return ItemTags.Join(kept);
    }

    // ---- Folders, deleting, moving ---------------------------------------------------------------------------------

    public async Task CreateFolderAsync(string path, CancellationToken cancellationToken) => await EnsureFolderAsync(Full(path), cancellationToken);

    public async Task DeleteAsync(string path, bool isFolder, CancellationToken cancellationToken)
    {
        var full = Full(path);
        if (isFolder)
        {
            await DeleteFolderAsync(full, cancellationToken);
            return;
        }

        if (await LocateAsync(full, cancellationToken) is not var (folder, message))
        {
            return;
        }

        var index = _indexes[folder.FullName!];
        var trash = await EnsureTrashAsync(cancellationToken);
        await UseAsync(async client =>
        {
            var open = await OpenAsync(client, folder.FullName!, FolderAccess.ReadWrite, cancellationToken);
            var uid = new UniqueId(index.UidValidity, message.Uid);
            await open.MoveToAsync(uid, await client.GetFolderAsync(trash.FullName!, cancellationToken), cancellationToken);
            return true;
        }, cancellationToken);

        index.Remove(message.Key);
        SaveCache(index);
    }

    public async Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken)
    {
        var from = Full(fromPath);
        var to = Full(toPath);
        if (_settings.IsGmail && Folders.Find(from) is null)
        {
            await MoveGmailAsync(from, to, cancellationToken);
            return;
        }

        if (Folders.Find(from) is { FullName: not null } folder && !IsTrash(from))
        {
            await RenameFolderAsync(folder, to, cancellationToken);
            return;
        }

        var (source, message) = await LocateAsync(from, cancellationToken)
            ?? throw new StorageException(StorageErrorKind.NotFound, T("Die Nachricht ist nicht mehr im Postfach.", "The message is no longer in the mailbox."));
        var sourceIndex = _indexes[source.FullName!];
        var target = await EnsureFolderAsync(StoragePath.ParentOf(to), cancellationToken);
        var newName = StoragePath.NameOf(to);
        if (string.Equals(source.FullName, target.FullName, StringComparison.Ordinal))
        {
            sourceIndex.Rename(message.Key, newName); // a message has no name of its own on the server: only ours changes
            SaveCache(sourceIndex);
            return;
        }

        var targetIndex = await IndexOfAsync(target, cancellationToken);
        var moved = await UseAsync(async client =>
        {
            var open = await OpenAsync(client, source.FullName!, FolderAccess.ReadWrite, cancellationToken);
            return await open.MoveToAsync(new UniqueId(sourceIndex.UidValidity, message.Uid), await client.GetFolderAsync(target.FullName!, cancellationToken),
                cancellationToken);
        }, cancellationToken);

        sourceIndex.Remove(message.Key);
        SaveCache(sourceIndex);
        if (moved is { } uid && uid.Validity == targetIndex.UidValidity)
        {
            targetIndex.Put(message with { Name = newName, Uid = uid.Id });
            SaveCache(targetIndex);
        }
        else
        {
            _indexes.TryRemove(target.FullName!, out _); // read again when needed
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _pool.DisposeAsync();
        _folderGate.Dispose();
    }

    // ---- Change feed -----------------------------------------------------------------------------------------------

    public Task<string> GetCursorAsync(CancellationToken cancellationToken) => UseAsync(async client =>
    {
        var builder = new StringBuilder();
        foreach (var folder in FoldersBelow(_root).Where(folder => folder.Selectable && folder.FullName is not null).OrderBy(folder => folder.FullName, StringComparer.Ordinal))
        {
            var mailFolder = await client.GetFolderAsync(folder.FullName!, cancellationToken);
            if (!mailFolder.IsOpen)
            {
                var items = StatusItems.Count | StatusItems.UidNext | StatusItems.UidValidity;
                if (client.Capabilities.HasFlag(ImapCapabilities.CondStore))
                {
                    items |= StatusItems.HighestModSeq;
                }

                await mailFolder.StatusAsync(items, cancellationToken);
            }

            builder.Append(folder.FullName).Append('|').Append(mailFolder.UidValidity).Append('|').Append(mailFolder.UidNext?.Id ?? 0)
                .Append('|').Append(mailFolder.Count).Append('|').Append(mailFolder.HighestModSeq).Append('\n');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }, cancellationToken);

    public async Task<bool> HasChangesAsync(string cursor, CancellationToken cancellationToken) =>
        !string.Equals(await GetCursorAsync(cancellationToken), cursor, StringComparison.Ordinal);

    // ---- The folders of the mailbox --------------------------------------------------------------------------------

    private IEnumerable<MailFolderInfo> FoldersBelow(string start) => Folders.All.Where(folder =>
        !IsTrash(folder.Path) && !(_settings.IsGmail && folder.Special == MailFolders.Junk)
        && (start.Length == 0 || string.Equals(folder.Path, start, StringComparison.OrdinalIgnoreCase)
            || StoragePath.IsInside(folder.Path, start, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The trash of the mailbox (and what is in it) is the mailbox's own versions: never listed, never written.</summary>
    private bool IsTrash(string path) => Folders.Special(MailFolders.Trash) is { } trash
        && (string.Equals(path, trash.Path, StringComparison.OrdinalIgnoreCase) || StoragePath.IsInside(path, trash.Path, StringComparison.OrdinalIgnoreCase));

    private async Task RefreshFoldersAsync(CancellationToken cancellationToken)
    {
        _folders = await UseAsync(async client =>
        {
            var space = client.PersonalNamespaces.Count > 0 ? client.PersonalNamespaces[0] : new FolderNamespace('/', "");
            var list = await client.GetFoldersAsync(space, StatusItems.None, false, cancellationToken);
            if (_settings.IsGmail)
            {
                _allMail = list.FirstOrDefault(folder => folder.Attributes.HasFlag(FolderAttributes.All))?.FullName
                    ?? throw new StorageException(StorageErrorKind.Unknown, T("Das Gmail-Postfach zeigt den Ordner „Alle Nachrichten“ nicht (IMAP-Einstellungen von Gmail).", "The Gmail mailbox does not show the folder “All Mail” (Gmail’s IMAP settings)."));
            }

            return MailFolders.From(list, client.Inbox);
        }, cancellationToken);
    }

    /// <summary>The folder at a display path, made (with the folders above it) when the mailbox does not have it.</summary>
    private async Task<MailFolderInfo> EnsureFolderAsync(string path, CancellationToken cancellationToken)
    {
        if (Folders.Find(path) is { FullName: not null } existing)
        {
            return IsTrash(path) ? throw TrashRefused() : existing;
        }

        await _folderGate.WaitAsync(cancellationToken);
        try
        {
            return await CreateChainAsync(path, cancellationToken);
        }
        finally
        {
            _folderGate.Release();
        }
    }

    private async Task<MailFolderInfo> CreateChainAsync(string path, CancellationToken cancellationToken)
    {
        if (Folders.Find(path) is { FullName: not null } existing)
        {
            return existing;
        }

        var parentPath = StoragePath.ParentOf(path);
        var parent = parentPath.Length == 0 ? null : await CreateChainAsync(parentPath, cancellationToken);
        var name = StoragePath.NameOf(path);
        await UseAsync(async client =>
        {
            var space = client.PersonalNamespaces.Count > 0 ? client.PersonalNamespaces[0] : new FolderNamespace('/', "");
            var container = parent is null ? client.GetFolder(space) : await client.GetFolderAsync(parent.FullName!, cancellationToken);
            await container.CreateAsync(name, true, cancellationToken);
            return true;
        }, cancellationToken);
        await RefreshFoldersAsync(cancellationToken);
        return Folders.Find(path) is { FullName: not null } created
            ? created
            : throw new StorageException(StorageErrorKind.InvalidName, F("Den Ordner „{0}“ legt das Postfach nicht an.", "The mailbox does not create the folder “{0}”.", path));
    }

    private async Task<MailFolderInfo> EnsureTrashAsync(CancellationToken cancellationToken) =>
        Folders.Special(MailFolders.Trash) ?? await EnsureFolderAsync(MailFolders.Trash, cancellationToken);

    private async Task DeleteFolderAsync(string path, CancellationToken cancellationToken)
    {
        if (_settings.IsGmail)
        {
            await DeleteGmailFolderAsync(path, cancellationToken);
            return;
        }

        if (Folders.Find(path) is not { } top)
        {
            return;
        }

        var doomed = Folders.All.Where(folder => string.Equals(folder.Path, top.Path, StringComparison.OrdinalIgnoreCase)
                || StoragePath.IsInside(folder.Path, top.Path, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(folder => StoragePath.DepthOf(folder.Path))
            .ToList();
        if (doomed.FirstOrDefault(folder => folder.Special is not null) is { } special)
        {
            throw new StorageException(StorageErrorKind.AccessDenied, F("Den Ordner „{0}“ des Postfachs löscht ThixSync nicht.", "ThixSync does not delete the mailbox folder “{0}”.", special.Path));
        }

        var trash = await EnsureTrashAsync(cancellationToken);
        await UseAsync(async client =>
        {
            var trashFolder = await client.GetFolderAsync(trash.FullName!, cancellationToken);
            foreach (var folder in doomed.Where(folder => folder.FullName is not null))
            {
                var open = await OpenAsync(client, folder.FullName!, FolderAccess.ReadWrite, cancellationToken);
                if (open.Count > 0)
                {
                    var all = await open.SearchAsync(SearchQuery.All, cancellationToken);
                    await open.MoveToAsync(all, trashFolder, cancellationToken);
                }

                await open.CloseAsync(false, cancellationToken);
                await open.DeleteAsync(cancellationToken);
                _indexes.TryRemove(folder.FullName!, out _);
            }

            return true;
        }, cancellationToken);
        await RefreshFoldersAsync(cancellationToken);
    }

    private async Task RenameFolderAsync(MailFolderInfo folder, string to, CancellationToken cancellationToken)
    {
        if (folder.Special is not null)
        {
            throw new StorageException(StorageErrorKind.AccessDenied, F("Den Ordner „{0}“ des Postfachs benennt ThixSync nicht um.", "ThixSync does not rename the mailbox folder “{0}”.", folder.Path));
        }

        var parentPath = StoragePath.ParentOf(to);
        var parent = parentPath.Length == 0 ? null : await EnsureFolderAsync(parentPath, cancellationToken);
        await UseAsync(async client =>
        {
            var space = client.PersonalNamespaces.Count > 0 ? client.PersonalNamespaces[0] : new FolderNamespace('/', "");
            var container = parent is null ? client.GetFolder(space) : await client.GetFolderAsync(parent.FullName!, cancellationToken);
            var mailFolder = await client.GetFolderAsync(folder.FullName!, cancellationToken);
            await mailFolder.RenameAsync(container, StoragePath.NameOf(to), cancellationToken);
            return true;
        }, cancellationToken);
        _indexes.Clear();
        await RefreshFoldersAsync(cancellationToken);
    }

    // ---- The messages of a folder ----------------------------------------------------------------------------------

    private MessageSummaryItems SummaryItems =>
        MessageSummaryItems.UniqueId | MessageSummaryItems.Flags | MessageSummaryItems.Size | MessageSummaryItems.InternalDate
        | (_settings.IsGmail ? MessageSummaryItems.GMailLabels : MessageSummaryItems.None);

    /// <summary>The folder and the message at a display path (the folder's messages read when not known yet), or null.</summary>
    private async Task<(MailFolderInfo Folder, MailMessage Message)?> LocateAsync(string full, CancellationToken cancellationToken)
    {
        if (_settings.IsGmail)
        {
            return await LocateGmailAsync(full, cancellationToken);
        }

        var folderPath = StoragePath.ParentOf(full);
        if (Folders.Find(folderPath) is not { FullName: not null, Selectable: true } folder || IsTrash(folderPath))
        {
            return null;
        }

        var index = await IndexOfAsync(folder, cancellationToken);
        return index.Find(StoragePath.NameOf(full)) is { } message ? (folder, message) : null;
    }

    private async Task<FolderIndex> IndexOfAsync(MailFolderInfo folder, CancellationToken cancellationToken) =>
        _indexes.TryGetValue(folder.FullName!, out var known) ? known : await LoadIndexAsync(folder, cancellationToken);

    /// <summary>Reads the messages of a folder: UID, flags, size and arrival of all; the headers that name a message only of new ones.</summary>
    private async Task<FolderIndex> LoadIndexAsync(MailFolderInfo folder, CancellationToken cancellationToken)
    {
        var index = await UseAsync(async client =>
        {
            var open = await OpenAsync(client, folder.FullName!, FolderAccess.ReadOnly, cancellationToken);
            var cache = MailCache.Load(_settings.ConnectionId, folder.FullName!, open.UidValidity);
            var result = new FolderIndex(folder.FullName!, open.UidValidity, cache);
            if (open.Count == 0)
            {
                return result;
            }

            var summaries = await open.FetchAsync(new UniqueIdRange(UniqueId.MinValue, UniqueId.MaxValue), new FetchRequest(SummaryItems), cancellationToken);
            var live = summaries.Where(summary => summary.UniqueId.IsValid && summary.Flags is { } flags && !flags.HasFlag(MessageFlags.Deleted)).ToList();
            var unknown = live.Where(summary => !cache.Messages.ContainsKey(summary.UniqueId.Id)).ToList();
            var names = new Dictionary<uint, string>();
            foreach (var batch in unknown.Chunk(HeaderBatch))
            {
                var byUid = batch.ToDictionary(summary => summary.UniqueId.Id);
                var headers = await open.FetchAsync(batch.Select(summary => summary.UniqueId).ToList(),
                    new FetchRequest(MessageSummaryItems.UniqueId, NameHeaders), cancellationToken);
                foreach (var header in headers.Where(header => header.Headers is not null && byUid.ContainsKey(header.UniqueId.Id)))
                {
                    var summary = byUid[header.UniqueId.Id];
                    names[header.UniqueId.Id] = MessageNames.For(header.Headers!, summary.InternalDate ?? DateTimeOffset.UnixEpoch, (long)(summary.Size ?? 0));
                }
            }

            foreach (var summary in live.OrderBy(summary => summary.UniqueId.Id))
            {
                var name = cache.Messages.TryGetValue(summary.UniqueId.Id, out var cached) ? cached.Name : names.GetValueOrDefault(summary.UniqueId.Id);
                if (name is not null)
                {
                    result.Add(ToMessage(name, summary) with
                    {
                        Size = cached?.RealSize > 0 ? cached.RealSize : (long)(summary.Size ?? 0),
                        Folder = _settings.IsGmail ? GmailFolderOf(summary) : "",
                    });
                }
            }

            if (open.PermanentFlags != MessageFlags.None)
            {
                _keywordsAllowed = open.PermanentFlags.HasFlag(MessageFlags.UserDefined);
            }

            return result;
        }, cancellationToken);

        _indexes[folder.FullName!] = index;
        SaveCache(index);
        return index;
    }

    private void SaveCache(FolderIndex index) => MailCache.Save(_settings.ConnectionId, index.ToCache());

    private static async Task<UniqueId?> FindByMessageIdAsync(IMailFolder folder, string messageId, CancellationToken cancellationToken)
    {
        var found = await folder.SearchAsync(SearchQuery.HeaderContains("Message-ID", messageId), cancellationToken);
        return found.Count > 0 ? found[0] : null;
    }

    private MailMessage ToMessage(string name, IMessageSummary summary) => new(name, summary.UniqueId.Id, (long)(summary.Size ?? 0),
        summary.InternalDate?.ToUniversalTime() ?? DateTimeOffset.UnixEpoch, ToTags(summary));

    /// <summary>The flags, keywords and Gmail labels of a message as tags.</summary>
    private string ToTags(IMessageSummary summary)
    {
        var tags = new List<string>();
        var flags = summary.Flags ?? MessageFlags.None;
        if (flags.HasFlag(MessageFlags.Seen))
        {
            tags.Add(ItemTags.Seen);
        }

        if (flags.HasFlag(MessageFlags.Flagged))
        {
            tags.Add(ItemTags.Flagged);
        }

        if (flags.HasFlag(MessageFlags.Answered))
        {
            tags.Add(ItemTags.Answered);
        }

        if (flags.HasFlag(MessageFlags.Draft))
        {
            tags.Add(ItemTags.Draft);
        }

        foreach (var keyword in summary.Keywords ?? (IEnumerable<string>)[])
        {
            tags.Add(IsForwarded(keyword) ? ItemTags.Forwarded : ItemTags.KeywordPrefix + keyword);
        }

        if (_settings.IsGmail)
        {
            foreach (var label in summary.GMailLabels ?? (IEnumerable<string>)[])
            {
                if (!label.StartsWith('\\'))
                {
                    tags.Add(ItemTags.LabelPrefix + label);
                }
            }
        }

        return ItemTags.Join(tags);
    }

    private (MessageFlags Flags, HashSet<string> Keywords) ToFlags(string? tags)
    {
        var flags = MessageFlags.None;
        var keywords = new HashSet<string>(StringComparer.Ordinal);
        foreach (var tag in ItemTags.Split(KeepableTags(tags)))
        {
            switch (tag)
            {
                case ItemTags.Seen:
                    flags |= MessageFlags.Seen;
                    break;
                case ItemTags.Flagged:
                    flags |= MessageFlags.Flagged;
                    break;
                case ItemTags.Answered:
                    flags |= MessageFlags.Answered;
                    break;
                case ItemTags.Draft:
                    flags |= MessageFlags.Draft;
                    break;
                case ItemTags.Forwarded:
                    keywords.Add("$Forwarded");
                    break;
                default:
                    if (tag.StartsWith(ItemTags.KeywordPrefix, StringComparison.Ordinal) && IsAtom(tag[ItemTags.KeywordPrefix.Length..]))
                    {
                        keywords.Add(tag[ItemTags.KeywordPrefix.Length..]);
                    }

                    break;
            }
        }

        return (flags, keywords);
    }

    private static List<string> Labels(string? tags) =>
        [.. ItemTags.Split(tags).Where(tag => tag.StartsWith(ItemTags.LabelPrefix, StringComparison.Ordinal)).Select(tag => tag[ItemTags.LabelPrefix.Length..])];

    private static bool IsForwarded(string keyword) =>
        string.Equals(keyword, "$Forwarded", StringComparison.OrdinalIgnoreCase) || string.Equals(keyword, "Forwarded", StringComparison.OrdinalIgnoreCase);

    /// <summary>A keyword IMAP takes as it is (an atom).</summary>
    private static bool IsAtom(string keyword) => keyword.Length > 0 && keyword.All(character => character > ' ' && character < 127 && "(){%*\"\\]".IndexOf(character) < 0);

    // ---- Entries and paths -----------------------------------------------------------------------------------------

    private string Full(string path) => StoragePath.Combine(_root, StoragePath.Normalize(path));

    private string Relative(string full) => _root.Length == 0 ? full : full.Length <= _root.Length ? "" : full[(_root.Length + 1)..];

    private StorageEntry FolderEntry(string full) => new(Relative(full), true, 0, default);

    private StorageEntry MessageEntry(string folder, MailMessage message) =>
        new(Relative($"{(message.Folder.Length > 0 ? message.Folder : folder)}/{message.Name}"), false, message.Size, message.Received)
        {
            Tags = message.Tags,
            NativeId = message.Uid.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

    // ---- Connections -----------------------------------------------------------------------------------------------

    private static async Task<IMailFolder> OpenAsync(ImapClient client, string fullName, FolderAccess access, CancellationToken cancellationToken)
    {
        var folder = await client.GetFolderAsync(fullName, cancellationToken);
        if (!folder.IsOpen || (access == FolderAccess.ReadWrite && folder.Access != FolderAccess.ReadWrite))
        {
            await folder.OpenAsync(access, cancellationToken);
        }

        return folder;
    }

    private async Task<T> UseAsync<T>(Func<ImapClient, Task<T>> action, CancellationToken cancellationToken)
    {
        ConnectionPool<ImapClient>.Lease lease;
        try
        {
            lease = await _pool.RentAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not StorageException)
        {
            throw MailErrors.Map(exception, _trust, _settings.Host);
        }

        await using (lease)
        {
            try
            {
                return await action(lease.Client);
            }
            catch (Exception exception) when (exception is not StorageException)
            {
                if (MailErrors.BreaksConnection(exception) || exception is OperationCanceledException)
                {
                    lease.Break();
                }

                if (exception is OperationCanceledException)
                {
                    throw;
                }

                throw MailErrors.Map(exception, _trust, _settings.Host);
            }
        }
    }

    private async Task<ImapClient> CreateClientAsync(CancellationToken cancellationToken)
    {
        var client = new ImapClient { Timeout = 120_000 };
        try
        {
            client.ServerCertificateValidationCallback = (_, certificate, _, errors) => _trust.Validate(certificate, errors);
            await client.ConnectAsync(_settings.Host, _settings.Port, _settings.Security, cancellationToken);
            if (_settings.AccessToken is { } token)
            {
                await client.AuthenticateAsync(new SaslMechanismOAuth2(_settings.UserName, await token(cancellationToken)), cancellationToken);
            }
            else
            {
                await client.AuthenticateAsync(_settings.UserName, _settings.Password ?? "", cancellationToken);
            }

            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static async ValueTask DestroyAsync(ImapClient client)
    {
        try
        {
            if (client.IsConnected)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await client.DisconnectAsync(true, timeout.Token);
            }
        }
        catch (Exception exception) when (exception is IOException or ImapProtocolException or OperationCanceledException or ServiceNotConnectedException
                                              or System.Net.Sockets.SocketException or ImapCommandException)
        {
            // gone anyway
        }
        finally
        {
            client.Dispose();
        }
    }

    private static StorageException TrashRefused() =>
        new(StorageErrorKind.AccessDenied, T("In den Papierkorb des Postfachs schreibt ThixSync nicht – er ist der Platz für Gelöschtes.", "ThixSync does not write to the trash of the mailbox – it is the place for deleted items."));

    /// <summary>The messages of one folder as far as this run knows them: by key (<see cref="MailMessage.Key"/>), with UID, size, arrival and tags.</summary>
    private sealed class FolderIndex(string fullName, uint uidValidity, CachedFolder cache)
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, MailMessage> _byName = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<uint, long> _realSizes = cache.Messages.Where(pair => pair.Value.RealSize > 0).ToDictionary(pair => pair.Key, pair => pair.Value.RealSize);

        public uint UidValidity { get; } = uidValidity;

        /// <summary>Adds a message read from the server; a second one of the same name (the same mail twice) is left out.</summary>
        public void Add(MailMessage message)
        {
            lock (_gate)
            {
                if (!_byName.TryAdd(message.Key, message))
                {
                    Log.Info("A message is twice in one folder of a mailbox; it is copied once");
                }
            }
        }

        /// <summary>Puts a message under its name; the same UID under another name goes (a message has one name).</summary>
        public void Put(MailMessage message)
        {
            lock (_gate)
            {
                foreach (var other in _byName.Values.Where(other => other.Uid == message.Uid && !string.Equals(other.Key, message.Key, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    _byName.Remove(other.Key);
                }

                _byName[message.Key] = message;
            }
        }

        public MailMessage? Find(string key)
        {
            lock (_gate)
            {
                return _byName.GetValueOrDefault(key);
            }
        }

        public void Remove(string key)
        {
            lock (_gate)
            {
                _byName.Remove(key);
            }
        }

        public void Rename(string fromKey, string toName, string? toFolder = null)
        {
            lock (_gate)
            {
                if (_byName.Remove(fromKey, out var message))
                {
                    var renamed = message with { Name = toName, Folder = toFolder ?? message.Folder };
                    _byName[renamed.Key] = renamed;
                }
            }
        }

        public void SetRealSize(string key, long size)
        {
            lock (_gate)
            {
                if (_byName.TryGetValue(key, out var message))
                {
                    _byName[key] = message with { Size = size };
                    _realSizes[message.Uid] = size;
                }
            }
        }

        public List<MailMessage> Messages()
        {
            lock (_gate)
            {
                return [.. _byName.Values];
            }
        }

        public CachedFolder ToCache()
        {
            lock (_gate)
            {
                return new CachedFolder
                {
                    FullName = fullName,
                    UidValidity = UidValidity,
                    Messages = _byName.Values.ToDictionary(message => message.Uid,
                        message => new CachedMessage { Name = message.Name, RealSize = _realSizes.GetValueOrDefault(message.Uid) }),
                };
            }
        }
    }
}

/// <summary>One message of a folder: its name, UID, size (the bytes the server sends), arrival and tags.</summary>
/// <remarks>Gmail: <see cref="Folder"/> is the folder the labels put the message in (all messages come from "All Mail").</remarks>
internal sealed record MailMessage(string Name, uint Uid, long Size, DateTimeOffset Received, string Tags, string Folder = "")
{
    /// <summary>The key of the message in its index: its name, with Gmail its folder too.</summary>
    public string Key => Folder.Length == 0 ? Name : $"{Folder}/{Name}";
}
