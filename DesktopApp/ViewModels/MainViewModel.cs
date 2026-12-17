using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using FlowShield.Infrastructure;
using FlowShield.Models;
using FlowShield.Services;

namespace FlowShield.ViewModels;

/// <summary>
/// The pages, in the sidebar's order (#433): Plans replaced Blocked Apps and
/// Schedule, so Ctrl+1..4 follow Today, Plans, History and Settings.
/// </summary>
public enum AppPage { Today, Plans, History, Settings }

/// <summary>The three sections of Plans, which a link can open the page at.</summary>
public enum PlansSection { Blocklists, Schedules, Templates }

public class MainViewModel : ViewModelBase
{
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _accessTimer;
    private bool _lastHasAccess;

    public MainViewModel(SettingsService settingsService, LicenseService licenseService)
    {
        SettingsService = settingsService;
        Settings = settingsService.Load();
        // A file that could not be read is said out loud (Today's notice),
        // not papered over with defaults.
        if (settingsService.LastLoad.NeedsNotice) Settings.RecoveryNotice = settingsService.LastLoad;
        // Background save failures stay in the coordinator's log, with no toast.
        UpdateCoordinator = new UpdateCoordinator(Settings, Updates, () => SettingsService.Save(Settings),
            () => UpdateActivity,
            message => Notify(NotificationKind.UpdateReady, "Basalt", message), DateTime.UtcNow);

        // The trial clock starts on the first launch of a build that has one.
        // App.OnStartup saves right after construction, so this persists. The
        // registry copy outlives Delete everything, so wiping settings doesn't
        // restart the trial; whichever copy is missing is written back.
        var recordedTrialStart = TrialRecord.Read();
        if (Settings.EnsureTrialStarted(recordedTrialStart))
            Log.Info($"free trial started; ends {Settings.TrialEndsUtc:u}");
        if (Settings.TrialStartedUtc is { } trialStart && recordedTrialStart != trialStart)
            TrialRecord.Write(trialStart);
        _lastHasAccess = HasAccess;

        // F9: a settings file written before profiles existed has one blocklist;
        // it becomes the Default profile here, before anything reads it.
        if (Settings.EnsureProfiles())
            Log.Info($"blocklist profiles ready: {Settings.Profiles.Count}, active \"{Settings.ActiveProfile.Name}\"");

        // F14: milestones reached before this launch are listed without a card.
        // Done here, not at the first sprint end, so a sprint that is the first
        // of its kind still gets its card.
        Milestones.Seed(Settings, DateTime.UtcNow);

        // F6: the three built-in templates arrive once, and a schedule whose
        // template is gone is dropped before anything reads it.
        if (Settings.EnsureTemplates())
            Log.Info($"study templates ready: {Settings.Templates.Count}, schedules {Settings.Schedules.Count}");

        Blocker = new AppBlockerService(settingsService, Settings);
        Blocker.Blocked += OnBlocked;
        Blocker.SoftForeground += OnSoftForeground;

        Today = new TodayViewModel(this);
        History = new HistoryViewModel(this);
        BlockedApps = new BlockedAppsViewModel(this);
        SleepBlocking = new SleepBlockingViewModel(this);
        Schedule = new ScheduleViewModel(this);
        SettingsPage = new SettingsViewModel(this, licenseService);
        FirstRun = new FirstRunViewModel(this);
        ShowFirstRunCommand = new RelayCommand(() => FirstRun.Show());

        NavigateCommand = new RelayCommand(p =>
        {
            if (p is AppPage page) CurrentPage = page;
            else if (p is PlansSection section) OpenPlans(section);
            // The pages Plans replaced (#433) still answer to their old names,
            // so a link or a script that asks for them lands in the right section.
            else if (p is "BlockedApps") OpenPlans(PlansSection.Blocklists);
            else if (p is "SleepBlocking" or "Schedule") OpenPlans(PlansSection.Schedules);
            else if (p is string s && Enum.TryParse<AppPage>(s, out var parsed)) CurrentPage = parsed;
        });

        GetProCommand = new RelayCommand(OpenUpgradePage);

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _toastTimer.Tick += (_, _) => { _toastTimer.Stop(); ToastVisible = false; };

        // The trial can run out while the app is open (it usually lives in the
        // tray), so re-check periodically rather than only at launch.
        _accessTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _accessTimer.Tick += (_, _) => RefreshAccess();
        _accessTimer.Start();

        Today.SelectedMinutes = Settings.DefaultSprintMinutes;
        Today.SelectedShield = Settings.DefaultShield;
        Today.UpdateIdleDisplay();

        // Last, so a resumed sprint's length and shield aren't overwritten by
        // the defaults above.
        Today.ResumeInterruptedSprint();

        // F6: the schedules run from here, after the sprint that may be
        // resuming, so nothing is decided about one before that is settled.
        Scheduler = new ScheduleService(Settings);
        Scheduler.Action += (_, action) => OnScheduleAction(action);
        Scheduler.Ticked += (_, now) => Today.DropStaleHeadsUp(now);
        Scheduler.Ticked += (_, now) => Today.RefreshStatsOnNewDay(now);
        Scheduler.Ticked += (_, now) => Today.RefreshNow(now);
        Scheduler.Ticked += (_, now) => OfferDeferredStart(now);
        Scheduler.Start();
        Schedule.TemplatesChanged += (_, _) => Today.RefreshTemplates();
        Schedule.TemplatesChanged += (_, _) => RebuildJumpList();
    }

    public SettingsService SettingsService { get; }
    public AppSettings Settings { get; }
    public AppBlockerService Blocker { get; }
    public UpdateService Updates { get; } = new();
    public UpdateCoordinator UpdateCoordinator { get; }

