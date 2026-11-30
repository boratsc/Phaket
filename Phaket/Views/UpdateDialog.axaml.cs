using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Phaket.Services;
using Phaket.ViewModels;

namespace Phaket.Views;

public partial class UpdateDialog : Window
{
    public UpdateDialog() => AvaloniaXamlLoader.Load(this);

    public UpdateDialog(SettingsViewModel settings) : this()
    {
        DataContext = settings;
        if (this.FindControl<TextBlock>("Versions") is { } versions)
            versions.Text = string.Format(System.Globalization.CultureInfo.CurrentCulture,
                LocalizationService.Instance["Update.Dialog.Versions"], settings.UpdateCurrentVersion, settings.UpdateNewVersion);
    }

    private void OnLater(object? sender, RoutedEventArgs e) => Close();
}
