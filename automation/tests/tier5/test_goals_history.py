# Split by tools/split_tests.py; edit this area directly after merge.
"""Tier 5: goals history."""

from __future__ import annotations
import re
from pathlib import Path
from config import APP_EXE, DESKTOP_DIR, SERVER_DIR, TEST_BLOCK_APP, WEBSITE_DIR
from ._helpers import DESKTOP



# ==================================================== daily goal guards (F15)

class TestDailyGoalRegressions:
    """
    F15 added a daily goal, and with it a streak that has to settle itself.

    Two things could quietly break: the streak for the people who never set a
    goal, and the bar appearing for them at all.
    """

    MODEL = DESKTOP_DIR / "Models" / "DailyGoal.cs"
    TODAY_VM = DESKTOP_DIR / "ViewModels" / "TodayViewModel.cs"
    TODAY_XAML = DESKTOP_DIR / "Views" / "TodayView.xaml"

    def test_the_streak_settles_somewhere_that_runs_without_a_sprint(self):
        """
        The bug this guards: the streak was only ever recalculated inside
        ApplyMomentum, which runs when a sprint completes. A missed day was
        therefore invisible until the next completed sprint — so a week off
        still showed the old streak. With a goal, that becomes wrong rather
        than merely stale, because a day can now fail by falling short.
        """
        vm = self.TODAY_VM.read_text(encoding="utf-8")
        refresh = vm.split("public void RefreshStats()", 1)
        assert len(refresh) == 2, "RefreshStats must still exist"
        assert "DailyGoal.Settle" in refresh[1][:900], \
            "RefreshStats must settle the streak: it is the path that runs on launch " \
            "and when the day rolls over, with no sprint to trigger it"

    def test_the_goal_bar_is_bound_to_visibility_not_just_emptied(self):
        """
        A goal-less user must not see an empty bar. Hiding it by blanking the
        text would leave the track and the padding behind.
        """
        xaml = self.TODAY_XAML.read_text(encoding="utf-8")
        # Anchored on the progress text, which UI Automation can actually
        # resolve. The panel's own id was removed in #134: an id on a layout
        # panel is never surfaced, so it could not fail.
        panel = xaml.split('AutomationProperties.AutomationId="DailyGoalProgressText"', 1)
        assert len(panel) == 2, "the daily goal panel must be present"
        before = panel[0][-800:]
        assert "GoalVisible" in before and "BoolVis" in before, \
            "the panel itself must collapse when no goal is set"

    def test_a_skipped_day_cannot_be_turned_into_a_counted_one(self):
        """
        Judge checks the skip first. Reversing that order would let a stray
        two-minute sprint on a planned day off consume the weekly allowance
        and count the day, which is the opposite of what the user asked for.
        """
        model = self.MODEL.read_text(encoding="utf-8")
        judge = model.split("public static DayVerdict Judge", 1)
        assert len(judge) == 2, "Judge must exist"
        body = judge[1][:400]
        skip_at = body.find("IsSkipped")
        met_at = body.find("MetOn")
        assert skip_at != -1 and met_at != -1
        assert skip_at < met_at, "a skip must be judged before the goal is measured"

    def test_the_weekly_allowance_is_not_a_calendar_week(self):
        """
        A fixed week boundary allows two days off back to back — Sunday and
        Monday — from an allowance that reads as one per week.
        """
        model = self.MODEL.read_text(encoding="utf-8")
        used = model.split("public static int SkipsUsedInWindow", 1)
        assert len(used) == 2
        assert "AddDays(-(SkipWindowDays - 1))" in used[1][:400], \
            "the window must be measured back from the day, not from a week boundary"

    def test_settling_is_idempotent_in_source(self):
        """
        Settle runs on launch, on rollover and after every sprint. If it did not
        record where it got to, each call would re-walk the same days and count
        them again.
        """
        model = self.MODEL.read_text(encoding="utf-8")
        assert "StreakSettledDayLocal = date" in model, \
            "Settle must record the day it settled through"

    def test_today_is_never_judged_as_missed(self):
        """
        Today is still in progress. Breaking the streak at 9am because the goal
        is not met yet would be absurd.
        """
        model = self.MODEL.read_text(encoding="utf-8")
        settle = model.split("public static bool Settle", 1)
        assert len(settle) == 2
        body = settle[1].split("\n    }", 1)[0]
        # Overhaul item 6: the walk closes days strictly before today, and
        # today goes through the counter that can only ever add.
        assert "while (day < date" in body, \
            "only days that are over are closed; today is not one of them"
        assert "if (day == date) CountDayIfNewlyCounted(s, date);" in body, \
            "today can add to the streak, never break it"
        assert "CloseDay(s, date)" not in body


