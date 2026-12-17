# Split by tools/split_tests.py; edit this area directly after merge.
"""Tier 5: keyboard notifications."""

from __future__ import annotations
import re
from pathlib import Path
from config import APP_EXE, DESKTOP_DIR, SERVER_DIR, TEST_BLOCK_APP, WEBSITE_DIR



# ============ Basalt never nagged, and never told you anything either (F19, #95)

class TestNotificationsStayQuiet:
    """
    The only notification used to be "still guarding" on minimise. Adding them
    risks the opposite problem, so the quiet rules are pinned here.
    """

    @staticmethod
    def read(*parts) -> str:
        return (Path(DESKTOP_DIR).joinpath(*parts)).read_text(encoding="utf-8")

    def test_nothing_about_buying_reaches_a_running_sprint(self):
        main = self.read("ViewModels", "MainViewModel.cs")
        notify = main.split("public bool Notify(")[1].split("\n    }")[0]
        # IsFocusInProgress is a running sprint plus the break that follows one
        # (F5); before breaks existed this passed IsSprintRunning.
        assert "NotificationPolicy.ShouldShow(kind, Settings, IsFocusInProgress)" in notify, \
            "every notification must go through the policy, with the sprint state"

    def test_the_trial_notice_happens_once_a_day_at_most(self):
        main = self.read("ViewModels", "MainViewModel.cs")
        trial = main.split("public void MaybeNotifyTrialEnding()")[1].split("\n    }")[0]
        assert "TrialEndingNotifiedLocal?.Date == today" in trial
        assert trial.index("if (!Notify(") < trial.index("TrialEndingNotifiedLocal = today"), \
            "a notice suppressed during a sprint must still be shown afterwards"

    def test_five_minutes_left_fires_once_per_sprint(self):
        today = self.read("ViewModels", "TodayViewModel.cs")
        assert "_endingSoonNotified = false;" in today.split("private void BeginRunning(")[1], \
            "the flag must reset when a sprint starts, or only the first sprint ever notifies"
        tick = today.split("private void OnTick()")[1].split("\n    }")[0]
        assert "!_endingSoonNotified" in tick and "_endingSoonNotified = true;" in tick

    def test_the_countdown_icon_frees_its_handle(self):
        window = self.read("MainWindow.xaml.cs")
        countdown = window.split("private static System.Drawing.Icon? CountdownIcon(")[1].split("\n    }")[0]
        assert "DestroyIcon(handle)" in countdown, \
            "GetHicon leaks a GDI handle every minute of every sprint without this"

    def test_the_tray_icon_and_title_follow_the_countdown(self):
        window = self.read("MainWindow.xaml.cs")
        changed = window.split("private void OnTodayChanged(")[1].split("\n    }")[0]
        assert "nameof(TodayViewModel.Remaining)" in changed
        update = window.split("private void UpdateTrayIcon()")[1].split("\n    }")[0]
        assert "NotificationPolicy.TrayIconText(remaining)" in update
        # F5 put a break ahead of the sprint countdown in the same expression:
        # "Break · 4:59" while one runs, the sprint's time left otherwise.
        assert 'running ? $"Basalt — {Vm?.Today.RemainingText}"' in update
        assert ': "Basalt";' in update
        assert 'onBreak ? $"Basalt — {NotificationPolicy.BreakLabel(remaining)}"' in update

    def test_the_tray_search_only_trusts_explorer(self):
        # A Claude desktop session titled "Basalt …" was double-clicked as
        # if it were the tray icon; any app can show a button with that name.
        controller = (Path(DESKTOP_DIR).parent / "automation" / "desktop" / "app_controller.py").read_text(
            encoding="utf-8")
        find = controller.split("def find_tray_icon(")[1].split("\n    def ")[0]
        assert "element.process_id in explorer" in find

    def test_the_test_driver_matches_the_countdown_title(self):
        controller = (Path(DESKTOP_DIR).parent / "automation" / "desktop" / "app_controller.py").read_text(
            encoding="utf-8")
        assert "WINDOW_TITLE_RE" in controller and "title_re=WINDOW_TITLE_RE" in controller


# ============ a new user's first sprint blocked nothing (F18, #68)

