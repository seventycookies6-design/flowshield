using System.Collections.ObjectModel;
using System.Linq;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using FlowShield.Infrastructure;
using FlowShield.Models;
using FlowShield.Services;

namespace FlowShield.ViewModels;

public class SettingsViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    private readonly LicenseService _license;

    private UpdateService Updates => _main.Updates;

    public SettingsViewModel(MainViewModel main, LicenseService license)
    {
        _main = main;
        _license = license;

        CheckForUpdatesCommand = new AsyncRelayCommand(CheckForUpdatesAsync, () => !IsCheckingUpdates);
        RestartForUpdateCommand = new RelayCommand(RestartForUpdate, () => UpdateReady && _main.CanApplyUpdate);
        _versionText = $"Version {Updates.CurrentVersion}";
        _main.UpdateCoordinator.Changed += RefreshUpdateState;

        _licenseKeyInput = main.Settings.LicenseKey;
        _licenseEmailInput = main.Settings.LicenseEmail;

        ActivateCommand = new AsyncRelayCommand(ActivateAsync);
        GetProCommand = new RelayCommand(() => _main.OpenUpgradePage());
        DeactivateCommand = new AsyncRelayCommand(DeactivateAsync, () => IsPro);
        OpenLogCommand = new RelayCommand(OpenLog);
        SkipTodayCommand = new RelayCommand(ToggleSkipToday, () => CanSkipToday || SkippedToday);
        ExportJournalCommand = new RelayCommand(ExportJournal);
        ExportDataCommand = new RelayCommand(ExportData);
        RestoreBackupCommand = new RelayCommand(RestoreBackup, _ => !IsBusy && !_main.IsSprintRunning);
        // A sealed sprint locks the blocklist precisely so it can't be escaped;
        // relaunching the app would drop the shield entirely, same guard as
        // RestartForUpdate above.
        DeleteEverythingCommand = new AsyncRelayCommand(DeleteEverythingAsync, () => !IsBusy && !_main.IsSprintRunning);

        ToggleDevicesCommand = new AsyncRelayCommand(ToggleDevicesAsync);
        RefreshDevicesCommand = new AsyncRelayCommand(() => LoadDevicesAsync(force: true));
        RequestReleaseCommand = new RelayCommand(p => { if (p is DeviceRowViewModel d) d.IsConfirmingRelease = true; });
        CancelReleaseCommand = new RelayCommand(p => { if (p is DeviceRowViewModel d) d.IsConfirmingRelease = false; });
        ConfirmReleaseCommand = new AsyncRelayCommand(p => ReleaseDeviceAsync(p as DeviceRowViewModel));

        RefreshLicenseStatus();
    }

    public AsyncRelayCommand ActivateCommand { get; }
    public RelayCommand GetProCommand { get; }
    public AsyncRelayCommand DeactivateCommand { get; }
    public RelayCommand OpenLogCommand { get; }
    public AsyncRelayCommand CheckForUpdatesCommand { get; }
    public RelayCommand RestartForUpdateCommand { get; }
    public AsyncRelayCommand ToggleDevicesCommand { get; }
    public AsyncRelayCommand RefreshDevicesCommand { get; }
    public RelayCommand RequestReleaseCommand { get; }
    public RelayCommand CancelReleaseCommand { get; }
    public AsyncRelayCommand ConfirmReleaseCommand { get; }

    // ---------------------------------------------------------------- updates

    private string _versionText;
    public string VersionText { get => _versionText; private set => Set(ref _versionText, value); }

    private string _updateStatusText = "";
    public string UpdateStatusText { get => _updateStatusText; private set => Set(ref _updateStatusText, value); }

    public bool IsCheckingUpdates => _main.UpdateCoordinator.IsChecking;
    public bool UpdateReady => Updates.UpdateReady;
    public string UpdateReadyText => UpdateReady ? $"Version {Updates.PendingVersion} is ready" : "";
    public bool UpdateDeferred => UpdateReady && !_main.CanApplyUpdate;
    public string UpdateDeferredText => "Finish your sprint, break or study cycle and wait for active shields to end before restarting.";

    public bool AutoCheckUpdates
    {
        get => _main.Settings.AutoCheckUpdates;
        set
        {
            if (_main.Settings.AutoCheckUpdates == value) return;
            _main.Settings.AutoCheckUpdates = value;
            _main.SaveSettings();
            Raise();
        }
    }

    public void RefreshUpdateState()
    {
        Raise(nameof(IsCheckingUpdates));
        Raise(nameof(UpdateReady));
        Raise(nameof(UpdateReadyText));
        Raise(nameof(UpdateDeferred));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>Updates only apply to an installed copy, not a dev build.</summary>
    public bool UpdatesSupported => Updates.IsSupported;

    private async Task CheckForUpdatesAsync()
    {
        if (!Updates.IsSupported)
        {
            UpdateStatusText = "Updates apply to installed copies only.";
            return;
        }

        if (IsCheckingUpdates) return;
        UpdateStatusText = "Checking for updates…";
        try
        {
            var version = await _main.UpdateCoordinator.CheckAndDownloadAsync(DateTime.UtcNow);
            if (version is null)
            {
                UpdateStatusText = UpdateReady ? ""
                    : Updates.LastCheckFailed ? "Couldn't reach the update server. Try again later."
                    : "You're on the latest version.";
            }
            else
            {
                UpdateStatusText = "";
            }
        }
        finally
        {
            RefreshUpdateState();
        }
    }

    private void RestartForUpdate()
    {
        // A sealed sprint locks the blocklist precisely so it can't be escaped;
        // restarting would drop the shield entirely, so the update waits.
        if (!_main.CanApplyUpdate)
        {
            UpdateStatusText = UpdateDeferredText;
            return;
        }

        _main.SaveSettings();
        if (!Updates.ApplyAndRestart(_main.UpdateActivity))
        {
            UpdateStatusText = "Could not apply the update. See the diagnostic log.";
        }
    }

    // ------------------------------------------------------------- licensing

    private string _licenseKeyInput;
    public string LicenseKeyInput
    {
        get => _licenseKeyInput;
        set
        {
            if (!Set(ref _licenseKeyInput, value)) return;
            // The devices on show belong to the key that was refused. A
            // different key in the field is a different license.
            if (IsDeviceRescue && !string.Equals((value ?? "").Trim(), _rescueKey, StringComparison.OrdinalIgnoreCase))
                EndDeviceRescue();
        }
    }

    private string _licenseEmailInput;
    public string LicenseEmailInput { get => _licenseEmailInput; set => Set(ref _licenseEmailInput, value); }

    /// <summary>Basalt has been bought and activated here.</summary>
    public bool IsPro => _main.IsPro;
    public bool IsNotPro => !_main.IsPro;

    /// <summary>Bought, or inside the free trial.</summary>
    public bool HasAccess => _main.HasAccess;

    /// <summary>Inside the free trial, licence not yet bought (UI-SPEC.md A3:
    /// gates the big "days left" number so it only shows while it's true).</summary>
    public bool IsTrial => _main.IsTrial;

    /// <summary>Days left in the free trial, for the big tabular number next
    /// to the licence status (UI-SPEC.md A3, matching the app-pages sketch's
    /// "05 days left" treatment).</summary>
    public int TrialDaysLeft => _main.TrialDaysLeft;

    private string _licenseStatusText = "";
    /// <summary>The line the automation suite asserts on. Contains "Licence active" once bought.</summary>
    public string LicenseStatusText { get => _licenseStatusText; private set => Set(ref _licenseStatusText, value); }

    private string _licenseDetailText = "";
    public string LicenseDetailText { get => _licenseDetailText; private set => Set(ref _licenseDetailText, value); }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; private set => Set(ref _isBusy, value); }

    private async Task ActivateAsync()
    {
        if (IsBusy) return;
        var keyInput = LicenseKeyInput;
        var emailInput = LicenseEmailInput;

        // Nothing typed is not a server problem, so it never reaches the
        // "couldn't reach the server" wording below.
        if (string.IsNullOrWhiteSpace(keyInput) && string.IsNullOrWhiteSpace(emailInput))
        {
            LicenseStatusText = "Not activated";
            LicenseDetailText = "Enter your license key, or the email you paid with.";
            return;
        }

        IsBusy = true;
        // The licence server may be a sleeping Render free instance — the
        // first request after idle can take up to a minute. Roadmap 5.2:
        // start with the honest "contacting" copy; ValidateAsync's progress
        // callback swaps it for the "waking up" message once the wait has
        // gone on long enough to say so (LicenseWaitCopy.MessageFor).
        LicenseStatusText = LicenseWaitCopy.MessageFor(0);
        LicenseDetailText = "";

        // Progress<T> posts to the UI thread, so a report made just before the
        // answer arrived can land after it; once the answer is in, ignore it.
        var answered = false;
        var progress = new Progress<string>(message =>
        {
            if (!answered) LicenseStatusText = message;
        });

        try
        {
            var result = await _license.ValidateAsync(keyInput, emailInput, _main.Settings, progress);
            answered = true;

            if (result.IsPro)
            {
                EndDeviceRescue();
                LicenseKeyInput = _main.Settings.LicenseKey;
                LicenseEmailInput = _main.Settings.LicenseEmail;
                _main.OnTierChanged();
                RefreshLicenseStatus();
                _main.Toast("Basalt activated. Thanks for buying it.");
            }
            else if (LicenseWaitCopy.IsTransportFailure(result.Definitive))
            {
                // A timeout or dropped connection is not a verdict on the key —
                // never word it like a rejection (Roadmap 5.2).
                LicenseStatusText = "Couldn't reach the license server";
                LicenseDetailText = result.Message;
            }
            else if (result.Status == "device_limit_reached")
            {
                // Roadmap 5.7: show the cap right where it blocked the user,
                // with the list to act on inline, instead of just an error.
                //
                // Nothing is stored for this license yet (the key is saved
                // only once activation succeeds), so the key just typed is
                // kept in memory for this attempt: it is what lists the
                // devices, releases one, and then finishes activating without
                // being typed again. It is never written to settings here.
                LicenseStatusText = "Not activated";
                var limit = _main.Settings.DeviceLimit > 0 ? _main.Settings.DeviceLimit : 3;
                var typedKey = (keyInput ?? "").Trim();
                if (typedKey.Length == 0)
                {
                    // Activated by email: an email address alone must never
                    // list or release devices, so the key is asked for.
                    EndDeviceRescue();
                    LicenseDetailText = $"This license is on {limit} devices. Enter its license key, "
                        + "from your receipt email, to see them and release one.";
                }
                else
                {
                    _rescueKey = typedKey;
                    IsDeviceRescue = true;
                    LicenseDetailText = $"This license is on {limit} devices. Release one to activate here.";
                    IsBusy = false;
                    await LoadDevicesAsync(force: true);
                    IsDevicesExpanded = true;
                }
            }
            else
            {
                LicenseStatusText = "Not activated";
                LicenseDetailText = result.Message;
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task DeactivateAsync()
    {
        if (!Views.ConfirmDeleteDialog.Ask(
                "Deactivate Basalt on this PC? Its seat is released so another device can use it. "
                + "You can activate here again later with your license key.",
                "Deactivate"))
            return;

        IsBusy = true;
        // Releasing the seat rides the same ladder as activating: the server
        // sleeps and takes about a minute to wake, so say what is happening.
        LicenseStatusText = LicenseWaitCopy.MessageFor(0);
        LicenseDetailText = "";

        var answered = false;
        var progress = new Progress<string>(message =>
        {
            if (!answered) LicenseStatusText = message;
        });

        try
        {
            var result = await _license.DeactivateAsync(
                _main.Settings, progress, keepLicenseIfSeatNotReleased: true);
            answered = true;

            if (!result.Deactivated)
            {
                // The seat is still held, so the license stays: wiping it here
                // would leave a seat nobody on this PC could give back.
                RefreshLicenseStatus();
                LicenseStatusText = "Still active on this PC";
                LicenseDetailText = LicenseWaitCopy.SeatNotReleasedMessage;
                return;
            }

            LicenseKeyInput = "";
            LicenseEmailInput = "";
            _main.OnTierChanged();
            RefreshLicenseStatus();
            _main.Toast(LicenseWaitCopy.DeactivatedMessage);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string _deviceText = "";
    public string DeviceText { get => _deviceText; private set => Set(ref _deviceText, value); }

    public void RefreshLicenseStatus()
    {
        var settings = _main.Settings;

        if (_main.IsPro)
        {
            LicenseStatusText = "License active";
            var checkedAt = settings.LicenseCheckedUtc?.ToLocalTime();
            LicenseDetailText =
                (string.IsNullOrWhiteSpace(settings.LicenseEmail)
                    ? "Basalt is yours — every feature, for good."
                    : $"Bought by {settings.LicenseEmail}. Every feature, for good.")
                + (checkedAt is null ? "" : $" Last verified {TimeText.DateAndTime(checkedAt.Value)}.");

            // Shown while things are fine, not only once someone is locked out —
            // a seat limit discovered at the moment it blocks you feels arbitrary.
            DeviceText = settings.DeviceLimit > 0
                ? $"Active on {settings.DeviceCount} of {settings.DeviceLimit} devices. "
                  + "Deactivating here frees this one for another device."
                : "";
        }
        else if (_main.IsTrial)
        {
            var days = _main.TrialDaysLeft;
            // #434: the trial is stated once on the license card, here. The
            // big "07 days left" number that repeated it is gone, and the
            // price is on the card's one Buy button.
            LicenseStatusText = $"Free trial, {days} day{(days == 1 ? "" : "s")} left";
            LicenseDetailText = "Everything is unlocked during the trial. Basalt is a one-time "
                                + "purchase, not a subscription.";
            DeviceText = "";
        }
        else
        {
            // The lock screen covers Settings now and shows this detail line
            // under its key field, so it stays empty until an activation
            // answers: the lock screen's own paragraph says the rest (#434).
            LicenseStatusText = "Free trial ended";
            LicenseDetailText = "";
            DeviceText = "";
        }

        Raise(nameof(IsPro));
        Raise(nameof(IsNotPro));
        Raise(nameof(HasAccess));
        Raise(nameof(HasDeviceInfo));
        Raise(nameof(ShowDevices));
        Raise(nameof(IsTrial));
        Raise(nameof(TrialDaysLeft));
    }

    public bool HasDeviceInfo => !string.IsNullOrEmpty(DeviceText);

    // ------------------------------------- device-cap rescue (overhaul 10a)

    /// <summary>
    /// The license key typed in an activation that was refused because every
    /// seat is taken. Memory only, for that attempt: never saved, cleared when
    /// activation succeeds or the key field changes.
    /// </summary>
    private string _rescueKey = "";

    private bool _isDeviceRescue;
    /// <summary>
    /// Activation was refused at the device limit and the refused license's
    /// devices are on show so one can be released, here and on the trial-ended
    /// lock screen.
    /// </summary>
    public bool IsDeviceRescue
    {
        get => _isDeviceRescue;
        private set
        {
            if (Set(ref _isDeviceRescue, value)) Raise(nameof(ShowDevices));
        }
    }

    /// <summary>The devices list has a license to list: the one activated
    /// here, or the one whose activation was just refused for the cap.</summary>
    public bool ShowDevices => IsPro || IsDeviceRescue;

    private void EndDeviceRescue()
    {
        if (!IsDeviceRescue && _rescueKey.Length == 0) return;
        _rescueKey = "";
        IsDeviceRescue = false;
        // That list was another license's, or is out of date now that this PC
        // has a seat: drop it, and let the next expand fetch a fresh one.
        _devicesGeneration++;
        IsLoadingDevices = false;
        Devices.Clear();
        DevicesStatusText = "";
        _devicesLoadedOnce = false;
        IsDevicesExpanded = false;
    }

    // -------------------------------------------- devices (Roadmap 5.7)

    public ObservableCollection<DeviceRowViewModel> Devices { get; } = new();

    private bool _isDevicesExpanded;
    /// <summary>Card state, not a toggle for the list — collapsing does not
    /// clear what was already loaded, so re-expanding is instant.</summary>
    public bool IsDevicesExpanded { get => _isDevicesExpanded; private set => Set(ref _isDevicesExpanded, value); }

    private bool _isLoadingDevices;
    public bool IsLoadingDevices { get => _isLoadingDevices; private set => Set(ref _isLoadingDevices, value); }

    private string _devicesStatusText = "";
    public string DevicesStatusText { get => _devicesStatusText; private set => Set(ref _devicesStatusText, value); }

    private bool _devicesLoadedOnce;

    /// <summary>
    /// Bumped by every list fetch and every release. A response is applied only
    /// if nothing newer started while it was in flight, so a slow Refresh that
    /// lands after a Release and its reload cannot bring the released device
    /// back (#290).
    /// </summary>
    private int _devicesGeneration;

    /// <summary>
    /// Roadmap 5.7: the list is fetched only when the card is expanded (the
    /// first time) or the Refresh button is pressed — never on a timer or in
    /// the background. Collapsing and re-expanding does not re-fetch.
    /// </summary>
    private async Task ToggleDevicesAsync()
    {
        IsDevicesExpanded = !IsDevicesExpanded;
        if (IsDevicesExpanded && !_devicesLoadedOnce)
        {
            await LoadDevicesAsync(force: false);
        }
    }

    private async Task LoadDevicesAsync(bool force)
    {
        if (!force && _devicesLoadedOnce) return;

        var generation = ++_devicesGeneration;
        IsLoadingDevices = true;
        DevicesStatusText = "";
        try
        {
            var rescue = IsDeviceRescue;
            var result = await _license.ListDevicesAsync(_main.Settings, rescue ? _rescueKey : null);
            if (generation != _devicesGeneration) return;
            _devicesLoadedOnce = true;

            Devices.Clear();
            if (!result.Ok)
            {
                DevicesStatusText = result.Error ?? "Couldn't load your devices.";
                return;
            }

            foreach (var device in result.Devices)
                Devices.Add(new DeviceRowViewModel(device));

            // The card already shows count/limit while things are fine
            // (DeviceText above); keep it in step with what was just fetched.
            // Routed through LicenseService.SaveDeviceCounts (its
            // MutateAndSave) rather than written directly here — #202.
            _license.SaveDeviceCounts(_main.Settings, result.DeviceCount, result.DeviceLimit);
            // Not while rescuing: the card is showing why activation was
            // refused, and a refresh would replace that with the trial line.
            if (!rescue) RefreshLicenseStatus();
        }
        finally
        {
            if (generation == _devicesGeneration) IsLoadingDevices = false;
        }
    }

    private async Task ReleaseDeviceAsync(DeviceRowViewModel? device)
    {
        if (device is null || !device.CanRelease) return;

        // Any list already in flight was asked for before this release, so it
        // may still contain the device: let it go stale.
        _devicesGeneration++;
        IsLoadingDevices = false;
        device.IsReleasing = true;
        try
        {
            var rescueKey = IsDeviceRescue ? _rescueKey : null;
            var ok = await _license.ReleaseDeviceAsync(_main.Settings, device.DeviceToken, rescueKey);
            if (ok && rescueKey is not null)
            {
                // The seat this PC was refused is free now: finish the
                // activation with the key from that attempt, so nothing has
                // to be typed again. (The field still holds that key: editing
                // it to anything else ends the rescue.)
                Devices.Remove(device);
                LicenseKeyInput = rescueKey;
                await ActivateAsync();
            }
            else if (ok)
            {
                Devices.Remove(device);
                _main.Toast($"Released {device.Name}. That seat is free for another device.");
                await LoadDevicesAsync(force: true);
            }
            else
            {
                device.IsConfirmingRelease = false;
                DevicesStatusText = "Couldn't release that device. Try again.";
            }
        }
        finally
        {
            device.IsReleasing = false;
        }
    }

    // ----------------------------------------------------------- preferences

    public bool StartWithWindows
    {
        get => _main.Settings.StartWithWindows;
        set
        {
            if (_main.Settings.StartWithWindows == value) return;
            _main.Settings.StartWithWindows = value;
            // This is an explicit user action, so it applies to whichever copy
            // is running. Only the automatic launch-time repair is install-only.
            StartupEntry.Set(value);
            _main.SaveSettings();
            Raise();
        }
    }

    public bool HardKillModeEnabled
    {
        get => _main.Settings.HardKillModeEnabled;
        set
        {
            if (value && _main.IsLocked)
            {
                _main.Toast("Your free trial has ended. Buy Basalt to use hard kill mode.");
                Raise();
                return;
            }
            if (_main.Settings.HardKillModeEnabled == value) return;
            _main.Settings.HardKillModeEnabled = value;
            _main.SaveSettings();
            Raise();
        }
    }

    /// <summary>
    /// The Soft shield's full-screen notice (F7). Soft never closes anything on
    /// its own — the notice's Close is the user's choice — so this is the only
    /// thing it does that is visible from outside Basalt, which is also
    /// why someone might want it off.
    /// </summary>
    public bool ShowSoftOverlayEnabled
    {
        get => _main.Settings.ShowSoftOverlayEnabled;
        set
        {
            if (_main.Settings.ShowSoftOverlayEnabled == value) return;
            _main.Settings.ShowSoftOverlayEnabled = value;
            _main.SaveSettings();
            Raise();
        }
    }

    /// <summary>The switch's caption, ending in the notice's own note so the two can't drift apart.</summary>
    public string SoftOverlayCaption =>
        "When a blocked app comes to the front during a Soft sprint, or a browser tab names a "
        + "blocked website during any sprint, Basalt says so over it. "
        + SoftOverlayCopy.CloseNote;

    public bool MinimizeToTrayOnClose
    {
        get => _main.Settings.MinimizeToTrayOnClose;
        set
        {
            if (_main.Settings.MinimizeToTrayOnClose == value) return;
            _main.Settings.MinimizeToTrayOnClose = value;
            _main.SaveSettings();
            Raise();
        }
    }

    /// <summary>
    /// Off by default (F4). MainWindow reacts to this changing by
    /// registering or unregistering Ctrl+Alt+F with <c>RegisterHotKey</c>,
    /// and turns it back off through this same setter if the combination
    /// turns out to be taken by another app.
    /// </summary>
    public bool GlobalHotkeyEnabled
    {
        get => _main.Settings.GlobalHotkeyEnabled;
        set
        {
            if (_main.Settings.GlobalHotkeyEnabled == value) return;
            _main.Settings.GlobalHotkeyEnabled = value;
            _main.SaveSettings();
            Raise();
        }
    }

    /// <summary>
    /// The mini timer opening by itself (overhaul item 23). MainWindow reacts
    /// to this changing, so the switch takes effect while a sprint runs.
    /// </summary>
    public bool ShowMiniTimerWhenAway
    {
        get => _main.Settings.ShowMiniTimerWhenAway;
        set
        {
            if (_main.Settings.ShowMiniTimerWhenAway == value) return;
            _main.Settings.ShowMiniTimerWhenAway = value;
            _main.SaveSettings();
            Raise();
        }
    }

    public string ShowMiniTimerWhenAwayLabel => MiniTimerCopy.SwitchLabel;
    public string ShowMiniTimerWhenAwayCaption => MiniTimerCopy.SwitchCaption;

    // ----------------------------------------------------------- appearance

    /// <summary>
    /// System, Dark or Light (F21, DESIGN_SYSTEM.md §12). System is the
    /// default and follows Windows' own app theme, changing with it while the
    /// app runs. Applied straight away, then saved — the tokens dictionary is
    /// swapped by <see cref="ThemeService"/>, nothing restarts.
    /// </summary>
    public AppTheme Theme
    {
        get => _main.Settings.Theme;
        set
        {
            if (_main.Settings.Theme == value) return;
            _main.Settings.Theme = value;
            ThemeService.Apply(value);
            _main.SaveSettings();
            Raise();
            Raise(nameof(ThemeIsSystem));
            Raise(nameof(ThemeIsDark));
            Raise(nameof(ThemeIsLight));
        }
    }

    /// <summary>
    /// One property per option, because a RadioButton binds a bool. Setting one
    /// to false is the other option's setter arriving a moment later, so only a
    /// true is acted on.
    /// </summary>
    public bool ThemeIsSystem
    {
        get => Theme == AppTheme.System;
        set { if (value) Theme = AppTheme.System; }
    }

    public bool ThemeIsDark
    {
        get => Theme == AppTheme.Dark;
        set { if (value) Theme = AppTheme.Dark; }
    }

    public bool ThemeIsLight
    {
        get => Theme == AppTheme.Light;
        set { if (value) Theme = AppTheme.Light; }
    }

    public string LicenseServerUrl
    {
        get => _main.Settings.LicenseServerUrl;
        set
        {
            var v = (value ?? "").Trim();
            if (_main.Settings.LicenseServerUrl == v) return;
            _main.Settings.LicenseServerUrl = v;
            _main.SaveSettings();
            Raise();
        }
    }

    public string SettingsFilePath => _main.SettingsService.SettingsPath;

    // -------------------------------------------------------- daily goal (F15)

    public bool GoalOff
    {
        get => _main.Settings.DailyGoalKind == DailyGoalKind.None;
        set { if (value) SetGoalKind(DailyGoalKind.None); }
    }

    public bool GoalInMinutes
    {
        get => _main.Settings.DailyGoalKind == DailyGoalKind.Minutes;
        set { if (value) SetGoalKind(DailyGoalKind.Minutes); }
    }

    public bool GoalInSprints
    {
        get => _main.Settings.DailyGoalKind == DailyGoalKind.Sprints;
        set { if (value) SetGoalKind(DailyGoalKind.Sprints); }
    }

    /// <summary>
    /// Switching kind re-reads the target rather than carrying it across:
    /// "90" as minutes is a normal day, "90" as sprints is nobody's day.
    /// </summary>
    private void SetGoalKind(DailyGoalKind kind)
    {
        if (_main.Settings.DailyGoalKind == kind) return;
        _main.Settings.DailyGoalKind = kind;

        _main.Settings.DailyGoalTarget = kind switch
        {
            DailyGoalKind.Minutes => 90,
            DailyGoalKind.Sprints => 3,
            _ => 0,
        };
        _goalTargetText = _main.Settings.DailyGoalTarget.ToString();

        _main.SaveSettings();
        RaiseGoalState();
    }

    private string _goalTargetText = "";

    /// <summary>
    /// Free text so a half-typed number doesn't fight the user. Anything that
    /// isn't a number in range is rejected and reported, not silently coerced.
    /// </summary>
    public string GoalTargetText
    {
        get => string.IsNullOrEmpty(_goalTargetText)
            ? _main.Settings.DailyGoalTarget.ToString()
            : _goalTargetText;
        set
        {
            _goalTargetText = value ?? "";
            Raise();

            var kind = _main.Settings.DailyGoalKind;
            if (kind == DailyGoalKind.None) return;

            if (!int.TryParse(_goalTargetText.Trim(), out var parsed))
            {
                GoalTargetError = "Enter a number.";
                return;
            }

            var clamped = DailyGoal.ClampTarget(kind, parsed);
            if (clamped != parsed)
            {
                GoalTargetError = kind == DailyGoalKind.Minutes
                    ? $"Between {DailyGoal.MinMinutes} and {DailyGoal.MaxMinutes} minutes."
                    : $"Between {DailyGoal.MinSprints} and {DailyGoal.MaxSprints} sprints.";
                return;
            }

            GoalTargetError = "";
            if (_main.Settings.DailyGoalTarget == clamped) return;
            _main.Settings.DailyGoalTarget = clamped;
            _main.SaveSettings();
            RaiseGoalState();
        }
    }

    private string _goalTargetError = "";
    public string GoalTargetError
    {
        get => _goalTargetError;
        private set { Set(ref _goalTargetError, value); Raise(nameof(GoalTargetErrorVisible)); }
    }

    public bool GoalTargetErrorVisible => !string.IsNullOrEmpty(GoalTargetError);

    public string GoalUnitLabel =>
        _main.Settings.DailyGoalKind == DailyGoalKind.Sprints ? "sprints per day" : "minutes per day";

    public bool GoalTargetVisible => _main.Settings.DailyGoalKind != DailyGoalKind.None;

    /// <summary>Days off left in the rolling week, for the button's caption.</summary>
    public string SkipRemainingText
    {
        get
        {
            var used = DailyGoal.SkipsUsedInWindow(_main.Settings, DateTime.Now);
            var left = Math.Max(0, DailyGoal.SkipsPerWeek - used);
            return left == 1 ? "1 day off left this week" : $"{left} days off left this week";
        }
    }

    public bool SkippedToday => DailyGoal.IsSkipped(_main.Settings, DateTime.Now);

    public bool CanSkipToday => DailyGoal.CanSkip(_main.Settings, DateTime.Now);

    public string SkipButtonText => SkippedToday ? "Undo day off" : "Take today off";

    public RelayCommand SkipTodayCommand { get; private set; } = null!;

    private void ToggleSkipToday()
    {
        var today = DateTime.Now;

        if (DailyGoal.IsSkipped(_main.Settings, today)) DailyGoal.Unskip(_main.Settings, today);
        else if (!DailyGoal.Skip(_main.Settings, today)) return;

        _main.SaveSettings();
        RaiseGoalState();
        _main.Today.RefreshStats();
    }

    private void RaiseGoalState()
    {
        Raise(nameof(GoalOff));
        Raise(nameof(GoalInMinutes));
        Raise(nameof(GoalInSprints));
        Raise(nameof(GoalTargetText));
        Raise(nameof(GoalTargetVisible));
        Raise(nameof(GoalUnitLabel));
        Raise(nameof(SkipRemainingText));
        Raise(nameof(SkippedToday));
        Raise(nameof(CanSkipToday));
        Raise(nameof(SkipButtonText));
        // RelayCommand rides CommandManager.RequerySuggested, so the button's
        // enabled state follows without being told.
        _main.Today.RefreshStats();
    }

    // ---------------------------------------------------- journal export (F17)

    private DateTime _exportFrom = DateTime.Now.Date.AddDays(-29);
    public DateTime ExportFrom
    {
        get => _exportFrom;
        set { if (Set(ref _exportFrom, value)) RaiseExportState(); }
    }

    private DateTime _exportTo = DateTime.Now.Date;
    public DateTime ExportTo
    {
        get => _exportTo;
        set { if (Set(ref _exportTo, value)) RaiseExportState(); }
    }

    private ExportFormat _exportFormat = ExportFormat.Csv;

    public bool ExportAsCsv
    {
        get => _exportFormat == ExportFormat.Csv;
        set { if (value) SetExportFormat(ExportFormat.Csv); }
    }

    public bool ExportAsMarkdown
    {
        get => _exportFormat == ExportFormat.Markdown;
        set { if (value) SetExportFormat(ExportFormat.Markdown); }
    }

    private void SetExportFormat(ExportFormat format)
    {
        if (_exportFormat == format) return;
        _exportFormat = format;
        RaiseExportState();
    }

    private string _exportStatusText = "";
    public string ExportStatusText
    {
        get => _exportStatusText;
        private set { Set(ref _exportStatusText, value); Raise(nameof(ExportStatusVisible)); }
    }

    public bool ExportStatusVisible => !string.IsNullOrEmpty(ExportStatusText);

    /// <summary>How many sessions the chosen range covers, before saving anything.</summary>
    public string ExportRangeText
    {
        get
        {
            var count = JournalExport.InRange(_main.Settings.Sessions, ExportFrom, ExportTo).Count;
            return count == 1 ? "1 sprint in this range" : $"{count} sprints in this range";
        }
    }

    public RelayCommand ExportJournalCommand { get; private set; } = null!;

    private void ExportJournal()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = JournalExport.SuggestedFileName(ExportFrom, ExportTo, _exportFormat),
            Filter = _exportFormat == ExportFormat.Csv
                ? "CSV (spreadsheet)|*.csv"
                : "Markdown|*.md",
            AddExtension = true,
            OverwritePrompt = true,
        };

        // No default directory is set: the file goes where the customer says,
        // and nowhere else.
        if (dialog.ShowDialog() != true)
        {
            ExportStatusText = "";
            return;
        }

        try
        {
            var written = JournalExportService.Write(
                dialog.FileName, _main.Settings.Sessions, ExportFrom, ExportTo, _exportFormat);

            // An empty range still writes the file, with its header and nothing
            // under it — saying "nothing to export" after a save dialog would
            // leave someone wondering whether it failed.
            ExportStatusText = written == 0
                ? "Saved. No sprints in that range, so the file has headings only."
                : $"Saved {written} sprint{(written == 1 ? "" : "s")}.";
            _main.Toast("Journal exported.");
        }
        catch (Exception ex)
        {
            Log.Info($"journal export failed: {ex.Message}");
            ExportStatusText = "Could not save that file. Try another folder.";
        }
    }

    private void RaiseExportState()
    {
        Raise(nameof(ExportAsCsv));
        Raise(nameof(ExportAsMarkdown));
        Raise(nameof(ExportRangeText));
        ExportStatusText = "";
    }

    /// <summary>
    /// Re-counts the sprints in the chosen range. Called when the Settings page
    /// is opened, because sprints are finished on another page entirely.
    /// </summary>
    public void RefreshExportState() => Raise(nameof(ExportRangeText));

    // ------------------------------------------------------ notifications (F19)

    /// <summary>The master switch; turning it off silences every notification.</summary>
    public bool NotificationsEnabled
    {
        get => _main.Settings.NotificationsEnabled;
        set
        {
            if (_main.Settings.NotificationsEnabled == value) return;
            _main.Settings.NotificationsEnabled = value;
            _main.SaveSettings();
            Raise();
            Raise(nameof(NotifySprintStarted));
            Raise(nameof(NotifyFiveMinutesLeft));
            Raise(nameof(NotifySprintComplete));
            Raise(nameof(NotifySprintInterrupted));
            Raise(nameof(NotifyTrialEnding));
            Raise(nameof(NotifyAppClosing));
            Raise(nameof(NotifyBreakOver));
            Raise(nameof(NotifyScheduledSprint));
            Raise(nameof(NotifyUpdateReady));
        }
    }

    public bool NotifySprintStarted
    {
        get => IsOn(NotificationKind.SprintStarted);
        set => SetNotification(NotificationKind.SprintStarted, value);
    }

    public bool NotifyFiveMinutesLeft
    {
        get => IsOn(NotificationKind.FiveMinutesLeft);
        set => SetNotification(NotificationKind.FiveMinutesLeft, value);
    }

    public bool NotifySprintComplete
    {
        get => IsOn(NotificationKind.SprintComplete);
        set => SetNotification(NotificationKind.SprintComplete, value);
    }

    public bool NotifySprintInterrupted
    {
        get => IsOn(NotificationKind.SprintInterrupted);
        set => SetNotification(NotificationKind.SprintInterrupted, value);
    }

    public bool NotifyTrialEnding
    {
        get => IsOn(NotificationKind.TrialEnding);
        set => SetNotification(NotificationKind.TrialEnding, value);
    }

    public bool NotifyAppClosing
    {
        get => IsOn(NotificationKind.AppClosing);
        set => SetNotification(NotificationKind.AppClosing, value);
    }

    public bool NotifyBreakOver
    {
        get => IsOn(NotificationKind.BreakOver);
        set => SetNotification(NotificationKind.BreakOver, value);
    }

    /// <summary>
    /// The small on-screen band (overhaul item 24). Its own switch, not one of
    /// the notification kinds: it is there for when a notification is not seen.
    /// </summary>
    public bool ShowNoticesOnScreen
    {
        get => _main.Settings.ShowNoticesOnScreen;
        set
        {
            if (_main.Settings.ShowNoticesOnScreen == value) return;
            _main.Settings.ShowNoticesOnScreen = value;
            _main.SaveSettings();
            Raise();
        }
    }

    /// <summary>The switch's explanation, limit included: it says what the band cannot do rather than promise it.</summary>
    public string ShowNoticesOnScreenCaption => NoticeBandCopy.SwitchCaption;

    /// <summary>A schedule's heads-up, a start without asking, and a missed start (F6).</summary>
    public bool NotifyScheduledSprint
    {
        get => IsOn(NotificationKind.ScheduledSprint);
        set => SetNotification(NotificationKind.ScheduledSprint, value);
    }

    public bool NotifyUpdateReady
    {
        get => IsOn(NotificationKind.UpdateReady);
        set => SetNotification(NotificationKind.UpdateReady, value);
    }

    // ------------------------------------------------------------ breaks (F5)

    /// <summary>
    /// The two break lengths, as text for the same reason the custom sprint
    /// length is: "abc" has to be refused with a message rather than silently
    /// leaving the old number in place.
    /// </summary>
    private string? _shortBreakText;
    public string ShortBreakMinutesText
    {
        get => _shortBreakText ??= _main.Settings.ShortBreakMinutes.ToString();
        set => SetBreakMinutes(ref _shortBreakText, value, isLong: false);
    }

    private string? _longBreakText;
    public string LongBreakMinutesText
    {
        get => _longBreakText ??= _main.Settings.LongBreakMinutes.ToString();
        set => SetBreakMinutes(ref _longBreakText, value, isLong: true);
    }

    public string BreakMinutesError =>
        $"Choose between {CycleState.MinBreakMinutes} and {CycleState.MaxBreakMinutes} minutes.";

    private bool _shortBreakInvalid;
    public bool ShortBreakErrorVisible { get => _shortBreakInvalid; private set => Set(ref _shortBreakInvalid, value); }

    private bool _longBreakInvalid;
    public bool LongBreakErrorVisible { get => _longBreakInvalid; private set => Set(ref _longBreakInvalid, value); }

    public string LongBreakExplanation =>
        $"The longer break comes after every {CycleState.LongBreakEvery} completed sprints in a row.";

    private void SetBreakMinutes(ref string? field, string? value, bool isLong,
                                 [CallerMemberName] string? name = null)
    {
        var text = value ?? "";
        if (field == text) return;
        field = text;
        Raise(name);

        var valid = int.TryParse(text.Trim(), out var minutes) && CycleState.IsValidBreakMinutes(minutes);
        if (isLong) LongBreakErrorVisible = !valid;
        else ShortBreakErrorVisible = !valid;
        if (!valid) return;

        if (isLong) _main.Settings.LongBreakMinutes = minutes;
        else _main.Settings.ShortBreakMinutes = minutes;
        _main.Today.RefreshBreakOffer();
        _main.SaveSettings();
    }

    private bool IsOn(NotificationKind kind) => _main.Settings.IsNotificationOn(kind);

    private void SetNotification(NotificationKind kind, bool on, [CallerMemberName] string? name = null)
    {
        if (IsOn(kind) == on) return;
        _main.Settings.SetNotification(kind, on);
        _main.SaveSettings();
        Raise(name);
    }

    private void OpenLog() => _main.OpenUrl(Log.Path);

    // --------------------------------------------------------- your data (F23)

    /// <summary>Where settings.json lives, shown so "Your data" says exactly
    /// where the DPAPI-encrypted file is, not just that one exists.</summary>
    public string DataFilePath => _main.SettingsService.SettingsPath;

    public RelayCommand ExportDataCommand { get; private set; } = null!;
    public AsyncRelayCommand DeleteEverythingCommand { get; private set; } = null!;

    private string _dataStatusText = "";
    public string DataStatusText
    {
        get => _dataStatusText;
        private set { Set(ref _dataStatusText, value); Raise(nameof(DataStatusVisible)); }
    }

    public bool DataStatusVisible => !string.IsNullOrEmpty(DataStatusText);

    private void ExportData()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            FileName = $"basalt-data-{DateTime.Now:yyyy-MM-dd}.json",
            Filter = "JSON|*.json",
            AddExtension = true,
            OverwritePrompt = true,
        };

        // No default directory: the file goes where the customer says, same
        // rule as the journal export.
        if (dialog.ShowDialog() != true)
        {
            DataStatusText = "";
            return;
        }

        try
        {
            DataPrivacyService.Export(dialog.FileName, _main.Settings);
            DataStatusText = "Saved. Your license key was left out.";
            _main.Toast("Data exported.");
        }
        catch (Exception ex)
        {
            Log.Info($"data export failed: {ex.Message}");
            DataStatusText = "Could not save that file. Try another folder.";
        }
    }

    // ---- backups (overhaul item 4) ----

    /// <summary>One restorable copy, as a row under Settings → Your data.</summary>
    public sealed record BackupRow(string Label, SettingsBackup Backup)
    {
        public string AutomationId => "RestoreBackup_" + System.IO.Path.GetFileNameWithoutExtension(Backup.Path);
    }

    private IReadOnlyList<BackupRow> _backups = Array.Empty<BackupRow>();
    public IReadOnlyList<BackupRow> Backups
    {
        get => _backups;
        private set
        {
            _backups = value;
            Raise();
            Raise(nameof(HasBackups));
            Raise(nameof(NoBackups));
        }
    }

    public bool HasBackups => _backups.Count > 0;
    public bool NoBackups => _backups.Count == 0;

    private bool _backupsOpen;
    /// <summary>Open state of the "Restore a backup" disclosure; the list is read from disk when it opens.</summary>
    public bool BackupsOpen
    {
        get => _backupsOpen;
        set
        {
            if (!Set(ref _backupsOpen, value)) return;
            if (value) RefreshBackups();
        }
    }

    public RelayCommand RestoreBackupCommand { get; private set; } = null!;

    private void RefreshBackups()
    {
        var now = DateTime.Now;
        Backups = _main.SettingsService.ListBackups()
            .Select(b => new BackupRow(SettingsRecoveryCopy.BackupLabel(b, now), b))
            .ToList();
    }

    private void RestoreBackup(object? parameter)
    {
        if (parameter is not BackupRow row) return;

        // Same rule as Delete everything and RestartForUpdate: a restart would
        // drop a shield the customer raised, a Sealed one included.
        if (_main.IsSprintRunning)
        {
            DataStatusText = "Finish your sprint first. Restoring a backup restarts Basalt, which would end it.";
            return;
        }

        var question = SettingsRecoveryCopy.RestoreQuestion(row.Backup, DateTime.Now);
        if (!Views.ConfirmDeleteDialog.Ask(question, "Restore this copy")) return;

        // What is in memory goes to disk first, so the file the restore
        // replaces (kept as the save before the latest) is truly current and
        // the restore can be undone.
        _main.SaveSettings();

        if (!_main.SettingsService.TryRestore(row.Backup.Path, out var error))
        {
            Log.Warn($"restore refused: {error}");
            DataStatusText = "That copy could not be read, so nothing was changed.";
            RefreshBackups();
            return;
        }

        JumpListService.Clear();
        _main.RestartAfterRestore();
    }

    private async Task DeleteEverythingAsync()
    {
        // The command's CanExecute already covers this; refused again here so
        // a covered or otherwise-invoked control can't relaunch the app out
        // from under a running (possibly Sealed) sprint. Same rule as
        // RestartForUpdate above.
        if (_main.IsSprintRunning)
        {
            DataStatusText = "Finish your sprint first — deleting everything restarts the app, which would end it.";
            _main.Toast("Delete everything once your sprint has ended.");
            return;
        }

        var licensed = _main.Settings.IsPro || !string.IsNullOrWhiteSpace(_main.Settings.LicenseKey);
        if (!Views.ConfirmDeleteDialog.AskDeleteEverything(licensed)) return;

        IsBusy = true;
        DataStatusText = "Deleting…";
        DeactivateResult? seat = null;
        try
        {
            await DataPrivacyService.DeleteEverythingAsync(_license, _main.SettingsService, _main.Settings,
                result => seat = result);
        }
        catch (Exception ex)
        {
            Log.Error("delete everything failed", ex);
            DataStatusText = "Couldn't delete everything — see the log.";
            IsBusy = false;
            return;
        }

        // #311: the taskbar Jump List names the templates in a file Windows
        // keeps outside settings.json, so it is emptied here, in the process
        // that deleted them: after the file is gone, before the relaunch, on
        // the UI thread WPF's JumpList needs. Here rather than in
        // DataPrivacyService, which stays free of WPF. A relaunch that fails
        // leaves it empty; one that works builds it from a fresh install.
        JumpListService.Clear();

        // The seat is freed only when the server answered. Say which happened
        // before the restart takes this page away (item 21).
        if (seat is not null) Views.ConfirmDeleteDialog.Tell(ShellCopy.SeatAfterDelete(seat.SeatReleased));

        // No IsBusy = false here: the app is restarting, so there is no more
        // UI left to unblock.
        _main.RestartToFirstRun();
    }
}