    public UpdateActivity UpdateActivity => new(
        SprintRunning: Today.IsRunning,
        OnBreak: Today.IsOnBreak,
        InStudyCycle: Today.IsInStudyCycle,
        SleepEnforcing: AppBlockerService.IsWithinSleepWindow(Settings),
        ScheduledEnforcing: Blocker.IsEnforcing,
        Sealed: BlockedApps.IsSealed || Settings.ActiveSprint?.Shield == ShieldLevel.Sealed);

    public bool CanApplyUpdate => UpdatePolicy.CanApply(UpdateActivity);

    public TodayViewModel Today { get; }
    public HistoryViewModel History { get; }
    public BlockedAppsViewModel BlockedApps { get; }
    public SleepBlockingViewModel SleepBlocking { get; }

    /// <summary>Plans' schedules and templates (F6, #433), with the sleep window's row.</summary>
    public ScheduleViewModel Schedule { get; }

    /// <summary>Runs the schedules (F6); what it raises arrives in <see cref="OnScheduleAction"/>.</summary>
    public ScheduleService Scheduler { get; }

    public SettingsViewModel SettingsPage { get; }
    public FirstRunViewModel FirstRun { get; }

    /// <summary>Settings → Show the welcome again.</summary>
    public RelayCommand ShowFirstRunCommand { get; }

    public RelayCommand NavigateCommand { get; }
    public RelayCommand GetProCommand { get; }

    /// <summary>Basalt has been bought and activated on this machine.</summary>
    public bool IsPro => Settings.IsPro;
    public bool IsNotPro => !Settings.IsPro;

    /// <summary>
    /// The rail's Buy button: not bought, and no sprint running (#431). A
    /// sprint's screen is the time left and the shield (Part A, "One thing
    /// matters at a time"), so Buy steps out of the way until it ends.
    /// It also steps aside where the page has its own Buy (#434): Settings'
    /// license card and the lock screen. The round-one audit found two Buy
    /// buttons on one screen; each screen now has one.
    /// </summary>
    public bool BuyVisible => IsNotPro && !Today.IsRunning && !PageHasItsOwnBuy;

    /// <summary>Settings' license card or the lock screen is showing, each with its own Buy (#434).</summary>
    private bool PageHasItsOwnBuy => IsSettingsPage || ShowLockScreen;

    /// <summary>Every feature is usable: bought, or inside the free trial.</summary>
    public bool HasAccess => Settings.HasAccessAt(DateTime.UtcNow);

    /// <summary>The trial has ended without a purchase; the lock screen is up.</summary>
    public bool IsLocked => !HasAccess;

    /// <summary>
    /// The lock overlay is drawn. <see cref="IsLocked"/> stays true whenever
    /// the trial has ended, so every refusal still holds, but the cover itself
    /// waits for a sprint or break in progress and for its summary prompt (F20).
    /// Without this a sprint saved before the trial ended and resumed after it
    /// was covered at once, while the blocker kept enforcing underneath (#284).
    /// </summary>
    public bool ShowLockScreen => IsLocked && !IsFocusInProgress && !Today.JournalPromptVisible;

    /// <summary>Re-evaluates the lock overlay when focus or its summary prompt starts or ends.</summary>
    public void RefreshLockScreen()
    {
        Raise(nameof(ShowLockScreen));
        Raise(nameof(BuyVisible));
    }

    public bool IsTrial => !IsPro && HasAccess;

    public int TrialDaysLeft => Settings.TrialDaysLeftAt(DateTime.UtcNow);

    public bool IsSprintRunning => Today.IsRunning;

    /// <summary>
    /// A sprint or the break that follows it is under way (F5).
    ///
    /// The break counts: the shield is down, but the person is mid-routine, and
    /// interrupting them to sell something — or locking the app under them —
    /// three minutes before the next sprint would break F20's promise just as
    /// surely as doing it mid-sprint.
    /// </summary>
    public bool IsFocusInProgress => Today.IsRunning || Today.IsOnBreak;

    // ------------------------------------------------------ terms gate (legal 2.3)

    private bool _termsGateVisible;
    /// <summary>Covers everything until the terms on screen have been accepted.</summary>
    public bool TermsGateVisible { get => _termsGateVisible; private set => Set(ref _termsGateVisible, value); }

    public string TermsVersionText => $"Version {LegalTerms.Version}";
    public string TermsDataLossWarning => LegalTerms.DataLossWarning;
    public string TermsAgreementLine => LegalTerms.AgreementLine;

    /// <summary>"Terms 1.0 accepted 9/17/2026" on the Settings page, the date as the PC writes it, or empty.</summary>
    public string TermsAcceptedText => Settings.TermsAcceptedUtc is { } when
        ? $"Terms {Settings.TermsAcceptedVersion} accepted {TimeText.Date(when.ToLocalTime())}"
        : "";

    public bool HasAcceptedTerms => TermsAcceptedText.Length > 0;

    private RelayCommand? _acceptTermsCommand;
    public RelayCommand AcceptTermsCommand => _acceptTermsCommand ??= new RelayCommand(AcceptTerms);

    private RelayCommand? _openTermsCommand;
    public RelayCommand OpenTermsCommand =>
        _openTermsCommand ??= new RelayCommand(() => OpenUrl(LegalTerms.TermsUrl(Settings)));

    private RelayCommand? _openPrivacyCommand;
    public RelayCommand OpenPrivacyCommand =>
        _openPrivacyCommand ??= new RelayCommand(() => OpenUrl(LegalTerms.PrivacyUrl(Settings)));

    /// <summary>Shows the gate unless this version has already been accepted.</summary>
    public bool ShowTermsGateIfNeeded()
    {
        if (LegalTerms.Accepted(Settings)) return false;
        TermsGateVisible = true;
        Log.Info($"terms gate shown for version {LegalTerms.Version}");
        return true;
    }

