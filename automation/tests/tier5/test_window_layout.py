# Split by tools/split_tests.py; edit this area directly after merge.
"""Tier 5: window layout."""

from __future__ import annotations
import re
from pathlib import Path
import pytest
from config import APP_EXE, DESKTOP_DIR, SERVER_DIR, TEST_BLOCK_APP, WEBSITE_DIR



class TestSmallScreenLayout:
    """
    The window's minimum size was 900x620, which didn't fit on small laptops
    or split-screen layouts. The adaptive layout must collapse the nav rail to
    icons and scale the dial down for short windows.
    """

    @staticmethod
    def read(*parts) -> str:
        return (Path(DESKTOP_DIR).joinpath(*parts)).read_text(encoding="utf-8")

    def test_main_window_min_size_allows_small_screens(self):
        xaml = self.read("MainWindow.xaml")
        assert 'MinHeight="540"' in xaml, "MinHeight must be 540 to fit small screens"
        assert 'MinWidth="800"' in xaml, "MinWidth must be 800 to fit small screens"
        assert 'MinHeight="620"' not in xaml, "old MinHeight 620 must be replaced"
        assert 'MinWidth="900"' not in xaml, "old MinWidth 900 must be replaced"

    def test_today_view_has_adaptive_layout_elements(self):
        xaml = self.read("Views", "TodayView.xaml")
        assert 'x:Name="PageScroll" VerticalScrollBarVisibility="Auto"' in xaml
        assert 'x:Name="RingScale"' in xaml
        assert xaml.index('x:Name="RingArea"') < xaml.index('x:Name="NowSide"') < xaml.index('x:Name="MomentumCard"')
        assert 'x:Name="SideColumn"' not in xaml

    def test_today_view_code_behind_handles_size_changes(self):
        cs = self.read("Views", "TodayView.xaml.cs")
        assert "OnSizeChanged(object sender, SizeChangedEventArgs e) => FitTimer()" in cs
        assert "Math.Clamp(ActualHeight" in cs
        assert "RingScale.Width = RingScale.Height = size" in cs
        assert "StartButton.Height = compact" in cs

    @pytest.mark.parametrize("view", ["MainWindow", "Views/TodayView"])
    def test_resizing_never_overwrites_a_visibility_binding(self, view):
        """
        The first draft set NavBuyButton.Visibility from OnSizeChanged. A local
        value replaces the element's {Binding IsNotPro} binding, so after one
        resize a paying customer saw "Buy Basalt" again. Code-behind may
        only toggle Visibility on elements whose Visibility isn't data-bound.
        """
        import re

        xaml = self.read(*f"{view}.xaml".split("/")).replace("\ufeff", "")
        cs = self.read(*f"{view}.xaml.cs".split("/"))

        toggled = set(re.findall(r"\b(\w+)\.Visibility\s*=", cs))
        if view == "MainWindow":
            assert toggled, "MainWindow.xaml.cs no longer toggles visibility; update this test"

        for name in toggled:
            start = xaml.find(f'x:Name="{name}"')
            assert start >= 0, f"{view}.xaml.cs toggles {name}, which isn't in the XAML"
            element = xaml[xaml.rfind("<", 0, start):xaml.find(">", start)]
            assert "Visibility=\"{Binding" not in element, \
                f"{name} has a Visibility binding that {view}.xaml.cs overwrites"

    def test_the_buy_button_keeps_its_paid_user_binding(self):
        xaml = self.read("MainWindow.xaml").replace("\ufeff", "")
        start = xaml.find('AutomationId="GetProNavButton"')
        element = xaml[xaml.rfind("<", 0, start):xaml.find(">", start)]
        # #431: BuyVisible is IsNotPro and no sprint running; still a binding.
        assert "{Binding BuyVisible" in element


