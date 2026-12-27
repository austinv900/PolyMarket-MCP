using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using PolymarketMcp.Server.Api;
using PolymarketMcp.Server.Trading;

namespace PolymarketMcp.Server.Tools;

public sealed class ComboLeg
{
    [Description("Market slug. It must have combo_enabled.")]
    public required string market_slug { get; init; }
    [Description("'yes' or 'no': the result this leg needs.")]
    public required string outcome { get; init; }
}

[McpServerToolType]
public sealed class ComboQueryTools(PolymarketApi api)
{
    [McpServerTool(Name = "get_combo", ReadOnly = true)]
    [Description("Legs, state and tick size of a combo.")]
    public Task<string> GetCombo([Description("Combo symbol from create_combo.")] string symbol, CancellationToken ct = default) =>
        ToolSupport.Run(() => ToolSupport.Pruned(api.GetAsync("/v1/combos", new Query { { "symbol", symbol } }, ct)));

    [McpServerTool(Name = "list_rfqs", ReadOnly = true)]
    [Description("Requests for quotes on combos and other instruments.")]
    public Task<string> ListRfqs(string? rfq_id = null, string? symbol = null, [Description("open or closed.")] string? status = "open",
        [Description("Only your own requests.")] bool mine_only = false, [Description("Page size, 1-100.")] int limit = 25, string? cursor = null, CancellationToken ct = default) =>
        ToolSupport.Run(() => ToolSupport.Pruned(api.GetAsync("/v1/rfqs", new Query
        {
            { "limit", ToolSupport.Limit(limit, 100) }, { "cursor", cursor }, { "rfqId", rfq_id }, { "symbol", symbol },
            { "status", string.IsNullOrEmpty(status) ? null : ToolSupport.Enum(status, "RFQ_STATUS_", "OPEN", "CLOSED") }, { "userFilter", mine_only ? "USER_FILTER_SELF" : null },
        }, ct)));

    [McpServerTool(Name = "list_rfq_quotes", ReadOnly = true)]
    [Description("Quotes on a request, or your own quotes. buyPrice is what the requester pays to buy; sellPrice is what the requester receives to sell.")]
    public Task<string> ListQuotes([Description("Show quotes on this request.")] string? rfq_id = null,
        [Description("Without rfq_id: 'made' for quotes you made, 'received' for quotes on your requests.")] string scope = "received",
        [Description("active, accepted, confirmed, executed or deleted.")] string? status = null,
        [Description("Page size, 1-100.")] int limit = 25, string? cursor = null, CancellationToken ct = default) => ToolSupport.Run(() =>
        {
            if (rfq_id is null && scope is not ("made" or "received")) throw new ArgumentException("'scope' must be 'made' or 'received'.");
            return ToolSupport.Pruned(api.GetAsync("/v1/rfqs/quotes", new Query
            {
                { "limit", ToolSupport.Limit(limit, 100) }, { "cursor", cursor }, { "rfqId", rfq_id },
                { "status", string.IsNullOrEmpty(status) ? null : ToolSupport.Enum(status, "QUOTE_STATUS_", "ACTIVE", "ACCEPTED", "CONFIRMED", "EXECUTED", "DELETED") },
                { "userFilter", rfq_id is null && scope == "made" ? "USER_FILTER_SELF" : null },
                { "rfqUserFilter", rfq_id is null && scope == "received" ? "USER_FILTER_SELF" : null },
            }, ct));
        });

    [McpServerTool(Name = "list_rfq_trades", ReadOnly = true)]
    [Description("Anonymous fills that came from requests for quotes, newest first. Useful for pricing a combo.")]
    public Task<string> ListTrades(string? symbol = null, [Description("ISO-8601.")] string? start = null, [Description("ISO-8601.")] string? end = null,
        [Description("Page size, 1-100.")] int limit = 25, string? cursor = null, CancellationToken ct = default) =>
        ToolSupport.Run(() => ToolSupport.Pruned(api.GetAsync("/v1/rfqs/trades", new Query
        {
            { "limit", ToolSupport.Limit(limit, 100) }, { "cursor", cursor }, { "symbol", symbol },
            { "startTime", ToolSupport.ParseDate(start, "start") }, { "endTime", ToolSupport.ParseDate(end, "end") },
        }, ct)));