class TestFirstRunNeverNags:
    """
    New installs opened on an empty Today page, so the first sprint blocked
    nothing. The welcome that fixes it must never reach existing users.
    """

    @staticmethod
    def read(*parts) -> str:
        return (Path(DESKTOP_DIR).joinpath(*parts)).read_text(encoding="utf-8")

    def test_existing_users_are_marked_done_instead_of_shown(self):
        vm = self.read("ViewModels", "FirstRunViewModel.cs")
        show_if_new = vm.split("public void ShowIfNew()")[1].split("\n    }")[0]
        assert show_if_new.index("IsExistingUser(s)") < show_if_new.index("ShouldShow(")
        assert "s.FirstRunCompleted = true;" in show_if_new

    def test_seen_counts_as_done(self):
        show = self.read("ViewModels", "FirstRunViewModel.cs").split("public void Show()")[1].split("IsVisible = true;")[0]
        assert "_main.Settings.FirstRunCompleted = true;" in show and "_main.SaveSettings();" in show

    def test_decided_after_the_trial_flags(self):
        app = self.read("App.xaml.cs")
        assert app.index("--expire-trial") < app.index("ViewModel.FirstRun.ShowIfNew()"), \
            "a trial expired by the flag would get the welcome over its lock screen"

    def test_the_ui_suite_skips_it_unless_asked(self):
        controller = (Path(DESKTOP_DIR).parent / "automation" / "desktop" / "app_controller.py").read_text(encoding="utf-8")
        assert 'args.append("--skip-first-run")' in controller


# ==================================== tray and keyboard reuse the F2 flow (F4)

class TestTrayAndKeyboardNeverBypassTheEndFlow:
    """
    F4 added a second and third way to end a sprint — the tray menu and the
    Space key — on top of the StopSprintButton. All three must resolve to the
    exact same RequestEnd() policy: a shortcut that ended a Firm or Sealed
    sprint immediately would silently undo F2's escape-hatch rules (#47).
    """

    WINDOW = Path(DESKTOP_DIR) / "MainWindow.xaml.cs"
    TODAY_VM = Path(DESKTOP_DIR) / "ViewModels" / "TodayViewModel.cs"
    MAIN_XAML = Path(DESKTOP_DIR) / "MainWindow.xaml"
    TODAY_XAML = Path(DESKTOP_DIR) / "Views" / "TodayView.xaml"

    def test_tray_end_sprint_and_space_drive_the_same_stopcommand_as_the_button(self):
        today_xaml = self.TODAY_XAML.read_text(encoding="utf-8")
        assert 'Command="{Binding StopCommand}"' in today_xaml, \
            "StopSprintButton must still bind StopCommand — this test assumes that binding"

        window = self.WINDOW.read_text(encoding="utf-8")
        assert "vm.Today.StopCommand.Execute(null)" in window, \
            "the tray's End sprint must invoke StopCommand, the same RelayCommand as the button"

        today_vm = self.TODAY_VM.read_text(encoding="utf-8")
        # Space's command wraps TogglePrimary, which itself calls RequestEnd()
        # while running — not a separate, weaker end path.
        assert "ToggleOrEndCommand = new RelayCommand(TogglePrimary" in today_vm
        assert "StopCommand = new RelayCommand(() => RequestEnd()" in today_vm

    def test_no_new_entry_point_calls_endsprint_or_cancelsprint_directly(self):
        """
        RequestEnd() is the only door into EndSprint/CancelSprint — MainWindow
        and the Space/tray wiring must go through it, mirroring the existing
        rule for the old tray Quit and window-close paths (see
        TestNoOneClickEscape.test_tray_quit_and_window_close_use_the_end_flow).
        """
        window = self.WINDOW.read_text(encoding="utf-8")
        for method_name in ("BuildTrayMenu", "EndSprintFromTray", "WndProc"):
            body = window.split(f"private void {method_name}(", 1)
            if len(body) == 1:
                body = window.split(f"private IntPtr {method_name}(", 1)
            block = body[1].split("\n    }")[0]
            assert "EndSprint(" not in block, f"{method_name} must not end a sprint directly"
            assert "CancelSprint(" not in block, f"{method_name} must not cancel a sprint directly"

    def test_the_global_hotkey_only_ever_starts_not_ends(self):
        """The hotkey's one job is F4's 'start the last sprint' — it must never reach End."""
        window = self.WINDOW.read_text(encoding="utf-8")
        wnd_proc = window.split("private IntPtr WndProc(")[1].split("\n    }")[0]
        # Since #270 the hotkey goes through QuickStart(), which only starts.
        quick_start = window.split("private void QuickStart()")[1].split("\n    }")[0]
        assert "QuickStart()" in wnd_proc
        assert "StartCommand.Execute(null)" in quick_start
        for path in (wnd_proc, quick_start):
            assert "StopCommand" not in path
            assert "RequestEnd" not in path

    def test_page_ctrl_shortcuts_and_shield_shift_shortcuts_stay_disjoint(self):
        """
        Issue #37's settlement: Ctrl+1..5 is reserved for pages, Shift+1/2/3
        for shields. Sharing a digit (Ctrl+1 vs Shift+1) is fine — they are
        different combinations — but the same (modifier, key) pair must never
        be bound twice, and nothing may claim Ctrl+1..5 for a shield.
        """
        xaml = self.MAIN_XAML.read_text(encoding="utf-8")
        bindings = re.findall(r'<KeyBinding\s+(?:Modifiers="(\w+)"\s+)?Key="(\w+)"', xaml)
        combos = [(mods or "", key) for mods, key in bindings]
        assert len(combos) == len(set(combos)), f"duplicate KeyBinding combination(s) in {combos}"

        shield_lines = [line for line in xaml.splitlines() if "SelectShield" in line]
        assert shield_lines and all('Modifiers="Shift"' in line for line in shield_lines), \
            "every shield shortcut must use Shift, keeping Ctrl+1..5 free for page navigation"

    def test_ctrl_number_shortcuts_match_the_nav_rails_tab_order(self):
        """
        F16 added History as the rail's second tab (Today, History, Blocked
        Apps, Sleep Blocking, Settings), which used the fifth Ctrl+N slot F4
        left free. Ctrl+N must walk the tabs in the order they are drawn, or
        the shortcut a user memorises from looking at the rail stops matching
        what pressing it actually does.
        """
        xaml = self.MAIN_XAML.read_text(encoding="utf-8")
        tabs = xaml.split('<StackPanel x:Name="NavTabs"', 1)[1].split("<Grid/>", 1)[0]
        rail_order = re.findall(r'CommandParameter="(\w+)"', tabs)
        # #433: Plans replaced Blocked Apps and Schedule, second in the rail.
        assert rail_order == ["Today", "Plans", "History", "Settings"], \
            f"the rail's own tab order is {rail_order}; update the expectation or the rail"

        ctrl_bindings = re.findall(
            r'<KeyBinding Modifiers="Ctrl" Key="D(\d)" Command="\{Binding NavigateCommand\}" '
            r'CommandParameter="(\w+)"/>', xaml)
        ctrl_order = [page for _, page in sorted(ctrl_bindings, key=lambda pair: int(pair[0]))]
        assert ctrl_order == rail_order, (
            f"Ctrl+1..{len(ctrl_order)} goes to {ctrl_order}, which does not match the rail's "
            f"own order {rail_order}"
        )


