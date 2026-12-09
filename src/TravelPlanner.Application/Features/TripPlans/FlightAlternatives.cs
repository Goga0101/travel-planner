using System.Text.Json;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Dtos;
using TravelPlanner.Application.Planning;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;
using TravelPlanner.Domain.ValueObjects;

namespace TravelPlanner.Application.Features.TripPlans;

/// <summary>
/// Better flights for a plan a day earlier or later at either end (or on the same days): cheaper or quicker than the
/// plan's flight. Each can be chosen with <see cref="SwitchPlanFlightCommand"/>.
/// </summary>
public sealed record GetFlightAlternativesQuery(Guid PlanId) : IRequest<FlightAlternativesDto>;

/// <param name="CurrentDurationMinutes">Flight time of the plan's flight, out and back together (null when unknown).</param>
public sealed record FlightAlternativesDto(decimal? CurrentPrice, string Currency, int? CurrentDurationMinutes, IReadOnlyList<FlightAlternativeDto> Alternatives);

/// <param name="Signature">Identifies the offer for <see cref="SwitchPlanFlightCommand"/>.</param>
/// <param name="PriceDifference">Price minus the plan's flight price (negative = cheaper).</param>
/// <param name="DurationDifferenceMinutes">Flight time minus the plan's (negative = quicker).</param>
/// <param name="NightsChange">Hotel nights with this flight minus the plan's (e.g. +1 = one more night to pay for).</param>
public sealed record FlightAlternativeDto(
    DateOnly DepartureDate,
    DateOnly ReturnDate,
    string Signature,
    decimal Price,
    string Currency,
    decimal? PriceDifference,
    int? DurationMinutes,
    int? DurationDifferenceMinutes,
    bool Cheaper,
    bool Faster,
    bool SelfTransfer,
    FlightLegSummaryDto Outbound,
    FlightLegSummaryDto Inbound,
    int NightsChange);

/// <summary>Chooses one of the alternatives: a new plan in the same search with that flight (and its dates), returned by id.</summary>
public sealed record SwitchPlanFlightCommand(Guid PlanId, DateOnly DepartureDate, DateOnly ReturnDate, string Signature) : IRequest<Guid>;

/// <summary>Prices the days around a plan's dates with the search's own preferences.</summary>
public static class FlightAlternativeFinder
{
    /// <summary>A day earlier or later at either end.</summary>
    public const int ShiftDays = 1;
    private const int MaxOffers = 400;

    /// <summary>
    /// Days searched around a plan: a day earlier or later at either end (never today or before), for trips of the search's
    /// allowed length (DurationDays to DurationDays + FlexDays). A plan outside that range (made before it applied) keeps
    /// the plain ±1-day range. Null when no trip fits.
    /// </summary>
    public static (DateOnly Earliest, DateOnly Latest, int ShortestDays, int LongestDays)? Window(DateOnly departure, DateOnly @return,
        int searchDurationDays, DateOnly today)
    {
        var earliest = departure.AddDays(-ShiftDays);
        if (earliest <= today) earliest = today.AddDays(1);
        var latest = @return.AddDays(ShiftDays);
        var windowDays = latest.DayNumber - earliest.DayNumber + 1;
        var planDays = @return.DayNumber - departure.DayNumber + 1;
        var allowedShortest = Math.Max(TravelDates.MinimumDurationDays, searchDurationDays);
        var allowedLongest = Math.Min(TravelDates.MaximumDurationDays, searchDurationDays + FlightWindowRequest.FlexDays);
        var shortest = Math.Max(allowedShortest, planDays - 2 * ShiftDays);
        var longest = Math.Min(Math.Min(allowedLongest, windowDays), planDays + 2 * ShiftDays);
        if (longest < shortest && (planDays < allowedShortest || planDays > allowedLongest))
        {
            shortest = Math.Max(TravelDates.MinimumDurationDays, planDays - 2 * ShiftDays);
            longest = Math.Min(Math.Min(TravelDates.MaximumDurationDays, windowDays), planDays + 2 * ShiftDays);
        }
        return longest < shortest ? null : (earliest, latest, shortest, longest);
    }