class TestBlockedAppsRowSwitchNotClipped:
    """
    PR #182 review (§4): the per-app enable/disable switch in the Blocked
    Apps list was clipped by the card's right edge, because the row's Auto
    columns (icon, "blocked N x" stat, Remove, switch) and their spacing
    asked for more width than the card had.

    Plans (#433) moved the list into an open blocklist, whose list column is
    at least AdaptiveColumns' MinColumnWidth wide, and the row lost its stat
    column (the count joined the process caption). The same promise holds:
    the row's fixed widths and spacing, plus the name's minimum, fit that
    column, so the switch and Remove are never cut off. The numbers are read
    from the live XAML rather than reimplementing WPF's layout.
    """

    VIEW = Path(DESKTOP_DIR) / "Views" / "BlockedAppsView.xaml"
    # Remove is a quiet button: about 50 px of label at 14 px plus BtnQuiet's
    # 12 px padding either side. Generous on purpose.
    REMOVE_WIDTH = 80
    SWITCH_WIDTH = 40

    def _row(self) -> str:
        text = self.VIEW.read_text(encoding="utf-8")
        return text.split('AutomationProperties.AutomationId="BlockedAppsList"', 1)[1].split("</ListBox>", 1)[0]

    def test_the_row_fits_the_narrowest_list_column(self):
        text = self.VIEW.read_text(encoding="utf-8")
        column = int(re.search(r'<inf:AdaptiveColumns MinColumnWidth="(\d+)"', text).group(1))
        row = self._row()
        padding = int(re.search(r'Style="\{StaticResource RowCard\}" Padding="(\d+),', row).group(1))
        icon = re.search(r'Grid Grid\.Column="0" Width="(\d+)" Height="\d+" Margin="0,0,(\d+),0"', row)
        name_min = int(re.search(r'<ColumnDefinition Width="\*" MinWidth="(\d+)"/>', row).group(1))
        switch_margin = int(re.search(
            r'Style="\{StaticResource Switch\}"\s*\n\s*VerticalAlignment="Center" Margin="(\d+),0,0,0"', row).group(1))
        remove_margin = int(re.search(
            r'Style="\{StaticResource BtnQuiet\}" Content="Remove"\s*\n\s*Margin="(\d+),', row).group(1))
        needed = (2 * padding + 2 + int(icon.group(1)) + int(icon.group(2)) + name_min
                  + switch_margin + self.SWITCH_WIDTH + remove_margin + self.REMOVE_WIDTH)
        assert needed <= column, (
            f"an app's row needs {needed}px but the list column can be {column}px: "
            "the switch or Remove would be clipped (PR #182 review)")

    def test_remove_is_quiet_not_red_on_every_row(self):
        """#433: no red Remove on every row; removing happens inside Edit."""
        row = self._row()
        assert 'Style="{StaticResource BtnQuiet}" Content="Remove"' in row
        assert "BtnDanger" not in row

