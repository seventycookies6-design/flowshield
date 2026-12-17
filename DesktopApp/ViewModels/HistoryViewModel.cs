using System.Collections.ObjectModel;
using FlowShield.Infrastructure;
using FlowShield.Models;

namespace FlowShield.ViewModels;

/// <summary>
/// One day of the focus heatmap, as the grid binds it (F16).
///
/// <see cref="Name"/> is what a screen reader reads out and what the tooltip
/// shows, because DESIGN_SYSTEM.md §7 says a heatmap must never rely on colour
/// alone: every cell states its own value.
/// </summary>
public class HeatCell
{
    public HeatCell(HistoryStats.Cell cell)
    {
        Step = cell.Step;
        IsFuture = cell.Future;
        var day = HistoryDates.Day(cell.Day, DateTime.Now);
        Name = cell.Future
            ? $"{day}: still to come"
            : $"{day}: " + (cell.Minutes == 1 ? "1 focus minute" : $"{cell.Minutes} focus minutes");
    }

    public int Step { get; }

    /// <summary>A day of this week that has not come yet: drawn faint and empty.</summary>
    public bool IsFuture { get; }

    public string Name { get; }
}

/// <summary>One sprint in the History list (F16, and F17's journal read-back).</summary>
public class HistoryRow
{
    /// <param name="isFirst">The newest sprint: the one row with no hairline above it.</param>
    public HistoryRow(FocusSession session, bool isFirst = false)
    {
        IsFirst = isFirst;
        var started = session.StartedUtc.ToLocalTime();
        Shield = session.Shield;

        // A comma, not a middle dot, between the two facts (#434); the day and
        // the time in the PC's own format (HistoryDates).
        WhenText = HistoryDates.DayTime(started, DateTime.Now);

        // Planned as well as actual, so "25 min planned, 12 min run" is visible
        // rather than looking like a sprint that was always meant to be short.
        var actual = (int)Math.Round(session.ActualMinutes);
        LengthText = actual == session.PlannedMinutes
            ? $"{actual} min"
            : $"{actual} of {session.PlannedMinutes} min";

        // JournalExport already names the outcomes, for the CSV and the Markdown
        // export. One spelling, in one place (§9's "ended early", never "failed").
        OutcomeText = JournalExport.Outcome(session);
        ShieldText = JournalExport.ShieldName(session.Shield);

        IntentionText = string.IsNullOrWhiteSpace(session.Intention)
            ? "" : $"Planned: {session.Intention.Trim()}";
        JournalText = (session.Journal ?? "").Trim();

        // The row's second line (#434): "12 of 25 min at Firm, ended early".
        SummaryText = $"{LengthText} at {ShieldText}, {OutcomeText}";

        AccessibleName = $"{WhenText}, {SummaryText}";
    }

    public bool IsFirst { get; }
    public ShieldLevel Shield { get; }
    public string WhenText { get; }
    public string LengthText { get; }
    public string ShieldText { get; }
    public string OutcomeText { get; }
    public string SummaryText { get; }
    public string IntentionText { get; }
    public string JournalText { get; }
    public string AccessibleName { get; }
}

/// <summary>One milestone in the History list (F14): its name, its sentence and the day it was earned.</summary>
public class MilestoneRow
{
    public MilestoneRow(MilestoneKind kind, DateTime earnedUtc)
    {
        TitleText = Milestones.Title(kind);
        SentenceText = Milestones.Sentence(kind);
        EarnedText = HistoryDates.Date(earnedUtc.ToLocalTime());
        AccessibleName = $"{TitleText}, earned {EarnedText}. {SentenceText}";
    }

    public string TitleText { get; }
    public string SentenceText { get; }
    public string EarnedText { get; }
    public string AccessibleName { get; }
}

/// <summary>
/// The History page (launch checklist F16, roadmap 3.1 and 3.6): this week's
/// figures, a five-week heatmap of focus minutes, and every sprint with its
/// intention and journal line — which is also F17's promised read-back.
///
/// It only ever reads. Every number comes from <see cref="AppSettings.Sessions"/>
/// through the pure <see cref="HistoryStats"/>, and nothing on this page writes
/// settings or sends anything anywhere: the page is a view of what Basalt
/// already stored on this PC.
/// </summary>
public class HistoryViewModel : ViewModelBase
{
    private readonly MainViewModel _main;

