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