class TestTheStreakJudgesTheDayItLastSaw:
    """
    Overhaul item 6. Settle wrote StreakSettledDayLocal = today on every
    launch, while today was still open, and began its next walk at
    settled.AddDays(1). So the day Basalt had last looked at was never given a
    verdict: on a PC where Basalt starts with Windows, every missed day was
    stepped over and the streak could only grow (streak 5 on Monday, nothing
    on Tuesday, 6 after Wednesday's sprint).

    The behaviour is pinned against the real C# in tier 1
    (TestTheStreakBreaksOnAMissedDay, through ModelProbe). These read the
    source, so they also run where the probe cannot, and the fixture below is
    the shipped loop, to show the checks reject it.
    """

    MODEL = DESKTOP / "Models" / "DailyGoal.cs"

    PRE_FIX_FIXTURE = (
        "    public static bool Settle(AppSettings s, DateTime today)\n"
        "    {\n"
        "        var settled = s.StreakSettledDayLocal.Value.Date;\n"
        "        for (var day = settled.AddDays(1); day <= date; day = day.AddDays(1))\n"
        "        {\n"
        "            var verdict = Judge(s, day);\n"
        "            if (day == date)\n"
        "            {\n"
        "                CountDayIfNewlyCounted(s, date);\n"
        "                break;\n"
        "            }\n"
        "            s.CurrentStreak = verdict switch\n"
        "            {\n"
        "                DayVerdict.Counted => s.CurrentStreak + 1,\n"
        "                DayVerdict.Skipped => s.CurrentStreak,\n"
        "                _ => 0,\n"
        "            };\n"
        "        }\n"
        "        s.StreakSettledDayLocal = date;\n"
        "        return true;\n"
        "    }\n"
    )

    @staticmethod
    def _settle(source: str) -> str:
        body = source.split("public static bool Settle(AppSettings s, DateTime today)", 1)
        assert len(body) == 2, "DailyGoal.Settle was not found; update this test"
        return body[1].split("\n    }", 1)[0]

    @staticmethod
    def _walk_starts_at_the_settled_day(settle: str) -> bool:
        return "var day = settled;" in settle and "settled.AddDays(1)" not in settle

    def test_the_shipped_walk_is_rejected(self):
        assert not self._walk_starts_at_the_settled_day(self._settle(self.PRE_FIX_FIXTURE))

    def test_the_walk_starts_at_the_settled_day_not_the_day_after(self):
        settle = self._settle(self.MODEL.read_text(encoding="utf-8"))
        assert self._walk_starts_at_the_settled_day(settle), (
            "the settled day was only ever seen while it was open; starting the walk on the "
            "day after it means a missed day is never judged"
        )

    def test_a_day_that_already_counted_is_not_counted_again_when_it_closes(self):
        """
        The settled day can have joined the streak while it was open. Closing
        it must not add it twice, nor take it back if the goal was raised since.
        """
        source = self.MODEL.read_text(encoding="utf-8")
        close = source.split("private static void CloseDay(AppSettings s, DateTime day)", 1)
        assert len(close) == 2, "DailyGoal must close a finished day in one place"
        body = close[1].split("\n    }", 1)[0]
        marker = body.find("if (s.GoalMetDayLocal?.Date == day) return;")
        judged = body.find("Judge(s, day)")
        assert marker != -1 and judged != -1 and marker < judged, (
            "the once-per-day marker is read before the day is judged"
        )
        assert "_ => 0," in body, "a missed day ends the streak"

    def test_the_settled_day_moves_with_each_day_closed(self):
        """
        "Exactly once": if the walk stops part of the way (a sprint still
        running from that day), the days already closed must not be closed
        again on the next call.
        """
        settle = self._settle(self.MODEL.read_text(encoding="utf-8"))
        loop = settle.split("var day = settled;", 1)[1]
        assert "CloseDay(s, day);" in loop
        assert "s.StreakSettledDayLocal = day;" in loop, (
            "Settle records the first day it has not closed, not always today"
        )

    def test_a_day_is_not_closed_while_a_sprint_begun_on_it_is_running(self):
        """
        A sprint started at 11:50pm is not in Sessions at midnight. Judging its
        day then would end the streak in the middle of the sprint that keeps it.
        """
        source = self.MODEL.read_text(encoding="utf-8")
        settle = self._settle(source)
        assert "!SprintStillRunningFrom(s, day)" in settle
        running = source.split("private static bool SprintStillRunningFrom(", 1)[1].split(";", 1)[0]
        assert "s.ActiveSprint" in running and "StartedUtc.ToLocalTime().Date == day" in running

    def test_the_rule_stays_pure(self):
        """Settings and a date in, settings out: no clock, so a restart changes nothing."""
        source = self.MODEL.read_text(encoding="utf-8")
        for forbidden in ("DateTime.Now", "DateTime.UtcNow", "DateTime.Today", "File.",
                          "SettingsService", "using System.Windows"):
            assert forbidden not in source, f"DailyGoal must stay pure; it mentions {forbidden}"


class TestStreakCountsADayItAlreadySettled:
    """
    #194. DailyGoal.Settle could only add today to the streak inside its walk
    loop, which runs while StreakSettledDayLocal < today -- and then writes
    StreakSettledDayLocal = today whether or not the day counted. RefreshStats
    settles today from the TodayViewModel constructor, i.e. at launch, before
    the day's first sprint exists, so every later call that day fell into the
    "date <= settled" branch whose only move was Max(CurrentStreak, 1). A user
    meeting their goal daily stayed on the streak they arrived with; a new user
    stuck at "1 day" forever.

    The fix routes all three paths through CountDayIfNewlyCounted, which uses
    the GoalMetDayLocal marker that already existed to make it once-per-day.
    """

    MODEL = DESKTOP / "Models" / "DailyGoal.cs"

    # The shipped same-day branch, verbatim: proves the checker below rejects it
    # rather than passing by construction.
    PRE_FIX_FIXTURE = (
        "        if (date <= settled)\n"
        "        {\n"
        "            if (date == settled && Judge(s, date) == DayVerdict.Counted)\n"
        "                s.CurrentStreak = Math.Max(s.CurrentStreak, 1);\n"
        "            return s.CurrentStreak != streakBefore;\n"
        "        }\n"
    )

    def _same_day_branch(self, source: str) -> str:
        match = re.search(r"if \(date <= settled\)\s*\{(.*?)\n        \}", source, re.S)
        assert match, "Settle's clock-moved-backwards branch was not found; update this regex"
        return match.group(1)

    def test_the_fixture_of_the_shipped_branch_is_rejected(self):
        branch = self._same_day_branch(self.PRE_FIX_FIXTURE)
        assert "CountDayIfNewlyCounted" not in branch
        assert "Math.Max(s.CurrentStreak, 1)" in branch, (
            "the pre-fix branch clamps to 1 instead of counting the day"
        )

    def test_a_day_already_settled_goes_through_the_once_per_day_marker(self):
        source = self.MODEL.read_text(encoding="utf-8")
        branch = self._same_day_branch(source)
        assert "CountDayIfNewlyCounted" in branch, (
            "meeting the goal on a day Settle has already visited must still count it"
        )
        assert "Math.Max(s.CurrentStreak, 1)" not in source, (
            "clamping to 1 is what pinned every existing streak in place"
        )

    def test_the_marker_is_the_one_that_already_existed(self):
        source = self.MODEL.read_text(encoding="utf-8")
        counter = source.split("private static bool CountDayIfNewlyCounted(", 1)
        assert len(counter) == 2, "DailyGoal must expose the once-per-day counter"
        body = counter[1].split("\n    }", 1)[0]
        assert "s.GoalMetDayLocal?.Date == date" in body, (
            "GoalMetDayLocal is the field that makes this once a day, not once a sprint"
        )
        assert "s.CurrentStreak++" in body

    def test_every_path_that_can_count_today_uses_it(self):
        source = self.MODEL.read_text(encoding="utf-8")
        # First run, the already-settled branch, and the walk loop's today.
        assert source.count("CountDayIfNewlyCounted(s,") >= 3, (
            "first run, a re-settled today and the walk loop must all count today "
            "the same way, or one of them goes back to being unable to"
        )

    def test_note_progress_reads_the_marker_rather_than_setting_it_again(self):
        source = self.MODEL.read_text(encoding="utf-8")
        note = source.split("public static bool NoteProgress(", 1)[1].split("\n    }", 1)[0]
        assert "metBefore" in note and "Settle(s, date)" in note, (
            "NoteProgress must read GoalMetDayLocal either side of Settle"
        )
        assert "s.GoalMetDayLocal = date" not in note, (
            "two places setting the marker is how the toast and the streak drift apart"
        )