    public static async Task<List<(FlightOffer Offer, decimal Price)>> FindAsync(TripPlan plan, IEnumerable<IFlightSearchProvider> providers,
        CurrencyConversionContext conversion, DateTimeOffset now, TimeSpan timeout, CancellationToken ct)
    {
        var search = plan.TripSearch!;
        var prefs = search.Preferences;
        if (Window(plan.DepartureDate, plan.ReturnDate, search.DurationDays, DateOnly.FromDateTime(now.UtcDateTime)) is not { } range) return [];

        var destination = TripPlanningEngine.PrimaryAirport(plan.Destination!).IataCode;
        var window = new FlightWindowRequest(search.OriginAirportIata, destination, range.Earliest, range.Latest, range.ShortestDays, plan.Travelers,
            plan.Currency, prefs.MaxStops, prefs.IncludeCheckedBaggage, MaxOffers, range.LongestDays);

        var calls = new List<Task<ProviderResult<IReadOnlyList<FlightOffer>>>>();
        foreach (var provider in providers)
        {
            if (provider is IFlightWindowSearchProvider windowProvider)
                calls.Add(WithTimeoutAsync(token => windowProvider.SearchWindowAsync(window, token), provider.Name, timeout, ct));
            if (prefs.AllowSelfTransfer && prefs.MaxStops != 0 && provider is ISelfTransferFlightProvider selfTransfer)
                calls.Add(WithTimeoutAsync(token => selfTransfer.SearchSelfTransferAsync(window, token), provider.Name, timeout, ct));
        }
        var offers = (await Task.WhenAll(calls)).Where(r => r.Succeeded).SelectMany(r => r.Data!).ToList();
        await conversion.EnsureAsync(offers.Select(o => o.Currency), ct);

        return FlightFilter.Apply(offers, prefs, now)
            .Where(o =>
            {
                var departure = DateOnly.FromDateTime(o.Outbound.DepartureLocal);
                var back = DateOnly.FromDateTime(o.Inbound.DepartureLocal);
                return Math.Abs(departure.DayNumber - plan.DepartureDate.DayNumber) <= ShiftDays &&
                       Math.Abs(back.DayNumber - plan.ReturnDate.DayNumber) <= ShiftDays && back > departure;
            })
            .Select(o => (Offer: o, Price: conversion.TryConvert(o.TotalPrice, o.Currency, out var p) ? p : (decimal?)null))
            .Where(x => x.Price.HasValue)
            .Select(x => (x.Offer, Math.Round(x.Price!.Value, 2)))
            .DistinctBy(x => x.Offer.Signature)
            .ToList();
    }

