using TravelPlanner.Application.Common;
using TravelPlanner.Application.Planning;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;
using static TravelPlanner.UnitTests.TestData;

namespace TravelPlanner.UnitTests;

public class TripPlanningEngineTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static FakeFlightProvider PricedFlights(Func<string, decimal> priceFor) =>
        new(r => [Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, priceFor(r.DestinationIata))]);

    private static FakeAccommodationProvider Stays(decimal price) =>
        new(r => [Stay($"{r.City}-a", price), Stay($"{r.City}-b", price + 100, stars: 4)]);

    [Fact]
    public async Task Automatic_Mode_Returns_Ranked_Plans_Within_Budget()
    {
        var destinations = new[] { City("vienna", "VIE"), City("rome", "FCO"), City("paris", "CDG") };
        var prices = new Dictionary<string, decimal> { ["VIE"] = 200, ["FCO"] = 250, ["CDG"] = 900 };
        var engine = EngineFactory.Create([PricedFlights(d => prices[d])], [Stays(300)]);

        var result = await engine.PlanAsync(EngineFactory.Request(destinations), null, Ct);

        Assert.True(result.AnyWithinBudget);
        Assert.NotEmpty(result.Plans);
        Assert.All(result.Plans, p => Assert.True(p.Budget.IsAffordable));
        Assert.DoesNotContain(result.Plans, p => p.Destination.Code == "paris"); // 900 flight + 300 stay > 1000
        // The exact window (20 → 30 Nov) first, then by score.
        var exact = new TravelPlanner.Domain.ValueObjects.TravelDates(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 30));
        var ordered = result.Plans.OrderBy(p => p.Dates == exact ? 0 : 1).ThenByDescending(p => p.Score!.Score).ToList();
        Assert.Equal(ordered.Select(p => p.Score), result.Plans.Select(p => p.Score));
        Assert.Contains(result.Plans, p => p.Destination.Code == "vienna");
    }

    [Fact]
    public async Task Manual_Mode_Only_Searches_Selected_Destinations()
    {
        var flights = PricedFlights(_ => 200);
        var engine = EngineFactory.Create([flights], [Stays(300)]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        Assert.All(flights.Requests, r => Assert.Equal("FCO", r.DestinationIata));
        Assert.All(result.Plans, p => Assert.Equal("rome", p.Destination.Code));
    }

    [Fact]
    public async Task Window_Longer_Than_The_Allowed_Trip_Is_Not_Pinned_And_Plans_Last_The_Duration()
    {
        var stays = Stays(300);
        var engine = EngineFactory.Create([PricedFlights(_ => 200)], [stays]);

        // Window 20 → 30 Nov (11 days), duration 5 days: trips of 5 to 7 days only, so the 11-day window is no plan.
        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        Assert.NotEmpty(result.Plans);
        Assert.All(result.Plans, p => Assert.InRange(p.Dates.DurationDays, 5, 7));
        Assert.All(stays.Requests, r => Assert.InRange(r.Nights, 4, 6));
        Assert.Equal(result.Plans.OrderByDescending(p => p.Score!.Score).Select(p => p.Score), result.Plans.Select(p => p.Score));
    }

    [Fact]
    public async Task Accommodation_Is_Searched_Once_Per_Destination_And_Dates()
    {
        var flights = new FakeFlightProvider(r =>
        [
            Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 200, departureHour: 7),
            Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 220, departureHour: 12),
            Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 260, departureHour: 18)
        ]);
        var stays = Stays(300);
        // MaxPlans = destinations × MaxPlansPerDestination: no extra room, so the per-destination limits apply.
        var options = new PlanningOptions { MaxCombosPerDestinationForAccommodation = 2, MaxFlightsPerCandidate = 3, MaxPlans = 4 };
        var engine = EngineFactory.Create([flights], [stays], options: options);

        await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO"), City("vienna", "VIE")]), null, Ct);

        var keys = stays.Requests.Select(r => r.CacheKey).ToList();
        Assert.Equal(keys.Count, keys.Distinct().Count());
        Assert.True(stays.Calls <= 2 * 2); // destinations × MaxCombosPerDestinationForAccommodation
    }

    [Fact]
    public async Task Single_Destination_Gets_A_Plan_Per_Date_And_Flight()
    {
        var flights = new FakeFlightProvider(r =>
        [
            Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 200, departureHour: 7),
            Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 220, departureHour: 12)
        ]);
        var engine = EngineFactory.Create([flights], [Stays(300)], options: new PlanningOptions { MaxPlans = 40 });

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        // Seven departure days in the window, two flights each: far more than the two plans a wide search keeps per city.
        Assert.True(result.Plans.Count > 7, $"{result.Plans.Count} plans");
        Assert.True(result.Plans.Select(p => p.Dates.Departure).Distinct().Count() > 2);
        Assert.Equal(result.Plans.Count, result.Plans.Select(p => p.Flight.Signature).Distinct().Count());
    }

    [Fact]
    public async Task Flight_Requests_Are_Capped()
    {
        var flights = PricedFlights(_ => 200);
        var destinations = Enumerable.Range(0, 10).Select(i => City($"city{i}", $"C{i:D2}")).ToList();
        var engine = EngineFactory.Create([flights], [Stays(300)], options: new PlanningOptions { MaxFlightSearches = 15 });

        var result = await engine.PlanAsync(EngineFactory.Request(destinations), null, Ct);

        Assert.True(flights.Calls <= 15);
        Assert.Contains(result.Warnings, w => w.StartsWith("Request limit"));
    }

    [Fact]
    public async Task Over_Budget_Returns_Labelled_Fallback_Not_Affordable_Plans()
    {
        var engine = EngineFactory.Create([PricedFlights(_ => 700)], [Stays(600)]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        Assert.False(result.AnyWithinBudget);
        Assert.NotEmpty(result.Plans);
        Assert.All(result.Plans, p => Assert.Equal(BudgetFitStatus.OverBudget, p.Budget.Fit));
    }

    [Fact]
    public async Task Flights_Alone_Over_Budget_Skip_Accommodation_Search()
    {
        var stays = Stays(100);
        var engine = EngineFactory.Create([PricedFlights(_ => 1500)], [stays]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        Assert.Equal(0, stays.Calls);
        Assert.False(result.AnyWithinBudget);
        Assert.All(result.Plans, p => Assert.Equal(BudgetFitStatus.OverBudget, p.Budget.Fit));
    }

    [Fact]
    public async Task Expired_Flight_Offers_Are_Ignored()
    {
        var flights = new FakeFlightProvider(r => [Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 100, expires: Now.AddMinutes(-1))]);
        var engine = EngineFactory.Create([flights], [Stays(100)]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        Assert.Empty(result.Plans);
        Assert.Contains(result.Warnings, w => w.Contains("No round-trip flights"));
    }

    [Fact]
    public async Task Missing_Accommodation_Provider_Produces_Incomplete_Plans()
    {
        var engine = EngineFactory.Create([PricedFlights(_ => 200)]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        Assert.NotEmpty(result.Plans);
        Assert.All(result.Plans, p =>
        {
            Assert.Equal(BudgetFitStatus.WithinBudgetIncomplete, p.Budget.Fit);
            Assert.Contains(CostCategories.Accommodation, p.Budget.MissingCategories);
            Assert.Contains(p.Drafts, d => d is { Type: PlanItemType.Accommodation, Verification: VerificationStatus.Unavailable });
        });
        Assert.Contains(result.Warnings, w => w.Contains("exact hotel prices"));
    }

    [Fact]
    public async Task No_Flight_Provider_Fails_With_Clear_Message()
    {
        var engine = EngineFactory.Create([]);

        var ex = await Assert.ThrowsAsync<PlanningException>(() => engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct));
        Assert.Contains("No flight data provider", ex.Message);
    }

    [Fact]
    public async Task Provider_Failures_Become_Aggregated_Warnings()
    {
        var failing = new FakeFlightProvider(_ => [], "BrokenAir") { FailWith = ProviderErrorKind.RateLimited };
        var engine = EngineFactory.Create([failing, PricedFlights(_ => 200)], [Stays(200)]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        Assert.NotEmpty(result.Plans);
        Assert.Single(result.Warnings, w => w.Contains("BrokenAir") && w.Contains("rate-limited"));
    }

    [Fact]
    public async Task Preferences_Filter_Flights_And_Accommodation()
    {
        var flights = new FakeFlightProvider(r =>
        [
            Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 150, stops: 2),
            Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 300, stops: 0)
        ]);
        var stays = new FakeAccommodationProvider(_ => [Stay("cheap", 100, stars: 2), Stay("nice", 300, stars: 4)]);
        var engine = EngineFactory.Create([flights], [stays]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")],
            preferences: new TripPreferences { MaxStops = 0, MinAccommodationStars = 4 }), null, Ct);

        Assert.All(result.Plans, p =>
        {
            Assert.Equal(0, p.Flight.MaxStops);
            Assert.Equal("nice", p.Accommodation!.PropertyId);
        });
    }

    [Fact]
    public async Task Transfers_Are_Added_For_Finalists_With_Cheapest_Known_Cost()
    {
        var transport = new FakeTransportProvider(
        [
            new TransferOption { Mode = TransferMode.PublicTransport, Title = "Bus", Provider = "FakeRoutes", Duration = TimeSpan.FromMinutes(40),
                EstimatedCost = 3m, CostCurrency = "EUR", CostIsPerPerson = true, CostVerification = VerificationStatus.Estimate },
            new TransferOption { Mode = TransferMode.Drive, Title = "Road", Provider = "FakeRoutes", Duration = TimeSpan.FromMinutes(25), DistanceMeters = 20000 }
        ]);
        var engine = EngineFactory.Create([PricedFlights(_ => 200)], [Stays(300)], [transport]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")], travelers: 2), null, Ct);

        var plan = result.Plans[0];
        var transfers = plan.Drafts.Where(d => d.Type == PlanItemType.Transfer).ToList();
        Assert.Equal(2, transfers.Count);
        Assert.All(transfers, t => Assert.Equal(6m, t.Amount)); // 3 EUR × 2 travellers
        Assert.Equal(BudgetFitStatus.WithinBudget, plan.Budget.Fit);
        Assert.Equal(TimeSpan.FromMinutes(25), plan.TransferDuration);
    }

    [Fact]
    public async Task Prices_In_Other_Currency_Without_Rate_Are_Not_Treated_As_Affordable()
    {
        var flights = new FakeFlightProvider(r => [Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 200, currency: "USD")]);
        var engine = EngineFactory.Create([flights], [Stays(300)]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        Assert.Empty(result.Plans);
        Assert.Contains(result.Warnings, w => w.Contains("could not be converted"));
    }

    [Fact]
    public async Task Prices_In_Other_Currency_Are_Converted_With_Recorded_Rate()
    {
        var flights = new FakeFlightProvider(r => [Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 200, currency: "USD")]);
        var rates = new FakeRates(new ExchangeRate("USD", "EUR", 0.5m, "ECB test", Now));
        var engine = EngineFactory.Create([flights], [Stays(300)], rates: rates);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        var flightLine = result.Plans[0].Budget.Lines.Single(l => l.Draft.Type == PlanItemType.Flight);
        Assert.Equal(100m, flightLine.ConvertedAmount);
        Assert.Equal("ECB test", flightLine.Rate!.Source);
    }

    [Fact]
    public async Task Reports_Progress()
    {
        var reports = new List<int>();
        var engine = EngineFactory.Create([PricedFlights(_ => 200)], [Stays(300)]);

        await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), p => { lock (reports) reports.Add(p.Percent); return Task.CompletedTask; }, Ct);

        Assert.Contains(95, reports);
        Assert.All(reports, p => Assert.InRange(p, 0, 100));
    }
}