class TestAppAdaptsToItsWindow:
    """
    #189. Miles saw clipped nav icons, and two pages (Sleep Blocking,
    Settings) that sat in a narrow centred column instead of using the window.
    A render-kit sweep of main at six sizes, 1920x1040 down to the 800x540
    minimum, found the rest: fixed side columns on Today and Blocked Apps,
    breakpoints read from the window instead of the view, a picker that cut
    app names short at every size, and Blocked Apps clipping its Remove
    buttons below about 780px. DESIGN_SYSTEM.md §4 now records the rules;
    these tests hold them.
    """

    THEME = Path(DESKTOP_DIR) / "Styles" / "Theme.xaml"
    VIEWS = Path(DESKTOP_DIR) / "Views"

    def _read(self, path: Path) -> str:
        return path.read_text(encoding="utf-8-sig")

    def _style(self, key: str, path: Path | None = None) -> str:
        xaml = self._read(path or self.THEME)
        start = xaml.index(f'x:Key="{key}"')
        return xaml[start:xaml.index("</Style>", start)]

    def test_nav_rows_leave_room_for_their_icons(self):
        """BtnBase fixes Height=40; NavButton added Padding 16,12, leaving a
        16px box for a 20px icon, which clipped it at the top and bottom."""
        nav = self._style("NavButton")
        height = float(re.search(r'Property="Height" Value="([\d.]+)"', nav).group(1))
        padding = re.search(r'Property="Padding" Value="([\d.,]+)"', nav).group(1).split(",")
        vertical = float(padding[1]) if len(padding) >= 2 else float(padding[0])
        icons = Path(DESKTOP_DIR) / "Styles" / "Icons.xaml"
        icon = float(re.search(r'Property="Height" Value="([\d.]+)"', self._style("Icon", icons)).group(1))
        assert height - 2 * vertical >= icon, (
            f"a nav row {height}px tall with {vertical}px vertical padding has "
            f"{height - 2 * vertical}px for a {icon}px icon")



    def test_breakpoints_read_the_space_the_view_has(self):
        """Keyed on the window, a view couldn't respond to its own width."""
        window_xaml = self._read(Path(DESKTOP_DIR) / "MainWindow.xaml")
        assert '<Grid x:Name="RootGrid" SizeChanged="OnSizeChanged">' in window_xaml
        assert 'SizeChanged="OnSizeChanged"\n' not in window_xaml.split("<Grid", 1)[0], (
            "the rail breakpoint belongs on the root grid, not the window")
        source = (self.VIEWS / "TodayView.xaml.cs").read_text(encoding="utf-8")
        assert "ActualHeight" in source and "Window.GetWindow" not in source

    def test_blocked_apps_stacks_and_scrolls_when_narrow(self):
        """Side by side below ~780px, the list clipped its Remove buttons; split
        into fixed halves, a short window showed no rows at all (#189). Since
        #433 the blocklist is part of Plans: the page is the one thing that
        scrolls, and an open blocklist stacks its list over the picker when
        the two don't fit side by side."""
        plans = self._read(self.VIEWS / "PlansView.xaml")
        assert '<ScrollViewer x:Name="PageScroll" VerticalScrollBarVisibility="Auto"' in plans
        blocked = self._read(self.VIEWS / "BlockedAppsView.xaml")
        assert "<ScrollViewer" not in blocked, "a section scrolling on its own traps the wheel (#377)"
        assert '<inf:AdaptiveColumns MinColumnWidth="340" MaxColumns="2"' in blocked

    def test_the_adaptive_panel_counts_columns_by_width(self):
        """The panel's column count: as many as keep each at MinColumnWidth,
        between one and MaxColumns, and one for an unusable width."""
        source = (Path(DESKTOP_DIR) / "Infrastructure" / "AdaptiveColumns.cs").read_text(encoding="utf-8")
        assert "Math.Floor((width + spacing) / (minColumnWidth + spacing))" in source
        assert "Math.Clamp(fit, 1, Math.Max(1, maxColumns))" in source
        assert "double.IsInfinity(width)" in source, "an infinite width must fall back to one column"

    def test_today_facts_share_one_line_style(self):
        """The counters' numbers once sat higher than their labels. #431
        removed the three counters; today's facts are one line in the
        Momentum card, in one style beside the streak."""
        today = self._read(self.VIEWS / "TodayView.xaml")
        for binding in ("TodayFactsText", "StreakText"):
            tag = re.search(r'<TextBlock Text="\{Binding ' + binding + r'\}"[^>]*>', today, re.S).group(0)
            assert 'Style="{StaticResource Caption}"' in tag and 'FontSize="13"' in tag, binding


# ============================== the window opens inside the work area (#296)