    /// <summary>A provider call that gives up after <paramref name="timeout"/> (a failure, like any other, rather than an error).</summary>
    public static async Task<ProviderResult<IReadOnlyList<FlightOffer>>> WithTimeoutAsync(
        Func<CancellationToken, Task<ProviderResult<IReadOnlyList<FlightOffer>>>> call, string provider, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return await call(cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ProviderResult<IReadOnlyList<FlightOffer>>.Failure(provider, ProviderErrorKind.Timeout, "The provider did not respond in time.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ProviderResult<IReadOnlyList<FlightOffer>>.Failure(provider, ProviderErrorKind.Unavailable, "The provider request failed.");
        }
    }

    public static TimeSpan TimeoutOf(PlanningOptions options) => TimeSpan.FromSeconds(Math.Max(1, options.ProviderCallTimeoutSeconds));

    /// <summary>Hotel nights a flight of these dates needs (check-in the day it lands, check-out the day the return leaves).</summary>
    public static int StayNights(DateOnly departure, DateOnly @return, FlightItinerary? outbound, FlightItinerary? inbound) =>
        StayDates.For(new TravelDates(departure, @return), outbound, inbound).Nights;

    /// <summary>
    /// The plan's flight price in the plan currency: the converted price, else the provider price when it is already in that
    /// currency or can be converted now. Null when unknown (never a price in another currency).
    /// </summary>
    public static async Task<decimal?> PriceInPlanCurrencyAsync(TripPlanItem? item, string planCurrency, CurrencyConversionContext conversion, CancellationToken ct)
    {
        if (item?.ConvertedPrice is { } converted) return converted;
        if (item?.Price is not { } price || string.IsNullOrWhiteSpace(item.Currency)) return null;
        await conversion.EnsureAsync([item.Currency], ct);
        return conversion.TryConvert(price, item.Currency, out var p) ? p : null;
    }

    public static int? Minutes(FlightItinerary outbound, FlightItinerary inbound) =>
        outbound.Duration is { } a && inbound.Duration is { } b ? (int)(a + b).TotalMinutes : null;

    public static FlightItemDetails? CurrentFlight(TripPlan plan, out TripPlanItem? item)
    {
        item = plan.Items.FirstOrDefault(i => i.Type == PlanItemType.Flight);
        if (item is null) return null;
        try { return JsonSerializer.Deserialize<FlightItemDetails>(item.DetailsJson, AppJson.Options); }
        catch (JsonException) { return null; }
    }
}

public sealed class GetFlightAlternativesHandler(
    IApplicationDbContext db,
    IEnumerable<IFlightSearchProvider> flightProviders,
    IExchangeRateProvider exchangeRateProvider,
    IOptions<PlanningOptions> planningOptions,
    TimeProvider timeProvider) : IRequestHandler<GetFlightAlternativesQuery, FlightAlternativesDto>
{
    /// <summary>Minutes a flight must save to count as quicker.</summary>
    private const int MinMinutesSaved = 30;
    private const decimal MinSaving = 1m;
    private const int MaxAlternatives = 12;

    public async Task<FlightAlternativesDto> Handle(GetFlightAlternativesQuery request, CancellationToken cancellationToken)
    {
        var plan = await TripPlanLoader.LoadAsync(db, request.PlanId, tracking: false, cancellationToken)
                   ?? throw new NotFoundException("resource.tripPlan", request.PlanId);
        var now = timeProvider.GetUtcNow();
        var details = FlightAlternativeFinder.CurrentFlight(plan, out var item);
        var conversion = new CurrencyConversionContext(exchangeRateProvider, plan.Currency);
        var currentPrice = await FlightAlternativeFinder.PriceInPlanCurrencyAsync(item, plan.Currency, conversion, cancellationToken);
        var currentMinutes = details is null ? null : FlightAlternativeFinder.Minutes(details.Outbound, details.Inbound);
        var currentNights = FlightAlternativeFinder.StayNights(plan.DepartureDate, plan.ReturnDate, details?.Outbound, details?.Inbound);
        var currentSignature = item?.ProviderOfferId;

        var found = await FlightAlternativeFinder.FindAsync(plan, flightProviders, conversion, now,
            FlightAlternativeFinder.TimeoutOf(planningOptions.Value), cancellationToken);

        var candidates = found
            .Where(x => x.Offer.Signature != currentSignature)
            .Select(x =>
            {
                var minutes = FlightAlternativeFinder.Minutes(x.Offer.Outbound, x.Offer.Inbound);
                var priceDiff = currentPrice is { } p ? x.Price - p : (decimal?)null;
                var minutesDiff = minutes is { } m && currentMinutes is { } c ? m - c : (int?)null;
                return (x.Offer, x.Price, Minutes: minutes, PriceDiff: priceDiff, MinutesDiff: minutesDiff,
                    Cheaper: priceDiff is { } d && d <= -MinSaving,
                    Faster: minutesDiff is { } md && md <= -MinMinutesSaved);
            })
            .Where(x => x.Cheaper || x.Faster || currentPrice is null)
            .ToList();

        // Per pair of dates: the cheapest and the quickest, so every day shows its best of both.
        var picked = candidates
            .GroupBy(x => (DateOnly.FromDateTime(x.Offer.Outbound.DepartureLocal), DateOnly.FromDateTime(x.Offer.Inbound.DepartureLocal)))
            .SelectMany(g => new[] { g.MinBy(x => x.Price), g.Where(x => x.Minutes.HasValue).MinBy(x => x.Minutes) })
            .Where(x => x.Offer is not null)
            .DistinctBy(x => x.Offer.Signature)
            .OrderBy(x => x.Price)
            // The same flights sold as one ticket and as two one-way tickets: the cheaper.
            .DistinctBy(x => (x.Offer.Outbound.DepartureLocal, x.Offer.Inbound.DepartureLocal, x.Offer.Outbound.Stops, x.Offer.Inbound.Stops))
            .Take(MaxAlternatives)
            .ToList();

        var airports = await AirportLookup.LoadAsync(db,
            picked.SelectMany(x => AirportLookup.CodesOf(x.Offer.Outbound).Concat(AirportLookup.CodesOf(x.Offer.Inbound))), cancellationToken);
        var alternatives = picked.Select(x =>
        {
            var departure = DateOnly.FromDateTime(x.Offer.Outbound.DepartureLocal);
            var back = DateOnly.FromDateTime(x.Offer.Inbound.DepartureLocal);
            return new FlightAlternativeDto(departure, back, x.Offer.Signature,
                x.Price, plan.Currency, x.PriceDiff, x.Minutes, x.MinutesDiff, x.Cheaper, x.Faster, x.Offer.IsSelfTransfer,
                DtoMapper.Leg(x.Offer.Outbound, x.Offer.ValidatingCarrier, airports),
                DtoMapper.Leg(x.Offer.Inbound, x.Offer.ValidatingCarrier, airports),
                FlightAlternativeFinder.StayNights(departure, back, x.Offer.Outbound, x.Offer.Inbound) - currentNights);
        }).ToList();

        return new FlightAlternativesDto(currentPrice, plan.Currency, currentMinutes, alternatives);
    }
}

public sealed class SwitchPlanFlightHandler(
    IApplicationDbContext db,
    IEnumerable<IFlightSearchProvider> flightProviders,
    IEnumerable<IAccommodationSearchProvider> accommodationProviders,
    IAccommodationSearchLinkBuilder accommodationSearchLinks,
    IExchangeRateProvider exchangeRateProvider,
    IOutboundLinkPolicy linkPolicy,
    IOptions<PlanningOptions> planningOptions,
    IOptions<BudgetOptions> budgetOptions,
    TimeProvider timeProvider) : IRequestHandler<SwitchPlanFlightCommand, Guid>
{
    public async Task<Guid> Handle(SwitchPlanFlightCommand request, CancellationToken cancellationToken)
    {
        var plan = await TripPlanLoader.LoadAsync(db, request.PlanId, tracking: false, cancellationToken)
                   ?? throw new NotFoundException("resource.tripPlan", request.PlanId);
        var search = plan.TripSearch!;
        var destination = plan.Destination!;
        var now = timeProvider.GetUtcNow();
        var conversion = new CurrencyConversionContext(exchangeRateProvider, plan.Currency);

        // The same flight chosen before (or by a second click) already has its plan.
        if (await SamePlanAsync(plan, request, cancellationToken) is { } existing) return existing;

        var offer = (await FlightAlternativeFinder.FindAsync(plan, flightProviders, conversion, now,
                        FlightAlternativeFinder.TimeoutOf(planningOptions.Value), cancellationToken))
                    .Select(x => x.Offer)
                    .FirstOrDefault(o => o.Signature == request.Signature &&
                                         DateOnly.FromDateTime(o.Outbound.DepartureLocal) == request.DepartureDate &&
                                         DateOnly.FromDateTime(o.Inbound.DepartureLocal) == request.ReturnDate)
                    ?? throw new NotFoundException("resource.flightOption", request.Signature);

        // Texts of the new items follow the language the search was made in, like the rest of its plans.
        using var language = T.Use(search.Language);
        var dates = new TravelDates(request.DepartureDate, request.ReturnDate);
        var stayDates = StayDates.For(dates, offer.Outbound, offer.Inbound);
        var rooms = (int)Math.Ceiling(plan.Travelers / 2.0);
        var drafts = plan.Items.OrderBy(i => i.SortOrder)
            .Where(i => i.Type is not (PlanItemType.Contingency or PlanItemType.DailyExpenseEstimate or PlanItemType.Fee or PlanItemType.BaggageEstimate))
            .Select(PlanEntityFactory.ToDraft).ToList();

        var flightIndex = drafts.FindIndex(d => d.Type == PlanItemType.Flight);
        var flight = PlanItemDraftFactory.Flight(offer, plan.Travelers);
        if (flightIndex >= 0) drafts[flightIndex] = flight;
        else drafts.Insert(flightIndex = 0, flight);
        if (search.Preferences.IncludeCheckedBaggage && PlanItemDraftFactory.CheckedBaggage(offer, plan.Travelers, budgetOptions.Value, now) is { } bags)
            drafts.Insert(flightIndex + 1, bags);

        // The stay follows the new dates: the same property re-priced, otherwise a search link for those nights.
        var accIndex = drafts.FindIndex(d => d.Type == PlanItemType.Accommodation);
        if (accIndex >= 0)
        {
            var old = drafts[accIndex];
            var stay = await RepriceStayAsync(old, plan, stayDates, rooms, cancellationToken);
            drafts.RemoveAt(accIndex);
            drafts.InsertRange(accIndex, stay ?? [PlanItemDraftFactory.AccommodationUnavailable(stayDates, T.Get("reason.noAccommodationMatch"), now,
                accommodationSearchLinks.Build(destination.City, destination.Country, stayDates.CheckIn, stayDates.CheckOut, plan.Travelers, rooms))]);
        }

        if (search.Preferences.IncludeDailyExpenseEstimates)
            drafts.AddRange(PlanItemDraftFactory.DailyExpenses(budgetOptions.Value, dates.DurationDays, plan.Travelers, now));

        await conversion.EnsureAsync(drafts.Select(d => d.Currency), cancellationToken);
        var contingency = search.Preferences.IncludeDailyExpenseEstimates ? budgetOptions.Value.ContingencyPercent : 0m;
        var budget = BudgetCalculator.Calculate(plan.BudgetAmount, plan.Currency, drafts, conversion.Snapshot(), contingency, now);

        var chosen = new TripPlan(plan.TripSearchId, plan.DestinationId, dates.Departure, dates.Return, plan.Travelers, plan.Currency,
            plan.BudgetAmount, plan.IsDemo, now)
        {
            Score = plan.Score,
            ScoreBreakdownJson = plan.ScoreBreakdownJson
        };
        PlanEntityFactory.ApplyBudget(chosen, budget, linkPolicy);
        db.TripPlans.Add(chosen);

        // Ranks are unique within a search: the chosen plan goes after the search's own. Two clicks at once can take the same
        // rank; the loser then returns the winner's plan when it is this flight, or tries the next rank.
        for (var attempt = 1; ; attempt++)
        {
            chosen.Rank = (await db.TripPlans.Where(p => p.TripSearchId == plan.TripSearchId).MaxAsync(p => (int?)p.Rank, cancellationToken) ?? 0) + 1;
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return chosen.Id;
            }
            catch (DbUpdateException) when (attempt < MaxSaveAttempts)
            {
                if (await SamePlanAsync(plan, request, cancellationToken) is { } other)
                {
                    db.TripPlanItems.RemoveRange(chosen.Items);
                    db.TripPlans.Remove(chosen);
                    return other;
                }
            }
            catch (DbUpdateException)
            {
                throw new ConflictException(T.Get("api.switchFlightBusy"));
            }
        }
    }

