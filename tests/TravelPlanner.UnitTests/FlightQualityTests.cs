using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Dtos;
using TravelPlanner.Application.Features.TripPlans;
using TravelPlanner.Application.Planning;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;
using TravelPlanner.Domain.ValueObjects;
using TravelPlanner.Infrastructure.Persistence;
using TravelPlanner.Infrastructure.Providers.Travelpayouts;
using static TravelPlanner.UnitTests.TestData;

namespace TravelPlanner.UnitTests;

/// <summary>A whole-window provider that offers one flight for every allowed departure/return pair.</summary>
internal sealed class FakeWindowProvider(Func<FlightWindowRequest, DateOnly, DateOnly, IReadOnlyList<FlightOffer>> generate) : IFlightWindowSearchProvider
{
    public List<FlightWindowRequest> Requests { get; } = [];
    public string Name => "FakeAir";
    public bool IsDemo => false;

    public Task<ProviderResult<IReadOnlyList<FlightOffer>>> SearchRoundTripAsync(FlightSearchRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(ProviderResult<IReadOnlyList<FlightOffer>>.Success(Name, []));

    public Task<ProviderResult<IReadOnlyList<FlightOffer>>> SearchWindowAsync(FlightWindowRequest request, CancellationToken cancellationToken)
    {
        lock (Requests) Requests.Add(request);
        var offers = new List<FlightOffer>();
        for (var d = request.EarliestDeparture; d <= request.LatestReturn; d = d.AddDays(1))
        for (var r = d.AddDays(1); r <= request.LatestReturn; r = r.AddDays(1))
            if (request.Fits(d, r)) offers.AddRange(generate(request, d, r));
        return Task.FromResult(ProviderResult<IReadOnlyList<FlightOffer>>.Success(Name, offers));
    }
}

public class TripLengthTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static FakeAccommodationProvider Stays() => new(r => [Stay($"{r.City}-a", 300)]);

    /// <summary>Longer trips cost a little more, so a long trip is only first when it is pinned.</summary>
    private static FakeWindowProvider Window() =>
        new((r, d, back) => [Flight(r.OriginIata, r.DestinationIata, d, back, 200 + 10 * (back.DayNumber - d.DayNumber))]);

    [Theory]
    [InlineData(5, 20, 30, 7)]   // a 5-day trip may last up to 7 days
    [InlineData(5, 20, 25, 6)]   // ... but not longer than the window
    [InlineData(29, 1, 30, 30)]  // ... nor 30 days
    public void Longest_Trip_Is_Two_Days_More_Within_The_Window_And_The_Cap(int duration, int from, int to, int expected) =>
        Assert.Equal(expected, FlightWindowRequest.LongestFor(duration, new DateOnly(2026, 11, from), new DateOnly(2026, 11, to)));