class TestTheGoalSeesTheSprintThatJustFinished:
    """
    #199. EndSprint called ApplyMomentum -- and through it
    DailyGoal.NoteProgress, which counts S.Sessions -- before adding the
    finished sprint to S.Sessions. So the goal was always judged one sprint
    behind: with a two-sprint goal the bar on Today read "2 / 2" (RefreshStats
    runs after the add) while the "Daily goal met" toast waited for a third
    sprint that may never come. ResumeInterruptedSprint had the same order.
    """

    VM = DESKTOP / "ViewModels" / "TodayViewModel.cs"

    def _order(self, body: str) -> tuple[int, int]:
        add = body.find("Sessions.Add(")
        momentum = body.find("ApplyMomentum(")
        assert add >= 0 and momentum >= 0, (
            "expected both the Sessions.Add and the ApplyMomentum call; update this test"
        )
        return add, momentum

    def test_end_sprint_records_before_it_judges(self):
        source = self.VM.read_text(encoding="utf-8")
        body = source.split("private void EndSprint(bool completed, bool interrupted = false)", 1)[1].split("\n    }", 1)[0]
        add, momentum = self._order(body)
        assert add < momentum, (
            "S.Sessions.Add must come before ApplyMomentum, or the daily goal and "
            "the streak are judged without the sprint that just finished"
        )

    def test_a_sprint_that_finished_while_closed_is_recorded_before_it_is_judged(self):
        source = self.VM.read_text(encoding="utf-8")
        body = source.split("case SprintResume.RecordCompleted:", 1)[1].split("break;", 1)[0]
        add, momentum = self._order(body)
        assert add < momentum, (
            "the RecordCompleted branch must add the session before ApplyMomentum too"
        )

    def test_the_pre_fix_order_is_rejected(self):
        add, momentum = self._order(
            "        ApplyMomentum(completed, _current);\n"
            "        S.Sessions.Add(_current);\n"
        )
        assert add > momentum, "the shipped order judged the goal before recording the sprint"


class TestTheTrendLeavesAnInterruptedSprintAlone:
    """
    #195. MomentumTrend.After branched on Completed alone, so a sprint recorded
    as Interrupted -- Basalt was not running for most of it, nothing was
    enforced -- was charged the ended-early decay on replay. ApplyMomentum is
    never called for one, so the drawn line sank below the MomentumText printed
    beside it, and TrendDescription (the only thing a screen reader gets)
    described a shape that contradicted the number it quoted.
    """

    MODEL = DESKTOP / "Models" / "MomentumTrend.cs"
    VM = DESKTOP / "ViewModels" / "TodayViewModel.cs"

    def _after(self, source: str) -> str:
        body = source.split("private static double After(double score, FocusSession session)", 1)
        assert len(body) == 2, "MomentumTrend.After was not found; update this test"
        return body[1].split(";", 1)[0]

    def test_the_replay_carries_the_score_through_an_interrupted_sprint(self):
        after = self._after(self.MODEL.read_text(encoding="utf-8"))
        assert "session.Interrupted" in after, (
            "the replay must skip an interrupted sprint; Completed alone cannot "
            "tell 'gave up' from 'the app was not running'"
        )

    def test_the_pre_fix_body_is_rejected(self):
        after = self._after(
            "    private static double After(double score, FocusSession session) =>\n"
            "        session.Completed\n"
            "            ? Math.Round(score + 10 * Math.Clamp(session.PlannedMinutes / 25.0, 0.5, 3.0), 1)\n"
            "            : EndSprintPolicy.MomentumAfterEndingEarly(score, session.Shield);\n"
        )
        assert "session.Interrupted" not in after

    def test_the_live_score_still_never_moves_for_an_interrupted_sprint(self):
        """The rule the replay is being matched against."""
        vm = self.VM.read_text(encoding="utf-8")
        resume = vm.split("case SprintResume.RecordCompleted:", 1)[1].split("break;", 1)[0]
        assert "if (completed) ApplyMomentum" in resume, (
            "momentum is applied only when the sprint counts as finished"
        )


# ================================= History is wired up and stays read-only (F16)