    private const int MaxSaveAttempts = 3;

    /// <summary>A plan of the same search, destination and dates whose flight is the requested offer.</summary>
    private async Task<Guid?> SamePlanAsync(TripPlan plan, SwitchPlanFlightCommand request, CancellationToken ct)
    {
        var signature = request.Signature.Length > 500 ? request.Signature[..500] : request.Signature; // stored truncated
        return await db.TripPlanItems.AsNoTracking()
            .Where(i => i.Type == PlanItemType.Flight && i.ProviderOfferId == signature &&
                        db.TripPlans.Any(p => p.Id == i.TripPlanId && p.TripSearchId == plan.TripSearchId && p.DestinationId == plan.DestinationId &&
                                              p.DepartureDate == request.DepartureDate && p.ReturnDate == request.ReturnDate))
            .Select(i => (Guid?)i.TripPlanId)
            .FirstOrDefaultAsync(ct);
    }

    private async Task<IReadOnlyList<PlanItemDraft>?> RepriceStayAsync(PlanItemDraft old, TripPlan plan, TravelDates dates, int rooms, CancellationToken ct)
    {
        if (old.Verification == VerificationStatus.Unavailable || old.ProviderOfferId is null) return null;
        var provider = accommodationProviders.FirstOrDefault(p => p.Name == old.Provider);
        if (provider is null) return null;
        var destination = plan.Destination!;
        var result = await provider.SearchAsync(new AccommodationSearchRequest(destination.Id, destination.CityIn(T.CurrentLanguage), destination.CountryCode,
            destination.BookingComCityId, destination.Latitude, destination.Longitude, dates.CheckIn, dates.CheckOut, plan.Travelers, rooms,
            plan.Currency, plan.TripSearch!.Preferences.MinAccommodationStars, planningOptions.Value.MaxAccommodationResults), ct);
        return result.Succeeded && result.Data!.FirstOrDefault(o => o.PropertyId == old.ProviderOfferId) is { } same
            ? PlanItemDraftFactory.Accommodation(same, dates, plan.Travelers, rooms)
            : null;
    }
}
