using System.Globalization;

namespace TryxControl.Core;

/// <summary>Interface language: French on a French Windows, English everywhere else. TRYXCONTROL_LANG=fr|en overrides it.</summary>
public static class Lang
{
    public static bool French { get; } =
        (Environment.GetEnvironmentVariable("TRYXCONTROL_LANG") is { Length: > 0 } forced ? forced : CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)
        .Equals("fr", StringComparison.OrdinalIgnoreCase);

    public static CultureInfo Culture { get; } = CultureInfo.GetCultureInfo(French ? "fr-FR" : "en-GB");

    public static string T(string fr, string en) => French ? fr : en;
}
