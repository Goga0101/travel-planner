namespace TravelPlanner.Application.Common;

/// <summary>Request budgets and limits for the planning algorithm. See README "Search algorithm and trade-offs".</summary>
public sealed class PlanningOptions
{
    public const string SectionName = "Planning";

    /// <summary>Maximum departure dates evaluated (evenly sampled across the window when exceeded).</summary>
    public int MaxDateCombinations { get; set; } = 7;
    /// <summary>Maximum destinations considered in automatic mode.</summary>
    public int MaxAutoDestinations { get; set; } = 12;
    /// <summary>Hard cap on flight provider calls per search (all providers, destinations and dates).</summary>
    public int MaxFlightSearches { get; set; } = 40;
    /// <summary>Best date combinations per destination that proceed to accommodation search.</summary>
    public int MaxCombosPerDestinationForAccommodation { get; set; } = 2;
    public int MaxFlightOffersPerSearch { get; set; } = 10;
    /// <summary>Offers kept per destination from a whole-window search (all departure days together).</summary>
    public int MaxFlightOffersPerWindow { get; set; } = 60;
    /// <summary>Offers kept for the flights list of a search (all destinations).</summary>
    public int MaxFoundFlights { get; set; } = 300;
    public int MaxFlightsPerCandidate { get; set; } = 1;
    public int MaxAccommodationsPerCandidate { get; set; } = 3;
    public int MaxAccommodationResults { get; set; } = 20;
    public int MaxConcurrentProviderCalls { get; set; } = 4;
    public int ProviderCallTimeoutSeconds { get; set; } = 25;
    public int MaxResults { get; set; } = 5;
    /// <summary>Plans kept per destination when many destinations share the result list.</summary>
    public int MaxPlansPerDestination { get; set; } = 2;
    /// <summary>Plans kept for the whole search; with few destinations each gets up to this many divided by their number.</summary>
    public int MaxPlans { get; set; } = 40;
    /// <summary>Flights kept per travel dates (e.g. a direct and a cheaper one-stop) when a destination has room for many plans.</summary>
    public int MaxFlightsPerDate { get; set; } = 3;
    public int MaxOverBudgetFallbackPlans { get; set; } = 3;

    public RankingWeights Ranking { get; set; } = new();
}

public sealed class RankingWeights
{
    public decimal Cost { get; set; } = 0.40m;
    public decimal Flight { get; set; } = 0.25m;
    public decimal Accommodation { get; set; } = 0.15m;
    public decimal Transfer { get; set; } = 0.10m;
    public decimal BudgetRemaining { get; set; } = 0.10m;
    /// <summary>Score multiplier for plans that are missing a required cost category.</summary>
    public decimal IncompletePenalty { get; set; } = 0.85m;
    /// <summary>A direction longer than this many hours (door to door) loses LongLegPenaltyPerHour points per extra hour.</summary>
    public decimal LongLegHours { get; set; } = 8m;
    public decimal LongLegPenaltyPerHour { get; set; } = 1.5m;
    /// <summary>Past this many hours a direction loses VeryLongLegPenaltyPerHour more points per hour (a 20-hour leg costs 18 + 15 = 33 points).</summary>
    public decimal VeryLongLegHours { get; set; } = 14m;
    public decimal VeryLongLegPenaltyPerHour { get; set; } = 2.5m;
    /// <summary>Points lost per direction that changes airport on the way (e.g. lands at Bergamo, leaves from Malpensa).</summary>
    public decimal AirportChangePenalty { get; set; } = 10m;
}

/// <summary>Optional, operator-configured estimates. All null/0 = disabled (nothing is invented).</summary>
public sealed class BudgetOptions
{
    public const string SectionName = "Budget";

    public string? EstimatesCurrency { get; set; }
    public decimal? DailyFoodPerPerson { get; set; }
    public decimal? DailyLocalTransportPerPerson { get; set; }
    public decimal ContingencyPercent { get; set; }

    /// <summary>Currency of <see cref="CheckedBagFees"/>.</summary>
    public string CheckedBagFeeCurrency { get; set; } = "EUR";
    /// <summary>
    /// Typical online price of one checked bag (about 20-23 kg), per person and direction, by airline IATA code. Used as an
    /// estimate when checked baggage is wanted and the fare does not say a bag is included. Airlines not listed (mostly
    /// full-service carriers whose economy fares usually include a bag) cost <see cref="DefaultCheckedBagFee"/>.
    /// </summary>
    public Dictionary<string, decimal> CheckedBagFees { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["FR"] = 40, ["RK"] = 40, ["W6"] = 40, ["W4"] = 40, ["W9"] = 40, ["5W"] = 40, ["U2"] = 40, ["EC"] = 40, ["DS"] = 40,
        ["PC"] = 35, ["VF"] = 30, ["XQ"] = 30, ["VY"] = 35, ["HV"] = 35, ["TO"] = 35, ["DY"] = 35, ["D8"] = 35, ["EW"] = 35,
        ["G9"] = 35, ["FZ"] = 35, ["J9"] = 35, ["3F"] = 30
    };
    public decimal DefaultCheckedBagFee { get; set; }

    /// <summary>Estimated fee for one checked bag on a flight of <paramref name="carrier"/>, per person (unknown carrier: the default).</summary>
    public decimal CheckedBagFeeFor(string? carrier) =>
        carrier is { Length: > 0 } && CheckedBagFees.TryGetValue(carrier, out var fee) ? fee : DefaultCheckedBagFee;

    public static readonly string[] SupportedCurrencies =
        ["EUR", "USD", "GBP", "CHF", "PLN", "CZK", "HUF", "SEK", "NOK", "DKK", "RON", "TRY", "GEL"];
}

public sealed class OutboundLinkOptions
{
    public const string SectionName = "OutboundLinks";

    /// <summary>Hosts (and their subdomains) that may be shown to users as booking/info links.</summary>
    public List<string> AllowedHosts { get; set; } = [];
}