class TestHistoryPage:
    """
    F16 adds a fifth page, and three things about it are easy to break without
    noticing by eye.

    The nav entry: a page with a view model and no way to reach it is invisible
    (the tab is one Button among five, and #191's compact rail hides its label
    at narrow widths, so the rail's code must know about the new label).

    The AutomationIds: an id on a Border, Grid or ItemsControl is never
    surfaced to UI Automation, so a test asking for it passes whether the
    content was drawn or not (#134) — which is how the whole page could quietly
    stop rendering with every tier 3 test still green.

    And what it reads: the page is a projection of the sprints already on disk.
    If it ever starts writing settings, or reads the licence, the device list or
    anything that leaves the machine, the local-first promise and the privacy
    policy both stop being true.
    """

    DESKTOP = Path(DESKTOP_DIR)
    XAML = DESKTOP / "Views" / "HistoryView.xaml"
    VM = DESKTOP / "ViewModels" / "HistoryViewModel.cs"
    MAIN_XAML = DESKTOP / "MainWindow.xaml"
    MAIN_VM = DESKTOP / "ViewModels" / "MainViewModel.cs"
    MAIN_CODE = DESKTOP / "MainWindow.xaml.cs"
    MODEL = DESKTOP / "Models" / "HistoryStats.cs"

    def _read(self, path: Path) -> str:
        return path.read_text(encoding="utf-8-sig")

    # ------------------------------------------------------------ the nav entry

    def test_the_nav_rail_has_a_history_tab(self):
        xaml = self._read(self.MAIN_XAML)
        assert 'AutomationProperties.AutomationId="Tab_History"' in xaml
        assert 'CommandParameter="History"' in xaml
        assert 'AutomationProperties.Name="History"' in xaml, \
            "the compact rail shows the name as a tooltip, so it has to exist"
        assert "{StaticResource IconHistory}" in xaml, \
            "the tab needs an icon glyph, like the other four"

    def test_the_tab_follows_the_same_pattern_as_the_other_four(self):
        xaml = self._read(self.MAIN_XAML)
        tabs = xaml.split('<StackPanel x:Name="NavTabs"', 1)[1].split('<ScrollViewer x:Name="PresetRail"', 1)[0]
        ids = re.findall(r'AutomationProperties.AutomationId="(Tab_\w+)"', tabs)
        # #433: Plans replaced Blocked Apps and Schedule.
        assert ids == ["Tab_Today", "Tab_Plans", "Tab_History", "Tab_Settings"], \
            f"the rail's tabs are {ids}"
        for tab in tabs.split("<Button")[1:]:
            assert 'Style="{StaticResource NavButton}"' in tab, \
                "every tab uses NavButton, which is the 44px row (#191)"
            assert 'Tag="{Binding Is' in tab, "the active state binds through Tag"

    def test_the_compact_rail_hides_the_history_label_too(self):
        """
        Every other label is collapsed by name below 1000px. A label left out
        of that list stays visible in a 72px rail and overflows it.
        """
        code = self.MAIN_CODE.read_text(encoding="utf-8")
        labels = set(re.findall(r'(Nav\w+Label)\.Visibility = narrow', code))
        xaml = self._read(self.MAIN_XAML)
        declared = set(re.findall(r'<TextBlock x:Name="(Nav\w+Label)"', xaml))
        assert declared == labels, \
            f"these labels are never collapsed in the compact rail: {sorted(declared - labels)}"

    def test_navigation_reaches_the_page_and_refreshes_it(self):
        vm = self.MAIN_VM.read_text(encoding="utf-8")
        assert "AppPage.History" in vm
        assert "public bool IsHistoryPage" in vm
        assert "Raise(nameof(IsHistoryPage));" in vm, \
            "without this the page never becomes visible"
        assert "case AppPage.History: History.Refresh(); break;" in vm, \
            "sprints happen on another page, so History must refresh on entry"

        window = self._read(self.MAIN_XAML)
        assert "<views:HistoryView DataContext=\"{Binding History}\"" in window
        assert "DataContext.IsHistoryPage" in window

    # --------------------------------------------------- ids on real controls

    def test_every_automation_id_sits_on_a_control(self):
        xaml = self._read(self.XAML)
        for tag in ("<Grid", "<StackPanel", "<Border", "<ItemsControl",
                    "<UniformGrid", "<ScrollViewer", "<inf:AdaptiveColumns"):
            for element in xaml.split(tag)[1:]:
                head = element.split(">", 1)[0]
                assert "AutomationProperties.AutomationId" not in head, \
                    f"an AutomationId is on a {tag[1:]}, where nothing can find it"

    def test_the_week_stat_values_are_not_hidden_behind_a_name_override(self):
        """
        A TextBlock has no ValuePattern, so UI Automation surfaces its content
        through the element's Name — which is exactly what
        AutomationProperties.Name overrides. Setting an explicit Name on
        these three (as History briefly did) makes automation, and a screen
        reader, read the eyebrow label instead of the number: "Sprints
        completed this week" instead of "12". Regression for #222.
        """
        xaml = self._read(self.XAML)
        for automation_id in ("WeekFocusHours", "WeekSprintsValue", "WeekDistractionsValue"):
            block = xaml.split(f'AutomationProperties.AutomationId="{automation_id}"', 1)[1][:400]
            assert "AutomationProperties.Name" not in block.split("/>", 1)[0], \
                f"{automation_id} has a Name override hiding its bound value from automation"

    def test_the_page_offers_the_handles_a_test_needs(self):
        xaml = self._read(self.XAML)
        for automation_id in (
            "WeekFocusHours", "WeekRangeText", "WeekSprintsValue",
            "WeekDistractionsValue", "MostBlockedApp", "MostBlockedNote",
            "FocusHeatmap", "HeatmapLegend", "HeatmapRange", "HeatmapPeak",
            "MilestonesEmptyText", "HistoryExportButton",
            "HistoryRowHeading", "HistoryRowOutcome", "HistoryRowJournal",
            "HistoryEmptyText",
        ):
            assert f'AutomationProperties.AutomationId="{automation_id}"' in xaml, \
                f"{automation_id} is missing from History"

    def test_the_heatmap_cells_are_focusable_controls_that_say_their_value(self):
        """
        DESIGN_SYSTEM.md §7: a heatmap never relies on colour alone, and
        hovering or focusing a cell shows the value. A Border does neither — it
        takes no focus and UI Automation does not surface it.
        """
        theme = self._read(self.DESKTOP / "Styles" / "Theme.xaml")
        style = theme[theme.index('x:Key="HeatCellItem"'):]
        style = style[:style.index("</Style>")]
        assert 'TargetType="ListBoxItem"' in style, "a cell has to be a real control"
        assert 'Property="AutomationProperties.Name" Value="{Binding Name}"' in style
        assert 'Property="ToolTip" Value="{Binding Name}"' in style
        assert 'Property="IsKeyboardFocused" Value="True"' in style, \
            "a focused cell has to show that it is focused"

        vm = self.VM.read_text(encoding="utf-8")
        assert "focus minutes" in vm, "a cell's name states its own value"

    def test_the_heatmap_has_an_accessible_legend(self):
        xaml = self._read(self.XAML)
        legend = re.search(
            r'<ListBox\b(?=[^>]*ItemsSource="\{Binding LegendSteps\}")'
            r'(?=[^>]*AutomationProperties\.Name="([^"]+)")[^>]*>', xaml, re.S)
        assert legend, "the heatmap legend needs an accessible description"
        # Item 26: the description is built with each step's minutes, so it is
        # bound; the words that explain the two ends are in the model.
        assert legend.group(1) == "{Binding LegendDescription}"
        model = self._read(self.MODEL)
        description = model.split("public static string LegendDescription", 1)[1] \
                           .split("\n    }", 1)[0].lower()
        assert "no focus" in description and "busiest day" in description, (
            "the legend must explain what its low and high levels mean")
        assert re.search(r'ItemsSource="\{Binding [^}]+\}"', legend.group(0)), (
            "the legend must describe each available heatmap level")

        converter = (self.DESKTOP / "Infrastructure" / "Converters.cs").read_text(encoding="utf-8")
        body = converter.split("class HeatStepToBrushConverter", 1)[1]
        assert '"Surface2Color"' in body and '"PrimaryColor"' in body, \
            "the ramp is mixed from the generated tokens, not hand-picked colours"
        hard_coded = re.findall(r'#[0-9A-Fa-f]{6}', body)
        assert not hard_coded, f"a colour is hard-coded in the converter: {hard_coded}"

    # ------------------------------------------------- what the page reads

    def test_history_reads_the_sprints_and_never_writes(self):
        """
        Read-only by construction. A page that saved settings could lose a
        running sprint's record just by being looked at, and the weekly figures
        would stop being a projection of what is stored.
        """
        vm = self.VM.read_text(encoding="utf-8")
        for forbidden in ("SaveSettings", "SettingsService.Save", "S.Sessions.Add",
                          "S.Sessions.Remove", "S.Sessions.Clear", "HttpClient",
                          "File.", "Process.Start"):
            assert forbidden not in vm, f"History must only read; it calls {forbidden}"

    def test_the_figures_come_from_sessions_alone(self):
        """
        Everything counted on this page is derived from AppSettings.Sessions
        through HistoryStats. The one exception is named out loud: the
        most-blocked app is the per-entry count Basalt already keeps on the
        blocklist, because a sprint records how many distractions it caught and
        never which app they were — and the card says so rather than implying
        the count is this week's.
        """
        model = self.MODEL.read_text(encoding="utf-8")
        week = model.split("public static Week ForWeek", 1)[1].split("\n    }", 1)[0]
        heatmap = model.split("public static IReadOnlyList<Cell> Heatmap", 1)[1] \
                       .split("\n    }", 1)[0]
        for name, block in (("ForWeek", week), ("Heatmap", heatmap)):
            assert "sessions" in block, f"{name} should read the sessions it is handed"
            for forbidden in ("BlockedApps", "MomentumScore", "CurrentStreak",
                              "LicenseKey", "DeviceCount", "BlocksToday"):
                assert forbidden not in block, \
                    f"{name} reads {forbidden}; the week's figures come from Sessions"

        vm = self.VM.read_text(encoding="utf-8")
        touched = set(re.findall(r'\bS\.(\w+)', vm))
        # Profiles joined the list with F9: the most-blocked count is summed
        # across every profile, so the card's answer does not change when the
        # active blocklist does. EarnedMilestones (F14) is listed, not derived:
        # the History list shows each milestone once, with the day it was earned.
        # MomentumScore (#434): the summary shows the momentum number Today
        # shows, read the same way; its change this week is replayed from
        # Sessions (HistoryStats.MomentumChangeThisWeek).
        assert touched <= {"Sessions", "BlockedApps", "Profiles", "EarnedMilestones",
                           "MomentumScore"}, \
            f"History reads more of the settings than it should: {sorted(touched)}"
        assert "MostBlockedNoteText" in vm, \
            "the most-blocked card must state that its count is not this week's"

    def test_the_page_stays_local(self):
        """Nothing new leaves the PC, which is why F16 needs no privacy change."""
        for path in (self.VM, self.MODEL):
            text = path.read_text(encoding="utf-8")
            for forbidden in ("http://", "https://", "Upload", "PostAsync", "WebClient"):
                assert forbidden not in text, f"{path.name} mentions {forbidden}"

        # The view's only URLs are the two XAML namespace declarations.
        urls = re.findall(r'https?://\S+', self._read(self.XAML))
        assert all("schemas.microsoft.com" in url for url in urls), \
            f"History links out to {urls}"

    # --------------------------------------------------------- design and voice

    def test_the_page_uses_the_type_roles_and_the_radius_resources(self):
        xaml = self._read(self.XAML)
        # #434: sentence-case card titles replaced the upper-case eyebrows.
        for style in ("CardTitle", "Stat", "Caption", "Body"):
            assert f'Style="{{StaticResource {style}}}"' in xaml, f"§3's {style} role is unused"
        assert 'Style="{StaticResource Card}"' in xaml
        assert not re.search(r'CornerRadius="\d', xaml), \
            "§4: radii come from the named resources, never a literal"

        # The heatmap's own squares are shaped in Theme.xaml, so check there too.
        theme = self._read(self.DESKTOP / "Styles" / "Theme.xaml")
        for key in ("HeatCellItem", "HeatLegendItem"):
            style = theme[theme.index(f'x:Key="{key}"'):]
            style = style[:style.index("</Style>")]
            assert 'CornerRadius="{StaticResource RadiusChip}"' in style, \
                f"{key} should use §4's chip radius"
        assert 'Typography.NumeralAlignment="Tabular"' in xaml, "§3: stats use tabular figures"
        assert "<inf:AdaptiveColumns" in xaml, \
            "the week's cards flow into columns rather than a fixed row (#191)"

    def test_the_outcome_wording_is_the_one_the_export_already_uses(self):
        """
        §9: "ended early", never "failed" or "gave up" — and one spelling, so
        the page and the exported file cannot drift apart.
        """
        vm = self.VM.read_text(encoding="utf-8")
        assert "JournalExport.Outcome(session)" in vm
        assert "JournalExport.ShieldName(session.Shield)" in vm

        # Only the strings the customer reads: no comments (which quote §9's
        # banned words in order to forbid them) and no code around them.
        lines = [line for line in vm.splitlines()
                 if not line.lstrip().startswith(("//", "///", "*"))]
        copy = " ".join(re.findall(r'"([^"\n]{4,})"', "\n".join(lines))).lower()
        # An interpolated {session.PlannedMinutes} is code, not words on screen.
        copy = re.sub(r"\{[^}]*\}", " ", copy)
        for forbidden in ("failed", "gave up", "broke your streak", "session",
                          "pomodoro", "blacklist", "!"):
            assert forbidden not in copy, f"§9 forbids {forbidden!r} in product copy"
        assert "sprint" in copy, "§9: sprints, not sessions"

    def test_a_poor_week_is_never_drawn_in_red(self):
        """§7 and §9: never `danger` for a momentum or focus drop."""
        xaml = self._read(self.XAML)
        for token in ("Rose", "Red", "Danger"):
            assert f"StaticResource {token}" not in xaml, \
                f"History colours something with {token}"

    def test_the_shield_glyph_is_the_shared_resource(self):
        xaml = self._read(self.XAML)
        assert "{StaticResource ShieldGlyph}" in xaml, \
            "§6: one glyph resource, not a per-page copy"

    def test_the_milestones_are_listed_here_with_their_ids(self):
        """F14's quiet milestones are listed on History, each with its name,
        sentence and date, and the empty line says what to expect."""
        xaml = self._read(self.XAML)
        assert 'Text="Milestones"' in xaml  # sentence case since #434
        assert "{Binding MilestoneRows}" in xaml
        assert 'AutomationProperties.AutomationId="MilestoneTitle"' in xaml
        assert 'AutomationProperties.AutomationId="MilestonesEmptyText"' in xaml

    def test_journal_export_controls_keep_ids_and_remain_reachable(self):
        """
        F17's export card is still on Settings, with every AutomationId it
        shipped; History is a second way to it.
        """
        settings = self._read(self.DESKTOP / "Views" / "SettingsView.xaml")
        for automation_id in ("ExportFromDate", "ExportToDate", "ExportCsvRadio",
                              "ExportMarkdownRadio", "ExportJournalButton"):
            control = re.search(
                r'<(?:Button|DatePicker|RadioButton)\b(?=[^>]*AutomationProperties\.AutomationId="'
                + re.escape(automation_id) + r'")[^>]*>', settings, re.S)
            assert control, f"{automation_id} must remain on a real export control"
            assert 'IsTabStop="False"' not in control.group(0), (
                f"{automation_id} must remain keyboard reachable")
        for automation_id in ("ExportRangeText", "ExportStatusText"):
            assert f'AutomationProperties.AutomationId="{automation_id}"' in settings, \
                f"{automation_id} disappeared from the export status"

        xaml = self._read(self.XAML)
        button = re.search(
            r'<Button\b(?=[^>]*AutomationProperties\.AutomationId="HistoryExportButton")[^>]*>',
            xaml, re.S)
        assert button and 'IsTabStop="False"' not in button.group(0), (
            "History export must be a keyboard-reachable button")

        vm = self.VM.read_text(encoding="utf-8")
        assert "AppPage.Settings" in vm, "the button has to go somewhere"

    def test_the_sprint_list_reads_the_journal_back(self):
        """F17 promised the journal could be read again; F16 is where it is."""
        xaml = self._read(self.XAML)
        assert 'AutomationProperties.AutomationId="HistoryRowJournal"' in xaml
        assert 'AutomationProperties.AutomationId="HistoryRowIntention"' in xaml
        # Item 26 moved the ordering into the model, where tier 1 can run it.
        model = self.MODEL.read_text(encoding="utf-8")
        assert "OrderByDescending(s => s.StartedUtc)" in model, "newest first"
        assert "HistoryStats.NewestFirst(S.Sessions)" in self.VM.read_text(encoding="utf-8")


