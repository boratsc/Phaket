using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Phaket.Views;

// Built once in App: the window only renders the shared view model.
public partial class OnboardingWindow : Window
{
    private ViewModels.OnboardingViewModel? viewModel;
    private bool cancelHandled;

    public OnboardingWindow()
    {
        InitializeComponent();
        Closed += OnClosed;
    }

    public OnboardingWindow(ViewModels.OnboardingViewModel viewModel) : this() => DataContext = viewModel;

    // The window follows whatever view model it is given: the parameterless constructor is
    // assigned after construction in tests and by the XAML host, and a reassigned DataContext
    // (the render test rebuilds the wizard) detaches the old instance before the window closes.
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (viewModel is { } previous) previous.VisibilityChanged -= OnVisibilityChanged;
        // The skip flag and the close follow the view model now in the window, not the one before.
        cancelHandled = false;
        viewModel = DataContext as ViewModels.OnboardingViewModel;
        if (viewModel is null) return;
        // PAK-149: an open wizard that ends (Finish/Skip) closes its own window; the close then
        // must not count as a second cancel, which would reset the marker just written.
        viewModel.VisibilityChanged += OnVisibilityChanged;
        if (!viewModel.IsFirstRun()) cancelHandled = true;
    }

    private void OnVisibilityChanged(object? sender, bool open)
    {
        if (open || cancelHandled) return;
        cancelHandled = true;
        Close();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (viewModel is { } current)
            current.VisibilityChanged -= OnVisibilityChanged;
        Cancel();
        viewModel = null;
    }

    // Both the window chrome and an explicit close action are a skip: the app must not ask
    // again on the next start. The flag makes a close following Cancel idempotent.
    private void Cancel()
    {
        if (cancelHandled) return;
        cancelHandled = true;
        (viewModel ?? DataContext as ViewModels.OnboardingViewModel)?.CancelCommand.Execute(null);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e)
    {
        Cancel();
        Close();
    }
}