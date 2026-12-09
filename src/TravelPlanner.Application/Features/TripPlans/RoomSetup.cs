namespace TravelPlanner.Application.Features.TripPlans;

/// <summary>
/// How the travellers share hotel rooms. Guests is the occupancy the rooms are searched for: the travellers, or up to one
/// extra place per room for larger rooms. By default travellers share double rooms (two per room, the last one alone).
/// </summary>
public readonly record struct RoomSetup(int Rooms, int Guests)
{
    public static int DefaultRooms(int travelers) => Math.Max(1, (travelers + 1) / 2);

    /// <summary>The asked-for setup, kept within what the party can use; missing values fall back to the default.</summary>
    public static RoomSetup For(int travelers, int? rooms = null, int? guests = null)
    {
        var people = Math.Max(1, travelers);
        var r = Math.Clamp(rooms ?? DefaultRooms(people), 1, people);
        var g = Math.Clamp(guests ?? people, people, people + r);
        return new RoomSetup(r, g);
    }
}