# ============================ Space cannot reach through the first-run wizard

class TestSpaceRefusedUnderFirstRun:
    """
    PR #214 review: the first-run wizard (F18) covers Today the same way the
    terms gate does, but nothing stopped Space — or a StartSprint() call from
    the tray or automation — from starting a sprint underneath it. The gate
    belongs in the view model, not only in the wizard's covering panel
    (CLAUDE.md's "a gate must refuse in the view model, not only by covering
    the screen").
    """

    TODAY_VM = Path(DESKTOP_DIR) / "ViewModels" / "TodayViewModel.cs"

    def source(self) -> str:
        return self.TODAY_VM.read_text(encoding="utf-8")

    def test_the_space_shortcut_checks_first_run_is_not_showing(self):
        source = self.source()
        guard = source.split("private bool CanUseSpaceShortcut()")[1].split("\n\n")[0]
        assert "_main.FirstRun.IsVisible" in guard, \
            "Space must refuse while the first-run wizard is up, the same as the terms gate"

    def test_shift_shield_shortcuts_check_first_run_is_not_showing(self):
        source = self.source()
        guard = source.split("private bool CanChangeShield()")[1].split("\n\n")[0]
        assert "_main.FirstRun.IsVisible" in guard

    def test_startsprint_itself_refuses_under_the_wizard(self):
        """
        The view-model gate, not only the guard on the keyboard command:
        StartSprint() is also what the tray's "Start sprint (last settings)"
        and the global hotkey call directly, and neither goes through
        CanUseSpaceShortcut.
        """
        source = self.source()
        start = source.split("private void StartSprint()")[1].split("\n    private ")[0]
        assert "_main.FirstRun.IsVisible" in start, \
            "StartSprint must refuse while the first-run wizard hasn't finished, like the terms gate above it"
        # Must be checked, not just referenced in a comment.
        gate = re.search(r'if\s*\(\s*_main\.FirstRun\.IsVisible\s*\)', start)
        assert gate, "expected an explicit `if (_main.FirstRun.IsVisible)` guard in StartSprint"


# ==================================== the global hotkey hook never stacks up

