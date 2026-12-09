using Microsoft.EntityFrameworkCore;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Features.Destinations;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Infrastructure.Persistence;

namespace TravelPlanner.UnitTests;

public class PlaceSearchTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static WorldCity C(string code, string city, string cc, string country, int airports = 1) =>
        new(code, city, cc, country, "Europe", 40, 20, Enumerable.Range(0, airports).Select(i => i == 0 ? code : $"{code[..2]}{i}").ToList());

    private static readonly WorldCity[] Cities =
    [
        C("AGP", "Malaga", "ES", "Spain"), C("MLE", "Male", "MV", "Maldives"), C("MLA", "Malta", "MT", "Malta"),
        C("BKO", "Bamako", "ML", "Mali"), C("KYS", "Kayes", "ML", "Mali"), C("GAQ", "Gao", "ML", "Mali"), C("TOM", "Timbuktu", "ML", "Mali"),
        C("KUL", "Kuala Lumpur", "MY", "Malaysia", 2), C("PEN", "Penang", "MY", "Malaysia"), C("BKI", "Kota Kinabalu", "MY", "Malaysia"),
        C("KCH", "Kuching", "MY", "Malaysia"), C("LGK", "Langkawi", "MY", "Malaysia"),
        C("LLW", "Lilongwe", "MW", "Malawi"), C("BLZ", "Blantyre", "MW", "Malawi"),
        C("GAN", "Gan Island", "MV", "Maldives"), C("HAQ", "Hanimaadhoo", "MV", "Maldives"), C("DRV", "Dharavandhoo", "MV", "Maldives"),
        C("BUS", "Batumi", "GE", "Georgia"), C("KUT", "Kutaisi", "GE", "Georgia"),
    ];

    private sealed class FakeWorld : IWorldPlaces
    {
        public WorldCity? FindCity(string code) => Cities.FirstOrDefault(c => c.CityCode == code || c.AirportCodes.Contains(code));
        public IReadOnlyList<WorldCity> SearchCities(string term, int max) =>
            Cities.Where(c => c.City.Contains(term, StringComparison.OrdinalIgnoreCase)).Take(max).ToList();
        public IReadOnlyList<WorldCity> SearchCitiesLike(string latin, int max) => [];
        public IReadOnlyList<WorldCity> CitiesInCountry(string countryCode, int max) =>
            Cities.Where(c => c.CountryCode == countryCode).OrderByDescending(c => c.AirportCodes.Count).Take(max).ToList();
        public IReadOnlyList<(WorldCity City, double Km)> CitiesNear(double latitude, double longitude, double maxKm, int max) => [];
    }

    /// <summary>The map search answers garbage with a town whose name is an invisible character.</summary>
    private sealed class FakeMap : ILiveTransit
    {
        public string Name => "map";
        public bool IsConfigured => true;
        public Task<IReadOnlyList<GeocodedPlace>> GeocodeAsync(string text, string language, double? nearLatitude, double? nearLongitude, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<GeocodedPlace>>([new GeocodedPlace("‌", "မြန်မာ", "MM", 20.50, 93.07, "city", null)]);
        public Task<GeocodedPlace?> ReverseAsync(double latitude, double longitude, CancellationToken ct) => Task.FromResult<GeocodedPlace?>(null);
        public Task<IReadOnlyList<VehicleSegment>> VehiclesAsync(GeoBox box, DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<VehicleSegment>>([]);
    }

    private static async Task<IReadOnlyList<Application.Dtos.PlaceDto>> SearchAsync(string term, string language = T.Georgian)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Airports.Add(new Airport("SIT", "Sittwe Airport", "Sittwe", "MM", 20.13, 92.87) { IsDepartureOption = true });
        db.Airports.Add(new Airport("BUS", "Batumi International Airport", "Batumi", "GE", 41.61, 41.60) { IsDepartureOption = true });
        await db.SaveChangesAsync(Ct);
        using var _ = T.Use(language);
        return await new SearchPlacesHandler(db, new FakeWorld(), new FakeMap()).Handle(new SearchPlacesQuery(term), Ct);
    }

    [Fact]
    public async Task A_City_Named_Like_The_Word_Comes_Before_Cities_Of_Countries_Named_Like_It()
    {
        var found = await SearchAsync("მალ");
        var codes = found.Select(p => p.CityCode).ToList();

        Assert.Equal("AGP", codes[0]);
        Assert.Contains("MLA", codes);
        Assert.True(codes.Count(c => Cities.Single(x => x.CityCode == c).CountryCode == "MY") <= 3);
        Assert.Contains(codes, c => Cities.Single(x => x.CityCode == c).CountryCode == "MW"); // every country gets a turn
        Assert.Equal("მალაგა", found[0].City);
        Assert.Equal("ესპანეთი", found[0].Country);
    }

    [Fact]
    public async Task One_Country_Lists_All_Its_Cities()
    {
        var found = await SearchAsync("მალაიზია");
        Assert.Equal(5, found.Count(p => p.CountryCode == "MY"));
    }

    [Fact]
    public async Task Georgian_Cities_Have_Georgian_Names_In_Georgian()
    {
        var batumi = Assert.Single(await SearchAsync("ბათუმი"), p => p.CityCode == "BUS");
        Assert.Equal("ბათუმი", batumi.City);
        Assert.Equal("საქართველო", batumi.Country);

        var english = Assert.Single(await SearchAsync("Batumi", T.English), p => p.CityCode == "BUS");
        Assert.Equal("Batumi", english.City);
        Assert.Equal("Georgia", english.Country);
    }

    [Fact]
    public async Task Places_Without_A_Visible_Name_Are_Dropped()
    {
        Assert.Empty(await SearchAsync("????", T.English));
        Assert.False(SearchPlacesHandler.HasVisibleName("‌"));
        Assert.True(SearchPlacesHandler.HasVisibleName("Sighnaghi"));
    }
}
