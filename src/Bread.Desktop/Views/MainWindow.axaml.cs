namespace Bread.Desktop.Views;

using System;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Bread.Desktop.ViewModels;
using ShadUI;

/// <summary>
/// Main window code-behind. It handles view concerns (the collapsible activity log, tray
/// show/hide behavior and close/minimize interception) and leaves all state and commands to
/// <see cref="MainViewModel"/>.
/// </summary>
public partial class MainWindow : ShadUI.Window
{
    private MainViewModel? _viewModel;
    private Control? _currentPage;
    private string _currentPageKey = string.Empty;
    private bool _logScrollPending;
    private bool _initialNavigationDone;
    private bool _exitRequested;

    // ShadUI enables an HTMAXBUTTON snap-layout hit test hook on the custom title bar. With
    // Avalonia 12 that turns the maximize button into a non-client area, so client clicks never
    // reach the button and maximize does nothing. Allow the template to install its handlers,
    // then switch the hook off so the title-bar maximize button works like a normal button.
    private static readonly FieldInfo? SnapLayoutEnabledField =
        typeof(ShadUI.Window).GetField("_snapLayoutEnabled", BindingFlags.Instance | BindingFlags.NonPublic);

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        Closed += OnClosed;
        PropertyChanged += OnWindowPropertyChanged;
    }

    /// <summary>
    /// Allows the window to close for an intentional application exit (tray Exit, OS shutdown
    /// or application shutdown) instead of hiding to the tray.
    /// </summary>
    public void PrepareForExit() => _exitRequested = true;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (SnapLayoutEnabledField is not null)
        {
            SnapLayoutEnabledField.SetValue(this, false);
        }
    }

    /// <summary>Shows and activates the window from the tray or a second-instance activation.</summary>
    public void ShowFromTray()
    {
        if (_exitRequested)
        {
            return;
        }

        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    /// <summary>Hides the window to the system tray while capture, hotkeys and tray stay active.</summary>
    public void HideToTray()
    {
        if (_exitRequested)
        {
            return;
        }

        ShowInTaskbar = false;
        Hide();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
    }

    /// <summary>Toggles the main window between visible and hidden-to-tray.</summary>
    public void ToggleVisibilityFromTray()
    {
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            HideToTray();
        }
        else
        {
            ShowFromTray();
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_exitRequested && _viewModel?.CurrentSettings.General.CloseToTray == true)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        base.OnClosing(e);
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != WindowStateProperty
            || _exitRequested
            || WindowState != WindowState.Minimized
            || _viewModel?.CurrentSettings.General.MinimizeToTray != true)
        {
            return;
        }

        // Wait for the minimize transition to settle before hiding the taskbar button.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!_exitRequested
                    && WindowState == WindowState.Minimized
                    && _viewModel?.CurrentSettings.General.MinimizeToTray == true)
                {
                    HideToTray();
                }
            },
            DispatcherPriority.Background);
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (_initialNavigationDone)
        {
            return;
        }

        _initialNavigationDone = true;
        NavigateByKey(ShellNavigation.Controllers);
    }

    private void OnNavItemClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { Tag: string key })
        {
            NavigateByKey(key);
        }
    }

    private void OnNavigationRequested(object? sender, string pageKey) =>
        Dispatcher.UIThread.Post(() => NavigateByKey(pageKey));

    private void NavigateByKey(string pageKey)
    {
        if (!ShellNavigation.TryResolve(pageKey, out var pageType))
        {
            return;
        }

        _currentPageKey = pageKey;
        if (_currentPage?.GetType() == pageType)
        {
            UpdateNavSelection(pageKey);
            _viewModel?.SetCurrentPage(pageKey);
            return;
        }

        var page = (Control)Activator.CreateInstance(pageType)!;
        page.DataContext = DataContext;
        _currentPage = page;
        PageHost.Content = page;
        UpdateNavSelection(pageKey);
        _viewModel?.SetCurrentPage(pageKey);
    }

    private void UpdateNavSelection(string pageKey)
    {
        foreach (var item in NavItemsPanel.Children.OfType<SidebarItem>())
        {
            item.IsChecked = string.Equals(item.Tag as string, pageKey, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        DetachLogSubscriptions();
        _viewModel = DataContext as MainViewModel;
        if (_viewModel is not null)
        {
            _viewModel.LogEntries.CollectionChanged += OnLogEntriesChanged;
            _viewModel.NavigationRequested += OnNavigationRequested;
            if (!string.IsNullOrEmpty(_currentPageKey))
            {
                _viewModel.SetCurrentPage(_currentPageKey);
            }
        }

        if (_currentPage is not null)
        {
            _currentPage.DataContext = DataContext;
        }
    }

    private void OnLogEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScheduleLogScroll();

    private void OnToggleLogClick(object? sender, RoutedEventArgs e)
    {
        var show = !LogPanel.IsVisible;
        LogPanel.IsVisible = show;
        LogToggleButton.Content = show ? "Hide log" : "Activity log";
        if (show)
        {
            ScheduleLogScroll();
        }
    }

    /// <summary>
    /// Scrolls the activity log after the current dispatcher operation finishes so the
    /// collection change has been fully applied before the list scrolls to the latest entry.
    /// </summary>
    private void ScheduleLogScroll()
    {
        if (_logScrollPending || !LogPanel.IsVisible)
        {
            return;
        }

        _logScrollPending = true;
        Dispatcher.UIThread.Post(
            () =>
            {
                _logScrollPending = false;
                if (_viewModel is null
                    || !IsLoaded
                    || !LogPanel.IsVisible
                    || _viewModel.LogEntries.Count == 0)
                {
                    return;
                }

                LogList.ScrollIntoView(_viewModel.LogEntries[^1]);
            },
            DispatcherPriority.Background);
    }

    private void OnClosed(object? sender, EventArgs e) => DetachLogSubscriptions();

    private void DetachLogSubscriptions()
    {
        if (_viewModel is not null)
        {
            _viewModel.LogEntries.CollectionChanged -= OnLogEntriesChanged;
            _viewModel.NavigationRequested -= OnNavigationRequested;
            _viewModel = null;
        }

        _logScrollPending = false;
    }
}
