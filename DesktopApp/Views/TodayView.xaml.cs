using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using FlowShield.Infrastructure;
using FlowShield.ViewModels;

namespace FlowShield.Views;

public partial class TodayView : UserControl
{
    public TodayView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>
    /// The fraction of the sprint or break still to run, 1 at the start and 0
    /// at the end: the ring counts down, so it drains. Animated between the
    /// view model's once-a-second Progress ticks so the arc glides instead of
    /// stepping (DESIGN_SYSTEM.md §7).
    /// </summary>
    public static readonly DependencyProperty RingRemainingProperty = DependencyProperty.Register(
        nameof(RingRemaining), typeof(double), typeof(TodayView), new PropertyMetadata(1.0));

    public double RingRemaining
    {
        get => (double)GetValue(RingRemainingProperty);
        set => SetValue(RingRemainingProperty, value);
    }

    /// <summary>A tick moves the ring by far less than this; anything bigger (a
    /// new sprint, a restored one, the end) jumps rather than sweeping.</summary>
    private const double GlideAtMost = 0.1;

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is INotifyPropertyChanged old) old.PropertyChanged -= OnViewModelChanged;
        if (e.NewValue is INotifyPropertyChanged now) now.PropertyChanged += OnViewModelChanged;
        if (e.NewValue is TodayViewModel vm)
        {
            ShowProgress(vm.Progress, glide: false);
            PlaceBreakSection(vm);
        }
    }

    /// <summary>
    /// A sprint starting brings the page back to the top, so the ring and its
    /// End button are never left scrolled up out of sight; and the break's
    /// section and the controls follow the Now card's state.
    /// </summary>
    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not TodayViewModel vm) return;
        switch (e.PropertyName)
        {
            case nameof(TodayViewModel.Progress):
                ShowProgress(vm.Progress, glide: true);
                break;
            case nameof(TodayViewModel.IsRunning):
                FitTimer();
                if (vm.IsRunning)
                {
                    vm.ProgressExpanded = false;
                    ShieldPicker.IsChecked = PlanToggle.IsChecked = false;
                    PageScroll.ScrollToTop();
                }
                PlaceBreakSection(vm);
                break;
            case nameof(TodayViewModel.IntentionText):
                if (vm.IntentionText.Length > 0) PlanToggle.IsChecked = true;
                PlanToggle.Content = vm.IntentionText.Length > 0 ? "Your intention" : "Add an intention";
                break;
            case nameof(TodayViewModel.ProgressExpanded):
                if (vm.ProgressExpanded)
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => MomentumCard.BringIntoView());
                break;
            case nameof(TodayViewModel.JournalPromptVisible):
            case nameof(TodayViewModel.BreakPanelVisible):
                PlaceBreakSection(vm);
                break;
            case nameof(TodayViewModel.IsOnBreak):
                PlaceBreakSection(vm);
                // The offer can be below the fold. Let the new ring replace
                // the summary mark before bringing the countdown into view.
                if (vm.IsOnBreak)
                    Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () => PageScroll.ScrollToTop());
                break;
            case nameof(TodayViewModel.RunningAppsPanelVisible):
                // "Not now" (or Escape) collapses the button that had focus.
                // Hand it to Start once the ready state is drawn, so the
                // keyboard is not left pointing at nothing. Only when focus
                // was in the question: WPF moves focus off a collapsed
                // element later, so it still reads as inside it here.
                if (!vm.RunningAppsPanelVisible && vm.ReadyVisible
                    && RunningAppsQuestion.IsKeyboardFocusWithin)
                    Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                    {
                        if (StartButton.IsVisible) StartButton.Focus();
                    });
                break;
        }
    }

    // ---- Sealed's sentence is typed, not pasted (overhaul item 22)
    //
    // Four ways in for the clipboard, each closed where it arrives: the paste
    // command (which Ctrl+V, Shift+Insert and a context menu all raise), the
    // keys themselves, the data as it lands, and a drop. The box has no
    // context menu and AllowDrop is off in the XAML as well.

    /// <summary>Whatever raised it, pasted data never lands in the box.</summary>
    private void OnEndPhrasePasting(object sender, DataObjectPastingEventArgs e) => e.CancelCommand();

    /// <summary>The Paste command reports itself unavailable here.</summary>
    private void OnEndPhraseCanExecute(object sender, CanExecuteRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Paste) return;
        e.CanExecute = false;
        e.Handled = true;
    }

    /// <summary>
    /// Ctrl+V and Shift+Insert do nothing. Exact modifiers, so AltGr+V (Ctrl
    /// and Alt together, a typed character on some keyboards) still types.
    /// </summary>
    private void OnEndPhraseKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var paste = (key == Key.V && Keyboard.Modifiers == ModifierKeys.Control)
                    || (key == Key.Insert && Keyboard.Modifiers == ModifierKeys.Shift);
        if (paste) e.Handled = true;
    }

    /// <summary>Text dragged from another window is not typing either.</summary>
    private void OnEndPhraseDrag(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;
        e.Handled = true;
    }

    /// <summary>Puts keyboard focus back on Set up when the setup panel closes, if it is showing.</summary>
    public void FocusSetUp()
    {
        if (SetUpButton.IsVisible) SetUpButton.Focus();
    }

    private void ShowProgress(double progress, bool glide)
    {
        var target = Math.Clamp(1 - progress, 0, 1);
        var from = RingRemaining;
        if (glide && Motion.AnimationsEnabled && target < from && from - target <= GlideAtMost)
        {
            // Linear over the second until the next tick lands exactly where
            // this one ends, so the sweep never speeds up or pauses.
            BeginAnimation(RingRemainingProperty, new DoubleAnimation(from, target, TimeSpan.FromSeconds(1)));
            return;
        }
        BeginAnimation(RingRemainingProperty, null);
        RingRemaining = target;
    }

    /// <summary>
    /// Once the summary is dismissed, move the running break's controls
    /// directly under its countdown. Each control has just one tab stop.
    /// </summary>
    private void PlaceBreakSection(TodayViewModel vm)
    {
        // After the journal closes, Start sprint becomes the primary action again.
        StartBreakButton.SetResourceReference(StyleProperty, vm.JournalPromptVisible ? "BtnPrimary" : "BtnGhost");
        var inCard = vm.IsOnBreak && !vm.JournalPromptVisible;
        var host = inCard ? BreakHostInCard : BreakHostBelow;
        if (!ReferenceEquals(host.Content, BreakSection))
        {
            BreakHostInCard.Content = null;
            BreakHostBelow.Content = null;
            host.Content = BreakSection;
        }

        // In the card the buttons go under the words; under it, beside them.
        Grid.SetRow(BreakButtons, inCard ? 1 : 0);
        Grid.SetColumn(BreakButtons, inCard ? 0 : 1);
        BreakButtons.Margin = inCard ? new Thickness(0, 16, 0, 0) : new Thickness(0);
        BreakCard.Visibility = !inCard && vm.BreakPanelVisible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnShieldChosen(object sender, RoutedEventArgs e)
    {
        ShieldPicker.IsChecked = false;
        ShieldPicker.Focus();
    }

    private void OnPlanOpened(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => PlanInput.Focus());

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) => FitTimer();

    private void FitTimer()
    {
        var compact = ActualHeight < 560;
        var running = DataContext is TodayViewModel { IsRunning: true };
        var size = Math.Clamp(ActualHeight - (running ? 268 : 358), 154, running ? 320 : 278);
        RingScale.Width = RingScale.Height = size;
        Glow.Width = Glow.Height = size * 1.42;
        Glow.Margin = new Thickness(-size * .25);
        NowCard.Margin = new Thickness(0, compact ? 0 : running ? 42 : 12, 0, 0);
        NowSide.Margin = new Thickness(0, compact ? 8 : 20, 0, 0);
        // Keep the break offer in reach on short screens. The result is
        // still announced by SessionStateText and the minutes heading.
        LitMark.Height = compact ? 0 : 96;
        LitMark.Margin = new Thickness(0, compact ? 0 : 16, 0, 0);
        SummaryStats.Margin = compact ? new Thickness(0, 8, 0, 4) : new Thickness(0, 24, 0, 12);
        BreakCard.Margin = new Thickness(0, compact ? 8 : 24, 0, 0);
        BreakCard.Padding = new Thickness(20, compact ? 8 : 16, 20, compact ? 8 : 16);
        StartButton.Height = compact ? 40 : 50;
    }
}
