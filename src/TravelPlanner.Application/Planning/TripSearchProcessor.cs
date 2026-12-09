using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;

namespace TravelPlanner.Application.Planning;

/// <summary>Executes one queued trip search and persists its plans.</summary>
public sealed class TripSearchProcessor(
    IApplicationDbContext db,
    TripPlanningEngine engine,
    IFlightCalendarSource fares,
    ISearchProgressReporter progressReporter,
    IOutboundLinkPolicy linkPolicy,
    IOptions<PlanningOptions> options,
    TimeProvider timeProvider,
    ILogger<TripSearchProcessor> logger)
{
    /// <summary>Cheapest known one-way fares from the origin in the trip's months; empty when the fare source has none or fails.</summary>
    private async Task<IReadOnlyDictionary<string, decimal>> CheapFaresAsync(Airport origin, TripSearch search, CancellationToken cancellationToken)
    {
        if (!fares.IsAvailable) return new Dictionary<string, decimal>();
        var merged = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var month in AutoDestinations.Months(search.EarliestDeparture, search.LatestReturn))
            {
                foreach (var (code, price) in await fares.CheapestDestinationsAsync(origin.IataCode, month, search.BudgetCurrency, cancellationToken))
                    if (!merged.TryGetValue(code, out var known) || price < known) merged[code] = price;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Cheap destination fares from {Origin} are unavailable; using popularity", origin.IataCode);
        }
        return merged;
    }

    public async Task ProcessAsync(Guid tripSearchId, CancellationToken cancellationToken)
    {
        var search = await db.TripSearches
            .Include(s => s.SelectedDestinations)
            .FirstOrDefaultAsync(s => s.Id == tripSearchId, cancellationToken);
        if (search is null || search.Status != TripSearchStatus.Queued) return;

        // All server-generated texts of this search use the language it was created in.
        using var language = T.Use(search.Language);
        search.MarkRunning(timeProvider.GetUtcNow());
        search.ReportProgress(1, T.Get("progress.started"), timeProvider.GetUtcNow());
        await db.SaveChangesAsync(cancellationToken);

        try
        {
            var origin = await db.Airports.AsNoTracking().FirstOrDefaultAsync(a => a.IataCode == search.OriginAirportIata, cancellationToken)
                         ?? throw new PlanningException(T.Get("error.unknownOrigin", search.OriginAirportIata));

            var query = db.Destinations.AsNoTracking()
                .Include(d => d.Airports)
                .Include(d => d.TransportLinks)
                .AsSplitQuery()
                .Where(d => d.IsActive);

            List<Destination> destinations;
            if (search.DestinationMode == DestinationMode.Manual)
            {
                var ids = search.SelectedDestinations.Select(d => d.DestinationId).ToList();
                destinations = await query.Where(d => ids.Contains(d.Id)).OrderBy(d => d.City).ToListAsync(cancellationToken);
            }
            else
            {
                // Automatic mode picks from the curated catalog, optionally limited to the chosen continents.
                var continents = search.Continents;
                var automatic = query.Where(d => d.IsCatalog);
                if (continents.Count > 0) automatic = automatic.Where(d => continents.Contains(d.Region));
                var catalog = await automatic
                    .Where(d => origin.DestinationId == null || d.Id != origin.DestinationId)
                    .ToListAsync(cancellationToken);
                destinations = AutoDestinations.Pick(catalog, await CheapFaresAsync(origin, search, cancellationToken),
                    options.Value.MaxAutoDestinations, search.BudgetAmount, search.Travelers);
            }

            // Towns without an airport fly to their gateway airports (untracked destinations, so nothing is saved).
            await Features.TripSearches.GatewayAirports.LoadAsync(db, destinations, cancellationToken);
            // A city search ("IST") also finds flights to the city's other airports (SAW): load them for the transfers.
            var cityCodes = destinations.SelectMany(d => d.Airports).Select(a => a.CityCode).OfType<string>().Distinct().ToList();
            var cityAirports = cityCodes.Count == 0 ? []
                : await db.Airports.AsNoTracking().Where(a => a.CityCode != null && cityCodes.Contains(a.CityCode)).ToListAsync(cancellationToken);
            var request = new PlanningRequest(origin, destinations, search.EarliestDeparture, search.LatestReturn, search.DurationDays,
                search.Travelers, search.BudgetAmount, search.BudgetCurrency, search.Preferences) { CityAirports = cityAirports };

            var result = await engine.PlanAsync(request,
                p => progressReporter.ReportAsync(search.Id, p.Percent, p.Message, cancellationToken), cancellationToken);

            foreach (var warning in result.Warnings) search.AddWarning(warning);
            search.SetFoundFlights(AppJson.Serialize(result.Flights.Select(f => f with { BookingUrl = linkPolicy.Sanitize(f.BookingUrl) }).ToList()));
            var now = timeProvider.GetUtcNow();
            var rank = 1;
            foreach (var candidate in result.Plans)
            {
                db.TripPlans.Add(PlanEntityFactory.Create(search.Id, candidate, rank++, search.Travelers, search.BudgetCurrency,
                    search.BudgetAmount, now, linkPolicy));
            }

            search.Complete(result.AnyWithinBudget, now);
            search.ReportProgress(100, T.Get(result.AnyWithinBudget ? "progress.completed" : "progress.noMatch"), now);
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation("Trip search {SearchId} finished with status {Status} and {Count} plan(s)", search.Id, search.Status, result.Plans.Count);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            search.Cancel(timeProvider.GetUtcNow());
            search.ReportProgress(search.ProgressPercent, T.Get("progress.cancelled"), timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation("Trip search {SearchId} was cancelled", search.Id);
        }
        catch (PlanningException ex)
        {
            search.Fail(ex.Message, timeProvider.GetUtcNow());
            search.ReportProgress(search.ProgressPercent, T.Get("progress.failed"), timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation("Trip search {SearchId} could not be planned: {Reason}", search.Id, ex.Message);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Trip search {SearchId} failed unexpectedly", search.Id);
            search.Fail(T.Get("error.unexpected"), timeProvider.GetUtcNow());
            search.ReportProgress(search.ProgressPercent, T.Get("progress.failed"), timeProvider.GetUtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }
}
