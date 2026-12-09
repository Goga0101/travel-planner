using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;
using TravelPlanner.Domain.ValueObjects;

namespace TravelPlanner.Application.Planning;

/// <summary>
/// Search pipeline with bounded fan-out:
/// 1. date combinations → 2. flights per (destination, date, provider), capped by MaxFlightSearches →
/// 3. shortlist the cheapest affordable dates per destination → 4. one accommodation search per
/// unique (destination, check-in, check-out, guests) → 5. budget pre-check and preliminary ranking →
/// 6. transfers only for the finalists → 7. final budget, filter, rank, diversify.
/// </summary>
public sealed class TripPlanningEngine(
    IEnumerable<IFlightSearchProvider> flightProviders,
    IEnumerable<IAccommodationSearchProvider> accommodationProviders,
    IEnumerable<ITransportSearchProvider> transportProviders,
    IExchangeRateProvider exchangeRateProvider,
    IAccommodationSearchLinkBuilder accommodationSearchLinks,
    IOutboundLinkPolicy linkPolicy,
    IOptions<PlanningOptions> planningOptions,
    IOptions<BudgetOptions> budgetOptions,
    TimeProvider timeProvider,
    ILogger<TripPlanningEngine> logger)
{
    private readonly PlanningOptions _options = planningOptions.Value;
    private readonly BudgetOptions _budget = budgetOptions.Value;

    public async Task<PlanningResult> PlanAsync(
        PlanningRequest request, Func<PlanningProgress, Task>? progress, CancellationToken cancellationToken)
    {
        var flights = flightProviders.ToList();
        if (flights.Count == 0)
            throw new PlanningException(T.Get("error.noFlightProvider"));

        var now = timeProvider.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var warnings = new WarningCollector();
        var prefs = request.Preferences;
        var currency = request.Currency.ToUpperInvariant();
        var conversion = new CurrencyConversionContext(exchangeRateProvider, currency);
        Task Report(int percent, string message) => progress?.Invoke(new PlanningProgress(percent, message)) ?? Task.CompletedTask;

        // 1. Date combinations
        var combos = DateCombinationGenerator.Generate(request.EarliestDeparture, request.LatestReturn, request.DurationDays, today, _options.MaxDateCombinations);
        // Trips last DurationDays to DurationDays + FlexDays. The dates asked for (out on the first day of the window, back on
        // the last) come first only when that trip has an allowed length; otherwise every trip is ranked by its score.
        var exact = new TravelDates(request.EarliestDeparture, request.LatestReturn);
        var longestDays = FlightWindowRequest.LongestFor(request.DurationDays, request.EarliestDeparture, request.LatestReturn);
        var pinExact = exact.DurationDays >= request.DurationDays && exact.DurationDays <= longestDays && exact.Departure > today;
        if (pinExact && !combos.Contains(exact))
            combos = [exact, .. combos];
        int Pin(TravelDates dates) => pinExact && dates == exact ? 0 : 1;
        if (combos.Count == 0)
            throw new PlanningException(T.Get("error.noDates"));

        var destinations = request.Destinations
            .Where(d => d.Airports.Count > 0 && d.Airports.All(a => a.IataCode != request.Origin.IataCode &&
                                                                   (request.Origin.CityCode == null || a.CityCode != request.Origin.CityCode)))
            .ToList();
        if (destinations.Count == 0)
            throw new PlanningException(T.Get("error.noDestinations"));

        // 2. Flights (bounded)
        var maxDestinations = Math.Max(1, _options.MaxFlightSearches / flights.Count);
        if (destinations.Count > maxDestinations)
        {
            warnings.Add(T.Get("warn.destinationLimit", maxDestinations, destinations.Count));
            destinations = destinations.Take(maxDestinations).ToList();
        }
        // Window-capable providers price every departure day of the window in one job per destination; the others are
        // called per sampled date combination with what is left of the request budget.
        var windowProviders = flights.OfType<IFlightWindowSearchProvider>().ToList();
        var dateProviders = flights.Where(p => p is not IFlightWindowSearchProvider).ToList();
        var selfTransferProviders = prefs.AllowSelfTransfer && prefs.MaxStops != 0 ? flights.OfType<ISelfTransferFlightProvider>().ToList() : [];
        var searchedDates = combos;
        if (dateProviders.Count > 0)
        {
            var dateBudget = Math.Max(1, _options.MaxFlightSearches - destinations.Count * windowProviders.Count);
            var datesPerDestination = Math.Clamp(dateBudget / (destinations.Count * dateProviders.Count), 1, combos.Count);
            searchedDates = DateCombinationGenerator.Sample(combos, datesPerDestination);
            if (searchedDates.Count < combos.Count)
                warnings.Add(T.Get("warn.dateLimit", searchedDates.Count, combos.Count));
        }

        await Report(5, T.Get("progress.flightsStart", destinations.Count, windowProviders.Count > 0 ? WindowDepartureDays(request) : searchedDates.Count));

        var flightJobs = (from d in destinations from p in windowProviders select (Destination: d, Dates: (TravelDates?)null, Provider: (IFlightSearchProvider)p, SelfTransfer: false))
            .Concat(from d in destinations from p in selfTransferProviders select (Destination: d, Dates: (TravelDates?)null, Provider: (IFlightSearchProvider)p, SelfTransfer: true))
            .Concat(from d in destinations from c in searchedDates from p in dateProviders select (Destination: d, Dates: (TravelDates?)c, Provider: p, SelfTransfer: false))
            .Where(_ => request.FixedFlight is null)
            .ToList();
        var flightResults = new ConcurrentDictionary<(Guid DestinationId, TravelDates Dates), ConcurrentBag<FlightOffer>>();
        // A plan for one flight the traveller picked from the search's list: no new flight search.
        if (request.FixedFlight is { } picked) flightResults[(picked.DestinationId, picked.Dates)] = [picked.Offer];
        var flightDone = 0;

        await Parallel.ForEachAsync(flightJobs, ParallelismFor(cancellationToken), async (job, ct) =>
        {
            var airport = PrimaryAirport(job.Destination);
            ProviderResult<IReadOnlyList<FlightOffer>> result;
            if (job.Dates is { } dates)
            {
                var flightRequest = new FlightSearchRequest(request.Origin.IataCode, airport.IataCode, dates.Departure, dates.Return,
                    request.Travelers, currency, prefs.MaxStops, prefs.IncludeCheckedBaggage, _options.MaxFlightOffersPerSearch);
                result = await CallAsync(token => job.Provider.SearchRoundTripAsync(flightRequest, token), job.Provider.Name, ct);
            }
            else
            {
                var windowRequest = new FlightWindowRequest(request.Origin.IataCode, airport.IataCode, request.EarliestDeparture, request.LatestReturn,
                    request.DurationDays, request.Travelers, currency, prefs.MaxStops, prefs.IncludeCheckedBaggage, _options.MaxFlightOffersPerWindow,
                    longestDays);
                result = job.SelfTransfer
                    ? await CallAsync(token => ((ISelfTransferFlightProvider)job.Provider).SearchSelfTransferAsync(windowRequest, token), job.Provider.Name, ct)
                    : await CallAsync(token => ((IFlightWindowSearchProvider)job.Provider).SearchWindowAsync(windowRequest, token), job.Provider.Name, ct);
            }

            if (result.Succeeded)
            {
                foreach (var offer in FlightFilter.Apply(result.Data!, prefs, now))
                {
                    var offerDates = job.Dates ?? new TravelDates(DateOnly.FromDateTime(offer.Outbound.DepartureLocal), DateOnly.FromDateTime(offer.Inbound.DepartureLocal));
                    flightResults.GetOrAdd((job.Destination.Id, offerDates), _ => []).Add(offer);
                }
            }
            else
            {
                warnings.ProviderFailure("Flights", job.Provider.Name, result.Error);
            }

            var done = Interlocked.Increment(ref flightDone);
            await Report(5 + 45 * done / flightJobs.Count, T.Get("progress.flights", done, flightJobs.Count));
        });

        // Trips with very long waits between flights are dropped unless the traveller asked for the cheapest flights.
        foreach (var group in flightResults.GroupBy(kv => kv.Key.DestinationId).ToList())
        {
            var kept = FlightPriorityRules.DropDetours(group.SelectMany(kv => kv.Value).ToList(), prefs.FlightPriority)
                .ToHashSet(ReferenceEqualityComparer.Instance);
            foreach (var kv in group)
            {
                var offers = kv.Value.Where(kept.Contains).ToList();
                if (offers.Count == 0) flightResults.TryRemove(kv.Key, out _);
                else flightResults[kv.Key] = new ConcurrentBag<FlightOffer>(offers);
            }
        }

        var allFlights = flightResults.Values.SelectMany(b => b).ToList();
        var stats = new PlanningStats(combos.Count, destinations.Count, flightJobs.Count, 0, 0);
        if (allFlights.Count == 0)
        {
            warnings.Add(T.Get("warn.noFlights"));
            return new PlanningResult([], false, warnings.ToList(), stats);
        }

        await conversion.EnsureAsync(allFlights.Select(f => f.Currency), cancellationToken);
        var found = FoundFlights(flightResults, conversion, currency, request.Budget);
        var caps = PlanCaps(destinations.Count);

        // 3. Shortlist: cheapest affordable date combinations per destination
        var shortlist = new List<(Destination Destination, TravelDates Dates, List<FlightOffer> Flights)>();
        var overBudgetFlights = new List<(Destination Destination, TravelDates Dates, FlightOffer Flight, decimal Price)>();
        foreach (var destination in destinations)
        {
            var perDate = flightResults
                .Where(kv => kv.Key.DestinationId == destination.Id)
                .Select(kv =>
                {
                    // In the order the traveller's priority prefers (price, time or both); the budget still decides what fits.
                    var priced = FlightPriorityRules.Order(kv.Value
                        .Select(f => (Flight: f, Price: conversion.TryConvert(f.TotalPrice, f.Currency, out var p) ? p : (decimal?)null))
                        .Where(x => x.Price.HasValue), prefs.FlightPriority);
                    if (priced.Count < kv.Value.Count)
                        warnings.Add(T.Get("warn.flightConversion", currency));
                    return (Dates: kv.Key.Dates, Priced: priced);
                })
                .Where(x => x.Priced.Count > 0)
                .ToList();

            foreach (var entry in perDate)
            {
                var cheapest = entry.Priced.MinBy(x => x.Price);
                if (cheapest.Price > request.Budget)
                    overBudgetFlights.Add((destination, entry.Dates, cheapest.Flight, cheapest.Price!.Value));
            }

            shortlist.AddRange(perDate
                .Select(x => (x.Dates, Flights: x.Priced.Where(p => p.Price <= request.Budget).Select(p => p.Flight).ToList()))
                .Where(x => x.Flights.Count > 0)
                .OrderBy(x => Pin(x.Dates))
                .ThenBy(x => conversion.TryConvert(x.Flights[0].TotalPrice, x.Flights[0].Currency, out var p) ? p : decimal.MaxValue)
                .Take(caps.CombosPerDestination)
                .Select(x => (destination, x.Dates, x.Flights)));
        }

        await conversion.EnsureAsync([_budget.CheckedBagFeeCurrency], cancellationToken);
        if (shortlist.Count == 0)
        {
            warnings.Add(T.Get("warn.flightsOverBudget"));
            var fallback = overBudgetFlights
                .OrderBy(x => x.Price)
                .DistinctBy(x => x.Destination.Id)
                .Take(_options.MaxOverBudgetFallbackPlans)
                .Select(x => BuildCandidate(x.Destination, x.Dates, x.Flight, null, T.Get("reason.flightsExceedBudget"), request, now))
                .ToList();
            foreach (var c in fallback) c.Budget = CalculateBudget(c, request, conversion, now);
            return new PlanningResult(fallback, false, warnings.ToList(), stats) { Flights = found };
        }

        // 4. Accommodation: one search per unique (destination, dates, guests) and provider
        var accProviders = accommodationProviders.ToList();
        if (accProviders.Count == 0)
            warnings.Add(T.Get("warn.noAccommodationProvider"));

        var rooms = (int)Math.Ceiling(request.Travelers / 2.0);
        // The stay runs from the day the outbound flight lands (overnight flights arrive the next day) to the day the return leaves.
        var stays = shortlist
            .SelectMany(s => s.Flights.Take(caps.FlightsPerCombo).Select(f => (s.Destination, Dates: StayDates.For(s.Dates, f.Outbound, f.Inbound))))
            .DistinctBy(s => (s.Destination.Id, s.Dates)).ToList();
        var accJobs = (from s in stays from p in accProviders select (s.Destination, s.Dates, Provider: p)).ToList();
        var accResults = new ConcurrentDictionary<(Guid DestinationId, TravelDates Dates), ConcurrentBag<AccommodationOffer>>();
        var accDone = 0;

        await Report(52, T.Get("progress.accommodationStart", accJobs.Count));
        await Parallel.ForEachAsync(accJobs, ParallelismFor(cancellationToken), async (job, ct) =>
        {
            var accRequest = new AccommodationSearchRequest(job.Destination.Id, job.Destination.CityIn(T.CurrentLanguage), job.Destination.CountryCode,
                job.Destination.BookingComCityId, job.Destination.Latitude, job.Destination.Longitude, job.Dates.CheckIn, job.Dates.CheckOut,
                request.Travelers, rooms, currency, prefs.MinAccommodationStars, _options.MaxAccommodationResults);
            var result = await CallAsync(token => job.Provider.SearchAsync(accRequest, token), job.Provider.Name, ct);

            var bag = accResults.GetOrAdd((job.Destination.Id, job.Dates), _ => []);
            if (result.Succeeded)
            {
                foreach (var offer in result.Data!.Where(o => AccommodationMatches(o, prefs, now))) bag.Add(offer);
            }
            else
            {
                warnings.ProviderFailure("Accommodation", job.Provider.Name, result.Error);
            }

            var done = Interlocked.Increment(ref accDone);
            await Report(52 + 23 * done / Math.Max(1, accJobs.Count), T.Get("progress.accommodation", done, accJobs.Count));
        });

        var allAccommodation = accResults.Values.SelectMany(b => b).ToList();
        await conversion.EnsureAsync(allAccommodation.Select(a => a.Currency).Concat(allAccommodation.SelectMany(a => a.Fees).Select(f => f.Currency)), cancellationToken);
        await conversion.EnsureAsync([_budget.EstimatesCurrency], cancellationToken);
        if (prefs.IncludeDailyExpenseEstimates && string.IsNullOrWhiteSpace(_budget.EstimatesCurrency))
            warnings.Add(T.Get("warn.dailyNotConfigured"));

        // 5. Candidates + preliminary budget/ranking (transfers not yet known)
        var candidates = new List<PlanCandidate>();
        foreach (var (destination, dates, offers) in shortlist)
        {
            foreach (var flight in offers.Take(caps.FlightsPerCombo))
            {
                var hotels = accResults.TryGetValue((destination.Id, StayDates.For(dates, flight.Outbound, flight.Inbound)), out var bag)
                    ? bag.Select(h => (Offer: h, Price: conversion.TryConvert(h.TotalPrice, h.Currency, out var p) ? p : decimal.MaxValue))
                        .OrderBy(h => h.Price).ThenByDescending(h => h.Offer.ReviewScore ?? 0)
                        .DistinctBy(h => h.Offer.PropertyId)
                        .Take(_options.MaxAccommodationsPerCandidate)
                        .Select(h => h.Offer).ToList()
                    : [];
                if (hotels.Count == 0)
                {
                    var reason = accProviders.Count == 0 ? T.Get("reason.noAccommodationProvider") : T.Get("reason.noAccommodationMatch");
                    candidates.Add(BuildCandidate(destination, dates, flight, null, reason, request, now));
                    continue;
                }
                candidates.AddRange(hotels.Select(h => BuildCandidate(destination, dates, flight, h, null, request, now)));
            }
        }

        foreach (var c in candidates) c.Budget = CalculateBudget(c, request, conversion, now);
        ApplyScores(candidates, request.Budget, prefs.FlightPriority);

        var finalists = Diversify(candidates.Where(c => c.Budget.IsAffordable).OrderBy(c => Pin(c.Dates)).ThenByDescending(c => c.Score!.Score),
            caps.Plans * 2, caps.PlansPerDestination);
        if (finalists.Count == 0)
        {
            finalists = candidates.OrderBy(c => c.Budget.TotalEstimatedCost).DistinctBy(c => c.Destination.Id)
                .Take(_options.MaxOverBudgetFallbackPlans).ToList();
        }

        // 6. Transfers only for finalists, deduplicated per (airport, accommodation location)
        var transport = transportProviders.ToList();
        var transferCache = new ConcurrentDictionary<string, IReadOnlyList<TransferOption>>();
        var transportCalls = 0;
        await Report(78, T.Get("progress.transfers"));
        // The return transfer goes to the airport the return flight leaves from, which may differ from the arrival airport.
        var transferJobs = finalists.Where(c => c.Accommodation is { HasCoordinates: true })
            .SelectMany(c => new[] { (Candidate: c, Airport: c.ArrivalAirport), (Candidate: c, Airport: c.ReturnDepartureAirport) })
            .DistinctBy(j => TransferKey(j.Candidate, j.Airport));
        await Parallel.ForEachAsync(transferJobs, ParallelismFor(cancellationToken), async (job, ct) =>
        {
            var (c, airport) = job;
            var options = new List<TransferOption>();
            var transportRequest = new TransportSearchRequest(c.Destination.Id, airport.IataCode, airport.Name,
                airport.Latitude, airport.Longitude, c.Accommodation!.Latitude!.Value, c.Accommodation.Longitude!.Value,
                c.Accommodation.Name, request.Travelers, currency);
            foreach (var provider in transport)
            {
                Interlocked.Increment(ref transportCalls);
                var result = await CallAsync(token => provider.SearchAsync(transportRequest, token), provider.Name, ct);
                if (result.Succeeded) options.AddRange(result.Data!);
                else warnings.ProviderFailure("Transfers", provider.Name, result.Error);
            }
            transferCache[TransferKey(c, airport)] = options;
        });

        foreach (var c in finalists)
        {
            var options = BuildTransferOptions(c.Destination, c.ArrivalAirport, transferCache.GetValueOrDefault(TransferKey(c, c.ArrivalAirport)) ?? []);
            var returnOptions = c.ReturnDepartureAirport.IataCode == c.ArrivalAirport.IataCode
                ? options
                : BuildTransferOptions(c.Destination, c.ReturnDepartureAirport, transferCache.GetValueOrDefault(TransferKey(c, c.ReturnDepartureAirport)) ?? []);
            await conversion.EnsureAsync(options.Concat(returnOptions).Select(o => o.CostCurrency), cancellationToken);
            c.TransferDuration = options.Where(o => o.Duration.HasValue && o.Mode != TransferMode.Information).Select(o => o.Duration).Min();
            c.Drafts.Add(PlanItemDraftFactory.Transfer(TransferDirection.AirportToAccommodation, c.ArrivalAirport, c.Accommodation, options, request.Travelers, now));
            c.Drafts.Add(PlanItemDraftFactory.Transfer(TransferDirection.AccommodationToAirport, c.ReturnDepartureAirport, c.Accommodation, returnOptions, request.Travelers, now));
            c.Budget = CalculateBudget(c, request, conversion, now);
        }

        // 7. Final ranking
        await Report(95, T.Get("progress.ranking"));
        ApplyScores(finalists, request.Budget, prefs.FlightPriority);
        var affordable = finalists.Where(c => c.Budget.IsAffordable).OrderBy(c => Pin(c.Dates)).ThenByDescending(c => c.Score!.Score).ToList();
        var resultPlans = affordable.Count > 0
            ? Diversify(affordable, caps.Plans, caps.PlansPerDestination)
            : finalists.OrderBy(c => c.Budget.TotalEstimatedCost).Take(_options.MaxOverBudgetFallbackPlans).ToList();

        if (affordable.Count == 0)
            warnings.Add(T.Get("warn.noPlanFits"));
        foreach (var w in resultPlans.SelectMany(p => p.Budget.Warnings)) warnings.Add(w);

        logger.LogInformation("Planning finished: {Plans} plan(s), {FlightCalls} flight / {AccCalls} accommodation / {TransportCalls} transport call(s)",
            resultPlans.Count, flightJobs.Count, accJobs.Count, transportCalls);

        return new PlanningResult(resultPlans, affordable.Count > 0, warnings.ToList(),
            stats with { AccommodationSearches = accJobs.Count, TransportSearches = transportCalls }) { Flights = found };
    }

    private static int WindowDepartureDays(PlanningRequest request) =>
        Math.Max(1, request.LatestReturn.DayNumber - request.EarliestDeparture.DayNumber - request.DurationDays + 2);

    /// <summary>Every distinct offer found, cheapest first, in the budget currency (offers without an exchange rate are left out).</summary>
    private List<FoundFlight> FoundFlights(ConcurrentDictionary<(Guid DestinationId, TravelDates Dates), ConcurrentBag<FlightOffer>> results,
        CurrencyConversionContext conversion, string currency, decimal budget) =>
        results
            .SelectMany(kv => kv.Value.Select(offer => (kv.Key.DestinationId, kv.Key.Dates, Offer: offer)))
            .Select(x => (x.DestinationId, x.Dates, x.Offer, Price: conversion.TryConvert(x.Offer.TotalPrice, x.Offer.Currency, out var p) ? p : (decimal?)null))
            .Where(x => x.Price.HasValue)
            .DistinctBy(x => (x.DestinationId, x.Offer.Provider, x.Offer.Signature))
            .OrderBy(x => x.Price)
            .Take(_options.MaxFoundFlights)
            .Select(x => new FoundFlight(x.DestinationId, x.Dates.Departure, x.Dates.Return, Math.Round(x.Price!.Value, 2), currency,
                x.Offer.TotalPrice, x.Offer.Currency, x.Price <= budget, x.Offer.Provider, x.Offer.Verification, x.Offer.ValidatingCarrier,
                x.Offer.Outbound, x.Offer.Inbound, x.Offer.BookingUrl, x.Offer.RetrievedAtUtc, x.Offer.Tickets, x.Offer.Signature,
                x.Offer.IncludedCheckedBags, x.Offer.BaggageNote, x.Offer.PriceExtrapolatedFromSinglePassenger, x.Offer.SourceNote))
            .ToList();

    private PlanCandidate BuildCandidate(Destination destination, TravelDates dates, FlightOffer flight, AccommodationOffer? accommodation,
        string? unavailableReason, PlanningRequest request, DateTimeOffset now)
    {
        var arrival = AirportFor(destination, flight.Outbound.ArrivalAirport, request);
        var returnAirport = AirportFor(destination, flight.Inbound.DepartureAirport, request);
        var rooms = (int)Math.Ceiling(request.Travelers / 2.0);
        var stay = StayDates.For(dates, flight.Outbound, flight.Inbound);
        var candidate = new PlanCandidate
        {
            Destination = destination,
            ArrivalAirport = arrival,
            ReturnAirport = returnAirport,
            Dates = dates,
            Flight = flight,
            Accommodation = accommodation
        };
        candidate.Drafts.Add(PlanItemDraftFactory.Flight(flight, request.Travelers));
        if (request.Preferences.IncludeCheckedBaggage && PlanItemDraftFactory.CheckedBaggage(flight, request.Travelers, _budget, now) is { } bags)
            candidate.Drafts.Add(bags);
        if (accommodation is not null)
            candidate.Drafts.AddRange(PlanItemDraftFactory.Accommodation(accommodation, stay, request.Travelers, rooms));
        else
            candidate.Drafts.Add(PlanItemDraftFactory.AccommodationUnavailable(stay, unavailableReason ?? string.Empty, now,
                accommodationSearchLinks.Build(destination.City, destination.Country, stay.CheckIn, stay.CheckOut, request.Travelers, rooms)));

        if (request.Preferences.IncludeDailyExpenseEstimates)
            candidate.Drafts.AddRange(PlanItemDraftFactory.DailyExpenses(_budget, dates.DurationDays, request.Travelers, now));
        return candidate;
    }

    private BudgetResult CalculateBudget(PlanCandidate candidate, PlanningRequest request, CurrencyConversionContext conversion, DateTimeOffset now) =>
        BudgetCalculator.Calculate(request.Budget, request.Currency, candidate.Drafts, conversion.Snapshot(),
            request.Preferences.IncludeDailyExpenseEstimates ? _budget.ContingencyPercent : 0m, now);

    private void ApplyScores(List<PlanCandidate> candidates, decimal budget, FlightPriority priority)
    {
        var scores = PlanScorer.Score(candidates.Select(c => new ScoreInput(c.Budget.TotalEstimatedCost, budget, c.Flight, c.Accommodation,
            c.TransferDuration, c.Budget.Fit == BudgetFitStatus.WithinBudgetIncomplete)).ToList(), FlightPriorityRules.Weights(_options.Ranking, priority));
        for (var i = 0; i < candidates.Count; i++) candidates[i].Score = scores[i];
    }

    /// <summary>
    /// Plan limits for this many destinations. A search for one or two cities has room for many plans, so every date and
    /// flight worth a look gets its own plan (with details) instead of only the best two; a wide search keeps a few per city.
    /// </summary>
    private (int Plans, int PlansPerDestination, int CombosPerDestination, int FlightsPerCombo) PlanCaps(int destinationCount)
    {
        var perDestination = Math.Max(_options.MaxPlansPerDestination, _options.MaxPlans / Math.Max(1, destinationCount));
        var plans = Math.Max(_options.MaxResults, Math.Min(_options.MaxPlans, perDestination * destinationCount));
        var wide = perDestination > _options.MaxPlansPerDestination;
        return (plans, perDestination,
            Math.Max(_options.MaxCombosPerDestinationForAccommodation, perDestination),
            wide ? Math.Max(_options.MaxFlightsPerCandidate, _options.MaxFlightsPerDate) : _options.MaxFlightsPerCandidate);
    }

    /// <summary>
    /// Best first, at most <paramref name="perDestinationCap"/> per destination and one plan per flight: the same flights
    /// sold as one ticket and as two one-way tickets count once.
    /// </summary>
    private static List<PlanCandidate> Diversify(IEnumerable<PlanCandidate> ordered, int take, int perDestinationCap)
    {
        var perDestination = new Dictionary<Guid, int>();
        var flights = new HashSet<(Guid, string, string)>();
        var shapes = new HashSet<(Guid, DateTime, DateTime, int, int)>();
        var result = new List<PlanCandidate>();
        foreach (var c in ordered)
        {
            var count = perDestination.GetValueOrDefault(c.Destination.Id);
            if (count >= perDestinationCap || !flights.Add((c.Destination.Id, c.Flight.Provider, c.Flight.Signature)) ||
                !shapes.Add((c.Destination.Id, c.Flight.Outbound.DepartureLocal, c.Flight.Inbound.DepartureLocal, c.Flight.Outbound.Stops, c.Flight.Inbound.Stops)))
                continue;
            perDestination[c.Destination.Id] = count + 1;
            result.Add(c);
            if (result.Count == take) break;
        }
        return result;
    }

    /// <summary>Provider route options + curated official links + optional configured taxi tariff estimate.</summary>
    private List<TransferOption> BuildTransferOptions(Destination destination, Airport airport, IReadOnlyList<TransferOption> routed)
    {
        var options = routed.Select(o => o with { Url = linkPolicy.Sanitize(o.Url), IsConfirmedQuote = false }).ToList();

        if (destination.HasTaxiTariff &&
            routed.Where(o => o.Mode == TransferMode.Drive && o.DistanceMeters.HasValue).MinBy(o => o.DistanceMeters) is { } drive)
        {
            var km = drive.DistanceMeters!.Value / 1000m;
            options.Add(new TransferOption
            {
                Mode = TransferMode.Taxi,
                Title = T.Get("transfer.taxiTariffTitle"),
                Provider = destination.TaxiTariffSource ?? T.Get("transfer.taxiTariffProvider"),
                DistanceMeters = drive.DistanceMeters,
                Duration = drive.Duration,
                EstimatedCost = Math.Round(destination.TaxiBaseFare!.Value + destination.TaxiPerKm!.Value * km, 2, MidpointRounding.AwayFromZero),
                CostCurrency = destination.TaxiTariffCurrency,
                CostVerification = VerificationStatus.Estimate,
                InfoVerification = VerificationStatus.Estimate,
                Notes = T.Get("transfer.taxiTariffNotes")
            });
        }

        if (linkPolicy.Sanitize(airport.OfficialWebsiteUrl) is { } airportUrl)
        {
            options.Add(new TransferOption
            {
                Mode = TransferMode.Information,
                Title = T.Get("transfer.airportInfoTitle", AirportName(airport)),
                Provider = AirportName(airport),
                Url = airportUrl,
                InfoVerification = VerificationStatus.Verified,
                Notes = T.Get("transfer.airportInfoNotes")
            });
        }

        foreach (var link in destination.TransportLinks)
        {
            if (linkPolicy.Sanitize(link.Url) is not { } url) continue;
            options.Add(new TransferOption
            {
                Mode = link.Kind switch
                {
                    TransportLinkKind.PublicTransport => TransferMode.PublicTransport,
                    TransportLinkKind.TaxiOperator => TransferMode.Taxi,
                    TransportLinkKind.RideHailingPlatform => TransferMode.RideHailing,
                    _ => TransferMode.Information
                },
                Title = link.NameIn(T.CurrentLanguage),
                Provider = link.NameIn(T.CurrentLanguage),
                Url = url,
                Phone = link.IsVerified ? link.Phone : null,
                Notes = link.Notes,
                InfoVerification = link.IsVerified ? VerificationStatus.Verified : VerificationStatus.Estimate
            });
        }

        return options;
    }

    private static bool AccommodationMatches(AccommodationOffer offer, TripPreferences prefs, DateTimeOffset now)
    {
        if (offer.TotalPrice <= 0) return false;
        if (offer.ExpiresAtUtc.HasValue && offer.ExpiresAtUtc <= now) return false;
        if (prefs.MinAccommodationStars is { } min && (offer.Stars is null || offer.Stars < min)) return false;
        return true;
    }

    private static string AirportName(Airport airport) => airport.NameIn(T.CurrentLanguage);

    /// <summary>Airport closest to the city centre.</summary>
    internal static Airport PrimaryAirport(Destination destination) =>
        destination.Airports.MinBy(a => Math.Pow(a.Latitude - destination.Latitude, 2) + Math.Pow(a.Longitude - destination.Longitude, 2))!;

    /// <summary>
    /// The airport a flight actually uses: one of the destination's airports, another airport of the same city (a city
    /// search for Istanbul also lands at Sabiha Gökçen), or the destination's main airport when the code is unknown.
    /// </summary>
    internal static Airport AirportFor(Destination destination, string? iata, PlanningRequest request) =>
        destination.Airports.FirstOrDefault(a => string.Equals(a.IataCode, iata, StringComparison.OrdinalIgnoreCase))
        ?? request.CityAirports.FirstOrDefault(a => string.Equals(a.IataCode, iata, StringComparison.OrdinalIgnoreCase))
        ?? PrimaryAirport(destination);

    private static string TransferKey(PlanCandidate c, Airport airport) =>
        $"{airport.IataCode}|{c.Accommodation?.Provider}|{c.Accommodation?.PropertyId}";

    private ParallelOptions ParallelismFor(CancellationToken ct) => new()
    {
        MaxDegreeOfParallelism = Math.Max(1, _options.MaxConcurrentProviderCalls),
        CancellationToken = ct
    };

    private async Task<ProviderResult<T>> CallAsync<T>(
        Func<CancellationToken, Task<ProviderResult<T>>> call, string provider, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _options.ProviderCallTimeoutSeconds)));
        try
        {
            return await call(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ProviderResult<T>.Failure(provider, ProviderErrorKind.Timeout, "The provider did not respond in time.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Provider {Provider} call failed", provider);
            return ProviderResult<T>.Failure(provider, ProviderErrorKind.Unavailable, "The provider request failed.");
        }
    }
}
