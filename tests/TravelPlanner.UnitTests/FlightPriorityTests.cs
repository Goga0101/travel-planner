using TravelPlanner.Application.Common;
using TravelPlanner.Application.Planning;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Enums;
using Xunit;

namespace TravelPlanner.UnitTests;

public sealed class FlightPriorityTests
{
    private static FlightItinerary Leg(double hours)
    {
        var dep = new DateTime(2027, 2, 11, 8, 0, 0);
        return new FlightItinerary("TBS", "IST", dep, dep.AddHours(hours), TimeSpan.FromHours(hours), hours > 3 ? 1 : 0, []);
    }

    private static FlightOffer Offer(string id, decimal price, double outHours, double backHours) => new()
    {
        Provider = "Aviasales", Signature = id, TotalPrice = price, Currency = "EUR",
        Outbound = Leg(outHours), Inbound = Leg(backHours),
        Verification = VerificationStatus.Cached, RetrievedAtUtc = DateTimeOffset.UnixEpoch
    };

    private static readonly FlightOffer Direct = Offer("direct", 300, 3, 3);
    private static readonly FlightOffer OneStop = Offer("one-stop", 220, 6, 7);
    private static readonly FlightOffer LongWait = Offer("long-wait", 150, 22, 9);

    [Fact]
    public void Balanced_Drops_Trips_With_Very_Long_Waits()
    {
        var kept = FlightPriorityRules.DropDetours([Direct, OneStop, LongWait], FlightPriority.Balanced);
        Assert.Equal(["direct", "one-stop"], kept.Select(o => o.Signature));
    }

    [Fact]
    public void Cheapest_Keeps_Everything_And_Fastest_Only_Quick_Trips()
    {
        Assert.Equal(3, FlightPriorityRules.DropDetours([Direct, OneStop, LongWait], FlightPriority.Cheapest).Count);
        Assert.Equal(["direct", "one-stop"], FlightPriorityRules.DropDetours([Direct, OneStop, LongWait], FlightPriority.Fastest).Select(o => o.Signature));
    }

    [Fact]
    public void No_Trip_Takes_More_Than_A_Day_On_The_Way_When_A_Shorter_One_Exists()
    {
        var farAway = Offer("far", 500, 14, 14);
        var dayLong = Offer("day-long", 380, 32, 15);
        Assert.Equal(["far"], FlightPriorityRules.DropDetours([farAway, dayLong], FlightPriority.Balanced).Select(o => o.Signature));
    }

    [Fact]
    public void When_No_Ticket_Is_Quick_Both_Ways_The_Closest_Ones_Stay()
    {
        var quickOut = Offer("quick-out", 200, 4.6, 26.8);
        var quickBack = Offer("quick-back", 210, 27.6, 4.2);
        var balanced = Offer("balanced", 260, 14.5, 15.3);
        Assert.Equal(["balanced"], FlightPriorityRules.DropDetours([quickOut, quickBack, balanced], FlightPriority.Balanced).Select(o => o.Signature));
    }

    [Fact]
    public void Nothing_Is_Dropped_When_Every_Trip_Is_Long()
    {
        Assert.Single(FlightPriorityRules.DropDetours([LongWait], FlightPriority.Fastest));
    }

    [Theory]
    [InlineData(FlightPriority.Cheapest, "long-wait", "one-stop", "direct")]
    [InlineData(FlightPriority.Balanced, "direct", "one-stop", "long-wait")]
    [InlineData(FlightPriority.Fastest, "direct", "one-stop", "long-wait")]
    public void Flights_Are_Ordered_By_Price_Time_Or_Both(FlightPriority priority, string first, string second, string third)
    {
        var order = FlightPriorityRules.Order([(Direct, 300m), (OneStop, 220m), (LongWait, 150m)], priority);
        Assert.Equal([first, second, third], order.Select(x => x.Flight.Signature));
    }

    [Fact]
    public void Fastest_Weighs_The_Flight_More_Than_The_Cost()
    {
        var configured = new RankingWeights();
        var fastest = FlightPriorityRules.Weights(configured, FlightPriority.Fastest);
        var cheapest = FlightPriorityRules.Weights(configured, FlightPriority.Cheapest);
        Assert.True(fastest.Flight > fastest.Cost);
        Assert.True(cheapest.Cost > configured.Cost && cheapest.Flight < configured.Flight);
        Assert.Same(configured, FlightPriorityRules.Weights(configured, FlightPriority.Balanced));
    }
}

public sealed class AutoDestinationsTests
{
    private static TravelPlanner.Domain.Entities.Destination City(string name, string iata, int popularity, string country = "")
    {
        var d = new TravelPlanner.Domain.Entities.Destination(name.ToLowerInvariant(), name, country, "X", 0, 0) { Popularity = popularity };
        d.Airports.Add(new TravelPlanner.Domain.Entities.Airport(iata, name, name, "XX", 0, 0));
        return d;
    }

    private static readonly TravelPlanner.Domain.Entities.Destination[] Catalog =
    [
        City("Paris", "CDG", 98, "FR"), City("London", "LHR", 97, "GB"), City("Antalya", "AYT", 81, "TR"), City("Baku", "GYD", 71, "AZ"), City("Sydney", "SYD", 70, "AU")
    ];

    [Fact]
    public void Without_Fares_The_Most_Popular_Cities_Are_Searched()
    {
        Assert.Equal(["Paris", "London"], AutoDestinations.Pick(Catalog, new Dictionary<string, decimal>(), 2, 2000, 2).Select(d => d.City));
    }

    [Fact]
    public void Cheap_Fares_Bring_Other_Tourist_Cities_Forward_And_Unreachable_Ones_Go_Last()
    {
        var fares = new Dictionary<string, decimal> { ["CDG"] = 250, ["LHR"] = 300, ["AYT"] = 60, ["GYD"] = 50, ["SYD"] = 900 };
        var picked = AutoDestinations.Pick(Catalog, fares, 5, 2000, 2).Select(d => d.City).ToList();
        Assert.Equal(["Baku", "Antalya"], picked.Take(2));
        Assert.Equal("Sydney", picked[^1]);
    }

    [Fact]
    public void At_Most_Two_Cities_Of_A_Country_While_Others_Are_Left()
    {
        TravelPlanner.Domain.Entities.Destination[] catalog =
            [City("Rome", "FCO", 96, "IT"), City("Milan", "MXP", 82, "IT"), City("Venice", "VCE", 79, "IT"), City("Malta", "MLA", 66, "MT")];
        Assert.Equal(["Rome", "Milan", "Malta"], AutoDestinations.Pick(catalog, new Dictionary<string, decimal>(), 3, 2000, 1).Select(d => d.City));
        Assert.Equal(4, AutoDestinations.Pick(catalog, new Dictionary<string, decimal>(), 4, 2000, 1).Count);
    }
}
