using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MimeKit;
using MimeKit.Utils;

namespace ThixSync.Core.Storage.Providers.Mail;

/// <summary>
/// The file name of a message, the same on every server and every computer because it comes from the message alone:
/// <c>yyyy-MM-dd HHmm Subject ~id.eml</c>. Date and subject are for people (they sort a folder of a NAS by time); the id – the
/// first 10 hex digits of SHA-256 over the normalised Message-ID, or over Date, From, To, Subject and the size when there is none –
/// makes it unique. Characters no storage of ThixSync allows are left out, so the name is valid everywhere.
/// </summary>
internal static class MessageNames
{
    public const string Extension = ".eml";

    private const int SubjectLength = 60;
    private const string Forbidden = "\\/:*?\"<>|#%{}^~[]`";

    /// <summary>The name of a message from its headers (only Message-ID, Date, Subject, From and To are read).</summary>
    public static string For(HeaderList headers, DateTimeOffset received, long size)
    {
        var date = DateOf(headers) ?? received;
        var subject = Clean(SubjectOf(headers), SubjectLength);
        var stem = date.UtcDateTime.ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture);
        return subject.Length == 0
            ? $"{stem} ~{IdOf(headers, size)}{Extension}"
            : $"{stem} {subject} ~{IdOf(headers, size)}{Extension}";
    }

    /// <summary>The Message-ID without brackets, spaces and case ("" when there is none).</summary>
    public static string NormalizeMessageId(string? messageId)
    {
        if (string.IsNullOrWhiteSpace(messageId))
        {
            return "";
        }

        return messageId.Trim().Trim('<', '>').Trim().ToLowerInvariant();
    }

    /// <summary>The id of a name ("~3f9a1c07d2" → "3f9a1c07d2"), or null when the name is not one of ours.</summary>
    public static string? IdOfName(string name)
    {
        if (!name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var tilde = name.LastIndexOf('~');
        return tilde < 0 ? null : name[(tilde + 1)..^Extension.Length];
    }

    /// <summary>A name of a folder or a subject made valid on every storage: forbidden characters become spaces, at most <paramref name="length"/> characters.</summary>
    public static string Clean(string text, int length = 120)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            builder.Append(char.IsControl(character) || Forbidden.Contains(character) ? ' ' : character);
        }

        var collapsed = string.Join(' ', builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length > length)
        {
            var cut = length;
            if (char.IsHighSurrogate(collapsed[cut - 1]))
            {
                cut--;
            }

            collapsed = collapsed[..cut];
        }

        return collapsed.Trim().TrimEnd('.').Trim();
    }

    private static string IdOf(HeaderList headers, long size)
    {
        var messageId = NormalizeMessageId(headers[HeaderId.MessageId]);
        var basis = messageId.Length > 0
            ? messageId
            : string.Join('\n', headers[HeaderId.Date] ?? "", headers[HeaderId.From] ?? "", headers[HeaderId.To] ?? "", headers[HeaderId.Subject] ?? "",
                size.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(basis)))[..10];
    }

    private static DateTimeOffset? DateOf(HeaderList headers)
    {
        var raw = headers[HeaderId.Date];
        return raw is not null && DateUtils.TryParse(raw, out var date) ? date : null;
    }

    private static string SubjectOf(HeaderList headers)
    {
        var index = headers.IndexOf(HeaderId.Subject);
        if (index < 0)
        {
            return "";
        }

        try
        {
            return headers[index].Value ?? "";
        }
        catch (Exception exception) when (exception is FormatException or ArgumentException)
        {
            return "";
        }
    }
}
