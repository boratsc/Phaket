using Avalonia.Controls;
using Phaket.ViewModels;

namespace Phaket.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    // PAK-147: the page follows the shared language service whenever it is shown. The shell builds a
    // new view for every navigation to Settings (ContentControl + DataTemplate), so subscribing here
    // is what makes a revisit rename the sentences the page kept; a page nobody shows is never
    // reachable from the singleton. The handler belongs to the page, which lives as long as the shell,
    // so the view does not detach it: the page is disposed with the window, not with the view.
    protected override void OnAttachedToVisualTree(Avalonia.VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is SettingsViewModel settings) settings.AttachLanguage();
    }

    // Release tags are fetched only when the version combo is opened, so the settings
    // page stays usable when GitHub is unreachable.
    private static void OnToolDropDownOpened(object? sender, EventArgs e)
    {
        if (((ComboBox)sender!).DataContext is ToolSettingsSection tool) tool.OnDropDownOpened();
    }
}