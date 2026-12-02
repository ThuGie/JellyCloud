using System.Globalization;

namespace JellyCloud;

internal static class CatalogLanguages
{
    private static readonly CultureInfo[] Languages = CultureInfo.GetCultures(CultureTypes.NeutralCultures);
    internal static string? Normalize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "und" or "Unknown") return null;
        value = value.Trim();
        var language = Languages.FirstOrDefault(culture => culture.Name.Length > 0 && (
            culture.TwoLetterISOLanguageName.Equals(value, StringComparison.OrdinalIgnoreCase)
            || culture.ThreeLetterISOLanguageName.Equals(value, StringComparison.OrdinalIgnoreCase)
            || culture.ThreeLetterWindowsLanguageName.Equals(value, StringComparison.OrdinalIgnoreCase)
            || culture.EnglishName.Equals(value, StringComparison.OrdinalIgnoreCase)));
        if (language is null) return value.Length <= 60 ? value : null;
        return language.EnglishName;
    }
    internal static bool Matches(string[]? values, string? filter) => string.IsNullOrWhiteSpace(filter)
        || (filter.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ? values is not { Length: > 0 }
            : (values ?? []).Contains(filter, StringComparer.OrdinalIgnoreCase));
}
