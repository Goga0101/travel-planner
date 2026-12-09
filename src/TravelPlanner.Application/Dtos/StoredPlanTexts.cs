using System.Text.Json;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Planning;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;

namespace TravelPlanner.Application.Dtos;

/// <summary>
/// Plan texts are generated and stored in the language the search was created in. When a plan is read in the other
/// language, the texts that can be rebuilt from the stored structured details (flight, stay, fee, transfer and estimate
/// lines) are rendered again in the request language, and stored texts that are a fixed phrase are translated. Free texts
/// from providers (hotel names, a provider's failure reason) stay as stored.
/// </summary>
public sealed class StoredPlanTexts
{
    private readonly string? _createdIn;
    private readonly string _language = T.CurrentLanguage;
    private readonly AirportLookup _airports;
    private readonly int _nights;
    private readonly int _travelers;

    public StoredPlanTexts(TripPlan plan, AirportLookup? airports)
    {
        _createdIn = plan.TripSearch?.Language is { } created ? T.Normalize(created) : null;
        _airports = airports ?? AirportLookup.Empty;
        _nights = plan.Nights;
        _travelers = plan.Travelers;
    }

    /// <summary>False when the plan is read in the language it was written in (or that language is unknown).</summary>
    public bool Active => _createdIn is not null && _createdIn != _language;

    public sealed record ItemTexts(string Title, string? Summary, string Provider, string DetailsJson);

    /// <summary>A stored fixed phrase (no placeholders) in the request language; anything else unchanged.</summary>
    public string Phrase(string text) => Active ? Translate(text, _createdIn!) ?? text : text;

    public ItemTexts Item(TripPlanItem item)
    {
        var unchanged = new ItemTexts(item.Title, item.Summary, item.ProviderName, item.DetailsJson);
        if (!Active) return unchanged;
        try
        {
            return item.Type switch
            {
                PlanItemType.Flight => Flight(item, unchanged),
                PlanItemType.Accommodation => Accommodation(item, unchanged),
                PlanItemType.Fee => Fee(item, unchanged),
                PlanItemType.Transfer => Transfer(item, unchanged),
                PlanItemType.DailyExpenseEstimate => Estimate(item, unchanged),
                PlanItemType.BaggageEstimate => Baggage(item, unchanged),
                _ => unchanged with { Title = Phrase(item.Title), Summary = item.Summary is null ? null : Phrase(item.Summary), Provider = Phrase(item.ProviderName) }
            };
        }
        catch (Exception ex) when (ex is JsonException or FormatException or NullReferenceException)
        {
            return unchanged;
        }
    }

    private static ItemTexts Flight(TripPlanItem item, ItemTexts unchanged)
    {
        if (Read<FlightItemDetails>(item.DetailsJson) is not { Outbound: { } o, Inbound: { } i }) return unchanged;
        return unchanged with
        {
            Title = T.Get("flight.title", o.DepartureAirport, o.ArrivalAirport),
            Summary = T.Get("flight.summary", o.DepartureLocal, T.Stops(o.Stops), i.DepartureLocal, T.Stops(i.Stops))
        };
    }

    private ItemTexts Accommodation(TripPlanItem item, ItemTexts unchanged)
    {
        if (Read<AccommodationItemDetails>(item.DetailsJson) is { Name.Length: > 0 } d)
        {
            return unchanged with
            {
                Summary = T.Get("stay.summary", d.Nights, d.CheckIn.ToDateTime(TimeOnly.MinValue), d.CheckOut.ToDateTime(TimeOnly.MinValue)) +
                          (d.Stars.HasValue ? $", {d.Stars:0.#}★" : string.Empty)
            };
        }
        // No offer: a search link on a provider's site, or nothing. The provider's reason was free text and is left out.
        var linked = item.BookingUrl is not null && item.ProviderName != "n/a";
        return unchanged with
        {
            Title = linked ? T.Get("stay.searchLinkTitle", item.ProviderName) : T.Get("stay.unavailableTitle"),
            Summary = Tidy(linked ? T.Get("stay.searchLinkSummary", _nights, "", item.ProviderName) : T.Get("stay.unavailableSummary", _nights, ""))
        };
    }

    private static ItemTexts Fee(TripPlanItem item, ItemTexts unchanged)
    {
        if (Read<FeeItemDetails>(item.DetailsJson) is not { Name: { } name } d) return unchanged;
        return unchanged with
        {
            Title = d.IncludedInPrice ? T.Get("stay.feeIncluded", name) : name,
            Summary = d.PayableAtProperty ? T.Get("stay.payableAtProperty") : null
        };
    }

