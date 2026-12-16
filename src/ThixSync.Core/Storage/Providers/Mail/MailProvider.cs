using MailKit.Security;
using ThixSync.Core.Models;
using ThixSync.Core.Storage.Providers.Network;
using ThixSync.Core.Storage.Providers.OAuth;

namespace ThixSync.Core.Storage.Providers.Mail;

/// <summary>
/// Mailboxes (docs/MAIL.md): any IMAP mailbox (server found from the address, <see cref="MailDiscovery"/>), Gmail with an app
/// password (labels kept), Microsoft 365 / Outlook.com with OAuth (XOAUTH2, step 5).
/// </summary>
public sealed class MailProvider : IStorageProvider, IFolderBrowser
{
    public IReadOnlyList<ConnectionKind> Kinds { get; } = [ConnectionKind.Imap, ConnectionKind.Gmail, ConnectionKind.Microsoft365Mail];

    /// <summary>The IMAP server of Exchange Online (Microsoft 365, Outlook.com, Hotmail); tests point it elsewhere.</summary>
    internal static (string Host, int Port, SecureSocketOptions Security) MicrosoftServer { get; set; } = ("outlook.office365.com", 993, SecureSocketOptions.SslOnConnect);

    /// <summary>The IMAP server of Gmail; tests point it elsewhere.</summary>
    internal static (string Host, int Port, SecureSocketOptions Security) GmailServer { get; set; } = ("imap.gmail.com", 993, SecureSocketOptions.SslOnConnect);

    public IStorage Open(StorageContext context) => OpenImap(context);

    public async Task<IReadOnlyList<string>> ListFoldersAsync(StorageContext context, string folder, CancellationToken cancellationToken)
    {
        await using var storage = OpenImap(context with { Folder = folder });
        await storage.ConnectAsync(createRoot: false, cancellationToken);
        var found = new SortedSet<string>(StringComparer.CurrentCultureIgnoreCase);
        await foreach (var entry in storage.ListFoldersOnlyAsync(cancellationToken))
        {
            found.Add(entry);
        }

        return [.. found];
    }

    internal static ImapStorage OpenImap(StorageContext context)
    {
        var connection = context.Connection;
        var email = connection.Get(ConnectionFields.Email).Trim();
        var settings = connection.Kind switch
        {
            ConnectionKind.Gmail => new MailSettings
            {
                Kind = ConnectionKind.Gmail,
                ConnectionId = connection.Id,
                Host = GmailServer.Host,
                Port = GmailServer.Port,
                Security = GmailServer.Security,
                UserName = email,
                Password = context.Secret,
                IsGmail = true,
            },
            ConnectionKind.Microsoft365Mail => MicrosoftSettings(context),
            _ => ImapSettings(context, email),
        };
        var root = StoragePath.Normalize(ServerPaths.RootOf(context));
        var display = $"imap://{settings.UserName}@{settings.Host}/{root}".TrimEnd('/');
        return new ImapStorage(settings, root, display, context.SaveSettingAsync);
    }

    /// <summary>Exchange Online over IMAP with an OAuth token (XOAUTH2); the account is the one signed in.</summary>
    private static MailSettings MicrosoftSettings(StorageContext context)
    {
        var connection = context.Connection;
        var tokens = OAuthTokenSource.For(context, OAuthApp.Require(ConnectionKind.Microsoft365Mail));
        var account = OAuthSecret.Parse(context.Secret)?.Account is { Length: > 0 } signedIn ? signedIn : connection.Get(ConnectionFields.SignedInAs);
        if (account.Length == 0)
        {
            throw new StorageException(StorageErrorKind.Authentication, F("„{0}“ ist noch nicht bei Microsoft angemeldet – bitte anmelden.", "“{0}” is not signed in to Microsoft yet – please sign in.", connection.Name));
        }

        return new MailSettings
        {
            Kind = ConnectionKind.Microsoft365Mail,
            ConnectionId = connection.Id,
            Host = MicrosoftServer.Host,
            Port = MicrosoftServer.Port,
            Security = MicrosoftServer.Security,
            UserName = account,
            AccessToken = async token => await tokens.GetAccessTokenAsync(token),
        };
    }

    private static MailSettings ImapSettings(StorageContext context, string email)
    {
        var connection = context.Connection;
        var host = connection.Get(ConnectionFields.Host).Trim();
        if (host.Length == 0)
        {
            throw new StorageException(StorageErrorKind.Unreachable, T("Der IMAP-Server der Verbindung fehlt.", "The IMAP server of the connection is missing."));
        }

        var security = ConnectionCatalog.Value(connection, ConnectionFields.MailSecurity) switch
        {
            "starttls" => SecureSocketOptions.StartTls,
            "none" => SecureSocketOptions.None,
            _ => SecureSocketOptions.SslOnConnect,
        };
        var user = connection.Get(ConnectionFields.UserName).Trim();
        return new MailSettings
        {
            Kind = connection.Kind,
            ConnectionId = connection.Id,
            Host = host,
            Port = ServerPaths.PortOf(connection, security == SecureSocketOptions.SslOnConnect ? 993 : 143),
            Security = security,
            UserName = user.Length > 0 ? user : email,
            Password = context.Secret,
            TrustedCertificate = connection.Get(ConnectionFields.CertificateHash),
            IsGmail = host.EndsWith("gmail.com", StringComparison.OrdinalIgnoreCase) || host.EndsWith("googlemail.com", StringComparison.OrdinalIgnoreCase),
        };
    }
}
