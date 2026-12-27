using System.Text.Json.Nodes;
using PolymarketMcp.Server.Api;

namespace PolymarketMcp.Server.Trading;

/// <summary>A holding in one outcome. Entry data is null where Polymarket's meaning is not documented.</summary>
public sealed record Holding(string Market, string? Title, string? EventSlug, Outcome Outcome, decimal Quantity,
    decimal? ReportedCost, decimal? Realized, bool Expired)
{
    /// <summary>
    /// Entry price for YES holdings. For NO holdings the API does not say whether "cost" is the sale proceeds or the
    /// collateral, so a price derived from it could be wrong.
    /// </summary>
    public decimal? EntryPrice => Outcome == Outcome.Yes && Quantity > 0 && ReportedCost is >= 0 and { } c && c / Quantity <= 1 ? c / Quantity : null;

    public static Holding? From(string slug, JsonNode? p)
    {
        var net = OrderPlanner.HoldingOf(p);
        if (net == 0) return null;
        var meta = p?["marketMetadata"];
        return new Holding(slug, meta.Str("title"), meta.Str("eventSlug"), net > 0 ? Outcome.Yes : Outcome.No, Math.Abs(net),
            p.Dec("cost"), p.Dec("realized"), p.Flag("expired") ?? false);
    }
}

public sealed class Portfolio(PolymarketApi api)
{
    /// <summary>Loads every open holding, page by page. Truncated is true if the page cap was reached.</summary>
    public async Task<(List<Holding> Holdings, bool Truncated)> LoadAsync(CancellationToken ct)
    {
        var holdings = new List<Holding>();
        string? cursor = null;
        for (var page = 0; page < 20; page++)
        {
            var r = await api.GetAsync("/v1/portfolio/positions", new Query { { "limit", 100 }, { "cursor", cursor } }, ct);
            if (r["positions"] is JsonObject map)
                holdings.AddRange(map.Select(p => Holding.From(p.Key, p.Value)).OfType<Holding>());
            var next = r.Str("nextCursor");
            if (r.Flag("eof") is true || next is null || next == cursor) return (holdings, false);
            cursor = next;
        }
        return (holdings, true);
    }

    /// <summary>Price at which the holding could be sold right now, or null if nobody is bidding.</summary>
    public async Task<decimal?> ExitPriceAsync(string slug, Outcome outcome, CancellationToken ct)
    {
        try
        {
            var data = (await api.GetPublicAsync($"/v1/markets/{PolymarketApi.Segment(slug, "market_slug")}/bbo", null, ct))["marketData"];
            return outcome == Outcome.Yes ? data.Dec("bestBid") : 1 - data.Dec("bestAsk");
        }
        catch (PolymarketApiException) { return null; }
    }
}
