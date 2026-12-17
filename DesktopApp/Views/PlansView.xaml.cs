using System.Windows;
using System.Windows.Controls;
using FlowShield.ViewModels;

namespace FlowShield.Views;

public partial class PlansView : UserControl
{
    private MainViewModel? _main;

    public PlansView()
    {
        InitializeComponent();
        SchedulesTab.IsChecked = true;
        DataContextChanged += (_, e) =>
        {
            if (_main is not null) _main.PlansSectionRequested -= OnSectionRequested;
            _main = e.NewValue as MainViewModel;
            if (_main is not null) _main.PlansSectionRequested += OnSectionRequested;
        };
        // An editor opening scrolls itself into view (BlockedAppsView, ScheduleView).
        AddHandler(EditorOpenedEvent, new RoutedEventHandler(OnEditorOpened));
    }

    /// <summary>Raised by a section when one of its editors opens, so the page can show it.</summary>
    public static readonly RoutedEvent EditorOpenedEvent = EventManager.RegisterRoutedEvent(
        "EditorOpened", RoutingStrategy.Bubble, typeof(RoutedEventHandler), typeof(PlansView));

    private void OnSectionRequested(object? sender, PlansSection section)
    {
        var tab = section switch
        {
            PlansSection.Schedules => SchedulesTab,
            PlansSection.Templates => TemplatesTab,
            _ => BlocklistsTab,
        };
        tab.IsChecked = true;
        PageScroll.ScrollToTop();
    }

    private void OnSectionChecked(object sender, RoutedEventArgs e)
    {
        BlocklistsSection.Visibility = sender == BlocklistsTab ? Visibility.Visible : Visibility.Collapsed;
        SchedulesSection.Visibility = sender == BlocklistsTab ? Visibility.Collapsed : Visibility.Visible;
        SchedulesSection.SchedulesCard.Visibility = sender == SchedulesTab ? Visibility.Visible : Visibility.Collapsed;
        SchedulesSection.TemplatesCard.Visibility = sender == TemplatesTab ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
    }

    /// <summary>
    /// Shows an editor that has just opened. Not BringIntoView: that puts a
    /// tall editor's first pixel at the top of the page and cuts its card's
    /// header in half (overhaul item 29). PlanEditors.ScrollOffsetFor keeps
    /// the header when the editor sits under it, and never hides the editor's top.
    /// </summary>
    private void OnEditorOpened(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not FrameworkElement editor) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (!editor.IsVisible || !PageScroll.IsAncestorOf(editor)) return;
            PageScroll.UpdateLayout();
            var card = CardOf(editor);
            var offset = PageScroll.VerticalOffset;
            var editorTop = offset + editor.TransformToAncestor(PageScroll).Transform(new System.Windows.Point(0, 0)).Y;
            var cardTop = offset + card.TransformToAncestor(PageScroll).Transform(new System.Windows.Point(0, 0)).Y;
            PageScroll.ScrollToVerticalOffset(FlowShield.Models.PlanEditors.ScrollOffsetFor(
                offset, PageScroll.ViewportHeight, cardTop, editorTop, editor.ActualHeight));
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>The section card an editor sits in: ListCard, SchedulesCard or TemplatesCard.</summary>
    private FrameworkElement CardOf(FrameworkElement editor)
    {
        for (DependencyObject? node = editor; node is not null && !ReferenceEquals(node, PageScroll);
             node = System.Windows.Media.VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, BlocklistsSection.ListCard) || ReferenceEquals(node, SchedulesSection.SchedulesCard)
                || ReferenceEquals(node, SchedulesSection.TemplatesCard))
                return (FrameworkElement)node;
        }
        return editor;
    }
}
