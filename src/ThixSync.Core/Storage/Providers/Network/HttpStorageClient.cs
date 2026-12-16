using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using ThixSync.Core.Infrastructure;

namespace ThixSync.Core.Storage.Providers.Network;

/// <summary>
/// The HTTP side of the server providers (WebDAV, Nextcloud, Seafile): one HttpClient per opened storage over one
/// SocketsHttpHandler (keep-alive, as many connections per server as the storage works in parallel, HTTP/2 over TLS when the
/// server offers it), and the mapping of HTTP answers to <see cref="StorageException"/>.
/// </summary>
internal static class HttpStorageClient
{
    /// <summary>Tests: a handler of their own instead of the network (a fake WebDAV or Seafile server).</summary>
    internal static Func<HttpMessageHandler>? HandlerForTests { get; set; }

    /// <summary>How long a metadata request (listing, folder, delete, move) may take; transfers have no limit.</summary>
    public static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(120);

    /// <param name="trust">The certificate check (a self-signed certificate of a NAS is trusted on first use); null: the usual check only.</param>
    public static HttpClient Create(int parallelism, TlsTrust? trust)
    {
        HttpMessageHandler handler = HandlerForTests?.Invoke() ?? new SocketsHttpHandler
        {
            MaxConnectionsPerServer = Math.Max(1, parallelism),
            EnableMultipleHttp2Connections = true,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            ConnectTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = false,
            UseCookies = true,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) => trust?.Validate(certificate, errors) ?? errors == SslPolicyErrors.None,
            },
        };
        var client = new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan,
            DefaultRequestVersion = HttpVersion.Version20,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower,
        };
        client.DefaultRequestHeaders.UserAgent.TryParseAdd($"ThixSync/{AppInfo.Version}");
        return client;
    }

    /// <summary>"Basic …" for a user and password (UTF-8, as every current server expects).</summary>
    public static AuthenticationHeaderValue Basic(string user, string password) =>
        new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));

    /// <summary>A failed HTTP answer as a <see cref="StorageException"/> (German, with the relative path only).</summary>
    public static StorageException Map(HttpResponseMessage response, string path, string? what = null)
    {
        var where = path.Length == 0 ? "" : $" ({path})";
        var code = (int)response.StatusCode;
        return code switch
        {
            401 => new StorageException(StorageErrorKind.Authentication, T("Die Anmeldung wurde abgelehnt – stimmen Benutzername und Passwort?", "The sign-in was refused – are the user name and password correct?")),
            403 => new StorageException(StorageErrorKind.AccessDenied, F("Kein Zugriff{0}.", "No access{0}.", where)),
            404 or 410 => new StorageException(StorageErrorKind.NotFound, F("Nicht gefunden{0}.", "Not found{0}.", where)),
            409 => new StorageException(StorageErrorKind.NotFound, F("Der übergeordnete Ordner fehlt{0}.", "The parent folder is missing{0}.", where)),
            413 => new StorageException(StorageErrorKind.QuotaExceeded, F("Die Datei ist für den Server zu groß{0}.", "The file is too large for the server{0}.", where)),
            414 or 400 when what == "name" => new StorageException(StorageErrorKind.InvalidName, F("Der Server nimmt diesen Namen nicht an{0}.", "The server does not accept this name{0}.", where)),
            423 => new StorageException(StorageErrorKind.Locked, F("Die Datei ist auf dem Server gesperrt{0}.", "The file is locked on the server{0}.", where)),
            429 => new StorageException(StorageErrorKind.RateLimited, T("Der Server bittet um eine Pause (zu viele Anfragen).", "The server asks for a pause (too many requests).")) { RetryAfter = RetryAfterOf(response) },
            507 => new StorageException(StorageErrorKind.QuotaExceeded, T("Auf dem Server ist kein Platz mehr (Speicher voll oder Kontingent erreicht).", "There is no space left on the server (storage full or quota reached).")),
            503 when RetryAfterOf(response) is { } wait => new StorageException(StorageErrorKind.RateLimited, T("Der Server ist gerade ausgelastet.", "The server is busy right now.")) { RetryAfter = wait },
            >= 500 => new StorageException(StorageErrorKind.Transient, F("Fehler auf dem Server (HTTP {0}){1}.", "Error on the server (HTTP {0}){1}.", code, where)),
            >= 300 and < 400 => new StorageException(StorageErrorKind.Unknown, F("Der Server leitet auf eine andere Adresse um (HTTP {0}) – stimmt die Adresse der Verbindung?", "The server redirects to another address (HTTP {0}) – is the address of the connection correct?", code)),
            _ => new StorageException(StorageErrorKind.Unknown, F("Der Server hat die Anfrage abgelehnt (HTTP {0}){1}.", "The server refused the request (HTTP {0}){1}.", code, where)),
        };
    }

    /// <summary>
    /// An exception of the transport (DNS, refused, TLS, reset, timeout) as a <see cref="StorageException"/>. Cancellation by the
    /// caller stays an <see cref="OperationCanceledException"/>.
    /// </summary>
    public static Exception Map(Exception exception, string host, CancellationToken cancellationToken, TlsTrust? trust = null)
    {
        if (exception is StorageException)
        {
            return exception;
        }

        if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
        {
            return exception;
        }

        if (trust is { Refused: true } && exception is HttpRequestException { InnerException: AuthenticationException })
        {
            return TlsTrust.Mismatch(host, exception);
        }

        if (exception is OperationCanceledException or TimeoutException)
        {
            return new StorageException(StorageErrorKind.Transient, F("{0} antwortet nicht rechtzeitig.", "{0} does not answer in time.", host), exception);
        }

        if (exception is HttpRequestException { InnerException: AuthenticationException })
        {
            return new StorageException(StorageErrorKind.Authentication, F("Die sichere Verbindung zu {0} ist fehlgeschlagen (Zertifikat ungültig oder nicht vertrauenswürdig).", "The secure connection to {0} failed (certificate invalid or not trusted).", host), exception);
        }

        if (exception is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError or HttpRequestError.ConnectionError } or SocketException)
        {
            return new StorageException(StorageErrorKind.Unreachable, F("{0} ist nicht erreichbar.", "{0} is not reachable.", host), exception);
        }

        return exception is HttpRequestException or IOException
            ? new StorageException(StorageErrorKind.Transient, F("Die Verbindung zu {0} wurde unterbrochen.", "The connection to {0} was interrupted.", host), exception)
            : exception;
    }

    private static TimeSpan? RetryAfterOf(HttpResponseMessage response)
    {
        var retry = response.Headers.RetryAfter;
        if (retry?.Delta is { } delta)
        {
            return delta;
        }

        if (retry?.Date is { } date)
        {
            var wait = date - DateTimeOffset.UtcNow;
            return wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1);
        }

        return null;
    }

    /// <summary>Unix seconds as text (X-OC-Mtime).</summary>
    public static string UnixSeconds(DateTimeOffset time) => time.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
}
