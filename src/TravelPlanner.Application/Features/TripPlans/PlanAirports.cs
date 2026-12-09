using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Planning;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;

namespace TravelPlanner.Application.Features.TripPlans;

/// <summary>
/// The airports a plan's flight really uses: Arrival is where the outbound flight lands, Return where the return flight
/// leaves from. A flight to Istanbul may land at Sabiha Gökçen (SAW) although the destination lists Istanbul Airport (IST);
/// airports the destination does not list come from the airports table (the world airport snapshot). Falls back to the
/// destination's main airport when the flight's airport is unknown.
/// </summary>
public sealed record PlanAirports(Airport? Arrival, Airport? Return)
{
    public static async Task<PlanAirports> ResolveAsync(IApplicationDbContext db, TripPlan plan, CancellationToken cancellationToken)
    {
        var destination = plan.Destination!;
        var flight = FlightOf(plan);
        var arrivalCode = flight?.Outbound.ArrivalAirport?.ToUpperInvariant();
        var returnCode = flight?.Inbound.DepartureAirport?.ToUpperInvariant();

        var missing = new[] { arrivalCode, returnCode }
            .Where(c => c is { Length: 3 } && destination.Airports.All(a => a.IataCode != c))
            .Distinct().ToList();
        var others = missing.Count == 0
            ? []
            : await db.Airports.AsNoTracking().Where(a => missing.Contains(a.IataCode)).ToListAsync(cancellationToken);

        var fallback = destination.Airports.Count > 0 ? TripPlanningEngine.PrimaryAirport(destination) : null;
        Airport? Find(string? code) =>
            code is null ? fallback
                : destination.Airports.FirstOrDefault(a => a.IataCode == code) ?? others.FirstOrDefault(a => a.IataCode == code) ?? fallback;
        return new PlanAirports(Find(arrivalCode), Find(returnCode));
    }

    internal static FlightItemDetails? FlightOf(TripPlan plan)
    {
        if (plan.Items.FirstOrDefault(i => i.Type == PlanItemType.Flight) is not { } item) return null;
        try { return JsonSerializer.Deserialize<FlightItemDetails>(item.DetailsJson, AppJson.Options); }
        catch (JsonException) { return null; }
    }
}
