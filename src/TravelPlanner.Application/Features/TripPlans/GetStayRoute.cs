using System.Globalization;
using System.Text.Json;
using FluentValidation;
using MediatR;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Planning;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Enums;

namespace TravelPlanner.Application.Features.TripPlans;

/// <summary>
/// Ways from the arrival airport to the place the visitor will stay (the city centre when none is chosen) and back,
/// with the city's ticket guide.
/// </summary>
public sealed record GetStayRouteQuery(Guid PlanId, double? Latitude, double? Longitude, string? Name) : IRequest<StayRouteDto>;

/// <summary>
/// Public transport between two stops of a planned day (the hotel, a café, a sight…), leaving at Date + Time local time,
/// with the ticket for each ride. Both points, the date and the time are required (null = missing from the request).
/// </summary>
public sealed record GetHopRouteQuery(
    Guid PlanId, double? FromLatitude, double? FromLongitude, string? FromName, double? ToLatitude, double? ToLongitude, string? ToName,
    DateOnly? Date, TimeOnly? Time) : IRequest<RouteDirectionDto>;

/// <summary>How to pay for one ride: the matching guide option (or the city's normal ticket), and whether it can be bought online.</summary>
public sealed record LegTicketDto(string? Name, decimal? Price, string? Currency, bool? BuyOnline, string? BuyUrl, string? Note, string? InfoUrl, bool CityTicket);

public sealed record TransitLegDto(
    string Mode, string? Line, string? Headsign, string From, string To, string DepartureTime, string ArrivalTime, int DurationMinutes,
    string? Agency, int? Stops, string? Color, LegTicketDto? Ticket = null, LegPath? Path = null, bool WaitsForMorning = false,
    bool RealTime = false, int? DelayMinutes = null, string? Track = null);

/// <summary>Estimated: built from the lines OpenStreetMap lists at nearby stops (no published timetable); times are rough.</summary>
public sealed record TransitItineraryDto(int DurationMinutes, int Transfers, string DepartureTime, string ArrivalTime, IReadOnlyList<TransitLegDto> Legs,
    bool Estimated = false, DateTimeOffset? DepartureAt = null);

public sealed record RouteDirectionDto(
    string FromName, string ToName, DateOnly TimetableDate, bool OnTravelDate, string WishedTime,
    IReadOnlyList<TransitItineraryDto> Itineraries, string? GoogleTransitUrl, string? GoogleDriveUrl, string? UberUrl,
    LegTicketDto? CityTicket = null);

public sealed record GuideOptionDto(
    string Mode, string Name, string? From, string? To, string? Ticket, decimal? Price, string? Currency, string? WhereToBuy, string? Payment,
    string? Duration, string? Frequency, string? Url, bool? BuyOnline = null, string? BuyUrl = null, string? BuyNote = null);

public sealed record GuideFareDto(string? Name, decimal? Price, string? Currency);

public sealed record TransitGuideDto(
    string Airport, IReadOnlyList<GuideOptionDto> Options, GuideFareDto? CityTicket, GuideFareDto? DayPass, bool? Contactless,
    IReadOnlyList<TransitGuideApp> Apps, IReadOnlyList<string> Tips, IReadOnlyList<string> Sources, string? CheckedOn,
    bool? CityBuyOnline = null, string? CityBuyUrl = null, string? CityBuyNote = null);

/// <summary>ToStay/ToAirport are null when the airport is unknown; RouterName is null when no journey planner is available.</summary>
public sealed record StayRouteDto(
    string? AirportCode, string? AirportName, string StayName, bool StayIsCentre,
    RouteDirectionDto? ToStay, RouteDirectionDto? ToAirport, TransitGuideDto? Guide, string? RouterName);

public sealed class GetStayRouteValidator : AbstractValidator<GetStayRouteQuery>
{
    public GetStayRouteValidator()
    {
        RuleFor(x => x.Latitude).InclusiveBetween(-90, 90).When(x => x.Latitude.HasValue);
        RuleFor(x => x.Longitude).InclusiveBetween(-180, 180).When(x => x.Longitude.HasValue);
        RuleFor(x => x).Must(x => x.Latitude.HasValue == x.Longitude.HasValue).WithMessage("Latitude and longitude go together.");
        RuleFor(x => x.Name).MaximumLength(200);
    }
}