class TestTheWindowFitsTheWorkArea296:
    """
    The main window asked for 1180 × 760 with CenterScreen and never checked
    the monitor, so on a 768 px-tall screen its title bar sat above the top
    and its bottom under the taskbar (VM bench, 1.0.9 RC). Start-up and every
    return from the tray now run FitToWorkArea, which goes through the pure
    WindowFit rule tier 1 mirrors.
    """

    WINDOW = Path(DESKTOP_DIR) / "MainWindow.xaml.cs"

    def member(self, code: str, signature: str) -> str:
        parts = code.split(signature, 1)
        assert len(parts) == 2, f"{signature} not found in MainWindow.xaml.cs"
        return parts[1].split("\n    }")[0]

    def test_start_up_and_tray_restore_fit_the_window(self):
        code = self.WINDOW.read_text(encoding="utf-8")
        assert "FitToWorkArea();" in self.member(code, "protected override void OnSourceInitialized(EventArgs e)")
        restore = self.member(code, "private void RestoreFromTray()")
        assert "FitToWorkArea();" in restore
        # Overhaul item 28: only out of minimised, and back to what it was;
        # setting Normal every time un-maximised a maximised window.
        unminimise = "if (WindowState == WindowState.Minimized) WindowState = _stateBeforeMinimize;"
        assert restore.index(unminimise) < restore.index("FitToWorkArea();"), \
            "fit after restoring: a maximised or minimised window is skipped"
        assert "WindowState = WindowState.Normal;" not in restore

    def test_it_uses_the_monitors_work_area_not_the_whole_screen(self):
        fit = self.member(self.WINDOW.read_text(encoding="utf-8"), "private void FitToWorkArea()")
        assert "MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST)" in fit
        assert "info.rcWork" in fit and "info.rcMonitor" not in fit
        assert "TransformFromDevice" in fit, "the work area is in device pixels; the window in DIPs"
        assert "WindowFit.Fit(current, workArea, MinWidth, MinHeight)" in fit


# ================================================ the Today declutter (#147)

class TestTodayDeclutter147:
    """
    The competitor gap analysis (2026-10-05) found Today stacked the timer,
    six length chips, three shields, a cycle row, an intention box and the
    momentum essay in one column, with Start sprint lost among them. Idle,
    Today is now the timer, the templates and Start; the pickers fold behind
    one summary line, and the momentum rule lives on History.
    """

    TODAY = Path(DESKTOP_DIR) / "Views" / "TodayView.xaml"
    HISTORY = Path(DESKTOP_DIR) / "Views" / "HistoryView.xaml"
    VM = Path(DESKTOP_DIR) / "ViewModels" / "TodayViewModel.cs"
    # #431 moved the fold into the setup panel (Views/SetupPanel.xaml), opened
    # by Set up. The shield level and its explanation stay on Today, next to
    # Start, so they moved from PICKERS to ALWAYS_SHOWN.
    PANEL = Path(DESKTOP_DIR) / "Views" / "SetupPanel.xaml"
    PICKERS = ('AutomationId="SprintLength_15"', 'AutomationId="SprintLength_Custom"',
               'AutomationId="CustomMinutesInput"', 'AutomationId="Cycle_Off"',
               'AutomationId="Cycle_4"', 'AutomationId="CycleDescriptionText"',
               "StringFormat=TodayProfile_{0}")
    # Warnings about the shield in use, the shield level itself, the
    # blocklist's name, the intention and Start: never folded away.
    ALWAYS_SHOWN = ("SealedRestartHint", "SoftHardKillHint", "TodayProfileCaption",
                    "IntentionInput", "StartSprintButton", "Shield_Soft", "Shield_Firm",
                    "Shield_Sealed", "ShieldDescriptionText")

    def _fold(self):
        xaml = self.TODAY.read_text(encoding="utf-8")
        window = (Path(DESKTOP_DIR) / "MainWindow.xaml").read_text(encoding="utf-8")
        host = re.search(r"<views:SetupPanel\b[^>]*/>", window, re.S)
        assert host and 'Visibility="{Binding SprintOptionsVisible, Converter={StaticResource BoolVis}}"' in host.group(0), \
            "one fold, the setup panel, bound to SprintOptionsVisible"
        return xaml, self.PANEL.read_text(encoding="utf-8")

    def test_the_pickers_are_in_the_fold(self):
        xaml, fold = self._fold()
        for picker in self.PICKERS:
            assert picker in fold, picker
            assert picker not in xaml, f"{picker} must be in the setup panel, not on Today"

    def test_warnings_start_and_intention_remain_reachable_when_options_are_collapsed(self):
        xaml, fold = self._fold()
        for auto_id in self.ALWAYS_SHOWN:
            assert f'AutomationId="{auto_id}"' in xaml, auto_id
            assert f'AutomationId="{auto_id}"' not in fold, f"{auto_id} must not be folded away"

    def test_the_fold_starts_closed_and_never_hides_why_start_is_off(self):
        code = " ".join(self.VM.read_text(encoding="utf-8").split())
        assert "private bool _sprintOptionsOpen;" in code, "closed until Change"
        assert "SprintOptionsRowVisible && (_sprintOptionsOpen || CustomMinutesErrorVisible)" in code, \
            "an invalid custom length keeps the pickers, and its error, on screen"
        assert "public bool SprintOptionsRowVisible => !IsRunning && !IsOnBreak;" in code

    def test_the_summary_reads_what_start_reads(self):
        code = " ".join(self.VM.read_text(encoding="utf-8").split())
        # #431: the line no longer names the shield, whose selector sits under it.
        assert ("SprintOptionsCopy.Summary( IsCustomSelected && !IsCustomMinutesValid ? 0 : SelectedMinutes, "
                "CycleSprints)") in code
        for declaration in ("public int CycleSprints", "public int SelectedMinutes"):
            body = code.split(declaration, 1)[1].split(" public ", 1)[0]
            assert "Raise(nameof(SprintOptionsSummary));" in body, f"{declaration} must refresh the line"


    def test_the_link_scrolls_the_rule_into_view(self):
        """
        VM bench on #330: at 1024x768 the opened rule sat below the week's
        figures and the heatmap, so the link looked dead. The request waits
        until History is showing, then scrolls after layout.
        """
        vm = " ".join((Path(DESKTOP_DIR) / "ViewModels" / "HistoryViewModel.cs").read_text(encoding="utf-8").split())
        view = " ".join((Path(DESKTOP_DIR) / "Views" / "HistoryView.xaml.cs").read_text(encoding="utf-8").split())
        show = vm.split("public void ShowExplainer()", 1)[1].split("}", 1)[0]
        assert "ExplainerVisible = true;" in show and "ExplainerScrollPending = true;" in show
        assert 'x:Name="MomentumCard"' in self.HISTORY.read_text(encoding="utf-8")
        assert "IsVisibleChanged += (_, _) => ScrollToExplainerIfAsked();" in view, "acts once History shows"
        scroll = view.split("private void ScrollToExplainerIfAsked()", 1)[1]
        assert "!IsVisible) return;" in scroll, "a collapsed page cannot scroll"
        assert "MomentumCard.BringIntoView()" in scroll and "DispatcherPriority.Loaded" in scroll

    def test_the_driver_opens_the_fold_only_for_todays_pickers(self):
        from desktop.app_controller import is_sprint_option
        for auto_id in ("SprintLength_25", "Cycle_2", "CustomMinutesInput",
                        "TodayProfile_School", "TodayBlocklistDropdown"):
            assert is_sprint_option(auto_id), auto_id
        # #431: the shield level stays on Today, so the driver closes the panel for it.
        for auto_id in ("TemplateShield_Soft", "TemplateCycle_2", "FirstRunShield_Sealed",
                        "StartSprintButton", "SprintOptionsToggle", "IntentionInput",
                        "Shield_Firm", "ShieldDescriptionText", "SetupPanelDone"):
            assert not is_sprint_option(auto_id), auto_id


