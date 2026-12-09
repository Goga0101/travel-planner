using Microsoft.EntityFrameworkCore;
using TravelPlanner.Application.Common;
using TravelPlanner.Application.Dtos;
using TravelPlanner.Application.Planning;
using TravelPlanner.Application.Providers;
using TravelPlanner.Domain.Entities;
using TravelPlanner.Domain.Enums;
using TravelPlanner.Domain.ValueObjects;
using TravelPlanner.Infrastructure.Persistence;
using static TravelPlanner.UnitTests.TestData;

namespace TravelPlanner.UnitTests;

/// <summary>A plan searched in Georgian and read in English shows its generated texts in English.</summary>
public class StoredPlanTextsTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static TripPlanItem ToItem(Guid planId, PlanItemDraft d, int order) => new()
    {
        TripPlanId = planId, Type = d.Type, Direction = d.Direction, SortOrder = order, Category = d.Category, IsRequired = d.IsRequired,
        Title = d.Title, Summary = d.Summary, ProviderName = d.Provider, Price = d.Amount, Currency = d.Currency, IncludedInTotal = d.IncludedInTotal,
        BookingUrl = d.BookingUrl, RetrievedAtUtc = d.RetrievedAtUtc, ExpiresAtUtc = d.ExpiresAtUtc, Verification = d.Verification, DetailsJson = d.DetailsJson
    };

    private static async Task<(AppDbContext Db, Guid PlanId)> GeorgianPlanAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var vienna = City("vienna", "VIE");
        var airport = vienna.Airports[0];
        airport.Name = "Vienna International Airport";
        airport.Translations["ka"] = new AirportTranslation { Name = "ვენის საერთაშორისო აეროპორტი", City = "ვენა" };
        db.Destinations.Add(vienna);

        var search = new TripSearch("TBS", new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 25), 5, 2, 2000m, "EUR", DestinationMode.Manual,
            new TripPreferences(), DataMode.Live, Now);
        search.SetLanguage("ka");
        db.TripSearches.Add(search);

        var plan = new TripPlan(search.Id, vienna.Id, new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 25), 2, "EUR", 2000m, false, Now);
        using (T.Use("ka"))
        {
            var dates = new TravelDates(plan.DepartureDate, plan.ReturnDate);
            var info = T.Get("transfer.airportInfoTitle", airport.NameIn("ka"));
            TransferOption[] options =
            [
                new() { Mode = TransferMode.Information, Title = info, Provider = airport.NameIn("ka"), Url = "https://www.viennaairport.com" },
                new() { Mode = TransferMode.Taxi, Title = T.Get("transfer.taxiTariffTitle"), Provider = T.Get("transfer.taxiTariffProvider"),
                    Duration = TimeSpan.FromMinutes(30), EstimatedCost = 40m, CostCurrency = "EUR", CostVerification = VerificationStatus.Estimate }
            ];
            PlanItemDraft[] drafts =
            [
                PlanItemDraftFactory.Flight(Flight("TBS", "VIE", plan.DepartureDate, plan.ReturnDate, 300m), 2),
                PlanItemDraftFactory.AccommodationUnavailable(dates, "პროვაიდერი მიუწვდომელია.", Now, new AccommodationSearchLink("Booking.com", "https://www.booking.com/x")),
                PlanItemDraftFactory.Transfer(TransferDirection.AirportToAccommodation, airport, null, options, 2, Now)
            ];
            for (var i = 0; i < drafts.Length; i++) plan.Items.Add(ToItem(plan.Id, drafts[i], i));
            plan.Warnings.Add(T.Get("warn.noPlanFits"));
        }
        db.TripPlans.Add(plan);
        await db.SaveChangesAsync(Ct);
        return (db, plan.Id);
    }

    private static async Task<TripPlanDetailDto> ReadAsync(AppDbContext db, Guid id, string language)
    {
        var plan = await db.TripPlans.AsNoTracking().Include(p => p.Items).Include(p => p.TripSearch)
            .Include(p => p.Destination).ThenInclude(d => d!.Airports).Include(p => p.Destination).ThenInclude(d => d!.TransportLinks)
            .SingleAsync(p => p.Id == id, Ct);
        using var _ = T.Use(language);
        var airports = await AirportLookup.LoadAsync(db, AirportLookup.CodesOf([plan]), Ct);
        return plan.ToDetail(Now, LinkPolicy(), airports);
    }

    [Fact]
    public async Task Georgian_Texts_Are_Rendered_Again_In_English()
    {
        var (db, id) = await GeorgianPlanAsync();
        await using var _ = db;

        var dto = await ReadAsync(db, id, T.English);

        var stay = dto.Items.Single(i => i.Type == PlanItemType.Accommodation);
        Assert.Equal("Find accommodation on Booking.com", stay.Title);
        Assert.DoesNotContain("ღამე", stay.Summary);
        var flight = dto.Items.Single(i => i.Type == PlanItemType.Flight);
        Assert.StartsWith("Round trip TBS", flight.Title);
        var transfer = dto.Items.Single(i => i.Type == PlanItemType.Transfer);
        Assert.Equal("Airport → accommodation (VIE)", transfer.Title);
        Assert.StartsWith("Taxi (tariff-based estimate)", transfer.Summary);
        Assert.Equal("Vienna International Airport – official ground transport information",
            transfer.Details.GetProperty("options")[0].GetProperty("title").GetString());
        Assert.Equal("Vienna International Airport", transfer.Details.GetProperty("airportName").GetString());
        Assert.Equal("Configured tariff", transfer.Provider);
        Assert.Equal("Find accommodation on Booking.com", dto.Summary.AccommodationSummaryTitle());
        Assert.Contains("No plan fits", string.Join(" ", dto.Summary.Warnings), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Read_In_The_Search_Language_The_Texts_Are_Unchanged()
    {
        var (db, id) = await GeorgianPlanAsync();
        await using var _ = db;

        var dto = await ReadAsync(db, id, T.Georgian);

        Assert.Equal("მოძებნეთ განთავსება Booking.com-ზე", dto.Items.Single(i => i.Type == PlanItemType.Accommodation).Title);
        Assert.Equal("ვენის საერთაშორისო აეროპორტი", dto.Items.Single(i => i.Type == PlanItemType.Transfer).Details.GetProperty("airportName").GetString());
    }
}

internal static class SummaryExtensions
{
    public static string? AccommodationSummaryTitle(this TripPlanSummaryDto summary) => summary.Accommodation?.Name;
}
