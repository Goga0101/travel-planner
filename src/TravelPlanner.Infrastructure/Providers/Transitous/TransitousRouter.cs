using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TravelPlanner.Application.Providers;

namespace TravelPlanner.Infrastructure.Providers.Transitous;

public sealed class TransitousOptions
{
    public const string SectionName = "Providers:Transitous";

    public bool Enabled { get; set; } = true;
    public string BaseUrl { get; set; } = "https://api.transitous.org";
    /// <summary>Journeys longer than this are dropped (incomplete local data can produce absurd detours).</summary>
    public int MaxJourneyMinutes { get; set; } = 150;
    public int CacheHours { get; set; } = 6;
}

/// <summary>
/// Transitous (MOTIS 2, community-run, free with fair use): door-to-door public-transport journeys from open GTFS
/// timetables worldwide. Timetables only cover the coming weeks, so a trip further ahead is planned on the next
/// matching weekday at the same time, and the UI says so.
/// </summary>
public sealed class TransitousRouter(HttpClient httpClient, IMemoryCache cache, IOptions<TransitousOptions> options, TimeProvider timeProvider,
    ILogger<TransitousRouter> logger) : ITransitRouter
{
    public const string ProviderName = "Transitous";
    private const int MaxItineraries = 4;
    private static readonly HashSet<string> LongDistance = new(StringComparer.OrdinalIgnoreCase) { "LONG_DISTANCE", "AIRPLANE", "NIGHT_RAIL", "HIGHSPEED_RAIL" };

    public string Name => ProviderName;
    public bool IsConfigured => options.Value.Enabled;

    public async Task<IReadOnlyList<TransitItinerary>> PlanAsync(TransitRouteQuery query, CancellationToken cancellationToken)
    {
        if (!IsConfigured) return [];
        // Live: leave now, with operators' live times; the answer changes by the minute.
        var departure = query.Live ? query.LocalDeparture : TimetableDate(query.LocalDeparture, timeProvider.GetUtcNow(), query.UtcOffset);
        var c = CultureInfo.InvariantCulture;
        var key = $"transit|{query.FromLatitude:F4},{query.FromLongitude:F4}|{query.ToLatitude:F4},{query.ToLongitude:F4}|{departure:yyyy-MM-ddTHH:mm}|{query.AnyDistance}|{query.Live}";
        try
        {
            return await cache.GetOrCreateAsync(key, async entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = query.Live ? TimeSpan.FromSeconds(30) : TimeSpan.FromHours(Math.Max(1, options.Value.CacheHours));
                var utc = new DateTimeOffset(departure, query.UtcOffset).UtcDateTime;
                var url = $"api/v1/plan?fromPlace={query.FromLatitude.ToString("0.#####", c)},{query.FromLongitude.ToString("0.#####", c)}" +
                          $"&toPlace={query.ToLatitude.ToString("0.#####", c)},{query.ToLongitude.ToString("0.#####", c)}" +
                          $"&time={utc:yyyy-MM-ddTHH:mm:ssZ}" +
                          // Up to 20 minutes on foot to the first stop and from the last (a metro a bit further away often wins).
                          "&maxPreTransitTime=1200&maxPostTransitTime=1200";
                var body = await httpClient.GetFromJsonAsync<JsonElement>(url, cancellationToken);
                return (IReadOnlyList<TransitItinerary>)Map(body, query.UtcOffset, query.AnyDistance ? int.MaxValue : options.Value.MaxJourneyMinutes, query.AnyDistance);
            }) ?? [];
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException
                                       or Polly.Timeout.TimeoutRejectedException or Polly.CircuitBreaker.BrokenCircuitException
                                   && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Transitous journey planning failed ({Error})", ex.GetType().Name);
            return [];
        }
    }

    /// <summary>The wished departure when it lies in the next 10 days, otherwise the next date with the same weekday and time.</summary>
    public static DateTime TimetableDate(DateTime wished, DateTimeOffset nowUtc, TimeSpan offset)
    {
        var localNow = nowUtc.ToOffset(offset).DateTime;
        if (wished > localNow && wished <= localNow.AddDays(10)) return wished;
        var date = localNow.Date.AddDays(1);
        while (date.DayOfWeek != wished.DayOfWeek) date = date.AddDays(1);
        return date.Add(wished.TimeOfDay);
    }

    public static List<TransitItinerary> Map(JsonElement body, TimeSpan offset, int maxMinutes, bool longDistance = false)
    {
        var result = new List<TransitItinerary>();
        if (!body.TryGetProperty("itineraries", out var itineraries) || itineraries.ValueKind != JsonValueKind.Array) return result;
        foreach (var it in itineraries.EnumerateArray())
        {
            if (!it.TryGetProperty("legs", out var legsJson) || legsJson.ValueKind != JsonValueKind.Array) continue;
            var legs = new List<TransitLeg>();
            foreach (var l in legsJson.EnumerateArray())
            {
                var mode = Str(l, "mode") ?? "WALK";
                if (!TryTime(l, "startTime", offset, out var start) || !TryTime(l, "endTime", offset, out var end)) continue;
                var minutes = (int)Math.Round((end - start).TotalMinutes);
                var stops = l.TryGetProperty("intermediateStops", out var s) && s.ValueKind == JsonValueKind.Array ? s.GetArrayLength() + 1 : (int?)null;
                var realTime = mode != "WALK" && l.TryGetProperty("realTime", out var rt) && rt.ValueKind == JsonValueKind.True;
                int? delay = realTime && TryTime(l, "scheduledStartTime", offset, out var planned) ? (int)Math.Round((start - planned).TotalMinutes) : null;
                var from = l.TryGetProperty("from", out var fp) ? fp : default;
                var leg = new TransitLeg(mode, LineName(l), Str(l, "headsign"),
                    PlaceName(l, "from"), PlaceName(l, "to"), start, end, Math.Max(minutes, 0), Str(l, "agencyName"),
                    mode == "WALK" ? null : stops, Str(l, "routeColor"), PathOf(l),
                    realTime, delay, mode == "WALK" ? null : Str(from, "track"), mode == "WALK" ? null : Str(from, "parentId") ?? Str(from, "stopId"),
                    mode == "WALK" ? null : RouteKey(l));
                // Consecutive walks (e.g. inside a station) become one; the map joins them with a straight line.
                if (mode == "WALK" && legs.Count > 0 && legs[^1].Mode == "WALK")
                    legs[^1] = legs[^1] with
                    {
                        To = leg.To, ArrivalLocal = end, DurationMinutes = legs[^1].DurationMinutes + leg.DurationMinutes,
                        Path = legs[^1].Path is { } p && leg.Path is { } q ? p with { ToLatitude = q.ToLatitude, ToLongitude = q.ToLongitude, Shape = null } : null
                    };
                else
                    legs.Add(leg);
            }
            legs.RemoveAll(l => l.Mode == "WALK" && l.DurationMinutes == 0);
            var transit = legs.Where(l => l.Mode != "WALK").ToList();
            if (legs.Count == 0 || (!longDistance && transit.Any(l => LongDistance.Contains(l.Mode)))) continue;
            var duration = (int)Math.Round((legs[^1].ArrivalLocal - legs[0].DepartureLocal).TotalMinutes);
            if (duration > maxMinutes) continue;
            result.Add(new TransitItinerary(duration, Math.Max(0, transit.Count - 1), legs[0].DepartureLocal, legs[^1].ArrivalLocal, legs));
        }
        // Same lines in the same order are one option (later departures of it add nothing).
        return result
            .GroupBy(i => string.Join(">", i.Legs.Where(l => l.Mode != "WALK").Select(l => $"{l.Mode}:{l.Line}")))
            .Select(g => g.OrderBy(i => i.DurationMinutes).First())
            .OrderBy(i => i.DurationMinutes).ThenBy(i => i.Transfers)
            .Take(MaxItineraries)
            .ToList();
    }

    /// <summary>
    /// The public name of a line: its short name, unless that is only the train's number (British rail: "XR206400" for the
    /// Elizabeth line), then the long name.
    /// </summary>
    public static string? LineName(JsonElement e)
    {
        var shortName = Str(e, "routeShortName");
        var longName = Str(e, "routeLongName");
        if (shortName is not null && longName is not null && shortName == Str(e, "tripShortName")) return longName;
        return shortName ?? Str(e, "displayName") ?? longName;
    }

    /// <summary>The line and its direction, shared by journey legs and stop departures.</summary>
    public static string? RouteKey(JsonElement e) => Str(e, "routeId") is { } route ? $"{route}|{Str(e, "directionId")}" : null;

    private static LegPath? PathOf(JsonElement leg)
    {
        if (!leg.TryGetProperty("from", out var f) || !leg.TryGetProperty("to", out var t) ||
            !f.TryGetProperty("lat", out var fLat) || !f.TryGetProperty("lon", out var fLon) ||
            !t.TryGetProperty("lat", out var tLat) || !t.TryGetProperty("lon", out var tLon)) return null;
        var geometry = leg.TryGetProperty("legGeometry", out var g) ? g : default;
        var precision = geometry.ValueKind == JsonValueKind.Object && geometry.TryGetProperty("precision", out var p) && p.TryGetInt32(out var pv) ? pv : 6;
        return new LegPath(fLat.GetDouble(), fLon.GetDouble(), tLat.GetDouble(), tLon.GetDouble(), Str(geometry, "points"), precision);
    }

    private static bool TryTime(JsonElement e, string name, TimeSpan offset, out DateTime local)
    {
        local = default;
        if (!DateTimeOffset.TryParse(Str(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)) return false;
        local = t.ToOffset(offset).DateTime;
        return true;
    }

    private static string PlaceName(JsonElement leg, string name)
    {
        var n = leg.TryGetProperty(name, out var p) ? Str(p, "name") : null;
        // Some feeds escape quotes twice: M/S ""Didube"" → M/S "Didube".
        return n is null or "START" or "END" ? "" : n.Replace("\"\"", "\"");
    }

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()!.Trim()
            : null;
}