class TestGlobalHotkeyHookIsNeverStacked:
    """
    PR #214 review: SetUpGlobalHotkey() re-runs every time the Settings toggle
    changes, and used to call HwndSource.AddHook without ever removing the
    previous one — so toggling the setting off and on stacked a WndProc hook
    per toggle, each one calling StartCommand again on the same key press.
    """

    WINDOW = Path(DESKTOP_DIR) / "MainWindow.xaml.cs"

    def source(self) -> str:
        return self.WINDOW.read_text(encoding="utf-8")

    def test_a_single_hook_field_is_tracked(self):
        source = self.source()
        assert re.search(r'private\s+HwndSource\?\s+_hotkeySource;', source), \
            "expected a tracked HwndSource field so the hook can be removed later"

    def test_setup_removes_the_previous_hook_before_adding_a_new_one(self):
        source = self.source()
        setup = source.split("private void SetUpGlobalHotkey()")[1].split("\n    private ")[0]
        remove_index = setup.find("_hotkeySource.RemoveHook(WndProc)")
        add_index = setup.find(".AddHook(WndProc)")
        assert remove_index != -1, "SetUpGlobalHotkey must remove any hook it previously added"
        assert add_index != -1, "SetUpGlobalHotkey must (re)add the hook when the hotkey is enabled"
        assert remove_index < add_index, \
            "the old hook must be removed before a new one is added, or hooks stack on every toggle"
        # And the removal must not be conditional on _hotkeyRegistered alone —
        # it needs its own null check so a re-run after a failed RegisterHotKey
        # still tears down a hook left over from a previous success.
        assert "if (_hotkeySource is not null)" in setup

    def test_closing_removes_the_hook_alongside_unregistering(self):
        source = self.source()
        closing = source.split("protected override void OnClosing")[1]
        unregister_index = closing.find("UnregisterHotKey(")
        remove_hook_index = closing.find("_hotkeySource.RemoveHook(WndProc)")
        assert unregister_index != -1
        assert remove_hook_index != -1, "OnClosing must remove the WndProc hook, not just unregister the hotkey"


# ============ Enter on the welcome skipped the welcome (overhaul, item 2)

class TestFirstRunEnterGoesForward:
    """
    Every overlay took focus on its first control in reading order. On the
    welcome that is "Skip setup", so Enter, the key a new user presses to go
    on, discarded the whole setup at step 1. Seen in the running app: Enter on
    step 1 closed the panel.
    """

    @staticmethod
    def read(*parts) -> str:
        return (Path(DESKTOP_DIR).joinpath(*parts)).read_text(encoding="utf-8")

    def test_the_welcome_is_focused_on_its_way_forward_not_its_first_control(self):
        code = self.read("MainWindow.xaml.cs")
        opened = code.split("private void OnOverlayVisibleChanged(")[1].split("\n    }")[0]
        assert "ReferenceEquals(panel, FirstRunOverlay)" in opened
        assert opened.index("FocusFirstRunWayForward()") < opened.index("FocusNavigationDirection.First"), \
            "the welcome must be handled before the first-control default"
        forward = code.split("private void FocusFirstRunWayForward()")[1].split("\n    }")[0]
        assert "FirstRunNext" in forward and "FirstRunStart" in forward
        assert "Skip" not in forward

    def test_focus_follows_the_step_because_next_is_collapsed_on_step_three(self):
        code = self.read("MainWindow.xaml.cs")
        changed = code.split("private void OnFirstRunChanged(")[1].split("\n    }")[0]
        assert "nameof(FirstRunViewModel.StepText)" in changed and "FocusFirstRunWayForward()" in changed
        assert "newVm.FirstRun.PropertyChanged += OnFirstRunChanged;" in code
        assert "oldVm.FirstRun.PropertyChanged -= OnFirstRunChanged;" in code

    def test_the_named_buttons_are_the_primary_ones(self):
        xaml = self.read("MainWindow.xaml")
        for name, automation_id in (("FirstRunNext", "FirstRunNextButton"), ("FirstRunStart", "FirstRunStartButton")):
            button = re.search(r'<Button x:Name="' + name + r'"[^>]*>', xaml, re.S)
            assert button, name
            assert "BtnPrimary" in button.group(0) and automation_id in button.group(0)
        skip = re.search(r'<Button\b(?=[^>]*FirstRunSkipButton)[^>]*>', xaml, re.S).group(0)
        assert "IsDefault" not in skip


# ============ Windows said the notification came from FlowShield (overhaul, item 3)

class TestWindowsCallsItBasalt:
    """
    Windows names the sender of a notification, the row in Task Manager and the
    file's Properties from the file description, which defaults to the
    assembly name. The exe is still FlowShield.exe on purpose (installed copies
    update by that name), so the description has to be set. Seen in the
    running app: a notification headed "FlowShield".
    """

    def test_the_file_description_is_the_product_name(self):
        project = (Path(DESKTOP_DIR) / "FlowShield.csproj").read_text(encoding="utf-8")
        assert "<AssemblyTitle>Basalt</AssemblyTitle>" in project
        assert "<AssemblyName>FlowShield</AssemblyName>" in project, \
            "the exe keeps its name so installed copies keep updating"

    def test_the_data_export_is_named_for_basalt(self):
        settings = (Path(DESKTOP_DIR) / "ViewModels" / "SettingsViewModel.cs").read_text(encoding="utf-8")
        assert 'FileName = $"basalt-data-' in settings
        assert "flowshield-data" not in settings


# ==== Do Not Disturb hid the warning and the app just vanished (overhaul, item 24)

