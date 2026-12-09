using FluentValidation;
using MediatR;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Planning;
using TravelPlanner.Application.Providers;

namespace TravelPlanner.Application.Features.TripPlans;

/// <summary>
/// Right now at the arrival airport: the next departures from the stations that lead to the stay (live times where the
/// operator publishes them) and the journeys that would get there if the visitor left now, with the flight's landing time.
/// </summary>
public sealed record GetLiveStayRouteQuery(Guid PlanId, double? Latitude, double? Longitude, string? Name) : IRequest<LiveStayRouteDto>;

/// <summary>
/// One departure from the airport station. DepartureAt is the expected time (live when RealTime), DelayMinutes the difference
/// from the timetable when live. TowardStay: one of the journeys to the stay takes this line in this direction.
/// </summary>
public sealed record LiveDepartureDto(
    string Mode, string? Line, string? Headsign, string? Color, string? Agency, string Stop, string? Track,
    string DepartureTime, string ScheduledTime, DateTimeOffset DepartureAt, int? DelayMinutes, bool RealTime, bool Cancelled, bool TowardStay);

/// <summary>
/// Now is the server time; LocalTime the clock at the airport. Flight* describe the planned landing (null without a flight);
/// FlightTrackerUrl follows the flight live on a map. AnyRealTime: some operator here publishes live times.
/// </summary>
public sealed record LiveStayRouteDto(
    string? AirportCode, string? AirportName, string StayName, DateTimeOffset Now, string LocalTime,
    string? FlightNumber, DateTimeOffset? FlightArrivalAt, string? FlightArrivalTime, string? FlightTrackerUrl,
    IReadOnlyList<TransitItineraryDto> Journeys, IReadOnlyList<LiveDepartureDto> Departures, bool AnyRealTime,
    string? GoogleTransitUrl, string? Source);

public sealed class GetLiveStayRouteValidator : AbstractValidator<GetLiveStayRouteQuery>
{
    public GetLiveStayRouteValidator()
    {
        RuleFor(x => x.Latitude).InclusiveBetween(-90, 90).When(x => x.Latitude.HasValue);
        RuleFor(x => x.Longitude).InclusiveBetween(-180, 180).When(x => x.Longitude.HasValue);
        RuleFor(x => x).Must(x => x.Latitude.HasValue == x.Longitude.HasValue).WithMessage("Latitude and longitude go together.");
        RuleFor(x => x.Name).MaximumLength(200);
    }
}

