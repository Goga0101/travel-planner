using TravelPlanner.Application.Common;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;
using TravelPlanner.Domain.ValueObjects;

namespace TravelPlanner.Application.Planning;

public sealed record PlanningRequest(
    Airport Origin,
    IReadOnlyList<Destination> Destinations,
    DateOnly EarliestDeparture,
    DateOnly LatestReturn,
    int DurationDays,
    int Travelers,
    decimal Budget,
    string Currency,
    TripPreferences Preferences)
{
    /// <summary>
    /// Other airports of the destinations' cities (Sabiha Gökçen next to Istanbul Airport), for flights that land at an
    /// airport the destination does not list. Keyed lookups only; empty when unknown.
    /// </summary>
    public IReadOnlyList<Airport> CityAirports { get; init; } = [];

    /// <summary>Plan this one flight (picked from a search's flights list) instead of searching for flights.</summary>
    public FixedFlight? FixedFlight { get; init; }
}

public sealed record FixedFlight(Guid DestinationId, TravelDates Dates, FlightOffer Offer);

public sealed record PlanningProgress(int Percent, string Message);

public sealed class PlanCandidate
{
    public required Destination Destination { get; init; }
    public required Airport ArrivalAirport { get; init; }
    /// <summary>The airport the return flight leaves from; null = the arrival airport.</summary>
    public Airport? ReturnAirport { get; init; }
    public Airport ReturnDepartureAirport => ReturnAirport ?? ArrivalAirport;
    public required TravelDates Dates { get; init; }
    public required FlightOffer Flight { get; init; }
    public AccommodationOffer? Accommodation { get; init; }
    public List<PlanItemDraft> Drafts { get; init; } = [];
    public BudgetResult Budget { get; set; } = null!;
    public ScoreResult? Score { get; set; }
    public TimeSpan? TransferDuration { get; set; }
    public List<string> Warnings { get; } = [];

    public bool IsDemo => Drafts.Any(d => d.Verification == VerificationStatus.Demo);
}

public sealed record PlanningStats(int DateCombinations, int DestinationsSearched, int FlightSearches, int AccommodationSearches, int TransportSearches);

public sealed record PlanningResult(
    IReadOnlyList<PlanCandidate> Plans,
    bool AnyWithinBudget,
    IReadOnlyList<string> Warnings,
    PlanningStats Stats)
{
    /// <summary>Every flight offer found (cheapest first), for the flights list of the search.</summary>
    public IReadOnlyList<FoundFlight> Flights { get; init; } = [];
}

/// <summary>A flight offer found by a search. Price is in the budget currency; the original price is kept alongside.</summary>
public sealed record FoundFlight(
    Guid DestinationId,
    DateOnly DepartureDate,
    DateOnly ReturnDate,
    decimal Price,
    string Currency,
    decimal OriginalPrice,
    string OriginalCurrency,
    bool WithinBudget,
    string Provider,
    VerificationStatus Verification,
    string? Carrier,
    FlightItinerary Outbound,
    FlightItinerary Inbound,
    string? BookingUrl,
    DateTimeOffset RetrievedAtUtc,
    IReadOnlyList<FlightTicket>? Tickets = null,
    string? Signature = null,
    int? IncludedCheckedBags = null,
    string? BaggageNote = null,
    bool PriceExtrapolatedFromSinglePassenger = false,
    string? SourceNote = null)
{
    /// <summary>The offer again, to plan it on its own (older searches stored no signature: one is made from the flights).</summary>
    public FlightOffer ToOffer() => new()
    {
        Provider = Provider,
        Signature = Signature ?? $"found|{Outbound.DepartureLocal:yyyyMMddHHmm}|{Inbound.DepartureLocal:yyyyMMddHHmm}|{Carrier}|{OriginalPrice}",
        TotalPrice = OriginalPrice,
        Currency = OriginalCurrency,
        Outbound = Outbound,
        Inbound = Inbound,
        IncludedCheckedBags = IncludedCheckedBags,
        BaggageNote = BaggageNote,
        PriceExtrapolatedFromSinglePassenger = PriceExtrapolatedFromSinglePassenger,
        ValidatingCarrier = Carrier,
        BookingUrl = BookingUrl,
        SourceNote = SourceNote,
        Verification = Verification,
        RetrievedAtUtc = RetrievedAtUtc,
        Tickets = Tickets ?? []
    };
}

/// <summary>Thread-safe collection of user-facing warnings; provider failures are aggregated, not repeated.</summary>
internal sealed class WarningCollector
{
    private readonly object _lock = new();
    private readonly List<string> _warnings = [];
    private readonly Dictionary<(string Area, string Provider, ProviderErrorKind Kind), int> _failures = new();

    public void Add(string warning)
    {
        lock (_lock)
        {
            if (!_warnings.Contains(warning)) _warnings.Add(warning);
        }
    }

    public void ProviderFailure(string area, string provider, ProviderErrorKind kind)
    {
        lock (_lock)
        {
            var key = (area, provider, kind);
            _failures[key] = _failures.GetValueOrDefault(key) + 1;
        }
    }

    public IReadOnlyList<string> ToList()
    {
        lock (_lock)
        {
            var failures = _failures.Select(f =>
            {
                var area = T.Get("area." + f.Key.Area);
                return f.Key.Kind switch
                {
                    ProviderErrorKind.NotConfigured => T.Get("provider.notConfigured", area, f.Key.Provider),
                    ProviderErrorKind.RateLimited => T.Get("provider.rateLimited", area, f.Key.Provider, f.Value),
                    ProviderErrorKind.Timeout => T.Get("provider.timeout", area, f.Key.Provider, f.Value),
                    _ => T.Get("provider.failed", area, f.Key.Provider, f.Value, f.Key.Kind)
                };
            });
            return _warnings.Concat(failures).ToList();
        }
    }
}
