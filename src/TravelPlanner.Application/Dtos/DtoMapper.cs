using System.Text.Json;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Planning;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;

namespace TravelPlanner.Application.Dtos;

public static class DtoMapper
{
    // Catalog names are returned in the request language (CurrentUICulture), falling back to English.
    private static string Lang => T.CurrentLanguage;

    public static AirportDto ToDto(this Airport a) =>
        new(a.Id, a.IataCode, a.NameIn(Lang), a.CityIn(Lang), a.CountryCode, a.Latitude, a.Longitude,
            a.IsDepartureOption, a.OfficialWebsiteUrl, a.CityCode, a.Country, a.Continent);

    public static DestinationRefDto ToRef(this Destination d) => new(d.Id, d.Code, d.CityIn(Lang), d.CountryIn(Lang), d.CountryCode);

    public static DestinationSummaryDto ToSummary(this Destination d) =>
        new(d.Id, d.Code, d.CityIn(Lang), d.CountryIn(Lang), d.CountryCode, d.Region, d.Airports.Select(a => a.IataCode).Order().ToList(), d.Popularity,
            d.DescriptionIn(Lang));

    public static DestinationDetailDto ToDetail(this Destination d, IOutboundLinkPolicy linkPolicy) =>
        new(d.Id, d.Code, d.CityIn(Lang), d.CountryIn(Lang), d.CountryCode, d.Region, d.DescriptionIn(Lang), d.Latitude, d.Longitude, d.IsActive,
            d.Popularity, d.HasTaxiTariff,
            d.Airports.OrderBy(a => a.IataCode).Select(a => a.ToDto() with { OfficialWebsiteUrl = linkPolicy.Sanitize(a.OfficialWebsiteUrl) }).ToList(),
            d.TransportLinks.OrderBy(l => l.Kind).ThenBy(l => l.Name)
                .Select(l => new TransportLinkDto(l.Id, l.Kind, l.NameIn(Lang), linkPolicy.Sanitize(l.Url), l.IsVerified ? l.Phone : null, l.Notes,
                    l.IsVerified, l.VerifiedOn))
                .ToList());

    public static TripSearchDto ToDto(this TripSearch s, IReadOnlyList<Destination> selected, int planCount) =>
        new(s.Id, s.Status, s.IsFinished, s.ProgressPercent, s.ProgressMessage, s.ErrorMessage, s.Warnings, s.DataMode,
            new TripSearchCriteriaDto(s.OriginAirportIata, s.EarliestDeparture, s.LatestReturn, s.DurationDays, s.Nights, s.Travelers,
                s.BudgetAmount, s.BudgetCurrency, s.DestinationMode, selected.Select(d => d.ToRef()).ToList(),
                new TripPreferencesDto(s.Preferences.IncludeCheckedBaggage, s.Preferences.MinAccommodationStars, s.Preferences.MaxFlightDurationHours,
                    s.Preferences.MaxStops, s.Preferences.PreferredDepartureTime, s.Preferences.IncludeDailyExpenseEstimates,
                    s.Preferences.AllowSelfTransfer, s.Preferences.FlightPriority),
                s.Continents),
            planCount, s.CreatedAtUtc, s.StartedAtUtc, s.CompletedAtUtc);

