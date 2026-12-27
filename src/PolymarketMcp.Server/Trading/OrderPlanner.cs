using System.ComponentModel;
using System.Net;
using System.Text.Json.Nodes;
using PolymarketMcp.Server.Api;

namespace PolymarketMcp.Server.Trading;

public sealed class OrderInput
{
    [Description("Market slug, or a combo symbol from create_combo.")]
    public required string market_slug { get; init; }
    [Description("Which outcome to trade: 'yes' or 'no'. get_market shows what each side means, e.g. which team.")]
    public required string outcome { get; init; }
    [Description("'buy' or 'sell'. Selling only closes contracts you hold; to bet against an outcome, buy the other one.")]
    public required string action { get; init; }
    [Description("'limit' (default) or 'market'. Market orders are sent as immediate-or-cancel limits capped by max_slippage.")]
    public string order_type { get; init; } = "limit";
    [Description("Limit price in dollars (0-1) of the outcome being traded. For 'no', give the NO price. Required for limit orders.")]
    public decimal? price { get; init; }
    [Description("Number of contracts. Give either quantity or cash_amount.")]
    public decimal? quantity { get; init; }
    [Description("Buys only: most dollars to spend, including estimated taker fees. Converted to contracts.")]
    public decimal? cash_amount { get; init; }
    [Description("Limit orders: gtc (default), gtd (needs expires_at), ioc or fok.")]
    public string? time_in_force { get; init; }
    [Description("ISO-8601 expiry for gtd orders, e.g. 2027-01-31T18:00:00Z.")]
    public string? expires_at { get; init; }
    [Description("Only rest on the book as a maker; reject if it would fill immediately.")]
    public bool post_only { get; init; }
    [Description("Market orders: how many dollars per contract worse than the best price you accept (default 0.02).")]
    public decimal max_slippage { get; init; } = 0.02m;
}

public sealed record MarketRules(string Slug, string? Title, string? YesLabel, string? NoLabel, decimal? Tick, decimal? MinQuantity, bool IsCombo);

/// <summary>A validated order: what goes to the exchange, and what it means in the trader's terms.</summary>
public sealed record OrderPlan(MarketRules Market, Outcome Outcome, TradeAction Action, decimal Price, decimal Quantity,
    decimal MaxFee, bool Immediate, JsonObject Body)
{
    /// <summary>Most cash this order can use. Sells only close holdings, so they cost just the fee.</summary>
    public decimal MaxCost => (Action == TradeAction.Buy ? Price * Quantity : 0) + MaxFee;

    public object Describe() => new
    {
        market = Market.Slug,
        title = Market.Title,
        outcome = Outcome == Outcome.Yes ? "yes" : "no",
        outcome_label = Outcome == Outcome.Yes ? Market.YesLabel : Market.NoLabel,
        action = Action == TradeAction.Buy ? "buy" : "sell",
        quantity = Money.Trim(Quantity),
        limit_price = Money.Trim(Price),
        yes_price_sent = Money.Trim(Money.ForOutcome(Price, Outcome)),
        time_in_force = Body.Str("tif"),
        max_taker_fee = MaxFee,
        max_cost = Action == TradeAction.Buy ? Money.Round4(MaxCost) : (decimal?)null,
        min_proceeds = Action == TradeAction.Sell ? Money.Round4(Price * Quantity - MaxFee) : (decimal?)null,
        payout_if_right = Action == TradeAction.Buy ? Money.Trim(Quantity) : (decimal?)null,
    };
}

public sealed class OrderPlanner(PolymarketApi api, FeeCalculator fees, TimeProvider time)
{
    public async Task<MarketRules> GetRulesAsync(string slug, CancellationToken ct)
    {
        slug = PolymarketApi.Segment(slug, "market_slug");
        try
        {
            var market = (await api.GetPublicAsync($"/v1/market/slug/{slug}", null, ct))["market"];
            if (market is JsonObject)
                return new MarketRules(slug, market.Str("title") ?? market.Str("question"), JsonShaping.SideLabel(market, true),
                    JsonShaping.SideLabel(market, false), market.Dec("orderPriceMinTickSize"), market.Dec("minimumTradeQty"), false);
        }
        catch (PolymarketApiException ex) when (ex.Status == HttpStatusCode.NotFound) { }

        var combos = await api.GetAsync("/v1/combos", new Query { { "symbol", slug } }, ct);
        var combo = combos.Items("combos").FirstOrDefault() ?? throw new ArgumentException($"No market or combo named '{slug}'.");
        return new MarketRules(slug, "Combo", "all legs win", "any leg loses", combo.Dec("tickSize"), null, true);
    }

    public async Task<OrderBook> GetBookAsync(string slug, CancellationToken ct) =>
        OrderBook.Parse(await api.GetPublicAsync($"/v1/markets/{PolymarketApi.Segment(slug, "market_slug")}/book", null, ct));