    [Fact]
    public void Window_Is_Exact_Only_When_Its_Length_Is_Allowed()
    {
        var request = new FlightWindowRequest("TBS", "FCO", new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 30), 5, 1, "EUR", null, false, 10, 7);
        Assert.False(request.IsExact(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 30))); // 11 days > 7
        Assert.True(request.Fits(new DateOnly(2026, 11, 22), new DateOnly(2026, 11, 28)));      // 7 days
        Assert.False(request.Fits(new DateOnly(2026, 11, 22), new DateOnly(2026, 11, 29)));     // 8 days
    }

    [Fact]
    public async Task Window_Search_Finds_Trips_Of_The_Duration_To_Two_Days_Longer()
    {
        var window = Window();
        var engine = EngineFactory.Create([window], [Stays()]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        var request = Assert.Single(window.Requests);
        Assert.Equal((5, 7), (request.DurationDays, request.LongestDays));
        Assert.All(result.Plans, p => Assert.InRange(p.Dates.DurationDays, 5, 7));
        Assert.Contains(result.Plans, p => p.Dates.DurationDays == 7);
        // The 11-day window itself is not a trip (a 5-day trip back on the 30th is).
        Assert.DoesNotContain(result.Plans, p => p.Dates == new TravelDates(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 30)));
        Assert.InRange(result.Plans[0].Dates.DurationDays, 5, 7);
    }

    [Fact]
    public async Task Exact_Window_Comes_First_When_Its_Length_Is_Allowed()
    {
        var engine = EngineFactory.Create([Window()], [Stays()]);
        var request = EngineFactory.Request([City("rome", "FCO")]) with { LatestReturn = new DateOnly(2026, 11, 26) }; // 7 days

        var result = await engine.PlanAsync(request, null, Ct);

        Assert.Equal(new TravelDates(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 26)), result.Plans[0].Dates);
        Assert.Contains(result.Plans, p => p.Dates.DurationDays == 5);
    }

    [Fact]
    public void Alternatives_Stay_Within_The_Allowed_Trip_Length()
    {
        var today = new DateOnly(2026, 10, 20);
        var window = FlightAlternativeFinder.Window(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 24), 5, today)!.Value;
        Assert.Equal((new DateOnly(2026, 11, 19), new DateOnly(2026, 11, 25), 5, 7), window);

        // A plan made before the limit (22 days for a 5-day search) still gets its own ±1 day alternatives.
        var old = FlightAlternativeFinder.Window(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 22), 5, today)!.Value;
        Assert.Equal((20, 24), (old.ShortestDays, old.LongestDays));
    }
}

public class AirportChangeTests
{
    // VIE → Bergamo, then from Malpensa → TBS: two Milan airports on one easyJet-prefixed itinerary.
    private const string MilanLink = "/search/VIE0302TBS1?t=U217985846001798605000000340VIEBGYMXPTBS_abc&search_date=15102026";

    private static FlightItinerary Leg(int minutes, IReadOnlyList<string>? via = null, int stops = 1, IReadOnlyList<string>? carriers = null)
    {
        var dep = new DateTime(2027, 2, 3, 6, 0, 0);
        return new FlightItinerary("VIE", "TBS", dep, dep.AddMinutes(minutes), TimeSpan.FromMinutes(minutes), stops, [], via, carriers);
    }

    private static FlightOffer Offer(FlightItinerary inbound) =>
        Flight("TBS", "VIE", new DateOnly(2027, 1, 30), new DateOnly(2027, 2, 3), 200) with { Inbound = inbound, IncludedCheckedBags = null };

    [Fact]
    public void One_Way_Fare_Takes_Its_Own_Carriers_Connections_And_Search_Date()
    {
        var ticket = JsonSerializer.Deserialize<TravelpayoutsTicket>($$"""
            { "origin": "VIE", "destination": "TBS", "origin_airport": "VIE", "destination_airport": "TBS", "price": 120, "airline": "FR",
              "flight_number": 1234, "departure_at": "2027-02-03T06:00:00+01:00", "transfers": 1, "duration_to": 340, "link": "{{MilanLink}}" }
            """)!;

        var fare = TravelpayoutsFlightProvider.ToFare(ticket, Now)!;

        Assert.Equal(["FR", "U2"], fare.AllCarriers);
        Assert.Equal(["BGY", "MXP"], fare.Via);
        Assert.Equal(1, fare.Transfers);
        Assert.Equal(new DateTimeOffset(2026, 10, 15, 0, 0, 0, TimeSpan.Zero), fare.FoundAtUtc);
    }

