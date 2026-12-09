using TravelPlanner.Application.Common;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Enums;

namespace TravelPlanner.Application.Planning;

/// <summary>
/// How the traveller's flight priority (cheapest, balanced, fastest) shapes a search: which long detours are dropped, the
/// order flights are considered in, and the ranking weights of the plans.
/// </summary>
public static class FlightPriorityRules
{
    /// <summary>
    /// How much a flight's extra time weighs against its price: twice the quickest trip's hours counts like this many times
    /// the cheapest price on top (0 = price only).
    /// </summary>
    public static decimal TimeWeight(FlightPriority priority) => priority switch
    {
        FlightPriority.Cheapest => 0m,
        FlightPriority.Fastest => 2m,
        _ => 0.5m
    };

    /// <summary>
    /// The longest a direction may take, given the quickest found for the same trip; null = no limit. Balanced drops the
    /// trips with very long waits between flights (a 3-hour flight then may take at most 11 hours, and no trip more than
    /// 20 hours unless even the quickest is that long), Fastest keeps only quick ones (12 hours at most).
    /// </summary>
    public static TimeSpan? MaxLeg(TimeSpan quickest, FlightPriority priority) => priority switch
    {
        FlightPriority.Cheapest => null,
        FlightPriority.Fastest => Shorter(Longer(quickest * 1.75, quickest + TimeSpan.FromHours(4)), Longer(TimeSpan.FromHours(12), quickest * 1.2)),
        _ => Shorter(Longer(quickest * 2.5, quickest + TimeSpan.FromHours(8)), Longer(TimeSpan.FromHours(20), quickest * 1.3))
    };

    /// <summary>
    /// The offers to one destination (all dates) without the detours <see cref="MaxLeg"/> rules out. Directions of unknown
    /// length are kept. When no offer is quick enough both ways (the quick outbound and the quick return are on different
    /// tickets), the ones closest to the limits stay.
    /// </summary>
    public static IReadOnlyList<FlightOffer> DropDetours(IReadOnlyList<FlightOffer> offers, FlightPriority priority)
    {
        if (priority == FlightPriority.Cheapest || offers.Count < 2) return offers;
        var outLimit = Quickest(offers.Select(o => o.Outbound.Duration)) is { } a ? MaxLeg(a, priority) : null;
        var backLimit = Quickest(offers.Select(o => o.Inbound.Duration)) is { } b ? MaxLeg(b, priority) : null;
        // How far past its limit an offer's worse direction goes: 1 = right at the limit.
        double Excess(FlightOffer o) => Math.Max(Ratio(o.Outbound.Duration, outLimit), Ratio(o.Inbound.Duration, backLimit));
        var best = offers.Min(Excess);
        var allowed = Math.Max(1, best * 1.15);
        return offers.Where(o => Excess(o) <= allowed).ToList();
    }

    private static double Ratio(TimeSpan? duration, TimeSpan? limit) =>
        duration is { } d && limit is { } max && max > TimeSpan.Zero ? d / max : 0;

    /// <summary>
    /// Priced offers in the order the priority prefers: price relative to the cheapest, plus the extra hours relative to the
    /// quickest times <see cref="TimeWeight"/>. Cheapest is plain price order; offers of unknown length count as average.
    /// </summary>
    public static List<(FlightOffer Flight, decimal? Price)> Order(IEnumerable<(FlightOffer Flight, decimal? Price)> priced, FlightPriority priority)
    {
        var list = priced.ToList();
        var weight = TimeWeight(priority);
        var minPrice = list.Where(x => x.Price > 0).Select(x => x.Price!.Value).DefaultIfEmpty(1m).Min();
        var hours = list.Select(x => Hours(x.Flight)).ToList();
        var known = hours.OfType<double>().ToList();
        if (weight == 0 || known.Count == 0) return list.OrderBy(x => x.Price).ToList();
        var quickest = Math.Max(0.5, known.Min());
        var average = known.Average();
        return list.Select((x, i) => (x, Key: (x.Price ?? decimal.MaxValue / 4) / minPrice + weight * (decimal)((hours[i] ?? average) / quickest - 1)))
            .OrderBy(x => x.Key).ThenBy(x => x.x.Price)
            .Select(x => x.x).ToList();
    }

    /// <summary>The plan ranking weights for the priority: more weight on cost (cheapest) or on the flight (fastest).</summary>
    public static RankingWeights Weights(RankingWeights configured, FlightPriority priority)
    {
        if (priority == FlightPriority.Balanced) return configured;
        var fastest = priority == FlightPriority.Fastest;
        var moved = fastest ? Math.Min(0.15m, configured.Cost) : Math.Min(0.15m, configured.Flight);
        var penalty = fastest ? 2m : 0.5m;
        return new RankingWeights
        {
            Cost = configured.Cost + (fastest ? -moved : moved),
            Flight = configured.Flight + (fastest ? moved : -moved),
            Accommodation = configured.Accommodation,
            Transfer = configured.Transfer,
            BudgetRemaining = configured.BudgetRemaining,
            IncompletePenalty = configured.IncompletePenalty,
            LongLegHours = configured.LongLegHours,
            LongLegPenaltyPerHour = configured.LongLegPenaltyPerHour * penalty,
            VeryLongLegHours = configured.VeryLongLegHours,
            VeryLongLegPenaltyPerHour = configured.VeryLongLegPenaltyPerHour * penalty,
            AirportChangePenalty = configured.AirportChangePenalty
        };
    }

    public static double? Hours(FlightOffer offer) =>
        offer.Outbound.Duration is { } a && offer.Inbound.Duration is { } b ? (a + b).TotalHours : null;

    private static TimeSpan? Quickest(IEnumerable<TimeSpan?> durations) =>
        durations.Where(d => d > TimeSpan.Zero).Min();

    private static TimeSpan Longer(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