    /// <summary>Signed holding in YES contracts. Negative means NO contracts.</summary>
    public async Task<decimal> GetHoldingAsync(string slug, CancellationToken ct)
    {
        var positions = (await api.GetAsync("/v1/portfolio/positions", new Query { { "market", slug } }, ct))["positions"] as JsonObject;
        return HoldingOf(positions?[slug]);
    }

    public static decimal HoldingOf(JsonNode? position) => position.Dec("netPositionDecimal") ?? position.Dec("netPosition") ?? 0;

    /// <param name="reserved">Contracts already being sold by earlier orders in the same batch, by market and outcome.</param>
    public async Task<OrderPlan> PlanAsync(OrderInput input, CancellationToken ct, Dictionary<(string, Outcome), decimal>? reserved = null)
    {
        var outcome = Money.ParseOutcome(input.outcome);
        var action = Money.ParseAction(input.action);
        var isMarket = input.order_type?.Trim().ToLowerInvariant() switch
        {
            null or "" or "limit" => false,
            "market" => true,
            _ => throw new ArgumentException("'order_type' must be 'limit' or 'market'."),
        };
        if (input.quantity is null == input.cash_amount is null) throw new ArgumentException("Give exactly one of 'quantity' or 'cash_amount'.");
        if (input.cash_amount is not null && action == TradeAction.Sell) throw new ArgumentException("'cash_amount' only works for buys. Use 'quantity' to sell.");

        var rules = await GetRulesAsync(input.market_slug, ct);
        var tick = rules.Tick is > 0 and { } t ? t : 0.001m;

        decimal price;
        string tif;
        DateTimeOffset? expires = null;
        if (isMarket)
        {
            if (input.price is not null) throw new ArgumentException("Market orders take 'max_slippage', not 'price'. Use a limit order with time_in_force 'ioc' to set an exact price.");
            if (input.post_only || !string.IsNullOrEmpty(input.time_in_force)) throw new ArgumentException("Market orders can't be combined with 'post_only' or 'time_in_force'.");
            price = await WorstPriceAsync(rules.Slug, outcome, action, input.max_slippage, tick, ct);
            tif = "TIME_IN_FORCE_IMMEDIATE_OR_CANCEL";
        }
        else
        {
            price = input.price ?? throw new ArgumentException("Limit orders need a 'price'.");
            CheckPrice(price, tick);
            (tif, expires) = ParseTif(input.time_in_force, input.expires_at, input.post_only);
        }

        var yesPrice = Money.ForOutcome(price, outcome);
        var buysYes = OrderBook.BuysYes(outcome, action);
        var step = rules.MinQuantity is > 0 and { } m ? m : 0.01m;
        decimal quantity;
        if (input.cash_amount is { } cash)
        {
            if (cash <= 0) throw new ArgumentException("'cash_amount' must be greater than 0.");
            quantity = Money.FloorTo(cash / (price + fees.Raw(yesPrice, 1, rules.IsCombo, buysYes)), step);
            // The fee is rounded to whole cents, which can tip the total just over the budget.
            if (price * quantity + fees.ForFill(yesPrice, quantity, rules.IsCombo, buysYes) > cash) quantity -= step;
            if (quantity <= 0) throw new ArgumentException($"${Money.Text(cash)} is too little: the smallest order is {Money.Text(step)} contracts at about ${Money.Text(price)} each.");
        }
        else
        {
            quantity = input.quantity!.Value;
            CheckQuantity(quantity, step);
        }

        if (action == TradeAction.Sell)
        {
            // Selling more than is held would silently open the opposite position on the exchange.
            var net = await GetHoldingAsync(rules.Slug, ct);
            var held = Math.Max(0, outcome == Outcome.Yes ? net : -net);
            var key = (rules.Slug, outcome);
            var pending = reserved?.GetValueOrDefault(key) ?? 0;
            if (quantity > held - pending)
                throw new ArgumentException($"You hold {Money.Text(held)} {(outcome == Outcome.Yes ? "YES" : "NO")} contracts in '{rules.Slug}'" +
                    $"{(pending > 0 ? $", {Money.Text(pending)} of them already in this batch" : "")}, so you can't sell {Money.Text(quantity)}. To bet against an outcome, buy the other one.");
            if (reserved is not null) reserved[key] = pending + quantity;
        }

        var immediate = tif is "TIME_IN_FORCE_IMMEDIATE_OR_CANCEL" or "TIME_IN_FORCE_FILL_OR_KILL";
        var body = new JsonObject
        {
            ["marketSlug"] = rules.Slug,
            ["type"] = "ORDER_TYPE_LIMIT",
            ["price"] = Usd(yesPrice),
            ["quantity"] = JsonValue.Create(Money.Trim(quantity)),
            ["tif"] = tif,
            ["intent"] = Intent(outcome, action),
            // Orders from this server always come from software, and the exchange requires that to be declared.
            ["manualOrderIndicator"] = "MANUAL_ORDER_INDICATOR_AUTOMATIC",
        };
        if (input.post_only) body["participateDontInitiate"] = true;
        if (expires is { } e) body["goodTillTime"] = Stamp(e);
        var fee = input.post_only ? 0 : fees.ForFill(yesPrice, quantity, rules.IsCombo, buysYes);
        return new OrderPlan(rules, outcome, action, price, quantity, fee, immediate, body);
    }