public sealed class GetLiveStayRouteHandler(
    IApplicationDbContext db,
    ITransitRouter router,
    ILiveTransit live,
    IWorldPlaces world,
    IOutboundLinkPolicy linkPolicy,
    TimeProvider timeProvider) : IRequestHandler<GetLiveStayRouteQuery, LiveStayRouteDto>
{
    /// <summary>Departures asked for around the airport station (rail, buses and coaches within the radius), and kept on the board.</summary>
    private const int Asked = 50;
    private const int RadiusMeters = 600;
    private const int MaxDepartures = 40;

    public async Task<LiveStayRouteDto> Handle(GetLiveStayRouteQuery request, CancellationToken cancellationToken)
    {
        var plan = await TripPlanLoader.LoadAsync(db, request.PlanId, tracking: false, cancellationToken)
                   ?? throw new NotFoundException("resource.tripPlan", request.PlanId);
        var destination = plan.Destination!;
        var language = T.CurrentLanguage;
        var airport = (await PlanAirports.ResolveAsync(db, plan, cancellationToken)).Arrival;
        var stayIsCentre = request.Latitude is null;
        var (stayLat, stayLon) = stayIsCentre ? (destination.Latitude, destination.Longitude) : (request.Latitude!.Value, request.Longitude!.Value);
        var stayName = stayIsCentre ? T.Get("route.cityCentre", destination.CityIn(language)) : request.Name?.Trim() is { Length: > 0 } n ? n : T.Get("route.yourStay");

        var now = timeProvider.GetUtcNow();
        var zone = GetStayRouteHandler.TimeZoneFor(world, airport?.IataCode ?? destination.Code);
        var offset = zone?.GetUtcOffset(now) ?? TimeSpan.Zero;
        var localNow = now.ToOffset(offset);

        var (flightNumber, arrivalAt, arrivalTime) = Landing(PlanAirports.FlightOf(plan), zone);
        var tracker = flightNumber is null ? null : linkPolicy.Sanitize($"https://www.flightradar24.com/data/flights/{flightNumber.ToLowerInvariant()}");

        List<TransitItinerary> journeys = [];
        List<LiveDepartureDto> departures = [];
        if (airport is not null && zone is not null && router.IsConfigured)
        {
            journeys = (await router.PlanAsync(new TransitRouteQuery(airport.Latitude, airport.Longitude, stayLat, stayLon,
                    localNow.DateTime, offset, Live: true), cancellationToken))
                .OrderBy(i => i.ArrivalLocal).ToList();
            departures = await DeparturesAsync(journeys, airport.Latitude, airport.Longitude, now, offset, cancellationToken);
        }

        var journeyDtos = journeys.Select(i => GetStayRouteHandler.ToDto(i) with { DepartureAt = new DateTimeOffset(i.DepartureLocal, offset) }).ToList();
        var anyRealTime = departures.Any(d => d.RealTime) || journeys.Any(i => i.Legs.Any(l => l.RealTime));
        var google = airport is null ? null : linkPolicy.Sanitize(NearbyLinks.TransitDirections(airport.Latitude, airport.Longitude, stayLat, stayLon));
        return new LiveStayRouteDto(airport?.IataCode, airport?.NameIn(language), stayName, now, localNow.ToString("HH:mm"),
            flightNumber, arrivalAt, arrivalTime, tracker, journeyDtos, departures, anyRealTime, google,
            router.IsConfigured ? router.Name : null);
    }

    /// <summary>The next departures from the stations the journeys start at; lines a journey rides in the same direction come marked.</summary>
    private async Task<List<LiveDeparture>> AroundAsync(string? station, double lat, double lon, DateTimeOffset now, CancellationToken ct)
    {
        // Without a journey right now (night, or a gap in the open data) the board still shows the stop nearest the terminal.
        station ??= await live.NearestStopAsync(lat, lon, ct);
        return station is null ? [] : [.. await live.DeparturesAsync(station, now, Asked, RadiusMeters, ct)];
    }

    private async Task<List<LiveDepartureDto>> DeparturesAsync(List<TransitItinerary> journeys, double lat, double lon, DateTimeOffset now, TimeSpan offset,
        CancellationToken ct)
    {
        var firstRides = journeys.Select(i => i.Legs.FirstOrDefault(l => l.Mode != "WALK")).OfType<TransitLeg>().ToList();
        var all = await AroundAsync(firstRides.Select(l => l.StopId).OfType<string>().FirstOrDefault(), lat, lon, now, ct);

        // The same line in the same direction (the route id when the data has one, else the name and the terminus).
        var towards = firstRides.Select(l => l.RouteKey ?? Key(l.Line, l.Headsign)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return all
            .Where(d => d.Departure >= now.AddMinutes(-1))
            .DistinctBy(d => (d.Line, d.Headsign, d.Scheduled))
            .OrderBy(d => d.Departure)
            .Take(MaxDepartures)
            .Select(d =>
            {
                var at = d.Departure.ToOffset(offset);
                var delay = d.RealTime ? (int)Math.Round((d.Departure - d.Scheduled).TotalMinutes) : (int?)null;
                return new LiveDepartureDto(d.Mode, d.Line, d.Headsign, d.Color, d.Agency, d.Stop, d.Track,
                    at.ToString("HH:mm"), d.Scheduled.ToOffset(offset).ToString("HH:mm"), at, delay, d.RealTime, d.Cancelled,
                    towards.Contains(d.RouteKey ?? Key(d.Line, d.Headsign)));
            })
            .ToList();

        static string Key(string? line, string? headsign) => $"{line?.Trim()}|{headsign?.Trim()}";
    }

    /// <summary>The flight that lands at the destination (last segment of the way out) and when, in airport time.</summary>
    private static (string? Number, DateTimeOffset? At, string? Time) Landing(FlightItemDetails? flight, TimeZoneInfo? zone)
    {
        if (flight?.Outbound is not { } outbound) return (null, null, null);
        var last = outbound.Segments.Count > 0 ? outbound.Segments[^1] : null;
        var number = last is null || string.IsNullOrWhiteSpace(last.FlightNumber) ? null
            : char.IsLetter(last.FlightNumber.Trim()[0]) ? last.FlightNumber.Trim().Replace(" ", "")
            : $"{last.CarrierCode.Trim()}{last.FlightNumber.Trim()}";
        var landing = last?.ArrivalLocal ?? outbound.ArrivalLocal;
        if (landing is not { } local) return (number, null, null);
        var at = new DateTimeOffset(local, zone?.GetUtcOffset(local) ?? TimeSpan.Zero);
        return (number, zone is null ? null : at, local.ToString("yyyy-MM-ddTHH:mm"));
    }
}