# ============================ History: the record that builds up (item 26)

class TestHistoryRecord:
    """
    Overhaul item 26. History showed only the current week, a 30-day grid with
    a ragged last row, hard-coded date patterns, and rebuilt one row per stored
    sprint on every visit. These pin what replaced each of those.
    """

    DESKTOP = Path(DESKTOP_DIR)
    XAML = DESKTOP / "Views" / "HistoryView.xaml"
    CODE = DESKTOP / "Views" / "HistoryView.xaml.cs"
    VM = DESKTOP / "ViewModels" / "HistoryViewModel.cs"
    MODEL = DESKTOP / "Models" / "HistoryStats.cs"

    def _read(self, path: Path) -> str:
        return path.read_text(encoding="utf-8-sig")

    # ------------------------------------------------- dates in the PC's format

    def test_no_date_or_time_pattern_is_hard_coded_on_history(self):
        """
        The bug: "{started:ddd d MMM}, {started:HH:mm}" and three more like it,
        so a PC set to 2:05 PM and Nov 14 read 14:05 and 14 Nov.
        """
        vm = self._read(self.VM)
        for pattern in ("HH:mm", "d MMM", ":ddd", "MMM yyyy", "hh:mm"):
            assert pattern not in vm, \
                f"History formats a date with a fixed {pattern!r}; use HistoryDates"
        assert "HistoryDates.DayTime(" in vm, "a sprint's heading goes through the helper"
        assert "HistoryDates.Range(" in vm, "the week and heatmap ranges go through the helper"
        assert "HistoryDates.Date(" in vm, "the day a milestone was earned goes through the helper"

    def test_the_helper_formats_in_the_current_culture(self):
        model = self._read(self.MODEL)
        helper = model.split("public static class HistoryDates", 1)[1]
        assert "CultureInfo.CurrentCulture" in helper
        assert "InvariantCulture" not in helper, "the PC's format, not a fixed one"
        assert "HH" not in helper and "hh" not in helper
        # Since overhaul item 20 the time and the short date are TimeText's,
        # the one helper the whole app uses; History keeps weekdays and ranges.
        assert "TimeText.Time(local, culture)" in helper and "TimeText.Date(local, culture)" in helper
        shared = (Path(DESKTOP_DIR) / "Models" / "TimeText.cs").read_text(encoding="utf-8-sig")
        assert "CultureInfo.CurrentCulture" in shared
        assert 'ToString("t"' in shared, "the short time pattern follows the PC's 12 or 24 hour clock"

    # ---------------------------------------------------------- week navigation

    def test_the_week_card_keeps_its_ids_and_gains_the_navigation(self):
        xaml = self._read(self.XAML)
        for automation_id in ("WeekRangeText", "WeekFocusHours", "WeekSprintsValue",
                              "WeekDistractionsValue", "WeekTitleText"):
            assert f'AutomationProperties.AutomationId="{automation_id}"' in xaml, automation_id
        for automation_id, name in (("WeekPreviousButton", "Previous week"),
                                    ("WeekNextButton", "Next week"),
                                    ("WeekThisWeekButton", "Back to this week")):
            button = re.search(
                r'<Button\b(?=[^>]*AutomationProperties\.AutomationId="' + automation_id + r'")[^>]*>',
                xaml, re.S)
            assert button, f"{automation_id} must be a real button"
            assert f'AutomationProperties.Name="{name}"' in button.group(0), \
                "an icon button has to say what it does"
            assert 'IsTabStop="False"' not in button.group(0)

    def test_next_week_is_disabled_on_this_week_and_previous_on_the_first(self):
        xaml = self._read(self.XAML)
        nxt = re.search(r'<Button\b(?=[^>]*AutomationId="WeekNextButton")[^>]*>', xaml, re.S).group(0)
        prev = re.search(r'<Button\b(?=[^>]*AutomationId="WeekPreviousButton")[^>]*>', xaml, re.S).group(0)
        back = re.search(r'<Button\b(?=[^>]*AutomationId="WeekThisWeekButton")[^>]*>', xaml, re.S).group(0)
        assert 'IsEnabled="{Binding CanShowNextWeek}"' in nxt
        assert 'IsEnabled="{Binding CanShowPreviousWeek}"' in prev
        assert "{Binding CanShowNextWeek, Converter={StaticResource BoolVis}}" in back, \
            "the way back shows only while an earlier week is on screen"
        vm = self._read(self.VM)
        assert "CanShowNextWeek = _weeksBack > 0;" in vm
        assert "CanShowPreviousWeek = _weeksBack < _weeksBackLimit;" in vm
        assert "Math.Clamp(weeksBack, 0, _weeksBackLimit)" in vm, \
            "a week before the first sprint, or one not started, is never shown"

    def test_a_visit_opens_on_this_week(self):
        vm = self._read(self.VM)
        refresh = vm.split("public void Refresh()", 1)[1]
        assert "ShowWeek(0);" in refresh, "History always opens on the current week"

    # ------------------------------------------------------------- all time

    def test_the_all_time_line_is_on_the_page_and_hidden_when_empty(self):
        xaml = self._read(self.XAML)
        for automation_id, binding in (("AllTimeText", "AllTimeText"), ("BestWeekText", "BestWeekText")):
            block = re.search(
                r'<TextBlock\b(?=[^>]*AutomationProperties\.AutomationId="' + automation_id + r'")[^>]*>',
                xaml, re.S)
            assert block, f"{automation_id} must be a TextBlock on History"
            assert f'Text="{{Binding {binding}}}"' in block.group(0)
            assert f"{{Binding {binding}, Converter={{StaticResource NonEmptyVis}}}}" in block.group(0), \
                "a new user is not shown an empty all-time line"
            assert "AutomationProperties.Name" not in block.group(0), \
                "a Name override would hide the figures from a screen reader (#222)"

    def test_the_all_time_figures_come_from_the_stored_sprints(self):
        vm = self._read(self.VM)
        assert "HistoryStats.Overall(S.Sessions)" in vm
        model = self._read(self.MODEL)
        overall = model.split("public static AllTime Overall", 1)[1].split("\n    }", 1)[0]
        assert "WeekStart(DayOf(s))" in overall, "the best week is a Monday-to-Sunday week in local time"
        for forbidden in ("MomentumScore", "CurrentStreak", "BlocksToday", "DateTime.Now"):
            assert forbidden not in overall

    # ----------------------------------------------------------- the heatmap

    def test_the_heatmap_is_whole_weeks_from_monday(self):
        """
        The bug: `start = todayLocal.Date.AddDays(-(days - 1))` with 30 days in
        a seven-column grid, so the last row held two cells and the first
        column was a different weekday every morning.
        """
        model = self._read(self.MODEL)
        heatmap = model.split("public static IReadOnlyList<Cell> Heatmap", 1)[1].split("\n    }", 1)[0]
        assert "WeekStart(today).AddDays(-7 * (weeks - 1))" in heatmap, \
            "the grid starts on a Monday"
        assert "AddDays(-(days - 1))" not in heatmap, "a rolling window moves the headings daily"
        assert "weeks * 7" in heatmap, "always whole weeks"
        assert "Future: true" in heatmap, "days still to come are marked, not left out"
        assert "DayOf(s) <= today" in heatmap, "nothing after today is counted"

        xaml = self._read(self.XAML)
        assert '<UniformGrid Columns="7"/>' in xaml
        assert 'Text="Last 5 weeks"' in xaml and "Last 30 days" not in xaml, \
            "the title says what the grid covers"

    def test_days_still_to_come_are_drawn_empty_and_say_so(self):
        xaml = self._read(self.XAML)
        style = xaml.split('x:Key="HeatDayItem"', 1)[1].split("</Style>", 1)[0]
        assert 'BasedOn="{StaticResource HeatCellItem}"' in style, \
            "the cells keep Theme.xaml's shape, focus ring and tooltip"
        assert 'Binding="{Binding IsFuture}" Value="True"' in style
        assert 'ItemContainerStyle="{StaticResource HeatDayItem}"' in xaml
        assert not re.search(r"#[0-9A-Fa-f]{6}", style), "no colour is hard-coded"
        vm = self._read(self.VM)
        assert "still to come" in vm, "an empty future square says why it is empty"

    def test_the_legend_ends_are_minutes(self):
        xaml = self._read(self.XAML)
        for automation_id, binding in (("HeatmapLegendLow", "LegendLowText"),
                                       ("HeatmapLegendHigh", "LegendHighText")):
            block = re.search(
                r'<TextBlock\b(?=[^>]*AutomationProperties\.AutomationId="' + automation_id + r'")[^>]*>',
                xaml, re.S)
            assert block and f'Text="{{Binding {binding}}}"' in block.group(0), \
                f"{automation_id} should show real minutes"
        vm = self._read(self.VM)
        assert "HistoryStats.LegendText(0, peak)" in vm
        assert "HistoryStats.LegendHigh(peak)" in vm

    # ------------------------------------------------- the sprint list (paged)

    def _sprint_list(self) -> str:
        xaml = self._read(self.XAML)
        start = xaml.index('<ItemsControl x:Name="SprintList"')
        return xaml[start:xaml.index("</ItemsControl>", start)]

    def test_the_sprint_list_is_virtualised_and_stays_that_way(self):
        """
        The bug: a plain ItemsControl in the page's StackPanel, which is
        measured with unlimited height, so every row of every stored sprint was
        built on each visit. Each line below is one of the ways virtualisation
        is silently switched off again.
        """
        block = self._sprint_list()
        head = block.split(">", 1)[0]
        assert 'VirtualizingPanel.IsVirtualizing="True"' in head
        assert 'VirtualizingPanel.VirtualizationMode="Recycling"' in head, \
            "rows are reused as the list scrolls, not rebuilt"
        assert re.search(r'MaxHeight="\d+"', head), \
            "without a height limit the list is measured at full height and builds every row"
        assert "<VirtualizingStackPanel/>" in block, "the panel that does the virtualising"
        template = block.split("<ItemsControl.Template>", 1)[1].split("</ItemsControl.Template>", 1)[0]
        assert "<ScrollViewer" in template and 'CanContentScroll="True"' in template, \
            "the list needs its own ScrollViewer scrolling by item; without one nothing virtualises"
        assert "<ItemsPresenter/>" in template
        assert 'CanContentScroll="False"' not in block
        assert "IsGrouping" not in block and "GroupStyle" not in block, "grouping turns it off"
        assert "AlternationCount" not in block, \
            "the first row is marked by the row itself; a recycled container has no stable index"
        assert 'Binding="{Binding IsFirst}" Value="True"' in block

    def test_the_inner_list_can_be_scrolled_from_the_keyboard_and_hands_the_wheel_on(self):
        block = self._sprint_list()
        scroll = re.search(r"<ScrollViewer\b[^>]*>", block, re.S).group(0)
        assert 'Focusable="False"' not in scroll and 'IsTabStop="False"' not in scroll, \
            "the rows are text, so the list itself must take the keyboard"
        assert 'FocusVisualStyle="{StaticResource FocusVisual}"' in scroll
        assert "AutomationProperties.Name=" in scroll
        assert 'PreviewMouseWheel="OnSprintListWheel"' in block
        code = self._read(self.CODE)
        handler = code.split("private void OnSprintListWheel", 1)[1].split("\n    }", 1)[0]
        assert "PageScroll.RaiseEvent" in handler, \
            "at the end of the list the wheel has to scroll the page, not stop dead"

    def test_a_visit_builds_one_page_of_rows_not_one_per_stored_sprint(self):
        vm = self._read(self.VM)
        assert "foreach (var session in S.Sessions" not in vm, \
            "a row for every stored sprint on every visit is what this replaced"
        refresh = vm.split("public void Refresh()", 1)[1]
        assert "_newestFirst = HistoryStats.NewestFirst(S.Sessions);" in refresh
        assert "Rows.Clear();\n        ShowEarlierRows();" in refresh, "a visit starts again from one page"
        more = vm.split("private void ShowEarlierRows()", 1)[1].split("\n    }", 1)[0]
        assert "HistoryStats.NextShown(Rows.Count, _newestFirst.Count)" in more
        assert "Rows.Clear" not in more, "showing more adds under the rows already there"
        model = self._read(self.MODEL)
        assert re.search(r"PageSize = \d{2};", model), "a page is tens of rows, not hundreds"

    def test_paging_never_deletes_a_stored_sprint(self):
        for path in (self.VM, self.MODEL):
            source = self._read(path)
            for forbidden in ("Sessions.Remove", "Sessions.Clear", "Sessions.RemoveAt",
                              "Sessions.RemoveAll", "Sessions.RemoveRange", "Sessions ="):
                assert forbidden not in source, f"{path.name} must never drop a stored sprint"
        model = self._read(self.MODEL)
        newest = model.split("NewestFirst(IEnumerable<FocusSession> sessions)", 1)[1].split(";", 1)[0]
        assert ".ToList()" in newest and ".Sort(" not in newest, "a new list; the stored one is not reordered"

    def test_show_earlier_is_a_button_with_a_count_beside_it(self):
        xaml = self._read(self.XAML)
        button = re.search(
            r'<Button\b(?=[^>]*AutomationProperties\.AutomationId="HistoryShowEarlierButton")[^>]*>',
            xaml, re.S)
        assert button and 'Content="Show earlier sprints"' in button.group(0)
        assert 'Command="{Binding ShowEarlierCommand}"' in button.group(0)
        assert "BtnPrimary" not in button.group(0), "History has no Primary action"
        assert 'AutomationProperties.AutomationId="HistoryShownText"' in xaml
        assert "{Binding HasEarlierRows, Converter={StaticResource BoolVis}}" in xaml, \
            "the button goes once every sprint is showing"

    # --------------------------------------------------------- the empty state

    def test_the_empty_page_points_to_the_next_action(self):
        """A new user with no sprints is told what will be here and given the way to Today."""
        xaml = self._read(self.XAML)
        text = re.search(
            r'<TextBlock\b(?=[^>]*AutomationProperties\.AutomationId="HistoryEmptyText")[^>]*>',
            xaml, re.S).group(0)
        assert "No sprints yet" in text and "Today" in text
        assert "{Binding HasNoRows, Converter={StaticResource BoolVis}}" in text
        button = re.search(
            r'<Button\b(?=[^>]*AutomationProperties\.AutomationId="HistoryEmptyTodayButton")[^>]*>',
            xaml, re.S)
        assert button, "the empty state needs a control that goes to Today"
        assert 'Command="{Binding GoToTodayCommand}"' in button.group(0)
        assert "{Binding HasNoRows, Converter={StaticResource BoolVis}}" in button.group(0), \
            "it shows only while there is nothing to list"
        assert "BtnPrimary" not in button.group(0) and 'IsTabStop="False"' not in button.group(0)
        vm = self._read(self.VM)
        assert "GoToTodayCommand = new RelayCommand(() => _main.CurrentPage = AppPage.Today);" in vm

    def test_an_empty_history_shows_no_row_of_zeros_or_dead_controls(self):
        xaml = self._read(self.XAML)
        assert "{Binding HasEarlierRows, Converter={StaticResource BoolVis}}" in xaml
        assert "{Binding AllTimeText, Converter={StaticResource NonEmptyVis}}" in xaml
        model = self._read(self.MODEL)
        assert 'if (all.FirstDay is not { } first) return "";' in model
        limit = model.split("public static int WeeksBackToFirst", 1)[1].split("\n    }", 1)[0]
        assert "if (first is null) return 0;" in limit, \
            "with no sprints Previous week is disabled rather than leading to empty weeks"

    def test_the_new_copy_is_calm_and_uses_the_word_list(self):
        strings = []
        for path in (self.XAML, self.MODEL, self.VM):
            source = self._read(path)
            lines = [line for line in source.splitlines()
                     if not line.lstrip().startswith(("//", "///", "*", "<!--"))]
            strings += re.findall(r'(?:Text|Content|Name|ToolTip)="([^"{][^"]*)"', "\n".join(lines))
        model = self._read(self.MODEL)
        for name in ("WeekTitle", "AllTimeText", "BestWeekText", "ShownText", "LegendHigh",
                     "LegendDescription"):
            body = model.split(f"public static string {name}(", 1)[1].split("\n    }", 1)[0]
            strings += re.findall(r'"([^"\n]{3,})"', re.sub(r"\{[^}]*\}", " ", body))
        copy = " ".join(strings).lower()
        for forbidden in ("!", "session", "pomodoro", "blacklist", "streak broken", "failed"):
            assert forbidden not in copy, f"{forbidden!r} is not in Basalt's voice"
        for expected in ("previous week", "next week", "back to this week", "show earlier sprints",
                         "go to today", "all time", "best week so far"):
            assert expected in copy, f"{expected!r} is missing from History"
