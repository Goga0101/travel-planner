using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Dtos;
using TravelPlanner.Application.Planning;

namespace TravelPlanner.Application.Features.TripSearches;

/// <summary>Every flight a finished search found, cheapest first (the client sorts and filters).</summary>
public sealed record GetFoundFlightsQuery(Guid Id) : IRequest<IReadOnlyList<FoundFlightDto>>;

public sealed class GetFoundFlightsHandler(IApplicationDbContext db) : IRequestHandler<GetFoundFlightsQuery, IReadOnlyList<FoundFlightDto>>
{
    public async Task<IReadOnlyList<FoundFlightDto>> Handle(GetFoundFlightsQuery request, CancellationToken cancellationToken)
    {
        var search = await db.TripSearches.AsNoTracking().Where(s => s.Id == request.Id).Select(s => new { s.FoundFlightsJson, s.Travelers })
                         .FirstOrDefaultAsync(cancellationToken)
                     ?? throw new NotFoundException("resource.tripSearch", request.Id);
        var json = search.FoundFlightsJson;

        List<FoundFlight> flights;
        try { flights = JsonSerializer.Deserialize<List<FoundFlight>>(json, AppJson.Options) ?? []; }
        catch (JsonException) { flights = []; }
        if (flights.Count == 0) return [];

        var ids = flights.Select(f => f.DestinationId).Distinct().ToList();
        var destinations = await db.Destinations.AsNoTracking().Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, cancellationToken);
        var airports = await AirportLookup.LoadAsync(db,
            flights.SelectMany(f => AirportLookup.CodesOf(f.Outbound).Concat(AirportLookup.CodesOf(f.Inbound))), cancellationToken);

        // Index = place in the stored list, to plan one flight on its own (PlanFoundFlightCommand).
        return flights
            .Select((f, i) => (Flight: f, Index: i))
            .Where(x => destinations.ContainsKey(x.Flight.DestinationId))
            .OrderBy(x => x.Flight.Price)
            .Select(x => x.Flight.ToDto(destinations[x.Flight.DestinationId], airports, search.Travelers, x.Index))
            .ToList();
    }
}
