using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MatCloud.Contract;
using MatDesktop;
using ThixSync.Controls;
using ThixSync.Core.Business;
using ThixSync.Core.Infrastructure;
using ThixSync.Core.Models;
using ThixSync.Core.Remote;
using ThixSync.Dialogs;

namespace ThixSync.Pages;

/// <summary>
/// The settings of this computer in tabs. Every change goes through the business layer (SettingsService, AutostartService,
/// CloudSyncService, UpdateService, RemoteServer), which checks values and policies; an error is shown at its field or above the
/// tabs. A configuration locked by the organisation (<see cref="AccessPolicy.IsConfigurationLocked"/>) is shown read-only.
/// </summary>
public partial class SettingsPage : UserControl
{
    public const string GeneralTab = "general";
    public const string TransferTab = "transfer";
    public const string RemoteTab = "remote";
    public const string CloudTab = "cloud";
    public const string UpdatesTab = "updates";
    public const string AdvancedTab = "advanced";

    private bool _isLoading;
    private UpdateManifest? _availableUpdate;
    private CancellationTokenSource? _browserSignIn;
    private string? _browserAddress;

    public SettingsPage()
    {
        InitializeComponent();
        PolicyHintText.Text = T(@"Administratoren können ThixSync per Richtlinie einschränken (LockConfiguration, DisableCloud, DisableUpdates, DisableDelete, DisableCloudStorage, DisableRemote) – unter Windows in HKLM\SOFTWARE\Policies\ThixSync, unter macOS per Konfigurationsprofil info.schmoldt.thixsync.",
            @"Administrators can restrict ThixSync by policy (LockConfiguration, DisableCloud, DisableUpdates, DisableDelete, DisableCloudStorage, DisableRemote) – on Windows in HKLM\SOFTWARE\Policies\ThixSync, on macOS with the configuration profile info.schmoldt.thixsync.");
        KeepProtocolChoice.ItemsSource = AppSettings.KeepProtocolChoices.Select(days => days switch
        {
            0 => T("Für immer", "Forever"),
            365 => T("1 Jahr", "1 year"),
            _ => F("{0} Tage", "{0} days", days),
        }).ToList();

        AutostartSwitch.IsCheckedChanged += (_, _) => Apply(() =>
        {
            if (AutostartSwitch.IsChecked == true)
            {
                AutostartService.Enable(App.ExecutablePath);
            }
            else
            {
                AutostartService.Disable();
            }
        });
        TrayRow.Description = TrayBehavior.Description;
        TraySwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { MinimizeToTray = TraySwitch.IsChecked == true }));
        LanguageRow.LanguageChanged += (_, language) => Apply(() => SettingsService.Update(settings => settings with { Language = language }));
        LanguageRow.RestartRequested += (_, _) => App.Instance.Restart();
        ThemeChoice.SelectionChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { Theme = (ThemeChoice)Math.Max(0, ThemeChoice.SelectedIndex) }));
        NotifyChoice.SelectionChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { Notify = (NotifyChoice)Math.Max(0, NotifyChoice.SelectedIndex) }));
        KeepProtocolChoice.SelectionChanged += (_, _) => Apply(() =>
        {
            if (KeepProtocolChoice.SelectedIndex >= 0)
            {
                SettingsService.Update(settings => settings with { KeepProtocolDays = AppSettings.KeepProtocolChoices[KeepProtocolChoice.SelectedIndex] });
            }
        });
        ParallelismBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { DefaultParallelism = Whole(ParallelismBox) }));
        ConcurrentJobsBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { MaxConcurrentJobs = Whole(ConcurrentJobsBox) }));
        BandwidthBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { BandwidthLimitKiB = Whole(BandwidthBox) }));
        RetriesBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { Retries = Whole(RetriesBox) }));
        SmallFilesBox.ValueChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { SmallFileThresholdKiB = Whole(SmallFilesBox) }));
        BatterySwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { PauseOnBattery = BatterySwitch.IsChecked == true }));
        RemoteSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.UpdateRemote(remote => remote with { IsEnabled = RemoteSwitch.IsChecked == true }));
        PortBox.ValueChanged += (_, _) => Apply(() => SettingsService.UpdateRemote(remote => remote with { Port = Whole(PortBox) }));
        CheckUpdatesSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { CheckForUpdates = CheckUpdatesSwitch.IsChecked == true }));
        AutoInstallSwitch.IsCheckedChanged += (_, _) => Apply(() => SettingsService.Update(settings => settings with { InstallUpdatesAutomatically = AutoInstallSwitch.IsChecked == true }));

        UpdateCoordinator.Checked += (_, result) => ShowUpdateResult(result);
        Ui.WhileShown(this, Subscribe, Unsubscribe, Load);
        Load();
    }

    /// <summary>A sign-in in the browser is waiting for its confirmation (the main window stays open meanwhile).</summary>
    public bool IsSigningInInBrowser => _browserSignIn is not null;

    public void SelectTab(string tab) => Tabs.SelectedItem = tab switch
    {
        TransferTab => TransferTabItem,
        RemoteTab => RemoteTabItem,
        CloudTab => CloudTabItem,
        UpdatesTab => UpdatesTabItem,
        AdvancedTab => AdvancedTabItem,
        _ => GeneralTabItem,
    };

    private void Subscribe()
    {
        SettingsService.Changed += OnSettingsChanged;
        CloudSyncService.StatusChanged += OnCloudStatus;
    }

    private void Unsubscribe()
    {
        SettingsService.Changed -= OnSettingsChanged;
        CloudSyncService.StatusChanged -= OnCloudStatus;
    }

    private void OnSettingsChanged(object? sender, AppSettings settings) => Ui.Post(Load);

    private void OnCloudStatus(object? sender, SyncStatus status) => Ui.Post(LoadCloud);

    /// <summary>Shows the stored settings (again after every change, also from the tray or the sidebar).</summary>
    private void Load()
    {
        _isLoading = true;
        try
        {
            var settings = SettingsService.Get();
            var locked = AccessPolicy.IsConfigurationLocked;
            if (locked)
            {
                PolicyNote.Show(T("Von deiner Organisation festgelegt: die Einstellungen sind gesperrt (Richtlinie LockConfiguration). Du kannst sie ansehen, aber nicht ändern.", "Set by your organization: the settings are locked (policy LockConfiguration). You can view them but not change them."), InfoSeverity.Info);
            }
            else if (AccessPolicy.IsCloudDisabled || AccessPolicy.AreUpdatesDisabled || AccessPolicy.IsDeleteDisabled || AccessPolicy.IsRemoteDisabled || AccessPolicy.IsCloudStorageDisabled)
            {
                PolicyNote.Show(T("Von deiner Organisation festgelegt: was eine Richtlinie bestimmt, ist hier ausgeschaltet.", "Set by your organization: what a policy decides is turned off here."), InfoSeverity.Info);
            }
            else
            {
                PolicyNote.Hide();
            }

            AutostartSwitch.IsChecked = AutostartService.IsEnabled();
            AutostartSwitch.IsEnabled = AutostartService.IsSupported && !locked;
            TraySwitch.IsChecked = settings.MinimizeToTray;
            TraySwitch.IsEnabled = !locked;
            ThemeChoice.SelectedIndex = (int)settings.Theme;
            LanguageRow.Show(settings.Language);
            NotifyChoice.SelectedIndex = (int)settings.Notify;
            KeepProtocolChoice.SelectedIndex = AppSettings.KeepProtocolChoices.ToList().IndexOf(settings.KeepProtocolDays);
            ParallelismBox.Value = settings.DefaultParallelism;
            ConcurrentJobsBox.Value = settings.MaxConcurrentJobs;
            BandwidthBox.Value = settings.BandwidthLimitKiB;
            RetriesBox.Value = settings.Retries;
            SmallFilesBox.Value = settings.SmallFileThresholdKiB;
            BatterySwitch.IsChecked = settings.PauseOnBattery;
            CheckUpdatesSwitch.IsChecked = settings.CheckForUpdates;
            AutoInstallSwitch.IsChecked = settings.InstallUpdatesAutomatically;
            foreach (var control in new Control[]
                     {
                         ThemeChoice, LanguageRow, NotifyChoice, KeepProtocolChoice, ParallelismBox, ConcurrentJobsBox, BandwidthBox, RetriesBox, SmallFilesBox, BatterySwitch,
                         GoogleIdBox, GoogleSecretBox, MicrosoftIdBox, DropboxIdBox, BoxIdBox, BoxSecretBox, SaveOAuthButton, ResetButton,
                     })
            {
                control.IsEnabled = !locked;
            }

            InstalledVersionText.Text = MatVersion.Value(AppInfo.Version, AppInfo.Channel);
            ChannelText.Text = AppInfo.Channel switch
            {
                "release" => T("Release (Branch main)", "Release (branch main)"),
                "nightly" => T("Nightly (Branch dev)", "Nightly (branch dev)"),
                _ => T("Lokaler Build – keine Updates", "Local build – no updates"),
            };
            LastCheckText.Text = UpdateService.LastCheck is { } last ? Formats.When(last) : "–";
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            CheckUpdatesSwitch.IsEnabled = AutoInstallSwitch.IsEnabled = UpdateService.CanUpdate && !locked;
            LauncherManagedCard.IsVisible = LauncherLink.IsManaged;

            var clients = settings.OAuthClients;
            GoogleIdBox.Text = clients.GoogleClientId;
            GoogleSecretBox.Text = clients.GoogleClientSecret;
            MicrosoftIdBox.Text = clients.MicrosoftClientId;
            DropboxIdBox.Text = clients.DropboxClientId;
            BoxIdBox.Text = clients.BoxClientId;
            BoxSecretBox.Text = clients.BoxClientSecret;
            DataFolderRow.Description = AppPaths.DataDirectory;
            LoadRemote(settings.Remote, locked);
            LoadCloud();
        }
        finally
        {
            _isLoading = false;
        }
    }

    /// <summary>The tab Remote: on/off, port, fingerprint, the shares and the paired computers.</summary>
    private void LoadRemote(RemoteSettings remote, bool locked)
    {
        var forbidden = AccessPolicy.IsRemoteDisabled;
        if (forbidden)
        {
            RemoteMessage.Show(T("Von deiner Organisation festgelegt: ThixSync Remote ist ausgeschaltet (Richtlinie DisableRemote).", "Set by your organization: ThixSync Remote is turned off (policy DisableRemote)."), InfoSeverity.Warning);
        }
        else if (remote.IsEnabled && RemoteServer.WaitsForKeyring)
        {
            RemoteMessage.Show(T("Schlüsselbund gesperrt – zum Entsperren die App neu starten", "Keyring locked – restart the app to unlock it"), InfoSeverity.Warning);
        }
        else if (remote.IsEnabled && !SafeIsListening())
        {
            RemoteMessage.Show(F("Remote ist an, aber dieser Computer wartet nicht auf Port {0} – ist er schon belegt? Wähle einen anderen Port.", "Remote is on, but this computer is not listening on port {0} – is it already in use? Choose another port.", remote.Port), InfoSeverity.Warning);
        }

        RemoteSwitch.IsChecked = remote.IsEnabled;
        PortBox.Value = remote.Port;
        var editable = !locked && !forbidden;
        RemoteSwitch.IsEnabled = PortBox.IsEnabled = ShareNameBox.IsEnabled = SharePathBox.IsEnabled = AddShareButton.IsEnabled = editable;
        PairingButton.IsEnabled = editable && remote.IsEnabled;
        var fingerprint = SafeFingerprint();
        FingerprintText.Text = fingerprint.Length > 0 ? fingerprint : T("Entsteht, sobald Remote eingeschaltet ist.", "Created as soon as Remote is turned on.");
        FingerprintText.Use(TextBlock.FontFamilyProperty, fingerprint.Length > 0 ? "Mat.Mono" : "Mat.Font");

        SharesList.Children.Clear();
        foreach (var share in remote.Shares)
        {
            SharesList.Children.Add(ShareRow(share, editable));
        }

        if (remote.Shares.Count == 0)
        {
            SharesList.Children.Add(new TextBlock { Text = T("Noch keine Freigabe – ein anderer Computer sieht nur, was du hier freigibst.", "No share yet – another computer sees only what you share here.") }.Themed("MatText.Muted"));
        }

        PeersList.Children.Clear();
        foreach (var peer in remote.Peers)
        {
            PeersList.Children.Add(PeerRow(peer, editable));
        }

        if (remote.Peers.Count == 0)
        {
            PeersList.Children.Add(new TextBlock { Text = T("Noch kein Computer gekoppelt.", "No computer paired yet.") }.Themed("MatText.Muted"));
        }
    }

    private Control ShareRow(RemoteShare share, bool editable)
    {
        var readOnly = new ToggleSwitch { OnContent = T("Nur lesen", "Read only"), OffContent = T("Lesen und schreiben", "Read and write"), IsChecked = share.IsReadOnly, IsEnabled = editable, VerticalAlignment = VerticalAlignment.Center };
        Avalonia.Automation.AutomationProperties.SetName(readOnly, F("{0} nur lesen", "{0} read only", share.Name));
        readOnly.IsCheckedChanged += (_, _) => Apply(() => SettingsService.UpdateRemote(remote => remote with
        {
            Shares = [.. remote.Shares.Select(other => other.Name == share.Name ? other with { IsReadOnly = readOnly.IsChecked == true } : other)],
        }));
        var remove = Ui.Button("trash", T("Entfernen", "Remove"), "MatButton.Danger");
        remove.IsEnabled = editable;
        remove.Margin = new Thickness(16, 0, 0, 0);
        remove.Click += (_, _) => Apply(() => SettingsService.UpdateRemote(remote => remote with { Shares = [.. remote.Shares.Where(other => other.Name != share.Name)] }));
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = share.Name, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = share.LocalPath, TextTrimming = TextTrimming.PathSegmentEllipsis }.Themed("MatText.Muted"),
            },
        };
        var tile = Ui.IconTile("folder", 36, 18);
        tile.Margin = new Thickness(0, 0, 14, 0);
        var row = new DockPanel { Children = { Ui.Docked(tile, Dock.Left), Ui.Docked(remove, Dock.Right), Ui.Docked(readOnly, Dock.Right), text } };
        return new Border { Child = row, Padding = new Thickness(14, 10) }.Themed("MatCard");
    }

    private Control PeerRow(RemotePeer peer, bool editable)
    {
        var remove = Ui.Button("x", T("Entfernen", "Remove"), "MatButton.Danger");
        remove.IsEnabled = editable;
        remove.Click += async (_, _) =>
        {
            if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Kopplung entfernen?", "Remove pairing?"),
                    F("{0} kann sich danach nicht mehr mit diesem Computer verbinden, bis er neu gekoppelt wird.", "{0} can no longer connect to this computer afterwards until it is paired again.", peer.DeviceName), T("Entfernen", "Remove"), isDestructive: true))
            {
                return;
            }

            try
            {
                RemoteServer.RemovePeer(peer.KeyId);
                RemoteMessage.Show(F("{0} ist nicht mehr gekoppelt.", "{0} is no longer paired.", peer.DeviceName), InfoSeverity.Success);
            }
            catch (Exception exception) when (exception is BusinessException or NotImplementedException)
            {
                RemoteMessage.Show(exception is NotImplementedException ? T("Das Entfernen ist in dieser Version noch nicht verfügbar.", "Removing is not available in this version yet.") : exception.Message, InfoSeverity.Error);
            }

            Load();
        };
        var seen = peer.LastSeen is { } last ? F(" · zuletzt {0}", " · last seen {0}", Formats.Ago(last)) : "";
        var text = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = peer.DeviceName, FontWeight = FontWeight.SemiBold },
                new TextBlock { Text = F("gekoppelt {0}{1}", "paired {0}{1}", Formats.When(peer.PairedAt), seen) }.Themed("MatText.Muted"),
            },
        };
        var tile = Ui.IconTile("monitor", 36, 18);
        tile.Margin = new Thickness(0, 0, 14, 0);
        var row = new DockPanel { Children = { Ui.Docked(tile, Dock.Left), Ui.Docked(remove, Dock.Right), text } };
        return new Border { Child = row, Padding = new Thickness(14, 10) }.Themed("MatCard");
    }

    /// <summary>Whether the Remote server listens (false while on: the port is taken); the snapshots have no server and count as listening.</summary>
    private static bool SafeIsListening()
    {
        try
        {
            return RemoteServer.IsListening || Snapshot.IsDrawing;
        }
        catch (NotImplementedException)
        {
            return true;
        }
    }

    private static string SafeFingerprint()
    {
        try
        {
            return RemoteServer.WaitsForKeyring ? "" : RemoteServer.Fingerprint;
        }
        catch (NotImplementedException)
        {
            return "";
        }
    }

    private void LoadCloud()
    {
        var cloud = SettingsService.Get().Cloud;
        var status = CloudSyncService.Status;
        CloudLogin.IsVisible = !cloud.IsConnected;
        CloudConnected.IsVisible = cloud.IsConnected;
        CloudLogin.IsEnabled = !AccessPolicy.IsCloudDisabled;
        if (AccessPolicy.IsCloudDisabled)
        {
            CloudMessage.Show(T("Von deiner Organisation festgelegt: die Cloud-Synchronisierung ist ausgeschaltet (Richtlinie DisableCloud).", "Set by your organization: the cloud sync is turned off (policy DisableCloud)."), InfoSeverity.Warning);
        }
        else if (status.State == CloudState.SignedOut)
        {
            CloudMessage.Show(status.Message, InfoSeverity.Warning);
        }

        if (!cloud.IsConnected)
        {
            if (string.IsNullOrEmpty(ServerUrlBox.Text))
            {
                ServerUrlBox.Text = cloud.ServerUrl.Length > 0 ? cloud.ServerUrl : CloudSyncService.DefaultServerUrl;
            }

            if (string.IsNullOrEmpty(UserNameBox.Text))
            {
                UserNameBox.Text = cloud.UserName;
            }

            if (string.IsNullOrEmpty(DeviceNameBox.Text))
            {
                DeviceNameBox.Text = cloud.DeviceName.Length > 0 ? cloud.DeviceName : AppInfo.MachineName;
            }

            return;
        }

        ServerUrlBox.Text = cloud.ServerUrl; // not shown now: after signing out the sign-in starts with it
        CloudServerText.Text = cloud.ServerUrl;
        CloudAccountText.Text = cloud.DisplayName.Length > 0 && cloud.DisplayName != cloud.UserName ? $"{cloud.DisplayName} ({cloud.UserName})" : cloud.UserName;
        CloudDeviceText.Text = cloud.DeviceName;
        CloudStateText.Text = status.Message;
        CloudLastSyncText.Text = status.LastSync is { } last ? Formats.When(last) : "–";
    }

    private void Apply(Action change)
    {
        if (_isLoading)
        {
            return;
        }

        try
        {
            FormErrors.ShowError(this, null, "");
            PageMessage.Hide();
            change();
        }
        catch (BusinessException exception)
        {
            ShowError(exception.Message, exception.Field);
            Load();
        }
    }

    private void ShowError(string message, string? field)
    {
        if (!FormErrors.ShowError(this, field, message))
        {
            PageMessage.Show(message, InfoSeverity.Error);
        }
    }

    private static int Whole(NumericUpDown box) => (int)Math.Round(box.Value ?? 0);

    // ---------------------------------------------------------------------------------------------------------------- Remote

    private async void OnPickShareFolderClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { CanPickFolder: true } storage)
        {
            return;
        }

        var folders = await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = T("Ordner freigeben", "Share folder") });
        if (folders.Count > 0 && folders[0].TryGetLocalPath() is { } path)
        {
            SharePathBox.Text = path;
            if (string.IsNullOrWhiteSpace(ShareNameBox.Text))
            {
                ShareNameBox.Text = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            }
        }
    }

    private void OnAddShareClick(object? sender, RoutedEventArgs e)
    {
        var share = new RemoteShare { Name = (ShareNameBox.Text ?? "").Trim(), LocalPath = (SharePathBox.Text ?? "").Trim() };
        try
        {
            FormErrors.ShowError(this, null, "");
            SettingsService.UpdateRemote(remote => remote with { Shares = [.. remote.Shares, share] });
            ShareNameBox.Text = SharePathBox.Text = "";
            RemoteMessage.Show(F("„{0}“ ist freigegeben.", "“{0}” is shared.", share.Name), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            if (!FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                RemoteMessage.Show(exception.Message, InfoSeverity.Error);
            }
        }
    }

    private void OnPairingClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            ShowPairingCode(RemoteServer.CreatePairingCode());
        }
        catch (BusinessException exception)
        {
            RemoteMessage.Show(exception.Message, InfoSeverity.Error);
        }
        catch (NotImplementedException)
        {
            RemoteMessage.Show(T("Das Koppeln ist in dieser Version noch nicht verfügbar.", "Pairing is not available in this version yet."), InfoSeverity.Warning);
        }
    }

    /// <summary>The code another computer enters, big, with the time it ends.</summary>
    internal void ShowPairingCode(PairingCode code)
    {
        PairingCodeText.Text = code.Code;
        PairingExpiryText.Text = F("Gilt bis {0} Uhr. Ein neuer Code macht diesen ungültig.", "Valid until {0}. A new code makes this one invalid.", code.ExpiresAt.ToLocalTime().ToString("t", CultureInfo.CurrentCulture));
        PairingCard.IsVisible = true;
    }

    // ---------------------------------------------------------------------------------------------------------------- Erweitert

    private void OnSaveOAuthClick(object? sender, RoutedEventArgs e) => Apply(() =>
    {
        SettingsService.Update(settings => settings with
        {
            OAuthClients = new OAuthClientSettings
            {
                GoogleClientId = (GoogleIdBox.Text ?? "").Trim(),
                GoogleClientSecret = (GoogleSecretBox.Text ?? "").Trim(),
                MicrosoftClientId = (MicrosoftIdBox.Text ?? "").Trim(),
                DropboxClientId = (DropboxIdBox.Text ?? "").Trim(),
                BoxClientId = (BoxIdBox.Text ?? "").Trim(),
                BoxClientSecret = (BoxSecretBox.Text ?? "").Trim(),
            },
        });
        PageMessage.Show(T("Die App-Registrierungen sind gespeichert.", "The app registrations are saved."), InfoSeverity.Success);
    });

    private async void OnResetClick(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Einstellungen zurücksetzen?", "Reset settings?"),
                T("Erscheinungsbild, Mitteilungen, Übertragung, Updates und App-Registrierungen gehen auf den Anfang. Aufträge, Verbindungen, Cloud und Remote bleiben.", "Appearance, notifications, transfers, updates and app registrations go back to the start. Jobs, connections, cloud and Remote stay."),
                T("Zurücksetzen", "Reset"), isDestructive: true))
        {
            return;
        }

        Apply(() =>
        {
            SettingsService.Update(_ => new AppSettings());
            PageMessage.Show(T("Die Einstellungen sind zurückgesetzt.", "The settings are reset."), InfoSeverity.Success);
        });
    }

    private void OnOpenDataFolderClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(AppPaths.DataDirectory);

    private void OnOpenLogFolderClick(object? sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.LogDirectory);
        Ui.OpenExternal(AppPaths.LogDirectory);
    }

    // ---------------------------------------------------------------------------------------------------------------- Cloud

    /// <summary>The first way: MatCloud shows a code, the browser opens, the person confirms it there; ThixSync waits (Abbrechen ends it).</summary>
    private async void OnBrowserConnectClick(object? sender, RoutedEventArgs e)
    {
        if (_browserSignIn is not null)
        {
            return;
        }

        CloudMessage.Hide();
        FormErrors.ShowError(this, null, "");
        _browserSignIn = new CancellationTokenSource();
        ServerUrlBox.IsEnabled = DeviceNameBox.IsEnabled = BrowserConnectButton.IsEnabled = ShowPasswordSignInButton.IsEnabled = false;
        try
        {
            if (await CloudSyncService.ConnectInBrowserAsync(ServerUrlBox.Text ?? "", DeviceNameBox.Text ?? "", start => Ui.Post(() => ShowBrowserCode(start)),
                    Ui.OpenExternal, _browserSignIn.Token))
            {
                CloudMessage.Show(T("Verbunden. Deine Aufträge und Verbindungen werden jetzt mit der Cloud abgeglichen.", "Connected. Your jobs and connections are now synced with the cloud."), InfoSeverity.Success);
            }
        }
        catch (BusinessException exception)
        {
            if (!FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                CloudMessage.Show(exception.Message, InfoSeverity.Error);
            }
        }
        finally
        {
            _browserSignIn.Dispose();
            _browserSignIn = null;
            ServerUrlBox.IsEnabled = DeviceNameBox.IsEnabled = BrowserConnectButton.IsEnabled = ShowPasswordSignInButton.IsEnabled = true;
            ShowSignInWay(password: false);
            LoadCloud();
        }
    }

    /// <summary>The code of a started sign-in in the browser, big, with the hint to confirm it there.</summary>
    internal void ShowBrowserCode(DeviceLinkStart start)
    {
        _browserAddress = start.VerificationUrl;
        BrowserCodeText.Text = start.Code;
        BrowserSignIn.IsVisible = PasswordSignIn.IsVisible = false;
        BrowserCode.IsVisible = true;
        FocusAfterLayout(CancelLinkButton);
    }

    /// <summary>The way to sign in: in the browser (first) or with user name and password (second).</summary>
    internal void ShowSignInWay(bool password)
    {
        BrowserCode.IsVisible = false;
        BrowserSignIn.IsVisible = !password;
        PasswordSignIn.IsVisible = password;
    }

    private void OnShowPasswordSignInClick(object? sender, RoutedEventArgs e)
    {
        ShowSignInWay(password: true);
        FocusAfterLayout(string.IsNullOrEmpty(UserNameBox.Text) ? UserNameBox : PasswordBox);
    }

    private void OnShowBrowserSignInClick(object? sender, RoutedEventArgs e)
    {
        ShowSignInWay(password: false);
        FocusAfterLayout(BrowserConnectButton);
    }

    /// <summary>A control that has just become visible takes the focus once it is laid out (before that it cannot).</summary>
    private static void FocusAfterLayout(Control control) =>
        Dispatcher.UIThread.Post(() => control.Focus(NavigationMethod.Tab), DispatcherPriority.Loaded);

    private void OnOpenLinkClick(object? sender, RoutedEventArgs e)
    {
        if (_browserAddress is not null)
        {
            Ui.OpenExternal(_browserAddress);
        }
    }

    private void OnCancelLinkClick(object? sender, RoutedEventArgs e) => _browserSignIn?.Cancel();

    /// <summary>The second way: user name and password of a local account of MatCloud.</summary>
    private async void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        ConnectButton.IsEnabled = false;
        CloudMessage.Hide();
        try
        {
            FormErrors.ShowError(this, null, "");
            await CloudSyncService.ConnectAsync(ServerUrlBox.Text ?? "", UserNameBox.Text ?? "", PasswordBox.Text ?? "", DeviceNameBox.Text ?? "");
            PasswordBox.Text = "";
            CloudMessage.Show(T("Verbunden. Deine Aufträge und Verbindungen werden jetzt mit der Cloud abgeglichen.", "Connected. Your jobs and connections are now synced with the cloud."), InfoSeverity.Success);
        }
        catch (BusinessException exception)
        {
            if (!FormErrors.ShowError(this, exception.Field, exception.Message))
            {
                CloudMessage.Show(exception.Message, InfoSeverity.Error);
            }
        }
        finally
        {
            ConnectButton.IsEnabled = true;
            LoadCloud();
        }
    }

    private void OnSyncNowClick(object? sender, RoutedEventArgs e) => CloudSyncService.Kick();

    private void OnOpenCloudClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(SettingsService.Get().Cloud.ServerUrl);

    private async void OnDisconnectClick(object? sender, RoutedEventArgs e)
    {
        if (!await ConfirmDialog.AskAsync(Ui.WindowOf(this), T("Von der Cloud abmelden?", "Sign out of the cloud?"),
                T("Dieser Computer wird aus deinem Cloud-Konto entfernt und gleicht nicht mehr ab. Aufträge und Verbindungen auf diesem Computer bleiben erhalten.", "This computer is removed from your cloud account and stops syncing. Jobs and connections on this computer are kept."),
                T("Abmelden", "Sign out"), isDestructive: true))
        {
            return;
        }

        await CloudSyncService.DisconnectAsync();
        CloudMessage.Show(T("Abgemeldet.", "Signed out."), InfoSeverity.Info);
        LoadCloud();
    }

    // ---------------------------------------------------------------------------------------------------------------- Updates

    private async void OnCheckUpdateClick(object? sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        try
        {
            ShowUpdateResult(await UpdateCoordinator.CheckAsync());
        }
        catch (BusinessException exception)
        {
            UpdateMessage.Show(exception.Message, InfoSeverity.Error);
        }
        finally
        {
            CheckUpdateButton.IsEnabled = UpdateService.CanUpdate;
            LastCheckText.Text = UpdateService.LastCheck is { } last ? Formats.When(last) : "–";
        }
    }

    private void ShowUpdateResult(UpdateCheckResult result)
    {
        _availableUpdate = result.Manifest;
        InstallUpdateButton.IsVisible = result is { IsUpdateAvailable: true, CanInstall: true }; // else the message names the way
        UpdateMessage.Show(result.Message, result.HasFailed ? InfoSeverity.Warning : result.IsUpdateAvailable ? InfoSeverity.Success : InfoSeverity.Info);
    }

    private async void OnInstallUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null)
        {
            return;
        }

        InstallUpdateButton.IsEnabled = CheckUpdateButton.IsEnabled = false;
        UpdateProgress.IsVisible = true;
        try
        {
            await UpdateCoordinator.InstallAsync(_availableUpdate, new Progress<double>(value => UpdateProgress.Value = value), showWindow: true);
        }
        catch (Exception exception) when (exception is BusinessException or HttpRequestException or IOException)
        {
            UpdateMessage.Show(F("Das Update ist fehlgeschlagen: {0}", "The update failed: {0}", exception.Message), InfoSeverity.Error);
            InstallUpdateButton.IsEnabled = CheckUpdateButton.IsEnabled = true;
            UpdateProgress.IsVisible = false;
        }
    }

    /// <summary>An app MatLauncher keeps up to date: its page in the launcher (MatLauncher docs/MANAGED-APPS.md).</summary>
    private void OnShowInLauncherClick(object? sender, RoutedEventArgs e) => LauncherLink.ShowInLauncher();

    private void OnReleasePageClick(object? sender, RoutedEventArgs e) => Ui.OpenExternal(UpdateService.ReleasePageUrl(AppInfo.IsLocalBuild ? "release" : AppInfo.Channel));
}