class TestTodayPolishFromThe1011VmRun:
    """
    #347 and #290: three findings from the 1.0.11 VM run, and Today's stats
    going stale overnight. Each test fails against 1.0.10's code.
    """

    VIEWS = Path(DESKTOP_DIR) / "Views"
    THEME = Path(DESKTOP_DIR) / "Styles" / "Theme.xaml"
    MAIN_VM = Path(DESKTOP_DIR) / "ViewModels" / "MainViewModel.cs"
    TODAY_VM = Path(DESKTOP_DIR) / "ViewModels" / "TodayViewModel.cs"
    OVERLAY = Path(DESKTOP_DIR) / "Views" / "SoftOverlayWindow.xaml.cs"

    def _xaml_files(self):
        return sorted(self.VIEWS.glob("*.xaml")) + [Path(DESKTOP_DIR) / "MainWindow.xaml"]

    def test_no_shadowed_card_has_a_translucent_background(self):
        """
        The Card style's DropShadowEffect is drawn from the alpha of all the
        element's content, so a Card painted with the translucent PrimarySoft
        cast a blurred shadow from every line of text and both buttons of the
        heads-up card. A tinted card is CardTinted, which keeps the shadow on
        an opaque layer.
        """
        offenders = []
        for path in self._xaml_files():
            text = path.read_text(encoding="utf-8")
            for tag in re.findall(r"<Border\b[^>]*>", text, flags=re.S):
                if 'Style="{StaticResource Card}"' in tag and "PrimarySoft" in tag:
                    offenders.append(f"{path.name}: {' '.join(tag.split())[:120]}")
        assert not offenders, offenders

    def test_the_tinted_card_shadows_an_opaque_surface(self):
        theme = self.THEME.read_text(encoding="utf-8")
        style = theme.split('<Style x:Key="CardTinted"', 1)[1].split("</Style>", 1)[0]
        # #430: the opaque layer is the E1 surface, and the shadow is the
        # generated ShadowE1 on that layer, set as an attribute.
        tags = re.findall(r"<Border\b[^>]*>", style, flags=re.S)
        outer_tag, inner_tag = tags[0], tags[1]
        assert 'Background="{DynamicResource Elev1Surface}"' in outer_tag, \
            "the shadow must sit on the opaque surface, not on the tint"
        assert "Effect=" in outer_tag and "Effect=" not in inner_tag, \
            "only the opaque outer layer casts the shadow"
        assert 'Background="{DynamicResource PrimarySoft}"' in inner_tag
        heads_up = (self.VIEWS / "TodayView.xaml").read_text(encoding="utf-8")
        card = heads_up.split("HeadsUpVisible", 1)[0].rsplit("<", 1)[1]
        assert card.startswith('ContentControl Style="{StaticResource CardTinted}"'), card[:80]

    def test_the_website_notice_counts_its_minutes_down(self):
        """It showed the minutes left when it opened and never again (328-notice-youtube.png)."""
        handler = self.MAIN_VM.read_text(encoding="utf-8").split("private void OnSoftForeground", 1)[1]
        handler = handler.split("\n    }", 1)[0]
        assert "SoftOverlayCopy.TimeLeft(Today.Remaining)" not in handler, \
            "a string worked out once can't count down"
        assert "() => Today.Remaining" in handler
        overlay = self.OVERLAY.read_text(encoding="utf-8")
        configure = overlay.split("public void Configure(", 1)[1].split("\n    }", 1)[0]
        assert "Func<TimeSpan> remaining" in configure
        ticks = re.search(r"_timeLeftTimer\.Tick \+= .*ShowTimeLeft\(remaining\(\)", configure)
        assert ticks, "a timer must re-read the time left while the notice is up"
        shown = overlay.split("private void ShowTimeLeft(", 1)[1].split("\n    }", 1)[0]
        assert "SoftOverlayCopy.Clock(remaining)" in shown and "SoftOverlayCopy.TimeLeft(remaining)" in shown
        closed = overlay.split("protected override void OnClosed", 1)[1].split("\n    }", 1)[0]
        assert "_timeLeftTimer?.Stop();" in closed

    def test_the_blocked_apps_counter_is_not_zero_padded(self):
        """#347's "01 apps". Since #433 each blocklist's row says its count
        ("1 app", "3 apps"), worded in BlocklistCopy.AppCount."""
        xaml = (self.VIEWS / "BlockedAppsView.xaml").read_text(encoding="utf-8")
        assert "StringFormat={}{0:00}" not in xaml, '"01 apps"'
        assert 'Text="apps on the shield"' not in xaml, "the label must agree with the count"
        assert 'Text="{Binding CountText}"' in xaml
        vm = (Path(DESKTOP_DIR) / "ViewModels" / "BlockedAppsViewModel.cs").read_text(encoding="utf-8")
        assert "public string CountText => BlocklistCopy.AppCount(Profile.Apps.Count);" in vm
        copy = (Path(DESKTOP_DIR) / "Models" / "BlocklistCopy.cs").read_text(encoding="utf-8")
        assert '1 => "1 app",' in copy and '_ => $"{count} apps",' in copy

    def test_todays_stats_move_to_the_new_day_while_left_open(self):
        """#290: idle on Today across midnight, nothing re-ran RefreshStats."""
        main = self.MAIN_VM.read_text(encoding="utf-8")
        assert re.search(r"Scheduler\.Ticked \+= \(_, now\) => Today\.RefreshStatsOnNewDay\(now\);", main)
        today = self.TODAY_VM.read_text(encoding="utf-8")
        on_new_day = today.split("public void RefreshStatsOnNewDay(DateTime nowUtc)", 1)[1].split("\n    }", 1)[0]
        assert "nowUtc.ToLocalTime().Date == _statsDay" in on_new_day, "the day is the local one"
        assert "RefreshStats();" in on_new_day
        refresh = today.split("public void RefreshStats()", 1)[1].split("\n    }", 1)[0]
        assert "_statsDay = today;" in refresh


