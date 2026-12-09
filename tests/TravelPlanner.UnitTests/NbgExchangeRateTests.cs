using System.Net;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TravelPlanner.Application.Common;
using TravelPlanner.Infrastructure.ExchangeRates;

namespace TravelPlanner.UnitTests;

public class NbgExchangeRateTests
{
    private const string EcbXml = """
        <gesmes:Envelope xmlns:gesmes="http://www.gesmes.org/xml/2002-08-01" xmlns="http://www.ecb.int/vocabulary/2002-08-01/eurofxref">
          <Cube><Cube time="2026-12-08"><Cube currency="USD" rate="1.1000"/><Cube currency="ISK" rate="150.00"/></Cube></Cube>
        </gesmes:Envelope>
        """;

    // The NBG feed's real shape: GEL per "quantity" units (AMD is quoted per 1000).
    private const string NbgJson = """
        [{"date":"2026-12-09T00:00:00.000Z","currencies":[
          {"code":"EUR","quantity":1,"rateFormated":"3.1500","rate":3.15,"name":"Euro","validFromDate":"2026-12-09T00:00:00.000Z"},
          {"code":"USD","quantity":1,"rate":2.7,"name":"US Dollar"},
          {"code":"AMD","quantity":1000,"rate":7.2,"name":"Armenian Dram"}]}]
        """;

    private sealed class FakeHandler(string? nbg = NbgJson, string? ecb = EcbXml) : HttpMessageHandler
    {
        public int NbgCalls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isNbg = request.RequestUri!.Host.Contains("nbg", StringComparison.Ordinal);
            if (isNbg) Interlocked.Increment(ref NbgCalls);
            var body = isNbg ? nbg : ecb;
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    private static NbgExchangeRateProvider Provider(FakeHandler handler)
    {
        var options = Options.Create(new ExchangeRateOptions { EcbDailyUrl = "https://ecb.test/daily.xml", NbgDailyUrl = "https://nbg.test/json" });
        var cache = new MemoryCache(new MemoryCacheOptions());
        var ecb = new EcbExchangeRateProvider(new HttpClient(handler), cache, options, NullLogger<EcbExchangeRateProvider>.Instance);
        return new NbgExchangeRateProvider(new HttpClient(handler), cache, options, ecb, NullLogger<NbgExchangeRateProvider>.Instance);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Parses_Gel_Per_Unit_Using_The_Quantity()
    {
        var rates = NbgExchangeRateProvider.Parse(NbgJson);
        Assert.Equal(new DateOnly(2026, 12, 9), rates.Date);
        Assert.Equal(3.15m, rates.GelPerUnit["EUR"]);
        Assert.Equal(0.0072m, rates.GelPerUnit["AMD"]);
    }

    [Fact]
    public async Task Converts_To_And_From_Gel_With_The_Official_Rate()
    {
        var provider = Provider(new FakeHandler());

        var eurToGel = (await provider.GetRateAsync("EUR", "GEL", Ct))!;
        var gelToUsd = (await provider.GetRateAsync("gel", "usd", Ct))!;
        var amdToGel = (await provider.GetRateAsync("AMD", "GEL", Ct))!;

        Assert.Equal(3.15m, eurToGel.Rate);
        Assert.Equal(Math.Round(1m / 2.7m, 8), gelToUsd.Rate);
        Assert.Equal("USD", gelToUsd.To);
        Assert.Equal(0.0072m, amdToGel.Rate);
        Assert.Contains("National Bank of Georgia", eurToGel.Source);
        Assert.Contains("2026-12-09", eurToGel.Source);
    }

    [Fact]
    public async Task A_Currency_The_Nbg_Does_Not_Publish_Is_Crossed_Through_The_Euro()
    {
        var rate = (await Provider(new FakeHandler()).GetRateAsync("ISK", "GEL", Ct))!;

        // 1 ISK = 1/150 EUR (ECB) and 1 EUR = 3.15 GEL (NBG).
        Assert.Equal(Math.Round(3.15m / 150m, 8), rate.Rate);
        Assert.Contains("ECB", rate.Source);
    }

    [Fact]
    public async Task Other_Pairs_Use_The_Ecb_And_Gel_Is_Cached()
    {
        var handler = new FakeHandler();
        var provider = Provider(handler);

        var usd = (await provider.GetRateAsync("EUR", "USD", Ct))!;
        await provider.GetRateAsync("EUR", "GEL", Ct);
        await provider.GetRateAsync("USD", "GEL", Ct);

        Assert.Equal(1.1m, usd.Rate);
        Assert.Contains("ECB", usd.Source);
        Assert.Equal(1, handler.NbgCalls);
    }

    [Fact]
    public async Task No_Rate_When_The_Nbg_Feed_Fails_Or_Is_Malformed()
    {
        Assert.Null(await Provider(new FakeHandler(nbg: null)).GetRateAsync("EUR", "GEL", Ct));
        Assert.Null(await Provider(new FakeHandler(nbg: "[]")).GetRateAsync("EUR", "GEL", Ct));
        Assert.Null(await Provider(new FakeHandler(nbg: "{\"oops\":1}")).GetRateAsync("GEL", "EUR", Ct));
        Assert.Null(await Provider(new FakeHandler()).GetRateAsync("XYZ", "GEL", Ct));
    }

    [Fact]
    public void Gel_Is_A_Supported_Currency() => Assert.Contains("GEL", BudgetOptions.SupportedCurrencies);
}
