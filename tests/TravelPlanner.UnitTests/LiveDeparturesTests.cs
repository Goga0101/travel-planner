using System.Text.Json;
using TravelPlanner.Infrastructure.Providers.Transitous;

namespace TravelPlanner.UnitTests;

public class LiveDeparturesTests
{
    [Fact]
    public void Departures_Carry_Live_Times_Delays_And_Skip_Trips_Ending_Here()
    {
        var body = JsonDocument.Parse("""
        {"stopTimes":[
          {"mode":"REGIONAL_RAIL","realTime":true,"headsign":"Amsterdam Centraal","routeShortName":"Sprinter","agencyName":"NS",
           "place":{"name":"Schiphol Airport","track":"3","departure":"2026-12-09T12:33:00Z","scheduledDeparture":"2026-12-09T12:29:00Z"}},
          {"mode":"BUS","realTime":false,"headsign":"Amstelveen","routeShortName":"300","tripCancelled":true,
           "place":{"name":"Schiphol Plaza","departure":"2026-12-09T12:40:00Z","scheduledDeparture":"2026-12-09T12:40:00Z"}},
          {"mode":"BUS","realTime":false,"headsign":"Schiphol","routeShortName":"397",
           "place":{"name":"Schiphol Plaza","arrival":"2026-12-09T12:41:00Z"}}
        ]}
        """).RootElement;

        var list = TransitousLive.MapDepartures(body);

        Assert.Equal(2, list.Count);
        Assert.True(list[0].RealTime);
        Assert.Equal(4, (list[0].Departure - list[0].Scheduled).TotalMinutes);
        Assert.Equal("3", list[0].Track);
        Assert.True(list[1].Cancelled);
        Assert.Equal("300", list[1].Line);
    }

    [Fact]
    public void Journey_Legs_Know_Live_Delay_Track_And_Station()
    {
        var body = JsonDocument.Parse("""
        {"itineraries":[{"legs":[
          {"mode":"WALK","startTime":"2026-12-09T12:20:00Z","endTime":"2026-12-09T12:25:00Z","from":{"name":"START"},"to":{"name":"Schiphol Airport"}},
          {"mode":"REGIONAL_RAIL","realTime":true,"routeShortName":"Sprinter","headsign":"Utrecht",
           "startTime":"2026-12-09T12:32:00Z","endTime":"2026-12-09T12:48:00Z","scheduledStartTime":"2026-12-09T12:30:00Z",
           "from":{"name":"Schiphol Airport","stopId":"nl_1","parentId":"nl_area","track":"1-2"},"to":{"name":"Amsterdam Zuid"}}
        ]}]}
        """).RootElement;

        var leg = TransitousRouter.Map(body, TimeSpan.FromHours(1), 150).Single().Legs.Single(l => l.Mode != "WALK");

        Assert.True(leg.RealTime);
        Assert.Equal(2, leg.DelayMinutes);
        Assert.Equal("1-2", leg.Track);
        Assert.Equal("nl_area", leg.StopId);
    }

    [Fact]
    public void A_Line_Named_Only_By_The_Train_Number_Shows_Its_Long_Name()
    {
        var e = JsonDocument.Parse("""{"routeShortName":"XR206400","tripShortName":"XR206400","routeLongName":"Elizabeth line","routeId":"gb_XR","directionId":"0"}""").RootElement;
        Assert.Equal("Elizabeth line", TransitousRouter.LineName(e));
        Assert.Equal("gb_XR|0", TransitousRouter.RouteKey(e));
        var metro = JsonDocument.Parse("""{"routeShortName":"52","tripShortName":"","routeLongName":"Lijn 52"}""").RootElement;
        Assert.Equal("52", TransitousRouter.LineName(metro));
    }
}