    public HistoryViewModel(MainViewModel main)
    {
        _main = main;
        ExportJournalCommand = new RelayCommand(() =>
        {
            // The export card itself lives on Settings, where its date range
            // belongs with the rest of the preferences; History is where you
            // realise you want it. Navigating keeps one export UI and every
            // AutomationId F17 shipped.
            _main.CurrentPage = AppPage.Settings;
        });
        PreviousWeekCommand = new RelayCommand(() => ShowWeek(_weeksBack + 1));
        NextWeekCommand = new RelayCommand(() => ShowWeek(_weeksBack - 1));
        ThisWeekCommand = new RelayCommand(() => ShowWeek(0));
        ShowEarlierCommand = new RelayCommand(ShowEarlierRows);
        // The empty page's one action: a new user has nothing to read here
        // yet, and the place a sprint starts is Today.
        GoToTodayCommand = new RelayCommand(() => _main.CurrentPage = AppPage.Today);
        Refresh();
    }

    private AppSettings S => _main.Settings;

    /// <summary>Today, from the empty state: where the first sprint is started.</summary>
    public RelayCommand GoToTodayCommand { get; }

    /// <summary>Settings → Export your journal, reached from here (F17).</summary>
    public RelayCommand ExportJournalCommand { get; }

    // ------------------------------------------------- how momentum works (F14)

    // Moved from Today's momentum card in the Today declutter (#147): Today
    // keeps the number and the 30-day line, and the rule behind them is read
    // here. Still folded by default, so the page leads with the figures.

    private bool _explainerVisible;
    /// <summary>Two-way since #434: the disclosure that shows the rule binds its IsChecked here.</summary>
    public bool ExplainerVisible
    {
        get => _explainerVisible;
        set
        {
            if (!Set(ref _explainerVisible, value)) return;
            Raise(nameof(ExplainerToggleText));
        }
    }

    public string ExplainerToggleText => ExplainerVisible ? "Hide" : "How momentum works";

    private RelayCommand? _toggleExplainerCommand;
    public RelayCommand ToggleExplainerCommand => _toggleExplainerCommand ??=
        new RelayCommand(() => ExplainerVisible = !ExplainerVisible);

    /// <summary>
    /// Today's "How momentum works" lands here with the rule already open and
    /// scrolled into view: at 768 px the week's figures and the heatmap fill
    /// the screen, and an open card below the fold read as a dead link (VM
    /// bench on #330). The view does the scrolling once it is showing.
    /// </summary>
    public void ShowExplainer()
    {
        ExplainerVisible = true;
        ExplainerScrollPending = true;
    }

    private bool _explainerScrollPending;
    /// <summary>Set by <see cref="ShowExplainer"/>; HistoryView scrolls to the card and clears it.</summary>
    public bool ExplainerScrollPending
    {
        get => _explainerScrollPending;
        set => Set(ref _explainerScrollPending, value);
    }

    /// <summary>The rule in plain words, straight from the model that applies it, a paragraph a line.</summary>
    public string MomentumExplanationText => string.Join("\n\n", MomentumTrend.Explanation);

    // ---------------------------------------------- this week, or an earlier one

    // Item 26: the week card can step back through every week since the first
    // sprint. It always opens on this week; the figures are HistoryStats'
    // for whichever week is chosen.

    private int _weeksBack;
    private int _weeksBackLimit;

    /// <summary>One week earlier. Stops at the week of the first sprint.</summary>
    public RelayCommand PreviousWeekCommand { get; }

    /// <summary>One week later. Stops at this week.</summary>
    public RelayCommand NextWeekCommand { get; }

    /// <summary>Straight back to this week from any earlier one.</summary>
    public RelayCommand ThisWeekCommand { get; }

