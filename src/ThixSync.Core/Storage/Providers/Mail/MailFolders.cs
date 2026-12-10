using MailKit;

namespace ThixSync.Core.Storage.Providers.Mail;

/// <summary>
/// The folders of a mailbox as ThixSync shows them: the special folders under fixed names, the same on every server
/// (<c>Posteingang</c>, <c>Gesendet</c>, <c>Entwürfe</c>, <c>Papierkorb</c>, <c>Spam</c>, <c>Archiv</c> – found by SPECIAL-USE,
/// RFC 6154, otherwise by their usual names), every other folder below them with its name made valid on every storage, '/' between
/// the levels. Virtual folders that only show messages of other folders again (Gmail's "All Mail", "Starred", "Important") are
/// left out, so nothing is copied twice.
/// </summary>
internal sealed class MailFolders
{
    public const string Inbox = "Posteingang";
    public const string Sent = "Gesendet";
    public const string Drafts = "Entwürfe";
    public const string Trash = "Papierkorb";
    public const string Junk = "Spam";
    public const string Archive = "Archiv";

    private static readonly Dictionary<string, string> KnownNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Sent"] = Sent, ["Sent Items"] = Sent, ["Sent Messages"] = Sent, ["Sent Mail"] = Sent, ["Gesendet"] = Sent,
        ["Gesendete Elemente"] = Sent, ["Gesendete Objekte"] = Sent, ["Gesendete Nachrichten"] = Sent,
        ["Drafts"] = Drafts, ["Draft"] = Drafts, ["Entwürfe"] = Drafts, ["Entwurf"] = Drafts,
        ["Trash"] = Trash, ["Deleted Items"] = Trash, ["Deleted Messages"] = Trash, ["Bin"] = Trash, ["Papierkorb"] = Trash,
        ["Gelöschte Elemente"] = Trash, ["Gelöschte Objekte"] = Trash,
        ["Junk"] = Junk, ["Spam"] = Junk, ["Junk E-Mail"] = Junk, ["Junk-E-Mail"] = Junk, ["Bulk Mail"] = Junk,
        ["Archive"] = Archive, ["Archiv"] = Archive, ["Archives"] = Archive,
    };

    private readonly Dictionary<string, MailFolderInfo> _byPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, MailFolderInfo> _byFullName = new(StringComparer.Ordinal);

    private MailFolders()
    {
    }

    /// <summary>Every folder (and every level above one), by display path.</summary>
    public IReadOnlyCollection<MailFolderInfo> All => _byPath.Values;

    /// <summary>The separator of the server ('/' or '.'), for folders created below the top level.</summary>
    public char Separator { get; private set; } = '/';

    /// <summary>The folders of the server, mapped. <paramref name="folders"/> are the server's folders (LIST), <paramref name="inbox"/> its INBOX.</summary>
    public static MailFolders From(IEnumerable<IMailFolder> folders, IMailFolder inbox)
    {
        var map = new MailFolders { Separator = inbox.DirectorySeparator == '\0' ? '/' : inbox.DirectorySeparator };
        // Gmail's "[Gmail]" is only a level that holds its special folders: no folder of its own
        var list = folders.Where(folder => folder.FullName.Length > 0
            && !(folder.Attributes.HasFlag(FolderAttributes.NoSelect) && folder.Name.StartsWith('[') && folder.Name.EndsWith(']'))).ToList();
        if (!list.Any(folder => IsInbox(folder.FullName)))
        {
            list.Insert(0, inbox);
        }

        // the special folders first: one folder per kind (the first one the server names)
        var specialOf = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in list)
        {
            var special = IsInbox(folder.FullName) ? Inbox : SpecialByAttribute(folder.Attributes);
            if (special is not null && taken.Add(special))
            {
                specialOf[folder.FullName] = special;
            }
        }

        foreach (var folder in list.Where(folder => !specialOf.ContainsKey(folder.FullName) && !IsVirtual(folder.Attributes)))
        {
            var leaf = folder.Name;
            if (IsDirectlyBelowTopOrInbox(folder) && KnownNames.TryGetValue(leaf, out var known) && taken.Add(known))
            {
                specialOf[folder.FullName] = known;
            }
        }

        foreach (var folder in list.OrderBy(folder => folder.FullName.Length))
        {
            if (IsVirtual(folder.Attributes) && !specialOf.ContainsKey(folder.FullName))
            {
                continue;
            }

            var display = map.DisplayOf(folder, specialOf);
            if (display is null)
            {
                continue;
            }

            var unique = display;
            for (var number = 2; map._byPath.TryGetValue(unique, out var existing) && existing.FullName is not null; number++)
            {
                unique = $"{display} ({number})";
            }

            var selectable = !folder.Attributes.HasFlag(FolderAttributes.NoSelect) && !folder.Attributes.HasFlag(FolderAttributes.NonExistent);
            var info = new MailFolderInfo(unique, folder.FullName, selectable, specialOf.GetValueOrDefault(folder.FullName));
            map._byPath[unique] = info;
            map._byFullName[folder.FullName] = info;
            map.AddParents(unique);
        }

        return map;
    }

    /// <summary>The folder at a display path, or null.</summary>
    public MailFolderInfo? Find(string path) => _byPath.GetValueOrDefault(StoragePath.Normalize(path));

    public MailFolderInfo? FindFullName(string fullName) => _byFullName.GetValueOrDefault(fullName);

    /// <summary>The folder of a special kind (<see cref="Trash"/> …), or null.</summary>
    public MailFolderInfo? Special(string kind) => _byPath.Values.FirstOrDefault(folder => folder.Special == kind && folder.FullName is not null);

    private static bool IsInbox(string fullName) => string.Equals(fullName, "INBOX", StringComparison.OrdinalIgnoreCase);

    /// <summary>The fixed name of a special folder by its SPECIAL-USE attribute.</summary>
    private static string? SpecialByAttribute(FolderAttributes attributes) =>
        attributes.HasFlag(FolderAttributes.Inbox) ? Inbox
        : attributes.HasFlag(FolderAttributes.Sent) ? Sent
        : attributes.HasFlag(FolderAttributes.Drafts) ? Drafts
        : attributes.HasFlag(FolderAttributes.Trash) ? Trash
        : attributes.HasFlag(FolderAttributes.Junk) ? Junk
        : attributes.HasFlag(FolderAttributes.Archive) ? Archive
        : null;

    /// <summary>Folders that only show messages of other folders again.</summary>
    private static bool IsVirtual(FolderAttributes attributes) =>
        attributes.HasFlag(FolderAttributes.All) || attributes.HasFlag(FolderAttributes.Flagged) || attributes.HasFlag(FolderAttributes.Important);

    private static bool IsDirectlyBelowTopOrInbox(IMailFolder folder)
    {
        var separator = folder.DirectorySeparator;
        var full = folder.FullName;
        if (separator == '\0' || !full.Contains(separator))
        {
            return true;
        }

        var parent = full[..full.LastIndexOf(separator)];
        return IsInbox(parent) || !parent.Contains(separator) && parent.StartsWith('[');
    }

    /// <summary>The display path of a server folder: its special name, or the path of its parent plus its cleaned name.</summary>
    private string? DisplayOf(IMailFolder folder, Dictionary<string, string> specialOf)
    {
        if (specialOf.TryGetValue(folder.FullName, out var special))
        {
            return special;
        }

        var separator = folder.DirectorySeparator;
        var segments = separator == '\0' ? [folder.FullName] : folder.FullName.Split(separator);
        var path = "";
        var full = "";
        foreach (var segment in segments)
        {
            full = full.Length == 0 ? segment : $"{full}{separator}{segment}";
            if (specialOf.TryGetValue(full, out var known))
            {
                path = known;
                continue;
            }

            if (full.Length < folder.FullName.Length && segment.StartsWith('[') && segment.EndsWith(']'))
            {
                continue; // Gmail's "[Gmail]" level is no folder of its own
            }

            var name = MessageNames.Clean(segment);
            path = path.Length == 0 ? name.Length == 0 ? "_" : name : $"{path}/{(name.Length == 0 ? "_" : name)}";
        }

        return path.Length == 0 ? null : path;
    }

    private void AddParents(string path)
    {
        for (var parent = StoragePath.ParentOf(path); parent.Length > 0; parent = StoragePath.ParentOf(parent))
        {
            if (!_byPath.ContainsKey(parent))
            {
                _byPath[parent] = new MailFolderInfo(parent, null, false, null);
            }
        }
    }
}

/// <summary>A folder of a mailbox: its display path, its name on the server (null: only a level above other folders), whether it holds messages.</summary>
internal sealed record MailFolderInfo(string Path, string? FullName, bool Selectable, string? Special);
