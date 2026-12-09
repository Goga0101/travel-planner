using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Features.TripPlans;
using TravelPlanner.Application.Planning;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;
using TravelPlanner.Infrastructure.Persistence;
using static TravelPlanner.UnitTests.TestData;

namespace TravelPlanner.UnitTests;

/// <summary>A flight to Istanbul may land at Sabiha Gökçen (SAW) although the destination lists Istanbul Airport (IST).</summary>
public class PlanAirportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Destination Istanbul()
    {
        var d = new Destination("istanbul", "Istanbul", "TR", "Turkey", 41.01, 28.98);
        d.Airports.Add(new Airport("IST", "Istanbul Airport", "Istanbul", "TR", 41.26, 28.74) { CityCode = "IST", DestinationId = d.Id });
        return d;
    }

    private static Airport SabihaGokcen() => new("SAW", "Sabiha Gokcen International Airport", "Istanbul", "TR", 40.90, 29.31) { CityCode = "IST" };

    /// <summary>Lands at SAW, flies home from IST.</summary>
    private static FlightOffer SplitFlight(FlightSearchRequest r)
    {
        var offer = Flight("TBS", "SAW", r.DepartureDate, r.ReturnDate, 200m);
        return offer with { Inbound = offer.Inbound with { DepartureAirport = "IST" } };
    }

    [Fact]
    public async Task Transfers_Use_The_Airports_The_Flights_Really_Use()
    {
        var transport = new FakeTransportProvider([new TransferOption { Mode = TransferMode.Taxi, Title = "Taxi", Provider = "Cab", Duration = TimeSpan.FromMinutes(40) }]);
        var engine = EngineFactory.Create(
            [new FakeFlightProvider(r => [SplitFlight(r)])],
            [new FakeAccommodationProvider(_ => [Stay("h1", 300m, lat: 41.0, lng: 29.0)])],
            [transport]);
        var request = EngineFactory.Request([Istanbul()]) with { CityAirports = [SabihaGokcen()] };

        var result = await engine.PlanAsync(request, null, Ct);

        var plan = result.Plans[0];
        Assert.Equal("SAW", plan.ArrivalAirport.IataCode);
        Assert.Equal("IST", plan.ReturnDepartureAirport.IataCode);
        var toStay = plan.Drafts.Single(d => d is { Type: PlanItemType.Transfer, Direction: TransferDirection.AirportToAccommodation });
        var toAirport = plan.Drafts.Single(d => d is { Type: PlanItemType.Transfer, Direction: TransferDirection.AccommodationToAirport });
        Assert.Contains("SAW", toStay.Title);
        Assert.Contains("IST", toAirport.Title);
        Assert.Equal("SAW", JsonSerializer.Deserialize<TransferItemDetails>(toStay.DetailsJson, AppJson.Options)!.AirportIata);
        Assert.Equal(2, transport.Calls); // routed from each airport
    }

    [Fact]
    public async Task Without_The_Citys_Other_Airports_The_Main_Airport_Is_Used()
    {
        var engine = EngineFactory.Create([new FakeFlightProvider(r => [SplitFlight(r)])], [new FakeAccommodationProvider(_ => [Stay("h1", 300m)])]);

        var result = await engine.PlanAsync(EngineFactory.Request([Istanbul()]), null, Ct);

        Assert.Equal("IST", result.Plans[0].ArrivalAirport.IataCode);
    }

    [Fact]
    public async Task A_Saved_Plan_Resolves_Its_Arrival_Airport_From_The_Airports_Table()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var istanbul = Istanbul();
        db.Destinations.Add(istanbul);
        db.Airports.Add(SabihaGokcen());
        var flight = SplitFlight(new FlightSearchRequest("TBS", "IST", new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 25), 1, "EUR", null, false, 10));
        var plan = new TripPlan(Guid.NewGuid(), istanbul.Id, new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 25), 1, "EUR", 1000m, false, Now);
        plan.Items.Add(new TripPlanItem
        {
            TripPlanId = plan.Id, Type = PlanItemType.Flight, Category = CostCategories.Flights, Title = "f", ProviderName = "FakeAir",
            RetrievedAtUtc = Now, Verification = VerificationStatus.Live,
            DetailsJson = AppJson.Serialize(new FlightItemDetails(flight.Outbound, flight.Inbound, 1, null, null, false, null, null))
        });
        db.TripPlans.Add(plan);
        await db.SaveChangesAsync(Ct);
        var loaded = await db.TripPlans.AsNoTracking().Include(p => p.Items).Include(p => p.Destination).ThenInclude(d => d!.Airports)
            .SingleAsync(p => p.Id == plan.Id, Ct);

        var airports = await PlanAirports.ResolveAsync(db, loaded, Ct);

        Assert.Equal("SAW", airports.Arrival!.IataCode);
        Assert.Equal(40.90, airports.Arrival.Latitude);
        Assert.Equal("IST", airports.Return!.IataCode);
    }

    [Theory]
    [InlineData(null, 2.17, 41.40, 2.19, true)]
    [InlineData(41.38, 2.17, null, null, true)]
    [InlineData(0.0, 0.0, 41.40, 2.19, true)]
    [InlineData(41.38, 2.17, 41.40, 2.19, false)]
    public void A_Hop_Needs_Both_Points(double? fromLat, double? fromLon, double? toLat, double? toLon, bool rejected)
    {
        var query = new GetHopRouteQuery(Guid.NewGuid(), fromLat, fromLon, null, toLat, toLon, null, new DateOnly(2026, 11, 21), new TimeOnly(10, 0));
        Assert.Equal(rejected, !new GetHopRouteValidator().Validate(query).IsValid);
    }

    [Fact]
    public void A_Hop_Needs_A_Date_And_Time()
    {
        var query = new GetHopRouteQuery(Guid.NewGuid(), 41.38, 2.17, null, 41.40, 2.19, null, null, null);
        var result = new GetHopRouteValidator().Validate(query);
        Assert.Contains(result.Errors, e => e.PropertyName == "Date");
        Assert.Contains(result.Errors, e => e.PropertyName == "Time");
    }
}