    private string _weekTitleText = "This week";
    public record FocusDay(string Label, string Minutes, double Height, bool Peak, string Description);
    public IReadOnlyList<FocusDay> FocusDays { get; private set; } = [];

    /// <summary>"This week", "Last week", "3 weeks ago".</summary>
    public string WeekTitleText { get => _weekTitleText; private set => Set(ref _weekTitleText, value); }

    private bool _canShowPreviousWeek;
    /// <summary>False on the week of the first sprint: nothing is stored before it.</summary>
    public bool CanShowPreviousWeek
    {
        get => _canShowPreviousWeek;
        private set => Set(ref _canShowPreviousWeek, value);
    }

    private bool _canShowNextWeek;
    /// <summary>False on this week. True on any earlier one, which also shows "Back to this week".</summary>
    public bool CanShowNextWeek { get => _canShowNextWeek; private set => Set(ref _canShowNextWeek, value); }

    private void ShowWeek(int weeksBack)
    {
        var now = DateTime.Now;
        _weeksBackLimit = HistoryStats.WeeksBackToFirst(S.Sessions, now);
        _weeksBack = Math.Clamp(weeksBack, 0, _weeksBackLimit);
        var week = HistoryStats.ForWeekBack(S.Sessions, now, _weeksBack);

        // Use the same local dates and rounding as the calendar, including early endings.
        var cells = HistoryStats.Heatmap(S.Sessions, week.End < now ? week.End : now, weeks: 1);
        var maximum = Math.Max(1, cells.Max(cell => cell.Minutes));
        FocusDays = cells.Select(cell => new FocusDay(HistoryDates.Weekday(cell.Day),
            cell.Future ? "" : $"{cell.Minutes}m", 76.0 * cell.Minutes / maximum,
            cell.Minutes == maximum, new HeatCell(cell).Name)).ToArray();
        Raise(nameof(FocusDays));

        WeekTitleText = HistoryStats.WeekTitle(_weeksBack);
        WeekRangeText = HistoryDates.Range(week.Start, week.End, now);
        WeekFocusText = HistoryStats.Hours(week.FocusMinutes);
        WeekSprintsText = week.SprintsCompleted.ToString("0");
        WeekDistractionsText = week.Distractions.ToString("0");
        _weekBlocks = week.Distractions;
        WeekTurnedBackText = HistoryStats.TurnedBackText(week.TurnedBack);
        CanShowPreviousWeek = _weeksBack < _weeksBackLimit;
        CanShowNextWeek = _weeksBack > 0;
        Raise(nameof(MostBlockedNoteText));
    }

    // -------------------------------------------------------------- all time

    private string _allTimeText = "";
    /// <summary>Hours, sprints completed and the day of the first sprint. Empty, and so hidden, with no sprints.</summary>
    public string AllTimeText { get => _allTimeText; private set => Set(ref _allTimeText, value); }

    private string _bestWeekText = "";
    /// <summary>The week with the most focus time so far. Empty until there is one.</summary>
    public string BestWeekText { get => _bestWeekText; private set => Set(ref _bestWeekText, value); }

    private string _weekRangeText = "";
    public string WeekRangeText { get => _weekRangeText; private set => Set(ref _weekRangeText, value); }

    private string _weekFocusText = "0.0";
    public string WeekFocusText { get => _weekFocusText; private set => Set(ref _weekFocusText, value); }

    private string _weekSprintsText = "0";
    public string WeekSprintsText { get => _weekSprintsText; private set => Set(ref _weekSprintsText, value); }

    private string _weekDistractionsText = "0";
    public string WeekDistractionsText
    {
        get => _weekDistractionsText;
        private set => Set(ref _weekDistractionsText, value);
    }

    private string _weekTurnedBackText = "";
    /// <summary>"Turned back 11 times" this week (1.0.10), or empty at zero, which hides the line.</summary>
    public string WeekTurnedBackText
    {
        get => _weekTurnedBackText;
        private set => Set(ref _weekTurnedBackText, value);
    }

    private string _mostBlockedText = "";
    public string MostBlockedText { get => _mostBlockedText; private set => Set(ref _mostBlockedText, value); }

