using ThixSync.Core.Models;

namespace ThixSync.Core.Storage;

/// <summary>The kind of input of a field of a connection (the form draws it).</summary>
public enum FieldType
{
    Text = 0,
    Number = 1,
    Choice = 2,
    Toggle = 3,

    /// <summary>A folder of this computer (with "Durchsuchen …").</summary>
    LocalFolder = 4,

    /// <summary>A file of this computer (SSH key).</summary>
    LocalFile = 5,

    /// <summary>An address (https://…).</summary>
    Url = 6,

    /// <summary>Filled by the app (the signed-in account of an OAuth connection, the drive's id); shown read-only.</summary>
    ReadOnly = 7,
}

/// <summary>Where a field sits in the connection form (tabs).</summary>
public enum FieldTab
{
    General = 0,
    SignIn = 1,
    Advanced = 2,
}

/// <summary>How a connection signs in.</summary>
public enum AuthKind
{
    /// <summary>Nothing (this computer, a drive).</summary>
    None = 0,

    /// <summary>User name + password (the password is the secret).</summary>
    Password = 1,

    /// <summary>Key id + secret key (S3 family, Azure).</summary>
    AccessKey = 2,

    /// <summary>Sign-in in the browser (OAuth 2 with PKCE); the refresh token is the secret.</summary>
    OAuth = 3,

    /// <summary>A pairing code of the other computer (ThixSync Remote); the derived key is the secret.</summary>
    Pairing = 4,

    /// <summary>The MatCloud sign-in of the app (Einstellungen › Cloud); no secret of its own.</summary>
    MatCloud = 5,
}

public sealed record FieldChoice(string Value, string Label);

/// <summary>
/// One field of a connection type. <see cref="VisibleWhenKey"/>/<see cref="VisibleWhenValues"/> hide the field when another field
/// has a different value (the form shows only what makes sense, e.g. the key file only for key sign-in).
/// </summary>
public sealed record ConnectionField(string Key, string Label, FieldType Type)
{
    public bool Required { get; init; }

    public string Default { get; init; } = "";

    public string Placeholder { get; init; } = "";

    public string Help { get; init; } = "";

    public IReadOnlyList<FieldChoice> Choices { get; init; } = [];

    public FieldTab Tab { get; init; } = FieldTab.General;

    public string? VisibleWhenKey { get; init; }

    public IReadOnlyList<string> VisibleWhenValues { get; init; } = [];

