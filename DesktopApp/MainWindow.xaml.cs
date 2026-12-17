using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Interop;
using FlowShield.Infrastructure;
using FlowShield.Models;
using FlowShield.Services;
using FlowShield.ViewModels;
using Forms = System.Windows.Forms;

namespace FlowShield;

public partial class MainWindow : Window
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;

    private Forms.NotifyIcon? _tray;
    private System.Drawing.Icon? _trayIdleIcon;
    private System.Drawing.Icon? _trayRunningIcon;
    private bool _reallyClosing;

    /// <summary>Quit was asked for during a Firm or Sealed sprint; quit once that sprint ends (F2).</summary>
    private bool _quitWhenSprintEnds;

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    // ------------------------------------------------------ global hotkey (F4)

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const int WM_HOTKEY = 0x0312;
    private const int GlobalHotkeyId = 0x4653; // arbitrary, app-local id ("FS")
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_F = 0x46;
    private bool _hotkeyRegistered;
    private HwndSource? _hotkeySource;

    /// <summary>The window's Mica base and its fallback (Services/WindowBackdrop.cs).</summary>
    private WindowBackdrop? _backdrop;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        ThemeService.Changed += OnThemeChanged;
        Closed += (_, _) => ThemeService.Changed -= OnThemeChanged;
        SetUpTray();
        SetUpMiniTimer();
    }

    /// <summary>Below this client width the rail compacts to icons (DESIGN_SYSTEM.md §4).</summary>
    public const double CompactRailBelow = 1000;

    /// <summary>
    /// Handled on the root grid, not the window: the grid's width is the space
    /// the layout actually has, which is also what an offscreen render of the
    /// window's content sees (#189).
    /// </summary>
    /// <summary>Below this client height the page title takes less vertical room (#431).</summary>
    public const double CompactTitleBelow = 640;

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        SetupPanelHost.ScheduleSnapshot();
        // A short window gives the page title less room, so the page under it
        // keeps its cards in view (the small-window mockup, #431).
        var shortWindow = e.NewSize.Height < CompactTitleBelow;
        PageTitlePanel.Margin = shortWindow ? new Thickness(32, 10, 32, 4) : new Thickness(32, 32, 32, 16);
        PageHost.Margin = shortWindow ? new Thickness(32, 0, 32, 8) : new Thickness(32, 0, 32, 24);
        bool narrow = e.NewSize.Width < CompactRailBelow;
        // 212 and 16 match the XAML (the §4 rail and 4-based spacing); 72 leaves
        // each tab 56px, room for a 20px icon inside its 16px side padding.
        NavColumn.Width = new GridLength(narrow ? 72 : 212);
        NavDockPanel.Margin = narrow ? new Thickness(8, 24, 8, 16) : new Thickness(16, 24, 16, 16);
        foreach (var tab in NavTabs.Children.OfType<Button>().Append(SettingsTab))
        {
            // Icons only: centre the icon, and keep the name available on hover.
            tab.HorizontalContentAlignment = narrow ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            tab.ToolTip = narrow ? AutomationProperties.GetName(tab) : null;
        }
        NavBrand.HorizontalAlignment = narrow ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        NavBrand.Margin = narrow ? new Thickness(0, 0, 0, 24) : new Thickness(8, 0, 0, 24);
        NavBrandText.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        NavBottomPanel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        PresetHeading.Visibility = PresetList.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        PresetIcon.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        NavTodayLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        NavHistoryLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        NavPlansLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
        NavSettingsLabel.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// On a screen wider than the page's cap, the page sits centred with empty
    /// margins either side (#406). The wheel over those margins still scrolls
    /// the page, as it did when the page reached the window's edge. Only the
    /// margin itself counts: over the page, its own scrolling applies, and over
    /// an overlay the page underneath must not move.
    /// </summary>
    private void OnContentWheel(object sender, System.Windows.Input.MouseWheelEventArgs e)
    {
        if (!ReferenceEquals(e.OriginalSource, ContentArea)) return;
        var page = PageHost.Children.OfType<FrameworkElement>()
            .FirstOrDefault(v => v.IsVisible);
        if (page is null || FirstScrollable(page) is not { } scroller) return;
        scroller.ScrollToVerticalOffset(scroller.VerticalOffset - e.Delta);
        e.Handled = true;
    }

    /// <summary>The page's outermost ScrollViewer that has something to scroll.</summary>
    private static ScrollViewer? FirstScrollable(DependencyObject root)
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            if (node is ScrollViewer { ScrollableHeight: > 0 } scroller) return scroller;
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(node); i++)
                queue.Enqueue(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
        }
        return null;
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    /// <summary>
    /// Puts the keyboard inside a panel the moment it opens (F21,
    /// DESIGN_SYSTEM.md §13). Each overlay is also a Cycle tab scope, so once
    /// focus is in it, Tab stays in it rather than wandering onto the page
    /// underneath — which UI Automation can still see even when it is covered
    /// (CLAUDE.md, "Covered controls").
    /// </summary>
    private void OnOverlayVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not true || sender is not UIElement panel) return;

        // The welcome's first control in reading order is "Skip setup". Landing
        // there meant Enter, the key a new user presses to go on, threw the whole
        // setup away. Its way forward takes the keyboard instead.
        if (ReferenceEquals(panel, FirstRunOverlay))
        {
            FocusFirstRunWayForward();
            return;
        }

        // After layout: a panel that has only just become visible has nothing
        // focusable arranged yet, and MoveFocus would find nothing to move to.
        Dispatcher.BeginInvoke(
            () => panel.MoveFocus(new System.Windows.Input.TraversalRequest(
                System.Windows.Input.FocusNavigationDirection.First)),
            System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>
    /// Puts the keyboard on the welcome's primary button: Next on steps 1 and
    /// 2, Start my first sprint on step 3. Called when the welcome opens and on
    /// every step change, because Next is collapsed on step 3 and focus on a
    /// collapsed button is focus nowhere. Skip setup stays one Tab or Escape
    /// away; it is never where Enter lands by default.
    /// </summary>
    private void FocusFirstRunWayForward()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Vm?.FirstRun.IsVisible != true) return;
            var target = FirstRunNext.IsVisible ? FirstRunNext : FirstRunStart;
            if (target.IsVisible) target.Focus();
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void OnFirstRunChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(FirstRunViewModel.StepText)) FocusFirstRunWayForward();
    }

    /// <summary>
    /// Escape closes the panel on top, if that panel has a way out (F21,
    /// DESIGN_SYSTEM.md §13 — "every interactive element is reachable and
    /// usable from the keyboard").
    ///
    /// Order matters: the activation prompt is drawn above the welcome, which
    /// is drawn above everything else, so Escape closes whichever of those is
    /// actually in front. The terms gate and the trial-ended lock screen are
    /// deliberately left out — neither has a cancel action, because nothing in
    /// Basalt is usable until the terms are accepted, and the lock screen
    /// is the state itself rather than a dialog over it.
    /// </summary>
    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled || e.Key != System.Windows.Input.Key.Escape || Vm is null) return;

        if (Vm.ActivationPromptVisible)
        {
            Vm.DismissActivationCommand.Execute(null);
            e.Handled = true;
            return;
        }

        if (Vm.FirstRun.IsVisible)
        {
            Vm.FirstRun.SkipCommand.Execute(null);
            e.Handled = true;
            return;
        }

        // The setup panel closes on Esc wherever focus is (#431); inside it, its
        // own handler does this after an open dropdown has taken Esc first.
        if (Vm.Today.SprintOptionsVisible && !SetupPanelHost.IsKeyboardFocusWithin)
        {
            Vm.Today.CloseSprintOptions();
            e.Handled = true;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        // Back where it was last time, if that is still on a screen (item 28).
        RestorePlacement();
        // CenterScreen has already placed the window by now, against the whole
        // screen; pull it inside the work area before it is first drawn (#296).
        FitToWorkArea();
        // Maximised last, so it maximises on the monitor it was just placed on.
        if (_openMaximized) WindowState = WindowState.Maximized;
        ApplyTitleBarTheme();
        // Mica, or its solid fallback, under everything (#430). After the title
        // bar theme, which tells DWM whether the material is drawn dark or light.
        var backdrop = new WindowBackdrop(this);
        _backdrop = backdrop;
        backdrop.Changed += (_, _) => SetupPanelHost.AcrylicAllowed = backdrop.Current == Models.Backdrop.Mica;
        backdrop.Attach();
        SetupPanelHost.Backdrop = PageLayer;
        SetupPanelHost.AcrylicAllowed = backdrop.Current == Models.Backdrop.Mica;
        // Focus goes back to Set up when the panel closes, as from any flyout.
        SetupPanelHost.Closed += (_, _) => TodayPage.FocusSetUp();
        SetUpGlobalHotkey();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);

    private const uint MONITOR_DEFAULTTONEAREST = 2;

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, ref NativeRect rect, IntPtr data);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc callback, IntPtr data);

    // ------------------------------------------- remembered placement (item 28)

    /// <summary>Set by <see cref="RestorePlacement"/>: the saved window was maximised.</summary>
    private bool _openMaximized;

    /// <summary>Normal or Maximized: what the window was before it was minimised.</summary>
    private WindowState _stateBeforeMinimize = WindowState.Normal;

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState != WindowState.Minimized) _stateBeforeMinimize = WindowState;
    }

    /// <summary>Every monitor's work area, in the window's device-independent pixels.</summary>
    private List<Models.ScreenRect> WorkAreas()
    {
        var areas = new List<Models.ScreenRect>();
        var fromDevice = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice;
        if (fromDevice is not { } transform) return areas;

        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr _, ref NativeRect _, IntPtr _) =>
        {
            var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                var topLeft = transform.Transform(new System.Windows.Point(info.rcWork.Left, info.rcWork.Top));
                var bottomRight = transform.Transform(new System.Windows.Point(info.rcWork.Right, info.rcWork.Bottom));
                areas.Add(new Models.ScreenRect(topLeft.X, topLeft.Y,
                                                bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y));
            }
            return true;
        }, IntPtr.Zero);
        return areas;
    }

    /// <summary>
    /// Puts the window back at its saved size and position, checked against
    /// today's monitors by <see cref="Models.WindowPlacement"/> so it never
    /// opens off screen. With nothing usable saved, the XAML's size and
    /// CenterScreen stand. Any failure leaves that default too.
    /// </summary>
    private void RestorePlacement()
    {
        try
        {
            if (Vm?.Settings is not { } settings) return;
            var saved = Models.WindowPlacement.FromSaved(
                settings.WindowLeft, settings.WindowTop, settings.WindowWidth, settings.WindowHeight);
            if (Models.WindowPlacement.Restore(saved, WorkAreas(), MinWidth, MinHeight) is not { } place) return;

            Left = place.Left;
            Top = place.Top;
            Width = place.Width;
            Height = place.Height;
            _openMaximized = settings.WindowMaximized;
            Log.Info($"window placed where it was: {place.Left:0},{place.Top:0} {place.Width:0}x{place.Height:0}"
                     + (_openMaximized ? ", maximised" : ""));
        }
        catch (Exception ex)
        {
            Log.Error("could not restore the window's placement", ex);
        }
    }

    /// <summary>
    /// Notes the window's size, position and maximised state in the settings,
    /// for the next launch. The un-maximised rectangle is kept even while
    /// maximised or minimised, which is what RestoreBounds holds. A window
    /// that was never shown has nothing to note.
    /// </summary>
    private void RememberPlacement()
    {
        try
        {
            if (!IsLoaded || Vm?.Settings is not { } settings) return;

            var bounds = WindowState == WindowState.Normal
                ? new Rect(Left, Top, ActualWidth, ActualHeight)
                : RestoreBounds;
            if (bounds.IsEmpty) return;
            var rect = new Models.ScreenRect(bounds.Left, bounds.Top, bounds.Width, bounds.Height);
            if (!Models.WindowPlacement.IsUsable(rect)) return;

            settings.WindowLeft = rect.Left;
            settings.WindowTop = rect.Top;
            settings.WindowWidth = rect.Width;
            settings.WindowHeight = rect.Height;
            settings.WindowMaximized =
                (WindowState == WindowState.Minimized ? _stateBeforeMinimize : WindowState) == WindowState.Maximized;
        }
        catch (Exception ex)
        {
            Log.Error("could not note the window's placement", ex);
        }
    }

    /// <summary>
    /// Keeps the whole window, title bar included, inside the work area of the
    /// monitor it is on (#296): the 1180 × 760 the XAML asks for doesn't fit a
    /// 768 px-tall laptop screen. Shrinking below CompactRailBelow lets
    /// OnSizeChanged switch to the narrow rail on its own. Run at start-up and
    /// whenever the window comes back from the tray, since the monitor it was
    /// on may have changed or gone in between.
    /// </summary>
    private void FitToWorkArea()
    {
        if (WindowState != WindowState.Normal) return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        var info = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
        var monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return;

        // The work area comes in device pixels; Left/Top/Width/Height are DIPs.
        var fromDevice = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice;
        if (fromDevice is not { } transform) return;
        var topLeft = transform.Transform(new System.Windows.Point(info.rcWork.Left, info.rcWork.Top));
        var bottomRight = transform.Transform(new System.Windows.Point(info.rcWork.Right, info.rcWork.Bottom));
        var workArea = new Rect(topLeft, bottomRight);

        var current = new Rect(Left, Top, ActualWidth > 0 ? ActualWidth : Width, ActualHeight > 0 ? ActualHeight : Height);
        var fitted = WindowFit.Fit(current, workArea, MinWidth, MinHeight);
        if (fitted == current) return;

        Log.Info($"window fitted to work area {workArea}: {current} -> {fitted}");
        Width = fitted.Width;
        Height = fitted.Height;
        Left = fitted.Left;
        Top = fitted.Top;
    }

    /// <summary>
    /// Registers Ctrl+Alt+F to start the last sprint from anywhere (F4), if
    /// the setting is on. Re-run whenever that setting changes, so turning it
    /// on or off in Settings takes effect immediately, and on window close to
    /// unregister. No admin rights: RegisterHotKey is a per-user API.
    ///
    /// Always removes any hook it previously added before adding a new one —
    /// re-running this on every settings toggle without that would stack a
    /// WndProc hook per toggle, each one firing StartCommand again.
    /// </summary>
    private void SetUpGlobalHotkey()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return; // not initialised yet; OnSourceInitialized retries

        if (_hotkeyRegistered)
        {
            UnregisterHotKey(hwnd, GlobalHotkeyId);
            _hotkeyRegistered = false;
        }
        if (_hotkeySource is not null)
        {
            _hotkeySource.RemoveHook(WndProc);
            _hotkeySource = null;
        }

        if (Vm?.Settings.GlobalHotkeyEnabled != true) return;

        if (RegisterHotKey(hwnd, GlobalHotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_F))
        {
            _hotkeyRegistered = true;
            _hotkeySource = HwndSource.FromHwnd(hwnd);
            _hotkeySource?.AddHook(WndProc);
            Log.Info("global hotkey registered: Ctrl+Alt+F starts the last sprint");
        }
        else
        {
            // Another app already owns the combination. Leave the setting off
            // rather than silently doing nothing when the user presses it.
            Log.Warn("global hotkey Ctrl+Alt+F is already in use; leaving it off");
            if (Vm is { } vm)
            {
                vm.SettingsPage.GlobalHotkeyEnabled = false;
                vm.Toast("Ctrl+Alt+F is already used by another app, so the global hotkey stays off.");
            }
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == GlobalHotkeyId)
        {
            // The same command the tray's "Start sprint (last settings)" and
            // the Today button use — never a shortcut around CanStart's gates.
            QuickStart();
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void SetUpTray()
    {
        try
        {
            _trayIdleIcon = LoadIcon("FlowShield.ico");
            _trayRunningIcon = LoadIcon("FlowShield.Running.ico");
            _tray = new Forms.NotifyIcon
            {
                Icon = _trayIdleIcon,
                Visible = false,
                Text = "Basalt",
            };

            var menu = new Forms.ContextMenuStrip();
            menu.Opening += (_, _) => BuildTrayMenu(menu);
            _tray.ContextMenuStrip = menu;
            _tray.DoubleClick += (_, _) => RestoreFromTray();
            _tray.BalloonTipClicked += OnNotificationClicked;
        }
        catch (Exception ex)
        {
            _trayIdleIcon?.Dispose();
            _trayIdleIcon = null;
            _trayRunningIcon?.Dispose();
            _trayRunningIcon = null;
            Log.Error("tray icon setup failed", ex);
        }
    }

    /// <summary>
    /// Rebuilds the tray menu just before it opens (F4), so the time-left
    /// item and the running/idle items are always current — a countdown that
    /// only refreshed on launch would go stale within a minute.
    /// </summary>
    private void BuildTrayMenu(Forms.ContextMenuStrip menu)
    {
        menu.Items.Clear();

        var running = Vm?.Today.IsRunning == true;
        if (running)
        {
            menu.Items.Add(new Forms.ToolStripMenuItem($"{Vm!.Today.RemainingText} left") { Enabled = false });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Open", null, (_, _) => RestoreFromTray());
            menu.Items.Add(MiniTimerCopy.OpenLabel, null, (_, _) => OpenMiniTimer());
            // Goes through the exact F2 flow the Today button uses: bring the
            // window forward and invoke StopCommand, never end it directly.
            menu.Items.Add("End sprint", null, (_, _) => EndSprintFromTray());
        }
        else
        {
            // Bound to the same StartCommand the Today button uses, with
            // whatever length and shield were last used — they already
            // persist as AppSettings.DefaultSprintMinutes/DefaultShield.
            //
            // During a break that same command is what comes next, so the row
            // says so (F5): starting a sprint cuts the break short, which is
            // exactly what "Start next sprint" on the card and Space both do.
            // The label is the only difference — the action is unchanged.
            var onBreak = Vm?.Today.IsOnBreak == true;
            menu.Items.Add(onBreak ? "Start next sprint" : "Start sprint (last settings)", null,
                           (_, _) => QuickStart());
            menu.Items.Add("Start…", null, (_, _) => OpenToStartSprint());
            if (onBreak) menu.Items.Add(MiniTimerCopy.OpenLabel, null, (_, _) => OpenMiniTimer());
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Open Basalt", null, (_, _) => RestoreFromTray());
        }

        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => Quit());
    }

    private void QuickStart()
    {
        if (Vm is not { } vm) return;
        vm.Today.StartCommand.Execute(null);
        // F7 pauses here to ask about open apps; surface that question (#270).
        if (!vm.Today.RunningAppsPanelVisible) return;
        BringToFront();
        vm.CurrentPage = AppPage.Today;
    }

    /// <summary>Tray's "Start…": opens the window on Today without starting anything (F4).</summary>
    private void OpenToStartSprint()
    {
        if (Vm is not { } vm) return;
        BringToFront();
        vm.CurrentPage = AppPage.Today;
    }

    /// <summary>
    /// Tray's "End sprint" (F4): brings the window forward and triggers the
    /// same StopCommand the Today button uses, so Firm's confirmation and
    /// Sealed's countdown-and-phrase apply exactly as they do from the window
    /// — the tray is never a shortcut around the F2 flow.
    /// </summary>
    private void EndSprintFromTray()
    {
        if (Vm is not { } vm) return;
        BringToFront();
        vm.CurrentPage = AppPage.Today;
        vm.Today.StopCommand.Execute(null);
    }

    private static System.Drawing.Icon LoadIcon(string name)
    {
        var uri = new Uri($"pack://application:,,,/Assets/{name}", UriKind.Absolute);
        using var stream = Application.GetResourceStream(uri)?.Stream
            ?? throw new InvalidOperationException($"missing icon resource: {name}");
        using var icon = new System.Drawing.Icon(stream);
        return (System.Drawing.Icon)icon.Clone();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is MainViewModel oldVm)
        {
            oldVm.Today.PropertyChanged -= OnTodayChanged;
            oldVm.Today.EndAbandoned -= OnEndAbandoned;
            oldVm.NotificationRequested -= OnNotificationRequested;
            oldVm.SettingsPage.PropertyChanged -= OnSettingsPageChanged;
            oldVm.FirstRun.PropertyChanged -= OnFirstRunChanged;
            oldVm.SoftOverlayRequested -= OnSoftOverlayRequested;
            oldVm.SoftOverlayDismissRequested -= OnSoftOverlayDismissRequested;
            oldVm.NoticeBandRequested -= OnNoticeBandRequested;
            oldVm.Today.PropertyChanged -= OnTodayChangedForMiniTimer;
            oldVm.Today.MiniTimerRequested -= OnMiniTimerRequested;
            CloseMiniTimer();
            oldVm.OpenAppsQuestionRaised -= OnOpenAppsQuestionRaised;
            oldVm.QuickStartRequested -= OnQuickStartRequested;
            oldVm.WindowVisibility = null;
        }

        if (e.NewValue is MainViewModel newVm)
        {
            newVm.Today.PropertyChanged += OnTodayChanged;
            newVm.Today.EndAbandoned += OnEndAbandoned;
            newVm.NotificationRequested += OnNotificationRequested;
            newVm.SettingsPage.PropertyChanged += OnSettingsPageChanged;
            newVm.FirstRun.PropertyChanged += OnFirstRunChanged;
            newVm.SoftOverlayRequested += OnSoftOverlayRequested;
            newVm.SoftOverlayDismissRequested += OnSoftOverlayDismissRequested;
            newVm.NoticeBandRequested += OnNoticeBandRequested;
            newVm.Today.PropertyChanged += OnTodayChangedForMiniTimer;
            newVm.Today.MiniTimerRequested += OnMiniTimerRequested;
            newVm.OpenAppsQuestionRaised += OnOpenAppsQuestionRaised;
            newVm.QuickStartRequested += OnQuickStartRequested;
            // Whether anyone could see a card on Today right now (F6): not
            // from the tray (Hide) and not minimised. Read when a card is
            // shown, never stored, so it cannot go stale.
            newVm.WindowVisibility = () => IsVisible && WindowState != WindowState.Minimized;
        }

        UpdateTrayIcon();
        SetUpGlobalHotkey();
    }

    /// <summary>
    /// A scheduled start waits on F7's open-apps question (F6): in front, the
    /// way QuickStart puts it there (#270). The view model has already chosen Today.
    /// </summary>
    private void OnOpenAppsQuestionRaised(object? sender, EventArgs e) => BringToFront();

    /// <summary>The Jump List's "Start sprint" (1.0.10): the tray's quick start itself, not a copy of it.</summary>
    private void OnQuickStartRequested(object? sender, EventArgs e) => QuickStart();

    /// <summary>Turning the F4 hotkey setting on or off takes effect immediately.</summary>
    private void OnSettingsPageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.GlobalHotkeyEnabled))
            SetUpGlobalHotkey();
        if (e.PropertyName == nameof(SettingsViewModel.ShowMiniTimerWhenAway))
            RefreshMiniTimer();
    }

    private void OnEndAbandoned(object? sender, EventArgs e) => _quitWhenSprintEnds = false;

    // ------------------------------------------------------ notifications (F19)

    private Notification? _lastNotification;

    private void OnNotificationRequested(object? sender, Notification notification)
    {
        if (_tray is null) return;
        try
        {
            _lastNotification = notification;
            // A hidden NotifyIcon can't raise a balloon, so show it for the
            // duration — the tray is where a minimised Basalt lives anyway.
            _tray.Visible = true;
            _tray.ShowBalloonTip(5000, notification.Title, notification.Message, Forms.ToolTipIcon.None);
        }
        catch (Exception ex)
        {
            Log.Warn($"could not show a notification: {ex.Message}");
        }
    }

    private void OnNotificationClicked(object? sender, EventArgs e)
    {
        var notification = _lastNotification;
        RestoreFromTray();
        if (Vm is null || notification is null) return;

        switch (notification.Action)
        {
            case NotificationAction.OpenJournal:
                Vm.CurrentPage = AppPage.Today;
                break;
            case NotificationAction.OpenToday:
                Vm.CurrentPage = AppPage.Today;
                break;
            case NotificationAction.OpenSettingsLicense:
                Vm.CurrentPage = AppPage.Settings;
                break;
        }
    }

    // -------------------------------------------- the Soft notice (F7, roadmap 1.7)

    /// <summary>The Soft notice, while one is on screen. At most one at a time.</summary>
    private Views.SoftOverlayWindow? _softOverlay;

    /// <summary>
    /// Puts the Soft notice over the blocked app, on that app's monitor.
    ///
    /// Close asks the blocked app to close (the user's choice, never a kill);
    /// Back to work brings Basalt forward; Allow goes quiet after its wait.
    /// Soft closing something on its own would break the promise on its own
    /// shield chip.
    /// </summary>
    private void OnSoftOverlayRequested(object? sender, MainViewModel.SoftOverlayRequest request)
    {
        try
        {
            CloseSoftOverlay();

            var overlay = new Views.SoftOverlayWindow();
            overlay.Configure(request.DisplayName, request.Sentence, request.Remaining, request.RingRemaining,
                              request.Window, request.Plan, request.TryNumber, request.AllowWait, request.IsWebsite);
            overlay.CloseIt += (_, _) =>
            {
                CloseSoftOverlay();
                Vm?.SoftOverlayCloseIt(request.DisplayName);
            };
            overlay.BackToWork += (_, _) =>
            {
                CloseSoftOverlay();
                Vm?.SoftOverlayBackToWork(request.DisplayName);
                // Forward, not "the blocked app closed": the distraction is left
                // exactly where it was.
                BringToFront();
            };
            overlay.AllowFiveMinutes += (_, _) =>
            {
                CloseSoftOverlay();
                Vm?.SoftOverlayAllowFiveMinutes(request.DisplayName);
            };
            overlay.Closed += (_, _) =>
            {
                if (ReferenceEquals(_softOverlay, overlay)) _softOverlay = null;
            };

            _softOverlay = overlay;
            // The full-screen notice has the screen: the small band never sits over it.
            _noticeBand?.Dismiss();
            overlay.Show();
        }
        catch (Exception ex)
        {
            Log.Error("could not show the soft notice", ex);
        }
    }

    private void OnSoftOverlayDismissRequested(object? sender, EventArgs e) => CloseSoftOverlay();

    private void CloseSoftOverlay()
    {
        var overlay = _softOverlay;
        _softOverlay = null;
        if (overlay is null) return;
        try
        {
            overlay.Close();
        }
        catch (Exception ex)
        {
            Log.Warn($"could not close the soft notice: {ex.Message}");
        }
    }

    // ------------------------------------------ the on-screen band (item 24)

    /// <summary>The small on-screen band. One instance, made when first needed, then shown and hidden.</summary>
    private Views.NoticeBandWindow? _noticeBand;

    /// <summary>
    /// Shows the band: the close warning with its countdown, or the end of a
    /// sprint or a break. Not with its switch off, and never while the
    /// full-screen Soft notice is up. A click brings Basalt forward.
    /// </summary>
    private void OnNoticeBandRequested(object? sender, NoticeBandRequest request)
    {
        try
        {
            if (!NoticeBandPolicy.ShouldShow(Vm?.Settings.ShowNoticesOnScreen == true, _softOverlay is not null))
                return;
            if (_noticeBand is null)
            {
                _noticeBand = new Views.NoticeBandWindow();
                _noticeBand.Clicked += (_, _) => BringToFront();
            }
            _noticeBand.Present(request, () => Vm?.Blocker.IsEnforcing == true);
        }
        catch (Exception ex)
        {
            Log.Error("could not show the on-screen notice", ex);
        }
    }

    private void CloseNoticeBand()
    {
        var band = _noticeBand;
        _noticeBand = null;
        if (band is null) return;
        try
        {
            band.Close();
        }
        catch (Exception ex)
        {
            Log.Warn($"could not close the on-screen notice: {ex.Message}");
        }
    }

    // ------------------------------------------------ the mini timer (item 23)

    /// <summary>The mini timer. One instance, made when first needed, then shown and hidden.</summary>
    private Views.MiniTimerWindow? _miniTimer;

    /// <summary>Whether it is on screen and why; every change goes through <see cref="ApplyMiniTimer"/>.</summary>
    private MiniTimerState _miniTimerState;

    /// <summary>
    /// Basalt is closing. The main window disappearing is not "out of the
    /// way": without this, closing during a sprint would open a new mini
    /// timer on the way out and keep the process alive.
    /// </summary>
    private bool _miniTimerRetired;

    /// <summary>The main window going out of the way, or coming back, asks the rule again.</summary>
    private void SetUpMiniTimer()
    {
        IsVisibleChanged += (_, _) => RefreshMiniTimer();
        StateChanged += (_, _) => RefreshMiniTimer();
    }

    private void OnTodayChangedForMiniTimer(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TodayViewModel.IsRunning) or nameof(TodayViewModel.IsOnBreak))
            RefreshMiniTimer();
    }

    /// <summary>Today's "Mini timer" button.</summary>
    private void OnMiniTimerRequested(object? sender, EventArgs e) => OpenMiniTimer();

    /// <summary>
    /// Opens by itself while a sprint or a break runs and the main window is
    /// minimised or in the tray; closes by itself when nothing is running.
    /// </summary>
    private void RefreshMiniTimer()
    {
        if (Vm is not { } vm) return;
        ApplyMiniTimer(_miniTimerState.Refresh(vm.Today.IsRunning, vm.Today.IsOnBreak,
            mainWindowAway: !IsVisible || WindowState == WindowState.Minimized,
            switchOn: vm.Settings.ShowMiniTimerWhenAway));
    }

    /// <summary>Asked for, from Today or the tray: it opens and stays until the sprint and its break are over.</summary>
    private void OpenMiniTimer()
    {
        if (Vm is not { } vm) return;
        ApplyMiniTimer(_miniTimerState.Ask(vm.Today.IsRunning, vm.Today.IsOnBreak));
    }

    /// <summary>Makes the window match the state. The mini timer only shows and hides; ending a sprint stays in this window.</summary>
    private void ApplyMiniTimer(MiniTimerState state)
    {
        if (_miniTimerRetired) return;
        _miniTimerState = state;
        try
        {
            if (!state.Open)
            {
                if (_miniTimer?.IsVisible == true) _miniTimer.Hide();
                return;
            }
            if (Vm is not { } vm) return;
            if (_miniTimer is null)
            {
                _miniTimer = new Views.MiniTimerWindow { DataContext = vm.Today };
                _miniTimer.OpenRequested += (_, _) => BringToFront();
                _miniTimer.CloseRequested += (_, _) => ApplyMiniTimer(_miniTimerState.Dismiss());
                _miniTimer.Moved += (_, corner) =>
                {
                    if (Vm is not { } current) return;
                    current.Settings.MiniTimerLeft = corner.X;
                    current.Settings.MiniTimerTop = corner.Y;
                    current.SaveSettings();
                };
            }
            if (!_miniTimer.IsVisible) _miniTimer.ShowAt(vm.Settings.MiniTimerLeft, vm.Settings.MiniTimerTop);
        }
        catch (Exception ex)
        {
            Log.Error("could not show the mini timer", ex);
        }
    }

    private void CloseMiniTimer(bool forGood = false)
    {
        if (forGood) _miniTimerRetired = true;
        var timer = _miniTimer;
        _miniTimer = null;
        _miniTimerState = MiniTimerState.Closed;
        if (timer is null) return;
        try
        {
            timer.Close();
        }
        catch (Exception ex)
        {
            Log.Warn($"could not close the mini timer: {ex.Message}");
        }
    }

    /// <summary>
    /// The tray icon, its tooltip and the taskbar progress bar, refreshed every
    /// tick of a running sprint: the notification area itself becomes the timer.
    /// </summary>
    private void UpdateTrayIcon()
    {
        var running = Vm?.Today.IsRunning == true;
        var onBreak = Vm?.Today.IsOnBreak == true;
        var remaining = Vm?.Today.Remaining ?? TimeSpan.Zero;

        if (_tray is not null)
        {
            // While a sprint runs the tray icon stays visible even with the
            // window open: it is the countdown.
            if (running || onBreak) _tray.Visible = true;

            _tray.Text = NotificationPolicy.TrayText(
                running, Vm?.Today.SelectedShield ?? ShieldLevel.Firm, remaining, onBreak);

            // No countdown icon during a break: the icon is the shield's, and
            // during a break the shield is down (F5).
            var countdown = running ? NotificationPolicy.TrayIconText(remaining) : null;
            if (countdown is null)
            {
                _tray.Icon = _trayIdleIcon;
                _countdownText = null;
            }
            else if (countdown != _countdownText)
            {
                _countdownText = countdown;
                var icon = CountdownIcon(countdown);
                if (icon is not null)
                {
                    _tray.Icon = icon;
                    _countdownIcon?.Dispose();
                    _countdownIcon = icon;
                }
                else
                {
                    _tray.Icon = _trayRunningIcon;
                }
            }
        }

        // Windows 11 hides new tray icons in the overflow until the user drags
        // one out, so the countdown also goes in the title: the taskbar button's
        // tooltip and thumbnail then show the time left without any setup.
        Title = onBreak ? $"Basalt — {NotificationPolicy.BreakLabel(remaining)}"
              : running ? $"Basalt — {Vm?.Today.RemainingText}"
              : "Basalt";

        // Taskbar button: a progress bar for as long as the sprint runs.
        if (TaskbarItemInfo is not null)
        {
            TaskbarItemInfo.ProgressState = running
                ? System.Windows.Shell.TaskbarItemProgressState.Normal
                : System.Windows.Shell.TaskbarItemProgressState.None;
            TaskbarItemInfo.ProgressValue = Vm?.Today.Progress ?? 0;
        }
    }

    private string? _countdownText;
    private System.Drawing.Icon? _countdownIcon;

    /// <summary>
    /// Draws the minutes left as the tray icon. Null if drawing fails, or if
    /// the colour tokens are unavailable — the icon is drawn in primary on
    /// primary-ink (DESIGN_SYSTEM.md §12 "Tray icon"), which change with the
    /// theme (F21), and there is no hard-coded pair to fall back to.
    /// </summary>
    private static System.Drawing.Icon? CountdownIcon(string text)
    {
        if (!ThemeService.TryColour("PrimaryColor", out var primary)
            || !ThemeService.TryColour("PrimaryInkColor", out var primaryInk))
        {
            return null;
        }

        try
        {
            using var bitmap = new System.Drawing.Bitmap(32, 32);
            using (var g = System.Drawing.Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.Clear(System.Drawing.Color.Transparent);

                using var background = new System.Drawing.SolidBrush(Gdi(primary));
                g.FillEllipse(background, 0, 0, 31, 31);

                var size = text.Length >= 3 ? 13f : 17f;
                using var font = new System.Drawing.Font("Segoe UI", size, System.Drawing.FontStyle.Bold,
                    System.Drawing.GraphicsUnit.Pixel);
                using var ink = new System.Drawing.SolidBrush(Gdi(primaryInk));
                using var format = new System.Drawing.StringFormat
                {
                    Alignment = System.Drawing.StringAlignment.Center,
                    LineAlignment = System.Drawing.StringAlignment.Center,
                };
                g.DrawString(text, font, ink, new System.Drawing.RectangleF(0, 0, 32, 32), format);
            }

            var handle = bitmap.GetHicon();
            try
            {
                // Clone, then free the handle GetHicon created — otherwise every
                // minute of every sprint leaks a GDI icon handle.
                using var shared = System.Drawing.Icon.FromHandle(handle);
                return (System.Drawing.Icon)shared.Clone();
            }
            finally
            {
                DestroyIcon(handle);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"countdown tray icon unavailable: {ex.Message}");
            return null;
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr handle);

    /// <summary>A WPF token colour as the GDI+ colour the tray drawing needs.</summary>
    private static System.Drawing.Color Gdi(System.Windows.Media.Color colour) =>
        System.Drawing.Color.FromArgb(colour.A, colour.R, colour.G, colour.B);

    /// <summary>
    /// Redraws everything that was coloured in code rather than by a resource
    /// reference: the tray countdown icon, and the title bar, which DWM paints
    /// dark or light for us (F21).
    /// </summary>
    private void OnThemeChanged(object? sender, EventArgs e)
    {
        _countdownText = null;
        _countdownIcon?.Dispose();
        _countdownIcon = null;
        ApplyTitleBarTheme();
        UpdateTrayIcon();
    }

    /// <summary>
    /// Asks DWM for a dark or light title bar so the standard chrome matches
    /// the app's theme. Harmless on Windows builds that don't support it.
    /// </summary>
    private void ApplyTitleBarTheme()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int dark = ThemeService.IsLight ? 0 : 1;
            DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));
        }
        catch (Exception ex)
        {
            Log.Warn($"title bar theme unavailable: {ex.Message}");
        }
    }

    /// <summary>
    /// Really exit. During a sprint, quitting is ending it: it goes through
    /// exactly what the End button would do at that moment. Inside the grace
    /// period that is a free cancel; at Soft it is an immediate end, recorded
    /// as ended early; at Firm or Sealed the window opens on that sprint's end
    /// flow, and Basalt quits only once the sprint has actually ended —
    /// otherwise Quit would be a one-click way around the countdown and phrase.
    ///
    /// Soft used to skip this altogether (#204): nothing was recorded, the
    /// sprint stayed saved as running, and the next launch resumed a sprint the
    /// user had walked away from. A Windows shutdown never comes through here
    /// (Window.Closing isn't raised when the session ends), so a sprint still
    /// survives a restart the way F3 intends.
    /// </summary>
    private void Quit()
    {
        // RequestEnd answers true when the sprint ended there and then (a
        // cancel, or Soft's immediate end), so quitting simply carries on. Only
        // a panel that needs answering brings the window back from the tray.
        if (Vm is { } vm && NeedsEndFlowToQuit(vm) && !vm.Today.RequestEnd())
        {
            RestoreFromTray();
            vm.CurrentPage = AppPage.Today;
            _quitWhenSprintEnds = true;
            vm.Toast("End the sprint to quit Basalt.");
            Log.Info("quit deferred until the running sprint ends");
            return;
        }

        _reallyClosing = true;
        Close();
    }

    private static bool NeedsEndFlowToQuit(MainViewModel vm) => vm.Today.IsRunning;

    private void OnTodayChanged(object? sender, PropertyChangedEventArgs e)
    {
        // Remaining ticks every second while a sprint runs; it is what keeps the
        // countdown in the notification area current.
        // Remaining also ticks every second during a break (F5), which is what
        // puts "Break · 4:59" in the tooltip and the window title.
        if (e.PropertyName is nameof(TodayViewModel.Remaining) or nameof(TodayViewModel.IsRunning)
            or nameof(TodayViewModel.IsOnBreak))
            UpdateTrayIcon();

        if (e.PropertyName != nameof(TodayViewModel.IsRunning)) return;

        if (_quitWhenSprintEnds && Vm?.Today.IsRunning == false)
        {
            _quitWhenSprintEnds = false;
            _reallyClosing = true;
            Close();
        }
    }

    /// <summary>
    /// Shows this window on top when Basalt is opened again (roadmap 1.3).
    /// Leaves the page and any running sprint or end panel exactly as they are.
    /// </summary>
    public void BringToFront()
    {
        RestoreFromTray();
        // Windows won't hand focus to a background process on request; a brief
        // Topmost flip reliably puts the window in front anyway.
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void RestoreFromTray()
    {
        Show();
        // Only out of minimised, and back to what it was: this used to set
        // Normal every time, which un-maximised a maximised window (item 28).
        if (WindowState == WindowState.Minimized) WindowState = _stateBeforeMinimize;
        FitToWorkArea();
        Activate();
        // The countdown stays in the tray during a sprint; otherwise the icon goes.
        if (_tray is not null) _tray.Visible = Vm?.Today.IsRunning == true;
    }

    /// <summary>
    /// Gives a window that has never been shown its handle (item 17). The
    /// global hotkey is registered against the handle, in OnSourceInitialized,
    /// and that used to wait for the first Show: after Start with Windows,
    /// Ctrl+Alt+F did nothing until the window had been opened once.
    /// EnsureHandle creates the handle and raises SourceInitialized without
    /// showing anything. A failure costs the hotkey until the window opens,
    /// as before, and never the tray start itself.
    /// </summary>
    private void EnsureHandleWhileHidden()
    {
        try
        {
            new WindowInteropHelper(this).EnsureHandle();
        }
        catch (Exception ex)
        {
            Log.Error("could not create the window handle while hidden; the global hotkey waits for the window", ex);
        }
    }

    /// <summary>
    /// Starts the already-initialized application without displaying its main
    /// window. Returns false when the shell tray icon is unavailable so startup
    /// can fall back to a normal visible window.
    /// </summary>
    public bool StartInTray()
    {
        if (_tray is null) return false;

        try
        {
            _tray.Visible = true;
            Hide();
            Log.Info("started in tray");
            EnsureHandleWhileHidden();
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("could not start in tray", ex);
            return false;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing hides to tray by default; the tray menu's Quit really exits.
        if (!_reallyClosing && Vm?.Settings.MinimizeToTrayOnClose == true && _tray is not null)
        {
            e.Cancel = true;
            // Saved now: a copy in the tray usually ends with Windows shutting down.
            RememberPlacement();
            Vm.SaveSettings();
            Hide();
            _tray.Visible = true;
            // Guarding is only claimed while something is guarded (item 21).
            _tray.ShowBalloonTip(2500, "Basalt",
                ShellCopy.ClosedToTray(Vm.IsSprintRunning, AppBlockerService.IsWithinSleepWindow(Vm.Settings)),
                Forms.ToolTipIcon.Info);
            Log.Info("minimised to tray on close");
            return;
        }

        // Closing for real (minimise-to-tray is off) goes through the same
        // end flow as the tray's Quit.
        if (!_reallyClosing && Vm is { } vm && NeedsEndFlowToQuit(vm))
        {
            e.Cancel = true;
            // Close() can't be called again from inside Closing, so run after it.
            Dispatcher.BeginInvoke(Quit);
            return;
        }

        try
        {
            CloseSoftOverlay();
            CloseNoticeBand();
            CloseMiniTimer(forGood: true);
            if (Vm is { } currentVm)
            {
                currentVm.Today.PropertyChanged -= OnTodayChanged;
                currentVm.Today.EndAbandoned -= OnEndAbandoned;
                currentVm.SettingsPage.PropertyChanged -= OnSettingsPageChanged;
                currentVm.FirstRun.PropertyChanged -= OnFirstRunChanged;
                currentVm.SoftOverlayRequested -= OnSoftOverlayRequested;
                currentVm.SoftOverlayDismissRequested -= OnSoftOverlayDismissRequested;
                // A Jump List launch handed over mid-shutdown must not reach a
                // closed window: not its quick start, not F7's question
                // (BringToFront, then Show), not a notification.
                currentVm.QuickStartRequested -= OnQuickStartRequested;
                currentVm.OpenAppsQuestionRaised -= OnOpenAppsQuestionRaised;
                currentVm.NotificationRequested -= OnNotificationRequested;
                currentVm.NoticeBandRequested -= OnNoticeBandRequested;
                currentVm.Today.PropertyChanged -= OnTodayChangedForMiniTimer;
                currentVm.Today.MiniTimerRequested -= OnMiniTimerRequested;
            }
            RememberPlacement();
            // Delete everything already removed these settings (#271).
            if (Vm?.SkipSaveOnExit != true) Vm?.SaveSettings();
            if (_hotkeyRegistered)
            {
                UnregisterHotKey(new WindowInteropHelper(this).Handle, GlobalHotkeyId);
                _hotkeyRegistered = false;
            }
            if (_hotkeySource is not null)
            {
                _hotkeySource.RemoveHook(WndProc);
                _hotkeySource = null;
            }
            if (_tray is not null)
            {
                _tray.Visible = false;
                _tray.Dispose();
                _tray = null;
            }
            _trayIdleIcon?.Dispose();
            _trayIdleIcon = null;
            _trayRunningIcon?.Dispose();
            _trayRunningIcon = null;
            _countdownIcon?.Dispose();
            _countdownIcon = null;
        }
        catch (Exception ex)
        {
            Log.Error("close cleanup failed", ex);
        }

        base.OnClosing(e);
        Application.Current.Shutdown();
    }
}
