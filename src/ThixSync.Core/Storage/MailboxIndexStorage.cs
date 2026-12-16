using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using ThixSync.Core.Infrastructure;
using ThixSync.Core.Models;

namespace ThixSync.Core.Storage;

/// <summary>
/// A file storage (a folder of this computer, a NAS, a cloud) on the other side of a mailbox: it keeps what a file cannot carry –
/// the flags of each message and the time it arrived – in a readable file per folder, <c>.mailbox.json</c>. The engine puts this
/// around the file side of a pair whose other side has tags (<see cref="IItemTags"/>); the index file itself is never listed, so it
/// never travels into the mailbox. Only <c>.eml</c> files outside <c>.thixsync/</c> are indexed. A lost or older index only means
/// flags set once more: the engine sees the difference and sets them again.
/// </summary>
internal class MailboxIndexStorage : IStorage, IItemTags
{
    /// <summary>The index file of a folder.</summary>
    public const string IndexName = ".mailbox.json";

    private static readonly TimeSpan SaveDelay = TimeSpan.FromSeconds(3);

    private readonly IStorage _inner;
    private readonly ConcurrentDictionary<string, FolderIndex> _folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _saveGate = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task _pendingSave = Task.CompletedTask;
    private bool _saveScheduled;

    protected MailboxIndexStorage(IStorage inner)
    {
        _inner = inner;
    }

    /// <summary>The storage with the index around it (keeping its change feed, if it has one).</summary>
    public static IStorage Wrap(IStorage inner) => inner switch
    {
        MailboxIndexStorage or IItemTags => inner,
        IChangeFeed => new WithChangeFeed(inner),
        _ => new MailboxIndexStorage(inner),
    };

    /// <summary>The storage inside.</summary>
    public IStorage Inner => _inner;

    public ConnectionKind Kind => _inner.Kind;

    public StorageCapabilities Capabilities => _inner.Capabilities;

    public string DisplayName => _inner.DisplayName;

    public Task ConnectAsync(bool createRoot, CancellationToken cancellationToken) => _inner.ConnectAsync(createRoot, cancellationToken);

