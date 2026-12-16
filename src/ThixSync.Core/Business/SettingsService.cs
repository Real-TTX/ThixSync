using ThixSync.Core.Infrastructure;
using ThixSync.Core.Models;

namespace ThixSync.Core.Business;

/// <summary>
/// Reading and changing the settings of this computer. Every change is checked here (values, policy) before it is
/// saved; the UI only offers. <see cref="Changed"/> tells the app (theme, scheduler, remote) what is new.
/// </summary>
public static class SettingsService
{
    /// <summary>Raised after every saved change (any thread).</summary>
    public static event EventHandler<AppSettings>? Changed;

    public static AppSettings Get() => SettingsStore.Read();

    /// <summary>Changes general settings (not the cloud connection: <see cref="CloudSyncService"/>; not Remote: <see cref="UpdateRemote"/>).</summary>
    public static AppSettings Update(Func<AppSettings, AppSettings> change)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var current = SettingsStore.Read();
        var next = change(current) with { Cloud = current.Cloud, Remote = current.Remote };
        Validate(next);
        return Save(_ => next);
    }

    /// <summary>Changes the Remote settings (shares, port, on/off) after the checks of the business layer.</summary>
    public static AppSettings UpdateRemote(Func<RemoteSettings, RemoteSettings> change)
    {
        AccessPolicy.EnsureConfigurationEditable();
        var current = SettingsStore.Read();
        var remote = change(current.Remote);
        if (remote.IsEnabled)
        {
            AccessPolicy.EnsureRemoteAllowed();
        }

        if (remote.Port is < 1024 or > 65535)
        {
            throw new BusinessException(T("Der Port muss zwischen 1024 und 65535 liegen.", "The port must be between 1024 and 65535."), nameof(RemoteSettings.Port));
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var share in remote.Shares)
        {
            if (share.Name.Trim().Length == 0)
            {
                throw new BusinessException(T("Jede Freigabe braucht einen Namen.", "Every share needs a name."), nameof(RemoteShare.Name));
            }

            if (share.Name.IndexOfAny(['/', '\\', ':']) >= 0)
            {
                throw new BusinessException(T("Der Name einer Freigabe darf kein / \\ oder : enthalten.", "The name of a share must not contain / \\ or :."), nameof(RemoteShare.Name));
            }

            if (!names.Add(share.Name.Trim()))
            {
                throw new BusinessException(F("Die Freigabe „{0}“ gibt es doppelt.", "The share “{0}” exists twice.", share.Name), nameof(RemoteShare.Name));
            }

            if (!Path.IsPathFullyQualified(share.LocalPath) || !Directory.Exists(share.LocalPath))
            {
                throw new BusinessException(F("Der Ordner der Freigabe „{0}“ gibt es auf diesem Computer nicht.", "The folder of the share “{0}” does not exist on this computer.", share.Name), nameof(RemoteShare.LocalPath));
            }
        }

        return Save(settings => settings with
        {
            Remote = remote with { Shares = [.. remote.Shares.Select(share => share with { Name = share.Name.Trim() })] },
        });
    }

    /// <summary>The modes of the main window that are remembered (MatDesktop's MatWindowMode): never minimised.</summary>
    private static readonly HashSet<string> WindowModes = new(StringComparer.Ordinal) { "Normal", "Maximized", "FullScreen" };

    /// <summary>Things the app remembers by itself (window place, size and mode, folded menu, first start): no configuration lock.</summary>
    public static AppSettings Remember(Func<AppSettings, AppSettings> change)
    {
        var current = SettingsStore.Read();
        var next = change(current);
        return Save(_ => current with
        {
            WindowWidth = Math.Clamp(next.WindowWidth, 720, 4000),
            WindowHeight = Math.Clamp(next.WindowHeight, 480, 3000),
            WindowX = next.WindowX,
            WindowY = next.WindowY,
            WindowMode = WindowModes.Contains(next.WindowMode) ? next.WindowMode : "Normal",
            IsSidebarCollapsed = next.IsSidebarCollapsed,
            FirstStartDone = next.FirstStartDone,
        });
    }

    /// <summary>The cloud part (only <see cref="CloudSyncService"/>).</summary>
    internal static AppSettings UpdateCloud(Func<CloudSettings, CloudSettings> change) =>
        Save(settings => settings with { Cloud = change(settings.Cloud) });

    /// <summary>The paired computers of Remote (only the Remote server: pairing, last seen).</summary>
    internal static AppSettings UpdatePeers(Func<IReadOnlyList<RemotePeer>, IReadOnlyList<RemotePeer>> change) =>
        Save(settings => settings with { Remote = settings.Remote with { Peers = change(settings.Remote.Peers) } });

    private static AppSettings Save(Func<AppSettings, AppSettings> change)
    {
        var saved = SettingsStore.Update(change);
        Changed?.Invoke(null, saved);
        return saved;
    }

    private static void Validate(AppSettings settings)
    {
        if (!AppSettings.KeepProtocolChoices.Contains(settings.KeepProtocolDays))
        {
            throw new BusinessException(T("Diese Aufbewahrungszeit gibt es nicht.", "This retention period does not exist."), nameof(AppSettings.KeepProtocolDays));
        }

        if (settings.DefaultParallelism is < 0 or > JobService.MaxParallelism)
        {
            throw new BusinessException(F("Gleichzeitige Übertragungen: 0 (automatisch) bis {0}.", "Simultaneous transfers: 0 (automatic) to {0}.", JobService.MaxParallelism), nameof(AppSettings.DefaultParallelism));
        }

        if (settings.MaxConcurrentJobs is < 1 or > 16)
        {
            throw new BusinessException(T("Gleichzeitige Aufträge: 1 bis 16.", "Simultaneous jobs: 1 to 16."), nameof(AppSettings.MaxConcurrentJobs));
        }

        if (settings.BandwidthLimitKiB is < 0 or > 10_000_000)
        {
            throw new BusinessException(T("Die Bandbreite muss 0 (unbegrenzt) oder positiv sein.", "The bandwidth must be 0 (unlimited) or positive."), nameof(AppSettings.BandwidthLimitKiB));
        }

        if (settings.Retries is < 0 or > 10)
        {
            throw new BusinessException(T("Wiederholungen: 0 bis 10.", "Retries: 0 to 10."), nameof(AppSettings.Retries));
        }

        if (settings.SmallFileThresholdKiB is < 0 or > 1024 * 1024)
        {
            throw new BusinessException(T("Die Grenze für kleine Dateien ist ungültig.", "The limit for small files is not valid."), nameof(AppSettings.SmallFileThresholdKiB));
        }

        if (!Enum.IsDefined(settings.Theme) || !Enum.IsDefined(settings.Notify))
        {
            throw new BusinessException(T("Diese Auswahl gibt es nicht.", "This choice does not exist."));
        }
    }
}
