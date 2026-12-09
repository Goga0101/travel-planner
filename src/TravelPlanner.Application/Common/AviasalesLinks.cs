using System.Text.RegularExpressions;

namespace TravelPlanner.Application.Common;

/// <summary>
/// Aviasales search links end their path with the passengers: /search/TBS1102IST15021 is TBS→IST on 11.02, back on 15.02,
/// for 1 adult. Cached fares always come with a link for one adult; the traveller's party must be filled in instead.
/// </summary>
public static partial class AviasalesLinks
{
    public const int MaxAdults = 9;

    [GeneratedRegex(@"(aviasales\.[a-z.]+/search/[A-Z]{3}\d{4}[A-Z]{3}(?:\d{4})?)\d{1,3}(?=[?&#/""\s]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex SearchPath();

    /// <summary>The link (or any text holding such links, e.g. stored JSON) with the passenger count set to the adults.</summary>
    public static string? WithPassengers(string? text, int adults)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains("aviasales.", StringComparison.Ordinal)) return text;
        var count = Math.Clamp(adults, 1, MaxAdults).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return SearchPath().Replace(text, m => m.Groups[1].Value + count);
    }
}