    /// <summary>
    /// Says out loud that the most-blocked app is the whole time you have been
    /// blocking, not this week — the per-app count is the only figure on this
    /// page that is not derived from the week's sprints, and a stat card that
    /// quietly mixed scopes would be a small lie.
    /// </summary>
    /// <remarks>
    /// #434: the round-one audit found "Distractions caught 2" beside "Nothing
    /// has needed blocking yet", because the week's count and the per-app
    /// count are kept separately. "Nothing has needed blocking yet" is now
    /// said only when both are zero; with blocks this week but no app named
    /// yet, the line is empty and so hidden.
    /// </remarks>
    public string MostBlockedNoteText => MostBlockedText.Length > 0
        ? "Across all your sprints, not just this week."
        : _weekBlocks == 0 ? "Nothing has needed blocking yet." : "";

    private int _weekBlocks;

    // ------------------------------------------------------ momentum (#434)

    private string _momentumText = "0";
    /// <summary>The momentum score, as Today shows it.</summary>
    public string MomentumText { get => _momentumText; private set => Set(ref _momentumText, value); }

    private string _momentumWeekText = "";
    /// <summary>"Up 12 this week": momentum's trend over the week (HistoryStats.MomentumWeekText).</summary>
    public string MomentumWeekText { get => _momentumWeekText; private set => Set(ref _momentumWeekText, value); }

    // --------------------------------------------------------------- heatmap

    /// <summary>The heatmap's seven column headings, the weekday under each (#434).</summary>
    public ObservableCollection<string> HeatmapWeekdays { get; } = new();

    public ObservableCollection<HeatCell> Heatmap { get; } = new();

    private string _heatmapRangeText = "";
    public string HeatmapRangeText
    {
        get => _heatmapRangeText;
        private set => Set(ref _heatmapRangeText, value);
    }

    private string _heatmapPeakText = "";
    public string HeatmapPeakText { get => _heatmapPeakText; private set => Set(ref _heatmapPeakText, value); }

    /// <summary>The whole chart in one sentence, for a screen reader.</summary>
    private string _heatmapDescription = "";
    public string HeatmapDescription
    {
        get => _heatmapDescription;
        private set => Set(ref _heatmapDescription, value);
    }

    private string _legendLowText = "0 min";
    /// <summary>The light end of the legend, in minutes.</summary>
    public string LegendLowText { get => _legendLowText; private set => Set(ref _legendLowText, value); }

    private string _legendHighText = "";
    /// <summary>The dark end of the legend: the busiest day's minutes.</summary>
    public string LegendHighText { get => _legendHighText; private set => Set(ref _legendHighText, value); }

    private string _legendDescription = "";
    /// <summary>Each step with the minutes it stands for, for a screen reader and the legend's tooltip.</summary>
    public string LegendDescription
    {
        get => _legendDescription;
        private set => Set(ref _legendDescription, value);
    }

    /// <summary>The legend's five swatches, lightest to darkest (§7).</summary>
    public IReadOnlyList<int> LegendSteps { get; } =
        Enumerable.Range(0, HistoryStats.Steps).ToList();

    // ---------------------------------------------------------- sprint list

    // Item 26: a page of rows at a time. Refresh draws the newest
    // HistoryStats.PageSize sprints and "Show earlier sprints" adds the next
    // page under them, so opening History costs the same after a year as on
    // day one. The sprints themselves stay in the settings, all of them.

    public ObservableCollection<HistoryRow> Rows { get; } = new();

    private IReadOnlyList<FocusSession> _newestFirst = Array.Empty<FocusSession>();

    /// <summary>Adds the next page of older sprints under the ones showing.</summary>
    public RelayCommand ShowEarlierCommand { get; }

    private bool _hasEarlierRows;
    /// <summary>True while stored sprints older than the last row are not yet drawn.</summary>
    public bool HasEarlierRows { get => _hasEarlierRows; private set => Set(ref _hasEarlierRows, value); }

    private string _shownRowsText = "";
    /// <summary>"Showing the newest 50 of 1,480 sprints."</summary>
    public string ShownRowsText { get => _shownRowsText; private set => Set(ref _shownRowsText, value); }

