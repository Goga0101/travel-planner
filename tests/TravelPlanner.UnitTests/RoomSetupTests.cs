using TravelPlanner.Application.Features.TripPlans;
using Xunit;

namespace TravelPlanner.UnitTests;

public sealed class RoomSetupTests
{
    [Theory]
    [InlineData(1, 1, 1)]
    [InlineData(2, 1, 2)]
    [InlineData(3, 2, 3)]
    [InlineData(4, 2, 4)]
    [InlineData(5, 3, 5)]
    public void Travelers_Share_Double_Rooms_By_Default(int travelers, int rooms, int guests) =>
        Assert.Equal(new RoomSetup(rooms, guests), RoomSetup.For(travelers));

    [Fact]
    public void A_Family_Room_Holds_Everyone() => Assert.Equal(new RoomSetup(1, 4), RoomSetup.For(4, rooms: 1));

    [Fact]
    public void Larger_Rooms_Add_At_Most_One_Place_Per_Room()
    {
        Assert.Equal(new RoomSetup(1, 3), RoomSetup.For(2, rooms: 1, guests: 3));
        Assert.Equal(new RoomSetup(2, 6), RoomSetup.For(4, rooms: 2, guests: 9));
    }

    [Fact]
    public void Requests_Outside_The_Party_Are_Clamped()
    {
        Assert.Equal(new RoomSetup(2, 2), RoomSetup.For(2, rooms: 5));
        Assert.Equal(new RoomSetup(2, 4), RoomSetup.For(4, rooms: 2, guests: 1));
        Assert.Equal(new RoomSetup(1, 1), RoomSetup.For(0, rooms: 0, guests: 0));
    }
}

public sealed class AviasalesLinksTests
{
    [Theory]
    [InlineData("https://www.aviasales.com/search/TBS1102IST15021?t=PC1&marker=7", 2, "https://www.aviasales.com/search/TBS1102IST15022?t=PC1&marker=7")]
    [InlineData("https://www.aviasales.com/search/TBS1102IST15021", 4, "https://www.aviasales.com/search/TBS1102IST15024")]
    [InlineData("https://www.aviasales.com/search/TBS1102IST1?t=x", 3, "https://www.aviasales.com/search/TBS1102IST3?t=x")]
    [InlineData("https://www.aviasales.com/search/TBS1102IST15022?t=x", 1, "https://www.aviasales.com/search/TBS1102IST15021?t=x")]
    [InlineData("https://www.booking.com/searchresults.html?group_adults=1", 3, "https://www.booking.com/searchresults.html?group_adults=1")]
    public void Flight_Links_Open_For_The_Whole_Party(string url, int adults, string expected) =>
        Assert.Equal(expected, TravelPlanner.Application.Common.AviasalesLinks.WithPassengers(url, adults));

    [Fact]
    public void Links_Inside_Stored_Json_Are_Rewritten_Too() =>
        Assert.Equal("""{"bookingUrl":"https://www.aviasales.com/search/TBS1102IST2"}""",
            TravelPlanner.Application.Common.AviasalesLinks.WithPassengers("""{"bookingUrl":"https://www.aviasales.com/search/TBS1102IST1"}""", 2));
}