    [McpServerTool(Name = "get_rfq_user_id", ReadOnly = true)]
    [Description("Your public, pseudonymous ID in requests for quotes.")]
    public Task<string> GetUserId(CancellationToken ct = default) => ToolSupport.Run(() => ToolSupport.Pruned(api.GetAsync("/v1/rfqs/user-id", null, ct)));
}

/// <summary>Combo and RFQ actions. Not registered when READ_ONLY is set.</summary>
[McpServerToolType]
public sealed class ComboTradingTools(PolymarketApi api, TradeGuard guard)
{
    [McpServerTool(Name = "create_combo", Destructive = false, Idempotent = true)]
    [Description("Creates (or finds) a combo of 2-50 legs that pays only if every leg comes in. This places no bet: use the returned id as market_slug in place_order, or ask for quotes with create_rfq. New combos count against a weekly limit.")]
    public Task<string> CreateCombo([Description("2-50 legs, each a different market.")] ComboLeg[] legs, CancellationToken ct = default) => ToolSupport.Run(() =>
    {
        guard.EnsureCanTrade();
        if (legs.Length is < 2 or > 50) throw new ArgumentException("A combo needs 2 to 50 legs.");
        if (legs.DistinctBy(l => l.market_slug).Count() != legs.Length) throw new ArgumentException("Each leg must be a different market.");
        var items = legs.Select(l => (JsonNode)new JsonObject
        {
            ["symbol"] = PolymarketApi.Segment(l.market_slug, "market_slug"),
            ["side"] = Money.ParseOutcome(l.outcome) == Outcome.Yes ? "SIDE_BUY" : "SIDE_SELL",
        });
        return ToolSupport.Pruned(api.SendAsync(HttpMethod.Post, "/v1/combos", new JsonObject { ["legs"] = new JsonArray([.. items]) }, ct));
    });

    [McpServerTool(Name = "create_rfq", Destructive = false)]
    [Description("Asks market makers for prices on a combo or other instrument. Commits no money until you accept a quote. Give either quantity or cash_amount.")]
    public Task<string> CreateRfq([Description("Combo id or market slug.")] string symbol, decimal? quantity = null, decimal? cash_amount = null,
        [Description("If a quote only partly fills, leave the rest on the book.")] bool rest_remainder = false, CancellationToken ct = default) => ToolSupport.Run(() =>
    {
        guard.EnsureCanTrade();
        if (quantity is null == cash_amount is null) throw new ArgumentException("Give exactly one of 'quantity' or 'cash_amount'.");
        if ((quantity ?? cash_amount) <= 0) throw new ArgumentException("The size must be greater than 0.");
        var body = new JsonObject { ["symbol"] = PolymarketApi.Segment(symbol, "symbol"), ["restRemainder"] = rest_remainder };
        if (quantity is { } q) body["qtyDecimal"] = Money.Text(q);
        else body["cashOrderQty"] = Money.Text(cash_amount!.Value);
        return ToolSupport.Pruned(api.SendAsync(HttpMethod.Post, "/v1/rfqs", body, ct));
    });

