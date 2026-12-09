using TravelPlanner.Domain.Enums;

namespace TravelPlanner.Application.Providers;

public sealed record FlightSearchRequest(
    string OriginIata,
    string DestinationIata,
    DateOnly DepartureDate,
    DateOnly ReturnDate,
    int Adults,
    string Currency,
    int? MaxStops,
    bool RequireCheckedBag,
    int MaxResults);

/// <summary>Times are airport-local wall-clock times, as published by airlines.</summary>
public sealed record FlightSegment(
    string CarrierCode,
    string FlightNumber,
    string DepartureAirport,
    string ArrivalAirport,
    DateTime DepartureLocal,
    DateTime? ArrivalLocal,
    TimeSpan? Duration);

public sealed record FlightItinerary(
    string DepartureAirport,
    string ArrivalAirport,
    DateTime DepartureLocal,
    DateTime? ArrivalLocal,
    TimeSpan? Duration,
    int Stops,
    IReadOnlyList<FlightSegment> Segments,
    IReadOnlyList<string>? Via = null,
    IReadOnlyList<string>? Carriers = null)
{
    /// <summary>Connection airports in order (IATA), when the provider reports them without full segment data.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> ViaAirports =>
        Via is { Count: > 0 } ? Via : Segments.Count > 1 ? Segments.Skip(1).Select(s => s.DepartureAirport).ToList() : [];

    /// <summary>
    /// True when the traveller lands at one airport and leaves from another (e.g. Bergamo → Malpensa) somewhere on the way:
    /// a segment that departs from an airport other than the previous one's arrival, or (without segments) more connection
    /// airports than stops, since an airport change adds a code without adding a flight change. Serialized with the details.
    /// </summary>
    public bool AirportChange =>
        Segments.Count > 1
            ? Segments.Zip(Segments.Skip(1)).Any(p => !p.First.ArrivalAirport.Equals(p.Second.DepartureAirport, StringComparison.OrdinalIgnoreCase))
            : Via is { Count: > 0 } && Via.Count > Stops;

    /// <summary>Airlines of this direction: its segments, else the carriers its own ticket(s) reported, else <paramref name="fallback"/>.</summary>
    public IReadOnlyList<string> CarriersOr(string? fallback) =>
        Segments.Count > 0 ? Segments.Select(s => s.CarrierCode).Where(c => !string.IsNullOrWhiteSpace(c)).Distinct().ToList()
        : Carriers is { Count: > 0 } ? Carriers
        : string.IsNullOrWhiteSpace(fallback) ? [] : [fallback];
}

/// <summary>Application-owned, normalized round-trip offer.</summary>
public sealed record FlightOffer
{
    public required string Provider { get; init; }
    /// <summary>Stable signature (carriers, flight numbers, dates) used to re-find the offer on refresh.</summary>
    public required string Signature { get; init; }
    /// <summary>Total for all passengers.</summary>
    public required decimal TotalPrice { get; init; }
    public required string Currency { get; init; }
    public required FlightItinerary Outbound { get; init; }
    public required FlightItinerary Inbound { get; init; }
    public int? IncludedCheckedBags { get; init; }
    public string? BaggageNote { get; init; }
    /// <summary>True when the provider only gives a per-passenger price and the total was multiplied by the passenger count.</summary>
    public bool PriceExtrapolatedFromSinglePassenger { get; init; }
    public string? ValidatingCarrier { get; init; }
    public string? BookingUrl { get; init; }
    public string? SourceNote { get; init; }
    public required VerificationStatus Verification { get; init; }
    public required DateTimeOffset RetrievedAtUtc { get; init; }
    public DateTimeOffset? ExpiresAtUtc { get; init; }
    /// <summary>Separately booked tickets when the offer combines one-way fares (empty for a single ticket).</summary>
    public IReadOnlyList<FlightTicket> Tickets { get; init; } = [];

    public TimeSpan? TotalDuration =>
        Outbound.Duration.HasValue && Inbound.Duration.HasValue ? Outbound.Duration + Inbound.Duration : null;

    public int MaxStops => Math.Max(Outbound.Stops, Inbound.Stops);

    /// <summary>
    /// Risky connection: a change onto a separately booked ticket, or a change of airport on the way (bags and the
    /// connection are the traveller's problem either way).
    /// </summary>
    public bool IsSelfTransfer => IsRiskyConnection(Tickets, Outbound, Inbound);

    public static bool IsRiskyConnection(IReadOnlyList<FlightTicket>? tickets, FlightItinerary? outbound, FlightItinerary? inbound) =>
        (tickets is { Count: > 0 } t && FlightTicket.IsSelfTransfer(t)) || outbound?.AirportChange == true || inbound?.AirportChange == true;
}

/// <summary>One separately booked ticket of a combined offer. Price is for all passengers.</summary>
public sealed record FlightTicket(
    bool IsReturn,
    string From,
    string To,
    DateTime DepartureLocal,
    DateTime? ArrivalLocal,
    int Stops,
    string? Carrier,
    decimal Price,
    string Currency,
    string? BookingUrl)
{
    /// <summary>True when a direction needs more than one ticket, i.e. the traveller changes planes on separate tickets.</summary>
    public static bool IsSelfTransfer(IReadOnlyList<FlightTicket> tickets) =>
        tickets.Count(t => !t.IsReturn) > 1 || tickets.Count(t => t.IsReturn) > 1;
}