    [Fact]
    public void More_Connection_Airports_Than_Stops_Is_A_Change_Of_Airport()
    {
        Assert.True(Leg(340, ["BGY", "MXP"]).AirportChange);
        Assert.False(Leg(340, ["MXP"]).AirportChange);
        Assert.False(Leg(340).AirportChange);

        var dep = new DateTime(2027, 2, 3, 6, 0, 0);
        var segments = new[]
        {
            new FlightSegment("FR", "FR1", "VIE", "BGY", dep, dep.AddHours(1), TimeSpan.FromHours(1)),
            new FlightSegment("U2", "U22", "MXP", "TBS", dep.AddHours(6), dep.AddHours(10), TimeSpan.FromHours(4))
        };
        Assert.True(new FlightItinerary("VIE", "TBS", dep, dep.AddHours(10), TimeSpan.FromHours(10), 1, segments).AirportChange);
    }

    [Fact]
    public void Leg_Shows_Its_Own_Carriers_And_The_Change_Of_Airport()
    {
        var dto = DtoMapper.Leg(Leg(340, ["BGY", "MXP"], carriers: ["FR", "U2"]), "VF", AirportLookup.Empty);

        Assert.Equal(["FR", "U2"], dto.Carriers);
        Assert.True(dto.AirportChange);
        Assert.Equal(1, dto.Stops);
        Assert.Equal(["VF"], DtoMapper.Leg(Leg(200, stops: 0), "VF", AirportLookup.Empty).Carriers); // nothing better known
    }

    [Fact]
    public void Change_Of_Airport_Is_Risky_And_Dropped_When_Too_Short_To_Make()
    {
        var prefs = new TripPreferences();
        var quick = Offer(Leg(340, ["BGY", "MXP"]));   // 5 h 40 including Bergamo → Malpensa: impossible
        var slow = Offer(Leg(600, ["BGY", "MXP"]));    // 10 h: possible
        var unknown = Offer(Leg(340, ["BGY", "MXP"]) with { Duration = null });

        Assert.True(quick.IsSelfTransfer);
        Assert.False(FlightFilter.Matches(quick, prefs, Now));
        Assert.False(FlightFilter.Matches(unknown, prefs, Now));
        Assert.True(FlightFilter.Matches(slow, prefs, Now));
        Assert.False(Offer(Leg(340, ["MUC"])).IsSelfTransfer);
    }

    [Fact]
    public void Round_Trip_Ticket_That_Claims_Non_Stop_Through_Other_Airports_Counts_Them_And_Keeps_Its_Find_Date()
    {
        const string json = """
        { "success": true, "currency": "eur", "data": [
          { "origin": "TBS", "destination": "VIE", "origin_airport": "TBS", "destination_airport": "VIE", "price": 150, "airline": "VF",
            "flight_number": 10, "departure_at": "2027-01-30T08:00:00+04:00", "return_at": "2027-02-03T06:00:00+01:00",
            "transfers": 0, "return_transfers": 0, "duration_to": 400, "duration_back": 600, "found_at": "2026-10-18T10:00:00Z",
            "link": "/search/x?t=VF17985846001798605000000340TBSISTVIE17990000001799020400000340VIEBGYMXPTBS_h" }
        ]}
        """;
        var offer = Assert.Single(new TravelpayoutsFlightOfferMapper(new TravelpayoutsOptions())
            .MapAll(JsonSerializer.Deserialize<TravelpayoutsPricesResponse>(json)!, 1, "EUR", Now));

        Assert.Equal(1, offer.Outbound.Stops);
        Assert.Equal(2, offer.Inbound.Stops);
        Assert.False(offer.Inbound.AirportChange);
        Assert.Empty(offer.Outbound.Segments); // not a non-stop flight after all
        Assert.Equal(new DateTimeOffset(2026, 10, 18, 10, 0, 0, TimeSpan.Zero), offer.RetrievedAtUtc);
    }
}