    private void ShowEarlierRows()
    {
        var next = HistoryStats.NextShown(Rows.Count, _newestFirst.Count);
        for (var i = Rows.Count; i < next; i++)
            Rows.Add(new HistoryRow(_newestFirst[i], isFirst: i == 0));

        HasEarlierRows = Rows.Count < _newestFirst.Count;
        ShownRowsText = HistoryStats.ShownText(Rows.Count, _newestFirst.Count);
    }

    private bool _hasRows;
    public bool HasRows { get => _hasRows; private set => Set(ref _hasRows, value); }

    public bool HasNoRows => !HasRows;

    // ----------------------------------------------------------- milestones (F14)

    /// <summary>Every milestone earned so far, newest first. Each is listed once, and never removed.</summary>
    public ObservableCollection<MilestoneRow> MilestoneRows { get; } = new();

    private bool _hasMilestones;
    public bool HasMilestones { get => _hasMilestones; private set => Set(ref _hasMilestones, value); }

    public bool HasNoMilestones => !HasMilestones;

    /// <summary>What the list says before anything is earned: the four goals, not an apology.</summary>
    public string MilestonesEmptyText =>
        "None yet. A first Sealed sprint, ten hours focused, seven days in a row "
        + "and momentum at 100 are listed here as you reach them.";

    // -------------------------------------------------------------- refresh

    /// <summary>Recomputes the page. Called every time History is navigated to.</summary>
    public void Refresh()
    {
        var now = DateTime.Now;

        // Every profile, not only the active one: "all the time you have been
        // blocking" would otherwise change its answer when a profile is
        // switched, which is the scope-mixing the note below warns against.
        MostBlockedText = HistoryStats.MostBlocked(S.Profiles.SelectMany(p => p.Apps));
        // A visit always opens on this week, whichever week was left showing.
        ShowWeek(0);

        var allTime = HistoryStats.Overall(S.Sessions);
        AllTimeText = HistoryStats.AllTimeText(allTime);
        BestWeekText = HistoryStats.BestWeekText(allTime, now);

        MomentumText = S.MomentumScore.ToString("0");
        MomentumWeekText = HistoryStats.MomentumWeekText(HistoryStats.MomentumChangeThisWeek(S, now));

        var cells = HistoryStats.Heatmap(S.Sessions, now);
        Heatmap.Clear();
        foreach (var cell in cells) Heatmap.Add(new HeatCell(cell));
        HeatmapWeekdays.Clear();
        foreach (var label in HistoryStats.WeekdayLabels(cells)) HeatmapWeekdays.Add(label);

        // The range names the days that have happened: the grid's first
        // Monday to today, not the Sunday this week has yet to reach.
        var peak = HistoryStats.Peak(cells);
        HeatmapRangeText = HistoryDates.Range(cells[0].Day, now.Date, now);
        HeatmapPeakText = $"best day {peak} min";
        LegendLowText = HistoryStats.LegendText(0, peak);
        LegendHighText = HistoryStats.LegendHigh(peak);
        LegendDescription = HistoryStats.LegendDescription(peak);
        HeatmapDescription =
            "Focus minutes for this week and the four before it, "
            + $"{HeatmapRangeText}. The busiest day was {peak} minutes. "
            + "Each square gives its own day and minutes.";

        _newestFirst = HistoryStats.NewestFirst(S.Sessions);
        Rows.Clear();
        ShowEarlierRows();

        HasRows = Rows.Count > 0;
        Raise(nameof(HasNoRows));

        MilestoneRows.Clear();
        foreach (var record in S.EarnedMilestones.OrderByDescending(r => r.EarnedUtc))
        {
            // An id this build does not know (a newer build wrote it) is left out,
            // not guessed at.
            if (Enum.TryParse<MilestoneKind>(record.Id, out var kind))
                MilestoneRows.Add(new MilestoneRow(kind, record.EarnedUtc));
        }
        HasMilestones = MilestoneRows.Count > 0;
        Raise(nameof(HasNoMilestones));
    }
}
