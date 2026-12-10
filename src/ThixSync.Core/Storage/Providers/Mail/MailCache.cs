using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ThixSync.Core.Infrastructure;

namespace ThixSync.Core.Storage.Providers.Mail;

/// <summary>
/// What ThixSync knows of the messages of one folder of a mailbox, kept on this computer
/// (<c>&lt;data&gt;/mail/&lt;connection&gt;/&lt;folder hash&gt;.json</c>): per UID the name of the message and its real size. A later
/// run reads the headers only of new messages; a name a message was written under (a file renamed on a NAS) stays its name. A new
/// UIDVALIDITY of the folder (the server numbered it anew) empties it. A cache, nothing more: lost, it is built again.
/// </summary>
internal static class MailCache
{
    public static string FolderOf(Guid connectionId) => Path.Combine(AppPaths.DataDirectory, "mail", connectionId.ToString("D"));

    public static CachedFolder Load(Guid connectionId, string fullName, uint uidValidity)
    {
        try
        {
            var file = FileOf(connectionId, fullName);
            if (File.Exists(file))
            {
                using var stream = File.OpenRead(file);
                var cached = JsonSerializer.Deserialize(stream, MailCacheJson.Default.CachedFolder);
                if (cached is not null && cached.UidValidity == uidValidity && cached.FullName == fullName)
                {
                    return cached;
                }
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Warning($"A mail cache could not be read ({exception.GetType().Name}); the headers are read again");
        }

        return new CachedFolder { FullName = fullName, UidValidity = uidValidity };
    }

    public static void Save(Guid connectionId, CachedFolder folder)
    {
        try
        {
            var file = FileOf(connectionId, folder.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            var temporary = file + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(folder, MailCacheJson.Default.CachedFolder));
            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"A mail cache could not be saved ({exception.GetType().Name})");
        }
    }

    /// <summary>Forgets everything of a connection (deleted, or signed in to another mailbox).</summary>
    public static void Forget(Guid connectionId)
    {
        try
        {
            var folder = FolderOf(connectionId);
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warning($"A mail cache could not be deleted ({exception.GetType().Name})");
        }
    }

    private static string FileOf(Guid connectionId, string fullName) =>
        Path.Combine(FolderOf(connectionId), Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fullName)))[..24] + ".json");
}

/// <summary>The cache of one folder.</summary>
internal sealed class CachedFolder
{
    [JsonPropertyName("folder")]
    public string FullName { get; set; } = "";

    [JsonPropertyName("uidValidity")]
    public uint UidValidity { get; set; }

    /// <summary>UID → what is known of the message.</summary>
    [JsonPropertyName("messages")]
    public Dictionary<uint, CachedMessage> Messages { get; set; } = [];
}

internal sealed class CachedMessage
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    /// <summary>The bytes the server really sends (when it states another RFC822.SIZE); 0: the stated size is right.</summary>
    [JsonPropertyName("size")]
    public long RealSize { get; set; }
}

[JsonSerializable(typeof(CachedFolder))]
internal sealed partial class MailCacheJson : JsonSerializerContext;