    private ItemTexts Transfer(TripPlanItem item, ItemTexts unchanged)
    {
        if (Read<TransferItemDetails>(item.DetailsJson) is not { AirportIata: { } iata } d) return unchanged;
        var airport = _airports.Find(iata);
        var oldAirportName = d.AirportName;
        var airportName = airport?.NameIn(_language) ?? oldAirportName;

        // Option texts: the airport's name and fixed phrases are translated; route descriptions from providers stay.
        string Local(string text)
        {
            if (!string.IsNullOrEmpty(oldAirportName) && text.Contains(oldAirportName, StringComparison.Ordinal))
            {
                var info = T.Get("transfer.airportInfoTitle", airportName);
                return text == Translated("transfer.airportInfoTitle", oldAirportName) ? info : text.Replace(oldAirportName, airportName, StringComparison.Ordinal);
            }
            return Phrase(text);
        }

        var options = d.Options.Select(o => o with
        {
            Title = Local(o.Title),
            Provider = Local(o.Provider),
            Notes = o.Notes is null ? null : Local(o.Notes)
        }).ToList();
        var selectedIndex = d.Options.ToList().FindIndex(o => o.Title == d.SelectedOptionTitle);
        var selected = selectedIndex >= 0 ? options[selectedIndex] : null;
        var fastest = options.Where(o => o.Duration.HasValue).OrderBy(o => o.Duration).FirstOrDefault();

        string summary;
        if (selected is not null && selected.CostForTravelers(_travelers) is { } cost)
            summary = T.Get("transfer.summaryCost", selected.Title, cost, selected.CostCurrency) +
                      (selected.Duration.HasValue ? T.Get("transfer.summaryMinutes", (int)selected.Duration.Value.TotalMinutes) : string.Empty);
        else if (fastest is not null)
            summary = T.Get("transfer.summaryNoCost", fastest.Title, (int)fastest.Duration!.Value.TotalMinutes);
        else
            summary = T.Get(options.Count > 0 ? "transfer.seeOfficial" : "transfer.none");

        var label = T.Get(item.Direction == TransferDirection.AirportToAccommodation ? "transfer.toAccommodation" : "transfer.toAirport");
        var details = d with
        {
            AirportName = airportName,
            SelectedOptionTitle = selected?.Title ?? (d.SelectedOptionTitle is null ? null : Local(d.SelectedOptionTitle)),
            Options = options,
            Disclaimer = T.Get("transfer.disclaimer")
        };
        return new ItemTexts(T.Get("transfer.title", label, iata), summary, Local(item.ProviderName), AppJson.Serialize(details));
    }

    private ItemTexts Estimate(TripPlanItem item, ItemTexts unchanged)
    {
        var title = item.Category switch
        {
            CostCategories.Food => T.Get("estimate.food"),
            CostCategories.LocalTransport => T.Get("estimate.localTransport"),
            _ => Phrase(item.Title)
        };
        var d = Read<EstimateItemDetails>(item.DetailsJson);
        var summary = d is { UnitAmount: { } unit, Days: { } days, Travelers: { } travelers }
            ? T.Get("estimate.dailySummary", unit, item.Currency, days, travelers)
            : item.Summary;
        var details = d is null ? item.DetailsJson : AppJson.Serialize(d with { Basis = Phrase(d.Basis) });
        return new ItemTexts(title, summary, Phrase(item.ProviderName), details);
    }

    /// <summary>The checked-bag estimate: fee per person and passengers come from the details, the airlines from the stored summary.</summary>
    private ItemTexts Baggage(TripPlanItem item, ItemTexts unchanged)
    {
        var d = Read<EstimateItemDetails>(item.DetailsJson);
        if (d is not { UnitAmount: { } perPerson, Travelers: { } passengers }) return unchanged with { Title = T.Get("baggage.title") };
        var airlines = item.Summary is null ? null : System.Text.RegularExpressions.Regex.Match(item.Summary, @"\(([A-Z0-9]{2}(?:, [A-Z0-9]{2})*)\)");
        var suffix = airlines is { Success: true } ? $" ({airlines.Groups[1].Value})" : "";
        return new ItemTexts(T.Get("baggage.title"), T.Get("baggage.summary", perPerson, item.Currency, passengers, suffix),
            T.Get("estimate.provider"), AppJson.Serialize(d with { Basis = T.Get("baggage.basis") }));
    }

    /// <summary>A fixed phrase of <paramref name="from"/>'s table, in the current language; null when the text is not one.</summary>
    internal static string? Translate(string text, string from)
    {
        var map = Normalize(from) == T.Georgian ? FromKa.Value : FromEn.Value;
        return map.TryGetValue(text, out var key) ? T.Get(key) : null;
    }

    private string Translated(string key, params object?[] args)
    {
        using var _ = T.Use(_createdIn!);
        return T.Get(key, args);
    }

    private static string Normalize(string language) => T.Normalize(language);

    private static readonly Lazy<Dictionary<string, string>> FromEn = new(() => Reverse(T.En));
    private static readonly Lazy<Dictionary<string, string>> FromKa = new(() => Reverse(T.Ka));

    private static Dictionary<string, string> Reverse(Dictionary<string, string> table) =>
        table.Where(kv => !kv.Value.Contains('{'))
            .GroupBy(kv => kv.Value, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Key, StringComparer.Ordinal);

    /// <summary>Drops the gap a left-out part leaves ("3 nights needed.  Prices…").</summary>
    private static string Tidy(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\s{2,}", " ").Trim();

    private static TDetails? Read<TDetails>(string json) where TDetails : class
    {
        try { return JsonSerializer.Deserialize<TDetails>(json, AppJson.Options); }
        catch (JsonException) { return null; }
    }
}
