using MailKit.Security;
using ThixSync.Core.Models;
using ThixSync.Core.Storage.Providers.Network;

namespace ThixSync.Core.Storage.Providers.Mail;

/// <summary>
/// Mailboxes (docs/MAIL.md): any IMAP mailbox (server found from the address, <see cref="MailDiscovery"/>), Gmail with an app
/// password (labels kept), Microsoft 365 / Outlook.com with OAuth (XOAUTH2, step 5).
/// </summary>
public sealed class MailProvider : IStorageProvider, IFolderBrowser
{
    public IReadOnlyList<ConnectionKind> Kinds { get; } = [ConnectionKind.Imap, ConnectionKind.Gmail];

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
                Host = "imap.gmail.com",
                Port = 993,
                Security = SecureSocketOptions.SslOnConnect,
                UserName = email,
                Password = context.Secret,
                IsGmail = true,
            },
            _ => ImapSettings(context, email),
        };
        var root = StoragePath.Normalize(ServerPaths.RootOf(context));
        var display = $"imap://{settings.UserName}@{settings.Host}/{root}".TrimEnd('/');
        return new ImapStorage(settings, root, display, context.SaveSettingAsync);
    }

    private static MailSettings ImapSettings(StorageContext context, string email)
    {
        var connection = context.Connection;
        var host = connection.Get(ConnectionFields.Host).Trim();
        if (host.Length == 0)
        {
            throw new StorageException(StorageErrorKind.Unreachable, "Der IMAP-Server der Verbindung fehlt.");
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
