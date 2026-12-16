using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Nanook.NKit;
using NKit.Ui.Models;
using NKit.Ui.Services;
using NKit.Ui.ViewModels;
using Splat;
using System;
using System.Collections.ObjectModel;

namespace NKit.Ui.Views
{
    public partial class MainWindow : Window
    {
        private bool _useNativeTitleBar;
    private bool _explicitShutdown;

        public MainWindow()
        {
            InitializeComponent();

            // On Linux, apply window decoration mode from persisted settings
            if (OperatingSystem.IsLinux())
            {
                YamlConfigurationStore settingsStore = Locator.Current.GetService<ISettingsStore>() as Services.YamlConfigurationStore;
                string mode = settingsStore?.GetWindowDecorationMode() ?? "csd";

                if (string.Equals(mode, "native", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(mode, "ssd", StringComparison.OrdinalIgnoreCase))
                {
                    // Native title bar: let the WM provide decorations
                    WindowDecorations = Avalonia.Controls.WindowDecorations.Full;
                    ExtendClientAreaToDecorationsHint = false;
                    ExtendClientAreaTitleBarHeightHint = -1;
                    _useNativeTitleBar = true;
                    Title = $"NKit v{Nanook.NKit.AppSettings.GetVersion()}";

                    // Hide client-drawn caption buttons (native WM provides its own)
                    StackPanel captionButtons = this.FindControl<Avalonia.Controls.StackPanel>("LinuxCaptionButtons");
                    if (captionButtons != null)
                        captionButtons.IsVisible = false;
                }
                else
                {
                    // CSD mode: owner-drawn chrome provides the visual identity.
                    // Set the title for the WM taskbar/Alt-Tab switcher - the AXAML chrome
                    // has no binding to Window.Title so it will not appear over the logo.
                    WindowDecorations = Avalonia.Controls.WindowDecorations.None;
                    Title = $"NKit v{Nanook.NKit.AppSettings.GetVersion()}";
                }
            }
            else
            {
                // Windows / macOS: extended client area with owner-drawn SVG logo chrome.
                // Set Title so the OS taskbar / Alt+Tab shows the app name. The drawn
                // CSD title TextBlock is hidden via style (WindowDrawnDecorations) so it
                // does not overlay the custom logo - this was not possible before Avalonia 12.2.
                Title = $"NKit v{Nanook.NKit.AppSettings.GetVersion()}";
            }

            DataContext = new MainWindowViewModel();

        // Minimize to tray: hide the window (and taskbar entry) when minimised.
        // Minimize to tray: Windows only - hide the window when minimised so the
        // tray icon (set up in App.axaml.cs) is the only way to restore it.
        // On Linux the tray icon is disabled (Avalonia issue #21979), so minimising
        // just reduces to the taskbar as normal.
        if (OperatingSystem.IsWindows())
        {
            this.PropertyChanged += (sender, e) =>
            {
                if (e.Property == WindowStateProperty && WindowState == WindowState.Minimized)
                {
                    ShowInTaskbar = false;
                    this.Hide();
                }
            };
        }

        // With ShutdownMode=OnExplicitShutdown, wire the X button to actually close.
        // Guard against re-entry: TryShutdown closes all windows which fires Closing again.
        // Guard against double-shutdown: if the OS (e.g. Windows Update) initiates shutdown,
        // Avalonia calls DoShutdown itself before firing Closing, so TryShutdown throws
        // InvalidOperationException - catch it and let the in-progress shutdown continue.
        Closing += (_, _) =>
        {
            if (_explicitShutdown) return;
            _explicitShutdown = true;
            if (Avalonia.Application.Current?.ApplicationLifetime is
                Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
            {
                try
                {
                    desktop.TryShutdown();
                }
                catch (InvalidOperationException) { } // already shutting down - let it proceed
            }
        };
        }

        private void filter_KeyUp(object sender, KeyEventArgs e)
        {
            if (sender is TextBox filter)
            {
                MainWindowViewModel dataContext = DataContext as MainWindowViewModel;

                string filterText = filter.Text;

                (SystemType systemType, ObservableCollection<SystemType> systemTypes) = dataContext.GetFilteredSystemTypes(filterText, dataContext.SystemTypes);

                dataContext.SystemTypes = systemTypes;

                dataContext.SetTasksFromSystem(systemType);

                dataContext.UpdateSettingsFromStore(systemType);

                refreshUi();
            }
        }

        private void system_OnSelectionChanged(object sender, SelectionChangedEventArgs e) => refreshUi();

        private void task_OnSelectionChanged(object sender, SelectionChangedEventArgs e) => refreshUi();

        private void task_OnTapped(object sender, TappedEventArgs e)
        {
            // This will handle clicks on already selected items
            MainWindowViewModel dataContext = DataContext as MainWindowViewModel;

            // Manually fire the SystemOrTaskUpdatedEvent to trigger settings panel expansion
            // even when clicking on an already selected task
            MainWindowViewModel.SystemOrTaskUpdatedEvent?.Invoke(this, new SystemOrTaskChangedEventArgs
            {
                IsSystemChange = false,
                IsTaskChange = true,
                System = dataContext.SelectedSystem,
                Task = dataContext.SelectedTask
            });

            refreshUi();
        }

        private void refreshUi()
        {
            ListBox lboxTasks = this.Find<ListBox>("lboxTasks");
            ListBox lboxSystems = this.Find<ListBox>("lboxSystems");
            MainWindowViewModel dataContext = DataContext as MainWindowViewModel;

            Dispatcher.UIThread.Post(() =>
            {
                lboxTasks.SelectedItem = dataContext.SelectedTask;
                lboxSystems.SelectedItem = dataContext.SelectedSystem;
                dataContext.RefreshSystemsAndTasks(null);
            });
        }

        private void minimizeWindow(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void maximizeWindow(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void closeWindow(object sender, RoutedEventArgs e) => Close();

        private void titleBar_PointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (_useNativeTitleBar) return;

            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                if (e.ClickCount == 2)
                {
                    WindowState = WindowState == WindowState.Maximized
                        ? WindowState.Normal
                        : WindowState.Maximized;
                }
                else
                {
                    BeginMoveDrag(e);
                }
            }
        }

        private void resizeN_PointerPressed(object sender, PointerPressedEventArgs e) => BeginResizeDrag(WindowEdge.North, e);
        private void resizeS_PointerPressed(object sender, PointerPressedEventArgs e) => BeginResizeDrag(WindowEdge.South, e);
        private void resizeW_PointerPressed(object sender, PointerPressedEventArgs e) => BeginResizeDrag(WindowEdge.West, e);
        private void resizeE_PointerPressed(object sender, PointerPressedEventArgs e) => BeginResizeDrag(WindowEdge.East, e);
        private void resizeSE_PointerPressed(object sender, PointerPressedEventArgs e) => BeginResizeDrag(WindowEdge.SouthEast, e);
        private void resizeSW_PointerPressed(object sender, PointerPressedEventArgs e) => BeginResizeDrag(WindowEdge.SouthWest, e);
        private void resizeNE_PointerPressed(object sender, PointerPressedEventArgs e)
        {
            if (WindowState == WindowState.Maximized)
                Close();
            else
                BeginResizeDrag(WindowEdge.NorthEast, e);
        }
        private void resizeNW_PointerPressed(object sender, PointerPressedEventArgs e) => BeginResizeDrag(WindowEdge.NorthWest, e);
    }
}