    /// <summary>Whether the field applies with these settings.</summary>
    public bool IsVisible(IReadOnlyDictionary<string, string> settings, IReadOnlyList<ConnectionField> fields)
    {
        if (VisibleWhenKey is null)
        {
            return true;
        }

        var value = settings.TryGetValue(VisibleWhenKey, out var set) && set.Length > 0
            ? set
            : fields.FirstOrDefault(field => field.Key == VisibleWhenKey)?.Default ?? "";
        return VisibleWhenValues.Contains(value, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>A type of connection: name, group, icon, sign-in and fields (the type picker and the form are drawn from this).</summary>
public sealed record ConnectionType(ConnectionKind Kind, string Name, ConnectionGroup Group, string Icon, string Description)
{
    public AuthKind Auth { get; init; } = AuthKind.None;

    /// <summary>The label of the secret ("Passwort", "Secret Access Key" …); null: no secret field.</summary>
    public string? SecretLabel { get; init; }

    /// <summary>The secret field only shows when this field has one of these values (e.g. password only for password sign-in).</summary>
    public string? SecretVisibleWhenKey { get; init; }

    public IReadOnlyList<string> SecretVisibleWhenValues { get; init; } = [];

    /// <summary>The secret may be empty (an SSH key without passphrase, an anonymous FTP).</summary>
    public bool SecretOptional { get; init; }

    /// <summary>An optional secret is required after all when this field has one of <see cref="SecretRequiredWhenValues"/> (SSH: password sign-in).</summary>
    public string? SecretRequiredWhenKey { get; init; }

    public IReadOnlyList<string> SecretRequiredWhenValues { get; init; } = [];

    public IReadOnlyList<ConnectionField> Fields { get; init; } = [];

    /// <summary>Belongs to one computer (this computer, an external drive): the folders are only reachable there.</summary>
    public bool IsBoundToDevice { get; init; }

    /// <summary>How the folders of a pair are written for this type (hint in the form): "C:\Users\…", "/backup/Fotos" …</summary>
    public string FolderHint { get; init; } = T("/Ordner", "/Folder");

    /// <summary>The providers of this type are not ready on this platform (shown, but not selectable).</summary>
    public bool IsAvailable { get; init; } = true;

    /// <summary>Whether a secret must be given with these settings.</summary>
    public bool IsSecretRequired(IReadOnlyDictionary<string, string> settings)
    {
        if (!IsSecretVisible(settings))
        {
            return false;
        }

        if (!SecretOptional)
        {
            return true;
        }

        if (SecretRequiredWhenKey is null)
        {
            return false;
        }

        var value = settings.TryGetValue(SecretRequiredWhenKey, out var set) && set.Length > 0
            ? set
            : Fields.FirstOrDefault(field => field.Key == SecretRequiredWhenKey)?.Default ?? "";
        return SecretRequiredWhenValues.Contains(value, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsSecretVisible(IReadOnlyDictionary<string, string> settings)
    {
        if (SecretLabel is null)
        {
            return false;
        }

        if (SecretVisibleWhenKey is null)
        {
            return true;
        }

        var value = settings.TryGetValue(SecretVisibleWhenKey, out var set) && set.Length > 0
            ? set
            : Fields.FirstOrDefault(field => field.Key == SecretVisibleWhenKey)?.Default ?? "";
        return SecretVisibleWhenValues.Contains(value, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>The keys of the fields (stored in <see cref="Connection.Settings"/> and synced: never rename one).</summary>
public static class ConnectionFields
{
    public const string Host = "host";
    public const string Port = "port";
    public const string UserName = "user";
    public const string Domain = "domain";
    public const string Share = "share";
    public const string BasePath = "base";
    public const string Url = "url";
    public const string Protocol = "protocol";
    public const string AuthMethod = "auth";
    public const string PrivateKeyFile = "keyFile";
    public const string HostKey = "hostKey";
    public const string Encryption = "encryption";
    public const string Passive = "passive";
    public const string CertificateHash = "certificate";
    public const string Endpoint = "endpoint";
    public const string Region = "region";
    public const string Bucket = "bucket";
    public const string AccessKeyId = "accessKeyId";
    public const string PathStyle = "pathStyle";
    public const string StorageClass = "storageClass";
    public const string AccountName = "account";
    public const string Container = "container";
    public const string SiteUrl = "site";
    public const string Library = "library";
    public const string SharedDrive = "sharedDrive";
    public const string SignedInAs = "signedInAs";
    public const string VolumeLabel = "volumeLabel";
    public const string VolumeId = "volumeId";
    public const string NfsVersion = "nfsVersion";
    public const string RemoteDevice = "remoteDevice";
    public const string RemoteShare = "remoteShare";
    public const string Fingerprint = "fingerprint";
    public const string RsyncPath = "rsyncPath";
    public const string Email = "email";
    public const string MailSecurity = "mailSecurity";
}

/// <summary>
/// Every connection type ThixSync knows, with its fields. The UI draws the type picker and the form from here; the business layer
/// validates against it; the providers read the same keys.
/// </summary>
public static class ConnectionCatalog
{
    // The texts are German or English (CoreLanguage): the catalog is built once per language when it is first read in it, so the
    // instances stay the same while the language does (the program chooses it once at its start; the tests switch in one process).
    private static readonly Lazy<IReadOnlyList<ConnectionType>> German = new(Build);

    private static readonly Lazy<IReadOnlyList<ConnectionType>> English = new(Build);

    private static ConnectionField BasePath => new(ConnectionFields.BasePath, T("Basisordner", "Base folder"), FieldType.Text)
    {
        Placeholder = "/",
        Help = T("Alle Ordner der Aufträge liegen unter diesem Ordner (leer: ganz oben).", "All folders of the jobs are under this folder (empty: the very top)."),
        Tab = FieldTab.Advanced,
    };

    private static ConnectionField UserName => new(ConnectionFields.UserName, T("Benutzername", "User name"), FieldType.Text) { Required = true, Tab = FieldTab.SignIn };

    private static ConnectionField SignedInAs => new(ConnectionFields.SignedInAs, T("Angemeldet als", "Signed in as"), FieldType.ReadOnly) { Tab = FieldTab.SignIn };

    private static IReadOnlyList<FieldChoice> SshAuthChoices => [new("password", T("Passwort", "Password")), new("key", T("Schlüsseldatei", "Key file"))];

    private static ConnectionField Host(string placeholder, string label = "Server") =>
        new(ConnectionFields.Host, label, FieldType.Text) { Required = true, Placeholder = placeholder };

    private static ConnectionField Port(int port) =>
        new(ConnectionFields.Port, "Port", FieldType.Number) { Default = port.ToString(System.Globalization.CultureInfo.InvariantCulture), Tab = FieldTab.Advanced };

    private static ConnectionField[] SshSignIn() =>
    [
        new(ConnectionFields.AuthMethod, T("Anmeldung mit", "Sign in with"), FieldType.Choice) { Default = "password", Choices = SshAuthChoices, Tab = FieldTab.SignIn },
        new(ConnectionFields.PrivateKeyFile, T("Schlüsseldatei", "Key file"), FieldType.LocalFile)
        {
            Required = true,
            Placeholder = "~/.ssh/id_ed25519",
            Tab = FieldTab.SignIn,
            VisibleWhenKey = ConnectionFields.AuthMethod,
            VisibleWhenValues = ["key"],
        },
        new(ConnectionFields.HostKey, T("Fingerabdruck des Servers", "Server fingerprint"), FieldType.ReadOnly)
        {
            Help = T("Wird bei der ersten Verbindung gemerkt; ändert er sich, verbindet ThixSync nicht mehr (Schutz vor fremden Servern).",
                "Remembered at the first connection; if it changes, ThixSync no longer connects (protection against unknown servers)."),
            Tab = FieldTab.Advanced,
        },
    ];

    private static ConnectionField[] NasProtocol =>
    [
        new(ConnectionFields.Protocol, T("Protokoll", "Protocol"), FieldType.Choice)
        {
            Default = "smb",
            Choices = [new("smb", T("SMB (Netzwerkfreigabe)", "SMB (network share)")), new("webdav", "WebDAV (HTTPS)"), new("sftp", "SFTP (SSH)")],
        },
        new(ConnectionFields.Share, T("Freigabe", "Share"), FieldType.Text)
        {
            Required = true,
            Placeholder = "home",
            VisibleWhenKey = ConnectionFields.Protocol,
            VisibleWhenValues = ["smb"],
        },
        new(ConnectionFields.Port, "Port", FieldType.Number)
        {
            Placeholder = T("Standard des Protokolls", "Protocol default"),
            Tab = FieldTab.Advanced,
            VisibleWhenKey = ConnectionFields.Protocol,
            VisibleWhenValues = ["webdav", "sftp"],
        },
    ];

    private static ConnectionField Bucket(string label = "Bucket") => new(ConnectionFields.Bucket, label, FieldType.Text) { Required = true };

    private static ConnectionField KeyId(string label) => new(ConnectionFields.AccessKeyId, label, FieldType.Text) { Required = true, Tab = FieldTab.SignIn };

    private static ConnectionField Prefix => BasePath with { Label = T("Präfix (Ordner im Bucket)", "Prefix (folder in the bucket)") };

    /// <summary>The inbox under its fixed name (<c>MailFolders.Inbox</c>, a folder name on the disk: the same in every language).</summary>
    private const string MailFolderHint = "/Posteingang";

    private static ConnectionField MailAddress => new(ConnectionFields.Email, T("E-Mail-Adresse", "Email address"), FieldType.Text)
    {
        Required = true,
        Placeholder = "anna@example.com",
    };

    private static ConnectionField MailBasePath => BasePath with
    {
        Placeholder = "/",
        Help = T("Nur diesen Ordner des Postfachs und seine Unterordner (leer: das ganze Postfach).", "Only this folder of the mailbox and its subfolders (empty: the whole mailbox)."),
    };

    /// <summary>Every type, its texts in the language in force.</summary>
    public static IReadOnlyList<ConnectionType> All => IsGerman ? German.Value : English.Value;

    private static IReadOnlyList<ConnectionType> Build() =>
    [
        // ---- Local & network ------------------------------------------------------------------------------------------
        new(ConnectionKind.Local, T("Dieser Computer", "This computer"), ConnectionGroup.LocalAndNetwork, "monitor", T("Ordner auf diesem Windows-PC oder Mac", "Folders on this Windows PC or Mac"))
        {
            IsBoundToDevice = true,
            FolderHint = OperatingSystem.IsWindows() ? T(@"C:\Users\…\Dokumente", @"C:\Users\…\Documents") : "/Users/…/Documents",
        },
        new(ConnectionKind.ExternalDrive, T("Externes Laufwerk", "External drive"), ConnectionGroup.LocalAndNetwork, "hard-drive",
            T("USB-Stick oder externe Festplatte – erkannt am Laufwerk, nicht am Buchstaben", "USB stick or external hard drive – recognized by the drive, not by its letter"))
        {
            IsBoundToDevice = true,
            FolderHint = "/Backup",
            Fields =
            [
                new(ConnectionFields.VolumeLabel, T("Laufwerk", "Drive"), FieldType.Choice)
                {
                    Required = true,
                    Help = T("Das Laufwerk wird an seiner Kennung erkannt – egal unter welchem Buchstaben oder Pfad es gerade hängt.",
                        "The drive is recognized by its ID – whatever letter or path it is mounted at right now."),
                },
                new(ConnectionFields.VolumeId, T("Kennung", "ID"), FieldType.ReadOnly) { Tab = FieldTab.Advanced },
            ],
        },
        new(ConnectionKind.Smb, "SMB / CIFS", ConnectionGroup.LocalAndNetwork, "network", T("Windows-Freigabe, Samba, NAS über SMB", "Windows share, Samba, NAS over SMB"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort", "Password"),
            SecretOptional = true,
            FolderHint = T("/Ordner in der Freigabe", "/Folder in the share"),
            Fields =
            [
                Host(T("nas.local oder 192.168.1.10", "nas.local or 192.168.1.10")),
                new(ConnectionFields.Share, T("Freigabe", "Share"), FieldType.Text) { Required = true, Placeholder = T("daten", "data") },
                UserName with { Required = false, Help = T("Leer: die Anmeldung dieses Computers.", "Empty: the sign-in of this computer.") },
                new(ConnectionFields.Domain, T("Domäne", "Domain"), FieldType.Text) { Tab = FieldTab.SignIn, Placeholder = "WORKGROUP" },
                BasePath,
            ],
        },
        new(ConnectionKind.Nfs, "NFS", ConnectionGroup.LocalAndNetwork, "server", T("Unix-Netzwerkdateisystem (Linux-Server, NAS)", "Unix network file system (Linux server, NAS)"))
        {
            FolderHint = T("/Ordner im Export", "/Folder in the export"),
            Fields =
            [
                Host("nas.local"),
                new(ConnectionFields.Share, "Export", FieldType.Text) { Required = true, Placeholder = T("/volume1/daten", "/volume1/data") },
                new(ConnectionFields.NfsVersion, T("NFS-Version", "NFS version"), FieldType.Choice)
                {
                    Default = "auto",
                    Choices = [new("auto", T("Automatisch", "Automatic")), new("3", "NFSv3"), new("4", "NFSv4")],
                    Tab = FieldTab.Advanced,
                },
                BasePath,
            ],
        },
        new(ConnectionKind.Synology, "Synology NAS", ConnectionGroup.LocalAndNetwork, "database", T("DiskStation über SMB, WebDAV oder SFTP", "DiskStation over SMB, WebDAV or SFTP"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort", "Password"),
            Fields = [Host("diskstation.local"), .. NasProtocol, UserName, BasePath],
        },
        new(ConnectionKind.Qnap, "QNAP NAS", ConnectionGroup.LocalAndNetwork, "database", T("QNAP über SMB, WebDAV oder SFTP", "QNAP over SMB, WebDAV or SFTP"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort", "Password"),
            Fields = [Host("qnap.local"), .. NasProtocol, UserName, BasePath],
        },

        // ---- Servers & protocols --------------------------------------------------------------------------------------
        new(ConnectionKind.Sftp, "SFTP / SSH", ConnectionGroup.Servers, "terminal", T("Jeder SSH-Server (Linux, NAS, Hosting)", "Any SSH server (Linux, NAS, hosting)"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort / Passphrase", "Password / passphrase"),
            SecretOptional = true,
            SecretRequiredWhenKey = ConnectionFields.AuthMethod,
            SecretRequiredWhenValues = ["password"],
            Fields = [Host("server.example.com"), Port(22), UserName, .. SshSignIn(), BasePath],
        },
        new(ConnectionKind.Ftp, "FTP / FTPS", ConnectionGroup.Servers, "upload", T("FTP-Server, auf Wunsch verschlüsselt (TLS)", "FTP server, encrypted if you like (TLS)"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort", "Password"),
            SecretOptional = true,
            Fields =
            [
                Host("ftp.example.com"),
                new(ConnectionFields.Encryption, T("Verschlüsselung", "Encryption"), FieldType.Choice)
                {
                    Default = "explicit",
                    Choices = [new("explicit", T("FTPS explizit (empfohlen)", "Explicit FTPS (recommended)")), new("implicit", T("FTPS implizit", "Implicit FTPS")), new("none", T("Keine (unsicher)", "None (insecure)"))],
                },
                Port(21),
                UserName with { Help = T("Leer: anonym.", "Empty: anonymous."), Required = false },
                new(ConnectionFields.Passive, T("Passiver Modus", "Passive mode"), FieldType.Toggle) { Default = "true", Tab = FieldTab.Advanced },
                new(ConnectionFields.CertificateHash, T("Zertifikat", "Certificate"), FieldType.ReadOnly)
                {
                    Help = T("Ein selbst signiertes Zertifikat wird bei der ersten Verbindung bestätigt und gemerkt.", "A self-signed certificate is confirmed and remembered at the first connection."),
                    Tab = FieldTab.Advanced,
                },
                BasePath,
            ],
        },
        new(ConnectionKind.WebDav, "WebDAV / HTTPS", ConnectionGroup.Servers, "globe", T("Jeder WebDAV-Server", "Any WebDAV server"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort", "Password"),
            SecretOptional = true,
            Fields =
            [
                new(ConnectionFields.Url, T("Adresse", "Address"), FieldType.Url) { Required = true, Placeholder = "https://dav.example.com/files/" },
                UserName with { Required = false },
                BasePath,
            ],
        },
        new(ConnectionKind.RsyncSsh, T("rsync über SSH", "rsync over SSH"), ConnectionGroup.Servers, "route",
            T("SSH-Server mit rsync: schnelles Auflisten und Prüfsummen auf dem Server", "SSH server with rsync: fast listing and checksums on the server"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort / Passphrase", "Password / passphrase"),
            SecretOptional = true,
            SecretRequiredWhenKey = ConnectionFields.AuthMethod,
            SecretRequiredWhenValues = ["password"],
            Fields =
            [
                Host("server.example.com"), Port(22), UserName, .. SshSignIn(),
                new(ConnectionFields.RsyncPath, T("rsync auf dem Server", "rsync on the server"), FieldType.Text) { Placeholder = "rsync", Tab = FieldTab.Advanced },
                BasePath,
            ],
        },
        new(ConnectionKind.HetznerStorageBox, "Hetzner Storage Box", ConnectionGroup.Servers, "box", T("Storage Box über SFTP (Port 23) oder WebDAV", "Storage Box over SFTP (port 23) or WebDAV"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort", "Password"),
            Fields =
            [
                new(ConnectionFields.UserName, T("Benutzername", "User name"), FieldType.Text)
                {
                    Required = true,
                    Placeholder = T("u123456 oder u123456-sub1", "u123456 or u123456-sub1"),
                    Help = T("Der Server ergibt sich daraus: u123456.your-storagebox.de (Unterkonto: u123456-sub1.your-storagebox.de).",
                        "The server follows from it: u123456.your-storagebox.de (subaccount: u123456-sub1.your-storagebox.de)."),
                },
                new(ConnectionFields.Protocol, T("Protokoll", "Protocol"), FieldType.Choice)
                {
                    Default = "sftp",
                    Choices = [new("sftp", T("SFTP (Port 23, empfohlen)", "SFTP (port 23, recommended)")), new("webdav", "WebDAV (HTTPS)")],
                },
                new(ConnectionFields.Host, "Server", FieldType.Text) { Placeholder = T("automatisch", "automatic"), Tab = FieldTab.Advanced },
                BasePath,
            ],
        },

        // ---- Cloud storage --------------------------------------------------------------------------------------------
        new(ConnectionKind.S3, T("Amazon S3 / S3-kompatibel", "Amazon S3 / S3-compatible"), ConnectionGroup.Cloud, "cloud", "AWS S3, MinIO, Ceph, IONOS, Cloudflare R2 …")
        {
            Auth = AuthKind.AccessKey,
            SecretLabel = "Secret Access Key",
            FolderHint = T("/Präfix", "/Prefix"),
            Fields =
            [
                Bucket(),
                new(ConnectionFields.Region, "Region", FieldType.Text) { Default = "eu-central-1", Placeholder = "eu-central-1" },
                new(ConnectionFields.Endpoint, T("Endpunkt", "Endpoint"), FieldType.Url)
                {
                    Placeholder = T("leer für AWS · https://minio.example.com", "empty for AWS · https://minio.example.com"),
                    Help = T("Nur für S3-kompatible Anbieter.", "Only for S3-compatible providers."),
                    Tab = FieldTab.Advanced,
                },
                KeyId("Access Key ID"),
                new(ConnectionFields.PathStyle, T("Pfad-Adressierung (MinIO)", "Path-style addressing (MinIO)"), FieldType.Toggle) { Default = "false", Tab = FieldTab.Advanced },
                new(ConnectionFields.StorageClass, T("Speicherklasse", "Storage class"), FieldType.Choice)
                {
                    Default = "STANDARD",
                    Choices = [new("STANDARD", "Standard"), new("STANDARD_IA", "Standard-IA"), new("INTELLIGENT_TIERING", "Intelligent-Tiering"), new("GLACIER_IR", "Glacier Instant Retrieval")],
                    Tab = FieldTab.Advanced,
                },
                Prefix,
            ],
        },
        new(ConnectionKind.GoogleDrive, "Google Drive", ConnectionGroup.Cloud, "cloud", T("Meine Ablage oder eine geteilte Ablage", "My Drive or a shared drive"))
        {
            Auth = AuthKind.OAuth,
            Fields =
            [
                SignedInAs,
                new(ConnectionFields.SharedDrive, T("Geteilte Ablage", "Shared drive"), FieldType.Text) { Placeholder = T("leer: Meine Ablage", "empty: My Drive"), Tab = FieldTab.Advanced },
                BasePath,
            ],
        },
        new(ConnectionKind.OneDrive, "Microsoft OneDrive", ConnectionGroup.Cloud, "cloud", T("OneDrive privat oder OneDrive for Business", "OneDrive personal or OneDrive for Business"))
        {
            Auth = AuthKind.OAuth,
            Fields = [SignedInAs, BasePath],
        },
        new(ConnectionKind.SharePoint, "SharePoint", ConnectionGroup.Cloud, "users", T("Dokumentbibliothek einer SharePoint-Website (Microsoft 365)", "Document library of a SharePoint site (Microsoft 365)"))
        {
            Auth = AuthKind.OAuth,
            Fields =
            [
                SignedInAs,
                new(ConnectionFields.SiteUrl, T("Website", "Site"), FieldType.Url) { Required = true, Placeholder = T("https://firma.sharepoint.com/sites/Team", "https://company.sharepoint.com/sites/Team") },
                new(ConnectionFields.Library, T("Bibliothek", "Library"), FieldType.Text) { Default = "Dokumente", Placeholder = "Dokumente" },
                BasePath,
            ],
        },
        new(ConnectionKind.Dropbox, "Dropbox", ConnectionGroup.Cloud, "box", T("Dropbox Basic, Plus und Business", "Dropbox Basic, Plus and Business"))
        {
            Auth = AuthKind.OAuth,
            Fields = [SignedInAs, BasePath],
        },
        new(ConnectionKind.Nextcloud, "Nextcloud / ownCloud", ConnectionGroup.Cloud, "cloud", T("Über WebDAV, mit App-Passwort", "Over WebDAV, with an app password"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("App-Passwort", "App password"),
            Fields =
            [
                new(ConnectionFields.Url, "Server", FieldType.Url) { Required = true, Placeholder = "https://cloud.example.com" },
                UserName,
                BasePath,
            ],
        },
        new(ConnectionKind.BackblazeB2, "Backblaze B2", ConnectionGroup.Cloud, "archive", T("B2 Cloud Storage (S3-kompatible Schnittstelle)", "B2 Cloud Storage (S3-compatible interface)"))
        {
            Auth = AuthKind.AccessKey,
            SecretLabel = "Application Key",
            FolderHint = T("/Präfix", "/Prefix"),
            Fields =
            [
                Bucket(),
                new(ConnectionFields.Region, "Region", FieldType.Text) { Required = true, Default = "eu-central-003", Placeholder = "eu-central-003" },
                KeyId("Key ID"),
                Prefix,
            ],
        },
        new(ConnectionKind.Wasabi, "Wasabi", ConnectionGroup.Cloud, "archive", "Wasabi Hot Cloud Storage")
        {
            Auth = AuthKind.AccessKey,
            SecretLabel = "Secret Key",
            FolderHint = T("/Präfix", "/Prefix"),
            Fields =
            [
                Bucket(),
                new(ConnectionFields.Region, "Region", FieldType.Choice)
                {
                    Default = "eu-central-1",
                    Choices =
                    [
                        new("eu-central-1", "Amsterdam (eu-central-1)"), new("eu-central-2", "Frankfurt (eu-central-2)"), new("eu-west-1", "London (eu-west-1)"),
                        new("eu-west-2", "Paris (eu-west-2)"), new("us-east-1", "N. Virginia (us-east-1)"), new("us-east-2", "N. Virginia (us-east-2)"),
                        new("us-central-1", "Texas (us-central-1)"), new("us-west-1", "Oregon (us-west-1)"), new("ap-northeast-1", T("Tokio (ap-northeast-1)", "Tokyo (ap-northeast-1)")),
                    ],
                },
                KeyId("Access Key"),
                Prefix,
            ],
        },
        new(ConnectionKind.AzureBlob, "Azure Blob Storage", ConnectionGroup.Cloud, "cloud", T("Container eines Azure-Speicherkontos", "Container of an Azure storage account"))
        {
            Auth = AuthKind.AccessKey,
            SecretLabel = T("Kontoschlüssel oder SAS-Token", "Account key or SAS token"),
            FolderHint = T("/Präfix", "/Prefix"),
            Fields =
            [
                new(ConnectionFields.AccountName, T("Speicherkonto", "Storage account"), FieldType.Text) { Required = true, Placeholder = T("meinkonto", "myaccount") },
                new(ConnectionFields.Container, "Container", FieldType.Text) { Required = true, Placeholder = "backup" },
                new(ConnectionFields.AuthMethod, T("Anmeldung mit", "Sign in with"), FieldType.Choice)
                {
                    Default = "key",
                    Choices = [new("key", T("Kontoschlüssel", "Account key")), new("sas", T("SAS-Token", "SAS token"))],
                    Tab = FieldTab.SignIn,
                },
                new(ConnectionFields.Endpoint, T("Endpunkt", "Endpoint"), FieldType.Url) { Placeholder = T("leer: https://<konto>.blob.core.windows.net", "empty: https://<account>.blob.core.windows.net"), Tab = FieldTab.Advanced },
                Prefix,
            ],
        },
        new(ConnectionKind.GoogleCloudStorage, "Google Cloud Storage", ConnectionGroup.Cloud, "cloud", T("Bucket über die S3-kompatible XML-Schnittstelle (HMAC-Schlüssel)", "Bucket over the S3-compatible XML interface (HMAC key)"))
        {
            Auth = AuthKind.AccessKey,
            SecretLabel = T("HMAC-Secret", "HMAC secret"),
            FolderHint = T("/Präfix", "/Prefix"),
            Fields = [Bucket(), KeyId(T("HMAC-Zugriffsschlüssel", "HMAC access key")), Prefix],
        },
        new(ConnectionKind.Mega, "MEGA", ConnectionGroup.Cloud, "lock", T("Ende-zu-Ende-verschlüsselter Cloud-Speicher", "End-to-end encrypted cloud storage"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort", "Password"),
            Fields = [UserName with { Label = T("E-Mail", "Email") }, BasePath],
        },
        new(ConnectionKind.PCloud, "pCloud", ConnectionGroup.Cloud, "cloud", T("pCloud (Rechenzentrum EU oder USA)", "pCloud (data center EU or USA)"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort", "Password"),
            Fields =
            [
                new(ConnectionFields.Region, T("Rechenzentrum", "Data center"), FieldType.Choice) { Default = "eu", Choices = [new("eu", T("Europa", "Europe")), new("us", "USA")] },
                UserName with { Label = T("E-Mail", "Email") },
                BasePath,
            ],
        },
        new(ConnectionKind.Box, "Box", ConnectionGroup.Cloud, "box", T("Box.com für Teams und Unternehmen", "Box.com for teams and businesses"))
        {
            Auth = AuthKind.OAuth,
            Fields = [SignedInAs, BasePath],
        },
        new(ConnectionKind.Seafile, "Seafile", ConnectionGroup.Cloud, "layers", T("Bibliothek eines Seafile-Servers", "Library of a Seafile server"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort", "Password"),
            Fields =
            [
                new(ConnectionFields.Url, "Server", FieldType.Url) { Required = true, Placeholder = "https://seafile.example.com" },
                UserName with { Label = T("E-Mail / Benutzer", "Email / user") },
                new(ConnectionFields.Library, T("Bibliothek", "Library"), FieldType.Text) { Required = true, Placeholder = T("Meine Bibliothek", "My Library") },
                BasePath,
            ],
        },

        // ---- ThixApps -------------------------------------------------------------------------------------------------
        new(ConnectionKind.ThixSyncRemote, "ThixSync Remote", ConnectionGroup.ThixApps, "link", T("Ein anderer Computer mit ThixSync (PC zu PC, verschlüsselt)", "Another computer with ThixSync (PC to PC, encrypted)"))
        {
            Auth = AuthKind.Pairing,
            SecretLabel = T("Kopplungscode", "Pairing code"),
            FolderHint = T("/Ordner in der Freigabe", "/Folder in the share"),
            Fields =
            [
                Host(T("anna-pc.local oder 192.168.1.20", "anna-pc.local or 192.168.1.20"), "Computer"),
                Port(Remote.RemoteProtocol.DefaultPort),
                new(ConnectionFields.RemoteShare, T("Freigabe", "Share"), FieldType.Text)
                {
                    Required = true,
                    Placeholder = T("Dokumente", "Documents"),
                    Help = T("Der Name einer Freigabe auf dem anderen Computer (dort: Einstellungen › Remote).", "The name of a share on the other computer (there: Settings › Remote)."),
                },
                new(ConnectionFields.RemoteDevice, T("Gerät", "Device"), FieldType.ReadOnly) { Tab = FieldTab.Advanced },
                new(ConnectionFields.Fingerprint, T("Fingerabdruck", "Fingerprint"), FieldType.ReadOnly) { Tab = FieldTab.Advanced },
            ],
        },
        new(ConnectionKind.MatCloud, "MatCloud", ConnectionGroup.ThixApps, "cloud", T("MatDrive deines MatCloud-Kontos (Anmeldung aus Einstellungen › Cloud)", "MatDrive of your MatCloud account (sign-in from Settings › Cloud)"))
        {
            Auth = AuthKind.MatCloud,
            Fields = [SignedInAs, BasePath],
        },

        // ---- E-Mail (docs/MAIL.md) ------------------------------------------------------------------------------------
        new(ConnectionKind.Imap, T("IMAP-Postfach", "IMAP mailbox"), ConnectionGroup.Mail, "mail",
            T("Jedes Postfach mit IMAP: Strato, IONOS, GMX, web.de, T-Online, iCloud …", "Any mailbox with IMAP: Strato, IONOS, GMX, web.de, T-Online, iCloud …"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("Passwort / App-Passwort", "Password / app password"),
            FolderHint = MailFolderHint,
            Fields =
            [
                MailAddress,
                Host("imap.example.com", T("IMAP-Server", "IMAP server")) with { Help = T("Wird aus der Adresse gefunden (Server finden).", "Found from the address (Find server).") },
                new(ConnectionFields.MailSecurity, T("Verschlüsselung", "Encryption"), FieldType.Choice)
                {
                    Default = "ssl",
                    Choices = [new("ssl", T("SSL/TLS (Port 993, empfohlen)", "SSL/TLS (port 993, recommended)")), new("starttls", T("STARTTLS (Port 143)", "STARTTLS (port 143)")), new("none", T("Keine (unsicher)", "None (insecure)"))],
                    Tab = FieldTab.Advanced,
                },
                new(ConnectionFields.Port, "Port", FieldType.Number) { Placeholder = T("Standard der Verschlüsselung", "Encryption default"), Tab = FieldTab.Advanced },
                UserName with { Required = false, Help = T("Leer: die E-Mail-Adresse.", "Empty: the email address.") },
                new(ConnectionFields.CertificateHash, T("Zertifikat", "Certificate"), FieldType.ReadOnly)
                {
                    Help = T("Ein selbst signiertes Zertifikat wird bei der ersten Verbindung bestätigt und gemerkt.", "A self-signed certificate is confirmed and remembered at the first connection."),
                    Tab = FieldTab.Advanced,
                },
                MailBasePath,
            ],
        },
        new(ConnectionKind.Gmail, "Gmail / Google Workspace", ConnectionGroup.Mail, "mail", T("Gmail mit App-Passwort – Labels bleiben erhalten", "Gmail with an app password – labels are kept"))
        {
            Auth = AuthKind.Password,
            SecretLabel = T("App-Passwort", "App password"),
            FolderHint = MailFolderHint,
            Fields =
            [
                MailAddress with
                {
                    Help = T("Das App-Passwort gibt es unter myaccount.google.com › Sicherheit › App-Passwörter (dafür muss die Bestätigung in zwei Schritten an sein).",
                        "You get the app password at myaccount.google.com › Security › App passwords (2-Step Verification must be on for it)."),
                },
                MailBasePath,
            ],
        },
        new(ConnectionKind.Microsoft365Mail, "Microsoft 365 / Outlook.com", ConnectionGroup.Mail, "mail", T("Exchange Online, Outlook.com, Hotmail – Anmeldung im Browser", "Exchange Online, Outlook.com, Hotmail – sign-in in the browser"))
        {
            Auth = AuthKind.OAuth,
            FolderHint = MailFolderHint,
            Fields = [SignedInAs, MailBasePath],
        },
    ];

    public static ConnectionType Get(ConnectionKind kind) =>
        All.FirstOrDefault(type => type.Kind == kind) ?? throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unbekannter Verbindungstyp");

    public static string GroupName(ConnectionGroup group) => group switch
    {
        ConnectionGroup.LocalAndNetwork => T("Lokal & Netzwerk", "Local & network"),
        ConnectionGroup.Servers => T("Server & Protokolle", "Servers & protocols"),
        ConnectionGroup.Cloud => T("Cloud-Speicher", "Cloud storage"),
        ConnectionGroup.ThixApps => "ThixApps",
        ConnectionGroup.Mail => T("E-Mail", "Email"),
        _ => group.ToString(),
    };

    /// <summary>The value of a field with its default.</summary>
    public static string Value(Connection connection, string key)
    {
        var value = connection.Get(key);
        if (value.Length > 0)
        {
            return value;
        }

        return Get(connection.Kind).Fields.FirstOrDefault(field => field.Key == key)?.Default ?? "";
    }
}
