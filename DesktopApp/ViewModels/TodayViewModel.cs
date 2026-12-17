using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using FlowShield.Infrastructure;
using FlowShield.Models;
using FlowShield.Services;

namespace FlowShield.ViewModels;

public class TodayViewModel : ViewModelBase
{
    private readonly MainViewModel _main;
    private readonly DispatcherTimer _tick;

    private FocusSession? _current;

    /// <summary>The running sprint's end on its own timeline (see <see cref="SprintNow"/>).</summary>
    private DateTime _endsAtUtc;

    /// <summary>
    /// The running sprint's time, on a count the PC's clock cannot move
    /// (overhaul item 8). Null when no sprint is running.
    /// </summary>
    private SprintClock? _clock;

    /// <summary>
    /// The monotonic count the sprint is timed on. Environment.TickCount64
    /// rather than Stopwatch: on Windows it keeps counting while the PC is
    /// asleep or hibernating, and a sprint's time has to run out with the lid
    /// shut. The reasoning is in <see cref="SprintClock"/>.
    /// </summary>
    private static long MonotonicMs => Environment.TickCount64;

    /// <summary>
    /// "Now" for every rule about the running sprint: its start plus the time
    /// that has really passed. The same as the PC's clock until someone
    /// changes that clock, and then still right.
    /// </summary>
    private DateTime SprintNow => _clock?.Now(MonotonicMs) ?? DateTime.UtcNow;

    /// <summary>
    /// Blocks enforced during the sprint currently running.
    ///
    /// Not the blocker's EnforcementCount, which counts everything since the
    /// process started — attributing that to one sprint inflated every session
    /// after the first.
    /// </summary>
    private int _blocksThisSprint;
    private int _closedThisSprint;
    private int _nudgesThisSprint;
    private readonly StoppedApps _stoppedThisSprint = new();