# ============================== the window remembers where it was (overhaul item 28)

class TestTheWindowRemembersItsPlacement:
    """
    The window opened centred at 1180 x 760 on every launch, and coming back
    from the tray set it to Normal, un-maximising it. Size, position and the
    maximised state are saved on close and on hide to the tray, and restored
    through the pure WindowPlacement rule (tier 1 runs it) before the first
    draw, with FitToWorkArea still run after it.
    """

    WINDOW = Path(DESKTOP_DIR) / "MainWindow.xaml.cs"

    def member(self, signature: str) -> str:
        parts = self.WINDOW.read_text(encoding="utf-8").split(signature, 1)
        assert len(parts) == 2, f"{signature} not found in MainWindow.xaml.cs"
        return parts[1].split("\n    }")[0]

    def test_start_up_restores_then_fits_then_maximises(self):
        init = self.member("protected override void OnSourceInitialized(EventArgs e)")
        assert init.index("RestorePlacement();") < init.index("FitToWorkArea();") \
            < init.index("if (_openMaximized) WindowState = WindowState.Maximized;"), \
            "placed first, so it maximises on the monitor it was on, and fitted in between as a second check"

    def test_the_saved_rectangle_is_checked_against_every_monitor(self):
        restore = self.member("private void RestorePlacement()")
        assert "Models.WindowPlacement.Restore(saved, WorkAreas(), MinWidth, MinHeight)" in restore
        assert "catch (Exception ex)" in restore, "a failure must leave the default placement, not stop the launch"
        areas = self.member("private List<Models.ScreenRect> WorkAreas()")
        assert "EnumDisplayMonitors(" in areas and "info.rcWork" in areas and "info.rcMonitor" not in areas
        assert "TransformFromDevice" in areas, "work areas are in device pixels; the window in DIPs"

    def test_the_unmaximised_rectangle_is_what_is_saved(self):
        remember = self.member("private void RememberPlacement()")
        assert "RestoreBounds" in remember, "while maximised or minimised, Left and Top are not the window's own"
        assert "if (!IsLoaded" in remember, "a window never shown (a tray start) has nothing to note"
        assert "_stateBeforeMinimize" in remember, "closed while minimised, it was still a maximised window"
        assert "Models.WindowPlacement.IsUsable(rect)" in remember

    def test_it_is_saved_on_close_and_on_hide_to_the_tray(self):
        closing = self.member("protected override void OnClosing(CancelEventArgs e)")
        hide = closing.split("e.Cancel = true;")[1].split("return;")[0]
        assert hide.index("RememberPlacement();") < hide.index("Vm.SaveSettings();") < hide.index("Hide();")
        assert closing.count("RememberPlacement();") == 2
        final = closing.split("RememberPlacement();")[2]
        assert "if (Vm?.SkipSaveOnExit != true) Vm?.SaveSettings();" in final, \
            "Delete everything must still not write the settings back (#271)"

    def test_the_settings_hold_the_placement(self):
        settings = (Path(DESKTOP_DIR) / "Models" / "AppSettings.cs").read_text(encoding="utf-8")
        for name in ("WindowLeft", "WindowTop", "WindowWidth", "WindowHeight"):
            assert f"public double? {name} {{ get; set; }}" in settings
        assert "public bool WindowMaximized { get; set; }" in settings

