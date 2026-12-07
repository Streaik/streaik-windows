using System.Globalization;

namespace Streaik.Client;

public static class UiLanguage
{
    public const string English = "en";
    public const string Dutch = "nl";
    public const string Spanish = "es";

    public static string Resolve(string? preference, string? windowsDisplayLanguage) =>
        Normalize(preference) ?? Normalize(windowsDisplayLanguage) ?? English;

    public static string? Normalize(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        try
        {
            return CultureInfo.GetCultureInfo(tag.Trim()).TwoLetterISOLanguageName switch
            {
                English => English,
                Dutch => Dutch,
                Spanish => Spanish,
                _ => null
            };
        }
        catch (CultureNotFoundException) { return null; }
    }
}
