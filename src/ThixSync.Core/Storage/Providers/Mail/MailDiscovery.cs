using System.Globalization;
using System.Net.Sockets;
using System.Xml.Linq;
using ThixSync.Core.Infrastructure;
using ThixSync.Core.Models;

namespace ThixSync.Core.Storage.Providers.Mail;

/// <summary>The IMAP server of an address, as <see cref="MailDiscovery"/> found it.</summary>
/// <param name="Host">The server.</param>
/// <param name="Port">Its port.</param>
/// <param name="Security">"ssl", "starttls" or "none" (the values of <see cref="ConnectionFields.MailSecurity"/>).</param>
/// <param name="UserName">The login name when it is not the address ("" = the address).</param>
/// <param name="Source">Where it came from (for the message): "bekannt", "autoconfig.example.com", "Thunderbird", "geraten".</param>
/// <param name="BetterKind">A type of its own fits better (Gmail, Microsoft 365), or null.</param>
public sealed record MailServer(string Host, int Port, string Security, string UserName, string Source, ConnectionKind? BetterKind = null);

/// <summary>
/// Finds the IMAP server of an e-mail address (docs/MAIL.md, section 1.1), in this order: the providers everybody knows (no network),
/// the autoconfig of the domain (<c>autoconfig.&lt;domain&gt;</c>, <c>&lt;domain&gt;/.well-known/autoconfig</c>), Thunderbird's
/// database (ISPDB), and last <c>imap.&lt;domain&gt;</c> / <c>mail.&lt;domain&gt;</c> on port 993 if something answers there. The
/// address itself is never sent anywhere; only its domain is asked for.
/// </summary>
internal static class MailDiscovery
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(6);

    /// <summary>Tests answer the HTTP requests and the port probes themselves.</summary>
    internal static HttpMessageHandler? HandlerForTests { get; set; }

    internal static Func<string, int, CancellationToken, Task<bool>>? ProbeForTests { get; set; }

    private static readonly Dictionary<string, MailServer> Known = Build();

    public static async Task<MailServer?> FindAsync(string address, CancellationToken cancellationToken)
    {
        var at = address.Trim().LastIndexOf('@');
        if (at <= 0 || at == address.Trim().Length - 1)
        {
            return null;
        }

        var domain = address.Trim()[(at + 1)..].ToLowerInvariant();
        var localPart = address.Trim()[..at];
        if (Known.TryGetValue(domain, out var known))
        {
            return known with { Source = T("bekannt", "known") }; // the source in the language in force (Known is built once)
        }

        using var http = HandlerForTests is { } handler ? new HttpClient(handler, disposeHandler: false) : new HttpClient();
        http.Timeout = RequestTimeout;
        foreach (var (url, source) in new[]
                 {
                     ($"https://autoconfig.{domain}/mail/config-v1.1.xml", $"autoconfig.{domain}"),
                     ($"https://{domain}/.well-known/autoconfig/mail/config-v1.1.xml", domain),
                     ($"https://autoconfig.thunderbird.net/v1.1/{Uri.EscapeDataString(domain)}", "Thunderbird"),
                 })
        {
            try
            {
                var text = await http.GetStringAsync(url, cancellationToken);
                if (Parse(text, domain, localPart, source) is { } found)
                {
                    return found;
                }
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
            }
        }

        foreach (var host in new[] { $"imap.{domain}", $"mail.{domain}" })
        {
            if (await AnswersAsync(host, 993, cancellationToken))
            {
                return new MailServer(host, 993, "ssl", "", T("geraten", "guessed"));
            }
        }

        return null;
    }

    /// <summary>The first IMAP server of a Thunderbird autoconfig file.</summary>
    internal static MailServer? Parse(string xml, string domain, string localPart, string source)
    {
        var document = XDocument.Parse(xml);
        var server = document.Descendants("incomingServer").FirstOrDefault(element => (string?)element.Attribute("type") == "imap");
        if (server is null)
        {
            return null;
        }

        var host = ((string?)server.Element("hostname") ?? "").Replace("%EMAILDOMAIN%", domain, StringComparison.OrdinalIgnoreCase).Trim();
        if (host.Length == 0)
        {
            return null;
        }

        var security = ((string?)server.Element("socketType") ?? "SSL").Trim().ToUpperInvariant() switch
        {
            "STARTTLS" => "starttls",
            "PLAIN" => "none",
            _ => "ssl",
        };
        var port = int.TryParse((string?)server.Element("port"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number is > 0 and < 65536
            ? number
            : security == "ssl" ? 993 : 143;
        var user = ((string?)server.Element("username") ?? "").Trim() switch
        {
            "%EMAILLOCALPART%" => localPart,
            _ => "",
        };
        return new MailServer(host, port, security, user, source);
    }

    private static async Task<bool> AnswersAsync(string host, int port, CancellationToken cancellationToken)
    {
        if (ProbeForTests is { } probe)
        {
            return await probe(host, port, cancellationToken);
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeout.Token);
            return true;
        }
        catch (Exception exception) when (exception is SocketException or OperationCanceledException)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            Log.Info($"No IMAP server answered at a guessed name ({exception.GetType().Name})");
            return false;
        }
    }

    private static Dictionary<string, MailServer> Build()
    {
        var known = new Dictionary<string, MailServer>(StringComparer.OrdinalIgnoreCase);
        void Add(MailServer server, params string[] domains)
        {
            foreach (var domain in domains)
            {
                known[domain] = server;
            }
        }

        Add(new MailServer("imap.gmail.com", 993, "ssl", "", "", ConnectionKind.Gmail), "gmail.com", "googlemail.com");
        Add(new MailServer("outlook.office365.com", 993, "ssl", "", "", ConnectionKind.Microsoft365Mail),
            "outlook.com", "outlook.de", "hotmail.com", "hotmail.de", "live.com", "live.de", "msn.com");
        Add(new MailServer("imap.gmx.net", 993, "ssl", "", ""), "gmx.de", "gmx.net", "gmx.at", "gmx.ch");
        Add(new MailServer("imap.web.de", 993, "ssl", "", ""), "web.de");
        Add(new MailServer("secureimap.t-online.de", 993, "ssl", "", ""), "t-online.de", "magenta.de");
        Add(new MailServer("imap.mail.me.com", 993, "ssl", "", ""), "icloud.com", "me.com", "mac.com");
        Add(new MailServer("imap.mail.yahoo.com", 993, "ssl", "", ""), "yahoo.com", "yahoo.de", "ymail.com");
        Add(new MailServer("posteo.de", 993, "ssl", "", ""), "posteo.de", "posteo.net");
        Add(new MailServer("imap.mailbox.org", 993, "ssl", "", ""), "mailbox.org");
        Add(new MailServer("mx.freenet.de", 993, "ssl", "", ""), "freenet.de");
        Add(new MailServer("imap.aol.com", 993, "ssl", "", ""), "aol.com", "aol.de");
        Add(new MailServer("imap.1und1.de", 993, "ssl", "", ""), "online.de", "onlinehome.de");
        return known;
    }
}
