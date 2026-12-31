using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.Windows.ApplicationModel.Resources;
using Streaik.Client;

namespace Streaik.Windows;

// Use the process's PRI explicitly: every unpackaged edition has its own filename.
// Contexts are separate from the system's regional formatting and the app's protocol data.
internal static class L
{
    private static readonly string WindowsLanguage = CultureInfo.CurrentUICulture.Name;
    private static readonly ResourceManager Manager = new(Path.Combine(AppContext.BaseDirectory, $"{typeof(L).Assembly.GetName().Name}.pri"));
    private static readonly ResourceMap Strings = Manager.MainResourceMap.GetSubtree("Ui");
    private static readonly ResourceContext English = Context(UiLanguage.English);
    private static ResourceContext _context = English;
    private static readonly List<Binding> Bindings = [];
    private static int _untilPrune = 256;

    internal static string Language { get; private set; } = UiLanguage.English;

    internal static void Use(string? preference)
    {
        var next = UiLanguage.Resolve(preference, WindowsLanguage);
        if (Language == next) return;
        Language = next;
        _context = next == UiLanguage.English ? English : Context(next);

        foreach (var binding in Bindings.ToArray())
            if (binding.Target.TryGetTarget(out var target)) binding.Update(target);
        Prune();
    }

    private static ResourceContext Context(string language)
    {
        var context = Manager.CreateResourceContext();
        context.QualifierValues["Language"] = language == UiLanguage.English ? "en-US" : language;
        return context;
    }

    internal static string? TryText(string? key) => string.IsNullOrWhiteSpace(key) ? null
        : (Strings.TryGetValue(key, _context) ?? Strings.TryGetValue(key, English))?.ValueAsString;

    internal static string RegionName(string code) => Manager.MainResourceMap.TryGetValue($"Regions/{code}", _context)?.ValueAsString ?? code;

    internal static string Text(string key, params object?[] args)
    {
        var translation = TryText(key);
        Debug.Assert(translation is not null, $"Missing English UI resource: {key}");
        var text = translation ?? key;
        return args.Length == 0 ? text : string.Format(CultureInfo.CurrentCulture, text, args);
    }

    internal static LocalizedText Ref(string key, params object?[] args) => new(key, args);

    internal static T Localize<T>(this T target, DependencyProperty property, string key, params object?[] args)
        where T : DependencyObject => target.Localize(property, Ref(key, args));

    internal static T Localize<T>(this T target, DependencyProperty property, LocalizedText text)
        where T : DependencyObject
    {
        var binding = new Binding(new(target), property, text);
        binding.Update(target);
        Bindings.Add(binding);
        if (--_untilPrune == 0) Prune();
        return target;
    }

    private static void Prune()
    {
        Bindings.RemoveAll(binding => !binding.Target.TryGetTarget(out _));
        _untilPrune = Math.Max(256, Bindings.Count);
    }

    private sealed record Binding(WeakReference<DependencyObject> Target, DependencyProperty Property, LocalizedText Text)
    {
        private string? _last;

        internal void Update(DependencyObject target)
        {
            // A control may replace a static hint with a live value, e.g. a provider name.
            if (_last is not null && !Equals(target.GetValue(Property), _last)) return;
            target.SetValue(Property, _last = Text.ToString());
        }
    }
}

internal readonly record struct LocalizedText(string Key, object?[] Args)
{
    public override string ToString() => L.Text(Key, Args);
}