    public static TripPlanSummaryDto ToSummary(this TripPlan p, DateTimeOffset nowUtc, AirportLookup? airports = null)
    {
        var items = p.Items.OrderBy(i => i.SortOrder).ToList();
        var flightItem = items.FirstOrDefault(i => i.Type == PlanItemType.Flight);
        var accItem = items.FirstOrDefault(i => i.Type == PlanItemType.Accommodation);
        var transferItem = items.FirstOrDefault(i => i.Type == PlanItemType.Transfer && i.Direction == TransferDirection.AirportToAccommodation);
        // Texts stored in the search's language, re-rendered when the plan is read in the other one.
        var texts = new StoredPlanTexts(p, airports);

        return new TripPlanSummaryDto(
            p.Id, p.TripSearchId, p.Rank, p.Score, ParseBreakdown(p.ScoreBreakdownJson), p.Destination!.ToRef(),
            p.DepartureDate, p.ReturnDate, p.Nights, p.Travelers, p.Currency, p.BudgetAmount, p.TotalEstimatedCost, p.RemainingBudget,
            p.BudgetFit, p.MissingCostCategories, texts.Active ? p.Warnings.Select(texts.Phrase).ToList() : p.Warnings, p.IsDemo,
            items.Any(i => i.IsExpired(nowUtc)),
            items.Where(i => i.ExpiresAtUtc.HasValue).Select(i => i.ExpiresAtUtc).Min(),
            p.PricesRefreshedAtUtc,
            flightItem is null ? null : FlightSummary(flightItem, p.Currency, airports ?? AirportLookup.Empty),
            accItem is null ? null : AccommodationSummary(accItem, p.Currency, texts),
            transferItem is null ? null : TransferSummary(transferItem, p.Currency, texts),
            items.Where(i => i.Type is PlanItemType.Flight or PlanItemType.Accommodation or PlanItemType.Transfer)
                .Select(i => new SourceVerificationDto(i.Type, i.Direction, ProviderLabel(texts.Item(i).Provider), i.Verification, i.RetrievedAtUtc, i.ExpiresAtUtc, i.IsExpired(nowUtc)))
                .ToList());
    }

    public static TripPlanDetailDto ToDetail(this TripPlan p, DateTimeOffset nowUtc, IOutboundLinkPolicy linkPolicy, AirportLookup? airports = null)
    {
        var items = p.Items.OrderBy(i => i.SortOrder).ToList();
        var breakdown = items.Where(i => i.IncludedInTotal && i.ConvertedPrice.HasValue)
            .GroupBy(i => i.Category)
            .Select(g => new CostBreakdownLineDto(g.Key, g.Sum(i => i.ConvertedPrice!.Value)))
            .ToList();

        var texts = new StoredPlanTexts(p, airports);
        return new TripPlanDetailDto(
            p.ToSummary(nowUtc, airports),
            p.Destination!.ToDetail(linkPolicy),
            breakdown,
            items.Select(i => (Item: i, Texts: texts.Item(i))).Select(x => new PlanItemDto(x.Item.Id, x.Item.Type, x.Item.Direction, x.Item.Category,
                x.Texts.Title, x.Texts.Summary, ProviderLabel(x.Texts.Provider), x.Item.Price, x.Item.Currency,
                x.Item.ConvertedPrice, x.Item.ExchangeRate, x.Item.ExchangeRateSource, x.Item.ExchangeRateAsOfUtc, x.Item.IncludedInTotal, x.Item.IsRequired,
                // Flight links were stored for one passenger in older plans: open them for the whole party.
                linkPolicy.Sanitize(AviasalesLinks.WithPassengers(x.Item.BookingUrl, p.Travelers)), x.Item.RetrievedAtUtc, x.Item.ExpiresAtUtc, x.Item.IsExpired(nowUtc), x.Item.Verification,
                AppJson.ParseElement(AviasalesLinks.WithPassengers(x.Texts.DetailsJson, p.Travelers)!))).ToList());
    }

    private static FlightSummaryDto FlightSummary(TripPlanItem item, string planCurrency, AirportLookup airports)
    {
        var details = Deserialize<FlightItemDetails>(item.DetailsJson);
        return new FlightSummaryDto(ProviderLabel(item.ProviderName), item.ConvertedPrice ?? item.Price, CurrencyOf(item, planCurrency),
            item.Verification, details is null ? null : Leg(details.Outbound, details.ValidatingCarrier, airports),
            details is null ? null : Leg(details.Inbound, details.ValidatingCarrier, airports),
            details?.IncludedCheckedBags, item.BookingUrl is not null,
            details is not null && FlightOffer.IsRiskyConnection(details.Tickets, details.Outbound, details.Inbound));
    }

