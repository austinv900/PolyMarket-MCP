using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using PolymarketMcp.Server.Api;
using PolymarketMcp.Server.Trading;

namespace PolymarketMcp.Server.Tools;

/// <summary>Tools that move real money. Not registered at all when READ_ONLY is set.</summary>
[McpServerToolType]
public sealed class TradingTools(PolymarketApi api, OrderPlanner planner, TradeGuard guard)
{
    [McpServerTool(Name = "place_order", Destructive = true)]
    [Description("Places a real order with real money. Call preview_order first and get the user's approval unless they have already authorised automatic trading. If the result is uncertain, retry only with the same idempotency_key.")]
    public Task<string> PlaceOrder(OrderInput order,
        [Description("Only when retrying: the key returned by the earlier attempt, so the order can't be placed twice.")] string? idempotency_key = null,
        CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        return await PlaceAsync(order, idempotency_key, ct);
    });

    [McpServerTool(Name = "place_orders", Destructive = true)]
    [Description("Places up to 20 real orders in one request. If any fails validation none are sent. The exchange then handles each separately, so check results with get_order. The server's cost limit applies to each order.")]
    public Task<string> PlaceOrders([Description("1-20 orders.")] OrderInput[] orders, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        if (orders.Length is 0 or > 20) throw new ArgumentException("Give 1 to 20 orders.");
        var plans = new List<OrderPlan>();
        var reserved = new Dictionary<(string, Outcome), decimal>();
        for (var i = 0; i < orders.Length; i++)
        {
            try
            {
                var plan = await planner.PlanAsync(orders[i], ct, reserved);
                guard.EnsureWithinCap(plan.MaxCost);
                plans.Add(plan);
            }
            catch (ArgumentException ex) { throw new ArgumentException($"Order {i + 1}: {ex.Message} Nothing was placed."); }
        }
        var r = await api.SendAsync(HttpMethod.Post, "/v1/orders/batched", new JsonObject { ["orders"] = new JsonArray([.. plans.Select(p => (JsonNode)p.Body)]) }, ct);
        var ids = (r["createdOrderIds"] as JsonArray)?.Select(i => i?.ToString()).ToList() ?? [];
        return new
        {
            submitted = plans.Select((p, i) => new { order_id = i < ids.Count ? ids[i] : null, terms = p.Describe() }).ToList(),
            total_max_cost = Money.Round4(plans.Sum(p => p.MaxCost)),
            note = "Submitted is not filled. Check each order_id with get_order.",
        };
    });

    [McpServerTool(Name = "modify_order", Destructive = true)]
    [Description("Changes the price, quantity or expiry of a working limit order. The exchange cancels and replaces it, so it can lose its place in the queue.")]
    public Task<string> ModifyOrder(string order_id,
        [Description("New price for the outcome this order trades (the NO price for a NO order).")] decimal? price = null,
        [Description("New total contracts, including any already filled.")] decimal? quantity = null,
        [Description("gtc, gtd, ioc or fok. Unchanged if left out.")] string? time_in_force = null,
        [Description("New ISO-8601 expiry for gtd.")] string? expires_at = null,
        [Description("Maker only. Polymarket does not report the current setting, so set it again if you need it.")] bool post_only = false,
        CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        if (price is null && quantity is null && time_in_force is null && expires_at is null) throw new ArgumentException("Give something to change.");
        var id = PolymarketApi.Segment(order_id, "order_id");
        var order = (await api.GetAsync($"/v1/order/{id}", null, ct))["order"];
        var state = OrderView.State(order);
        if (OrderView.IsFinal(state)) throw new ArgumentException($"This order is already {state} and can't be changed.");
        if (OrderPlanner.ParseIntent(order.Str("intent")) is not var (outcome, action) || order.Str("marketSlug") is not { } slug)
            throw new ArgumentException("Could not read this order's current terms. Cancel it and place a new one.");

        var rules = await planner.GetRulesAsync(slug, ct);
        var newPrice = price ?? Money.ForOutcome(order.Dec("price") ?? 0, outcome);
        var newQuantity = quantity ?? order.Dec("quantity") ?? 0;
        OrderPlanner.CheckPrice(newPrice, rules.Tick ?? 0.001m);
        OrderPlanner.CheckQuantity(newQuantity, rules.MinQuantity ?? 0.01m);
        if (newQuantity <= (order.Dec("cumQuantity") ?? 0)) throw new ArgumentException("'quantity' must be more than what has already filled. Cancel the order instead.");

        string tif;
        string? expiry;
        if (time_in_force is null && expires_at is null)
            (tif, expiry) = (order.Str("tif") ?? "TIME_IN_FORCE_GOOD_TILL_CANCEL", order.Str("goodTillTime"));
        else
        {
            var (t, e) = planner.ParseTif(time_in_force, expires_at, post_only);
            (tif, expiry) = (t, e is { } when ? OrderPlanner.Stamp(when) : null);
        }

        if (action == TradeAction.Buy) guard.EnsureWithinCap(newPrice * newQuantity);
        else
        {
            var net = await planner.GetHoldingAsync(slug, ct);
            var held = Math.Max(0, outcome == Outcome.Yes ? net : -net);
            if (newQuantity - (order.Dec("cumQuantity") ?? 0) > held) throw new ArgumentException($"You only hold {Money.Text(held)} contracts to sell.");
        }

        var body = new JsonObject
        {
            ["marketSlug"] = slug, ["price"] = OrderPlanner.Usd(Money.ForOutcome(newPrice, outcome)),
            ["quantity"] = JsonValue.Create(Money.Trim(newQuantity)), ["tif"] = tif,
        };
        if (tif == "TIME_IN_FORCE_GOOD_TILL_DATE" && expiry is not null) body["goodTillTime"] = expiry;
        if (post_only) body["participateDontInitiate"] = true;
        await api.SendAsync(HttpMethod.Post, $"/v1/order/{id}/modify", body, ct);
        return new { order_id = id, requested = new { price = newPrice, quantity = newQuantity, time_in_force = tif, expires_at = expiry }, note = "Change requested. Confirm with get_order." };
    });

    [McpServerTool(Name = "cancel_orders", Destructive = true, Idempotent = true)]
    [Description("Cancels up to 20 specific orders. Parts already filled stay filled.")]
    public Task<string> CancelOrders([Description("Order IDs, 1-20.")] string[] order_ids, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        if (order_ids.Length is 0 or > 20) throw new ArgumentException("Give 1 to 20 order IDs.");
        var results = await Task.WhenAll(order_ids.Distinct().Select(async raw =>
        {
            var id = PolymarketApi.Segment(raw, "order_ids");
            JsonNode? order = null;
            try { order = (await api.GetAsync($"/v1/order/{id}", null, ct))["order"]; }
            catch (PolymarketApiException) { } // the lookup is a courtesy; never let it stop a cancel
            try
            {
                if (OrderView.IsFinal(OrderView.State(order))) return new { order_id = id, result = "already " + OrderView.State(order) };
                await api.SendAsync(HttpMethod.Post, $"/v1/order/{id}/cancel",
                    order.Str("marketSlug") is { } slug ? new JsonObject { ["marketSlug"] = slug } : new JsonObject(), ct);
                return new { order_id = id, result = "cancel requested" };
            }
            catch (PolymarketApiException ex) { return new { order_id = id, result = "failed: " + ex.Message }; }
        }));
        return new { results, note = "Confirm with get_order: an order can still fill before its cancel is processed." };
    });

    [McpServerTool(Name = "cancel_all_orders", Destructive = true, Idempotent = true)]
    [Description("Cancels every open order, or every open order in the given markets.")]
    public Task<string> CancelAllOrders([Description("Only these markets. Leave out to cancel everything.")] string[]? market_slugs = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        var slugs = (market_slugs ?? []).Select(s => (JsonNode)PolymarketApi.Segment(s, "market_slugs")).ToArray();
        var r = await api.SendAsync(HttpMethod.Post, "/v1/orders/open/cancel", new JsonObject { ["slugs"] = new JsonArray(slugs) }, ct);
        return new { cancel_requested = r["canceledOrderIds"] ?? new JsonArray(), note = "Confirm with get_open_orders." };
    });

    [McpServerTool(Name = "close_position", Destructive = true)]
    [Description("Sells some or all of a position at the market, giving up at most max_slippage from the best price. Anything that can't fill at that price stays open.")]
    public Task<string> ClosePosition(string market_slug,
        [Description("Share of the position to sell, above 0 and up to 1.")] decimal fraction = 1,
        [Description("Dollars per contract worse than the best price you accept.")] decimal max_slippage = 0.02m, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        guard.EnsureCanTrade();
        if (fraction is <= 0 or > 1) throw new ArgumentException("'fraction' must be above 0 and at most 1.");
        var rules = await planner.GetRulesAsync(market_slug, ct);
        var net = await planner.GetHoldingAsync(rules.Slug, ct);
        if (net == 0) throw new ArgumentException($"You have no open position in '{rules.Slug}'.");
        var quantity = Money.FloorTo(Math.Abs(net) * fraction, rules.MinQuantity ?? 0.01m);
        if (quantity <= 0) throw new ArgumentException("That is less than this market's minimum quantity.");
        return await PlaceAsync(new OrderInput
        {
            market_slug = rules.Slug, outcome = net > 0 ? "yes" : "no", action = "sell", order_type = "market", quantity = quantity, max_slippage = max_slippage,
        }, null, ct);
    });

    private async Task<object?> PlaceAsync(OrderInput order, string? idempotencyKey, CancellationToken ct)
    {
        if (idempotencyKey is not null && (idempotencyKey.Length is 0 or > 255 || !idempotencyKey.All(c => c is > ' ' and <= '~')))
            throw new ArgumentException("'idempotency_key' must be 1 to 255 visible characters.");
        var plan = await planner.PlanAsync(order, ct);
        guard.EnsureWithinCap(plan.MaxCost);
        if (plan.Immediate)
        {
            plan.Body["synchronousExecution"] = true;
            plan.Body["maxBlockTime"] = "5";
        }

        var key = idempotencyKey ?? Guid.NewGuid().ToString();
        try
        {
            var r = await api.SendAsync(HttpMethod.Post, "/v1/orders", plan.Body, ct, key);
            return new
            {
                order_id = r.Str("id"), terms = plan.Describe(), result = OrderView.FromExecutions(r), idempotency_key = key,
                note = "Accepted is not filled. Use get_order or wait_for_order with the order_id for the current state.",
            };
        }
        catch (PolymarketApiException ex) when (ex.OutcomeUnknown)
        {
            throw new McpException($"{ex.Message} The order may or may not have been placed. Check get_open_orders and get_activities first. " +
                $"If it is not there, retry with the same terms and idempotency_key '{key}'.");
        }
    }
}
