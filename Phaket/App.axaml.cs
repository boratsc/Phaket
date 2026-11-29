using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Phaket.Core.Accounts;
using Phaket.Services;

namespace Phaket;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            SteamShortcutCleanup.RemoveLegacyAppIds(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "phaket"));
            var keyStore = new DeviceKeyStore(SecretStoreFactory.Create(), CatalogSettings.DefaultSettingsPath);
            var identity = new DeviceIdentityServices(keyStore, new DeviceKeySigner(keyStore));
            DeviceIdentityServices.SetCurrent(identity);
            var accounts = new AccountServices();
            var settings = new ViewModels.SettingsViewModel();
            // The only place wizard steps are registered; the shell receives this shared view model.
            var languageStep = new ViewModels.LanguageStepViewModel(ViewModels.SettingsViewModel.DefaultSettingsPath);
            // PAK-135: the platforms step reuses the accounts' own services (Steam/Epic sign-in,
            // Nexus key store in the same app data directory), so the wizard and Settings always
            // see and write the same secrets.
            var platformsStep = new ViewModels.PlatformsStepViewModel(SecretStoreFactory.Create(), accounts.Steam, accounts.Epic);
            // PAK-136: the basics step reuses UpdateService (the very settings.json key Settings
            // writes) and the read-only library detection already used by the shell.
            var basicsStep = new ViewModels.BasicsStepViewModel(ViewModels.SettingsViewModel.DefaultSettingsPath);
            var onboardingFlow = new ViewModels.OnboardingFlow(languageStep, platformsStep, basicsStep);
            var onboarding = new ViewModels.OnboardingViewModel(
                ViewModels.OnboardingViewModel.CreateService(OnboardingService.DefaultSettingsPath),
                onboardingFlow);
            var onboardingWindow = new Views.OnboardingWindowManager(() => onboarding);
            settings.Onboarding = onboarding;
            // The only listener until the shell is shown; the shell then takes the window over.
            EventHandler<bool> firstRunWindow = (_, open) =>
            {
                if (open) onboardingWindow.Show();
            };
            onboarding.VisibilityChanged += firstRunWindow;
            // The shell owns the one and only profile publisher (Accounts.ProfilePublisher);
            // building another one here would leak a second HttpClient for the same identity.
            var shell = new MainWindow(new ViewModels.MainWindowViewModel(accounts, settings, signer: identity.CommunitySigner, onboarding: onboarding));
            // Exit never runs for a shutdown that was cancelled, and a cancelled shutdown can happen
            // while the first-run wizard is open; the shell's view model is disposed by its own Closed.
            desktop.Exit += (_, _) => onboarding.Dispose();
            // First start: the wizard comes first; any exit out of it (finish, skip, close)
            // writes onboardingCompleted and then opens the shell.
            if (onboarding.IsFirstRun()) onboardingWindow.Show(() => LaunchShell(shell, onboarding, firstRunWindow));
            else LaunchShell(shell, onboarding, firstRunWindow);
        }

        base.OnFrameworkInitializationCompleted();
    }

    // Show the already-built shell, then leave only its wizard manager listening. Internal so the
    // shell takeover is tested against this very method, not a copy of it.
    internal void LaunchShell(MainWindow shell, ViewModels.OnboardingViewModel onboarding, EventHandler<bool> firstRunWindow)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime) lifetime.MainWindow = shell;
        shell.Show();
        // MainWindow subscribed its own handler when it was built; App's first-run manager must
        // stop listening now, or a restart from settings would open a second wizard.
        onboarding.VisibilityChanged -= firstRunWindow;
    }
}