    public TodayViewModel(MainViewModel main)
    {
        _main = main;
        _whatsNew = new WhatsNewAnnouncement(S, main.Updates.CurrentVersion);
        DismissWhatsNewCommand = new RelayCommand(() =>
        {
            _whatsNew.Dismiss(S);
            _main.SaveSettings();
            Raise(nameof(WhatsNewVisible));
        });
        DismissRecoveryNoticeCommand = new RelayCommand(() =>
        {
            S.RecoveryNotice = null;
            _main.SaveSettings();
            Raise(nameof(RecoveryNoticeVisible));
        });
        ShowDataFolderCommand = new RelayCommand(() => _main.OpenUrl(_main.SettingsService.SettingsDirectory));

        // Normal priority (#319), as the scheduler's since #316: WPF's default,
        // Background, sits below input, rendering and the calls that serve UI
        // Automation, and a busy UI thread can hold Background ticks back for
        // a minute. The tick is light (a few properties, a save every 30 s);
        // its last one does what the End button does.
        _tick = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1) };
        _tick.Tick += (_, _) => OnTimerTick();

        StartCommand = new RelayCommand(StartSprint, CanStart);
        StopCommand = new RelayCommand(() => RequestEnd(), () => IsRunning);
        KeepGoingCommand = new RelayCommand(() => CloseEndPanel(keepGoing: true));
        DismissMilestoneCommand = new RelayCommand(() => MilestoneNoticeVisible = false);
        EndAnywayCommand = new RelayCommand(EndAnyway);
        SaveJournalCommand = new RelayCommand(SaveJournal, () => JournalPromptVisible);
        GetProCommand = new RelayCommand(() => _main.OpenUpgradePage());

        // F4: Space on Today starts or ends the sprint, the same as clicking
        // StartSprintButton/StopSprintButton. Guarded so a space typed into
        // the intention field (or any text box) never also toggles a sprint.
        ToggleOrEndCommand = new RelayCommand(TogglePrimary, CanUseSpaceShortcut);

        // F4: Shift+1/2/3 pick a shield, the same as clicking the segmented
        // buttons — Ctrl+1..5 is reserved for page navigation (issue #37).
        SelectShieldSoftCommand = new RelayCommand(() => SelectedShield = ShieldLevel.Soft, CanChangeShield);
        SelectShieldFirmCommand = new RelayCommand(() => SelectedShield = ShieldLevel.Firm, CanChangeShield);
        SelectShieldSealedCommand = new RelayCommand(() => SelectedShield = ShieldLevel.Sealed, CanChangeShield);

        // F5: breaks and cycles. Three buttons on the summary card and the
        // cycle chooser above it; every rule they follow lives in CycleState.
        StartBreakCommand = new RelayCommand(StartBreak, () => StartBreakVisible);
        SkipBreakCommand = new RelayCommand(SkipBreak, () => IsOnBreak);
        StartNextSprintCommand = new RelayCommand(StartNextSprint, () => BreakOfferVisible || IsOnBreak);

        // F6: the template chips, and the heads-up card a schedule puts up.
        ApplyTemplateCommand = new RelayCommand(p =>
        {
            if (p is not TemplateRow row) return;
            _main.CurrentPage = AppPage.Today;
            ApplyTemplate(row.Template);
        }, _ => ReadyVisible && !_main.IsLocked);
        StartTemplateCommand = new RelayCommand(p =>
        {
            if (p is not TemplateRow row) return;
            _main.CurrentPage = AppPage.Today;
            StartTemplate(row.Template, skipOpenAppsPanel: false);
        }, _ => ReadyVisible && !_main.IsLocked);
        OpenPlansCommand = new RelayCommand(() => _main.OpenPlans(PlansSection.Schedules));
        OpenTemplatesCommand = new RelayCommand(() => _main.OpenPlans(PlansSection.Templates));
        OpenBlocklistsCommand = new RelayCommand(() => _main.OpenPlans(PlansSection.Blocklists));
        StartNowCommand = new RelayCommand(StartNow);
        SkipTodayCommand = new RelayCommand(SkipToday);

        _customMinutesText = S.LastCustomSprintMinutes.ToString();
        _customMinutes = S.LastCustomSprintMinutes;
        _cycleSprints = S.CycleSprints;

        RefreshStats();
        RefreshTemplates();
        RefreshClockLines();
        RefreshUpNext(DateTime.UtcNow);
        ShowIdleStatus(RingCaption.Ready);
    }

    private AppSettings S => _main.Settings;

    private readonly WhatsNewAnnouncement _whatsNew;
    public bool WhatsNewVisible => _whatsNew.Visible;
    public string WhatsNewTitle => _whatsNew.Title;
    public IReadOnlyList<ReleaseNoteLine> WhatsNewLines => _whatsNew.Lines;
    public RelayCommand DismissWhatsNewCommand { get; }

    // ---- "Basalt restored a backup" / "could not read its settings" ----
    // Shown until OK is pressed, on every launch, because the alternative is a
    // customer who finds a week of sprints gone and never learns why.
    public bool RecoveryNoticeVisible => S.RecoveryNotice?.NeedsNotice == true;
    public string RecoveryNoticeTitle => S.RecoveryNotice is { } report ? SettingsRecoveryCopy.Title(report) : "";
    public string RecoveryNoticeText => S.RecoveryNotice is { } report ? SettingsRecoveryCopy.Body(report, DateTime.Now) : "";
    public RelayCommand DismissRecoveryNoticeCommand { get; }
    public RelayCommand ShowDataFolderCommand { get; }

    public RelayCommand StartCommand { get; }

    /// <summary>The end button: cancels, ends, or opens the end panel, depending on the shield (F2).</summary>
    public RelayCommand StopCommand { get; }

    public RelayCommand KeepGoingCommand { get; }

    /// <summary>Closes the milestone card. The milestone stays listed on History.</summary>
    public RelayCommand DismissMilestoneCommand { get; }
    public RelayCommand EndAnywayCommand { get; }
    public RelayCommand SaveJournalCommand { get; }

    /// <summary>Space on Today (F4): the same TogglePrimary the tray's Start/End reuses.</summary>
    public RelayCommand ToggleOrEndCommand { get; }

    /// <summary>Shift+1/2/3 on Today (F4).</summary>
    public RelayCommand SelectShieldSoftCommand { get; }
    public RelayCommand SelectShieldFirmCommand { get; }
    public RelayCommand SelectShieldSealedCommand { get; }

    // ------------------------------------------------ the mini timer (item 23)

    /// <summary>Raised by "Mini timer" in the running state. MainWindow opens the small always-on-top countdown.</summary>
    public event EventHandler? MiniTimerRequested;

    private RelayCommand? _showMiniTimerCommand;
    /// <summary>Only asks for the mini timer to be shown: it cannot start, change or end anything.</summary>
    public RelayCommand ShowMiniTimerCommand => _showMiniTimerCommand ??= new RelayCommand(
        () => MiniTimerRequested?.Invoke(this, EventArgs.Empty), () => IsRunning || IsOnBreak);

    // ------------------------------------------------------ ending a sprint (F2)

    /// <summary>Raised when an end panel opened by <see cref="RequestEnd"/> closes without ending.</summary>
    public event EventHandler? EndAbandoned;

    private DateTime _endUnlocksUtc;
    private EndFlow _endFlow;

    private bool _endPanelVisible;
    public bool EndPanelVisible
    {
        get => _endPanelVisible;
        private set
        {
            if (!Set(ref _endPanelVisible, value)) return;
            Raise(nameof(EndButtonVisible));
        }
    }

    public bool EndButtonVisible => IsRunning && !EndPanelVisible;

    private string _endPanelTitle = "";
    public string EndPanelTitle { get => _endPanelTitle; private set => Set(ref _endPanelTitle, value); }

    private string _endPanelText = "";
    public string EndPanelText { get => _endPanelText; private set => Set(ref _endPanelText, value); }

    private string _endCountdownText = "";
    public string EndCountdownText { get => _endCountdownText; private set => Set(ref _endCountdownText, value); }

    private bool _endAnywayEnabled;
    public bool EndAnywayEnabled { get => _endAnywayEnabled; private set => Set(ref _endAnywayEnabled, value); }

    public bool PhraseRequired => _endFlow == EndFlow.Sealed;

    private string _endPhrase = "";
    /// <summary>
    /// The sentence a Sealed sprint asks for, new each time the end panel
    /// opens (overhaul item 22). Shown as text; the box under it refuses
    /// paste, so it has to be read and typed.
    /// </summary>
    public string EndPhrase { get => _endPhrase; private set => Set(ref _endPhrase, value); }

    private string _phraseText = "";
    public string PhraseText
    {
        get => _phraseText;
        set { if (Set(ref _phraseText, value)) UpdateEndPanel(); }
    }

    /// <summary>
    /// Time into the running sprint, from <see cref="SprintClock"/>. It was
    /// the PC's clock minus the start time, so setting the clock back made it
    /// negative and re-opened the free Cancel at every shield.
    /// </summary>
    private TimeSpan Elapsed => _current is null || _clock is null ? TimeSpan.Zero : _clock.Elapsed(MonotonicMs);

    /// <summary>Sprints ended early in the last seven days: what Sealed's wait grows with.</summary>
    private int EndedEarlyRecently => EndSprintPolicy.EndedEarlyRecently(S.Sessions, DateTime.UtcNow);

    /// <summary>
    /// Sealed's cost, said under the shield selector before Start (overhaul
    /// item 22): the wait as it stands today, and the typed sentence.
    /// </summary>
    public string SealedCostText => ShieldCopy.SealedCost(
        EndSprintPolicy.SealedWait(EndedEarlyRecently),
        grown: EndSprintPolicy.SealedWait(EndedEarlyRecently) > EndSprintPolicy.SealedWait(0));

    public bool SealedCostVisible => !IsRunning && SelectedShield == ShieldLevel.Sealed;

    /// <summary>The end button's label, which changes as the grace period runs out.</summary>
    public string EndButtonLabel => !IsRunning || _current is null
        ? "End sprint"
        : EndSprintPolicy.FlowFor(_current.Shield, Elapsed) switch
        {
            EndFlow.Cancel => "Cancel sprint",
            EndFlow.Immediate => "End sprint",
            EndFlow.Confirm => "End sprint…",
            _ => "I need to stop",
        };

    /// <summary>
    /// Start ending the running sprint the way its shield allows. Also used by
    /// the tray's Quit and by closing the window, so neither bypasses the flow.
    /// Returns true if the sprint ended straight away.
    /// </summary>
    public bool RequestEnd()
    {
        if (!IsRunning || _current is null) return true;
        if (EndPanelVisible) return false;

        _endFlow = EndSprintPolicy.FlowFor(_current.Shield, Elapsed);
        switch (_endFlow)
        {
            case EndFlow.Cancel:
                CancelSprint();
                return true;

            case EndFlow.Immediate:
                EndSprint(completed: false);
                return true;

            default:
                // Sealed's wait grows with each sprint ended early this week;
                // the one being ended is not in the list yet.
                _endUnlocksUtc = SprintNow + EndSprintPolicy.DelayFor(_endFlow, EndedEarlyRecently);
                _phraseText = "";
                Raise(nameof(PhraseText));
                Raise(nameof(PhraseRequired));
                // A fresh sentence each time, never the one shown last time.
                EndPhrase = _endFlow == EndFlow.Sealed
                    ? SealedSentence.Generate(Random.Shared, EndPhrase)
                    : "";

                var left = (int)Math.Ceiling((_endsAtUtc - SprintNow).TotalMinutes);
                var after = EndSprintPolicy.MomentumAfterEndingEarly(S.MomentumScore, _current.Shield);
                EndPanelTitle = _endFlow == EndFlow.Sealed ? "This sprint is sealed" : "End this sprint early?";
                EndPanelText =
                    $"{left} minute{(left == 1 ? "" : "s")} left. Ending now counts as ended early: " +
                    $"momentum {S.MomentumScore:0} → {after:0}." +
                    (_endFlow == EndFlow.Sealed
                        ? " If you really need to stop, wait for the countdown, then type the sentence below."
                        : "");
                EndPanelVisible = true;
                UpdateEndPanel();
                Log.Info($"end requested: {_endFlow} flow at shield {_current.Shield}");
                return false;
        }
    }

    private void UpdateEndPanel()
    {
        if (!EndPanelVisible) return;

        // On the sprint's own clock, so the wait cannot be skipped by
        // setting the PC's clock forward.
        var wait = _endUnlocksUtc - SprintNow;
        var waited = wait <= TimeSpan.Zero;
        EndCountdownText = waited
            ? (PhraseRequired && !EndSprintPolicy.PhraseMatches(PhraseText, EndPhrase) ? "Type the sentence to confirm." : "")
            : EndSprintPolicy.WaitText(wait);
        EndAnywayEnabled = waited && (!PhraseRequired || EndSprintPolicy.PhraseMatches(PhraseText, EndPhrase));
    }

    private void EndAnyway()
    {
        // Re-checked here, not only through the button's enabled state, so no
        // route (keyboard, automation) can end a sprint before the wait is over.
        UpdateEndPanel();
        if (!EndPanelVisible || !EndAnywayEnabled) return;
        CloseEndPanel(keepGoing: false);
        EndSprint(completed: false);
    }

    private void CloseEndPanel(bool keepGoing)
    {
        if (!EndPanelVisible) return;
        EndPanelVisible = false;
        EndAnywayEnabled = false;
        _phraseText = "";
        Raise(nameof(PhraseText));
        if (keepGoing)
        {
            Log.Info("end cancelled: kept going");
            EndAbandoned?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Inside the grace period: stop with no penalty and leave no record.</summary>
    private void CancelSprint()
    {
        if (!IsRunning) return;

        _tick.Stop();
        IsRunning = false;
        _current = null;
        _clock = null;
        _main.Blocker.StopEnforcing();

        // Cancelling inside the grace period leaves no record, but it does stop
        // a cycle: the sprint it was part of never happened (F5).
        _cycle = _cycle.OnSprintAbandoned();
        BreakOfferVisible = false;

        S.ActiveSprint = null;
        _main.SaveSettings();

        ShowIdleStatus(RingCaption.Cancelled);
        Raise(nameof(CycleProgressText));
        Raise(nameof(CycleProgressVisible));
        JournalPromptVisible = false;
        IntentionDisplayText = "";
        IntentionDisplayVisible = false;
        IntentionText = "";
        Progress = 0;
        UpdateIdleDisplay();
        RefreshStats();
        _main.OnSprintStateChanged();
        Raise(nameof(EndButtonVisible));
        Log.Info("sprint cancelled within the grace period");
    }

    // ---------------------------------------------------------------- timer

    private bool _isRunning;
    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (!Set(ref _isRunning, value)) return;
            Raise(nameof(NotRunning));
            Raise(nameof(SprintRingVisible));
            Raise(nameof(PrimaryActionLabel));
            Raise(nameof(SessionStateText));
            Raise(nameof(SealedRestartHintVisible));
            Raise(nameof(SealedCostVisible));
            Raise(nameof(SoftHardKillHintVisible));
            Raise(nameof(EndButtonVisible));
            Raise(nameof(EndButtonLabel));
            Raise(nameof(CanSwitchProfile));
            Raise(nameof(TemplatesVisible));
            Raise(nameof(GlowVisible));
            Raise(nameof(MomentumTodayVisible));
            Raise(nameof(RunningVisible));
            Raise(nameof(ResultVisible));
            Raise(nameof(RingVisible));
            RaiseSprintOptions();
            RefreshClockLines();
        }
    }

    public bool NotRunning => !IsRunning;

    /// <summary>
    /// When the running sprint is due to finish, in UTC. Default when nothing is
    /// running. Read by the Soft notice (F7), which names the time the blocklist
    /// holds until.
    /// </summary>
    /// <summary>
    /// When the running sprint ends, by the PC's clock as it reads now. For
    /// showing only ("until 10:19 PM"); if the clock has been changed
    /// mid-sprint the time shown moves with it, and the sprint's length does not.
    /// </summary>
    public DateTime EndsAtUtc => _clock?.DisplayEndUtc(MonotonicMs, DateTime.UtcNow) ?? _endsAtUtc;

    private TimeSpan _remaining;
    /// <summary>Time left in the running sprint; drives the tray countdown (F19).</summary>
    public TimeSpan Remaining { get => _remaining; private set => Set(ref _remaining, value); }

    private string _remainingText = "25:00";
    public string RemainingText { get => _remainingText; private set => Set(ref _remainingText, value); }

    private double _progress;
    /// <summary>0→1 completion of the current sprint — or break (F5); drives the ring.</summary>
    public double Progress
    {
        get => _progress;
        private set
        {
            if (!Set(ref _progress, value)) return;
            Raise(nameof(SprintRingVisible));
            Raise(nameof(BreakRingVisible));
        }
    }

    public string PrimaryActionLabel => IsRunning ? "End sprint" : "Start sprint";

    // Every line comes from RingCaption (the break's from BreakCopy.Caption), whose
    // list tier 5 lays out inside the ring (#304).
    private string _sessionStateText = RingCaption.NothingBlocked;
    /// <summary>The Now card's status line, beside "Now" (#431).</summary>
    public string SessionStateText { get => _sessionStateText; private set => Set(ref _sessionStateText, value); }

    /// <summary>What the idle status line leads with (RingCaption's constants).</summary>
    private string _statusLead = RingCaption.Ready;

    /// <summary>
    /// An idle status line: what just happened, then what is blocked now,
    /// which depends on the nightly sleep window (RingCaption.Status).
    /// </summary>
    private void ShowIdleStatus(string lead)
    {
        _statusLead = lead;
        SessionStateText = RingCaption.Status(lead, AppBlockerService.IsWithinSleepWindow(S));
    }

    private string _intentionDisplayText = "";
    /// <summary>The running sprint's intention, shown under the timer (F13).</summary>
    public string IntentionDisplayText { get => _intentionDisplayText; private set => Set(ref _intentionDisplayText, value); }

    private bool _intentionDisplayVisible;
    public bool IntentionDisplayVisible { get => _intentionDisplayVisible; private set => Set(ref _intentionDisplayVisible, value); }

    // ------------------------------------------------------------- controls

    public int[] SprintLengths { get; } = { 15, 25, 45, 60, 90 };

    /// <summary>The length the next sprint will run, preset or custom.</summary>
    private int _selectedMinutes = 25;
    public int SelectedMinutes
    {
        get => _selectedMinutes;
        set
        {
            if (!Set(ref _selectedMinutes, value)) return;
            Raise(nameof(PresetMinutes));
            Raise(nameof(CycleDescription));
            Raise(nameof(SprintOptionsSummary));
            UpdateIdleDisplay();
        }
    }

    /// <summary>
    /// What the preset radio buttons bind to. While Custom is selected this is
    /// 0, so no preset lights up even when the typed value happens to equal
    /// one — otherwise WPF's radio group would uncheck Custom under the user
    /// as they typed "15" on the way to "150". Choosing a preset writes here
    /// and leaves custom mode.
    /// </summary>
    public int PresetMinutes
    {
        get => _isCustomSelected ? 0 : _selectedMinutes;
        set
        {
            if (!SprintLengths.Contains(value)) return;
            if (_isCustomSelected)
            {
                _isCustomSelected = false;
                Raise(nameof(IsCustomSelected));
                Raise(nameof(CustomInputVisible));
            }
            SelectedMinutes = value;
            Raise(nameof(PresetMinutes));
        }
    }

    // ------------------------------------------- custom sprint length (roadmap 2.3)

    public const int CustomMinMinutes = 5;
    public const int CustomMaxMinutes = 240;

    /// <summary>Parsed from <see cref="CustomMinutesText"/>; null when the text isn't a whole number.</summary>
    private int? _customMinutes;
    private string _customMinutesText = "";

    /// <summary>
    /// Bound to the text box as a string, so "abc" or "" is rejected with a
    /// message rather than silently leaving the previous length in place.
    /// </summary>
    public string CustomMinutesText
    {
        get => _customMinutesText;
        set
        {
            if (!Set(ref _customMinutesText, value ?? "")) return;
            _customMinutes = int.TryParse(_customMinutesText.Trim(), out var parsed) ? parsed : null;
            Raise(nameof(CustomMinutes));
            Raise(nameof(IsCustomMinutesValid));
            Raise(nameof(CustomMinutesError));
            Raise(nameof(CustomMinutesErrorVisible));
            RaiseSprintOptions();
            ApplyCustomMinutes();
        }
    }

    /// <summary>The custom length in minutes, or 0 if the text isn't a valid one.</summary>
    public int CustomMinutes => IsCustomMinutesValid ? _customMinutes!.Value : 0;

    public bool IsCustomMinutesValid =>
        _customMinutes is >= CustomMinMinutes and <= CustomMaxMinutes;

    public string CustomMinutesError => IsCustomMinutesValid
        ? ""
        : $"Choose between {CustomMinMinutes} and {CustomMaxMinutes} minutes.";

    public bool CustomMinutesErrorVisible => _isCustomSelected && !IsCustomMinutesValid;

    private bool _isCustomSelected;
    public bool IsCustomSelected
    {
        get => _isCustomSelected;
        set
        {
            if (value == _isCustomSelected) return;

            // The radio's two-way binding writes true before any command runs,
            // so the lock check has to live here or the trial-expired user gets
            // the feature anyway.
            if (value && _main.IsLocked)
            {
                Raise(nameof(IsCustomSelected));
                _main.OpenUpgradePage();
                return;
            }

            _isCustomSelected = value;
            Raise(nameof(IsCustomSelected));
            Raise(nameof(CustomInputVisible));
            Raise(nameof(CustomMinutesErrorVisible));
            Raise(nameof(PresetMinutes));
            RaiseSprintOptions();
            if (value) ApplyCustomMinutes();
        }
    }

    public bool CustomInputVisible => _isCustomSelected;

    public RelayCommand GetProCommand { get; }

    /// <summary>
    /// In custom mode with a valid number: make it the sprint length and
    /// remember it, so it survives a restart and is the default next time.
    /// Invalid input changes nothing and Start stays disabled.
    /// </summary>
    private void ApplyCustomMinutes()
    {
        if (!_isCustomSelected || !IsCustomMinutesValid) return;

        SelectedMinutes = _customMinutes!.Value;
        if (S.LastCustomSprintMinutes != _customMinutes.Value)
        {
            S.LastCustomSprintMinutes = _customMinutes.Value;
            _main.SaveSettings();
        }
    }

    /// <summary>Start is allowed unless custom mode is on with nothing valid typed.</summary>
    private bool CanStart() => !IsRunning && (!_isCustomSelected || IsCustomMinutesValid);

    public ShieldLevel[] ShieldLevels { get; } = { ShieldLevel.Soft, ShieldLevel.Firm, ShieldLevel.Sealed };

    private ShieldLevel _selectedShield = ShieldLevel.Firm;
    public ShieldLevel SelectedShield
    {
        get => _selectedShield;
        set
        {
            if (!Set(ref _selectedShield, value)) return;
            Raise(nameof(ShieldDescription));
            Raise(nameof(ShieldBestFor));
            Raise(nameof(SealedRestartHintVisible));
            Raise(nameof(SealedCostVisible));
            Raise(nameof(SealedCostText));
            Raise(nameof(SoftHardKillHintVisible));
            Raise(nameof(SprintOptionsSummary));
            // A paused cycle's card says what its next sprint does to open apps.
            if (CyclePaused) Raise(nameof(BreakPanelText));
        }
    }

    /// <summary>
    /// A Sealed sprint survives a reboot only if Basalt starts again at
    /// sign-in, so say so before someone relies on it.
    /// </summary>
    public bool SealedRestartHintVisible =>
        !IsRunning && SelectedShield == ShieldLevel.Sealed && !S.StartWithWindows;

    public string ShieldDescription => ShieldCopy.Promise(SelectedShield);

    public string ShieldBestFor => ShieldCopy.BestFor(SelectedShield);

    /// <summary>
    /// Soft only records and nudges while hard kill mode is off, so when it is
    /// on the promise must not lie.
    /// </summary>
    public bool SoftHardKillHintVisible =>
        !IsRunning && SelectedShield == ShieldLevel.Soft && S.HardKillModeEnabled;

    // ------------------------------------------------------------- journal

    private bool _journalPromptVisible;
    public bool JournalPromptVisible
    {
        get => _journalPromptVisible;
        private set
        {
            if (!Set(ref _journalPromptVisible, value)) return;
            Raise(nameof(ResultVisible));
            Raise(nameof(RingVisible));
            Raise(nameof(ReadyVisible));
            Raise(nameof(MomentumTodayVisible));
            _main.RefreshLockScreen();
        }
    }

    private string _journalText = "";
    public string JournalText { get => _journalText; set => Set(ref _journalText, value); }

    /// <summary>
    /// Longest intention kept. A longer line wrapped inside the timer ring and
    /// pushed the buttons off the card, so it is capped here rather than only
    /// in the text box, which nothing enforces when the value is set or pasted
    /// programmatically.
    /// </summary>
    public const int MaxIntentionLength = 80;

    /// <summary>The optional "what are you working on?" line, captured when a sprint starts (F13).</summary>
    private string _intentionText = "";
    public string IntentionText
    {
        get => _intentionText;
        set
        {
            var capped = value ?? "";
            if (capped.Length > MaxIntentionLength) capped = capped[..MaxIntentionLength];
            Set(ref _intentionText, capped);
        }
    }

    /// <summary>The journal prompt repeats the intention when one was set (F13).</summary>
    public string JournalPromptTitle =>
        LastSessionIntention is null
            ? "What moved?"
            : $"You planned: {LastSessionIntention}. What moved?";

    private string? LastSessionIntention
    {
        get
        {
            var last = S.Sessions.LastOrDefault();
            return last is null || string.IsNullOrWhiteSpace(last.Intention) ? null : last.Intention.Trim();
        }
    }

    // --------------------------------------------------- sprint summary (F12)

    private string _summaryTitle = "";
    public string SummaryTitle { get => _summaryTitle; private set => Set(ref _summaryTitle, value); }

    private string _summaryMinutesText = "";
    public string SummaryMinutesText { get => _summaryMinutesText; private set => Set(ref _summaryMinutesText, value); }

    private int _summaryBlocks;
    public int SummaryBlocks { get => _summaryBlocks; private set => Set(ref _summaryBlocks, value); }
    private string _summaryChange = "";
    public string SummaryChange { get => _summaryChange; private set => Set(ref _summaryChange, value); }

    private string _summaryDistractionsText = "";
    public string SummaryDistractionsText { get => _summaryDistractionsText; private set => Set(ref _summaryDistractionsText, value); }

    // ---- quiet milestone card (F14) ---------------------------------------

    private string _milestoneNoticeText = "";
    /// <summary>The milestones this sprint earned, one sentence each. Shown once.</summary>
    public string MilestoneNoticeText { get => _milestoneNoticeText; private set => Set(ref _milestoneNoticeText, value); }

    private bool _milestoneNoticeVisible;
    public bool MilestoneNoticeVisible { get => _milestoneNoticeVisible; private set => Set(ref _milestoneNoticeVisible, value); }

    private string _summaryMomentumText = "";
    public string SummaryMomentumText { get => _summaryMomentumText; private set => Set(ref _summaryMomentumText, value); }

    private string _summaryStreakText = "";
    public string SummaryStreakText { get => _summaryStreakText; private set => Set(ref _summaryStreakText, value); }

    private bool _summaryStreakVisible;
    public bool SummaryStreakVisible { get => _summaryStreakVisible; private set => Set(ref _summaryStreakVisible, value); }

    private string _summaryIntentionText = "";
    public string SummaryIntentionText { get => _summaryIntentionText; private set => Set(ref _summaryIntentionText, value); }

    private bool _summaryIntentionVisible;
    public bool SummaryIntentionVisible { get => _summaryIntentionVisible; private set => Set(ref _summaryIntentionVisible, value); }

    private string _summaryTurnedBackText = "";
    /// <summary>"Turned back 4 times": Close or Back to work on the Soft notice (1.0.10).</summary>
    public string SummaryTurnedBackText { get => _summaryTurnedBackText; private set => Set(ref _summaryTurnedBackText, value); }

    private bool _summaryTurnedBackVisible;
    public bool SummaryTurnedBackVisible { get => _summaryTurnedBackVisible; private set => Set(ref _summaryTurnedBackVisible, value); }

    private string _summaryStoppedTitle = "";
    /// <summary>"What Basalt stopped this sprint", or "caught" for a sprint that only nudged (#349).</summary>
    public string SummaryStoppedTitle { get => _summaryStoppedTitle; private set => Set(ref _summaryStoppedTitle, value); }

    private string _summaryStoppedText = "";
    /// <summary>"Discord · closed 3 times", one app per line (#349).</summary>
    public string SummaryStoppedText { get => _summaryStoppedText; private set => Set(ref _summaryStoppedText, value); }

    private bool _summaryStoppedVisible;
    public bool SummaryStoppedVisible { get => _summaryStoppedVisible; private set => Set(ref _summaryStoppedVisible, value); }

    // ------------------------------------------ breaks and cycles (F5)

    /// <summary>
    /// Where the cycle is. Every rule about it — which break comes next,
    /// whether one is offered, whether another sprint follows — is decided by
    /// <see cref="CycleState"/>; this class only starts and stops the clock.
    /// </summary>
    private CycleState _cycle = CycleState.Nothing;
    public bool IsInStudyCycle => _cycle.InCycle;

    private DateTime _breakEndsUtc;

    /// <summary>The running break was picked up after a restart; its caption says so.</summary>
    private bool _breakResumed;

    public RelayCommand StartBreakCommand { get; }
    public RelayCommand SkipBreakCommand { get; }
    public RelayCommand StartNextSprintCommand { get; }

    private bool _isOnBreak;
    /// <summary>
    /// A break is counting down and the shield is down with it.
    ///
    /// Deliberately not <see cref="IsRunning"/>: no sprint is running, so
    /// nothing that keys off a running sprint (enforcement, the F2 end flow,
    /// momentum) applies. What does follow a break is spelled out where it is
    /// read — the blocker stays stood down, and the trial lock waits.
    /// </summary>
    public bool IsOnBreak
    {
        get => _isOnBreak;
        private set
        {
            if (!Set(ref _isOnBreak, value)) return;
            Raise(nameof(BreakPanelVisible));
            Raise(nameof(BreakPanelTitle));
            Raise(nameof(BreakPanelText));
            Raise(nameof(StartBreakVisible));
            Raise(nameof(SprintRingVisible));
            Raise(nameof(BreakRingVisible));
            Raise(nameof(TemplatesVisible));
            Raise(nameof(GlowVisible));
            Raise(nameof(ResultVisible));
            Raise(nameof(RingVisible));
            Raise(nameof(EndBreakVisible));
            RaiseSprintOptions();
            RefreshClockLines();
        }
    }

    private bool _breakOfferVisible;
    /// <summary>A completed sprint's break is on offer and has not started yet.</summary>
    public bool BreakOfferVisible
    {
        get => _breakOfferVisible;
        private set
        {
            if (!Set(ref _breakOfferVisible, value)) return;
            // A paused cycle is an offer on the break card; when the card
            // goes (a sprint starts, the cycle is ended), so does the pause.
            if (!value) CyclePaused = false;
            Raise(nameof(BreakPanelVisible));
            Raise(nameof(BreakPanelTitle));
            Raise(nameof(BreakPanelText));
            Raise(nameof(StartBreakVisible));
        }
    }

    public bool BreakPanelVisible => BreakOfferVisible || IsOnBreak;

    private bool _cyclePaused;
    /// <summary>
    /// A cycle's break ended while nobody was watching (the PC slept through
    /// it), so the next sprint was not started (overhaul item 7b). The break
    /// card stays up as an offer: "Start next sprint" carries the cycle on,
    /// "End cycle" drops it. Only ever true together with
    /// <see cref="BreakOfferVisible"/>.
    /// </summary>
    public bool CyclePaused
    {
        get => _cyclePaused;
        private set
        {
            if (!Set(ref _cyclePaused, value)) return;
            Raise(nameof(BreakPanelTitle));
            Raise(nameof(BreakPanelText));
            Raise(nameof(StartBreakVisible));
        }
    }

    /// <summary>No break is offered while a cycle is paused: its break is the one that just ended.</summary>
    public bool StartBreakVisible => BreakOfferVisible && !IsOnBreak && !CyclePaused;

    /// <summary>"End break", while one runs: the old Skip break's mid-break use (#431).</summary>
    public bool EndBreakVisible => IsOnBreak;

    public string StartBreakLabel
    {
        get
        {
            var minutes = OfferedBreakMinutes;
            var article = minutes is 8 or 11 or 18 ? "an" : "a";
            return $"Take {article} {minutes} min break";
        }
    }

    public void RefreshBreakOffer()
    {
        Raise(nameof(StartBreakLabel));
        Raise(nameof(BreakPanelText));
    }

    public string BreakPanelTitle => IsOnBreak ? "On a break"
        : CyclePaused ? BreakCopy.PausedTitle
        : "Take a break";

    /// <summary>
    /// The offer, or the break running. Both name the nightly sleep shield when
    /// its window is open (#272, #301); the words live in <see cref="BreakCopy"/>.
    /// </summary>
    public string BreakPanelText => CyclePaused && !IsOnBreak
        ? BreakCopy.PausedText(_cycle.CycleLabel, closesOpenApps: SelectedShield != ShieldLevel.Soft)
        : BreakCopy.PanelText(AppBlockerService.IsWithinSleepWindow(S),
            IsOnBreak, OfferedBreakIsLong, OfferedBreakMinutes, TimeText.Time(S.SleepBlockEndTime));

    /// <summary>
    /// The break the last completed sprint earned: the template's own length
    /// in a run begun from one (F6), otherwise short or long from Settings.
    /// </summary>
    private int OfferedBreakMinutes =>
        _templateBreakMinutes
        ?? CycleState.BreakMinutes(S.CompletedSprintsInARow, S.ShortBreakMinutes, S.LongBreakMinutes);

    /// <summary>A template's break is its own length, never Settings' fourth-in-a-row long one.</summary>
    private bool OfferedBreakIsLong => _templateBreakMinutes is null &&
        S.CompletedSprintsInARow > 0 && S.CompletedSprintsInARow % CycleState.LongBreakEvery == 0;

    /// <summary>
    /// Which arc the ring draws: primary for a sprint, text-muted for a break
    /// (DESIGN_SYSTEM §7, and §2's "teal means state or progress" — a break is
    /// neither a sprint nor progress through one).
    /// </summary>
    // The rings drain (TodayView.RingRemaining), so they show for as long as the
    // clock runs; the view hides the arc itself once nothing is left, so an
    // empty ring never paints a round-cap dot.
    public bool SprintRingVisible => !IsOnBreak && IsRunning;
    public bool BreakRingVisible => IsOnBreak;

    /// <summary>"Sprint 2 of 3" under the timer, or empty for a single sprint.</summary>
    public string CycleProgressText => _cycle.CycleLabel;

    public bool CycleProgressVisible => CycleProgressText.Length > 0;

    /// <summary>The cycle chooser's options: no cycle, or 2, 3 or 4 sprints.</summary>
    public int[] CycleChoices { get; } = CycleState.CycleChoices;

    private int _cycleSprints;
    /// <summary>How many sprints the next Start runs with breaks between them. 0 means one sprint.</summary>
    public int CycleSprints
    {
        get => _cycleSprints;
        set
        {
            if (!Set(ref _cycleSprints, value)) return;
            S.CycleSprints = value;
            _main.SaveSettings();
            Raise(nameof(CycleDescription));
            Raise(nameof(SprintOptionsSummary));
        }
    }

    public string CycleDescription => CycleSprints > 1
        ? $"{CycleSprints} sprints of {SelectedMinutes} minutes, with a break between them, run one after another."
        : "One sprint. A break is offered when it finishes.";

    /// <summary>
    /// Start the break the last completed sprint earned.
    ///
    /// The blocker is already stood down — <see cref="EndSprint"/> stops it when
    /// the sprint ends — and nothing here starts it again. That is the whole of
    /// "during a break the shield is down": no new blocker mode, no exception
    /// list, simply no enforcement.
    /// </summary>
    private void StartBreak()
    {
        if (IsRunning || IsOnBreak || !StartBreakVisible) return;

        var minutes = OfferedBreakMinutes;
        var now = DateTime.UtcNow;
        _breakEndsUtc = now + CycleState.BreakLength(minutes);
        _cycle = _cycle.OnBreakStarted();

        S.ActiveBreak = new RunningBreak
        {
            StartedUtc = now,
            EndsUtc = _breakEndsUtc,
            Minutes = minutes,
            SprintsPlanned = _cycle.SprintsPlanned,
            SprintsDone = _cycle.SprintsDone,
            TemplateBreakMinutes = _templateBreakMinutes,
        };
        _main.SaveSettings();

        BeginBreakClock(resumed: false);
        Log.Info($"break started: {minutes} minute(s)");
    }

    private void BeginBreakClock(bool resumed)
    {
        _breakResumed = resumed;
        BreakOfferVisible = false;
        IsOnBreak = true;
        _main.OnSprintStateChanged();
        OnBreakTick();   // sets the caption under the ring
        StartClock();
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// Ending a running break early ("End break"). Free: no momentum, no
    /// streak, no goal, nothing recorded. Since #431 there is no Skip break on
    /// the offer itself: starting the next sprint is the skip, and an offer
    /// left alone simply goes when the next sprint starts.
    /// </summary>
    private void SkipBreak()
    {
        if (!IsOnBreak) return;
        Log.Info(IsOnBreak ? "break cut short" : "break skipped");
        EndBreak(notify: false);
        ContinueCycleOrIdle();
    }

    /// <summary>
    /// Straight into the next sprint, whether or not a break is running.
    ///
    /// The break is not ended here. StartSprint ends it at the moment the
    /// sprint really starts, which is after the open-apps question when that
    /// is asked. Ending it first meant "Not now" on the question gave back a
    /// Today with the break, or the offer of one, already gone.
    /// </summary>
    private void StartNextSprint()
    {
        if (!BreakOfferVisible && !IsOnBreak) return;
        StartSprint();
    }

    /// <summary>
    /// Stops the break clock and clears the saved record.
    /// <paramref name="notify"/> is true only when the break ran its full length.
    /// </summary>
    private void EndBreak(bool notify)
    {
        BreakOfferVisible = false;
        if (!IsOnBreak)
        {
            if (S.ActiveBreak is not null)
            {
                S.ActiveBreak = null;
                _main.SaveSettings();
            }
            CommandManager.InvalidateRequerySuggested();
            return;
        }

        _tick.Stop();
        IsOnBreak = false;
        _cycle = _cycle.OnBreakEnded();
        S.ActiveBreak = null;
        _main.SaveSettings();

        ShowIdleStatus(RingCaption.BreakOver);
        UpdateIdleDisplay();
        _main.OnSprintStateChanged();
        CommandManager.InvalidateRequerySuggested();

        if (notify)
            _main.Notify(NotificationKind.BreakOver, "Break over",
                _cycle.StartsNextSprint
                    ? $"Back to it — {_cycle.CycleLabel.ToLowerInvariant()}."
                    : "Back to it when you're ready.");
    }

    /// <summary>
    /// The cycle waits: the break card offers its next sprint, and nothing
    /// starts until someone presses it (or Start, which carries the cycle on
    /// the same way). Nothing is saved, so closing Basalt drops the cycle, as
    /// a break that ran out while Basalt was closed always has.
    /// </summary>
    private void PauseCycle()
    {
        if (!_cycle.StartsNextSprint) return;

        CyclePaused = true;
        BreakOfferVisible = true;
        ShowIdleStatus(RingCaption.CyclePaused);
        UpdateIdleDisplay();
        CommandManager.InvalidateRequerySuggested();
        _main.Notify(NotificationKind.BreakOver, BreakCopy.PausedTitle,
            BreakCopy.PausedNotice(_cycle.CycleLabel));
    }

    private RelayCommand? _endCycleCommand;
    /// <summary>"End cycle" on a paused cycle's card: free, like skipping a break. Nothing is recorded.</summary>
    public RelayCommand EndCycleCommand => _endCycleCommand ??= new RelayCommand(() =>
    {
        if (!CyclePaused) return;
        Log.Info("paused cycle ended by hand");
        BreakOfferVisible = false;
        _cycle = CycleState.Nothing;
        Raise(nameof(CycleProgressText));
        Raise(nameof(CycleProgressVisible));
        ShowIdleStatus(RingCaption.Ready);
        UpdateIdleDisplay();
        CommandManager.InvalidateRequerySuggested();
    }, () => CyclePaused);

    /// <summary>In a cycle, the next sprint starts by itself; otherwise Today goes quiet.</summary>
    private void ContinueCycleOrIdle()
    {
        if (_cycle.StartsNextSprint) StartSprint();
        else UpdateIdleDisplay();
    }

    private void OnBreakTick()
    {
        var remaining = _breakEndsUtc - DateTime.UtcNow;
        if (remaining <= TimeSpan.Zero)
        {
            // Seen late, the next sprint is never started for anyone: the PC
            // slept through the break's end and nobody may be at the desk
            // (overhaul item 7b). CycleState decides what "late" is.
            if (_cycle.WhenBreakRunsOut(-remaining) == BreakRunOut.PauseCycle)
            {
                Log.Info($"break ended {(-remaining).TotalMinutes:0} minute(s) ago, unseen; cycle paused");
                EndBreak(notify: false);
                PauseCycle();
                return;
            }

            EndBreak(notify: true);
            ContinueCycleOrIdle();
            return;
        }

        Remaining = remaining;
        RemainingText = $"{(int)remaining.TotalMinutes:00}:{remaining.Seconds:00}";

        // #272, #301: the nightly sleep window can open or close during this
        // break, and both the caption and the panel say which shield is up.
        SessionStateText = BreakCopy.Caption(AppBlockerService.IsWithinSleepWindow(S), _breakResumed);
        Raise(nameof(BreakPanelText));

        var total = (_breakEndsUtc - (S.ActiveBreak?.StartedUtc ?? _breakEndsUtc)).TotalSeconds;
        Progress = total <= 0 ? 0 : Math.Clamp(1 - remaining.TotalSeconds / total, 0, 1);
    }

    /// <summary>
    /// Pick up a break that was running when Basalt last closed (F5).
    ///
    /// A break whose time ran out while Basalt was closed simply goes away:
    /// there is nothing to enforce, nothing to record and nobody to tell — a
    /// "break over" notice hours later would be noise. A cycle waiting behind it
    /// does not start a sprint by itself either; that needs someone at the desk.
    /// </summary>
    public void ResumeInterruptedBreak(DateTime? nowUtc = null)
    {
        var saved = S.ActiveBreak;
        if (saved is null || IsRunning || IsOnBreak) return;

        var now = nowUtc ?? DateTime.UtcNow;
        if (saved.Decide(now) == BreakResume.EndQuietly)
        {
            Log.Info("a saved break had already run out; ended quietly");
            S.ActiveBreak = null;
            _cycle = CycleState.Nothing;
            _main.SaveSettings();
            return;
        }

        _cycle = saved.ToCycle();
        _breakEndsUtc = saved.EndsUtc;
        // And its template's break length, if the run was begun from one
        // (F6), so the cycle's later breaks stay the template's.
        _templateBreakMinutes = saved.TemplateBreakMinutes;
        Raise(nameof(CycleProgressText));
        Raise(nameof(CycleProgressVisible));
        BeginBreakClock(resumed: true);
        Log.Info($"break resumed, {(saved.EndsUtc - now).TotalSeconds:0} s left");
    }

    // --------------------------------------------------------------- stats

    private int _sessionsToday;
    public int SessionsToday { get => _sessionsToday; private set => Set(ref _sessionsToday, value); }

    private int _focusMinutesToday;
    public int FocusMinutesToday { get => _focusMinutesToday; private set => Set(ref _focusMinutesToday, value); }

    private int _blocksToday;
    public int BlocksToday { get => _blocksToday; private set => Set(ref _blocksToday, value); }

    private string _momentumText = "0";
    public string MomentumText { get => _momentumText; private set => Set(ref _momentumText, value); }

    private string _streakText = "0 days";
    public string StreakText { get => _streakText; private set => Set(ref _streakText, value); }

    // ------------------------------------------------- momentum trend (F14)

    /// <summary>The chart's drawing area, in device-independent pixels.</summary>
    private const double TrendWidth = 250;
    private const double TrendHeight = 64;

    private System.Windows.Media.PointCollection _trendPoints = new();
    public System.Windows.Media.PointCollection TrendPoints
    {
        get => _trendPoints;
        private set => Set(ref _trendPoints, value);
    }

    private bool _trendVisible;
    /// <summary>
    /// Hidden until there is something to draw.
    ///
    /// Not "once a sprint exists": momentum only moves when a sprint is
    /// finished, so someone who has started a few and ended them all early has
    /// sessions but a score of zero. The line then sits exactly on the bottom
    /// gridline and the chart reads as broken rather than as "nothing yet".
    /// </summary>
    public bool TrendVisible { get => _trendVisible; private set => Set(ref _trendVisible, value); }

    private string _trendCeilingText = "";
    public string TrendCeilingText { get => _trendCeilingText; private set => Set(ref _trendCeilingText, value); }

    public string TrendRangeText => $"Last {MomentumTrend.Days} days";

    /// <summary>
    /// What the chart says, for anyone who cannot see it. A drawn line has no
    /// text, and naming the Polyline would not help — a shape is not surfaced
    /// to UI Automation either. This rides on a caption that is.
    /// </summary>
    public string TrendDescription =>
        $"Momentum over the last {MomentumTrend.Days} days, now {MomentumText}, {TrendCeilingText}";

    /// <summary>
    /// "How momentum works" opens History with the rule unfolded. The rule
    /// itself moved there in the Today declutter (#147): Today keeps the
    /// number, the streak and the line, and History is where you read back.
    /// </summary>
    private RelayCommand? _showMomentumRulesCommand;
    public RelayCommand ShowMomentumRulesCommand => _showMomentumRulesCommand ??= new RelayCommand(() =>
    {
        _main.History.ShowExplainer();
        _main.CurrentPage = AppPage.History;
    });

    /// <summary>
    /// Redraws the 30-day line.
    ///
    /// The y axis starts at zero and tops out at the highest point in the
    /// window, so the line always fills the box. Scaling to the visible peak
    /// rather than to a fixed ceiling is the honest choice for a score with no
    /// maximum — but it does mean the same shape can represent very different
    /// numbers, which is why the peak is printed beside it.
    /// </summary>
    private void RefreshTrend(DateTime today)
    {
        var points = MomentumTrend.Points(S, today);
        TrendVisible = points.Any(p => p.Score > 0);
        if (!TrendVisible) return;

        var ceiling = MomentumTrend.Ceiling(points);
        var step = points.Count > 1 ? TrendWidth / (points.Count - 1) : 0;

        var drawn = new System.Windows.Media.PointCollection(points.Count);
        for (var i = 0; i < points.Count; i++)
        {
            var y = TrendHeight - (points[i].Score / ceiling * TrendHeight);
            drawn.Add(new System.Windows.Point(i * step, y));
        }
        drawn.Freeze();

        TrendPoints = drawn;
        TrendCeilingText = $"peak {ceiling:0}";
        Raise(nameof(TrendDescription));
    }

    // ----------------------------------------------------------- daily goal

    /// <summary>
    /// Guards the settle-on-refresh save. The first call comes from the
    /// constructor, before the window exists; the result is recomputed
    /// identically on the next launch, so skipping that one write is safe.
    /// </summary>
    private bool _settledOnce;

    private bool _goalVisible;
    /// <summary>False when no goal is set, which hides the bar entirely (F15).</summary>
    public bool GoalVisible { get => _goalVisible; private set => Set(ref _goalVisible, value); }

    private string _goalProgressText = "";
    public string GoalProgressText { get => _goalProgressText; private set => Set(ref _goalProgressText, value); }

    private double _goalFraction;
    public double GoalFraction { get => _goalFraction; private set => Set(ref _goalFraction, value); }

    private bool _goalMetToday;
    public bool GoalMetToday { get => _goalMetToday; private set => Set(ref _goalMetToday, value); }

    private string _goalNoteText = "";
    /// <summary>"Goal met" or "Day off" beside the bar; empty while it's in progress.</summary>
    public string GoalNoteText { get => _goalNoteText; private set => Set(ref _goalNoteText, value); }

    // -------------------------------------------------------------- actions

    public void TogglePrimary()
    {
        if (IsRunning) RequestEnd();
        else StartSprint();
    }

    /// <summary>
    /// The Space shortcut only fires on Today, and never while a text box has
    /// focus — typing a space into the intention field (or anywhere else)
    /// must stay a space, not also start or end a sprint (F4). Also refused
    /// while the first-run wizard covers the page: its own Start/Next/Back
    /// buttons are what should respond to a key press there, not Today's.
    /// </summary>
    private bool CanUseSpaceShortcut() =>
        _main.CurrentPage == AppPage.Today && !_main.FirstRun.IsVisible
        && Keyboard.FocusedElement is not TextBox
        // Space in the open setup panel picks the focused option (#431).
        && !SprintOptionsVisible;

    // -------------------------------------------- the blocklist in use (F9)

    /// <summary>
    /// Which blocklist the next sprint will enforce, as one caption line —
    /// "Blocking: School".
    ///
    /// One line and no numbers: while a sprint runs, the only thing on this page
    /// that matters is the timer (§1), so the profile says its name and stays out
    /// of the way.
    /// </summary>
    public IEnumerable<BlockedApp> PreviewApps => S.ActiveProfile.Apps.Where(app => app.IsEnabled).Take(3);
    public string ProfileCaption => TodayCopy.BlocklistLine(S.ActiveProfile.Name, S.ActiveProfile.Apps.Count);

    /// <summary>The switcher's chips, shared with the Blocked Apps page.</summary>
    public System.Collections.ObjectModel.ObservableCollection<BlocklistProfile> Profiles =>
        _main.BlockedApps.Profiles;

    /// <summary>
    /// Changing the profile before starting. The same command the Blocked Apps
    /// switcher uses, so Sealed's lock is one rule in one place.
    /// </summary>
    public RelayCommand SelectProfileCommand => _main.BlockedApps.SelectProfileCommand;

    /// <summary>More than one profile is worth a switcher; one is just a caption.</summary>
    public bool ProfileSwitcherVisible => Profiles.Count > 1;

    /// <summary>Idle only: a running sprint keeps the blocklist it started with.</summary>
    public bool CanSwitchProfile => !IsRunning && _main.BlockedApps.CanSwitchProfile;

    /// <summary>
    /// Goes up whenever a blocklist's apps or name change. A blocklist's Apps is
    /// a plain list, so the setup panel's dropdown re-reads it on this instead
    /// (it kept saying "No apps yet" after apps were added; found on a real PC).
    /// </summary>
    public int ProfilesRevision { get; private set; }

    /// <summary>Called when the profile is renamed, switched, added or deleted, or its apps change.</summary>
    public void RefreshProfileCaption()
    {
        ProfilesRevision++;
        Raise(nameof(ProfilesRevision));
        Raise(nameof(ProfileCaption));
        Raise(nameof(PreviewApps));
        Raise(nameof(SelectedProfile));
        Raise(nameof(SprintDetailsBlocklistText));
        Raise(nameof(ProfileSwitcherVisible));
        Raise(nameof(CanSwitchProfile));
    }

    // --------------------------------------- sprint options, folded (#147)

    /// <summary>
    /// Quick lengths share their selection with the full setup panel. Shield
    /// warnings remain on Today even when both selectors are closed.
    /// </summary>
    private bool _sprintOptionsOpen;

    /// <summary>The summary line and its Change button: idle only, like the templates.</summary>
    public bool SprintOptionsRowVisible => !IsRunning && !IsOnBreak;

    /// <summary>
    /// The pickers. A custom length that Start would refuse keeps them open,
    /// so the reason Start is greyed out is never folded away with them.
    /// </summary>
    public bool SprintOptionsVisible =>
        SprintOptionsRowVisible && (_sprintOptionsOpen || CustomMinutesErrorVisible);

    public string SprintOptionsSummary => SprintOptionsCopy.Summary(
        IsCustomSelected && !IsCustomMinutesValid ? 0 : SelectedMinutes, CycleSprints);

    public string SprintOptionsToggleText => "Set up";

    /// <summary>Spoken name; the test driver reads it to open the panel without closing it.</summary>
    public string SprintOptionsToggleName =>
        SprintOptionsVisible ? "Close sprint setup" : "Set up this sprint";

    /// <summary>The panel's Close and Done, and Esc and a click outside it (#431).</summary>
    private RelayCommand? _closeSprintOptionsCommand;
    public RelayCommand CloseSprintOptionsCommand => _closeSprintOptionsCommand ??= new RelayCommand(CloseSprintOptions);

    /// <summary>
    /// Closes the setup panel. An invalid custom length keeps it open, so the
    /// reason Start is greyed out is never folded away (#147's rule).
    /// </summary>
    public void CloseSprintOptions()
    {
        if (!_sprintOptionsOpen) return;
        _sprintOptionsOpen = false;
        RaiseSprintOptions();
    }

    private RelayCommand? _toggleSprintOptionsCommand;
    public RelayCommand ToggleSprintOptionsCommand => _toggleSprintOptionsCommand ??= new RelayCommand(() =>
    {
        // Done while a custom length is invalid would do nothing visible, so
        // it closes only what the user opened and the error keeps it open.
        _sprintOptionsOpen = !SprintOptionsVisible;
        RaiseSprintOptions();
    });

    private void RaiseSprintOptions()
    {
        Raise(nameof(ReadyVisible));
        Raise(nameof(SprintOptionsRowVisible));
        Raise(nameof(SprintOptionsVisible));
        Raise(nameof(SprintOptionsSummary));
        Raise(nameof(SprintOptionsToggleText));
        Raise(nameof(SprintOptionsToggleName));
    }

    // ------------------------------------------- the Now card's states (#431)

    /// <summary>
    /// The Now card's right-hand side before a sprint: the summary with Set
    /// up, the shield selector, the plan and Start. Gone while a sprint or
    /// break runs, while F7's open-apps question is up, and while the end of
    /// the last sprint is shown in its place.
    /// </summary>
    public bool ReadyVisible => !IsRunning && !IsOnBreak && !JournalPromptVisible && !RunningAppsPanelVisible;

    /// <summary>The plan, Details and End sprint early.</summary>
    public bool RunningVisible => IsRunning;

    /// <summary>
    /// The end of a sprint in the countdown's place: the result, "What
    /// moved?" and the lit mark. A break started from it brings the ring
    /// back for the break's countdown; the note stays until it is saved.
    /// </summary>
    public bool ResultVisible => JournalPromptVisible && !IsRunning && !IsOnBreak;

    /// <summary>The ring, whenever the lit mark isn't in its place.</summary>
    public bool RingVisible => !ResultVisible;

    /// <summary>
    /// The soft teal glow behind the ring: only while a sprint runs ("Basalt
    /// is holding"), never during a break or at rest, and it never pulses
    /// (DESIGN_SYSTEM.md Part A, Depth).
    /// </summary>
    public bool GlowVisible => IsRunning && !IsOnBreak;

    private string _ringEndsText = "";
    /// <summary>Under the countdown: "ends 10:49 PM" before a sprint, "until 10:19 PM" during one.</summary>
    public string RingEndsText { get => _ringEndsText; private set => Set(ref _ringEndsText, value); }

    /// <summary>"if you start now", under "ends …" before a sprint only.</summary>
    public bool RingEndsHintVisible => !IsRunning && !IsOnBreak;
    public string RingEndsHint => TodayCopy.IfYouStartNow;

    private string _setupPanelEndsText = "";
    /// <summary>The setup panel's line under its title: "Ends 10:49 PM if you start now."</summary>
    public string SetupPanelEndsText { get => _setupPanelEndsText; private set => Set(ref _setupPanelEndsText, value); }

    /// <summary>
    /// The times beside the countdown. Before a sprint they move with the
    /// clock, so the scheduler's tick refreshes them (<see cref="RefreshNow"/>).
    /// </summary>
    private void RefreshClockLines()
    {
        var nowLocal = DateTime.Now;
        if (IsOnBreak)
            RingEndsText = TodayCopy.Until(_breakEndsUtc.ToLocalTime());
        else if (IsRunning)
            RingEndsText = TodayCopy.Until(EndsAtUtc.ToLocalTime());
        else
            RingEndsText = TodayCopy.EndsAt(nowLocal + CycleState.SprintLength(SelectedMinutes));
        SetupPanelEndsText = TodayCopy.PanelEndsAt(nowLocal + CycleState.SprintLength(SelectedMinutes));
        Raise(nameof(RingEndsHintVisible));
    }

    /// <summary>
    /// Run on every scheduler tick: the "ends at" times, the idle status (the
    /// sleep window can open or close while Today sits idle) and Up next.
    /// </summary>
    public void RefreshNow(DateTime nowUtc)
    {
        RefreshClockLines();
        if (!IsRunning && !IsOnBreak)
            SessionStateText = RingCaption.Status(_statusLead, AppBlockerService.IsWithinSleepWindow(S));
        RefreshUpNext(nowUtc);
    }

    // ---- the end of a sprint (#431)

    private bool _summaryTitleVisible;
    /// <summary>
    /// The kind line under the headline after ending early ("Ended early. It'll
    /// recover."). A finished sprint needs none: the status line already says
    /// "Sprint complete".
    /// </summary>
    public bool SummaryTitleVisible { get => _summaryTitleVisible; private set => Set(ref _summaryTitleVisible, value); }

    private string _summaryFactsText = "";
    /// <summary>"Firm, 10:04 to 10:19 PM.", beside what the shield did.</summary>
    public string SummaryFactsText { get => _summaryFactsText; private set => Set(ref _summaryFactsText, value); }

    private bool _summaryMomentumUp;
    /// <summary>The up arrow beside "Up 6 today": shown only for a gain.</summary>
    public bool SummaryMomentumUp { get => _summaryMomentumUp; private set => Set(ref _summaryMomentumUp, value); }

    /// <summary>
    /// "Not now" beside Save note: closes the end of the sprint without a
    /// note, so the next sprint can be set up. The sprint is already recorded.
    /// </summary>
    private RelayCommand? _dismissJournalCommand;
    public RelayCommand DismissJournalCommand => _dismissJournalCommand ??= new RelayCommand(() =>
    {
        if (!JournalPromptVisible) return;
        JournalPromptVisible = false;
        JournalText = "";
        _main.RefreshAccess();
    });

    // ---- the Momentum card (#431)

    private string _todayFactsText = "No sprint yet today";
    /// <summary>"No sprint yet today" or "2 sprints today, 50 minutes focused": no zero counters.</summary>
    public string TodayFactsText { get => _todayFactsText; private set => Set(ref _todayFactsText, value); }

    public string MomentumWhileRunning => TodayCopy.MomentumWhileRunning;

    /// <summary>Today's facts and the streak: idle, with no sprint's end on screen.</summary>
    public bool MomentumTodayVisible => !IsRunning && !JournalPromptVisible;

    // ---- a running sprint's Details (#431)

    private bool _sprintDetailsOpen;
    /// <summary>The Details disclosure. Closed each time a sprint starts.</summary>
    public bool SprintDetailsOpen { get => _sprintDetailsOpen; set => Set(ref _sprintDetailsOpen, value); }

    /// <summary>"Firm: Closes blocked apps."</summary>
    public string SprintDetailsShieldText => _current is null ? "" : $"{_current.Shield}: {ShieldCopy.Promise(_current.Shield)}";

    public string SprintDetailsStartedText => _current is null ? "" : TodayCopy.Started(_current.StartedUtc.ToLocalTime());

    public string SprintDetailsBlocklistText => ProfileCaption;

    /// <summary>What the shield has stopped so far this sprint, deduplicated as the summary is.</summary>
    public string SprintBlocksText => TodayCopy.BlockedSoFar(_blocksThisSprint);

    // ---- the setup panel's blocklist dropdown (#431)

    /// <summary>
    /// The dropdown's choice. Setting it goes through the same command the
    /// Blocked Apps switcher uses, so Sealed's lock is one rule in one place.
    /// </summary>
    public BlocklistProfile? SelectedProfile
    {
        get => S.ActiveProfile;
        set
        {
            if (value is not null && !ReferenceEquals(value, S.ActiveProfile) && SelectProfileCommand.CanExecute(value))
                SelectProfileCommand.Execute(value);
            Raise(nameof(SelectedProfile));
        }
    }

    // ---- Up next (#431)

    private string _upNextWhen = "";
    public string UpNextWhen { get => _upNextWhen; private set => Set(ref _upNextWhen, value); }

    private string _upNextWhat = TodayCopy.NothingScheduledHint;
    public string UpNextWhat { get => _upNextWhat; private set => Set(ref _upNextWhat, value); }

    private bool _upNextScheduled;
    /// <summary>Whether a time is shown; without one the card says nothing is scheduled.</summary>
    public bool UpNextScheduled { get => _upNextScheduled; private set => Set(ref _upNextScheduled, value); }

    public string NothingScheduled => TodayCopy.NothingScheduled;

    /// <summary>The next schedule start or the sleep window, whichever comes first.</summary>
    public void RefreshUpNext(DateTime nowUtc)
    {
        var zone = TimeZoneInfo.Local;
        TodayCopy.ScheduledStart? next = null;
        var soonest = S.Schedules
            .Where(s => s.Enabled)
            .Select(s => (Schedule: s, At: ScheduleMatcher.NextStartUtc(s, nowUtc, zone)))
            .Where(x => x.At is not null)
            .OrderBy(x => x.At)
            .FirstOrDefault();
        if (soonest.Schedule is not null && S.FindTemplate(soonest.Schedule.TemplateId) is { } template)
            next = new TodayCopy.ScheduledStart(TimeZoneInfo.ConvertTimeFromUtc(soonest.At!.Value, zone),
                template.Name, template.SprintMinutes, template.Shield);

        var line = TodayCopy.UpNext(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, zone), next,
            S.IsSleepBlockEnabled, S.SleepBlockStartTime, S.SleepBlockEndTime);
        UpNextScheduled = line is not null;
        UpNextWhen = line?.When ?? "";
        UpNextWhat = line?.What ?? TodayCopy.NothingScheduledHint;
    }

    /// <summary>Shift+1/2/3 only change the shield where the segmented buttons do: idle, on Today.</summary>
    private bool CanChangeShield() =>
        _main.CurrentPage == AppPage.Today && !_main.FirstRun.IsVisible && !IsRunning;

    // ------------------------------------------------ templates and schedules (F6)

    /// <summary>
    /// Today's chips, one per template in list order. Fresh rows on every
    /// refresh: refilled with the same objects, UI Automation loses the chips
    /// (see <see cref="TemplateRow"/>).
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<TemplateRow> Templates { get; } = new();

    public RelayCommand ApplyTemplateCommand { get; }

    /// <summary>A template card's Start (#431): fills it in and starts, through every gate Start has.</summary>
    public RelayCommand StartTemplateCommand { get; }

    /// <summary>Up next's "Edit schedules": Plans, at its Schedules section (#433).</summary>
    public RelayCommand OpenPlansCommand { get; }

    /// <summary>The Templates card's "Edit templates": Plans, at its Templates section.</summary>
    public RelayCommand OpenTemplatesCommand { get; }

    /// <summary>The setup panel's "Edit blocklists": Plans, at its Blocklists section.</summary>
    public RelayCommand OpenBlocklistsCommand { get; }

    /// <summary>Hidden while a sprint or break runs (spec 3.5): a preset is for the next start.</summary>
    public bool TemplatesVisible => !IsRunning && !IsOnBreak && Templates.Count > 0;

    /// <summary>Called when a template is added, changed or removed on the Schedule page.</summary>
    public void RefreshTemplates()
    {
        Templates.Clear();
        foreach (var template in S.Templates) Templates.Add(new TemplateRow(template));
        Raise(nameof(TemplatesVisible));
        RefreshUpNext(DateTime.UtcNow);
    }

    /// <summary>
    /// The break length of the run under way, when it was begun from a
    /// template; null means Settings' break lengths. Saved with the sprint
    /// (<see cref="RunningSprint.TemplateBreakMinutes"/>).
    /// </summary>
    private int? _templateBreakMinutes;

    /// <summary>
    /// The break length of the template last applied to Today (a chip, or a
    /// schedule's start), taken up by <see cref="StartSprint"/> when the
    /// start happens: at once, or after F7's question is answered. A hand
    /// change of length, shield or cycle in between keeps it, as it keeps
    /// the rest of the preset; another chip replaces it.
    /// </summary>
    private int? _startingTemplateBreak;

    /// <summary>
    /// The template's name when a schedule starts it without asking (Ask
    /// first off). Taken up by <see cref="StartSprint"/> with the break, so
    /// that start's one notification names it (spec 3.3); null otherwise.
    /// </summary>
    private string? _startingAnnouncedName;

    /// <summary>
    /// A chip on Today: fills in length, shield, cycle and profile, and the
    /// template's break length for the next start. Each can still be changed
    /// (a preset, not a lock); the break stays with the preset until another
    /// chip or the start takes it.
    /// </summary>
    public void ApplyTemplate(StudyTemplate template)
    {
        if (IsRunning || IsOnBreak || _main.IsLocked) return;

        _startingTemplateBreak = template.BreakMinutes;
        if (SprintLengths.Contains(template.SprintMinutes))
        {
            PresetMinutes = template.SprintMinutes;
        }
        else
        {
            // Between the presets: the custom length, the same path as typing it.
            CustomMinutesText = template.SprintMinutes.ToString();
            IsCustomSelected = true;
        }
        SelectedShield = template.Shield;
        CycleSprints = template.CycleSprints;

        var profile = S.ProfileFor(template);
        if (!ReferenceEquals(profile, S.ActiveProfile)) SelectProfileCommand.Execute(profile);
        Log.Info($"template applied: {template.Name}");
    }

    /// <summary>
    /// Starts a template, from a schedule or the heads-up card. The same gates
    /// as Start (terms, first run, trial, can-start) apply, because it goes
    /// through <see cref="StartSprint"/>. <paramref name="skipOpenAppsPanel"/>
    /// is true only when the heads-up already named every open app this
    /// template will close (<see cref="HeadsUpNamedWhatWillClose"/>).
    /// <paramref name="announceByName"/> is true for a schedule that starts
    /// without asking: its "Light study started" stands in for "Sprint
    /// started", so one start sends one notification.
    /// </summary>
    public bool StartTemplate(StudyTemplate template, bool skipOpenAppsPanel, bool announceByName = false)
    {
        if (IsRunning || IsOnBreak) return false;
        ApplyTemplate(template);   // length, shield, cycle, profile and the break for this start
        _startingAnnouncedName = announceByName ? template.Name : null;
        if (skipOpenAppsPanel) _runningAppsAnswered = true;
        StartSprint();

        // Refused at a gate: nothing of this start may carry over to the next
        // one begun by hand. Waiting on F7's question is not a refusal, since
        // answering it starts this template.
        if (!IsRunning && !RunningAppsPanelVisible)
        {
            _runningAppsAnswered = false;
            _startingTemplateBreak = null;
            _startingAnnouncedName = null;
        }
        return IsRunning;
    }

    // ---- the heads-up card

    private ScheduleAction? _headsUp;

    /// <summary>The open apps the card said would be closed; empty when it named none.</summary>
    private IReadOnlyList<string> _headsUpNamed = Array.Empty<string>();

    /// <summary>
    /// Whether the apps the card named were named where the person could see
    /// them: the window was up (not minimised, not in the tray) when the card
    /// was shown, or the notification carrying the names was sent, or Start
    /// now was pressed on the card itself.
    /// </summary>
    private bool _headsUpNamesSeen;

    private bool _headsUpVisible;
    public bool HeadsUpVisible { get => _headsUpVisible; private set => Set(ref _headsUpVisible, value); }

    private string _headsUpTitle = "";
    public string HeadsUpTitle { get => _headsUpTitle; private set => Set(ref _headsUpTitle, value); }

    private string _headsUpText = "";
    public string HeadsUpText { get => _headsUpText; private set => Set(ref _headsUpText, value); }

    /// <summary>"17:00" or "5:00 PM": the card's start, for the notification's title.</summary>
    public string HeadsUpTimeText { get; private set; } = "";

    /// <summary>"Discord, Steam will be closed." as the card says it, or empty; for the notification's body.</summary>
    public string HeadsUpClosingText { get; private set; } = "";

    public RelayCommand StartNowCommand { get; }
    public RelayCommand SkipTodayCommand { get; }

    /// <summary>
    /// "Homework evening starts at 17:00", naming the open apps it will close
    /// so it doubles as the pre-sprint warning; "Homework evening is due
    /// now" when the start arrived and nobody had been asked, the same card
    /// naming the same apps; or "You missed Homework evening", which is only
    /// ever an offer.
    /// </summary>
    public void ShowHeadsUp(ScheduleAction action, StudyTemplate template)
    {
        _headsUp = action;
        var at = ScheduleText.Time((int)TimeZoneInfo.ConvertTimeFromUtc(action.StartUtc, TimeZoneInfo.Local).TimeOfDay.TotalMinutes);
        HeadsUpTimeText = at;
        var missed = action.Kind == ScheduleActionKind.OfferMissed;
        _headsUpNamed = missed ? Array.Empty<string>() : AppsItWouldClose(template);
        HeadsUpClosingText = _headsUpNamed.Count > 0 ? $"{string.Join(", ", _headsUpNamed)} will be closed." : "";
        var closing = HeadsUpClosingText.Length > 0 ? $" {HeadsUpClosingText}" : "";
        var locks = template.Shield == ShieldLevel.Sealed ? " The list locks until it ends." : "";

        HeadsUpTitle = action.Kind switch
        {
            ScheduleActionKind.OfferMissed => $"You missed {template.Name}",
            ScheduleActionKind.Start => $"{template.Name} is due now",
            _ => $"{template.Name} starts at {at}",
        };
        HeadsUpText = missed
            ? $"It was due at {at}. Start it now, or skip it for today."
            : $"{template.SprintMinutes} minutes at {template.Shield}.{closing}{locks}";
        // Named where someone could see it only if the window is up now; the
        // notification with the names, if it goes out, counts too.
        _headsUpNamesSeen = _main.IsWindowVisible;
        HeadsUpVisible = true;
        Log.Info($"schedule card shown: {action.Kind} for {template.Name}, naming {_headsUpNamed.Count} open app(s), "
                 + $"window {(_headsUpNamesSeen ? "up" : "hidden")}");
    }

    public void HideHeadsUp()
    {
        _headsUp = null;
        _headsUpNamed = Array.Empty<string>();
        _headsUpNamesSeen = false;
        HeadsUpClosingText = "";
        HeadsUpVisible = false;
    }

    /// <summary>The notification carrying the card's names went out, so they were named where the person could see them.</summary>
    public void HeadsUpNamesWereNotified() => _headsUpNamesSeen = true;

    /// <summary>
    /// Drops a card that has nothing left to offer: its schedule was switched
    /// off or deleted, or the late window has passed since its start (a
    /// missed start is offered for 30 minutes, no longer, and a card whose
    /// start never came is stale by the same clock). Run on every scheduler
    /// tick and whenever the Schedule page changes a schedule.
    /// </summary>
    public void DropStaleHeadsUp(DateTime nowUtc)
    {
        if (_headsUp is not { } headsUp) return;
        var reason = !headsUp.Schedule.Enabled || !S.Schedules.Contains(headsUp.Schedule)
            ? "its schedule is off or gone"
            : SchedulePlanner.CardHasExpired(headsUp.StartUtc, nowUtc) ? "its start is past the late window" : null;
        if (reason is null) return;
        HideHeadsUp();
        Log.Info($"schedule card dropped: {reason}");
    }

    /// <summary>
    /// Whether the card up is for this start (the schedule and the instant),
    /// so it has been asked about. False when nothing asked: the heads-up
    /// tick landed while a sprint or break was running, a hand sprint since
    /// hid the card, or the clock was moved past the heads-up.
    /// </summary>
    public bool HeadsUpIsFor(ScheduleAction action)
    {
        return _headsUp is { } card && card.Schedule.Id == action.Schedule.Id && card.StartUtc == action.StartUtc;
    }

    /// <summary>
    /// Whether F7's pre-sprint question has nothing left to say for this
    /// start: the template closes none of the apps that are open, or the card
    /// up for this start already named every one it will close, where the
    /// person could see it. The question exists so nobody loses work to a
    /// close nobody mentioned.
    /// </summary>
    public bool HeadsUpNamedWhatWillClose(ScheduleAction action, StudyTemplate template)
    {
        var closing = AppsItWouldClose(template);
        if (closing.Count == 0) return true;
        return HeadsUpIsFor(action) && _headsUpNamesSeen
            && closing.All(app => _headsUpNamed.Contains(app, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Blocked apps open now that this template's sprint would close: on its
    /// own blocklist, at Firm or Sealed, or at Soft with hard kill mode on (the
    /// blocker's own rule). Soft by itself closes nothing.
    /// </summary>
    private IReadOnlyList<string> AppsItWouldClose(StudyTemplate template) =>
        template.Shield >= ShieldLevel.Firm || S.HardKillModeEnabled
            ? _main.Blocker.RunningBlockedApps(S.ProfileFor(template))
            : Array.Empty<string>();

    private void StartNow()
    {
        if (_headsUp is not { } headsUp) return;
        var template = S.FindTemplate(headsUp.Schedule.TemplateId);
        // Pressed on the card itself, so whatever it names has been seen.
        _headsUpNamesSeen = true;
        var named = template is not null && HeadsUpNamedWhatWillClose(headsUp, template);
        HideHeadsUp();
        if (template is not null) StartTemplate(template, skipOpenAppsPanel: named);
    }

    /// <summary>Free, like skipping a break: no momentum, streak or goal is touched.</summary>
    private void SkipToday()
    {
        if (_headsUp is not { } headsUp) return;
        var schedule = headsUp.Schedule;
        schedule.Skip(TimeZoneInfo.ConvertTimeFromUtc(headsUp.StartUtc, TimeZoneInfo.Local).Date);
        _main.Schedule.RefreshWeek();
        _main.SaveSettings();
        HideHeadsUp();
        _main.Toast("Skipped for today. Your momentum is unchanged.");
        Log.Info($"schedule skipped for today: {schedule.Id}");
    }

    // ------------------------------------------- what is already running (F7)

    /// <summary>
    /// Blocked apps that were already open when Start was pressed.
    ///
    /// Empty whenever the panel is not showing.
    /// </summary>
    public System.Collections.ObjectModel.ObservableCollection<string> RunningBlockedApps { get; } = new();

    private bool _runningAppsPanelVisible;
    public bool RunningAppsPanelVisible
    {
        get => _runningAppsPanelVisible;
        private set
        {
            if (!Set(ref _runningAppsPanelVisible, value)) return;
            Raise(nameof(ReadyVisible));
        }
    }

    /// <summary>
    /// The apps themselves, on one line.
    ///
    /// A TextBlock rather than a list of them: a Border, a StackPanel and an
    /// ItemsControl's generated rows are not surfaced to UI Automation, so a
    /// list nobody can read back is a list no test can check and no screen
    /// reader can announce.
    /// </summary>
    public string RunningAppsSummary => string.Join(", ", RunningBlockedApps);

    public string RunningAppsTitle => RunningBlockedApps.Count == 1
        ? "One blocked app is open"
        : $"{RunningBlockedApps.Count} blocked apps are open";

    /// <summary>
    /// What happens to them, in the words of the shield actually selected.
    ///
    /// Soft does not close anything, so promising a close there would be a
    /// lie; at Firm and above the warning is worth being specific about,
    /// because the point of this panel is the chance to save first.
    /// </summary>
    public string RunningAppsExplanation => SelectedShield == ShieldLevel.Soft
        ? "At Soft they stay open — Basalt will just note them."
        : $"They will be asked to close when the sprint starts, with " +
          $"{GracefulClose.Grace.TotalSeconds:0} seconds to save.";

    private RelayCommand? _closeThemNowCommand;
    public RelayCommand CloseThemNowCommand =>
        _closeThemNowCommand ??= new RelayCommand(() => DismissRunningApps(closeThem: true));

    private RelayCommand? _startAnywayCommand;
    public RelayCommand StartAnywayCommand =>
        _startAnywayCommand ??= new RelayCommand(() => DismissRunningApps(closeThem: false));

    private RelayCommand? _notNowCommand;
    /// <summary>
    /// The way back (overhaul item 7a): the question used to offer only two
    /// ways to start, with Start, Set up and the plan field hidden behind it.
    /// "Not now" starts nothing and closes nothing; Today is ready again, as it
    /// was before Start was pressed. Escape presses it (IsCancel in the view).
    /// </summary>
    public RelayCommand NotNowCommand =>
        _notNowCommand ??= new RelayCommand(LeaveRunningAppsQuestion);

    private void LeaveRunningAppsQuestion()
    {
        if (!RunningAppsPanelVisible) return;

        Log.Info($"pre-sprint: not now, with {RunningBlockedApps.Count} blocked app(s) open");
        RunningAppsPanelVisible = false;
        RunningBlockedApps.Clear();
        Raise(nameof(RunningAppsTitle));
        Raise(nameof(RunningAppsSummary));

        // Nothing of the start that was asked about carries over: the next
        // press of Start asks again, and announces itself as a sprint begun by
        // hand. What a template filled in (length, shield, its break) stays,
        // because Today still shows it.
        _runningAppsAnswered = false;
        _startingAnnouncedName = null;
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>
    /// Set while the panel's answer is being acted on, so StartSprint knows not
    /// to put the panel straight back up.
    /// </summary>
    private bool _runningAppsAnswered;

    private void DismissRunningApps(bool closeThem)
    {
        if (!RunningAppsPanelVisible) return;

        RunningAppsPanelVisible = false;
        _runningAppsAnswered = true;
        Log.Info(closeThem
            ? $"pre-sprint: closing {RunningBlockedApps.Count} blocked app(s) first"
            : $"pre-sprint: starting with {RunningBlockedApps.Count} blocked app(s) open");

        // "Close them now" is not a separate closing path: starting the sprint
        // is what closes them, and it does it the same way as always — warning
        // first, grace period, then force. The difference the customer asked
        // for is that they said yes to it.
        //
        // "Start anyway" at Soft genuinely leaves them alone; at Firm the
        // shield still closes them, which is what the shield is for, and the
        // panel has just told them so.
        StartSprint();
    }

    private void StartSprint()
    {
        // The terms gate covers the page, but a covered button can still be
        // invoked by automation or a stray keyboard shortcut. Nothing may start
        // before the terms are accepted (legal checklist 2.3).
        if (_main.TermsGateVisible)
        {
            Log.Info("sprint refused: the terms have not been accepted");
            return;
        }

        // Same reasoning for the first-run wizard: it also covers the page,
        // but Space (or the tray) must not be able to reach through it and
        // start a sprint the wizard hasn't gotten to yet.
        if (_main.FirstRun.IsVisible)
        {
            Log.Info("sprint refused: the first-run wizard is still showing");
            return;
        }

        if (!CanStart()) return;

        // The lock screen covers this button once the trial ends, but the tray
        // menu and keyboard can still reach it.
        if (_main.IsLocked)
        {
            _main.Toast("Your free trial has ended. Buy Basalt to start a sprint.");
            return;
        }

        // Say what is about to be closed while there is still time to save
        // (F7, roadmap 1.8). Asked once per press: answering it calls back in
        // here, and a second panel would be a loop.
        //
        // Mid-cycle the question counts as answered (overhaul item 7b): that
        // sprint was promised when the cycle began, and waiting on an answer
        // in a window nobody may be looking at left nothing enforced. An open
        // blocked app is then warned and closed as one opened mid-sprint is.
        if (!_cycle.AsksAboutOpenApps) _runningAppsAnswered = true;
        if (!_runningAppsAnswered)
        {
            var open = _main.Blocker.RunningBlockedApps(S);
            if (open.Count > 0)
            {
                RunningBlockedApps.Clear();
                foreach (var app in open) RunningBlockedApps.Add(app);
                Raise(nameof(RunningAppsTitle));
                Raise(nameof(RunningAppsSummary));
                Raise(nameof(RunningAppsExplanation));
                RunningAppsPanelVisible = true;
                Log.Info($"pre-sprint: {open.Count} blocked app(s) already open");
                return;
            }
        }
        _runningAppsAnswered = false;
        RunningAppsPanelVisible = false;

        // In a cycle the next sprint starts by itself and takes the last
        // sprint's card away. Whatever was being typed in "What moved?" is
        // kept with that sprint first, and saved with this one below.
        KeepTypedNote();

        // A break on offer is over the moment a sprint starts, and a break still
        // running is cut short rather than left counting down behind the sprint.
        EndBreak(notify: false);

        // F5: the chooser only starts a cycle; a sprint inside one keeps the
        // cycle it is already part of.
        _cycle = _cycle.OnSprintStarted(CycleSprints);
        Raise(nameof(CycleProgressText));
        Raise(nameof(CycleProgressVisible));

        // F6: a run begun from a template takes every break at the template's
        // length, including the one offered after its last sprint; a run begun
        // any other way (Start, Space, the tray) takes Settings' lengths. A
        // later sprint of the same cycle keeps what the run began with.
        if (_cycle.SprintsDone == 0) _templateBreakMinutes = _startingTemplateBreak;
        _startingTemplateBreak = null;
        var announcedName = _startingAnnouncedName;
        _startingAnnouncedName = null;

        // Read together: the clock for showing and saving, the monotonic
        // count for timing.
        var now = DateTime.UtcNow;
        var clock = SprintClock.Started(now, CycleState.SprintLength(SelectedMinutes), MonotonicMs);
        var intention = (IntentionText ?? "").Trim();
        _current = new FocusSession
        {
            StartedUtc = now,
            PlannedMinutes = SelectedMinutes,
            Shield = SelectedShield,
            MomentumAtStart = S.MomentumScore,
            Intention = intention,
        };

        // Saved before enforcement begins, so a crash one second in still
        // leaves a sprint to resume.
        S.ActiveSprint = new RunningSprint
        {
            StartedUtc = now,
            PlannedMinutes = SelectedMinutes,
            Shield = SelectedShield,
            LastSeenUtc = now,
            WatchedMinutes = 0,
            MomentumAtStart = S.MomentumScore,
            Intention = intention,

            // The blocklist this sprint enforces, written down rather than
            // inferred later (F9). F6's templates will set it before starting.
            ActiveProfileId = S.ActiveProfile.Id,

            CycleSprintsPlanned = _cycle.SprintsPlanned,
            CycleSprintsDone = _cycle.SprintsDone,
            TemplateBreakMinutes = _templateBreakMinutes,
        };
        _main.SaveSettings();

        BeginRunning(RingCaption.Engaged(SelectedShield, S.ActiveProfile.Apps.Count), clock);
        Log.Info($"sprint started: {SelectedMinutes}m at shield {SelectedShield}, "
                 + $"blocklist \"{S.ActiveProfile.Name}\"");

        // F6: a schedule that starts without asking says so by name, and that
        // notice stands in for this one, so one start sends one notification.
        // With the scheduled-sprint switch off, this one still comes.
        var announced = announcedName is not null
            && _main.Notify(NotificationKind.ScheduledSprint, $"{announcedName} started",
                            $"{SelectedMinutes} minutes at {SelectedShield}.");
        if (!announced)
            _main.Notify(NotificationKind.SprintStarted, "Sprint started",
                $"{SelectedShield} shield on for {SelectedMinutes} minutes.");
    }

    private void BeginRunning(string stateText, SprintClock clock)
    {
        _clock = clock;
        _endsAtUtc = clock.EndsUtc;
        _lastHeartbeatUtc = SprintNow;
        _blocksThisSprint = 0;
        _closedThisSprint = 0;
        _nudgesThisSprint = 0;
        _stoppedThisSprint.Clear();
        _endingSoonNotified = false;
        IsRunning = true;
        _sprintOptionsOpen = false;
        RaiseSprintOptions();
        SessionStateText = stateText;
        SprintDetailsOpen = false;
        Raise(nameof(SprintBlocksText));
        Raise(nameof(SprintDetailsShieldText));
        Raise(nameof(SprintDetailsStartedText));
        Raise(nameof(SprintDetailsBlocklistText));
        JournalPromptVisible = false;
        // F14: the last sprint's milestone card goes with its summary card,
        // rather than staying up through the next sprint. It stays on History.
        MilestoneNoticeVisible = false;
        IntentionDisplayText = string.IsNullOrWhiteSpace(_current!.Intention) ? "" : _current.Intention;
        IntentionDisplayVisible = IntentionDisplayText.Length > 0;

        // A schedule's card is for a sprint not yet running; once one is, its
        // start would be refused anyway (F6).
        HideHeadsUp();

        _main.Blocker.BeginEnforcing(_current.Shield);
        _main.OnSprintStateChanged();

        OnTick();
        StartClock();
    }

    /// <summary>How often a running sprint re-saves that Basalt is still watching it.</summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// The most one heartbeat may add to a sprint's watched time. A
    /// DispatcherTimer does not tick while the machine is suspended, so a gap
    /// far longer than the interval is time nothing was enforced for.
    ///
    /// The cap is also all that tells sleep apart, so it can't tell sleep from
    /// an awake Basalt whose UI thread stalled (#319), and it isn't meant
    /// to. Since the clock runs at Normal priority, input and rendering can't
    /// hold it back; a gap this long means the UI thread was hung. The
    /// blocker's events wait on a hung thread too (they reach it through
    /// Dispatcher.Invoke, and at Soft every sweep raises one), so that time is
    /// not counted as watched either.
    /// </summary>
    public static readonly TimeSpan WatchedStretchCap = HeartbeatInterval * 2;

    private DateTime _lastHeartbeatUtc;

    /// <summary>"5 minutes left" fires once per sprint, not once a second.</summary>
    private bool _endingSoonNotified;

    /// <summary>
    /// Pick up a sprint that was running when Basalt last closed (F3).
    ///
    /// Called once at startup. With time left, the sprint carries on with its
    /// shield, so a Sealed blocklist stays locked. If the time ran out while
    /// Basalt was closed, it is recorded as finished or interrupted
    /// according to <see cref="RunningSprint.Decide"/>.
    /// </summary>
    public void ResumeInterruptedSprint(DateTime? nowUtc = null)
    {
        var saved = S.ActiveSprint;
        if (saved is null || IsRunning)
        {
            // No sprint to pick up: a break might still be running (F5).
            if (saved is null) ResumeInterruptedBreak(nowUtc);
            return;
        }

        var now = nowUtc ?? DateTime.UtcNow;
        var decision = saved.Decide(now);
        Log.Info($"found a saved sprint from {saved.StartedUtc:u} ({saved.PlannedMinutes}m, {saved.Shield}): {decision}");

        switch (decision)
        {
            case SprintResume.Resume:
                _current = new FocusSession
                {
                    StartedUtc = saved.StartedUtc,
                    PlannedMinutes = saved.PlannedMinutes,
                    Shield = saved.Shield,
                    MomentumAtStart = saved.MomentumAtStart,
                    Intention = saved.Intention,
                };
                _selectedMinutes = saved.PlannedMinutes;
                _selectedShield = saved.Shield;
                if (!SprintLengths.Contains(saved.PlannedMinutes))
                {
                    // A custom-length sprint comes back in custom mode, so the
                    // controls match the sprint that is actually running.
                    _isCustomSelected = true;
                    _customMinutes = saved.PlannedMinutes;
                    _customMinutesText = saved.PlannedMinutes.ToString();
                    Raise(nameof(IsCustomSelected));
                    Raise(nameof(CustomInputVisible));
                    Raise(nameof(CustomMinutesText));
                }
                Raise(nameof(SelectedMinutes));
                Raise(nameof(PresetMinutes));
                Raise(nameof(CycleDescription));
                Raise(nameof(SelectedShield));
                Raise(nameof(ShieldDescription));
                Raise(nameof(ShieldBestFor));

                // A sprint resumes on the blocklist it started with (F9).
                // Otherwise a Sealed sprint could come back enforcing a profile
                // swapped in while Basalt was closed, which is the lock
                // undone by a restart.
                if (S.SetActiveProfile(saved.ActiveProfileId))
                {
                    _main.BlockedApps.ReloadActiveProfile();
                    Log.Info($"resumed sprint restored its blocklist: \"{S.ActiveProfile.Name}\"");
                }

                // The cycle comes back with the sprint, so "Sprint 2 of 3" is
                // still true and the run finishes itself (F5).
                _cycle = new CycleState(CyclePhase.Sprint, saved.CycleSprintsPlanned,
                                        saved.CycleSprintsDone);
                _cycleSprints = saved.CycleSprintsPlanned;
                Raise(nameof(CycleSprints));
                Raise(nameof(CycleProgressText));
                Raise(nameof(CycleProgressVisible));

                // And its template's break length, if it was begun from one (F6).
                _templateBreakMinutes = saved.TemplateBreakMinutes;

                // A sprint saved by a build without WatchedMinutes (1.0.8 and
                // earlier) takes its watched time from the old estimate first,
                // while LastSeenUtc still says when it was last seen. Otherwise
                // the count would restart at zero here and the half-watched
                // rule would call a sprint watched all along interrupted.
                saved.WatchedMinutes ??= saved.WatchedSoFar;

                // The count the sprint was timed on did not survive the
                // restart, so the PC's clock says how far in it is, never less
                // than the time already watched (SprintClock.Resumed).
                var resumedAt = MonotonicMs;
                var resumedClock = SprintClock.Resumed(saved.StartedUtc,
                    CycleState.SprintLength(saved.PlannedMinutes),
                    TimeSpan.FromMinutes(saved.WatchedSoFar), now, resumedAt);

                // LastSeenUtc moves up, but the gap it spans is deliberately
                // not added to WatchedMinutes: Basalt was closed for it.
                saved.LastSeenUtc = resumedClock.Now(resumedAt);
                // A sprint and a break cannot both be running; the sprint wins.
                S.ActiveBreak = null;
                _main.SaveSettings();

                var left = (int)Math.Ceiling(resumedClock.Remaining(resumedAt).TotalMinutes);
                BeginRunning(RingCaption.Resumed(saved.Shield, S.ActiveProfile.Apps.Count), resumedClock);
                _main.Toast($"Sprint resumed — {left} minute{(left == 1 ? "" : "s")} left.");
                break;

            case SprintResume.RecordCompleted:
            case SprintResume.RecordInterrupted:
                var completed = decision == SprintResume.RecordCompleted;
                var session = new FocusSession
                {
                    StartedUtc = saved.StartedUtc,
                    // An interrupted sprint ends where watching stopped, so its
                    // ActualMinutes (the minutes goal, History, the heatmap) is
                    // time actually enforced, not the whole planned length. A
                    // completed one ends at EndsUtc: its time is already up.
                    EndedUtc = RunningSprint.RecordedEnd(saved.StartedUtc, saved.EndsUtc,
                        saved.WatchedSoFar, now, completed, interrupted: !completed),
                    PlannedMinutes = saved.PlannedMinutes,
                    Shield = saved.Shield,
                    MomentumAtStart = saved.MomentumAtStart,
                    Intention = saved.Intention,
                    Completed = completed,
                    Interrupted = !completed,
                    // TurnedBack stays 0: that count lived in memory, in the
                    // Basalt that was closed.
                };
                // Added first, for the same reason as in EndSprint: the goal
                // rules count S.Sessions. And skipped under --short-sprints for
                // the same reason too, so there is no path at all by which that
                // flag can hand out credit.
                if (CycleState.SprintCountsAsProgress)
                {
                    S.Sessions.Add(session);
                    if (completed) ApplyMomentum(completed: true, session);
                }

                // The long-break run follows the same rule as a sprint ended in
                // front of you: a finish adds to it, anything else clears it.
                // No break is offered here — it ended while nobody was there.
                S.CompletedSprintsInARow = completed ? S.CompletedSprintsInARow + 1 : 0;
                _cycle = CycleState.Nothing;

                S.ActiveSprint = null;
                _main.SaveSettings();
                RefreshStats();

                ShowIdleStatus(completed ? RingCaption.FinishedWhileClosed : RingCaption.Interrupted);
                _main.Toast(completed
                    ? "Your last sprint finished while Basalt was closed."
                    : "Your last sprint was interrupted — Basalt wasn't running for most of it.");
                _main.Notify(
                    completed ? NotificationKind.SprintComplete : NotificationKind.SprintInterrupted,
                    completed ? "Sprint complete" : "Sprint interrupted",
                    completed
                        ? $"{session.PlannedMinutes} minutes finished while Basalt was closed."
                        : "Basalt wasn't running for most of it, so nothing was enforced.");
                break;

            default:
                S.ActiveSprint = null;
                _main.SaveSettings();
                break;
        }
    }

    private void OnTick()
    {
        // The one timer runs both clocks; a break has no shield, no heartbeat
        // and no end flow, so it takes the short path (F5).
        if (IsOnBreak)
        {
            OnBreakTick();
            return;
        }

        // #301: with neither clock running, the timer only keeps a waiting
        // break offer current — the sleep window can open or close under it —
        // and stops itself once nothing is on offer.
        if (!IsRunning)
        {
            if (BreakOfferVisible) Raise(nameof(BreakPanelText));
            else _tick.Stop();
            return;
        }

        // The sprint's own now, not the PC's clock (overhaul item 8): time
        // asleep still counts, a changed clock does not.
        var now = SprintNow;
        var remaining = _endsAtUtc - now;
        if (remaining <= TimeSpan.Zero)
        {
            // Time being up is not the same as the sprint having happened
            // (#203). A DispatcherTimer doesn't tick while the PC sleeps, so the
            // first tick after waking lands here with the whole nap behind it.
            // (Winding the clock forward used to land here too; the sprint's
            // clock no longer follows it.) Judge it the way F3 judges
            // a sprint that ran out while Basalt was closed: finished only
            // if Basalt was watching for at least half of it. The final
            // stretch goes through the same cap as every heartbeat, which is
            // what stops the gap itself from counting as watched.
            if (S.ActiveSprint is { } saved && CycleState.SprintCountsAsProgress)
            {
                saved.NoteStillWatching(now < saved.EndsUtc ? now : saved.EndsUtc, WatchedStretchCap);
                if (saved.Decide(now) == SprintResume.RecordInterrupted)
                {
                    EndSprint(completed: false, interrupted: true);
                    return;
                }
            }

            EndSprint(completed: true);
            return;
        }

        Raise(nameof(EndButtonLabel));
        UpdateEndPanel();

        if (S.ActiveSprint is not null && now - _lastHeartbeatUtc >= HeartbeatInterval)
        {
            _lastHeartbeatUtc = now;
            // Adds the stretch just watched as well as moving LastSeenUtc, so
            // F3's "running for at least half of it" measures time Basalt
            // was actually up rather than the span between two timestamps.
            S.ActiveSprint.NoteStillWatching(now, WatchedStretchCap);
            _main.SaveSettings();
        }

        // "5 minutes left", once, and never on a sprint barely longer than that.
        if (!_endingSoonNotified
            && remaining <= NotificationPolicy.EndingSoon
            && !NotificationPolicy.TooShortForEndingSoon(_current?.PlannedMinutes ?? SelectedMinutes))
        {
            _endingSoonNotified = true;
            // Asked about the moment the time is up, which is what the line
            // promises: inside the sleep window only the sprint's shield comes
            // down (#304).
            _main.Notify(NotificationKind.FiveMinutesLeft, "5 minutes left",
                BreakCopy.EndingSoon(AppBlockerService.IsWithinSleepWindow(S, EndsAtUtc.ToLocalTime()),
                    TimeText.Time(S.SleepBlockEndTime)));
        }

        // "until 10:19 PM" follows the PC's clock if it is changed mid-sprint.
        RingEndsText = TodayCopy.Until(EndsAtUtc.ToLocalTime());

        Remaining = remaining;
        RemainingText = remaining.TotalHours >= 1
            ? $"{(int)remaining.TotalHours}:{remaining.Minutes:00}:{remaining.Seconds:00}"
            : $"{(int)remaining.TotalMinutes:00}:{remaining.Seconds:00}";

        var total = CycleState.SprintLength(_current?.PlannedMinutes ?? SelectedMinutes).TotalSeconds;
        Progress = total <= 0 ? 0 : Math.Clamp(1 - remaining.TotalSeconds / total, 0, 1);
    }

    /// <summary>How far past its due time a tick may fire before it is logged (#319).</summary>
    public static readonly TimeSpan LateTickThreshold = TimeSpan.FromSeconds(5);

    /// <summary>
    /// When the clock's next tick is due, on <see cref="Environment.TickCount64"/>:
    /// the monotonic count the timer itself runs on, which a clock step doesn't
    /// move. Sleep does, so the first tick after waking is logged late.
    /// </summary>
    private long _tickDueMs;

    /// <summary>Starts the clock, noting when its first tick is due.</summary>
    private void StartClock()
    {
        _tickDueMs = Environment.TickCount64 + (long)_tick.Interval.TotalMilliseconds;
        _tick.Start();
    }

    /// <summary>
    /// The clock's tick. One log line when it fires more than
    /// <see cref="LateTickThreshold"/> after it was due, so a starved or hung
    /// UI thread shows in the log (#319, as #316 did for the scheduler);
    /// nothing otherwise.
    /// </summary>
    private void OnTimerTick()
    {
        var late = TimeSpan.FromMilliseconds(Environment.TickCount64 - _tickDueMs);
        if (late > LateTickThreshold) Log.Info($"sprint tick {(long)late.TotalSeconds} s late");

        OnTick();

        // The timer counts its next interval from the end of this handler.
        _tickDueMs = Environment.TickCount64 + (long)_tick.Interval.TotalMilliseconds;
    }

    /// <param name="interrupted">
    /// The time ran out but Basalt wasn't watching for most of it (#203):
    /// the PC slept, the clock jumped, or Basalt was closed for most of a
    /// sprint it later resumed. Recorded exactly as F3 records the same thing on
    /// startup — neither finished nor given up, so no momentum either way, no
    /// break and no summary card — and only the minutes actually watched count
    /// towards the day.
    /// </param>
    private void EndSprint(bool completed, bool interrupted = false)
    {
        if (!IsRunning || _current is null) return;

        _tick.Stop();
        CloseEndPanel(keepGoing: false);
        IsRunning = false;

        // An interrupted sprint "ends" where Basalt stopped watching it, and
        // any other end no later than planned, so ActualMinutes — what the
        // minutes goal and the focus tiles add up — is the time the shield was
        // actually up, not the hours asleep (#203, #300). An End click handled
        // after waking, before the first tick, is capped the same way but is
        // still recorded as ended early below, momentum and all.
        _current.EndedUtc = RunningSprint.RecordedEnd(
            _current.StartedUtc, _endsAtUtc, S.ActiveSprint?.WatchedSoFar ?? 0,
            SprintNow, completed, interrupted);
        _clock = null;
        _current.Completed = completed;
        _current.Interrupted = interrupted;
        _current.BlocksEnforced = _blocksThisSprint;
        _current.AppsClosed = _closedThisSprint;
        _current.NudgesSent = _nudgesThisSprint;
        // 1.0.10. Read here, before any branch, so a finished, ended-early and
        // interrupted sprint all keep it; and before StopEnforcing and
        // OnSprintStateChanged below, because the latter resets the Soft
        // policy that holds the count. The count lives in memory only, so a
        // sprint resumed after a restart starts again from 0 (BeginRunning
        // resets it too); that is accepted, and it can only under-count.
        _current.TurnedBack = _main.SoftTurnedBackThisSprint;

        _main.Blocker.StopEnforcing();

        // Recorded before the momentum and goal rules are asked about it. They
        // read S.Sessions, so a sprint added afterwards was invisible to them:
        // "Daily goal met" fired on the next sprint instead of this one, and on
        // the day's last sprint never fired at all.
        //
        // Both are skipped under --short-sprints, which is what keeps that
        // test-only flag from being a cheat code: a five-second sprint claiming
        // to be ninety minutes would otherwise take ninety minutes' momentum, a
        // streak day and a goal's worth of progress. Under the flag it records
        // nothing and moves nothing, exactly as a sprint cancelled inside the
        // grace period does — see CycleState.SprintCountsAsProgress.
        if (CycleState.SprintCountsAsProgress)
        {
            S.Sessions.Add(_current);
            // Interrupted moves momentum neither way, as on F3's startup path.
            if (!interrupted) ApplyMomentum(completed, _current);
        }

        // F5: the cycle moves on, and the run of completed sprints that earns a
        // long break grows or resets. Neither is momentum, a streak or a goal —
        // those are ApplyMomentum's business and a break never reaches them.
        // An interrupted sprint clears the cycle, as F3's startup path does:
        // nobody was there to carry it on.
        if (completed)
        {
            S.CompletedSprintsInARow++;
            _cycle = _cycle.OnSprintCompleted();
        }
        else
        {
            S.CompletedSprintsInARow = 0;
            _cycle = interrupted ? CycleState.Nothing : _cycle.OnSprintAbandoned();
            // OfferBreakIfEarned normally announces the cycle's new state, and
            // an interrupted sprint skips it, so say here that "Sprint 2 of 3"
            // is gone.
            Raise(nameof(CycleProgressText));
            Raise(nameof(CycleProgressVisible));
        }

        S.ActiveSprint = null;

        // F14: after the sprint is counted, so a milestone this sprint reached
        // (its streak day, its tenth hour) is recorded in the same save.
        ShowNewMilestones(Milestones.Record(S, DateTime.UtcNow));
        _main.SaveSettings();

        // Before the card, not after it. The card shows the streak, and since
        // F15 the only thing that advances CurrentStreak is DailyGoal.Settle,
        // which runs in here. Built the other way round, the first sprint of a
        // streak was filled in while the streak was still zero, so the line was
        // collapsed and "Day 1" never appeared to the person who had just
        // earned it.
        RefreshStats();

        ShowIdleStatus(completed ? RingCaption.Complete
            : interrupted ? RingCaption.Interrupted
            : RingCaption.EndedEarly);
        // No card or "what moved?" for an interrupted sprint: there is nothing
        // to sum up, and F3's startup path doesn't show one either.
        if (!interrupted)
        {
            UpdateSummaryCard(completed, _current);
            JournalPromptVisible = true;
        }
        JournalText = "";
        IntentionDisplayText = "";
        IntentionDisplayVisible = false;
        IntentionText = "";
        Raise(nameof(JournalPromptTitle));
        Progress = completed ? 1 : Progress;
        UpdateIdleDisplay();
        _main.OnSprintStateChanged();

        Log.Info($"sprint ended: completed={completed} interrupted={interrupted} momentum={S.MomentumScore:0.0}");

        if (completed)
        {
            _main.Notify(NotificationKind.SprintComplete, "Sprint complete",
                ShellCopy.SprintComplete(_current.PlannedMinutes, S.MomentumScore),
                NotificationAction.OpenJournal);
        }
        else if (interrupted)
        {
            _main.Toast("Sprint interrupted — Basalt wasn't watching for most of it.");
            _main.Notify(NotificationKind.SprintInterrupted, "Sprint interrupted",
                "The PC was asleep or Basalt was closed for most of it, so it doesn't count as finished.");
        }

        if (!interrupted) OfferBreakIfEarned(completed);
    }

    /// <summary>
    /// The break offer that follows a sprint (F5).
    ///
    /// Only a completed sprint earns one: ending early is F2's territory, and a
    /// break for stopping would pay for the thing the shields exist to make
    /// harder. In a cycle with a sprint still to come the break starts by
    /// itself, which is what "sprint → break → sprint, automatically" means.
    /// </summary>
    private void OfferBreakIfEarned(bool completed)
    {
        Raise(nameof(CycleProgressText));
        Raise(nameof(CycleProgressVisible));
        RefreshBreakOffer();

        if (CycleState.OffersBreak(completed))
        {
            BreakOfferVisible = true;
            if (_cycle.StartsNextSprint) StartBreak();
            // The offer can wait on screen for hours, and the sleep window can
            // open meanwhile: keep ticking so its text follows (#301).
            else StartClock();
        }
        else
        {
            BreakOfferVisible = false;
        }

        // BreakOfferVisible/IsOnBreak flip from a timer tick, not a user input
        // event, so CommandManager's automatic requery (mouse/keyboard/focus)
        // never runs and Start/Skip break stay reported disabled until some
        // unrelated input happens to trigger one (see BlockedAppsViewModel's
        // own note on this). Ask for the requery explicitly.
        CommandManager.InvalidateRequerySuggested();

        if (_cycle.CycleFinished)
        {
            var ran = _cycle.SprintsPlanned;
            _cycle = _cycle.OnCycleFinished();
            Raise(nameof(CycleProgressText));
            Raise(nameof(CycleProgressVisible));
            _main.Toast($"Cycle done — {ran} sprints.");
        }
    }

    /// <summary>
    /// Puts the milestones a sprint just earned on the card, and marks them
    /// shown so they are never put on it again. Nothing happens for a sprint
    /// that earned none.
    /// </summary>
    private void ShowNewMilestones(IReadOnlyList<MilestoneRecord> fresh)
    {
        if (fresh.Count == 0) return;

        MilestoneNoticeText = string.Join("\n", fresh.Select(r =>
        {
            var kind = Enum.Parse<MilestoneKind>(r.Id);
            return $"{Milestones.Title(kind)}. {Milestones.Sentence(kind)}";
        }));
        MilestoneNoticeVisible = true;

        foreach (var record in fresh) record.Shown = true;
    }

    /// <summary>Fills the post-sprint card (F12) with what just happened.</summary>
    private void UpdateSummaryCard(bool completed, FocusSession session)
    {
        // Rounded once, so the title and the line can't disagree, and a small
        // loss never prints as "momentum −0".
        var delta = (int)Math.Round(S.MomentumScore - session.MomentumAtStart);

        SummaryTitle = completed
            ? "Sprint complete"
            : delta < 0
                ? $"Ended early, momentum −{Math.Abs(delta)}. It'll recover."
                : "Ended early. It'll recover.";
        SummaryTitleVisible = !completed;
        SummaryMinutesText = TodayCopy.MinutesFocused((int)Math.Round(session.ActualMinutes));
        SummaryFactsText = TodayCopy.ResultFacts(session.Shield, session.StartedUtc.ToLocalTime(),
            (session.EndedUtc ?? DateTime.UtcNow).ToLocalTime());
        SummaryBlocks = session.BlocksEnforced;
        SummaryChange = delta.ToString("+0;-0;0");
        SummaryDistractionsText = TodayCopy.Distractions(session.AppsClosed, session.NudgesSent, session.BlocksEnforced);
        // #431: the Momentum card shows today's change, not this one sprint's:
        // "Up 6 today, from 186", from where today's first sprint began.
        var firstToday = S.Sessions.FirstOrDefault(s => s.StartedUtc.ToLocalTime().Date == DateTime.Now.Date) ?? session;
        var todayFrom = (int)Math.Round(firstToday.MomentumAtStart);
        var todayDelta = (int)Math.Round(S.MomentumScore) - todayFrom;
        SummaryMomentumText = TodayCopy.MomentumChange(todayDelta, todayFrom);
        SummaryMomentumUp = todayDelta > 0;
        SummaryStreakVisible = S.CurrentStreak > 0;
        SummaryStreakText = TodayCopy.StreakDay(S.CurrentStreak);

        var intention = session.Intention?.Trim() ?? "";
        SummaryIntentionText = intention.Length == 0 ? "" : $"You planned: {intention}";
        SummaryIntentionVisible = intention.Length > 0;

        // Above zero only at Soft, the one shield with the notice that counts it.
        SummaryTurnedBackText = HistoryStats.TurnedBackText(session.TurnedBack);
        SummaryTurnedBackVisible = session.TurnedBack > 0;

        // #349: which apps, not just how many, so "it silently stopped
        // blocking" can't happen without the card showing it. In memory only.
        SummaryStoppedTitle = _stoppedThisSprint.Title;
        SummaryStoppedText = _stoppedThisSprint.Text;
        SummaryStoppedVisible = _stoppedThisSprint.Any;
    }

    /// <summary>
    /// Momentum compounds on completion and decays — not resets — on an
    /// abandoned sprint. A single bad afternoon shouldn't erase a month.
    /// </summary>
    private void ApplyMomentum(bool completed, FocusSession session)
    {
        var today = DateTime.Now.Date;

        if (completed)
        {
            var weight = Math.Clamp(session.PlannedMinutes / 25.0, 0.5, 3.0);
            S.MomentumScore = Math.Round(S.MomentumScore + 10 * weight, 1);

            // The streak is settled rather than nudged: with a daily goal, the
            // day counts when the goal is met, not on its first sprint, and a
            // missed day has to break the streak even though no sprint ran to
            // notice (F15). With no goal set this lands on the old behaviour.
            if (DailyGoal.NoteProgress(S, today) && DailyGoal.IsSet(S))
                _main.Toast("Daily goal met.");

            S.LastSessionDayLocal = today;
        }
        else
        {
            S.MomentumScore = EndSprintPolicy.MomentumAfterEndingEarly(S.MomentumScore, session.Shield);
        }
    }

    /// <summary>
    /// The summary card is about to close by itself (overhaul item 7b). A
    /// note that was being typed goes to the sprint the card is about, the
    /// same one Save note writes to; the caller saves settings.
    /// </summary>
    private void KeepTypedNote()
    {
        if (JournalNote.KeptWhenTheCardCloses(JournalPromptVisible, JournalText) is not { } note) return;
        if (S.Sessions.LastOrDefault() is not { } last) return;

        last.Journal = note;
        JournalText = "";
        Log.Info("a note being typed was kept as the next sprint started");
        _main.Toast(JournalNote.KeptToast);
    }

    private void SaveJournal()
    {
        var last = S.Sessions.LastOrDefault();
        if (last is not null) last.Journal = (JournalText ?? "").Trim();
        _main.SaveSettings();
        JournalPromptVisible = false;
        _main.Toast("Logged.");

        // The summary card just closed. If the trial ran out while it was on
        // screen, this is the first moment the lock is allowed to appear (F20)
        // — check now rather than waiting up to a minute for the access timer.
        _main.RefreshAccess();
    }

    public void UpdateIdleDisplay()
    {
        if (IsRunning || IsOnBreak) return;
        RemainingText = $"{SelectedMinutes:00}:00";
        Progress = 0;
        RefreshClockLines();
    }

    /// <summary>
    /// Counts one enforcement against the running sprint, and against
    /// <paramref name="name"/> on the summary card's list (#349).
    /// </summary>
    public void RecordBlock(bool terminated, string name)
    {
        if (!IsRunning) return;
        _blocksThisSprint++;
        if (terminated) _closedThisSprint++;
        else _nudgesThisSprint++;
        _stoppedThisSprint.Record(name, terminated);
        Raise(nameof(SprintBlocksText));
    }

    /// <summary>
    /// A blocked app that is still running after the shield tried to close it
    /// (overhaul item 5): takes back the "closed" it was counted as.
    /// </summary>
    public void RecordCouldNotClose(string name)
    {
        if (!IsRunning) return;
        if (_stoppedThisSprint.RecordCouldNotClose(name) && _closedThisSprint > 0) _closedThisSprint--;
    }

    private bool _progressExpanded;
    public bool ProgressExpanded
    {
        get => _progressExpanded;
        set => Set(ref _progressExpanded, value);
    }

    public string TodayDate => _statsDay.ToString("dddd, MMMM d");

    /// <summary>The local day the stats on Today were last worked out for.</summary>
    private DateTime _statsDay;

    /// <summary>
    /// Works the stats out again once the local day has turned over (#290).
    /// Run on every scheduler tick: left open on Today across midnight,
    /// nothing else refreshes them, because re-selecting Today is no change
    /// of page, so yesterday's totals, goal and streak stayed up.
    /// </summary>
    public void RefreshStatsOnNewDay(DateTime nowUtc)
    {
        if (nowUtc.ToLocalTime().Date == _statsDay) return;
        _main.Schedule.RefreshWeek();
        RefreshStats();
    }

    public void RefreshStats()
    {
        var today = DateTime.Now.Date;
        _statsDay = today;
        Raise(nameof(TodayDate));
        var todays = S.Sessions.Where(s => s.StartedUtc.ToLocalTime().Date == today).ToList();

        SessionsToday = todays.Count(s => s.Completed);
        FocusMinutesToday = (int)Math.Round(todays.Sum(s => s.ActualMinutes));

        // Today's blocks, not every block this install has ever made — that
        // lifetime total was being shown under a "TODAY" heading.
        BlocksToday = S.BlocksTodayCurrent;

        // Catches the day rolling over while the app is open, and the first
        // refresh after launch — the two moments a missed day becomes visible
        // without a sprint to trigger it (F15). Only writes on the rare pass
        // that actually moves the streak.
        if (DailyGoal.Settle(S, today) && _settledOnce) _main.SaveSettings();
        _settledOnce = true;

        MomentumText = S.MomentumScore.ToString("0");
        StreakText = TodayCopy.Streak(S.CurrentStreak);
        TodayFactsText = TodayCopy.TodayFacts(SessionsToday, FocusMinutesToday);
        RefreshTrend(today);
        RefreshGoal(today);
        Raise(nameof(SealedRestartHintVisible));
        // A sprint just ended early lengthens the wait this line states.
        Raise(nameof(SealedCostVisible));
        Raise(nameof(SealedCostText));
        Raise(nameof(SoftHardKillHintVisible));
    }

    /// <summary>Updates the daily goal bar, or hides it when no goal is set.</summary>
    private void RefreshGoal(DateTime today)
    {
        GoalVisible = DailyGoal.IsSet(S);
        if (!GoalVisible)
        {
            GoalProgressText = "";
            GoalNoteText = "";
            GoalFraction = 0;
            GoalMetToday = false;
            return;
        }

        GoalProgressText = DailyGoal.ProgressText(S, today);
        GoalFraction = DailyGoal.Fraction(S, today);
        GoalMetToday = DailyGoal.MetOn(S, today);
        GoalNoteText = DailyGoal.IsSkipped(S, today) ? "Day off"
            : GoalMetToday ? "Goal met"
            : "";
    }

    /// <summary>Called when access changes (purchase, deactivation, trial ending).</summary>
    public void OnTierChanged()
    {
        Raise(nameof(SelectedShield));
        Raise(nameof(ShieldDescription));
        Raise(nameof(ShieldBestFor));
    }
}