class TestTheWarningDoesNotDependOnANotification:
    """
    Before Firm or Sealed closed an app, the only warning outside Basalt's own
    window was a Windows notification. With Do Not Disturb on, the customer
    saw nothing and the app vanished ten seconds later; the end of a sprint
    and of a break had the same weakness. A small on-screen band of Basalt's
    own now says each of them as well. The words and rules are tier 1's
    (TestTheOnScreenBand); this pins that the band is wired where the
    notifications are raised, and that it stays out of the way.
    """

    @staticmethod
    def read(*parts) -> str:
        return (Path(DESKTOP_DIR).joinpath(*parts)).read_text(encoding="utf-8")

    def test_the_band_is_asked_for_before_the_notification_switch_is(self):
        main = self.read("ViewModels", "MainViewModel.cs")
        notify = main.split("public bool Notify(")[1].split("\n    }")[0]
        assert "RequestNoticeBand(kind, title);" in notify
        assert notify.index("RequestNoticeBand(kind, title);") < notify.index("NotificationPolicy.ShouldShow("), \
            "a notification switched off, or hidden by Do Not Disturb, must not take the band with it"

    def test_the_blocker_warning_puts_the_band_up(self):
        main = self.read("ViewModels", "MainViewModel.cs")
        blocked = main.split("private void OnBlocked(")[1].split("\n    }")[0]
        assert "RequestNoticeBand(e);" in blocked
        assert "Notify(NotificationKind.AppClosing" in blocked, "the Windows notification stays, with its own switch"
        request = main.split("private void RequestNoticeBand(BlockEvent e)")[1].split("\n    }")[0]
        assert "BlockOutcome.Closing => NoticeBandPolicy.Closing(name, e.ProcessName, GracefulClose.Grace)" in request, \
            "the countdown must run for the blocker's own grace period, not a number of its own"
        assert "BlockOutcome.Closed => NoticeBandPolicy.Closed(" in request
        assert "BlockOutcome.CouldNotClose => NoticeBandPolicy.CouldNotClose(" in request
        assert "BlockOutcome.Noted" not in request, "Soft closes nothing, so it warns of no close"

    def test_it_has_its_own_switch_and_never_sits_over_the_soft_notice(self):
        window = self.read("MainWindow.xaml.cs")
        handler = window.split("private void OnNoticeBandRequested(")[1].split("\n    }")[0]
        assert ("NoticeBandPolicy.ShouldShow(Vm?.Settings.ShowNoticesOnScreen == true, _softOverlay is not null)"
                in handler)
        soft = window.split("private void OnSoftOverlayRequested(")[1].split("\n    }")[0]
        assert "_noticeBand?.Dismiss();" in soft
        assert soft.index("_noticeBand?.Dismiss();") < soft.index("overlay.Show();"), \
            "a band already up comes down before the full-screen notice goes up"

    def test_there_is_one_band_and_it_is_closed_with_the_app(self):
        window = self.read("MainWindow.xaml.cs")
        assert window.count("new Views.NoticeBandWindow()") == 1
        handler = window.split("private void OnNoticeBandRequested(")[1].split("\n    }")[0]
        assert "if (_noticeBand is null)" in handler, "made once, then shown and hidden"
        closing = window.split("protected override void OnClosing(")[1]
        assert "CloseNoticeBand();" in closing, "a hidden window left open would keep the process alive"
        assert "currentVm.NoticeBandRequested -= OnNoticeBandRequested;" in closing

    def test_the_band_never_takes_focus_or_a_place_in_alt_tab(self):
        xaml = self.read("Views", "NoticeBandWindow.xaml")
        head = xaml.split(">")[0]
        for attribute in ('ShowActivated="False"', 'Topmost="True"', 'ShowInTaskbar="False"'):
            assert attribute in head, attribute
        code = self.read("Views", "NoticeBandWindow.xaml.cs")
        assert "Focusable = false;" in code.split("public NoticeBandWindow()")[1].split("\n    }")[0]
        assert "| WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW" in code
        assert "private const int WS_EX_NOACTIVATE = 0x08000000;" in code
        assert "private const int WS_EX_TOOLWINDOW = 0x00000080;" in code
        assert "SWP_NOSIZE | SWP_NOACTIVATE" in code
        for taking_focus in ("Activate()", ".Focus()", "SetForegroundWindow", "Keyboard.Focus"):
            assert taking_focus not in code, taking_focus
        assert "<Button" not in xaml and "IsDefault" not in xaml, "nothing on the band can be answered by a stray key"

    def test_the_band_only_says_what_the_blocker_did(self):
        code = self.read("Views", "NoticeBandWindow.xaml.cs")
        for acting in (".Kill(", "CloseMainWindow", "Terminate"):
            assert acting not in code, f"the band must never close anything itself ({acting})"
        for loud in ("SystemSounds", "SoundPlayer", "MediaPlayer", "Beep"):
            assert loud not in code, loud

    def test_it_fades_only_when_windows_animations_are_on(self):
        code = self.read("Views", "NoticeBandWindow.xaml.cs")
        fade_in = code.split("private void FadeIn(")[1].split("\n    }")[0]
        go_away = code.split("private void GoAway()")[1].split("\n    }")[0]
        assert "!Motion.AnimationsEnabled" in fade_in and "!Motion.AnimationsEnabled" in go_away
        assert "SystemParameters.ClientAreaAnimation" not in code, "Motion is the one place that reads it"
        assert "Hide();" in go_away and "Close();" not in go_away, "hidden, so the one window can be shown again"

    def test_the_countdown_is_the_policys_not_the_windows(self):
        code = self.read("Views", "NoticeBandWindow.xaml.cs")
        tick = code.split("private void OnTick()")[1].split("\n    }")[0]
        assert "NoticeBandPolicy.Countdown(left, _appRunning, _enforcing?.Invoke() != false)" in tick
        assert "Environment.TickCount64" in tick, "the monotonic clock: a wall-clock change cannot stretch it"
        assert "DateTime.Now" not in code and "DateTime.UtcNow" not in code

    def test_the_switch_is_in_notifications_and_outside_the_master_switch(self):
        xaml = self.read("Views", "SettingsView.xaml")
        group = xaml.split('x:Name="Group_Notifications"')[1].split('x:Name="Group_Data"')[0]
        toggle = re.search(r'<CheckBox\b(?=[^>]*ShowNoticesOnScreenToggle)[^>]*>', group, re.S)
        assert toggle and 'IsChecked="{Binding ShowNoticesOnScreen}"' in toggle.group(0)
        assert 'AutomationProperties.Name="Show notices on screen"' in toggle.group(0)
        assert 'Text="Show notices on screen"' in group
        kinds = group.split('<StackPanel IsEnabled="{Binding NotificationsEnabled}">')[1]
        assert kinds.index("NotifyTrialEndingToggle") < kinds.index("ShowNoticesOnScreenToggle")
        between = kinds.split("NotifyTrialEndingToggle")[1].split("ShowNoticesOnScreenToggle")[0]
        assert between.count("</StackPanel>") == 2, \
            "the switch sits outside the list that Notifications turns off: it is for when a notification is not seen"
        vm = self.read("ViewModels", "SettingsViewModel.cs")
        assert "public string ShowNoticesOnScreenCaption => NoticeBandCopy.SwitchCaption;" in vm
        settings = self.read("Models", "AppSettings.cs")
        assert "public bool ShowNoticesOnScreen { get; set; } = true;" in settings

    def test_the_bands_title_is_never_taken_for_the_main_window(self):
        from config import APP_WINDOW_TITLE
        # The driver's own pattern, read rather than imported: importing the
        # driver needs Windows-only packages, and this test is a fast one.
        driver = (Path(__file__).resolve().parents[2] / "desktop" / "app_controller.py").read_text(encoding="utf-8")
        assert 'WINDOW_TITLE_RE = rf"^{APP_WINDOW_TITLE}( .*)?$"' in driver
        xaml = self.read("Views", "NoticeBandWindow.xaml")
        title = re.search(r'\bTitle="([^"]+)"', xaml).group(1)
        assert not re.match(rf"^{APP_WINDOW_TITLE}( .*)?$", title), \
            "the UI suite finds the main window by its title; the band must not match it"


