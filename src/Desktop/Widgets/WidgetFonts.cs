using System.IO;
using System.Windows.Markup;
using System.Windows.Media;

namespace WindowsCalendar.Desktop.Widgets;

internal sealed record FontPreferences(string? Chinese = null, string? Latin = null,
    string? Display = null, string? Numerals = null);

internal sealed record FontChoice(string Key, string Label, FontFamily Family);

internal sealed class FontCatalog
{
    internal static string Folder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowsCalendar", "Fonts");
    private readonly Dictionary<string, FontChoice> choices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Uri? local;
    internal IEnumerable<FontChoice> Choices => choices.Values;

    internal FontCatalog(string folder)
    {
        // Only use font names enumerated by WPF. Never interpret a saved setting as a URI or path.
        if (Directory.Exists(folder))
        {
            try
            {
                local = new Uri(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar);
                Add(Fonts.GetFontFamilies(local), true);
            }
            catch (Exception e) when (Unreadable(e)) { choices.Clear(); local = null; }
        }
        Add(Fonts.SystemFontFamilies, false);
    }

    private void Add(IEnumerable<FontFamily> families, bool appOnly)
    {
        var chinese = XmlLanguage.GetLanguage("zh-CN");
        foreach (var family in families.OrderBy(f => f.Source, StringComparer.OrdinalIgnoreCase))
        {
            var name = family.Source;
            if (appOnly && name.StartsWith("./#", StringComparison.Ordinal)) name = name[3..];
            if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny([',', '#', '/', '\\', ':']) >= 0) continue;
            var label = family.FamilyNames.TryGetValue(chinese, out var zh) ? zh : name;
            string key = appOnly ? "local:" + name : name;
            choices.TryAdd(key, new(key, appOnly ? label + " · 本地" : label, family));
        }
    }

    internal FontChoice? Find(string? key) => key == null ? null : choices.GetValueOrDefault(key);

    private static bool Unreadable(Exception e) => e is IOException or UnauthorizedAccessException
        or ArgumentException or FormatException or NotSupportedException or System.Runtime.InteropServices.COMException;

    internal FontFamily Compose(string? latin, string? chinese, bool display)
    {
        string fallback = display ? WidgetFonts.DefaultDisplay : WidgetFonts.DefaultText;
        string? primary = Find(latin)?.Family.Source;
        string? secondary = Find(chinese)?.Family.Source;
        if (primary == null && secondary == null) return new FontFamily(fallback);
        // Chinese fonts often include Latin glyphs too. Keep the default Latin face first.
        string names = secondary == null ? $"{primary}, {fallback}" :
            $"{primary ?? "Segoe UI"}, {secondary}, {fallback}";
        return local == null ? new FontFamily(names) : new FontFamily(local, names);
    }

    internal GlyphTypeface? Digits(string? key)
    {
        if (Find(key) is not { } choice) return null;
        try
        {
            var face = new Typeface(choice.Family, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);
            if (!face.TryGetGlyphTypeface(out var glyphs)) return null;
            for (int c = '0'; c <= '9'; c++)
                if (!glyphs.CharacterToGlyphMap.TryGetValue(c, out ushort index) || index == 0) return null;
            return glyphs;
        }
        catch (Exception e) when (Unreadable(e)) { return null; }
    }
}

internal static class WidgetFonts
{
    internal const string TextKey = "CalendarTextFont";
    internal const string DefaultText = "Segoe UI Variable Text, Segoe UI, Microsoft YaHei UI";
    internal const string DefaultDisplay = "Segoe UI Variable Display, Segoe UI, Microsoft YaHei UI";
    private static readonly Lazy<FontCatalog> Catalog = new(() => new FontCatalog(FontCatalog.Folder));
    internal static FontCatalog Available => Catalog.Value;
    public static FontFamily Text { get; private set; } = new(DefaultText);
    public static FontFamily Display { get; private set; } = new(DefaultDisplay);
    internal static GlyphTypeface? Numerals { get; private set; }

    internal static void Apply(FontPreferences? selection, FontCatalog? catalog = null)
    {
        if (selection == null || selection == new FontPreferences())
        {
            Text = new(DefaultText);
            Display = new(DefaultDisplay);
            Numerals = null;
        }
        else
        {
            catalog ??= Available;
            Text = catalog.Compose(selection.Latin, selection.Chinese, false);
            Display = catalog.Compose(selection.Display ?? selection.Latin, selection.Chinese, true);
            Numerals = catalog.Digits(selection.Numerals);
        }
        if (Application.Current is { } app) app.Resources[TextKey] = Text;
    }
}