    [McpServerTool(Name = "close_rfq", Destructive = true, Idempotent = true)]
    [Description("Closes your open request for quotes.")]
    public Task<string> CloseRfq(string rfq_id, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        await api.SendAsync(HttpMethod.Delete, $"/v1/rfqs/{PolymarketApi.Segment(rfq_id, "rfq_id")}", null, ct);
        return new { closed = rfq_id };
    });

    [McpServerTool(Name = "accept_rfq_quote", Destructive = true)]
    [Description("Accepts a quote on your request with real money. Accepted does not mean filled: check with list_rfq_quotes and get_order.")]
    public Task<string> AcceptQuote(string rfq_id, string quote_id, [Description("'buy' at the quote's buyPrice or 'sell' at its sellPrice.")] string side, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        var buy = Money.ParseAction(side) == TradeAction.Buy;
        if (guard.HasCap) guard.EnsureWithinCap(await FindQuote(rfq_id, quote_id, ct) is { } q ? RfqExposure.Requester(q, buy) : null);
        await api.SendAsync(HttpMethod.Put, QuotePath(rfq_id, quote_id) + "/accept", new JsonObject { ["acceptedSide"] = buy ? "SIDE_BUY" : "SIDE_SELL" }, ct);
        return new { accepted = quote_id, side, note = "The market maker may still have to confirm. Check with list_rfq_quotes." };
    });

    [McpServerTool(Name = "create_rfq_quote", Destructive = true)]
    [Description("Market makers: offers two-sided prices on someone's request, replacing your earlier quote on it. If accepted and confirmed, this trades real money.")]
    public Task<string> CreateQuote(string rfq_id, [Description("Price the requester pays to buy, 0-1.")] decimal buy_price,
        [Description("Price the requester receives to sell, 0-1.")] decimal sell_price, bool rest_remainder = false, bool post_only = false, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        BetMath.Probability(buy_price, "buy_price");
        BetMath.Probability(sell_price, "sell_price");
        if (sell_price > buy_price) throw new ArgumentException("'sell_price' is above 'buy_price', so you would lose money on both sides. Check they are not swapped.");
        if (guard.HasCap)
        {
            var rfq = (await api.GetAsync("/v1/rfqs", new Query { { "rfqId", rfq_id } }, ct)).Items("rfqs").FirstOrDefault(r => r.Str("id") == rfq_id);
            guard.EnsureWithinCap(rfq is null ? null : RfqExposure.NewQuote(rfq, buy_price, sell_price));
        }
        return await ToolSupport.Pruned(api.SendAsync(HttpMethod.Post, "/v1/rfqs/quotes", new JsonObject
        {
            ["rfqId"] = PolymarketApi.Segment(rfq_id, "rfq_id"), ["buyPrice"] = Money.Text(buy_price), ["sellPrice"] = Money.Text(sell_price),
            ["restRemainder"] = rest_remainder, ["postOnly"] = post_only,
        }, ct));
    });

    [McpServerTool(Name = "confirm_rfq_quote", Destructive = true)]
    [Description("Market makers: confirms your quote after it was accepted, during last look. This submits the trade.")]
    public Task<string> ConfirmQuote(string rfq_id, string quote_id, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        if (guard.HasCap) guard.EnsureWithinCap(await FindQuote(rfq_id, quote_id, ct) is { } q ? RfqExposure.Quoter(q) : null);
        await api.SendAsync(HttpMethod.Put, QuotePath(rfq_id, quote_id) + "/confirm", new JsonObject(), ct);
        return new { confirmed = quote_id };
    });

    [McpServerTool(Name = "delete_rfq_quote", Destructive = true, Idempotent = true)]
    [Description("Market makers: withdraws your quote.")]
    public Task<string> DeleteQuote(string rfq_id, string quote_id, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        await api.SendAsync(HttpMethod.Delete, QuotePath(rfq_id, quote_id), null, ct);
        return new { deleted = quote_id };
    });

    private static string QuotePath(string rfqId, string quoteId) =>
        $"/v1/rfqs/{PolymarketApi.Segment(rfqId, "rfq_id")}/quotes/{PolymarketApi.Segment(quoteId, "quote_id")}";

    private async Task<JsonObject?> FindQuote(string rfqId, string quoteId, CancellationToken ct) =>
        (await api.GetAsync("/v1/rfqs/quotes", new Query { { "rfqId", rfqId }, { "quoteId", quoteId } }, ct)).Items("quotes").FirstOrDefault(q => q.Str("id") == quoteId);
}