# ========= the countdown lived in the tray overflow (overhaul, item 23: mini timer)

class TestTheMiniTimerIsBoringlyReliable:
    """
    The most requested Windows timer feature in reviews of rival apps, and the
    one a rival loses stars for getting wrong. The rules are tier 1's
    (TestTheMiniTimer); this pins the wiring that keeps it to one window that
    never takes focus, never ends a sprint and never keeps Basalt alive.
    """

    IDS = ("MiniTimerWindow", "MiniTimerCountdown", "MiniTimerShield", "MiniTimerOpenButton",
           "MiniTimerCloseButton")

    @staticmethod
    def read(*parts) -> str:
        return (Path(DESKTOP_DIR).joinpath(*parts)).read_text(encoding="utf-8")

    def test_its_ids_are_on_controls_not_panels(self):
        xaml = self.read("Views", "MiniTimerWindow.xaml")
        for automation_id in self.IDS:
            element = re.search(r'<(\w+)\b(?=[^>]*AutomationProperties\.AutomationId="'
                                + automation_id + r'")[^>]*>', xaml, re.S)
            assert element, automation_id
            assert element.group(1) in ("Window", "TextBlock", "Button"), (automation_id, element.group(1))

    def test_it_never_takes_focus_or_a_place_in_alt_tab(self):
        xaml = self.read("Views", "MiniTimerWindow.xaml")
        head = xaml.split(">")[0]
        for attribute in ('ShowActivated="False"', 'Topmost="True"', 'ShowInTaskbar="False"'):
            assert attribute in head, attribute
        code = self.read("Views", "MiniTimerWindow.xaml.cs")
        assert "| WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW" in code
        for taking_focus in ("Activate()", ".Focus()", "SetForegroundWindow", "Keyboard.Focus", "DragMove()"):
            assert taking_focus not in code, taking_focus
        assert code.count("SetWindowPos(handle") == code.count("SWP_NOSIZE | SWP_NOACTIVATE") > 0, \
            "every move keeps its size and never activates"

    def test_it_has_no_way_to_end_a_sprint(self):
        xaml = self.read("Views", "MiniTimerWindow.xaml")
        code = self.read("Views", "MiniTimerWindow.xaml.cs")
        for ending in ("StopCommand", "CancelCommand", "RequestEnd", "EndSprint", "StopEnforcing", "Command="):
            assert ending not in xaml and ending not in code, \
                f"ending always goes through the main window's own end flow ({ending})"
        assert xaml.count("<Button") == 2, "open and close, nothing else"
        today = self.read("ViewModels", "TodayViewModel.cs")
        command = today.split("public RelayCommand ShowMiniTimerCommand")[1].split(";")[0]
        assert "MiniTimerRequested?.Invoke(this, EventArgs.Empty)" in command
        assert "IsRunning || IsOnBreak" in command

    def test_the_countdown_is_todays_own_text(self):
        xaml = self.read("Views", "MiniTimerWindow.xaml")
        countdown = re.search(r'<TextBlock\b(?=[^>]*MiniTimerCountdown)[^>]*>', xaml, re.S).group(0)
        assert 'Text="{Binding RemainingText}"' in countdown, "one clock: the text the main ring shows"
        assert 'Typography.NumeralAlignment="Tabular"' in countdown
        window = self.read("MainWindow.xaml.cs")
        assert "new Views.MiniTimerWindow { DataContext = vm.Today }" in window

    def test_there_is_one_window_shown_and_hidden_never_rebuilt(self):
        window = self.read("MainWindow.xaml.cs")
        assert window.count("new Views.MiniTimerWindow") == 1
        apply = window.split("private void ApplyMiniTimer(")[1].split("\n    }")[0]
        assert "if (_miniTimer is null)" in apply
        assert "_miniTimer.Hide();" in apply and ".Close()" not in apply
        assert "if (!_miniTimer.IsVisible) _miniTimer.ShowAt(vm.Settings.MiniTimerLeft, vm.Settings.MiniTimerTop);" in apply
        code = self.read("Views", "MiniTimerWindow.xaml.cs")
        assert code.count("PropertyChanged += OnTodayChanged") == 1
        closed = code.split("protected override void OnClosed(")[1].split("\n    }")[0]
        assert "PropertyChanged -= OnTodayChanged" in closed, "the view model must not keep a closed window alive"

    def test_every_change_goes_through_the_one_rule(self):
        window = self.read("MainWindow.xaml.cs")
        refresh = window.split("private void RefreshMiniTimer()")[1].split("\n    }")[0]
        assert "_miniTimerState.Refresh(vm.Today.IsRunning, vm.Today.IsOnBreak," in refresh
        assert "mainWindowAway: !IsVisible || WindowState == WindowState.Minimized" in refresh
        assert "switchOn: vm.Settings.ShowMiniTimerWhenAway" in refresh
        setup = window.split("private void SetUpMiniTimer()")[1].split("\n    }")[0]
        assert "IsVisibleChanged += (_, _) => RefreshMiniTimer();" in setup, "hidden to the tray"
        assert "StateChanged += (_, _) => RefreshMiniTimer();" in setup, "minimised"
        today = window.split("private void OnTodayChangedForMiniTimer(")[1].split("\n    }")[0]
        assert "nameof(TodayViewModel.IsRunning) or nameof(TodayViewModel.IsOnBreak)" in today
        assert "_miniTimerState.Dismiss()" in window and "_miniTimerState.Ask(" in window
        settings = window.split("private void OnSettingsPageChanged(")[1].split("\n    }")[0]
        assert "nameof(SettingsViewModel.ShowMiniTimerWhenAway)" in settings, \
            "the switch takes effect while a sprint runs"

    def test_closing_basalt_during_a_sprint_does_not_open_one_on_the_way_out(self):
        window = self.read("MainWindow.xaml.cs")
        closing = window.split("protected override void OnClosing(")[1]
        assert "CloseMiniTimer(forGood: true);" in closing
        apply = window.split("private void ApplyMiniTimer(")[1].split("\n    }")[0]
        assert apply.index("if (_miniTimerRetired) return;") < apply.index("_miniTimerState = state;"), \
            "the main window vanishing at exit is not 'out of the way': a new window then would keep the process alive"

    def test_it_opens_from_today_and_from_the_tray(self):
        today = self.read("Views", "TodayView.xaml")
        button = re.search(r'<Button\b(?=[^>]*AutomationProperties\.AutomationId="MiniTimerButton")[^>]*>',
                           today, re.S)
        assert button and 'Command="{Binding ShowMiniTimerCommand}"' in button.group(0)
        running = today.split('Visibility="{Binding RunningVisible,')[1].split("SprintDetailsShield")[0]
        assert all(control in running for control in ("MiniTimerButton", "StopSprintButton", "SprintDetailsToggle"))
        assert "BtnPrimary" not in running
        window = self.read("MainWindow.xaml.cs")
        menu = window.split("private void BuildTrayMenu(")[1].split("\n    }")[0]
        assert menu.count("MiniTimerCopy.OpenLabel, null, (_, _) => OpenMiniTimer()") == 2, \
            "while a sprint runs, and during a break"
        assert '"End sprint", null, (_, _) => EndSprintFromTray()' in menu, "the tray's own end flow is untouched"

    def test_it_follows_a_live_theme_change(self):
        xaml = self.read("Views", "MiniTimerWindow.xaml")
        assert "#" not in re.sub(r"<!--.*?-->|&#x[0-9A-Fa-f]+;", "", xaml, flags=re.S), "no hex colours"
        assert "StaticResource ShieldGlyph" not in xaml and "Converter={StaticResource ShieldGlyph}" not in xaml, \
            "the glyph converter resolves once; the glyphs are reloaded on a theme change"
        code = self.read("Views", "MiniTimerWindow.xaml.cs")
        assert 'ShieldImage.SetResourceReference(Image.SourceProperty, $"ShieldGlyph{today.SelectedShield}")' in code
        assert 'SetResourceReference(TextBlock.ForegroundProperty, onBreak ? "InkDim" : "Ink")' in code, \
            "a break counts in the muted colour the main ring uses"
        assert "FindResource(" not in code and "Brushes." not in code

    def test_its_place_is_remembered_and_checked_against_todays_screens(self):
        code = self.read("Views", "MiniTimerWindow.xaml.cs")
        place = code.split("private void Place(")[1].split("\n    }")[0]
        assert "MiniTimerPlacement.Place(savedLeft, savedTop, size, primary, areas," in place
        assert "Forms.Screen.AllScreens" in place
        window = self.read("MainWindow.xaml.cs")
        assert "current.Settings.MiniTimerLeft = corner.X;" in window
        assert "current.Settings.MiniTimerTop = corner.Y;" in window
        settings = self.read("Models", "AppSettings.cs")
        assert "public double? MiniTimerLeft { get; set; }" in settings
        assert "public double? MiniTimerTop { get; set; }" in settings
        assert "public bool ShowMiniTimerWhenAway { get; set; } = true;" in settings

    def test_the_switch_is_in_settings_app(self):
        xaml = self.read("Views", "SettingsView.xaml")
        group = xaml.split('x:Name="Group_App"')[1].split('x:Name="Group_Notifications"')[0]
        toggle = re.search(r'<CheckBox\b(?=[^>]*ShowMiniTimerToggle)[^>]*>', group, re.S)
        assert toggle and 'IsChecked="{Binding ShowMiniTimerWhenAway}"' in toggle.group(0)
        vm = self.read("ViewModels", "SettingsViewModel.cs")
        assert "public string ShowMiniTimerWhenAwayLabel => MiniTimerCopy.SwitchLabel;" in vm

    def test_its_title_is_never_taken_for_the_main_window(self):
        from config import APP_WINDOW_TITLE
        xaml = self.read("Views", "MiniTimerWindow.xaml")
        title = re.search(r'\bTitle="([^"]+)"', xaml).group(1)
        assert not re.match(rf"^{APP_WINDOW_TITLE}( .*)?$", title), \
            "the UI suite finds the main window by its title, and tests hide it to the tray during a sprint"


