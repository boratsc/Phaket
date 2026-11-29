using System.ComponentModel;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Avalonia.Threading;

namespace Phaket.Services;

// UI localization (PAK-16): pl-PL default, en full parity. All user-visible
// strings come from resources; switching language raises indexer change
// notifications so every binding updates without rebuild or data loss.
//
// Thread contract (PAK-147): the caller applies the switch. A setter off the UI thread is refused
// with InvalidOperationException before anything changes; it is never queued, so no switch arrives
// later behind the caller's back - use SwitchAsync there, which awaits its own switch.
//
// A switch nested inside a handler of the same switch is refused the same way, before the language
// changes: one switch and one pair of notifications per call, never two interleaved. Setting the
// language a switch is already on is a no-op at any depth.
//
// One failing handler does not hide the others: both notifications reach all handlers, in
// subscription order, then the first failure of that switch is rethrown out of the setter (the
// caller's own exception, not a wrapper), after the language has moved.
public sealed class LocalizationService : INotifyPropertyChanged
{
    public static LocalizationService Instance { get; } = new();

    // Polish is the product's first language: the fallback when the OS locale is not shipped.
    public const string DefaultLanguage = "pl-PL";

    private readonly Dictionary<string, Dictionary<string, string>> locales = new(StringComparer.Ordinal);
    private string currentLanguage = DefaultLanguage;
    // Read and written on the UI thread inside Switch only: no other thread ever enters a switch.
    private bool switching;

    // Notifications use the plain event: Avalonia's own binding subscribers are not thread-safe,
    // so a handler that another thread adds or removes while the switch runs is not supported.
    public event PropertyChangedEventHandler? PropertyChanged;

    public LocalizationService()
    {
        var assembly = Assembly.GetExecutingAssembly();
        const string prefix = "Phaket.Assets.i18n.";
        foreach (var name in assembly.GetManifestResourceNames()
                     .Where(name => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal))
                     .OrderBy(name => name.Contains(".d.", StringComparison.Ordinal) ? 1 : 0)
                     .ThenBy(name => name, StringComparer.Ordinal))
        {
            var resourcePath = name[prefix.Length..^".json".Length];
            var satelliteIndex = resourcePath.IndexOf(".d.", StringComparison.Ordinal);
            var locale = satelliteIndex < 0 ? resourcePath : resourcePath[..satelliteIndex];
            if (!locales.TryGetValue(locale, out var map))
                locales[locale] = map = new Dictionary<string, string>(StringComparer.Ordinal);

            using var stream = assembly.GetManifestResourceStream(name)!;
            var resource = JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
            foreach (var (key, value) in resource)
            {
                if (map.ContainsKey(key))
                    System.Diagnostics.Trace.TraceWarning("Duplicate localization key '{0}' in {1}; later resource wins.", key, name);
                map[key] = value;
            }
        }
    }

    public IReadOnlyList<string> AvailableLanguages => locales.Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();

    // The language is read from any thread (a worker formats a saved sentence), so only the setter
    // requires the UI thread.
    public string CurrentLanguage
    {
        get => currentLanguage;
        set
        {
            Dispatcher.UIThread.VerifyAccess();
            if (!locales.ContainsKey(value)) return;
            Switch(value);
        }
    }

    // The same switch for code that is not on the UI thread: awaited, so its caller sees the
    // handler's failure, and its own switch is never applied behind the caller's back.
    public async Task SwitchAsync(string language)
    {
        if (!locales.ContainsKey(language)) return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            Switch(language);
            return;
        }
        await Dispatcher.UIThread.InvokeAsync(() => Switch(language));
    }

    // Indexer for XAML: {Binding [Key], Source={x:Static services:LocalizationService.Instance}}
    public string this[string key]
    {
        get
        {
            // Read-only and unordered: a worker formats a stored sentence off the UI thread (device
            // nick, install facts), so only the switch, never a read, requires the UI thread.
            if (locales.TryGetValue(currentLanguage, out var map) && map.TryGetValue(key, out var value))
                return value;
            if (locales.TryGetValue("en", out var en) && en.TryGetValue(key, out var enValue))
                return enValue;
            if (locales.TryGetValue("pl-PL", out var pl) && pl.TryGetValue(key, out var plValue))
                return plValue;
            return key;
        }
    }

    public IReadOnlySet<string> Keys(string locale) =>
        locales.TryGetValue(locale, out var map) ? map.Keys.ToHashSet(StringComparer.Ordinal) : new HashSet<string>();

    // Runs on the UI thread. Both notifications carry the old and the new language, as WinForms'
    // LanguageChanged did: unchanged here, a XAML page fits the string to the language again.
    private void Switch(string language)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (currentLanguage == language) return;
        // PAK-147: a handler of this very switch asking for another one is refused before the
        // language changes; the outer switch keeps its own language and its own pair of events.
        if (switching) throw new InvalidOperationException("The language is already being switched; a handler may not switch it again.");
        switching = true;
        try
        {
            string previous = currentLanguage;
            currentLanguage = language;
            // The list is taken once, from the plain event: a page that subscribes and unsubscribes
            // observes exactly this switch, nothing more.
            var run = PropertyChanged?.GetInvocationList().Cast<PropertyChangedEventHandler>().ToArray();
            if (run is null) return;
            Exception? failure = null;
            // The second run is never skipped because the first failed: every handler hears both
            // notifications. The first failure is the one rethrown, the second never replaces it.
            foreach (var property in new[] { nameof(CurrentLanguage), "Item[]" })
            {
                var args = new LanguageChangedEventArgs(property, previous, language);
                foreach (var handler in run)
                {
                    // One failing handler does not hide the others: the failure is collected, not
                    // thrown out of the loop.
                    try { handler(this, args); }
                    catch (Exception ex) { failure ??= ex; }
                }
            }
            // Every handler ran; the handler's own exception reaches the caller unchanged. Thrown
            // here, inside the flag: with it cleared in the finally first, the nested request of a
            // handler that ran before the failing one would have been applied behind its caller.
            if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        }
        finally { switching = false; }
    }
}

// PAK-147: the switch that produced this event, so a handler placed from code can lay out the
// string again for the new language instead of breaking it on the language it was measured in.
public sealed class LanguageChangedEventArgs(string propertyName, string oldLanguage, string newLanguage)
    : PropertyChangedEventArgs(propertyName)
{
    public string OldLanguage { get; } = oldLanguage;
    public string NewLanguage { get; } = newLanguage;
}