public class LongFlightRankingTests
{
    private static ScoreInput Input(decimal cost, int legMinutes, IReadOnlyList<string>? via = null)
    {
        var f = Flight("TBS", "SYD", new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 28), 100);
        var duration = TimeSpan.FromMinutes(legMinutes);
        f = f with
        {
            Outbound = f.Outbound with { Duration = duration, Stops = 1, Segments = [], Via = via ?? ["DXB"] },
            Inbound = f.Inbound with { Duration = duration, Stops = 1, Segments = [], Via = ["DXB"] }
        };
        return new ScoreInput(cost, 3000m, f, Stay("x", 100), TimeSpan.FromMinutes(30), false);
    }

    [Fact]
    public void Legs_Of_A_Day_Lose_To_Short_Ones_Even_When_Cheaper()
    {
        var scores = PlanScorer.Score([Input(900, 22 * 60), Input(1000, 6 * 60)], new RankingWeights());

        Assert.True(scores[1].Score > scores[0].Score);
        Assert.True(scores[0].Breakdown["longFlightPenalty"] < 0);
        Assert.DoesNotContain("longFlightPenalty", scores[1].Breakdown.Keys);
        Assert.InRange(scores[0].Score, 0m, 100m);
    }

    [Fact]
    public void Long_Haul_Plans_Keep_Their_Order_Among_Themselves()
    {
        var scores = PlanScorer.Score([Input(900, 20 * 60), Input(1200, 26 * 60)], new RankingWeights());
        Assert.True(scores[0].Score > scores[1].Score);
        Assert.True(scores[1].Score > 0);
    }

    [Fact]
    public void Change_Of_Airport_Is_Penalized()
    {
        var scores = PlanScorer.Score([Input(1000, 10 * 60, via: ["BGY", "MXP"]), Input(1000, 10 * 60)], new RankingWeights());

        Assert.True(scores[1].Score > scores[0].Score);
        Assert.True(scores[0].Breakdown["airportChangePenalty"] < 0);
        Assert.Equal(scores[0].Score, scores[0].Breakdown.Values.Sum(), 1);
    }
}

public class CheckedBaggageEstimateTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly BudgetOptions Options = new();

    private static FlightOffer Ryanair(int? bags = null) =>
        Flight("TBS", "BGY", new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 24), 100, bags: bags) is var f
            ? f with
            {
                Outbound = f.Outbound with { Segments = [f.Outbound.Segments[0] with { CarrierCode = "FR" }] },
                Inbound = f.Inbound with { Segments = [f.Inbound.Segments[0] with { CarrierCode = "FR" }] }
            }
            : null!;

    [Fact]
    public void Low_Cost_Fare_Without_A_Known_Bag_Gets_An_Estimated_Fee_Each_Way_For_Everyone()
    {
        var line = PlanItemDraftFactory.CheckedBaggage(Ryanair(), 2, Options, Now)!;

        Assert.Equal(PlanItemType.BaggageEstimate, line.Type);
        Assert.Equal(CostCategories.CheckedBaggage, line.Category);
        Assert.Equal(160m, line.Amount); // 40 out + 40 back, two people
        Assert.Equal("EUR", line.Currency);
        Assert.Equal(VerificationStatus.Estimate, line.Verification);
        Assert.True(line.IncludedInTotal);
        Assert.Contains("FR", line.Summary);
    }

    [Fact]
    public void No_Estimate_When_A_Bag_Is_Included_Or_The_Airline_Usually_Includes_One()
    {
        Assert.Null(PlanItemDraftFactory.CheckedBaggage(Ryanair(bags: 1), 1, Options, Now));
        Assert.Null(PlanItemDraftFactory.CheckedBaggage(Flight("TBS", "VIE", new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 24), 300, bags: null), 1, Options, Now));
    }

    [Fact]
    public void Every_Separate_Ticket_Needs_Its_Own_Bag()
    {
        var offer = Flight("TBS", "BCN", new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 24), 200, bags: null) with
        {
            Tickets =
            [
                new FlightTicket(false, "KUT", "BGY", default, null, 0, "W6", 40, "EUR", null),
                new FlightTicket(false, "BGY", "BCN", default, null, 0, "FR", 20, "EUR", null),
                new FlightTicket(true, "BCN", "TBS", default, null, 1, "OS", 140, "EUR", null)
            ]
        };

        Assert.Equal(80m, PlanItemDraftFactory.CheckedBaggage(offer, 1, Options, Now)!.Amount);
    }

    [Fact]
    public async Task Plans_Count_The_Bag_Estimate_When_A_Bag_Is_Wanted()
    {
        var flights = new FakeFlightProvider(r => [Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 200, bags: null)]);
        var budget = new BudgetOptions { CheckedBagFees = { ["XX"] = 30m } };
        var engine = EngineFactory.Create([flights], [new FakeAccommodationProvider(r => [Stay("a", 300)])], budget: budget);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")], travelers: 2,
            preferences: new TripPreferences { IncludeCheckedBaggage = true }), null, Ct);

        var plan = result.Plans[0];
        var bags = plan.Budget.Lines.Single(l => l.Draft.Type == PlanItemType.BaggageEstimate);
        Assert.Equal(120m, bags.ConvertedAmount); // 30 each way, two travellers
        Assert.Equal(200m + 300m + 120m, plan.Budget.TotalEstimatedCost);
        Assert.Equal(120m, plan.Budget.CategoryTotals[CostCategories.CheckedBaggage]);
    }
}