    private void AcceptTerms()
    {
        LegalTerms.Accept(Settings);
        SaveSettings();
        TermsGateVisible = false;
        Raise(nameof(TermsAcceptedText));
        Raise(nameof(HasAcceptedTerms));
        Log.Info($"terms {LegalTerms.Version} accepted");

        // The welcome waits behind the gate, so a new user sees one thing at a time.
        FirstRun.ShowIfNew();
    }

    // ------------------------------------------------- flowshield:// links (1.4)

    private string? _pendingActivationKey;
    /// <summary>A key from an activation link, waiting for the user to confirm it.</summary>
    public string? PendingActivationKey
    {
        get => _pendingActivationKey;
        private set
        {
            if (!Set(ref _pendingActivationKey, value)) return;
            Raise(nameof(ActivationPromptVisible));
        }
    }

    public bool ActivationPromptVisible => PendingActivationKey is not null;

    private RelayCommand? _confirmActivationCommand;
    public RelayCommand ConfirmActivationCommand => _confirmActivationCommand ??= new RelayCommand(ConfirmActivation);

    private RelayCommand? _dismissActivationCommand;
    public RelayCommand DismissActivationCommand => _dismissActivationCommand ??= new RelayCommand(() =>
    {
        PendingActivationKey = null;
        Log.Info("activation link dismissed");
    });

    /// <summary>
    /// Handles a flowshield:// link. It only ever fills in the key and asks;
    /// activating always takes the user's click on ConfirmActivationCommand.
    /// </summary>
    public void HandleLink(string? link)
    {
        if (link is null) return;
        var key = DeepLink.ParseActivationKey(link);
        if (key is null)
        {
            Log.Info("ignored a flowshield:// link that isn't a valid activation link");
            return;
        }

        CurrentPage = AppPage.Settings;
        SettingsPage.LicenseKeyInput = key;
        PendingActivationKey = key;
        Log.Info("activation link received; waiting for confirmation");
    }

    private void ConfirmActivation()
    {
        if (PendingActivationKey is not { } key) return;
        PendingActivationKey = null;
        SettingsPage.LicenseKeyInput = key;
        SettingsPage.ActivateCommand.Execute(null);
    }

    // --------------------------------------------- the taskbar Jump List (1.0.10)

    /// <summary>
    /// The Jump List's plain "Start sprint": the tray's quick start (#270),
    /// which MainWindow owns. Raised rather than copied, so the tray, Ctrl+Alt+F
    /// and the taskbar are one path through one set of gates.
    /// </summary>
    public event EventHandler? QuickStartRequested;

