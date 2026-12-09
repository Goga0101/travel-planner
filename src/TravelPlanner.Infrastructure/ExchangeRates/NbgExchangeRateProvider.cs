using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TravelPlanner.Application.Providers;

namespace TravelPlanner.Infrastructure.ExchangeRates;

/// <summary>Official GEL rates: lari per one unit of each currency, as published by the National Bank of Georgia.</summary>
public sealed record NbgRates(DateOnly Date, IReadOnlyDictionary<string, decimal> GelPerUnit);

/// <summary>
/// Adds the Georgian lari to the ECB rates (the ECB does not publish GEL). Conversions to or from GEL use the National Bank
/// of Georgia's official rate of the day; a currency the NBG does not publish is crossed through the euro with the ECB rate.
/// Everything else is delegated to the ECB provider. Returns null when a rate is unavailable, like the ECB provider.
/// </summary>
public sealed class NbgExchangeRateProvider(
    HttpClient httpClient,
    IMemoryCache cache,
    IOptions<ExchangeRateOptions> options,
    EcbExchangeRateProvider ecb,
    ILogger<NbgExchangeRateProvider> logger) : IExchangeRateProvider
{
    public const string Gel = "GEL";
    private const string CacheKey = "nbg-daily-rates";
    public const string SourceName = "National Bank of Georgia official rate";

    public async Task<ExchangeRate?> GetRateAsync(string fromCurrency, string toCurrency, CancellationToken cancellationToken)
    {
        var from = fromCurrency.ToUpperInvariant();
        var to = toCurrency.ToUpperInvariant();
        if (from != Gel && to != Gel) return await ecb.GetRateAsync(from, to, cancellationToken);
        if (!options.Value.Enabled) return null;

        var rates = await GetRatesAsync(cancellationToken);
        if (rates is null) return null;

        var viaEcb = false;
        async Task<decimal?> GelPer(string currency)
        {
            if (currency == Gel) return 1m;
            if (rates.GelPerUnit.TryGetValue(currency, out var direct)) return direct;
            // Not published by the NBG: cross through the euro (GEL per EUR from the NBG, EUR per unit from the ECB).
            if (!rates.GelPerUnit.TryGetValue("EUR", out var gelPerEuro)) return null;
            var eurToCurrency = await ecb.GetRateAsync("EUR", currency, cancellationToken);
            if (eurToCurrency is not { Rate: > 0 }) return null;
            viaEcb = true;
            return gelPerEuro / eurToCurrency.Rate;
        }

        var fromGel = await GelPer(from);
        var toGel = await GelPer(to);
        if (fromGel is not > 0 || toGel is not > 0) return null;

        var asOf = new DateTimeOffset(rates.Date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
        var source = $"{SourceName} ({rates.Date:yyyy-MM-dd}){(viaEcb ? $" via {EcbExchangeRateProvider.SourceName}" : "")}";
        return new ExchangeRate(from, to, Math.Round(fromGel.Value / toGel.Value, 8), source, asOf);
    }

    /// <summary>Parses the NBG JSON feed: <c>[{ "date": "...", "currencies": [{ "code", "quantity", "rate" }] }]</c>.</summary>
    public static NbgRates Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var day = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement[0] : doc.RootElement;
        var date = DateOnly.FromDateTime(DateTimeOffset.Parse(day.GetProperty("date").GetString()!, CultureInfo.InvariantCulture).UtcDateTime);
        var perUnit = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in day.GetProperty("currencies").EnumerateArray())
        {
            var code = c.GetProperty("code").GetString();
            var quantity = c.TryGetProperty("quantity", out var q) && q.ValueKind == JsonValueKind.Number ? q.GetDecimal() : 1m;
            if (string.IsNullOrWhiteSpace(code) || !c.TryGetProperty("rate", out var r) || r.ValueKind != JsonValueKind.Number) continue;
            var rate = r.GetDecimal();
            if (rate <= 0 || quantity <= 0) continue;
            perUnit[code.ToUpperInvariant()] = rate / quantity;
        }
        if (perUnit.Count == 0) throw new FormatException("The NBG feed contained no rates.");
        return new NbgRates(date, perUnit);
    }

    private async Task<NbgRates?> GetRatesAsync(CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(CacheKey, out NbgRates? cached)) return cached;
        try
        {
            var json = await httpClient.GetStringAsync(options.Value.NbgDailyUrl, cancellationToken);
            var rates = Parse(json);
            cache.Set(CacheKey, rates, TimeSpan.FromHours(Math.Max(1, options.Value.CacheHours)));
            return rates;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or FormatException or InvalidOperationException
                                       or KeyNotFoundException or IndexOutOfRangeException
                                       or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not load NBG exchange rates; conversion to and from GEL is unavailable");
            return null;
        }
    }
}