public class FareFreshnessTests
{
    [Fact]
    public void Found_Date_Comes_From_The_Fare_Not_From_Now()
    {
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateTimeOffset(2026, 12, 6, 8, 30, 0, TimeSpan.Zero),
            TravelpayoutsFlightOfferMapper.FoundAt("2026-12-06T08:30:00Z", "/search/x?search_date=09122026", now));
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero),
            TravelpayoutsFlightOfferMapper.FoundAt(null, "/search/TBS1501VIE?t=x_h&search_date=02122026", now));
        Assert.Equal(now, TravelpayoutsFlightOfferMapper.FoundAt(null, "/search/x?t=y", now));
        Assert.Equal(now, TravelpayoutsFlightOfferMapper.FoundAt("2027-01-01T00:00:00Z", null, now)); // never in the future
    }
}

public class StayDatesTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public void Overnight_Flight_Moves_The_Check_In_To_The_Arrival_Day()
    {
        var trip = new TravelDates(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 24));
        var overnight = Flight("TBS", "BCN", trip.Departure, trip.Return, 200, departureHour: 22, durationMinutes: 300);
        var sameDay = Flight("TBS", "BCN", trip.Departure, trip.Return, 200);

        Assert.Equal(new TravelDates(new DateOnly(2026, 11, 21), new DateOnly(2026, 11, 24)), StayDates.For(trip, overnight.Outbound, overnight.Inbound));
        Assert.Equal(trip, StayDates.For(trip, sameDay.Outbound, sameDay.Inbound));
        Assert.Equal(trip, StayDates.For(trip, sameDay.Outbound with { ArrivalLocal = null }, sameDay.Inbound));
    }

    [Fact]
    public async Task Hotel_Is_Searched_And_Priced_From_The_Arrival_Day()
    {
        var flights = new FakeFlightProvider(r => [Flight(r.OriginIata, r.DestinationIata, r.DepartureDate, r.ReturnDate, 200, departureHour: 22, durationMinutes: 300)]);
        var stays = new FakeAccommodationProvider(r => [Stay("a", 300)]);
        var engine = EngineFactory.Create([flights], [stays]);

        var result = await engine.PlanAsync(EngineFactory.Request([City("rome", "FCO")]), null, Ct);

        Assert.All(stays.Requests, r => Assert.Equal(3, r.Nights)); // 5-day trip, landing the next morning
        var plan = result.Plans[0];
        Assert.Equal(4, plan.Dates.Nights);
        var stay = JsonSerializer.Deserialize<AccommodationItemDetails>(plan.Drafts.Single(d => d.Type == PlanItemType.Accommodation).DetailsJson, AppJson.Options)!;
        Assert.Equal(plan.Dates.Departure.AddDays(1), stay.CheckIn);
        Assert.Equal(3, stay.Nights);
    }
}