    /// <summary>
    /// A --start-sprint launch from the taskbar Jump List (spec 5): at startup,
    /// or handed over by a second launch. The same gates as the tray's start.
    /// </summary>
    public void HandleStartSprintArg(IEnumerable<string> args)
    {
        if (!StartSprintArg.TryFind(args, out var templateId)) return;
        if (templateId is null)
        {
            QuickStartRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        // StartTemplate fills in Today before Start's gates are asked, so under
        // the terms or the welcome it would change what they are setting up;
        // and nothing else, not even a toast for a stale entry, acts under
        // them. The tray's start is refused there too, inside StartSprint.
        if (TermsGateVisible || FirstRun.IsVisible)
        {
            Log.Info("jump list template start refused: the terms or the welcome are showing");
            return;
        }

        var template = Settings.FindTemplate(templateId);
        if (template is null)
        {
            // Gone since the list was built: the shell keeps the list while
            // Basalt is closed, and a settings file can be reset under it.
            CurrentPage = AppPage.Today;
            Toast("That template isn't here any more. Pick one on Today.");
            return;
        }

        // StartTemplate would refuse these quietly; a click deserves a word.
        if (IsSprintRunning)
        {
            Toast("A sprint is already running.");
            return;
        }
        if (Today.IsOnBreak)
        {
            CurrentPage = AppPage.Today;
            Toast("You're on a break. Start now from Today.");
            return;
        }

        // F7's question is already up for a Start pressed by hand: the person
        // is answering it, and a template would change what they asked for.
        // Refused as a schedule is (OnScheduleAction), never swapped in.
        if (Today.RunningAppsPanelVisible)
        {
            Log.Info($"jump list start of {template.Name} skipped: the open-apps question is up");
            return;
        }

        if (!Today.StartTemplate(template, skipOpenAppsPanel: false) && Today.RunningAppsPanelVisible)
        {
            // F7's question, brought forward as quick start brings it (#270).
            CurrentPage = AppPage.Today;
            OpenAppsQuestionRaised?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>The taskbar Jump List, built at startup and again whenever the templates change.</summary>
    public void RebuildJumpList()
    {
        // After Delete everything (#311) the list has been emptied, but
        // Settings still holds what was deleted until this process ends.
        // Nothing may put those names back; the relaunch builds a fresh list.
        if (SkipSaveOnExit) return;
        if (Environment.ProcessPath is { } exe) JumpListService.Rebuild(Settings.Templates, exe);
    }

    // ------------------------------------------------------------ navigation

    private AppPage _currentPage = AppPage.Today;
    public AppPage CurrentPage
    {
        get => _currentPage;
        set
        {
            if (!Set(ref _currentPage, value)) return;

            Raise(nameof(IsTodayPage));
            Raise(nameof(IsHistoryPage));
            Raise(nameof(IsPlansPage));
            Raise(nameof(IsSettingsPage));
            Raise(nameof(BuyVisible));
            Raise(nameof(CurrentPageTitle));
            Raise(nameof(CurrentPageSubtitle));
            Raise(nameof(CurrentPageSubtitleVisible));

            // The setup panel belongs to Today; leaving the page closes it.
            Today.CloseSprintOptions();

            // Refresh the page being entered so it never shows stale state.
            switch (value)
            {
                case AppPage.Today: Today.RefreshStats(); break;
                // Sprints happen on another page, so History would otherwise
                // show whatever was true when the app started (F16).
                case AppPage.History: History.Refresh(); break;
                case AppPage.Plans:
                    BlockedApps.RefreshStatus();
                    SleepBlocking.RefreshStatus();
                    Schedule.Refresh();
                    break;
                case AppPage.Settings:
                    SettingsPage.RefreshLicenseStatus();
                    // The export card counts the sprints in its date range, and
                    // sprints happen on another page — without this it shows
                    // whatever was true when Settings was last built.
                    SettingsPage.RefreshExportState();
                    break;
            }
        }
    }

    /// <summary>
    /// Raised when something asks for a section of Plans: Today's "Edit
    /// schedules", "Edit templates" and the setup panel's "Edit blocklists".
    /// PlansView scrolls that section into view.
    /// </summary>
    public event EventHandler<PlansSection>? PlansSectionRequested;

    /// <summary>Opens Plans at one of its sections.</summary>
    public void OpenPlans(PlansSection section)
    {
        CurrentPage = AppPage.Plans;
        PlansSectionRequested?.Invoke(this, section);
    }

    public bool IsTodayPage => CurrentPage == AppPage.Today;
    public bool IsHistoryPage => CurrentPage == AppPage.History;
    public bool IsPlansPage => CurrentPage == AppPage.Plans;
    public bool IsSettingsPage => CurrentPage == AppPage.Settings;

    public string CurrentPageTitle => CurrentPage switch
    {
        AppPage.Today => "Today",
        AppPage.History => "History",
        AppPage.Plans => "Plans",
        _ => "Settings",
    };

    public string CurrentPageSubtitle => CurrentPage switch
    {
        AppPage.Today => "",
        AppPage.History => "",
        AppPage.Plans => "",
        _ => "",
    };

    /// <summary>
    /// Today has no subtitle since #431, Plans none since #433, and History
    /// and Settings none since #434: each page's sections say what they are
    /// for in their own headers. Kept, empty, so a page can have one again.
    /// </summary>
    public bool CurrentPageSubtitleVisible => CurrentPageSubtitle.Length > 0;

    public string TierBadge =>
        IsPro ? "PURCHASED"
        : IsTrial ? $"{TrialDaysLeft} day{(TrialDaysLeft == 1 ? "" : "s")} left in trial"
        : "TRIAL ENDED";

    /// <summary>
    /// The tier badge's status dot (DESIGN_SYSTEM.md §7 "Tier badge"): primary
    /// while trialling, ok once bought, warn once the trial has ended with
    /// nothing bought. Looked up as a brush resource key by TierBadgeDotConverter.
    /// </summary>
    public string TierBadgeDotKey =>
        IsPro ? "Green" : IsTrial ? "Primary" : "Amber";

    /// <summary>
    /// The lock screen's paragraph (#434). The round-one audit found "Buy
    /// Basalt once for [the price] to keep using it" twice and "Already bought it?"
    /// twice on that screen, and nothing about records or the refund. Each is
    /// said once now: the price, that it is one purchase, and the 14-day
    /// refund here (legal.html, Refund Policy: "email us within 14 days of
    /// your purchase and we will refund it in full"); "Already bought it?"
    /// only as the key field's label; the headline says the trial ended.
    /// </summary>
    public string TrialEndedText =>
        $"Buy Basalt once for {Pricing.Price} to keep using it. It is a one-time purchase, not a "
        + "subscription, and if it isn't what you wanted you can ask for a full refund "
        + "within 14 days.";

    /// <summary>
    /// True because nothing is deleted when the trial ends: only Settings →
    /// Delete everything removes them (DataPrivacyService), and legal.html's
    /// "What stays on your computer" says they are stored locally.
    /// </summary>
    public string TrialEndedRecordsText =>
        "Nothing is deleted. Your sprints, journal and blocklists stay on this PC.";

    // ---------------------------------------------------------------- toast

    private string _toastText = "";
    public string ToastText { get => _toastText; private set => Set(ref _toastText, value); }

    private bool _toastVisible;
    public bool ToastVisible { get => _toastVisible; private set => Set(ref _toastVisible, value); }

    public void Toast(string message)
    {
        ToastText = message;
        ToastVisible = true;
        _toastTimer.Stop();
        _toastTimer.Start();
        Log.Info($"toast: {message}");
    }

    /// <summary>
    /// A yes/no question with a named destructive button, in the same dialog
    /// Delete everything uses. True only when that button was pressed.
    /// </summary>
    public bool Confirm(string question, string confirmLabel) =>
        Views.ConfirmDeleteDialog.Ask(question, confirmLabel);

    // -------------------------------------------------------------- plumbing

    public void SaveSettings()
    {
        try
        {
            Settings.DefaultSprintMinutes = Today.SelectedMinutes;
            Settings.DefaultShield = Today.SelectedShield;
            SettingsService.Save(Settings);
            Blocker.UpdateSettings(Settings);
        }
        catch (Exception ex)
        {
            Log.Error("saving settings failed", ex);
            Toast("Couldn't save settings — see the log in Settings.");
        }
    }

    /// <summary>
    /// Set once local data has been deleted (F23), so App.OnExit's normal
    /// save-on-shutdown does not write the in-memory settings straight back to
    /// disk and undo the delete. <see cref="RebuildJumpList"/> reads it too,
    /// so the emptied taskbar list stays empty (#311).
    /// </summary>
    public bool SkipSaveOnExit { get; private set; }

    /// <summary>
    /// Settings → Your data → Delete everything (F23), after the file and logs
    /// are already gone: relaunch into a clean install and end this process.
    ///
    /// A new process, not an in-place reset, because this process is still
    /// holding the very settings the customer just asked to delete — reusing
    /// it risks something re-persisting them before it exits. --reset is the
    /// same flag the automation suite uses for a deterministic clean install.
    /// </summary>
    /// <summary>
    /// Restarts after Settings restored a backup. The file on disk is the
    /// restored copy and the settings in memory are what it replaced, so
    /// nothing is saved on the way out.
    /// </summary>
    public void RestartAfterRestore()
    {
        SkipSaveOnExit = true;
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                Process.Start(new ProcessStartInfo(exe, Program.RestartedFlag) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("could not relaunch after restoring a backup", ex);
        }
        Application.Current.Shutdown();
    }

    public void RestartToFirstRun()
    {
        SkipSaveOnExit = true;
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                Process.Start(new ProcessStartInfo(exe, "--reset") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error("could not relaunch after deleting local data", ex);
        }
        Application.Current.Shutdown();
    }

    /// <summary>
    /// Picks up the trial running out (or a day ticking by) while the app is open.
    ///
    /// A sprint already under way is left to finish: locking mid-sprint would
    /// drop a shield the user deliberately raised, including a Sealed one. The
    /// sprint's summary card gets the same courtesy — the lock waits until it
    /// has been read and dismissed, so "trial ended" never interrupts "what
    /// moved?" (F20).
    /// </summary>
    public void RefreshAccess()
    {
        if (IsFocusInProgress || Today.JournalPromptVisible) return;

        var hasAccess = HasAccess;
        if (hasAccess != _lastHasAccess)
        {
            Log.Info(hasAccess ? "access granted" : "free trial ended; app locked");
            OnTierChanged();
        }
        else
        {
            Raise(nameof(TierBadge));   // the days-left count changes daily
            Raise(nameof(TierBadgeDotKey));
        }

        MaybeNotifyTrialEnding();
    }

    /// <summary>Re-evaluates every gated surface after activation, deactivation or the trial ending.</summary>
    public void OnTierChanged()
    {
        _lastHasAccess = HasAccess;

        Raise(nameof(IsPro));
        Raise(nameof(IsNotPro));
        Raise(nameof(BuyVisible));
        Raise(nameof(HasAccess));
        Raise(nameof(IsLocked));
        Raise(nameof(ShowLockScreen));
        Raise(nameof(IsTrial));
        Raise(nameof(TrialDaysLeft));
        Raise(nameof(TierBadge));
        Raise(nameof(TierBadgeDotKey));

        Today.OnTierChanged();
        BlockedApps.RefreshStatus();
        SleepBlocking.OnTierChanged();
        Schedule.Refresh();
        SettingsPage.RefreshLicenseStatus();
    }

    // ------------------------------------------------------ notifications (F19)

    /// <summary>Raised when a notification should appear; MainWindow shows it from the tray.</summary>
    public event EventHandler<Notification>? NotificationRequested;

    /// <summary>Shows a notification if the user still wants that kind. Returns true if it was shown.</summary>
    public bool Notify(NotificationKind kind, string title, string message,
                       NotificationAction action = NotificationAction.OpenApp)
    {
        RequestNoticeBand(kind, title);
        if (!NotificationPolicy.ShouldShow(kind, Settings, IsFocusInProgress)) return false;
        NotificationRequested?.Invoke(this, new Notification(kind, title, message, action));
        Log.Info($"notification: {kind}");
        return true;
    }

    // ------------------------------------------ the on-screen band (item 24)

    /// <summary>
    /// Raised when the small on-screen band should say something. MainWindow
    /// shows it, unless its switch is off or the Soft notice is up.
    /// </summary>
    public event EventHandler<NoticeBandRequest>? NoticeBandRequested;

    /// <summary>
    /// The band for a notification, asked before the notification's own
    /// switch: the band has one switch of its own, and exists for the times a
    /// Windows notification is not seen.
    /// </summary>
    private void RequestNoticeBand(NotificationKind kind, string title)
    {
        if (Today is null) return;
        var request = NoticeBandPolicy.ForNotification(kind, title, Today.JournalPromptVisible,
            Today.SummaryMinutesText, Today.CycleProgressText);
        if (request is not null) NoticeBandRequested?.Invoke(this, request);
    }

    /// <summary>The band for what the shield just did to a blocked app. Soft's "noted" has none.</summary>
    private void RequestNoticeBand(BlockEvent e)
    {
        var name = string.IsNullOrWhiteSpace(e.DisplayName) ? e.ProcessName : e.DisplayName;
        var request = e.Outcome switch
        {
            BlockOutcome.Closing => NoticeBandPolicy.Closing(name, e.ProcessName, GracefulClose.Grace),
            BlockOutcome.Closed => NoticeBandPolicy.Closed(name, e.ProcessName),
            BlockOutcome.CouldNotClose => NoticeBandPolicy.CouldNotClose(name, e.ProcessName),
            _ => null,
        };
        if (request is not null) NoticeBandRequested?.Invoke(this, request);
    }

    /// <summary>
    /// One notice on the last day of the trial, never during a sprint — it waits
    /// for the next check instead, which is F20's promise as well.
    /// </summary>
    public void MaybeNotifyTrialEnding()
    {
        if (!IsTrial || TrialDaysLeft > 1) return;
        var today = DateTime.Now.Date;
        if (Settings.TrialEndingNotifiedLocal?.Date == today) return;
        // "today at 6:05 PM" or "tomorrow at 9:10 AM": it said "tomorrow" in the final hours too.
        var title = Settings.TrialEndsUtc is { } ends
            ? ShellCopy.TrialEndingTitle(ends.ToLocalTime(), DateTime.Now)
            : "Your free trial is about to end";
        if (!Notify(NotificationKind.TrialEnding, title,
                    $"Buy Basalt once for {Pricing.Price} to keep it — no subscription.",
                    NotificationAction.OpenSettingsLicense)) return;

        Settings.TrialEndingNotifiedLocal = today;
        SaveSettings();
    }

    // ------------------------------------------------------------ schedules (F6)

    /// <summary>
    /// A scheduled start is waiting on F7's open-apps question. MainWindow
    /// brings itself forward, as quick start does (#270), so the question is
    /// seen rather than left behind whatever the user is doing.
    /// </summary>
    public event EventHandler? OpenAppsQuestionRaised;

    /// <summary>
    /// Whether the window is up right now (not hidden in the tray, not
    /// minimised), answered by MainWindow. A card shown on Today counts as
    /// seen only when it was (see <see cref="TodayViewModel.HeadsUpNamedWhatWillClose"/>).
    /// </summary>
    public Func<bool>? WindowVisibility { get; set; }

    public bool IsWindowVisible => WindowVisibility?.Invoke() ?? false;

    /// <summary>
    /// A schedule's moment (F6). Refused, quietly and with a log line, when a
    /// sprint or break is running, the trial has ended, or a gate is up. A
    /// missed start is only ever offered.
    /// </summary>
    private void OnScheduleAction(ScheduleAction action)
    {
        var template = Settings.FindTemplate(action.Schedule.TemplateId);
        if (template is null) return;

        // Also while F7's question is up for a Start pressed by hand: the
        // person is answering it, and a template would change what they asked for.
        if (IsSprintRunning || Today.IsOnBreak || IsLocked || TermsGateVisible || FirstRun.IsVisible
            || Today.RunningAppsPanelVisible)
        {
            // A card for this start has nothing left to offer once its start is refused.
            if (action.Kind == ScheduleActionKind.Start && Today.HeadsUpIsFor(action)) Today.HideHeadsUp();
            Log.Info($"schedule {action.Kind} for {template.Name} skipped: busy or gated");
            ReportRefusedStart(action, template);
            return;
        }

        switch (action.Kind)
        {
            case ScheduleActionKind.HeadsUp:
                // Remembered, so a start refused after this card was answered stays quiet.
                _cardShownFor = SchedulePlanner.HeadsUpKey(action.Schedule, action.StartUtc);
                Today.ShowHeadsUp(action, template);
                NotifyHeadsUp($"{template.Name} starts at {Today.HeadsUpTimeText}", "Start now or skip it on Today.");
                break;

            case ScheduleActionKind.OfferMissed:
                // Nobody was here when it was due, so it is asked, never started.
                Today.ShowHeadsUp(action, template);
                NotifyHeadsUp($"You missed {template.Name}",
                    $"It was due at {Today.HeadsUpTimeText}. Start it now or skip it on Today.");
                break;

            case ScheduleActionKind.Start:
                // Ask first promises a question before the start. With no card
                // up for this start, nobody was asked: the heads-up tick
                // landed while a sprint or break was running (refused, and
                // remembered as shown), a hand sprint since hid the card, or
                // the clock was moved past the heads-up. The start is then
                // offered, never taken.
                if (action.Schedule.AskFirst && !Today.HeadsUpIsFor(action))
                {
                    Today.ShowHeadsUp(action, template);
                    NotifyHeadsUp($"{template.Name} is due now", "Start it now or skip it on Today.");
                    Log.Info($"schedule start for {template.Name} offered, not started: nothing asked first");
                    return;
                }

                // F7's question is skipped only when the heads-up for this start
                // named every open app the sprint will close, where the person
                // could see it. Otherwise (Ask first off, an app opened since,
                // or a card nobody saw) it is asked as quick start asks it, and
                // nothing starts or closes until it is answered. With Ask first
                // off, the start's one notification names the template; Today
                // sends it when the sprint starts, in place of "Sprint
                // started", so an answered question gets it too.
                var named = Today.HeadsUpNamedWhatWillClose(action, template);
                Today.HideHeadsUp();
                if (!Today.StartTemplate(template, skipOpenAppsPanel: named,
                                         announceByName: !action.Schedule.AskFirst)
                    && Today.RunningAppsPanelVisible)
                {
                    CurrentPage = AppPage.Today;
                    OpenAppsQuestionRaised?.Invoke(this, EventArgs.Empty);
                    Log.Info($"schedule start for {template.Name} waits on the open-apps question");
                }
                break;
        }
    }

    /// <summary>The start whose heads-up card was last put on Today, as <see cref="SchedulePlanner.HeadsUpKey"/>.</summary>
    private string? _cardShownFor;

    /// <summary>A start refused because something was running, kept to offer when the way is clear.</summary>
    private ScheduleAction? _deferredStart;

    /// <summary>
    /// A start that met a running sprint, a break or the open-apps question
    /// used to leave a log line and nothing else (overhaul item 13b). The
    /// customer is told in one sentence, through the scheduled-sprint
    /// notification and its switch, and the start is kept to be offered.
    /// The rules are <see cref="ScheduleRefusal"/>'s.
    /// </summary>
    private void ReportRefusedStart(ScheduleAction action, StudyTemplate template)
    {
        var reason = ScheduleRefusal.Why(
            gated: IsLocked || TermsGateVisible || FirstRun.IsVisible,
            sprintRunning: IsSprintRunning,
            onBreak: Today.IsOnBreak,
            openAppsQuestion: Today.RunningAppsPanelVisible);
        var cardWasShown = _cardShownFor == SchedulePlanner.HeadsUpKey(action.Schedule, action.StartUtc);
        if (!ScheduleRefusal.IsReported(action.Kind, reason, cardWasShown)) return;

        var startLocal = TimeZoneInfo.ConvertTimeFromUtc(action.StartUtc, TimeZoneInfo.Local);
        var sentence = ScheduleRefusal.Sentence(template.Name, startLocal, reason);
        Notify(NotificationKind.ScheduledSprint, ScheduleRefusal.Title, sentence, NotificationAction.OpenToday);
        _deferredStart = action;
        Log.Info($"schedule start for {template.Name} refused ({reason}); kept to offer when free");
    }

    /// <summary>
    /// On every scheduler tick: offers the refused start, as a missed start is
    /// offered and never started, once no sprint, break or panel is in the
    /// way and no other card is up. Dropped when its schedule is gone, off or
    /// skipped for that day, or the late window has passed.
    /// </summary>
    private void OfferDeferredStart(DateTime nowUtc)
    {
        if (_deferredStart is not { } deferred) return;

        var schedule = deferred.Schedule;
        var startLocal = TimeZoneInfo.ConvertTimeFromUtc(deferred.StartUtc, TimeZoneInfo.Local);
        var stillWanted = Settings.Schedules.Contains(schedule) && schedule.Enabled
                          && !schedule.IsSkipped(startLocal.Date)
                          && Settings.FindTemplate(schedule.TemplateId) is not null;
        var busy = IsFocusInProgress || ModalPanelVisible || Today.HeadsUpVisible;

        switch (ScheduleRefusal.Next(stillWanted, busy, deferred.StartUtc, nowUtc))
        {
            case DeferredStartStep.Wait:
                return;
            case DeferredStartStep.Drop:
                _deferredStart = null;
                Log.Info($"refused schedule start {schedule.Id} dropped: no longer wanted, or past the late window");
                return;
            default:
                _deferredStart = null;
                OnScheduleAction(new ScheduleAction(ScheduleActionKind.OfferMissed, schedule, deferred.StartUtc));
                return;
        }
    }

    /// <summary>
    /// The notification that goes with a card on Today. Its body carries the
    /// card's "Discord, Steam will be closed." whenever there is one, so a
    /// window in the tray is not the only place the apps were named; when
    /// that notice was actually sent, the card counts as having named them.
    /// Clicking it opens Today, where the card is.
    /// </summary>
    private void NotifyHeadsUp(string title, string ask)
    {
        var closing = Today.HeadsUpClosingText;
        var body = closing.Length > 0 ? $"{closing} {ask}" : ask;
        if (Notify(NotificationKind.ScheduledSprint, title, body, NotificationAction.OpenToday) && closing.Length > 0)
            Today.HeadsUpNamesWereNotified();
    }

    public void OnSprintStateChanged()
    {
        SettingsPage?.RefreshUpdateState();
        Raise(nameof(IsSprintRunning));
        Raise(nameof(IsFocusInProgress));
        Raise(nameof(BuyVisible));
        Raise(nameof(ShowLockScreen));
        BlockedApps.RefreshStatus();

        // So the page's Sealed lock follows the sprint. Null-safe: this can run
        // while the constructor is still building the page view models.
        Schedule?.Refresh();

        // An allowance belongs to the sprint it was granted in, and a notice
        // must never outlive the shield that raised it.
        _softOverlay.Reset();
        SoftOverlayDismissRequested?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------- the Soft notice (F7, 1.7)

    private readonly SoftOverlayPolicy _softOverlay = new();

    /// <summary>What MainWindow needs to put the Soft notice on screen.</summary>
    /// <remarks>
    /// <c>IsWebsite</c> (F10 interim): the name is a site seen in a browser's
    /// title, so the notice offers no Close: closing the browser would close
    /// every tab. <c>Remaining</c> and <c>RingRemaining</c> are read again
    /// every second while the notice is up, so its ring counts down (#347).
    /// <c>Plan</c> is the headline (#432), empty when none was typed, and
    /// <c>TryNumber</c> decides whether the try count shows.
    /// </remarks>
    public sealed record SoftOverlayRequest(
        string DisplayName, string Sentence, Func<TimeSpan> Remaining, Func<double> RingRemaining,
        IntPtr Window, string Plan, int TryNumber, TimeSpan AllowWait, bool IsWebsite = false);

    /// <summary>Show the Soft notice for a blocked app that has just come to the front.</summary>
    public event EventHandler<SoftOverlayRequest>? SoftOverlayRequested;

    /// <summary>Take the Soft notice down, if one is up.</summary>
    public event EventHandler? SoftOverlayDismissRequested;

    /// <summary>
    /// True while any Basalt panel is up: the terms gate, the lock screen,
    /// the welcome, an activation prompt, the end-sprint flow, the "what moved?"
    /// prompt or the pre-sprint question.
    ///
    /// The Soft notice never opens over one of these. They are all things the
    /// user is in the middle of answering, and a full-screen panel from another
    /// window would take the keyboard away mid-sentence.
    /// </summary>
    public bool ModalPanelVisible =>
        TermsGateVisible || IsLocked || FirstRun.IsVisible || ActivationPromptVisible
        || Today.EndPanelVisible || Today.JournalPromptVisible || Today.RunningAppsPanelVisible;

    private void OnSoftForeground(object? sender, ForegroundSighting e)
    {
        var dispatcher = App.Current?.Dispatcher;
        if (dispatcher is null) return;

        dispatcher.Invoke(() =>
        {
            // The sighting was taken on the blocker's own thread; this runs on
            // the dispatcher afterwards, so the sprint can have been cancelled
            // or finished in between. A notice for a sprint that no longer
            // exists would stay up forever: enforcement has stopped, so no
            // later sighting would ever arrive to take it down.
            if (!IsSprintRunning || !Blocker.IsEnforcing)
            {
                if (_softOverlay.LeftTheForeground())
                    SoftOverlayDismissRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (e.DisplayName is null)
            {
                // Something that is not a blocked app is in front, so the notice
                // has done its job. Basalt's own windows are never reported
                // here, so this is not the notice seeing itself.
                if (_softOverlay.LeftTheForeground())
                    SoftOverlayDismissRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            if (!Settings.ShowSoftOverlayEnabled) return;
            if (ModalPanelVisible) return;
            if (!_softOverlay.ShouldShow(e.DisplayName, DateTime.UtcNow)) return;

            Log.Info(e.IsWebsite
                ? $"website notice shown for {e.DisplayName}"
                : $"soft notice shown for {e.DisplayName}");

            // A blocked app is counted by the blocker's own one-per-app rule
            // (#140). A website has no process to count, so its notice is the
            // sighting: counted here, once per notice, as a nudge. That keeps
            // "It still counted as a distraction" true after Allow.
            if (e.IsWebsite)
            {
                Settings.RecordBlock();
                Today.RecordBlock(terminated: false, e.DisplayName);
                Today.RefreshStats();
                SaveSettings();
            }

            // ShouldShow has just counted this notice, so Tries is its own try number.
            SoftOverlayRequested?.Invoke(this, new SoftOverlayRequest(
                e.DisplayName,
                SoftOverlayCopy.Sentence(e.DisplayName, Today.EndsAtUtc.ToLocalTime()),
                () => Today.Remaining,
                () => 1 - Today.Progress,
                e.Window,
                SoftOverlayCopy.Plan(Today.IntentionDisplayText),
                _softOverlay.Tries,
                SoftOverlayPolicy.AllowWait(_softOverlay.Tries),
                e.IsWebsite));
        });
    }

    /// <summary>Turned back this sprint (Close or Back to work). Read when the sprint is recorded.</summary>
    public int SoftTurnedBackThisSprint => _softOverlay.TurnedBack;

    /// <summary>
    /// "Back to work" on the Soft notice. The blocked app is left running — Soft
    /// never closes anything on its own, and that promise is the whole shield.
    /// </summary>
    public void SoftOverlayBackToWork(string displayName)
    {
        _softOverlay.BackToWork(displayName, DateTime.UtcNow);
        Log.Info($"soft notice dismissed: back to work from {displayName}");
    }

    /// <summary>
    /// "Close Discord" on the Soft notice (1.0.10). The user chose it: the blocker
    /// asks the app to close and never kills it, so its own save prompt appears.
    /// </summary>
    public void SoftOverlayCloseIt(string displayName)
    {
        _softOverlay.CloseIt(displayName, DateTime.UtcNow);
        var asked = Blocker.AskToClose(displayName, Settings);
        // 0 is not a failure: the app is hidden in the tray, sits behind its own
        // prompt, has already gone, or left the blocklist since the notice.
        Log.Info(asked == 0
            ? $"soft notice: close {displayName} chosen; nothing to ask (not running, or no main window to close)"
            : $"soft notice: close {displayName} chosen; asked {asked} process(es)");
    }

    /// <summary>
    /// "Allow 5 minutes". The sighting was already counted as a distraction when
    /// it happened, once, so this changes nothing about the count.
    /// </summary>
    public void SoftOverlayAllowFiveMinutes(string displayName)
    {
        _softOverlay.AllowFiveMinutes(displayName, DateTime.UtcNow);
        Toast(SoftOverlayCopy.Allowed(displayName));
        Log.Info($"soft notice: {displayName} allowed for "
                 + $"{SoftOverlayPolicy.AllowWindow.TotalMinutes:0} minutes");
    }

    private void OnBlocked(object? sender, BlockEvent e)
    {
        // Marshalled to the dispatcher so the bound counters are mutated on the
        // UI thread — the blocker deliberately leaves them alone.
        var dispatcher = App.Current?.Dispatcher;
        if (dispatcher is null) return;

        dispatcher.Invoke(() =>
        {
            // The follow-up kill after a grace period is the same distraction
            // as the warning that preceded it, so only one of the two counts.
            if (e.CountsAsDistraction)
            {
                e.App.BlockCount++;
                Settings.RecordBlock();
                Today.RecordBlock(e.Terminated,
                    string.IsNullOrWhiteSpace(e.DisplayName) ? e.ProcessName : e.DisplayName);
                Today.RefreshStats();
                SaveSettings();
            }

            // Still running after the close (overhaul item 5): the summary must not call it closed.
            if (e.Outcome == BlockOutcome.CouldNotClose)
                Today.RecordCouldNotClose(string.IsNullOrWhiteSpace(e.DisplayName) ? e.ProcessName : e.DisplayName);

            Toast(e.Outcome switch
            {
                BlockOutcome.Closing => GracefulClose.Warning(e.DisplayName),
                BlockOutcome.Closed => GracefulClose.Closed(e.DisplayName),
                BlockOutcome.CouldNotClose => CloseAttempt.Message(e.DisplayName),
                _ => GracefulClose.Noted(e.DisplayName),
            });

            // A toast only exists inside Basalt's own window, which during a
            // sprint is usually not the window you are looking at — so the one
            // warning that is worth interrupting for also goes to Windows.
            if (e.Outcome == BlockOutcome.Closing)
                Notify(NotificationKind.AppClosing, $"{e.DisplayName} is closing",
                       GracefulClose.Warning(e.DisplayName), NotificationAction.OpenApp);

            // Do Not Disturb hides that notification, so the same warning is
            // also shown in a small window of Basalt's own (item 24).
            RequestNoticeBand(e);
        });
    }

    public void OpenUpgradePage()
    {
        var url = Settings.WebsiteUrl.TrimEnd('/') + "/index.html#pricing";
        Log.Info($"opening upgrade page {url}");
        OpenUrl(url);
        Toast("Opened the Basalt store page in your browser.");
    }

    public void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Error($"could not open {url}", ex);
            Toast($"Couldn't open {url}");
        }
    }
}