public sealed class GetHopRouteValidator : AbstractValidator<GetHopRouteQuery>
{
    public GetHopRouteValidator()
    {
        // Missing coordinates (or 0,0 – what an unset number binds to) would route from the Gulf of Guinea.
        RuleFor(x => x.FromLatitude).NotNull().WithMessage(_ => T.Get("val.hopPoint")).InclusiveBetween(-90, 90);
        RuleFor(x => x.ToLatitude).NotNull().WithMessage(_ => T.Get("val.hopPoint")).InclusiveBetween(-90, 90);
        RuleFor(x => x.FromLongitude).NotNull().WithMessage(_ => T.Get("val.hopPoint")).InclusiveBetween(-180, 180);
        RuleFor(x => x.ToLongitude).NotNull().WithMessage(_ => T.Get("val.hopPoint")).InclusiveBetween(-180, 180);
        RuleFor(x => x).Must(x => !(x.FromLatitude == 0 && x.FromLongitude == 0) && !(x.ToLatitude == 0 && x.ToLongitude == 0))
            .WithName("coordinates").WithMessage(_ => T.Get("val.hopPoint"));
        RuleFor(x => x.Date).NotNull().WithMessage(_ => T.Get("val.hopWhen"));
        RuleFor(x => x.Time).NotNull().WithMessage(_ => T.Get("val.hopWhen"));
        RuleFor(x => x.FromName).MaximumLength(200);
        RuleFor(x => x.ToName).MaximumLength(200);
    }
}