public class FlightAlternativesTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Current_Price_Is_Never_Compared_In_Another_Currency()
    {
        var item = new TripPlanItem { Type = PlanItemType.Flight, Category = "Flights", Title = "f", ProviderName = "x", Price = 100m, Currency = "USD" };
        var withRate = new CurrencyConversionContext(new FakeRates(new ExchangeRate("USD", "EUR", 0.5m, "test", Now)), "EUR");
        var withoutRate = new CurrencyConversionContext(new FakeRates(), "EUR");

        Assert.Equal(50m, await FlightAlternativeFinder.PriceInPlanCurrencyAsync(item, "EUR", withRate, Ct));
        Assert.Null(await FlightAlternativeFinder.PriceInPlanCurrencyAsync(item, "EUR", withoutRate, Ct));
    }

    [Fact]
    public async Task Provider_That_Hangs_Times_Out_As_A_Failure()
    {
        var result = await FlightAlternativeFinder.WithTimeoutAsync(async token =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return ProviderResult<IReadOnlyList<FlightOffer>>.Success("x", []);
        }, "x", TimeSpan.FromMilliseconds(50), Ct);

        Assert.False(result.Succeeded);
        Assert.Equal(ProviderErrorKind.Timeout, result.Error);
    }

    [Fact]
    public void Nights_Follow_The_Arrival_Day()
    {
        var overnight = Flight("TBS", "BCN", new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 24), 200, departureHour: 22, durationMinutes: 300);
        Assert.Equal(3, FlightAlternativeFinder.StayNights(new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 24), overnight.Outbound, overnight.Inbound));
    }

    [Fact]
    public async Task Choosing_The_Same_Flight_Twice_Reuses_Its_Plan()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var destination = City("rome", "FCO");
        var search = new TripSearch("TBS", new DateOnly(2026, 11, 15), new DateOnly(2026, 11, 30), 5, 1, 1000m, "EUR", DestinationMode.Manual,
            new TripPreferences(), DataMode.Live, Now);
        db.Destinations.Add(destination);
        db.TripSearches.Add(search);
        var plan = new TripPlan(search.Id, destination.Id, new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 24), 1, "EUR", 1000m, false, Now) { Rank = 1 };
        var current = Flight("TBS", "FCO", plan.DepartureDate, plan.ReturnDate, 300);
        PlanEntityFactory.ApplyBudget(plan, BudgetCalculator.Calculate(1000m, "EUR", [PlanItemDraftFactory.Flight(current, 1)],
            new Dictionary<string, ExchangeRate>()), LinkPolicy());
        db.TripPlans.Add(plan);
        await db.SaveChangesAsync(Ct);

        var provider = new FakeWindowProvider((r, d, back) => [Flight(r.OriginIata, r.DestinationIata, d, back, 250)]);
        var handler = new SwitchPlanFlightHandler(db, [provider], [], new NoSearchLinks(), new FakeRates(), LinkPolicy(),
            Microsoft.Extensions.Options.Options.Create(new PlanningOptions()), Microsoft.Extensions.Options.Options.Create(new BudgetOptions()),
            new FixedTimeProvider(Now));
        var day = new DateOnly(2026, 11, 21);
        var back = new DateOnly(2026, 11, 25);
        var command = new SwitchPlanFlightCommand(plan.Id, day, back, Flight("TBS", "FCO", day, back, 250).Signature);

        var first = await handler.Handle(command, Ct);
        var second = await handler.Handle(command, Ct);

        Assert.Equal(first, second);
        Assert.Equal(2, await db.TripPlans.CountAsync(Ct));
        Assert.Equal(2, (await db.TripPlans.SingleAsync(p => p.Id == first, Ct)).Rank);
    }
}
