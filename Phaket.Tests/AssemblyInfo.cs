using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Xunit;

// Headless UI tests share global state (LocalizationService singleton, dispatcher);
// running classes in parallel made language assertions race.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

// PAK-147: the default PerTest isolation - one Application and dispatcher per test, every test
// body run on it. A plain [Fact] that touches the shared language service needs that thread as
// much as an [AvaloniaFact] does; a test that needs the UI thread says so with its attribute
// instead of the assembly assuming it for all of them.
[assembly: AvaloniaTestApplication(typeof(Phaket.Tests.TestAppBuilder))]