    public async IAsyncEnumerable<StorageEntry> ListAsync(string folder, Action<string, Exception>? onProblem,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // the index of a folder must be known before its messages are handed out: list everything first
        var entries = new List<StorageEntry>();
        var indexed = new List<string>();
        await foreach (var entry in _inner.ListAsync(folder, onProblem, cancellationToken))
        {
            if (!entry.IsFolder && IsIndex(entry.Path))
            {
                indexed.Add(StoragePath.ParentOf(StoragePath.Normalize(entry.Path)));
                continue;
            }

            entries.Add(entry);
        }

        await Parallel.ForEachAsync(indexed, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Capabilities.MaxParallelism), CancellationToken = cancellationToken },
            async (path, token) => await LoadAsync(path, token));

        foreach (var entry in entries)
        {
            yield return Apply(entry);
        }
    }

    public async Task<StorageEntry?> GetAsync(string path, CancellationToken cancellationToken)
    {
        var entry = await _inner.GetAsync(path, cancellationToken);
        if (entry is not { IsFolder: false } file || !IsMessage(file.Path))
        {
            return entry;
        }

        await LoadAsync(StoragePath.ParentOf(StoragePath.Normalize(file.Path)), cancellationToken);
        return Apply(file);
    }

    public Task<Stream> OpenReadAsync(string path, CancellationToken cancellationToken) => _inner.OpenReadAsync(path, cancellationToken);

    public Task<StorageEntry> WriteAsync(string path, Stream content, long length, DateTimeOffset modified, IProgress<long>? progress,
        CancellationToken cancellationToken) => WriteAsync(path, content, length, modified, null, progress, cancellationToken);

    public async Task<StorageEntry> WriteAsync(string path, Stream content, long length, DateTimeOffset modified, string? tags, IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var written = await _inner.WriteAsync(path, content, length, modified, progress, cancellationToken);
        if (!IsMessage(path))
        {
            return written;
        }

        var normalized = ItemTags.Normalize(tags);
        var index = await LoadAsync(StoragePath.ParentOf(StoragePath.Normalize(path)), cancellationToken);
        index.Set(StoragePath.NameOf(path), new IndexEntry { Tags = normalized, Received = modified.ToUniversalTime() });
        ScheduleSave();
        return written with { Tags = normalized, Modified = modified };
    }

    public async Task<StorageEntry> SetTagsAsync(string path, string? tags, CancellationToken cancellationToken)
    {
        var entry = await _inner.GetAsync(path, cancellationToken)
            ?? throw new StorageException(StorageErrorKind.NotFound, T("Die Datei ist nicht mehr da.", "The file is no longer there."));
        var normalized = ItemTags.Normalize(tags);
        if (!IsMessage(path))
        {
            return entry;
        }

        var index = await LoadAsync(StoragePath.ParentOf(StoragePath.Normalize(path)), cancellationToken);
        var name = StoragePath.NameOf(path);
        var received = index.Get(name)?.Received ?? entry.Modified.ToUniversalTime();
        index.Set(name, new IndexEntry { Tags = normalized, Received = received });
        ScheduleSave();
        return entry with { Tags = normalized, Modified = received };
    }

    public Task CreateFolderAsync(string path, CancellationToken cancellationToken) => _inner.CreateFolderAsync(path, cancellationToken);

    public async Task DeleteAsync(string path, bool isFolder, CancellationToken cancellationToken)
    {
        await _inner.DeleteAsync(path, isFolder, cancellationToken);
        var normalized = StoragePath.Normalize(path);
        if (isFolder)
        {
            Forget(normalized);
            return;
        }

        if (IsMessage(normalized) && _folders.TryGetValue(StoragePath.ParentOf(normalized), out var index))
        {
            index.Remove(StoragePath.NameOf(normalized));
            ScheduleSave();
        }
    }

    public async Task MoveAsync(string fromPath, string toPath, CancellationToken cancellationToken)
    {
        var from = StoragePath.Normalize(fromPath);
        var to = StoragePath.Normalize(toPath);
        IndexEntry? moved = null;
        if (IsMessage(from))
        {
            var fromIndex = await LoadAsync(StoragePath.ParentOf(from), cancellationToken);
            moved = fromIndex.Get(StoragePath.NameOf(from));
        }

        await _inner.MoveAsync(fromPath, toPath, cancellationToken);
        if (!IsMessage(from))
        {
            Forget(from); // a folder: its index went with it and is read again when needed
            Forget(to);
            return;
        }

        if (_folders.TryGetValue(StoragePath.ParentOf(from), out var source))
        {
            source.Remove(StoragePath.NameOf(from));
        }

        if (moved is not null && IsMessage(to))
        {
            var target = await LoadAsync(StoragePath.ParentOf(to), cancellationToken);
            target.Set(StoragePath.NameOf(to), moved);
        }

        ScheduleSave();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await SaveAllAsync(CancellationToken.None);
        }
        catch (Exception exception) when (exception is StorageException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            Log.Warning($"A mailbox index could not be saved ({exception.GetType().Name})");
        }

        _stopping.Dispose();
        await _inner.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>Writes every changed index now (the end of a run, tests); a save that waits is not needed any more.</summary>
    public async Task SaveAllAsync(CancellationToken cancellationToken)
    {
        Task pending;
        lock (_saveGate)
        {
            pending = _pendingSave;
        }

        await _stopping.CancelAsync();
        await pending;
        foreach (var (folder, index) in _folders)
        {
            await SaveAsync(folder, index, cancellationToken);
        }
    }

    // ---- The index -------------------------------------------------------------------------------------------------

    private static bool IsIndex(string path) => string.Equals(StoragePath.NameOf(path), IndexName, StringComparison.OrdinalIgnoreCase);

    /// <summary>A message the index keeps: an .eml outside the engine's own folder.</summary>
    private static bool IsMessage(string path) =>
        path.EndsWith(".eml", StringComparison.OrdinalIgnoreCase)
        && !StoragePath.IsInside(StoragePath.Normalize(path), ".thixsync", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(StoragePath.Normalize(path), ".thixsync", StringComparison.OrdinalIgnoreCase);

    private StorageEntry Apply(StorageEntry entry)
    {
        if (entry.IsFolder || !IsMessage(entry.Path))
        {
            return entry;
        }

        var path = StoragePath.Normalize(entry.Path);
        if (!_folders.TryGetValue(StoragePath.ParentOf(path), out var index) || index.Get(StoragePath.NameOf(path)) is not { } known)
        {
            return entry with { Tags = "" };
        }

        return entry with { Tags = ItemTags.Normalize(known.Tags), Modified = known.Received ?? entry.Modified };
    }

    private async Task<FolderIndex> LoadAsync(string folder, CancellationToken cancellationToken)
    {
        if (_folders.TryGetValue(folder, out var known))
        {
            await known.Loaded.Task.WaitAsync(cancellationToken);
            return known;
        }

        var index = new FolderIndex();
        var existing = _folders.GetOrAdd(folder, index);
        if (!ReferenceEquals(existing, index))
        {
            await existing.Loaded.Task.WaitAsync(cancellationToken);
            return existing;
        }

        try
        {
            var path = folder.Length == 0 ? IndexName : $"{folder}/{IndexName}";
            if (await _inner.GetAsync(path, cancellationToken) is { IsFolder: false })
            {
                await using var stream = await _inner.OpenReadAsync(path, cancellationToken);
                var file = await JsonSerializer.DeserializeAsync(stream, MailboxIndexJson.Default.MailboxIndexFile, cancellationToken);
                index.Fill(file?.Messages);
            }
        }
        catch (JsonException)
        {
            Log.Warning("A mailbox index could not be read; its flags are set again");
        }
        finally
        {
            index.Loaded.TrySetResult();
        }

        return index;
    }

    private void Forget(string folder)
    {
        foreach (var key in _folders.Keys.Where(key => string.Equals(key, folder, StringComparison.OrdinalIgnoreCase)
                     || StoragePath.IsInside(key, folder, StringComparison.OrdinalIgnoreCase)))
        {
            _folders.TryRemove(key, out _);
        }
    }

    private void ScheduleSave()
    {
        lock (_saveGate)
        {
            if (_saveScheduled)
            {
                return;
            }

            _saveScheduled = true;
            var previous = _pendingSave;
            var stopping = _stopping.Token;
            _pendingSave = Task.Run(async () =>
            {
                await previous;
                try
                {
                    await Task.Delay(SaveDelay, stopping);
                    lock (_saveGate)
                    {
                        _saveScheduled = false;
                    }

                    foreach (var (folder, index) in _folders)
                    {
                        await SaveAsync(folder, index, stopping);
                    }
                }
                catch (OperationCanceledException)
                {
                    // the storage is closing: SaveAllAsync writes it
                }
                catch (Exception exception) when (exception is StorageException or IOException or UnauthorizedAccessException)
                {
                    Log.Warning($"A mailbox index could not be saved ({exception.GetType().Name}); it is written again later");
                }
            });
        }
    }

    private async Task SaveAsync(string folder, FolderIndex index, CancellationToken cancellationToken)
    {
        await index.SaveGate.WaitAsync(cancellationToken);
        try
        {
            if (!index.TakeChanges(out var messages))
            {
                return;
            }

            try
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(new MailboxIndexFile { Messages = messages }, MailboxIndexJson.Default.MailboxIndexFile);
                using var stream = new MemoryStream(bytes);
                var path = folder.Length == 0 ? IndexName : $"{folder}/{IndexName}";
                await _inner.WriteAsync(path, stream, bytes.Length, AppClock.UtcNow, null, cancellationToken);
            }
            catch
            {
                index.MarkChanged(); // written next time
                throw;
            }
        }
        finally
        {
            index.SaveGate.Release();
        }
    }

    /// <summary>The index of one folder in memory.</summary>
    private sealed class FolderIndex
    {
        private readonly Lock _gate = new();
        private readonly SortedDictionary<string, IndexEntry> _messages = new(StringComparer.Ordinal);
        private bool _changed;

        public TaskCompletionSource Loaded { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SemaphoreSlim SaveGate { get; } = new(1, 1);

        public void Fill(Dictionary<string, IndexEntry>? messages)
        {
            if (messages is null)
            {
                return;
            }

            lock (_gate)
            {
                foreach (var (name, entry) in messages)
                {
                    _messages[name] = entry;
                }
            }
        }

        public IndexEntry? Get(string name)
        {
            lock (_gate)
            {
                return _messages.GetValueOrDefault(name);
            }
        }

        public void Set(string name, IndexEntry entry)
        {
            lock (_gate)
            {
                _messages[name] = entry;
                _changed = true;
            }
        }

        public void Remove(string name)
        {
            lock (_gate)
            {
                _changed |= _messages.Remove(name);
            }
        }

        public void MarkChanged()
        {
            lock (_gate)
            {
                _changed = true;
            }
        }

        public bool TakeChanges(out Dictionary<string, IndexEntry> messages)
        {
            lock (_gate)
            {
                messages = new Dictionary<string, IndexEntry>(_messages, StringComparer.Ordinal);
                var changed = _changed;
                _changed = false;
                return changed;
            }
        }
    }

    /// <summary>The same with the change feed of the storage inside.</summary>
    private sealed class WithChangeFeed(IStorage inner) : MailboxIndexStorage(inner), IChangeFeed
    {
        private IChangeFeed Feed => (IChangeFeed)Inner;

        public Task<string> GetCursorAsync(CancellationToken cancellationToken) => Feed.GetCursorAsync(cancellationToken);

        public Task<bool> HasChangesAsync(string cursor, CancellationToken cancellationToken) => Feed.HasChangesAsync(cursor, cancellationToken);
    }
}

/// <summary>The file <c>.mailbox.json</c>: per message file name its flags and when it arrived.</summary>
internal sealed record MailboxIndexFile
{
    [JsonPropertyName("format")]
    public string Format { get; init; } = "thixsync-mailbox-1";

    [JsonPropertyName("messages")]
    public Dictionary<string, IndexEntry> Messages { get; init; } = [];
}

/// <summary>One message of <c>.mailbox.json</c>.</summary>
internal sealed record IndexEntry
{
    /// <summary>The flags (<see cref="ItemTags"/>): "answered;seen".</summary>
    [JsonPropertyName("tags")]
    public string Tags { get; init; } = "";

    /// <summary>When the message arrived in the mailbox (IMAP INTERNALDATE, UTC).</summary>
    [JsonPropertyName("received")]
    public DateTimeOffset? Received { get; init; }
}

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(MailboxIndexFile))]
internal sealed partial class MailboxIndexJson : JsonSerializerContext;
