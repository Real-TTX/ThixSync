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
            F("Das Postfach auf {0} hat die Anmeldung abgelehnt – Benutzer und Passwort (bei Gmail, iCloud und Co. ein App-Passwort) prüfen.", "The mailbox on {0} refused the sign-in – check the user and password (for Gmail, iCloud and the like an app password).", host), exception),
        SslHandshakeException when trust.Refused => TlsTrust.Mismatch(host, exception),
        SslHandshakeException => new StorageException(StorageErrorKind.Unreachable, F("Keine sichere Verbindung zu {0} möglich (TLS).", "No secure connection to {0} possible (TLS).", host), exception),
        ImapCommandException command => FromResponse(command),
        FolderNotFoundException => new StorageException(StorageErrorKind.NotFound, T("Den Ordner gibt es in dem Postfach nicht mehr.", "The folder no longer exists in the mailbox."), exception),
        MessageNotFoundException => new StorageException(StorageErrorKind.NotFound, T("Die Nachricht ist nicht mehr im Postfach.", "The message is no longer in the mailbox."), exception),
        SocketException socket when socket.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.ConnectionRefused
            or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.TimedOut =>
            new StorageException(StorageErrorKind.Unreachable, F("Der Mailserver {0} ist nicht erreichbar.", "The mail server {0} is not reachable.", host), exception),
        SocketException or IOException or ImapProtocolException or ServiceNotConnectedException or ServiceNotAuthenticatedException or TimeoutException =>
            new StorageException(StorageErrorKind.Transient, T("Die Verbindung zum Postfach wurde unterbrochen.", "The connection to the mailbox was interrupted."), exception),
        NotSupportedException => new StorageException(StorageErrorKind.Unknown, T("Das kann dieser Mailserver nicht.", "This mail server cannot do that."), exception),
        _ => new StorageException(StorageErrorKind.Unknown, F("Fehler im Postfach: {0}", "Error in the mailbox: {0}", exception.GetType().Name), exception),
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
            return new StorageException(StorageErrorKind.QuotaExceeded, T("Das Postfach ist voll.", "The mailbox is full."), exception);
        }

        if (Says("[LIMIT]") || Says("[UNAVAILABLE]") || Says("too many") || Says("throttl") || Says("try again"))
        {
            return new StorageException(StorageErrorKind.RateLimited, T("Der Mailserver bittet, langsamer zu machen.", "The mail server asks to slow down."), exception) { RetryAfter = TimeSpan.FromSeconds(10) };
        }

        if (Says("[AUTHENTICATIONFAILED]") || Says("[AUTHORIZATIONFAILED]"))
        {
            return new StorageException(StorageErrorKind.Authentication, T("Das Postfach hat die Anmeldung abgelehnt.", "The mailbox refused the sign-in."), exception);
        }

        if (Says("[NONEXISTENT]") || Says("[TRYCREATE]"))
        {
            return new StorageException(StorageErrorKind.NotFound, T("Den Ordner gibt es in dem Postfach nicht.", "The folder does not exist in the mailbox."), exception);
        }

        if (Says("[NOPERM]") || Says("permission"))
        {
            return new StorageException(StorageErrorKind.AccessDenied, T("Das Postfach erlaubt das nicht.", "The mailbox does not allow that."), exception);
        }

        if (Says("[CANNOT]") || Says("[ALREADYEXISTS]") || Says("invalid"))
        {
            return new StorageException(StorageErrorKind.InvalidName, F("Das Postfach lehnt den Namen ab ({0}).", "The mailbox refuses the name ({0}).", Short(text)), exception);
        }

        return new StorageException(StorageErrorKind.Unknown, F("Das Postfach meldet: {0}", "The mailbox reports: {0}", Short(text)), exception);
    }

    private static string Short(string text) => text.Length > 160 ? text[..160] + "…" : text;
}