# ============ the driver took the notice band for the main window (overhaul, found in the click-through)

class TestTheDriverFindsTheMainWindowById:
    """
    The on-screen notice band and the mini timer are top-level windows of the
    same process, and their accessible names begin "Basalt". The driver's
    window spec matched on title alone, so while a band was up every lookup
    failed with "2 elements match". Seen in the click-through after a Firm
    close.
    """

    def test_the_window_spec_names_the_main_window(self):
        driver = (Path(DESKTOP_DIR).parent / "automation" / "desktop" / "app_controller.py").read_text(encoding="utf-8")
        assert 'MAIN_WINDOW_ID = "FlowShieldMainWindow"' in driver
        assert "title_re=WINDOW_TITLE_RE, auto_id=MAIN_WINDOW_ID," in driver
        main = (Path(DESKTOP_DIR) / "MainWindow.xaml").read_text(encoding="utf-8")
        assert 'AutomationProperties.AutomationId="FlowShieldMainWindow"' in main

    def test_the_small_windows_have_ids_of_their_own(self):
        for name, automation_id in (("NoticeBandWindow.xaml", "NoticeBandWindow"), ("MiniTimerWindow.xaml", "MiniTimerWindow")):
            xaml = (Path(DESKTOP_DIR) / "Views" / name).read_text(encoding="utf-8")
            assert f'AutomationProperties.AutomationId="{automation_id}"' in xaml, name
