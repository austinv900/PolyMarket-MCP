using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using PolymarketMcp.Server.Api;
using PolymarketMcp.Server.Trading;

namespace PolymarketMcp.Server.Tools;

[McpServerToolType]
public sealed class MarketTools(PolymarketApi api, OrderPlanner planner, TimeProvider time)
{
    [McpServerTool(Name = "search_markets", ReadOnly = true)]
    [Description("Full-text search across events and their markets, e.g. a team, person or topic. The usual starting point for finding a market slug.")]
    public Task<string> Search(
        [Description("Words to search for.")] string query,
        [Description("Events to return, 1-25.")] int limit = 5,
        [Description("Page number, from 1.")] int page = 1,
        [Description("Markets to show per event, 1-50.")] int markets_per_event = 10,
        [Description("Only events with markets that can go in a combo.")] bool combo_only = false,
        CancellationToken ct = default) => ToolSupport.Run(async () =>
        {
            var r = await api.GetPublicAsync("/v1/search", new Query
            {
                { "query", query }, { "limit", ToolSupport.Limit(limit, 25) }, { "page", page }, { "comboEnabledOnly", combo_only ? true : null },
            }, ct);
            return new { events = r.Items("events").Select(e => JsonShaping.EventSummary(e, markets_per_event)).ToList() };
        });

    [McpServerTool(Name = "list_markets", ReadOnly = true)]
    [Description("Lists open markets with optional filters. Prices are the YES bid and ask in dollars.")]
    public Task<string> ListMarkets(
        [Description("Category filters, e.g. sports, politics, crypto.")] string[]? categories = null,
        [Description("Market type filters, e.g. moneyline, spread, total, futures.")] string[]? market_types = null,
        [Description("Tag IDs from list_tags.")] long[]? tag_ids = null,
        [Description("Earliest end date (ISO-8601).")] string? end_after = null,
        [Description("Latest end date (ISO-8601).")] string? end_before = null,
        [Description("Include closed markets instead of open ones.")] bool closed = false,
        [Description("Page size, 1-100.")] int limit = 25, int offset = 0,
        CancellationToken ct = default) => ToolSupport.Run(async () =>
        {
            var r = await api.GetPublicAsync("/v1/markets", new Query
            {
                { "limit", ToolSupport.Limit(limit, 100) }, { "offset", offset }, { "active", closed ? null : true }, { "closed", closed },
                { "categories", categories }, { "marketTypes", market_types }, { "tagIds", tag_ids },
                { "endDateMin", ToolSupport.ParseDate(end_after, "end_after") }, { "endDateMax", ToolSupport.ParseDate(end_before, "end_before") },
            }, ct);
            var markets = r.Items("markets").Select(JsonShaping.MarketSummary).ToList();
            return new { markets, next_offset = markets.Count == limit ? offset + limit : (int?)null };
        });

    [McpServerTool(Name = "get_market", ReadOnly = true)]
    [Description("Full details of one market: resolution rules, what YES and NO mean, tick size, minimum quantity and status. Read the rules before betting.")]
    public Task<string> GetMarket(
        [Description("Market slug.")] string? market_slug = null, [Description("Numeric market ID, instead of a slug.")] long? market_id = null,
        CancellationToken ct = default) => ToolSupport.Run(() => ToolSupport.Pruned(api.GetPublicAsync(
            market_slug is not null ? $"/v1/market/slug/{PolymarketApi.Segment(market_slug, "market_slug")}"
            : market_id is not null ? $"/v1/market/id/{market_id}" : throw new ArgumentException("Give 'market_slug' or 'market_id'."), null, ct)));