public interface IFlightSearchProvider
{
    string Name { get; }
    bool IsDemo { get; }
    Task<ProviderResult<IReadOnlyList<FlightOffer>>> SearchRoundTripAsync(FlightSearchRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Round trips of DurationDays to MaxDurationDays (departure and return day included; 0 = exactly DurationDays) departing
/// on any day from EarliestDeparture whose return is no later than LatestReturn. The trip that spans the whole window
/// (out on EarliestDeparture, back on LatestReturn) is the one asked for, so its offers come first when its length is allowed.
/// </summary>
public sealed record FlightWindowRequest(
    string OriginIata,
    string DestinationIata,
    DateOnly EarliestDeparture,
    DateOnly LatestReturn,
    int DurationDays,
    int Adults,
    string Currency,
    int? MaxStops,
    bool RequireCheckedBag,
    int MaxResults,
    int MaxDurationDays = 0)
{
    /// <summary>Days a trip may last beyond the asked duration (a 5-day request also finds 6- and 7-day trips).</summary>
    public const int FlexDays = 2;

    public int LongestDays => Math.Max(DurationDays, MaxDurationDays);

    /// <summary>The longest trip searched for a requested duration: FlexDays more, within the window and the 30-day cap.</summary>
    public static int LongestFor(int durationDays, DateOnly earliestDeparture, DateOnly latestReturn) =>
        Math.Max(durationDays, Math.Min(Math.Min(durationDays + FlexDays, Domain.ValueObjects.TravelDates.MaximumDurationDays),
            latestReturn.DayNumber - earliestDeparture.DayNumber + 1));

    public bool Fits(DateOnly departure, DateOnly @return)
    {
        var days = @return.DayNumber - departure.DayNumber + 1;
        return departure >= EarliestDeparture && @return <= LatestReturn && days >= DurationDays && days <= LongestDays;
    }

    /// <summary>Out on the first day of the window and back on the last, when that trip has an allowed length.</summary>
    public bool IsExact(DateOnly departure, DateOnly @return) =>
        departure == EarliestDeparture && @return == LatestReturn && Fits(departure, @return);
}

/// <summary>
/// A provider that can price a whole date window in a few calls (e.g. cached fares grouped by month). The planner then
/// evaluates every departure day instead of a sample, which matters for long-haul routes where fares are sparse.
/// </summary>
/// <summary>
/// Combines separate one-way tickets for the window, directly or through a connecting city (a "self-transfer"), the way
/// low-cost travellers book. Each ticket keeps its own booking link.
/// </summary>
public interface ISelfTransferFlightProvider : IFlightSearchProvider
{
    Task<ProviderResult<IReadOnlyList<FlightOffer>>> SearchSelfTransferAsync(FlightWindowRequest request, CancellationToken cancellationToken);
}

public interface IFlightWindowSearchProvider : IFlightSearchProvider
{
    Task<ProviderResult<IReadOnlyList<FlightOffer>>> SearchWindowAsync(FlightWindowRequest request, CancellationToken cancellationToken);
}

/// <summary>The cheapest known one-way fare of a day, per passenger. From/To are airport codes; the time is airport-local.</summary>
public sealed record CalendarFare(
    string From,
    string To,
    DateTime DepartureLocal,
    int Stops,
    string? Airline,
    decimal Price,
    string Currency,
    string? BookingUrl,
    TimeSpan? Duration = null,
    IReadOnlyList<string>? Via = null,
    TimeSpan? DepartureOffset = null);

/// <summary>
/// Cached one-way fares without fixed dates ("when can I fly from A to B?"). Codes may be city or airport codes.
/// </summary>
public interface IFlightCalendarSource
{
    bool IsAvailable { get; }

    /// <summary>True when any fare at all is known between the two places (one cheap probe before pricing month by month).</summary>
    Task<bool> HasFaresAsync(string origin, string destination, string currency, CancellationToken cancellationToken);

    /// <summary>The cheapest fare of each day of the month (yyyy-MM) that has one.</summary>
    Task<IReadOnlyList<CalendarFare>> CheapestByDayAsync(string origin, string destination, string month, string currency, CancellationToken cancellationToken);

    /// <summary>A live search for the dates on the fare site (one way when returnDay is null), for flights the cached fares miss.</summary>
    string? SearchLink(string origin, string destination, DateOnly day, DateOnly? returnDay, int adults);

    /// <summary>
    /// The cheapest known one-way fare per person from the origin to every place it has fares to in the month (yyyy-MM),
    /// keyed by airport and city code. Empty when unknown.
    /// </summary>
    Task<IReadOnlyDictionary<string, decimal>> CheapestDestinationsAsync(string origin, string month, string currency, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, decimal>>(new Dictionary<string, decimal>());

    /// <summary>Every distinct one-way fare leaving on the day, cheapest first.</summary>
    Task<IReadOnlyList<CalendarFare>> FaresOnAsync(string origin, string destination, DateOnly day, string currency, CancellationToken cancellationToken);
}

/// <summary>Maps a provider-specific response into application-owned flight offers.</summary>
public interface IFlightOfferMapper<in TProviderResponse>
{
    IReadOnlyList<FlightOffer> Map(TProviderResponse response, FlightSearchRequest request, DateTimeOffset retrievedAtUtc);
}