public sealed class GetStayRouteHandler(
    IApplicationDbContext db,
    ITransitRouter router,
    ITransitGuideSource guides,
    IWorldPlaces world,
    IOutboundLinkPolicy linkPolicy,
    ITransitStopSource stops,
    ISender sender) : IRequestHandler<GetStayRouteQuery, StayRouteDto>, IRequestHandler<GetHopRouteQuery, RouteDirectionDto>
{
    /// <summary>From this distance a trip is between towns (minibuses and coaches), not inside one.</summary>
    private const int IntercityMeters = 15_000;

    /// <summary>Time to leave the airport after landing (passport control, bags), and to reach it before take-off.</summary>
    private static readonly TimeSpan AfterLanding = TimeSpan.FromMinutes(50);
    private static readonly TimeSpan BeforeTakeOff = TimeSpan.FromHours(3);

    public async Task<StayRouteDto> Handle(GetStayRouteQuery request, CancellationToken cancellationToken)
    {
        var plan = await TripPlanLoader.LoadAsync(db, request.PlanId, tracking: false, cancellationToken)
                   ?? throw new NotFoundException("resource.tripPlan", request.PlanId);
        var destination = plan.Destination!;
        var language = T.CurrentLanguage;
        var airports = await PlanAirports.ResolveAsync(db, plan, cancellationToken);
        var airport = airports.Arrival;
        var returnAirport = airports.Return ?? airport;
        var stayIsCentre = request.Latitude is null;
        var (stayLat, stayLon) = stayIsCentre ? (destination.Latitude, destination.Longitude) : (request.Latitude!.Value, request.Longitude!.Value);
        var stayName = stayIsCentre ? T.Get("route.cityCentre", destination.CityIn(language)) : request.Name?.Trim() is { Length: > 0 } n ? n : T.Get("route.yourStay");

        var flight = PlanAirports.FlightOf(plan);

        var zone = TimeZoneFor(world, airport?.IataCode ?? destination.Code);
        RouteDirectionDto? toStay = null, toAirport = null;
        if (airport is not null && returnAirport is not null)
        {
            var arrive = (flight?.Outbound.ArrivalLocal ?? plan.DepartureDate.ToDateTime(new TimeOnly(12, 0))).Add(AfterLanding);
            var leave = (flight?.Inbound.DepartureLocal ?? plan.ReturnDate.ToDateTime(new TimeOnly(15, 0))).Subtract(BeforeTakeOff);
            // One after the other: out of town both may plan through the database, which serves one query at a time per request.
            // Back to the airport the return flight leaves from, which may not be the one the trip arrived at.
            toStay = await DirectionAsync(airport.NameIn(language), airport.Latitude, airport.Longitude, stayName, stayLat, stayLon, arrive, zone, cancellationToken);
            toAirport = await DirectionAsync(stayName, stayLat, stayLon, returnAirport.NameIn(language), returnAirport.Latitude, returnAirport.Longitude, leave,
                TimeZoneFor(world, returnAirport.IataCode) ?? zone, cancellationToken);
        }

        var guide = guides.Get(destination.Code);
        if (guide is not null)
        {
            toStay = WithTickets(toStay, guide, language);
            toAirport = WithTickets(toAirport, guide, language);
        }
        return new StayRouteDto(airport?.IataCode, airport?.NameIn(language), stayName, stayIsCentre, toStay, toAirport,
            Guide(guide, language), router.IsConfigured ? router.Name : null);
    }

    public async Task<RouteDirectionDto> Handle(GetHopRouteQuery request, CancellationToken cancellationToken)
    {
        var plan = await TripPlanLoader.LoadAsync(db, request.PlanId, tracking: false, cancellationToken)
                   ?? throw new NotFoundException("resource.tripPlan", request.PlanId);
        var destination = plan.Destination!;
        var airport = (await PlanAirports.ResolveAsync(db, plan, cancellationToken)).Arrival;
        var zone = TimeZoneFor(world, airport?.IataCode ?? destination.Code);
        var direction = await DirectionAsync(Label(request.FromName), request.FromLatitude!.Value, request.FromLongitude!.Value,
            Label(request.ToName), request.ToLatitude!.Value, request.ToLongitude!.Value, request.Date!.Value.ToDateTime(request.Time!.Value), zone,
            cancellationToken);
        if (guides.Get(destination.Code) is not { } guide) return direction;
        // The city's normal ticket also helps when no timetable is known (the visitor follows the map link).
        var cityTicket = TicketFor(new TransitLegDto("BUS", null, null, "", "", "", "", 0, null, null, null), guide, T.CurrentLanguage);
        return WithTickets(direction, guide, T.CurrentLanguage)! with { CityTicket = cityTicket };

        static string Label(string? name) => name?.Trim() is { Length: > 0 } n ? n : "—";
    }

    private static RouteDirectionDto? WithTickets(RouteDirectionDto? direction, TransitGuide guide, string language) =>
        direction is null
            ? null
            : direction with
            {
                Itineraries = direction.Itineraries.Select(i => i with
                {
                    Legs = i.Legs.Select(l => l.Mode == "WALK" ? l : l with { Ticket = TicketFor(l, guide, language) }).ToList()
                }).ToList()
            };

    /// <summary>
    /// The guide option for a ride: same line code first, then the operator named in the timetable, then an airport option of the
    /// same kind of transport; otherwise the city's normal ticket (metro, bus and tram rides inside the city).
    /// </summary>
    public static LegTicketDto? TicketFor(TransitLegDto leg, TransitGuide guide, string language)
    {
        static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        static bool Contains(string? text, string? part) => text is not null && part is { Length: >= 2 } && text.Contains(part, StringComparison.OrdinalIgnoreCase);

        var option = guide.Options.FirstOrDefault(o => leg.Line is not null && (o.Lines ?? []).Any(line => Same(line, leg.Line)))
                     // Same operator only counts when the option is not tied to other lines (TMB's airport ticket is L9 Sud only, not L1).
                     ?? guide.Options.FirstOrDefault(o => (o.Operators ?? []).Any(op => Contains(leg.Agency, op) || Contains(op, leg.Agency)) &&
                                                          (o.Lines is not { Count: > 0 } || leg.Line is null))
                     ?? guide.Options.FirstOrDefault(o => leg.Line is not null && Contains(o.Name, leg.Line) && leg.Line.Length >= 2 && KindOf(leg.Mode) == KindOf(o.Mode));
        if (option is not null)
        {
            var buyUrl = NearbyLinks.CuratedHttps(option.BuyUrl);
            return new LegTicketDto(option.Ticket?.In(language) ?? option.Name, option.Price, option.Currency, option.BuyOnline, buyUrl,
                option.BuyNote?.In(language) ?? option.WhereToBuy?.In(language), NearbyLinks.CuratedHttps(option.Url), false);
        }
        if (KindOf(leg.Mode) is "metro" or "bus" or "tram")
        {
            var city = guide.CityTicket;
            return new LegTicketDto(city?.Name?.In(language), city?.Price, city?.Currency, guide.CityBuyOnline, NearbyLinks.CuratedHttps(guide.CityBuyUrl),
                guide.CityBuyNote?.In(language), null, true);
        }
        return null;
    }

    private static string KindOf(string mode) => mode.ToUpperInvariant() switch
    {
        "SUBWAY" or "METRO" => "metro",
        "BUS" or "COACH" or "EXPRESS_BUS" => "bus",
        "TRAM" => "tram",
        "FERRY" => "ferry",
        _ => "train"
    };

    private async Task<RouteDirectionDto> DirectionAsync(string fromName, double fromLat, double fromLon, string toName, double toLat, double toLon,
        DateTime wished, TimeZoneInfo? zone, CancellationToken ct)
    {
        var offset = zone?.GetUtcOffset(wished) ?? TimeSpan.Zero;
        var itineraries = zone is null || !router.IsConfigured
            ? []
            : await router.PlanAsync(new TransitRouteQuery(fromLat, fromLon, toLat, toLon, wished, offset), ct);
        var timetableDate = itineraries.Count > 0 ? DateOnly.FromDateTime(itineraries[0].DepartureLocal) : DateOnly.FromDateTime(wished);
        // No timetable here: fall back to the lines that call near both ends (OpenStreetMap).
        var options = itineraries.Count > 0
            ? itineraries.Select(ToDto).ToList()
            : await Features.Transit.StopLineRoutes.FindAsync(stops, fromLat, fromLon, fromName, toLat, toLon, toName, wished, ct);
        // The metro where the open timetable misses it (Tbilisi has only one direction of each line).
        options = Features.Transit.CityMetros.WithMetro(options, fromLat, fromLon, fromName, toLat, toLon, toName, wished, T.CurrentLanguage);
        // Out of town (an airport-less town such as Sighnaghi, 80 km from Tbilisi airport): the intercity journey the live page
        // builds — city transport to the bus station, the minibus, and on to the destination.
        if (options.Count == 0 && NearbyLinks.DistanceMeters(fromLat, fromLon, toLat, toLon) >= IntercityMeters)
        {
            var journey = await sender.Send(new Features.Transit.PlanJourneyQuery(fromLat, fromLon, fromName, toLat, toLon, toName, wished), ct);
            options = journey.Direction.Itineraries.ToList();
        }
        return new RouteDirectionDto(fromName, toName, timetableDate, timetableDate == DateOnly.FromDateTime(wished),
            wished.ToString("HH:mm", CultureInfo.InvariantCulture),
            options,
            linkPolicy.Sanitize(NearbyLinks.TransitDirections(fromLat, fromLon, toLat, toLon)),
            linkPolicy.Sanitize(NearbyLinks.TransitDirections(fromLat, fromLon, toLat, toLon).Replace("travelmode=transit", "travelmode=driving")),
            linkPolicy.Sanitize(NearbyLinks.Uber(fromLat, fromLon, fromName, toLat, toLon, toName)));
    }

    internal static TransitItineraryDto ToDto(TransitItinerary i) =>
        new(i.DurationMinutes, i.Transfers, Hm(i.DepartureLocal), Hm(i.ArrivalLocal),
            i.Legs.Select(l => new TransitLegDto(l.Mode, l.Line, l.Headsign, l.From, l.To, Hm(l.DepartureLocal), Hm(l.ArrivalLocal),
                l.DurationMinutes, l.Agency, l.Stops, l.Color, Path: l.Path, RealTime: l.RealTime, DelayMinutes: l.DelayMinutes, Track: l.Track)).ToList());

    internal static string Hm(DateTime t) => t.ToString("HH:mm", CultureInfo.InvariantCulture);

    internal static TimeZoneInfo? TimeZoneFor(IWorldPlaces world, string code)
    {
        var id = world.FindCity(code)?.TimeZone;
        if (id is null) return null;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { return null; }
    }

    private static TransitGuideDto? Guide(TransitGuide? g, string lang) =>
        g is null
            ? null
            : new TransitGuideDto(g.Airport,
                g.Options.Select(o => new GuideOptionDto(o.Mode, o.Name, o.From, o.To, o.Ticket?.In(lang), o.Price, o.Currency, o.WhereToBuy?.In(lang),
                    o.Payment?.In(lang), o.Duration?.In(lang), o.Frequency?.In(lang), NearbyLinks.CuratedHttps(o.Url),
                    o.BuyOnline, NearbyLinks.CuratedHttps(o.BuyUrl), o.BuyNote?.In(lang))).ToList(),
                Fare(g.CityTicket, lang), Fare(g.DayPass, lang), g.Contactless,
                g.Apps.Where(a => !string.IsNullOrWhiteSpace(a.Name)).Select(a => a with { Url = NearbyLinks.CuratedHttps(a.Url) }).ToList(),
                g.Tips.Select(t => t.In(lang)).OfType<string>().ToList(),
                g.Sources.Select(NearbyLinks.CuratedHttps).OfType<string>().ToList(),
                g.CheckedOn, g.CityBuyOnline, NearbyLinks.CuratedHttps(g.CityBuyUrl), g.CityBuyNote?.In(lang));

    private static GuideFareDto? Fare(TransitGuideFare? f, string lang) =>
        f is null || (f.Price is null && f.Name?.In(lang) is null) ? null : new GuideFareDto(f.Name?.In(lang), f.Price, f.Currency);
}