    [McpServerTool(Name = "get_quotes", ReadOnly = true)]
    [Description("Live best prices for up to 20 markets, from both the YES and NO side, with spread, last trade and open interest.")]
    public Task<string> GetQuotes([Description("Market slugs, 1-20.")] string[] market_slugs, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        if (market_slugs.Length is 0 or > 20) throw new ArgumentException("Give 1 to 20 market slugs.");
        var quotes = await Task.WhenAll(market_slugs.Distinct().Select(async slug =>
        {
            slug = PolymarketApi.Segment(slug, "market_slugs");
            try { return Quote(slug, (await api.GetPublicAsync($"/v1/markets/{slug}/bbo", null, ct))["marketData"]); }
            catch (PolymarketApiException ex) { return new { market = slug, error = ex.Message }; }
        }));
        return new { quotes };
    });

    private static object Quote(string slug, JsonNode? d)
    {
        var bid = d.Dec("bestBid");
        var ask = d.Dec("bestAsk");
        return new
        {
            market = slug,
            state = d.Str("state")?.Replace("MARKET_STATE_", "").ToLowerInvariant(),
            yes = new { bid, ask },
            no = new { bid = 1 - ask, ask = 1 - bid },
            spread = ask - bid,
            midpoint = (ask + bid) / 2,
            last_trade = d.Dec("lastTradePx"),
            contracts_at_or_near_bid = d.Dec("bidShares"),
            contracts_at_or_near_ask = d.Dec("askShares"),
            contracts_traded = d.Dec("sharesTraded"),
            open_interest = d.Dec("openInterest"),
        };
    }

    [McpServerTool(Name = "get_order_book", ReadOnly = true)]
    [Description("Order book depth for one market, best price first, priced for the chosen outcome.")]
    public Task<string> GetOrderBook(string market_slug,
        [Description("'yes' or 'no': whose prices to show.")] string outcome = "yes",
        [Description("Levels per side, 1-100.")] int depth = 10, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var side = Money.ParseOutcome(outcome);
        var book = await planner.GetBookAsync(market_slug, ct);
        object View(TradeAction action)
        {
            var levels = book.TakerLevels(side, action).ToList();
            return new
            {
                total_contracts = levels.Sum(l => l.Quantity),
                levels = levels.Take(Math.Clamp(depth, 1, 100)).Select(l => new[] { Money.Trim(l.Price), Money.Trim(l.Quantity) }).ToList(),
            };
        }
        return new { market = market_slug, outcome, level_format = "[price, contracts]", asks = View(TradeAction.Buy), bids = View(TradeAction.Sell) };
    });

    [McpServerTool(Name = "get_price_history", ReadOnly = true)]
    [Description("Historical YES and NO prices for a market. yes and no can add up to more than 1 because each includes the spread.")]
    public Task<string> GetPriceHistory(string market_slug,
        [Description("1h, 6h, 1d, 1w, 1m, all, or live (since shortly before the event began). Ignored if start is given.")] string interval = "1d",
        [Description("Custom window start (ISO-8601). Windows can be up to 24 hours.")] string? start = null,
        [Description("Custom window end (ISO-8601, default now).")] string? end = null,
        [Description("Most points to return, 10-1000. Longer series are thinned evenly.")] int max_points = 150,
        CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var query = new Query { { "symbol", PolymarketApi.Segment(market_slug, "market_slug") } };
        if (ToolSupport.ParseDate(start, "start") is { } from)
        {
            var to = ToolSupport.ParseDate(end, "end") ?? time.GetUtcNow();
            if (to <= from || to - from > TimeSpan.FromHours(24)) throw new ArgumentException("A custom window must end after it starts and span at most 24 hours. Use 'interval' for longer periods.");
            query.Add("timestamp.startTimestamp", from.ToUnixTimeSeconds());
            query.Add("timestamp.endTimestamp", to.ToUnixTimeSeconds());
            query.Add("fidelity", 1);
        }
        else
        {
            var name = ToolSupport.Enum(interval, "INTERVAL_", "1H", "6H", "1D", "1W", "1M", "ALL", "LIVE");
            query.Add("fixedInterval", name);
            query.Add("fidelity", name switch { "INTERVAL_1D" => 5, "INTERVAL_1W" or "INTERVAL_1M" or "INTERVAL_ALL" => 180, _ => 1 });
        }
        var points = (await api.GetPublicAsync("/v1/price-history", query, ct)).Items("history")
            .Select(p => (Time: DateTimeOffset.FromUnixTimeSeconds((long)(p.Dec("timestamp") ?? 0)), Yes: p.Dec("longPrice"), No: p.Dec("shortPrice"))).ToList();
        if (points.Count == 0) return new { market = market_slug, points = Array.Empty<object>() };

        var yes = points.Where(p => p.Yes is not null).Select(p => p.Yes!.Value).ToList();
        var stride = Math.Max(1, (int)Math.Ceiling(points.Count / (double)Math.Clamp(max_points, 10, 1000)));
        return new
        {
            market = market_slug,
            yes_summary = yes.Count == 0 ? null : new { first = yes[0], last = yes[^1], change = yes[^1] - yes[0], low = yes.Min(), high = yes.Max() },
            point_format = "[time, yes_price, no_price]",
            points = points.Where((_, i) => i % stride == 0 || i == points.Count - 1).Select(p => new object?[] { p.Time.ToString("yyyy-MM-ddTHH:mmZ"), p.Yes, p.No }).ToList(),
        };
    });

    [McpServerTool(Name = "get_settlement", ReadOnly = true)]
    [Description("Settlement price of a resolved market. 1 means YES won, 0 means NO won. Fails if the market has not settled.")]
    public Task<string> GetSettlement(string market_slug, CancellationToken ct = default) => ToolSupport.Run(() =>
        ToolSupport.Pruned(api.GetPublicAsync($"/v1/markets/{PolymarketApi.Segment(market_slug, "market_slug")}/settlement", null, ct)));

    [McpServerTool(Name = "get_asset_price_history", ReadOnly = true)]
    [Description("Candles for the reference prices behind crypto, commodity and index markets, such as crypto:btc, commodity:gold, commodity:wti or equity:usa500.")]
    public Task<string> GetAssetPrices(
        [Description("Assets as class:symbol, 1-10.")] string[] assets,
        [Description("Candle width: 1s, 5s, 15s, 1m, 5m, 15m, 1h or 1d.")] string bucket = "1h",
        [Description("Window start (ISO-8601, default 24 hours ago).")] string? start = null,
        [Description("Window end (ISO-8601, default now).")] string? end = null,
        CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        if (assets.Length is 0 or > 10) throw new ArgumentException("Give 1 to 10 assets.");
        var name = ToolSupport.Enum(bucket, "ASSET_PRICE_BUCKET_", "1S", "5S", "15S", "1M", "5M", "15M", "1H", "1D");
        var r = await api.GetPublicAsync("/v1/asset-prices/history", new Query
        {
            { "assets", assets }, { "bucket", name },
            { "from", (ToolSupport.ParseDate(start, "start") ?? time.GetUtcNow().AddDays(-1)).ToUnixTimeSeconds() },
            { "to", ToolSupport.ParseDate(end, "end")?.ToUnixTimeSeconds() ?? 0 },
        }, ct);
        return new
        {
            candle_format = "[time, open, high, low, close]",
            series = r.Items("series").Select(s =>
            {
                var candles = s.Items("candles").ToList();
                return new
                {
                    asset = s["asset"].Str("symbol"),
                    currency = s.Str("currency") ?? "index points",
                    omitted_older_candles = candles.Count > 500 ? candles.Count - 500 : (int?)null,
                    candles = candles.TakeLast(500).Select(c => new object?[]
                    {
                        DateTimeOffset.FromUnixTimeSeconds((long)(c.Dec("timestamp") ?? 0)).ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        c.Dec("open"), c.Dec("high"), c.Dec("low"), c.Dec("close"),
                    }).ToList(),
                };
            }).ToList(),
        };
    });

    [McpServerTool(Name = "list_incentives", ReadOnly = true)]
    [Description("Liquidity and volume reward programs by market: reward pool, target size, max spread and dates.")]
    public Task<string> ListIncentives(
        [Description("Program status: active, pending or closed.")] string status = "active",
        [Description("liquidityProgram or volumeProgram.")] string? program_type = null,
        [Description("Only markets whose slug contains this.")] string? query = null,
        string? category = null, [Description("Markets per page, 1-50.")] int limit = 10,
        [Description("nextPageToken from the previous page.")] string? page_token = null,
        CancellationToken ct = default) => ToolSupport.Run(() => ToolSupport.Pruned(api.GetAsync("/v1/incentives", new Query
        {
            { "statuses", status }, { "program_type", program_type }, { "query", query }, { "category", category },
            { "page_size", ToolSupport.Limit(limit, 50) }, { "page_token", page_token },
        }, ct)));
}
