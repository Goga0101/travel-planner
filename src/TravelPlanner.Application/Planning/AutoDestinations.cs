using TravelPlanner.Domain.Entities;

namespace TravelPlanner.Application.Planning;

/// <summary>
/// Which catalog cities an automatic search looks at. With known fares from the origin, cities with cheap flights rise
/// next to the famous ones (Antalya, Baku, Naples… instead of always Paris and London); cities the budget clearly cannot
/// reach come last. Without fares it is the most popular cities, as before.
/// </summary>
public static class AutoDestinations
{
    /// <summary>Cities per country in one search (Italy: two of Rome, Milan, Naples…), so other countries get a turn.</summary>
    public const int PerCountry = 2;

    public static List<Destination> Pick(IReadOnlyList<Destination> catalog, IReadOnlyDictionary<string, decimal> oneWayFares,
        int take, decimal budget, int travelers)
    {
        if (oneWayFares.Count == 0)
            return Varied(catalog.OrderByDescending(d => d.Popularity).ThenBy(d => d.City), take);

        decimal? FareTo(Destination d) => d.Airports
            .SelectMany(a => new[] { a.IataCode, a.CityCode })
            .Where(c => !string.IsNullOrEmpty(c) && oneWayFares.ContainsKey(c!))
            .Select(c => (decimal?)oneWayFares[c!])
            .Min();

        var fares = catalog.ToDictionary(d => d.Id, FareTo);
        var known = fares.Values.OfType<decimal>().Where(f => f > 0).ToList();
        var cheapest = known.Count > 0 ? known.Min() : 1m;
        var maxPopularity = Math.Max(1, catalog.Max(d => d.Popularity));

        decimal Score(Destination d)
        {
            var popularity = (decimal)d.Popularity / maxPopularity;
            if (fares[d.Id] is not { } fare || fare <= 0) return popularity * 0.35m; // no fare known: may have none at all
            var score = 0.4m * popularity + 0.6m * (cheapest / fare);
            // A return ticket for the party costs about twice the one-way fare each; far beyond the budget comes last.
            return fare * 2 * Math.Max(1, travelers) > budget ? score * 0.3m : score;
        }

        return Varied(catalog.OrderByDescending(Score).ThenByDescending(d => d.Popularity).ThenBy(d => d.City), take);
    }

    /// <summary>The first <paramref name="take"/> in order, at most <see cref="PerCountry"/> per country while others are left.</summary>
    private static List<Destination> Varied(IEnumerable<Destination> ordered, int take)
    {
        var all = ordered.ToList();
        var perCountry = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var picked = new List<Destination>();
        foreach (var d in all)
        {
            if (picked.Count >= take) break;
            var n = perCountry.GetValueOrDefault(d.CountryCode);
            if (n >= PerCountry) continue;
            perCountry[d.CountryCode] = n + 1;
            picked.Add(d);
        }
        picked.AddRange(all.Except(picked).Take(take - picked.Count));
        return picked;
    }

    /// <summary>The months (yyyy-MM) a trip window touches, at most two (the departure side matters most).</summary>
    public static IReadOnlyList<string> Months(DateOnly earliest, DateOnly latest) =>
        new[] { earliest, latest }.Select(d => d.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture)).Distinct().ToList();
}