    /// <summary>Best price moved by the allowed slippage, on the tick grid and inside the valid range.</summary>
    private async Task<decimal> WorstPriceAsync(string slug, Outcome outcome, TradeAction action, decimal slippage, decimal tick, CancellationToken ct)
    {
        if (slippage is < 0 or >= 1) throw new ArgumentException("'max_slippage' must be between 0 and 1 dollars.");
        var best = (await GetBookAsync(slug, ct)).TakerLevels(outcome, action).FirstOrDefault()?.Price
            ?? throw new ArgumentException($"Nobody is currently on the other side of this trade in '{slug}'. Place a limit order instead.");
        var allowance = Money.FloorTo(slippage, tick);
        return Math.Clamp(action == TradeAction.Buy ? best + allowance : best - allowance, tick, 1 - tick);
    }

    public static void CheckPrice(decimal price, decimal tick)
    {
        if (price < tick || price > 1 - tick) throw new ArgumentException($"'price' must be from {Money.Text(tick)} to {Money.Text(1 - tick)} dollars, got {Money.Text(price)}.");
        if (!Money.Aligned(price, tick)) throw new ArgumentException($"'price' must be a multiple of this market's tick size, {Money.Text(tick)}.");
    }

    public static void CheckQuantity(decimal quantity, decimal step)
    {
        if (quantity <= 0) throw new ArgumentException("'quantity' must be greater than 0.");
        if (!Money.Aligned(quantity, step)) throw new ArgumentException($"'quantity' must be a multiple of {Money.Text(step)} contracts in this market.");
    }

    public (string Tif, DateTimeOffset? Expires) ParseTif(string? value, string? expiresAt, bool postOnly)
    {
        var tif = value?.Trim().ToLowerInvariant() switch
        {
            null or "" => string.IsNullOrWhiteSpace(expiresAt) ? "TIME_IN_FORCE_GOOD_TILL_CANCEL" : "TIME_IN_FORCE_GOOD_TILL_DATE",
            "gtc" => "TIME_IN_FORCE_GOOD_TILL_CANCEL",
            "gtd" => "TIME_IN_FORCE_GOOD_TILL_DATE",
            "ioc" => "TIME_IN_FORCE_IMMEDIATE_OR_CANCEL",
            "fok" => "TIME_IN_FORCE_FILL_OR_KILL",
            _ => throw new ArgumentException("'time_in_force' must be gtc, gtd, ioc or fok."),
        };
        if (postOnly && tif is ("TIME_IN_FORCE_IMMEDIATE_OR_CANCEL" or "TIME_IN_FORCE_FILL_OR_KILL"))
            throw new ArgumentException("'post_only' needs time_in_force gtc or gtd.");

        var expires = Tools.ToolSupport.ParseDate(expiresAt, "expires_at");
        if (tif == "TIME_IN_FORCE_GOOD_TILL_DATE")
        {
            if (expires is null) throw new ArgumentException("gtd orders need 'expires_at'.");
            if (expires <= time.GetUtcNow()) throw new ArgumentException("'expires_at' is in the past.");
        }
        else if (expires is not null) throw new ArgumentException("'expires_at' only applies to gtd orders.");
        return (tif, expires);
    }

    public static string Intent(Outcome outcome, TradeAction action) => (outcome, action) switch
    {
        (Outcome.Yes, TradeAction.Buy) => "ORDER_INTENT_BUY_LONG",
        (Outcome.Yes, TradeAction.Sell) => "ORDER_INTENT_SELL_LONG",
        (Outcome.No, TradeAction.Buy) => "ORDER_INTENT_BUY_SHORT",
        _ => "ORDER_INTENT_SELL_SHORT",
    };

    public static (Outcome Outcome, TradeAction Action)? ParseIntent(string? intent) => intent switch
    {
        "ORDER_INTENT_BUY_LONG" => (Outcome.Yes, TradeAction.Buy),
        "ORDER_INTENT_SELL_LONG" => (Outcome.Yes, TradeAction.Sell),
        "ORDER_INTENT_BUY_SHORT" => (Outcome.No, TradeAction.Buy),
        "ORDER_INTENT_SELL_SHORT" => (Outcome.No, TradeAction.Sell),
        _ => null,
    };

    public static JsonObject Usd(decimal value) => new() { ["value"] = Money.Text(value), ["currency"] = "USD" };
    public static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
}
