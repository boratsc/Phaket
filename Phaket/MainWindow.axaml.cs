using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Controls.Platform;

namespace Phaket;

public partial class MainWindow : Window
{
    private readonly Views.OnboardingWindowManager onboardingWindow;

    public MainWindow() : this(new ViewModels.MainWindowViewModel()) { }

    internal MainWindow(ViewModels.MainWindowViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        onboardingWindow = new Views.OnboardingWindowManager(() => viewModel.Onboarding);
        viewModel.Onboarding.VisibilityChanged += OnOnboardingVisibilityChanged;
        // PAK-108: the updates section asks the shell to show the same dialog the startup check does.
        viewModel.Settings.UpdateDialogRequested += OnUpdateDialogRequested;
        Closed += (_, _) =>
        {
            viewModel.Onboarding.VisibilityChanged -= OnOnboardingVisibilityChanged;
            viewModel.Settings.UpdateDialogRequested -= OnUpdateDialogRequested;
            onboardingWindow.Close();
            (DataContext as IDisposable)?.Dispose();
        };
        // PAK-107/108: one quiet check once the shell is up; only a found update opens the dialog.
        Opened += async (_, _) =>
        {
            try
            {
                if (await viewModel.Settings.CheckAtStartupAsync()) ShowUpdateDialog();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException) { System.Diagnostics.Trace.TraceWarning("Startup update check failed: {0}", ex.Message); }
        };
        SizeChanged += (_, args) => ApplyWidth(viewModel, args.NewSize.Width);
        if (OperatingSystem.IsWindows())
        {
            WindowDecorations = WindowDecorations.None;
            if (this.FindControl<Control>("WindowControls") is { } controls) controls.IsVisible = true;
        }
        ApplyWidth(viewModel, Width);
    }

    // PAK-150: the sidebar is 240 wide, narrower below 980 and icons only below 740.
    private void ApplyWidth(ViewModels.MainWindowViewModel viewModel, double width)
    {
        viewModel.IsNarrowSidebar = width < 980;
        viewModel.IsIconSidebar = width < 740;
        if (this.FindControl<Grid>("ShellRoot") is not { } shell || shell.ColumnDefinitions.Count == 0) return;
        shell.Classes.Set("sidebarNarrow", width < 980);
        shell.Classes.Set("sidebarIcon", width < 740);
        shell.ColumnDefinitions[0].Width = new GridLength(width < 740 ? 72 : width < 980 ? 208 : 240);
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    // Settings asks for the wizard again (PAK-133); the shell stays behind it.
    private void OnOnboardingVisibilityChanged(object? sender, bool open)
    {
        if (open) onboardingWindow.Show();
    }

    // PAK-108: the updates section has no window of its own, so the shell opens the dialog modally.
    private void OnUpdateDialogRequested() => ShowUpdateDialog();

    // Modal to the shell, the same dialog the startup check shows. Fire and forget: the update
    // downloads inside it, and a failure is logged, never thrown at a UI event.
    private async void ShowUpdateDialog()
    {
        if (DataContext is not ViewModels.MainWindowViewModel shell) return;
        // One dialog at a time: the startup check and the Settings button can both ask, and a
        // second modal over the first would trap the user behind a window nothing can close.
        foreach (var window in OwnedWindows)
            if (window is Views.UpdateDialog) return;
        try
        {
            await new Views.UpdateDialog(shell.Settings).ShowDialog(this);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("Update dialog failed: {0}", ex.Message);
        }
    }

    private void OnDragRegionPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (OperatingSystem.IsWindows() && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
            e.Handled = true;
        }
    }

    private void OnMinimizeClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void OnToggleMaximizeClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnCloseClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();
}
