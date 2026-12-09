using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.ValueObjects;

namespace TravelPlanner.Application.Planning;

/// <summary>
/// The nights to book for a trip: check-in on the day the outbound flight lands (an overnight or long flight arrives the
/// day after it leaves) and check-out on the day the return flight leaves. Falls back to the trip's own dates when the
/// arrival is unknown or the result would leave no night. The trip itself (and things counted per day) keeps its dates.
/// </summary>
public static class StayDates
{
    public static TravelDates For(TravelDates trip, FlightItinerary? outbound, FlightItinerary? inbound)
    {
        var checkIn = outbound?.ArrivalLocal is { } arrival && DateOnly.FromDateTime(arrival) > trip.Departure
            ? DateOnly.FromDateTime(arrival)
            : trip.Departure;
        var checkOut = inbound is null ? trip.Return : DateOnly.FromDateTime(inbound.DepartureLocal);
        return checkOut > checkIn ? new TravelDates(checkIn, checkOut) : trip;
    }
}
