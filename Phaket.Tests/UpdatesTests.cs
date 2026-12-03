using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Phaket.Core.Tests;
using Phaket.Services;
using Phaket.ViewModels;
using Velopack.Exceptions;
using Velopack;
using Avalonia.Media.Imaging;
using Avalonia.Styling;

namespace Phaket.Tests;

// PAK-121: in-app update integration. Everything here is offline — a fake IUpdateSource
// stands in for Velopack, so no feed is contacted and VelopackApp.Run() never executes.
public sealed class UpdatesTests
{
    private sealed class FakeSource : IUpdateSource
    {
        public bool IsInstalled { get; set; } = true;
        public string? CurrentVersion { get; set; } = "0.1.0";
        public string? Available { get; set; }

        // PAK-108: ile waży pakiet w manifeście; 0 = manifest nie podaje pola Size.
        public long PackageSize { get; set; }
        public Exception? CheckError { get; set; }
        public Exception? DownloadError { get; set; }
        public bool Applied { get; private set; }
        public string? AppliedVersion { get; private set; }

        public Task<string?> CheckAsync(CancellationToken cancellationToken) =>
            CheckError is { } error ? Task.FromException<string?>(error) : Task.FromResult(Available);

        public Task DownloadAsync(string version, Action<int> progress, CancellationToken cancellationToken)
        {
            if (DownloadError is { } error) return Task.FromException(error);
            progress(50);
            progress(100);
            return Task.CompletedTask;
        }

        public void ApplyAndRestart(string version)
        {
            Applied = true;
            AppliedVersion = version;
        }
    }

    private sealed class ProgressCollector : IProgress<int>
    {
        public List<int> Values { get; } = [];
        public void Report(int value) => Values.Add(value);
    }

    private static string TempRoot() =>
        Directory.CreateTempSubdirectory("phaket-updates-").FullName;

    [Fact]
    public void Velopack_channel_matches_the_server_contract()
    {
        // PAK-110: serwer zna tylko release i beta; "stable" → 400 INVALID_PARAMETER.
        Assert.Equal("release", UpdateService.ChannelName(UpdateChannel.Stable));
        Assert.Equal("beta", UpdateService.ChannelName(UpdateChannel.Beta));
        // Niski poziom: kanał wybiera adres manifestu, więc opcje Velopack go nie filtrują;
// explicit choice dopuszcza tylko świadomy downgrade (PAK-124).
        Assert.True(UpdateService.BuildOptions(UpdateChannel.Beta, explicitChannel: true, windows: true)
            .AllowVersionDowngrade);
        Assert.False(UpdateService.BuildOptions(UpdateChannel.Beta, explicitChannel: false, windows: true)
            .AllowVersionDowngrade);
    }

    [Fact]
    public void Server_feed_maps_the_PAK_110_contract_onto_Velopack_assets()
    {
        // Kształt odpowiedzi GET /api/releases (Phaket.Api/Releases.cs): File to nazwa pliku.
        const string json = """
            {"success":true,"channel":"release","os":"win","latestVersion":"0.2.0",
             "downloadBaseUrl":"https://phaket.app/releases/",
             "manifest":{"Releases":[{"Version":"0.2.0","File":"Phaket-0.2.0-full.nupkg","SHA256":"AA","Size":7}]},
             "releases":[{"Version":"0.2.0","File":"Phaket-0.2.0-full.nupkg","SHA256":"AA","Size":7},
                         {"Version":"0.2.0","File":"Phaket-Setup.exe","SHA256":"BB","Size":9},
                         {"Version":"0.2.0","File":"Phaket.AppImage","SHA256":"CC","Size":9}]}
            """;

        // Setup.exe i AppImage są dla stubu i pobrań ręcznych, nie są paczkami Velopacka.
        var asset = Assert.Single(ServerFeedSource.Parse(json).Assets);
        Assert.Equal(VelopackAssetType.Full, asset.Type);

        Assert.Equal("0.2.0", asset.Version.ToString());
        Assert.Equal("https://phaket.app/releases/Phaket-0.2.0-full.nupkg", asset.FileName);
        Assert.Equal("AA", asset.SHA256);
        Assert.Equal(7, asset.Size);
    }

