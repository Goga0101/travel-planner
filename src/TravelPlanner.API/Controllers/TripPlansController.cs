using MediatR;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using TravelPlanner.API.Infrastructure;
using TravelPlanner.Application.Dtos;
using TravelPlanner.Application.Features.TripPlans;
using TravelPlanner.Application.Planning;

namespace TravelPlanner.API.Controllers;

[ApiController]
[Route(ApiConstants.RoutePrefix + "/trip-plans")]
[Produces("application/json")]
public sealed class TripPlansController(ISender sender) : ControllerBase
{
    /// <summary>Plan details with itemized costs, sources and verification timestamps.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType<TripPlanDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<TripPlanDetailDto> Get(Guid id, CancellationToken cancellationToken) =>
        sender.Send(new GetTripPlanQuery(id), cancellationToken);

    /// <summary>Re-queries the providers for this plan's flight and accommodation and recalculates the budget.</summary>
    [HttpPost("{id:guid}/refresh-prices")]
    [EnableRateLimiting(ApiConstants.RefreshPolicy)]
    [ProducesResponseType<TripPlanDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<TripPlanDetailDto> RefreshPrices(Guid id, CancellationToken cancellationToken) =>
        sender.Send(new RefreshTripPlanPricesCommand(id), cancellationToken);

    /// <summary>Cheaper or quicker flights a day earlier or later at either end (or on the same days) than the plan's.</summary>
    [HttpGet("{id:guid}/flight-alternatives")]
    [EnableRateLimiting(ApiConstants.RefreshPolicy)]
    [ProducesResponseType<FlightAlternativesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<FlightAlternativesDto> GetFlightAlternatives(Guid id, CancellationToken cancellationToken) =>
        sender.Send(new GetFlightAlternativesQuery(id), cancellationToken);

    /// <summary>Chooses an alternative flight: a new plan with that flight and its dates in the same search.</summary>
    [HttpPost("{id:guid}/switch-flight")]
    [EnableRateLimiting(ApiConstants.RefreshPolicy)]
    [ProducesResponseType<SwitchFlightResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict)]
    public async Task<SwitchFlightResponse> SwitchFlight(Guid id, [FromBody] SwitchFlightRequest body, CancellationToken cancellationToken) =>
        new(await sender.Send(new SwitchPlanFlightCommand(id, body.DepartureDate, body.ReturnDate, body.Signature), cancellationToken));

    public sealed record SwitchFlightRequest(DateOnly DepartureDate, DateOnly ReturnDate, string Signature);
    public sealed record SwitchFlightResponse(Guid PlanId);

    /// <summary>Official, allow-listed provider links for booking and transport information.</summary>
    [HttpGet("{id:guid}/outbound-links")]
    [ProducesResponseType<IReadOnlyList<OutboundLinkDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<IReadOnlyList<OutboundLinkDto>> GetOutboundLinks(Guid id, CancellationToken cancellationToken) =>
        sender.Send(new GetOutboundLinksQuery(id), cancellationToken);

    /// <summary>
    /// Hotels near the arrival airport and the city centre, public-transport lines serving the airport and local taxis
    /// (OpenStreetMap snapshot), with Booking.com, Google Maps and Uber links pre-filled from the plan.
    /// </summary>
    [HttpGet("{id:guid}/nearby")]
    [ProducesResponseType<NearbyPlacesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<NearbyPlacesDto> GetNearby(Guid id, [FromQuery] int? rooms, [FromQuery] int? guests, CancellationToken cancellationToken) =>
        sender.Send(new GetNearbyPlacesQuery(id, rooms, guests), cancellationToken);

    /// <summary>
    /// Indicative hotel prices per night for the plan's dates (Booking.com and other agencies, via a price-comparison feed).
    /// 204 when no estimates are available. Never added to the plan total.
    /// </summary>
    [HttpGet("{id:guid}/hotel-prices")]
    [ProducesResponseType<HotelPricesDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HotelPricesDto>> GetHotelPrices(Guid id, [FromQuery] decimal? maxNightly, [FromQuery] int? rooms, [FromQuery] int? guests,
        CancellationToken cancellationToken) =>
        await sender.Send(new GetHotelPricesQuery(id, maxNightly, rooms, guests), cancellationToken) is { } prices ? prices : NoContent();

    /// <summary>
    /// A day-by-day itinerary for the chosen interests (comma separated: culture, museums, food, cafes, bars, nightlife, nature,
    /// shopping, shows) and pace (Relaxed, Normal, Intense), with alternatives per slot and the city's events during the trip.
    /// </summary>
    [HttpGet("{id:guid}/day-plan")]
    [ProducesResponseType<DayPlanDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<DayPlanDto> GetDayPlan(Guid id, [FromQuery] string? interests, [FromQuery] TripPace pace = TripPace.Normal,
        [FromQuery] string? music = null, [FromQuery] double? fromLat = null, [FromQuery] double? fromLon = null,
        CancellationToken cancellationToken = default) =>
        sender.Send(new GetDayPlanQuery(id,
            (interests ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), pace,
            (music ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), fromLat, fromLon), cancellationToken);

    /// <summary>
    /// Public-transport journeys from the arrival airport to the stay (lat/lon of the chosen hotel; the city centre when
    /// omitted) around the landing time, and back before take-off, with taxi/ride-hailing links and the city's ticket guide.
    /// </summary>
    [HttpGet("{id:guid}/route")]
    [ProducesResponseType<StayRouteDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<StayRouteDto> GetRoute(Guid id, [FromQuery] double? lat, [FromQuery] double? lon, [FromQuery] string? name,
        CancellationToken cancellationToken) =>
        sender.Send(new GetStayRouteQuery(id, lat, lon, name), cancellationToken);

    /// <summary>
    /// Right now at the arrival airport: the next departures towards the stay (live times where published), the journeys
    /// leaving now, and the flight's landing time with a live flight-tracker link. Meant to be refreshed every 30 seconds or so.
    /// </summary>
    [HttpGet("{id:guid}/route/live")]
    [ProducesResponseType<LiveStayRouteDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<LiveStayRouteDto> GetLiveRoute(Guid id, [FromQuery] double? lat, [FromQuery] double? lon, [FromQuery] string? name,
        CancellationToken cancellationToken) =>
        sender.Send(new GetLiveStayRouteQuery(id, lat, lon, name), cancellationToken);

    /// <summary>
    /// Recent guest reviews (Tripadvisor) of the hotel picked for this plan, found by its name and position: the last
    /// two weeks, or the latest few when there are none (Recent = false). 204 when no review source is configured.
    /// Each call is a paid Tripadvisor request, so it shares the price-refresh rate limit.
    /// </summary>
    [HttpGet("{id:guid}/hotel-reviews")]
    [EnableRateLimiting(ApiConstants.RefreshPolicy)]
    [ProducesResponseType<HotelReviewsDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<HotelReviewsDto>> GetHotelReviews(
        Guid id, [FromQuery] string name, [FromQuery] double lat, [FromQuery] double lon, CancellationToken cancellationToken) =>
        await sender.Send(new GetHotelReviewsQuery(id, name ?? "", lat, lon, "en"), cancellationToken) is { } reviews ? reviews : NoContent();

    /// <summary>
    /// Hotels around the destination whose name contains the text (full or partial), so a hotel found elsewhere can be
    /// chosen as the stay. Each result has a Booking.com search link for the trip dates.
    /// </summary>
    [HttpGet("{id:guid}/hotel-search")]
    [ProducesResponseType<IReadOnlyList<HotelSearchResultDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<IReadOnlyList<HotelSearchResultDto>> SearchHotels(Guid id, [FromQuery] string q, [FromQuery] int? rooms, [FromQuery] int? guests,
        CancellationToken cancellationToken) =>
        sender.Send(new SearchHotelsQuery(id, q ?? "", rooms, guests), cancellationToken);

    /// <summary>
    /// Public-transport journeys between two stops of a planned day, leaving on the given date and local time (HH:mm),
    /// with the ticket for each ride and map/taxi links.
    /// </summary>
    [HttpGet("{id:guid}/hop")]
    [ProducesResponseType<RouteDirectionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<ValidationProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    public Task<RouteDirectionDto> GetHop(Guid id, [FromQuery] double? fromLat, [FromQuery] double? fromLon, [FromQuery] double? toLat,
        [FromQuery] double? toLon, [FromQuery] DateOnly? date, [FromQuery] TimeOnly? time, [FromQuery] string? fromName = null,
        [FromQuery] string? toName = null, CancellationToken cancellationToken = default) =>
        sender.Send(new GetHopRouteQuery(id, fromLat, fromLon, fromName, toLat, toLon, toName, date, time), cancellationToken);
}
