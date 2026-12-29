using System.Windows.Markup;

namespace Purgo.Core;

/// <summary>
/// UI text. English is the source language and doubles as the lookup key, so untranslated text
/// still reads correctly. The language is chosen at startup; switching restarts the app.
/// </summary>
public static partial class L
{
    private static IReadOnlyDictionary<string, string>? _table;
    private static IReadOnlyDictionary<string, (string One, string Two, string Few)>? _units;

    public static string Language { get; private set; } = "en";
    public static bool IsRtl => Language == "ar";

    /// <summary>Layout direction for windows; everything inside inherits it.</summary>
    public static System.Windows.FlowDirection Flow =>
        IsRtl ? System.Windows.FlowDirection.RightToLeft : System.Windows.FlowDirection.LeftToRight;

    /// <summary>Paths stay left-to-right but hug the reading edge in Arabic.</summary>
    public static System.Windows.TextAlignment PathAlignment =>
        IsRtl ? System.Windows.TextAlignment.Right : System.Windows.TextAlignment.Left;

    public static void Init(string language)
    {
        Language = language == "ar" ? "ar" : "en";
        _table = IsRtl ? Arabic : null;
        _units = IsRtl ? ArabicUnits : null;
    }

    /// <summary>Translates a piece of English UI text.</summary>
    public static string T(string text) =>
        _table != null && _table.TryGetValue(text, out var translated) ? translated : text;

    /// <summary>Translates a format string, then fills it in.</summary>
    public static string F(string format, params object?[] args) => string.Format(T(format), args);

    /// <summary>"3 programs" in English; Arabic picks singular, dual or plural.</summary>
    public static string Count(int n, string singular, string? plural = null)
    {
        string number = n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        if (_units != null && _units.TryGetValue(singular, out var forms))
        {
            return n switch
            {
                1 => $"{number} {forms.One}",
                2 => forms.Two,
                >= 3 and <= 10 => $"{number} {forms.Few}",
                0 => $"{number} {forms.Few}",
                _ => $"{number} {forms.One}",
            };
        }
        return $"{number} {(n == 1 ? singular : plural ?? singular + "s")}";
    }
}

/// <summary>XAML: Text="{l:T 'Uninstall'}".</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension() { }
    public TExtension(string text) => Text = text;

    [ConstructorArgument("text")]
    public string Text { get; set; } = "";

    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Text);
}