    [Fact]
    public void Feed_url_asks_the_server_for_the_channel_and_os()
    {
        string? saved = Environment.GetEnvironmentVariable("PHAKET_UPDATE_FEED");
        try
        {
            Environment.SetEnvironmentVariable("PHAKET_UPDATE_FEED", null);
            // Kształt GET /api/releases?channel=<release|beta>&os=<win|linux> z PAK-110.
            Assert.Equal("https://phaket.app/api/releases?channel=release&os=win",
                UpdateService.FeedUrl(UpdateChannel.Stable, windows: true));
            Assert.Equal("https://phaket.app/api/releases?channel=beta&os=linux",
                UpdateService.FeedUrl(UpdateChannel.Beta, windows: false));

            // Nadpisanie testowe/deployowe wskazuje inny feed; serwer doczepia kanał tak samo.
            Environment.SetEnvironmentVariable("PHAKET_UPDATE_FEED", "https://feed.test/api/releases");
            Assert.Equal("https://feed.test/api/releases?channel=beta&os=win",
                UpdateService.FeedUrl(UpdateChannel.Beta, windows: true));
        }
        finally { Environment.SetEnvironmentVariable("PHAKET_UPDATE_FEED", saved); }
    }

    [Fact]
    public void Channel_preference_round_trips_and_preserves_other_settings()
    {
        string root = TempRoot();
        try
        {
            string path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, """{"language":"en"}""");
            var service = new UpdateService(path, _ => new FakeSource());

            Assert.Equal(UpdateChannel.Stable, service.Channel);
            Assert.True(service.SetChannel(UpdateChannel.Beta));

            Assert.Equal(UpdateChannel.Beta, UpdateService.LoadChannel(path));
            Assert.Contains("\"language\": \"en\"", File.ReadAllText(path));
            Assert.Contains("\"updateChannel\": \"beta\"", File.ReadAllText(path));
            Assert.Equal(UpdateChannel.Beta, new UpdateService(path, _ => new FakeSource()).Channel);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Dev_build_is_information_not_an_error()
    {
        string root = TempRoot();
        try
        {
            var service = new UpdateService(Path.Combine(root, "settings.json"),
                _ => new FakeSource { IsInstalled = false, CurrentVersion = "0.1.0" });

            UpdateCheckResult result = await service.CheckAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(UpdateOutcome.DevelopmentMode, result.Outcome);
            Assert.Equal(UpdateError.None, result.Error);
            Assert.Equal("Settings.Updates.DevMode", UpdateService.KeyFor(UpdateError.NotInstalled));
        }
        finally { Directory.Delete(root, true); }
    }

    // Velopack's constructors are internal; the guard must be exercised with a real instance.
    private static NotInstalledException NotInstalled() =>
        (NotInstalledException)Activator.CreateInstance(typeof(NotInstalledException), nonPublic: true)!;

    [Fact]
    public async Task NotInstalled_exception_during_check_maps_to_dev_mode()
    {
        string root = TempRoot();
        try
        {
            var service = new UpdateService(Path.Combine(root, "settings.json"),
                _ => new FakeSource { CheckError = NotInstalled() });

            UpdateCheckResult result = await service.CheckAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(UpdateOutcome.DevelopmentMode, result.Outcome);
            Assert.Equal(UpdateError.NotInstalled, result.Error);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Checksum_failure_maps_to_its_localized_key()
    {
        string root = TempRoot();
        try
        {
            var source = new FakeSource
            {
                Available = "0.2.0",
                DownloadError = new ChecksumFailedException("bad sha")
            };
            var service = new UpdateService(Path.Combine(root, "settings.json"), _ => source);
            await service.CheckAsync(cancellationToken: TestContext.Current.CancellationToken);

            UpdateDownloadResult result = await service.DownloadAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.False(result.Success);
            Assert.Equal(UpdateError.Checksum, result.Error);
            Assert.Equal("Settings.Updates.Error.Checksum", UpdateService.KeyFor(result.Error));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Network_failure_maps_to_the_network_key()
    {
        string root = TempRoot();
        try
        {
            var service = new UpdateService(Path.Combine(root, "settings.json"),
                _ => new FakeSource { CheckError = new HttpRequestException("offline") });

            UpdateCheckResult result = await service.CheckAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(UpdateOutcome.Error, result.Outcome);
            Assert.Equal("Settings.Updates.Error.Network", UpdateService.KeyFor(result.Error));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Check_download_and_apply_use_the_available_version()
    {
        string root = TempRoot();
        try
        {
            var source = new FakeSource { Available = "0.2.0" };
            var service = new UpdateService(Path.Combine(root, "settings.json"), _ => source);

            UpdateCheckResult check = await service.CheckAsync(cancellationToken: TestContext.Current.CancellationToken);
            var progress = new ProgressCollector();
            UpdateDownloadResult download = await service.DownloadAsync(progress, cancellationToken: TestContext.Current.CancellationToken);
            UpdateError apply = service.ApplyAndRestart();

            Assert.Equal(UpdateOutcome.Available, check.Outcome);
            Assert.Equal("0.2.0", check.Version);
            Assert.True(download.Success);
            Assert.Equal(new[] { 50, 100 }, progress.Values);
            Assert.Equal(UpdateError.None, apply);
            Assert.True(source.Applied);
            Assert.Equal("0.2.0", source.AppliedVersion);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task Switching_channel_rebuilds_the_source_with_the_new_explicit_channel()
    {
        string root = TempRoot();
        try
        {
            var requested = new List<UpdateChannel>();
            var service = new UpdateService(Path.Combine(root, "settings.json"), channel =>
            {
                requested.Add(channel);
                return new FakeSource { IsInstalled = false };
            });

            await service.CheckAsync(cancellationToken: TestContext.Current.CancellationToken);
            service.SetChannel(UpdateChannel.Beta);
            await service.CheckAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(new[] { UpdateChannel.Stable, UpdateChannel.Beta }, requested);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Default_channel_is_inherited_and_downgrade_needs_an_explicit_choice()
    {
        string root = TempRoot();
        try
        {
            string path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, """{"language":"en"}""");
            var service = new UpdateService(path, _ => new FakeSource());

            // PAK-124: no channel in settings means the installed package's channel wins. No
            // ExplicitChannel and no downgrade, so a beta build is never cut back to stable.
            Assert.False(service.ChannelExplicit);
            var inherited = UpdateService.BuildOptions(UpdateChannel.Stable, explicitChannel: false, windows: true);
            Assert.Null(inherited.ExplicitChannel);
            Assert.False(inherited.AllowVersionDowngrade);

            // A deliberate choice pins the channel; only then a downgrade is allowed.
            Assert.True(service.SetChannel(UpdateChannel.Beta));
            Assert.True(service.ChannelExplicit);
            // PAK-110: the server knows only release/beta, and Velopack's id is the OS itself
            // because the download URL comes ready-made from the manifest.
            var pinned = UpdateService.BuildOptions(UpdateChannel.Beta, explicitChannel: true, windows: false);
            Assert.True(pinned.AllowVersionDowngrade);
            Assert.Contains("\"updateChannel\": \"beta\"", File.ReadAllText(path));
            Assert.True(new UpdateService(path, _ => new FakeSource()).ChannelExplicit);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void A_beta_install_without_a_saved_choice_checks_the_beta_feed()
    {
        string root = TempRoot();
        try
        {
            string path = Path.Combine(root, "settings.json");
            Assert.Equal(UpdateChannel.Beta, new UpdateService(path, _ => new FakeSource(), () => "0.1.0-beta.2").Channel);
            Assert.Equal(UpdateChannel.Stable, new UpdateService(path, _ => new FakeSource(), () => "0.1.0").Channel);
            // A saved choice wins over the installed build.
            File.WriteAllText(path, """{"updateChannel":"release"}""");
            Assert.Equal(UpdateChannel.Stable, new UpdateService(path, _ => new FakeSource(), () => "0.1.0-beta.2").Channel);
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task Startup_check_reports_only_a_found_update_and_the_dialog_installs_on_demand()
    {
        string root = TempRoot();
        try
        {
            var none = new FakeSource();
            Assert.False(await CreateSettings(root, none).CheckAtStartupAsync());
            var offline = new FakeSource { CheckError = new HttpRequestException() };
            Assert.False(await CreateSettings(root, offline).CheckAtStartupAsync());

            var source = new FakeSource { Available = "0.2.0" };
            var vm = CreateSettings(root, source);
            Assert.True(await vm.CheckAtStartupAsync());
            Assert.Equal("0.2.0", vm.UpdateNewVersion);
            Assert.False(source.Applied); // the check never downloads

            var dialog = new Phaket.Views.UpdateDialog(vm);
            dialog.Show();
            Assert.Contains(dialog.GetVisualDescendants().OfType<Button>(), b => Equals(b.Command, vm.DownloadAndInstallUpdateCommand));
            await vm.DownloadAndInstallUpdateCommand.ExecuteAsync(null);
            Assert.True(source.Applied);
            dialog.Close();
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Choosing_the_already_active_channel_still_records_the_preference()
    {
        string root = TempRoot();
        try
        {
            string path = Path.Combine(root, "settings.json");
            var service = new UpdateService(path, _ => new FakeSource());
            Assert.False(service.ChannelExplicit);

            // Stable is the default but not yet a choice; picking it must persist, otherwise
            // the inherited channel would stay allowed to downgrade silently. On disk it is the
            // server's channel name (PAK-110: release), the enum stays Stable in code.
            Assert.True(service.SetChannel(UpdateChannel.Stable));
            Assert.True(service.ChannelExplicit);
            Assert.Contains("\"updateChannel\": \"release\"", File.ReadAllText(path));
            Assert.Equal(UpdateChannel.Stable, UpdateService.LoadChannel(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public async Task Settings_show_dev_mode_information_after_a_check()
    {
        string root = TempRoot();
        string language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            var vm = CreateSettings(root, new FakeSource { IsInstalled = false, CurrentVersion = "0.1.0" });

            vm.SelectSectionCommand.Execute("updates");
            await vm.CheckForAppUpdatesCommand.ExecuteAsync(null);

            Assert.True(vm.IsUpdatesSection);
            Assert.False(vm.UpdateAvailable);
            Assert.Equal(string.Format(LocalizationService.Instance["Settings.Updates.DevMode"], "0.1.0"),
                vm.UpdateStatusText);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public async Task Settings_offer_install_when_an_update_is_available()
    {
        string root = TempRoot();
        string language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            var source = new FakeSource { Available = "0.2.0" };
            var vm = CreateSettings(root, source);

            await vm.CheckForAppUpdatesCommand.ExecuteAsync(null);
            Assert.True(vm.UpdateAvailable);
            Assert.Contains("0.2.0", vm.UpdateStatusText);

            await vm.DownloadAndInstallUpdateCommand.ExecuteAsync(null);
            Assert.True(source.Applied);
            Assert.False(vm.UpdateAvailable);
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            Directory.Delete(root, true);
        }
    }

    [AvaloniaFact]
    public void Channel_choice_is_persisted_in_settings_json()
    {
        string root = TempRoot();
        try
        {
            var vm = CreateSettings(root, new FakeSource());
            Assert.True(vm.IsStableChannel);

            vm.IsBetaChannel = true;

            Assert.True(vm.IsBetaChannel);
            Assert.False(vm.IsStableChannel);
            Assert.Equal(UpdateChannel.Beta, UpdateService.LoadChannel(Path.Combine(root, "settings.json")));
        }
        finally { Directory.Delete(root, true); }
    }

    [AvaloniaFact]
    public void Re_selecting_the_active_channel_still_persists_the_preference()
    {
        string root = TempRoot();
        try
        {
            var vm = CreateSettings(root, new FakeSource());
            Assert.True(vm.IsStableChannel);
            Assert.False(vm.Updates.ChannelExplicit);

            // Same channel as the inherited default: the old IsChecked path wrote nothing.
            vm.SelectChannelCommand.Execute("stable");

            Assert.True(vm.Updates.ChannelExplicit);
            Assert.Equal(UpdateChannel.Stable, UpdateService.LoadChannel(Path.Combine(root, "settings.json")));

            // The other channel waits for a confirmation (full download warning), nothing is saved yet.
            vm.SelectChannelCommand.Execute("beta");
            Assert.True(vm.ChannelSwitchPending);
            Assert.True(vm.IsStableChannel);
            Assert.Equal(UpdateChannel.Stable, UpdateService.LoadChannel(Path.Combine(root, "settings.json")));
            vm.CancelChannelSwitchCommand.Execute(null);
            Assert.False(vm.ChannelSwitchPending);
            vm.SelectChannelCommand.Execute("beta");
            vm.ConfirmChannelSwitchCommand.Execute(null);
            vm.SelectChannelCommand.Execute("beta");

            Assert.True(vm.IsBetaChannel);
            Assert.Equal(UpdateChannel.Beta, UpdateService.LoadChannel(Path.Combine(root, "settings.json")));
            var fresh = new UpdateService(Path.Combine(root, "settings.json"), _ => new FakeSource());
            Assert.True(fresh.ChannelExplicit);
            Assert.Equal(UpdateChannel.Beta, fresh.Channel);
        }
        finally { Directory.Delete(root, true); }
    }

    // AvaloniaFact: the language switch notifies live bindings, which must happen on the UI thread.
    [AvaloniaFact]
    public void Update_strings_exist_in_both_languages()
    {
        string[] keys =
        [
            "Settings.Updates.Tab", "Settings.Updates.Title", "Settings.Updates.Hint",
            "Settings.Updates.CurrentVersion", "Settings.Updates.Channel", "Settings.Updates.Size",
            "Settings.Updates.Channel.Stable", "Settings.Updates.Channel.Beta",
            "Settings.Updates.ChannelHint", "Settings.Updates.Check", "Settings.Updates.Install",
            "Settings.Updates.Checking", "Settings.Updates.UpToDate", "Settings.Updates.Available",
            "Settings.Updates.Downloading", "Settings.Updates.DownloadingProgress",
            "Settings.Updates.Installing", "Settings.Updates.DevMode",
            "Settings.Updates.Error.Checksum", "Settings.Updates.Error.Network",
            "Settings.Updates.Error.Download", "Settings.Updates.Error.ChannelSave",
            "Update.Dialog.Title", "Update.Dialog.Versions", "Update.Dialog.Install", "Update.Dialog.Later"
        ];
        string language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            foreach (string locale in new[] { "pl-PL", "en" })
            {
                LocalizationService.Instance.CurrentLanguage = locale;
                foreach (string key in keys)
                    Assert.NotEqual(key, LocalizationService.Instance[key]);
            }
            Assert.NotEqual(LocalizationService.Instance["Settings.Updates.Title"],
                LocalizationService.Instance["Settings.Updates.Tab"]);
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }

    [AvaloniaFact]
    public async Task Settings_updates_section_renders_in_both_languages()
    {
        string language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            foreach (string locale in new[] { "pl-PL", "en" })
            {
                LocalizationService.Instance.CurrentLanguage = locale;
                string root = TempRoot();
                try
                {
                    var vm = CreateSettings(root, new FakeSource { Available = "0.2.0" });
                    var window = new MainWindow(new MainWindowViewModel(TestAccounts.Create(), vm))
                    {
                        Width = 1280,
                        Height = 800
                    };
                    window.Show();
                    try
                    {
                        ((MainWindowViewModel)window.DataContext!).NavigateCommand.Execute("settings");
                        vm.SelectSectionCommand.Execute("updates");
                        Dispatcher.UIThread.RunJobs();
                        await vm.CheckForAppUpdatesCommand.ExecuteAsync(null);
                        Dispatcher.UIThread.RunJobs();

                        var buttons = window.GetVisualDescendants().OfType<Button>()
                            .Select(button => button.Content as string)
                            .Where(text => !string.IsNullOrWhiteSpace(text)).ToHashSet(StringComparer.Ordinal);
                        Assert.Contains(LocalizationService.Instance["Settings.Updates.Check"], buttons);
                        Assert.Contains(LocalizationService.Instance["Settings.Updates.Install"], buttons);
                        Assert.True(vm.UpdateAvailable);
                        // PAK-129: the channel radios must run the command, not only bind IsChecked.
                        var channelRadios = window.GetVisualDescendants().OfType<RadioButton>()
                            .Where(radio => radio.GroupName == "UpdateChannel").ToArray();
                        Assert.Equal(2, channelRadios.Length);
                        Assert.All(channelRadios, radio => Assert.NotNull(radio.Command));
                        // A click on the already active radio still records the explicit choice.
                        var stableRadio = channelRadios.Single(radio =>
                            AutomationProperties.GetAutomationId(radio) == "settings.updates.stable");
                        var center = stableRadio.TranslatePoint(
                            new Point(stableRadio.Bounds.Width / 2, stableRadio.Bounds.Height / 2), window);
                        Assert.NotNull(center);
                        window.MouseDown(center.Value, MouseButton.Left);
                        window.MouseUp(center.Value, MouseButton.Left);
                        Dispatcher.UIThread.RunJobs();
                        Assert.True(vm.Updates.ChannelExplicit);
                        Assert.Equal(UpdateChannel.Stable, UpdateService.LoadChannel(Path.Combine(root, "settings.json")));

                        Directory.CreateDirectory(RenderArtifacts.Directory);
                        using var frame = window.CaptureRenderedFrame();
                        frame!.Save(RenderArtifacts.Path($"55-settings-updates-{locale}.png"), PngBitmapEncoderOptions.Default);
                    }
                    finally { window.Close(); }
                }
                finally { Directory.Delete(root, true); }
            }
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }

    // PAK-108: the manifest's Size reaches the result and the page; no field means no size line.
    [Fact]
    public async Task The_check_result_carries_the_package_size()
    {
        string root = TempRoot();
        try
        {
            long megabytes = 38L * 1024 * 1024;
            var service = new UpdateService(Path.Combine(root, "settings.json"),
                _ => new FakeSource { Available = "0.2.0", PackageSize = megabytes });

            UpdateCheckResult result = await service.CheckAsync(cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(UpdateOutcome.Available, result.Outcome);
            Assert.Equal(megabytes, result.Size);
            Assert.Equal("38 MB", UpdateService.FormatSize(result.Size));
            Assert.Equal("1 GB", UpdateService.FormatSize(1024L * 1024 * 1024));
            Assert.Equal("1 KB", UpdateService.FormatSize(600));
            // Manifest bez pola Size (ServerFeedSource.Parse daje 0) i bledna wartosc: brak tekstu.
            Assert.Equal("", UpdateService.FormatSize(0));
            Assert.Equal("", UpdateService.FormatSize(-5));

            var unknown = new UpdateService(Path.Combine(root, "settings.json"), _ => new FakeSource { Available = "0.2.0" });
            Assert.Equal(0, (await unknown.CheckAsync(cancellationToken: TestContext.Current.CancellationToken)).Size);
        }
        finally { Directory.Delete(root, true); }
    }

    // PAK-107: a settings.json that will not take the write must not change the running service:
    // the page and the next start have to agree on one channel.
    [Fact]
    public void A_failed_channel_write_leaves_memory_and_disk_agreed()
    {
        string root = TempRoot();
        try
        {
            string path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, "not-json");
            var service = new UpdateService(path, _ => new FakeSource());

            Assert.False(service.SetChannel(UpdateChannel.Beta));

            Assert.Equal("not-json", File.ReadAllText(path));
            Assert.Equal(UpdateChannel.Stable, service.Channel);
            Assert.False(service.ChannelExplicit);
            Assert.Equal(UpdateChannel.Stable, new UpdateService(path, _ => new FakeSource()).Channel);

            // The same service recovers once the file is writable again.
            File.WriteAllText(path, """{"language":"en"}""");
            Assert.True(service.SetChannel(UpdateChannel.Beta));
            Assert.Equal(UpdateChannel.Beta, service.Channel);
            Assert.Equal(UpdateChannel.Beta, UpdateService.LoadChannel(path));
        }
        finally { Directory.Delete(root, true); }
    }

    // PAK-107: the page reports a channel it could not save instead of showing one the file denies.
    [AvaloniaFact]
    public void The_settings_page_reports_a_channel_that_was_not_saved()
    {
        string root = TempRoot();
        string language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            string path = Path.Combine(root, "settings.json");
            File.WriteAllText(path, "not-json");
            var vm = CreateSettings(root, new FakeSource());

            // The way the radios reach the service: a click, then the full-download confirmation.
            vm.SelectChannelCommand.Execute("beta");
            Assert.True(vm.ChannelSwitchPending);
            vm.ConfirmChannelSwitchCommand.Execute(null);

            Assert.Equal("not-json", File.ReadAllText(path));
            Assert.False(vm.IsBetaChannel);
            Assert.True(vm.IsStableChannel);
            Assert.Equal(LocalizationService.Instance["Settings.Updates.Error.ChannelSave"], vm.UpdateStatusText);
            Assert.Equal(UpdateChannel.Stable, vm.Updates.Channel);

            // Choosing the channel that really is saved goes the same way: nothing is pretended.
            vm.SelectChannelCommand.Execute("stable");
            Assert.Equal(LocalizationService.Instance["Settings.Updates.Error.ChannelSave"], vm.UpdateStatusText);
            Assert.Equal("not-json", File.ReadAllText(path));
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            Directory.Delete(root, true);
        }
    }

    // PAK-108: a manual check shows the size and asks the shell for the dialog; the dialog itself
    // carries the same line in both languages.
    [AvaloniaFact]
    public async Task A_manual_check_shows_the_size_and_asks_for_the_dialog()
    {
        string root = TempRoot();
        string language = LocalizationService.Instance.CurrentLanguage;
        try
        {
            LocalizationService.Instance.CurrentLanguage = "pl-PL";
            var source = new FakeSource { Available = "0.2.0", PackageSize = 64L * 1024 * 1024 };
            var vm = CreateSettings(root, source);
            int asked = 0;
            vm.UpdateDialogRequested += () => asked++;

            await vm.CheckForAppUpdatesCommand.ExecuteAsync(null);

            Assert.Equal(1, asked);
            Assert.True(vm.UpdateAvailable);
            Assert.Equal("64 MB", vm.UpdateSizeText);
            Assert.True(vm.HasUpdateSize);

            // The dialog repeats it next to the versions.
            var dialog = new Phaket.Views.UpdateDialog(vm);
            dialog.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "64 MB");
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(),
                text => text.Text == LocalizationService.Instance["Settings.Updates.Size"]);
            dialog.Close();
        }
        finally
        {
            LocalizationService.Instance.CurrentLanguage = language;
            Directory.Delete(root, true);
        }
    }

    // PAK-108: a manifest without a Size leaves the line out instead of claiming "0 MB".
    [AvaloniaFact]
    public async Task A_check_without_a_size_shows_no_size()
    {
        string root = TempRoot();
        try
        {
            var vm = CreateSettings(root, new FakeSource { Available = "0.2.0" });
            await vm.CheckForAppUpdatesCommand.ExecuteAsync(null);

            Assert.True(vm.UpdateAvailable);
            Assert.Equal("", vm.UpdateSizeText);
            Assert.False(vm.HasUpdateSize);
        }
        finally { Directory.Delete(root, true); }
    }

    // PAK-108: the shell owns the window, so the request lands as a modal dialog over it.
    [AvaloniaFact]
    public async Task The_shell_shows_the_update_dialog_for_the_settings_page()
    {
        string root = TempRoot();
        try
        {
            var vm = CreateSettings(root, new FakeSource { Available = "0.2.0", PackageSize = 12L * 1024 * 1024 });
            var shell = new MainWindow(new MainWindowViewModel(TestAccounts.Create(), vm)) { Width = 1280, Height = 800 };
            shell.Show();
            Dispatcher.UIThread.RunJobs();
            // The startup check still opens its own dialog (PAK-107); it is not what this test is about.
            foreach (var open in shell.OwnedWindows.ToArray()) open.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Empty(shell.OwnedWindows);

            await vm.CheckForAppUpdatesCommand.ExecuteAsync(null);
            Dispatcher.UIThread.RunJobs();

            var dialog = Assert.Single(shell.OwnedWindows, window => window is Phaket.Views.UpdateDialog);
            Assert.Same(shell, dialog.Owner);
            Assert.True(dialog.IsVisible);
            dialog.Close();
            shell.Close();
        }
        finally { Directory.Delete(root, true); }
    }

    // Render: the updates section itself with the size line, in both languages (PAK-108).
    [AvaloniaFact]
    public async Task Render_updates_section_with_a_size_in_both_languages()
    {
        string language = LocalizationService.Instance.CurrentLanguage;
        Directory.CreateDirectory(RenderArtifacts.Directory);
        try
        {
            foreach (string locale in new[] { "pl-PL", "en" })
            {
                LocalizationService.Instance.CurrentLanguage = locale;
                string root = TempRoot();
                try
                {
                    var vm = CreateSettings(root, new FakeSource { Available = "0.2.0", PackageSize = 96L * 1024 * 1024 });
                    var shell = new MainWindow(new MainWindowViewModel(TestAccounts.Create(), vm))
                    {
                        Width = 1280,
                        Height = 800
                    };
                    shell.Show();
                    Dispatcher.UIThread.RunJobs();
                    ((MainWindowViewModel)shell.DataContext!).NavigateCommand.Execute("settings");
                    vm.SelectSectionCommand.Execute("updates");
                    await vm.CheckForAppUpdatesCommand.ExecuteAsync(null);
                    // The check opens the dialog modally (PAK-108); the page underneath is what renders here.
                    foreach (var open in shell.OwnedWindows.ToArray()) open.Close();
                    Dispatcher.UIThread.RunJobs();

                    Assert.Contains("96 MB", shell.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
                    using var frame = shell.CaptureRenderedFrame();
                    frame!.Save(RenderArtifacts.Path($"57-settings-updates-size-{locale}.png"), PngBitmapEncoderOptions.Default);
                    shell.Close();
                }
                finally { Directory.Delete(root, true); }
            }
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }

    // Render: the dialog with a size, in both languages (PAK-108).
    [AvaloniaFact]
    public async Task Render_update_dialog_with_a_size_in_both_languages()
    {
        string language = LocalizationService.Instance.CurrentLanguage;
        Directory.CreateDirectory(RenderArtifacts.Directory);
        try
        {
            foreach (string locale in new[] { "pl-PL", "en" })
            {
                LocalizationService.Instance.CurrentLanguage = locale;
                string root = TempRoot();
                try
                {
                    var vm = CreateSettings(root, new FakeSource { Available = "0.2.0", PackageSize = 96L * 1024 * 1024 });
                    Assert.True(await vm.CheckAtStartupAsync());
                    var dialog = new Phaket.Views.UpdateDialog(vm);
                    dialog.Show();
                    Dispatcher.UIThread.RunJobs();
                    using var frame = dialog.CaptureRenderedFrame();
                    frame!.Save(RenderArtifacts.Path($"56-update-dialog-{locale}.png"), PngBitmapEncoderOptions.Default);
                    dialog.Close();
                }
                finally { Directory.Delete(root, true); }
            }
        }
        finally { LocalizationService.Instance.CurrentLanguage = language; }
    }

    // PAK-108 acceptance asks for the dialog and the settings section in BOTH themes; the two
    // tests above cover both languages in the current theme only. The theme is orthogonal to the
    // locale, so one locale is enough here.
    [AvaloniaFact]
    public async Task Render_update_dialog_and_updates_section_in_both_themes()
    {
        var variant = Application.Current!.RequestedThemeVariant;
        Directory.CreateDirectory(RenderArtifacts.Directory);
        try
        {
            foreach (string theme in new[] { "dark", "light" })
            {
                Application.Current.RequestedThemeVariant = theme == "dark" ? ThemeVariant.Dark : ThemeVariant.Light;
                string root = TempRoot();
                try
                {
                    var vm = CreateSettings(root, new FakeSource { Available = "0.2.0", PackageSize = 96L * 1024 * 1024 });
                    Assert.True(await vm.CheckAtStartupAsync());

                    var dialog = new Phaket.Views.UpdateDialog(vm);
                    dialog.Show();
                    Dispatcher.UIThread.RunJobs();
                    Assert.Contains("96 MB", dialog.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
                    RenderArtifacts.Save(dialog, $"58-update-dialog-{theme}.png");
                    dialog.Close();

                    var shell = new MainWindow(new MainWindowViewModel(TestAccounts.Create(), vm)) { Width = 1280, Height = 800 };
                    shell.Show();
                    Dispatcher.UIThread.RunJobs();
                    ((MainWindowViewModel)shell.DataContext!).NavigateCommand.Execute("settings");
                    vm.SelectSectionCommand.Execute("updates");
                    // The shell's own startup check may open a dialog; the page underneath is what renders.
                    foreach (var open in shell.OwnedWindows.ToArray()) open.Close();
                    Dispatcher.UIThread.RunJobs();
                    Assert.Contains("96 MB", shell.GetVisualDescendants().OfType<TextBlock>().Select(text => text.Text));
                    RenderArtifacts.Save(shell, $"59-settings-updates-{theme}.png");
                    shell.Close();
                }
                finally { Directory.Delete(root, true); }
            }
        }
        finally { Application.Current!.RequestedThemeVariant = variant; }
    }

    // PAK-108 (review): the startup check and the Settings button must not stack two modal dialogs,
    // and the check itself holds UpdateBusy so the Settings button cannot start a second one.
    [AvaloniaFact]
    public async Task A_check_in_flight_blocks_the_manual_check()
    {
        string root = TempRoot();
        try
        {
            // No shell here on purpose: the gate releases on the thread pool, and the shell's
            // Opened handler would carry that continuation into UI-bound property writes.
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var vm = CreateSettings(root, new SlowSource(gate.Task) { Available = "0.2.0" });

            var startup = vm.CheckAtStartupAsync();
            Assert.False(vm.CheckForAppUpdatesCommand.CanExecute(null));
            gate.SetResult();
            Assert.True(await startup);
            Assert.True(vm.CheckForAppUpdatesCommand.CanExecute(null));
        }
        finally { Directory.Delete(root, true); }
    }

    // The startup path and the Settings button can both ask for the dialog; a second modal over the
    // first would trap the user behind a window nothing can close.
    [AvaloniaFact]
    public async Task The_shell_does_not_stack_a_second_update_dialog()
    {
        string root = TempRoot();
        try
        {
            var vm = CreateSettings(root, new FakeSource { Available = "0.2.0" });
            var shell = new MainWindow(new MainWindowViewModel(TestAccounts.Create(), vm)) { Width = 1280, Height = 800 };
            shell.Show();
            PumpUntil(() => shell.OwnedWindows.Any(window => window is Phaket.Views.UpdateDialog));
            var first = Assert.Single(shell.OwnedWindows, window => window is Phaket.Views.UpdateDialog);

            await vm.CheckForAppUpdatesCommand.ExecuteAsync(null);
            // Give a second dialog every chance to appear, then insist there is still only one.
            for (int i = 0; i < 20; i++) Dispatcher.UIThread.RunJobs();
            Assert.Same(first, Assert.Single(shell.OwnedWindows, window => window is Phaket.Views.UpdateDialog));

            first.Close();
            shell.Close();
        }
        finally { Directory.Delete(root, true); }
    }

    // The shell opens the dialog from an async void Opened handler, so the window shows up one or
    // more dispatcher turns later; a single RunJobs is a race on a loaded machine.
    private static void PumpUntil(Func<bool> condition)
    {
        for (int i = 0; i < 50 && !condition(); i++) Dispatcher.UIThread.RunJobs();
        Dispatcher.UIThread.RunJobs();
    }

    // Answers CheckAsync only when the test releases it, so the busy state can be observed.
    private sealed class SlowSource(Task answer) : IUpdateSource
    {
        public bool IsInstalled => true;
        public string? CurrentVersion => "0.1.0";
        public string? Available { get; set; }
        public long PackageSize => 0;
        public async Task<string?> CheckAsync(CancellationToken cancellationToken)
        {
            await answer.WaitAsync(cancellationToken);
            return Available;
        }
        public Task DownloadAsync(string version, Action<int> progress, CancellationToken cancellationToken) => Task.CompletedTask;
        public void ApplyAndRestart(string version) { }
    }

    private static SettingsViewModel CreateSettings(string root, IUpdateSource source) =>
        new(Path.Combine(root, "settings.json"),
            new SettingsViewModel.SecretStoreSeam(new InMemorySecretStore(), root),
            updateSource: _ => source);
}