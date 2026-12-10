using System.Net.Sockets;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using ThixSync.Core.Storage.Providers.Network;

namespace ThixSync.Core.Storage.Providers.Mail;

/// <summary>What a failure of MailKit means for the engine (<see cref="StorageErrorKind"/>), with a German message without secrets.</summary>
internal static class MailErrors
{
    public static StorageException Map(Exception exception, TlsTrust trust, string host) => exception switch
    {
        StorageException storage => storage,
        AuthenticationException => new StorageException(StorageErrorKind.Authentication,
            $"Das Postfach auf {host} hat die Anmeldung abgelehnt – Benutzer und Passwort (bei Gmail, iCloud und Co. ein App-Passwort) prüfen.", exception),
        SslHandshakeException when trust.Refused => TlsTrust.Mismatch(host, exception),
        SslHandshakeException => new StorageException(StorageErrorKind.Unreachable, $"Keine sichere Verbindung zu {host} möglich (TLS).", exception),
        ImapCommandException command => FromResponse(command),
        FolderNotFoundException => new StorageException(StorageErrorKind.NotFound, "Den Ordner gibt es in dem Postfach nicht mehr.", exception),
        MessageNotFoundException => new StorageException(StorageErrorKind.NotFound, "Die Nachricht ist nicht mehr im Postfach.", exception),
        SocketException socket when socket.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.ConnectionRefused
            or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.TimedOut =>
            new StorageException(StorageErrorKind.Unreachable, $"Der Mailserver {host} ist nicht erreichbar.", exception),
        SocketException or IOException or ImapProtocolException or ServiceNotConnectedException or ServiceNotAuthenticatedException or TimeoutException =>
            new StorageException(StorageErrorKind.Transient, "Die Verbindung zum Postfach wurde unterbrochen.", exception),
        NotSupportedException => new StorageException(StorageErrorKind.Unknown, "Das kann dieser Mailserver nicht.", exception),
        _ => new StorageException(StorageErrorKind.Unknown, $"Fehler im Postfach: {exception.GetType().Name}", exception),
    };

    /// <summary>The connection is in an unknown state afterwards: it is not used again.</summary>
    public static bool BreaksConnection(Exception exception) =>
        exception is IOException or SocketException or ImapProtocolException or ServiceNotConnectedException or ServiceNotAuthenticatedException
            or TimeoutException or SslHandshakeException;

    private static StorageException FromResponse(ImapCommandException exception)
    {
        var text = exception.ResponseText ?? exception.Message;
        bool Says(string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);
        if (Says("[OVERQUOTA]") || Says("quota"))
        {
            return new StorageException(StorageErrorKind.QuotaExceeded, "Das Postfach ist voll.", exception);
        }

        if (Says("[LIMIT]") || Says("[UNAVAILABLE]") || Says("too many") || Says("throttl") || Says("try again"))
        {
            return new StorageException(StorageErrorKind.RateLimited, "Der Mailserver bittet, langsamer zu machen.", exception) { RetryAfter = TimeSpan.FromSeconds(10) };
        }

        if (Says("[AUTHENTICATIONFAILED]") || Says("[AUTHORIZATIONFAILED]"))
        {
            return new StorageException(StorageErrorKind.Authentication, "Das Postfach hat die Anmeldung abgelehnt.", exception);
        }

        if (Says("[NONEXISTENT]") || Says("[TRYCREATE]"))
        {
            return new StorageException(StorageErrorKind.NotFound, "Den Ordner gibt es in dem Postfach nicht.", exception);
        }

        if (Says("[NOPERM]") || Says("permission"))
        {
            return new StorageException(StorageErrorKind.AccessDenied, "Das Postfach erlaubt das nicht.", exception);
        }

        if (Says("[CANNOT]") || Says("[ALREADYEXISTS]") || Says("invalid"))
        {
            return new StorageException(StorageErrorKind.InvalidName, $"Das Postfach lehnt den Namen ab ({Short(text)}).", exception);
        }

        return new StorageException(StorageErrorKind.Unknown, $"Das Postfach meldet: {Short(text)}", exception);
    }

    private static string Short(string text) => text.Length > 160 ? text[..160] + "…" : text;
}
