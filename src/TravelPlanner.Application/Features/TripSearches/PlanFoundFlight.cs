using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Planning;
using TravelPlanner.Domain.Enums;
using TravelPlanner.Domain.ValueObjects;

namespace TravelPlanner.Application.Features.TripSearches;

/// <summary>
/// A plan (with its stay, transfers and costs) for one flight of a search's flights list, so every flight found can be
/// looked at in detail, not only those that made it into the search's plans. Index = the flight's index in that list.
/// </summary>
public sealed record PlanFoundFlightCommand(Guid SearchId, int Index) : IRequest<Guid>;

public sealed class PlanFoundFlightHandler(
    IApplicationDbContext db,
    TripPlanningEngine engine,
    IOutboundLinkPolicy linkPolicy,
    TimeProvider timeProvider) : IRequestHandler<PlanFoundFlightCommand, Guid>
{
    private const int MaxSaveAttempts = 3;

    public async Task<Guid> Handle(PlanFoundFlightCommand request, CancellationToken cancellationToken)
    {
        var search = await db.TripSearches.AsNoTracking().FirstOrDefaultAsync(s => s.Id == request.SearchId, cancellationToken)
                     ?? throw new NotFoundException("resource.tripSearch", request.SearchId);
        List<FoundFlight> flights;
        try { flights = JsonSerializer.Deserialize<List<FoundFlight>>(search.FoundFlightsJson, AppJson.Options) ?? []; }
        catch (JsonException) { flights = []; }
        if (request.Index < 0 || request.Index >= flights.Count) throw new NotFoundException("resource.flightOption", request.Index);

        var found = flights[request.Index];
        var offer = found.ToOffer();
        // The flight's own plan already exists (one of the search's plans, or picked before).
        if (await PlanOfAsync(search.Id, found, offer.Signature, cancellationToken) is { } existing) return existing;

        // Texts follow the language the search was made in, like the rest of its plans.
        using var language = T.Use(search.Language);
        var origin = await db.Airports.AsNoTracking().FirstOrDefaultAsync(a => a.IataCode == search.OriginAirportIata, cancellationToken)
                     ?? throw new NotFoundException("resource.destination", search.OriginAirportIata);
        var destinations = await db.Destinations.AsNoTracking()
            .Include(d => d.Airports)
            .Include(d => d.TransportLinks)
            .AsSplitQuery()
            .Where(d => d.Id == found.DestinationId)
            .ToListAsync(cancellationToken);
        if (destinations.Count == 0) throw new NotFoundException("resource.destination", found.DestinationId);
        await GatewayAirports.LoadAsync(db, destinations, cancellationToken);
        var cityCodes = destinations.SelectMany(d => d.Airports).Select(a => a.CityCode).OfType<string>().Distinct().ToList();
        var cityAirports = cityCodes.Count == 0 ? []
            : await db.Airports.AsNoTracking().Where(a => a.CityCode != null && cityCodes.Contains(a.CityCode)).ToListAsync(cancellationToken);

        var dates = new TravelDates(found.DepartureDate, found.ReturnDate);
        var planning = new PlanningRequest(origin, destinations, dates.Departure, dates.Return, Math.Max(2, dates.DurationDays),
            search.Travelers, search.BudgetAmount, search.BudgetCurrency, search.Preferences)
        {
            CityAirports = cityAirports,
            FixedFlight = new FixedFlight(found.DestinationId, dates, offer)
        };
        var result = await engine.PlanAsync(planning, null, cancellationToken);
        var candidate = result.Plans.FirstOrDefault() ?? throw new NotFoundException("resource.flightOption", request.Index);

        var now = timeProvider.GetUtcNow();
        var plan = PlanEntityFactory.Create(search.Id, candidate, 0, search.Travelers, search.BudgetCurrency, search.BudgetAmount, now, linkPolicy);
        db.TripPlans.Add(plan);

        // Ranks are unique within a search: the plan goes after the search's own. Two clicks at once can take the same rank;
        // the loser then returns the winner's plan, or tries the next rank.
        for (var attempt = 1; ; attempt++)
        {
            plan.Rank = (await db.TripPlans.Where(p => p.TripSearchId == search.Id).MaxAsync(p => (int?)p.Rank, cancellationToken) ?? 0) + 1;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return plan.Id;
            }
            catch (DbUpdateException) when (attempt < MaxSaveAttempts)
            {
                if (await PlanOfAsync(search.Id, found, offer.Signature, cancellationToken) is { } other)
                {
                    db.TripPlanItems.RemoveRange(plan.Items);
                    db.TripPlans.Remove(plan);
                    return other;
                }
            }
            catch (DbUpdateException)
            {
                throw new ConflictException(T.Get("api.switchFlightBusy"));
            }
        }
    }

    /// <summary>A plan of the search for the same destination, dates and flight.</summary>
    private Task<Guid?> PlanOfAsync(Guid searchId, FoundFlight found, string signature, CancellationToken ct)
    {
        var stored = signature.Length > 500 ? signature[..500] : signature; // stored truncated
        return db.TripPlanItems.AsNoTracking()
            .Where(i => i.Type == PlanItemType.Flight && i.ProviderOfferId == stored &&
                        db.TripPlans.Any(p => p.Id == i.TripPlanId && p.TripSearchId == searchId && p.DestinationId == found.DestinationId &&
                                              p.DepartureDate == found.DepartureDate && p.ReturnDate == found.ReturnDate))
            .Select(i => (Guid?)i.TripPlanId)
            .FirstOrDefaultAsync(ct);
    }
}