    /// <summary>
    /// Carriers come from the segments, else from the direction's own ticket(s); only providers without either (older plans)
    /// fall back to the validating carrier.
    /// </summary>
    public static FlightLegSummaryDto Leg(FlightItinerary it, string? validatingCarrier, AirportLookup airports) =>
        new(it.DepartureAirport, it.ArrivalAirport, it.DepartureLocal, it.ArrivalLocal, it.Duration is { } d ? (int)d.TotalMinutes : null,
            it.Stops, it.CarriersOr(validatingCarrier), airports.CityOf(it.DepartureAirport), airports.CityOf(it.ArrivalAirport),
            it.ViaAirports.Select(airports.Stop).ToList(), it.AirportChange);

    public static FoundFlightDto ToDto(this FoundFlight f, Destination destination, AirportLookup airports, int travelers = 1, int index = 0) =>
        new(destination.ToRef(), f.DepartureDate, f.ReturnDate, f.Price, f.Currency, f.OriginalPrice, f.OriginalCurrency, f.WithinBudget,
            ProviderLabel(f.Provider), f.Verification, Leg(f.Outbound, f.Carrier, airports), Leg(f.Inbound, f.Carrier, airports),
            AviasalesLinks.WithPassengers(f.BookingUrl, travelers), f.RetrievedAtUtc, FlightOffer.IsRiskyConnection(f.Tickets, f.Outbound, f.Inbound),
            (f.Tickets ?? []).Select(t => t with { BookingUrl = AviasalesLinks.WithPassengers(t.BookingUrl, travelers) }).ToList(), index);

    private static AccommodationSummaryDto AccommodationSummary(TripPlanItem item, string planCurrency, StoredPlanTexts texts)
    {
        var details = Deserialize<AccommodationItemDetails>(item.DetailsJson);
        var localized = texts.Item(item);
        return new AccommodationSummaryDto(localized.Title, ProviderLabel(localized.Provider), item.ConvertedPrice ?? item.Price, CurrencyOf(item, planCurrency), details?.Stars,
            details?.ReviewScore, details?.Address, item.Verification, item.BookingUrl is not null, details?.CancellationPolicy);
    }

    private static TransferSummaryDto TransferSummary(TripPlanItem item, string planCurrency, StoredPlanTexts texts)
    {
        var details = Deserialize<TransferItemDetails>(texts.Item(item).DetailsJson);
        var selected = details?.Options.FirstOrDefault(o => o.Title == details.SelectedOptionTitle);
        var fastest = details?.Options.Where(o => o.Duration.HasValue && o.Mode != TransferMode.Information).MinBy(o => o.Duration);
        var duration = (selected ?? fastest)?.Duration;
        return new TransferSummaryDto(details?.SelectedOptionTitle ?? fastest?.Title, duration is { } d ? (int)d.TotalMinutes : null,
            item.ConvertedPrice ?? item.Price, CurrencyOf(item, planCurrency), item.Verification);
    }

    /// <summary>The demo provider name is a stable identifier (used for re-pricing); only its display label is localized.</summary>
    private static string ProviderLabel(string provider) =>
        provider == DemoProviderName ? T.Get("status.demoProvider") : provider;

    public const string DemoProviderName = "Demo data (not real)";

    private static string? CurrencyOf(TripPlanItem item, string planCurrency) =>
        item.ConvertedPrice.HasValue ? planCurrency : item.Currency;

    private static T? Deserialize<T>(string json) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(json, AppJson.Options); }
        catch (JsonException) { return null; }
    }

    private static IReadOnlyDictionary<string, decimal> ParseBreakdown(string json) =>
        Deserialize<Dictionary<string, decimal>>(json) ?? new Dictionary<string, decimal>();
}
