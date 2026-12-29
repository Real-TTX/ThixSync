// LinuxShares 1 – a copy from MatLauncher tools/linux/LinuxShares.cs (docs/LINUX.md); the same in every app, only the namespace differs
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Text;

namespace ThixSync.Core.Platform;

/// <summary>
/// Linux: shares in the network without root. What the system has mounted already (fstab, mount.cifs, nfs) is used as it is; everything else is
/// mounted by the desktop (GVfs, the same as in its file manager) and read through its folder below /run/user.
/// </summary>
[SupportedOSPlatform("linux")]
internal static class LinuxShares
{
    public enum Failure { None, SignIn, NotFound, NoGvfs, Other }

    /// <summary>The local folder of //server/share (<paramref name="nfs"/>: server:/export) when it is mounted already, or null.</summary>
    public static string? Find(string server, string share, bool nfs)
    {
        try
        {
            if (FindIn(File.ReadLines("/proc/self/mounts"), server, share, nfs) is { } mounted)
            {
                return mounted;
            }

            var gvfs = GvfsFolder;
            return Directory.Exists(gvfs) ? Directory.EnumerateDirectories(gvfs).FirstOrDefault(folder => IsGvfs(Path.GetFileName(folder), server, share, nfs)) : null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Mounts the share with GVfs. The password goes over the input of the program: other users would see arguments.</summary>
    public static async Task<(string? Folder, Failure Failure)> MountAsync(string server, string share, bool nfs, string userName, string? password, CancellationToken cancellationToken)
    {
        if (Find(server, share, nfs) is { } mounted)
        {
            return (mounted, Failure.None);
        }

        var slash = userName.IndexOf('\\');
        var (domain, user) = slash < 0 ? ("", userName) : (userName[..slash], userName[(slash + 1)..]);
        var path = string.Join('/', share.Trim('/').Split('/').Select(Uri.EscapeDataString));
        var url = nfs ? $"nfs://{server}/{path}" : $"smb://{(user.Length > 0 ? Uri.EscapeDataString(user) + "@" : "")}{server}/{path}";
        var start = new ProcessStartInfo("gio") { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("mount");
        if (user.Length == 0 && !nfs)
        {
            start.ArgumentList.Add("--anonymous");
        }

        start.ArgumentList.Add(url);
        start.Environment["LC_ALL"] = "C.UTF-8";
        try
        {
            using var process = Process.Start(start)!;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            // gio asks for the domain (the user is in the address) and the password, one line each
            var output = process.StandardOutput.ReadToEndAsync(limit.Token);
            var error = process.StandardError.ReadToEndAsync(limit.Token);
            try
            {
                await process.StandardInput.WriteAsync($"{(domain.Length > 0 ? domain : "WORKGROUP")}\n{password}\n");
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // it needed no answer
            }

            try
            {
                await process.WaitForExitAsync(limit.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                cancellationToken.ThrowIfCancellationRequested();
                return (null, Failure.NotFound);
            }

            var text = (await output) + (await error);
            return Find(server, share, nfs) is { } folder ? (folder, Failure.None) : (null, FailureOf(text));
        }
        catch (Win32Exception)
        {
            return (null, Failure.NoGvfs);
        }
    }

    internal static Failure FailureOf(string text) =>
        Has(text, "password") || Has(text, "denied") || Has(text, "authentication") || Has(text, "anonymous") ? Failure.SignIn
        : Has(text, "not supported") || Has(text, "not implement") || Has(text, "D-Bus") ? Failure.NoGvfs
        : Has(text, "no such") || Has(text, "not found") || Has(text, "refused") || Has(text, "unreachable") || Has(text, "resolve") || Has(text, "timed out") ? Failure.NotFound
        : Failure.Other;

    private static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);

    private static string GvfsFolder =>
        Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") is { Length: > 0 } runtime ? runtime : Path.GetTempPath(), "gvfs");

    /// <summary>/proc/self/mounts: "//nas/photos /mnt/photos cifs …", "nas:/volume1/daten /mnt/daten nfs4 …"; blanks are \040.</summary>
    internal static string? FindIn(IEnumerable<string> lines, string server, string share, bool nfs)
    {
        foreach (var line in lines)
        {
            var parts = line.Split(' ');
            if (parts.Length < 3 || !(nfs ? parts[2].StartsWith("nfs", StringComparison.Ordinal) : parts[2] is "cifs" or "smb3" or "smbfs"))
            {
                continue;
            }

            var source = Unescape(parts[0]);
            var cut = nfs ? source.IndexOf(":/", StringComparison.Ordinal) : source.TrimStart('/').IndexOf('/');
            if (cut <= 0)
            {
                continue;
            }

            var host = nfs ? source[..cut] : source.TrimStart('/')[..cut];
            var name = nfs ? source[(cut + 1)..] : source.TrimStart('/')[(cut + 1)..];
            if (string.Equals(host, server, StringComparison.OrdinalIgnoreCase)
                && string.Equals(name.Trim('/'), share.Trim('/'), nfs ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            {
                return Unescape(parts[1]);
            }
        }

        return null;
    }

    /// <summary>The folder names of GVfs: "smb-share:server=nas,share=photos[,user=anna]", "nfs:host=nas,prefix=%2Fvolume1%2Fdaten".</summary>
    internal static bool IsGvfs(string folder, string server, string share, bool nfs)
    {
        if (!folder.StartsWith(nfs ? "nfs:" : "smb-share:", StringComparison.Ordinal))
        {
            return false;
        }

        var values = folder[(folder.IndexOf(':') + 1)..].Split(',').Select(part => part.Split('=', 2)).Where(part => part.Length == 2)
            .ToDictionary(part => part[0], part => Uri.UnescapeDataString(part[1]).Trim('/'), StringComparer.Ordinal);
        return string.Equals(values.GetValueOrDefault(nfs ? "host" : "server"), server, StringComparison.OrdinalIgnoreCase)
            && string.Equals(values.GetValueOrDefault(nfs ? "prefix" : "share"), share.Trim('/'), nfs ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    private static string Unescape(string text)
    {
        if (!text.Contains('\\'))
        {
            return text;
        }

        var result = new StringBuilder();
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '\\' && index + 3 < text.Length && text[(index + 1)..(index + 4)].All(char.IsAsciiDigit))
            {
                result.Append((char)Convert.ToInt32(text[(index + 1)..(index + 4)], 8));
                index += 3;
            }
            else
            {
                result.Append(text[index]);
            }
        }

        return result.ToString();
    }
}
