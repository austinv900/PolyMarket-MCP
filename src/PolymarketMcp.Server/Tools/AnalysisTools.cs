using System.ComponentModel;
using ModelContextProtocol.Server;
using PolymarketMcp.Server.Api;
using PolymarketMcp.Server.Trading;

namespace PolymarketMcp.Server.Tools;

[McpServerToolType]
public sealed class AnalysisTools(PolymarketApi api, OrderPlanner planner, FeeCalculator fees, TimeProvider time)
{
    private const string FeeNote = "Fees are taker fees before any rebate.";

    [McpServerTool(Name = "estimate_fill", ReadOnly = true)]
    [Description("Walks the live order book to show what a market order would really cost or return: average price, slippage and fees. Places nothing.")]
    public Task<string> EstimateFill(string market_slug, [Description("'yes' or 'no'.")] string outcome, [Description("'buy' or 'sell'.")] string action = "buy",
        [Description("Contracts. Give either quantity or cash_amount.")] decimal? quantity = null,
        [Description("Buys only: dollars to spend including fees.")] decimal? cash_amount = null,
        [Description("Worst acceptable price for this outcome.")] decimal? limit_price = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var (side, act) = (Money.ParseOutcome(outcome), Money.ParseAction(action));
        if (quantity is null == cash_amount is null) throw new ArgumentException("Give exactly one of 'quantity' or 'cash_amount'.");
        if (cash_amount is not null && act == TradeAction.Sell) throw new ArgumentException("'cash_amount' only works for buys.");
        if ((quantity ?? cash_amount) <= 0) throw new ArgumentException("The amount must be greater than 0.");
        var rules = await planner.GetRulesAsync(market_slug, ct);
        var fill = (await planner.GetBookAsync(market_slug, ct)).Estimate(side, act, quantity, cash_amount, limit_price, rules.MinQuantity ?? 0.01m, fees, rules.IsCombo);
        return new
        {
            market = rules.Slug, title = rules.Title, outcome, outcome_label = side == Outcome.Yes ? rules.YesLabel : rules.NoLabel, action,
            filled = fill.Filled, unfilled = fill.Unfilled > 0 ? fill.Unfilled : (decimal?)null,
            best_price = fill.BestPrice, average_price = fill.AveragePrice, worst_price = fill.WorstPrice, slippage = fill.Slippage, levels_used = fill.LevelsUsed,
            fees = fill.Fees,
            total_cost = act == TradeAction.Buy ? fill.NetCash(act) : (decimal?)null,
            net_proceeds = act == TradeAction.Sell ? fill.NetCash(act) : (decimal?)null,
            breakeven_probability = act == TradeAction.Buy && fill.Filled > 0 ? Money.Round4(fill.NetCash(act) / fill.Filled) : (decimal?)null,
            payout_if_right = act == TradeAction.Buy ? fill.Filled : (decimal?)null,
            note = FeeNote,
        };
    });

    [McpServerTool(Name = "analyze_bet", ReadOnly = true)]
    [Description("Judges a possible bet against your own probability estimate: edge, expected value, breakeven and a Kelly stake, at real book prices after fees. The answer is only as good as the probability you supply.")]
    public Task<string> AnalyzeBet(string market_slug, [Description("'yes' or 'no': the outcome to buy.")] string outcome,
        [Description("Your estimated chance, 0-1, that this outcome wins. For 'no', the chance that NO wins.")] decimal probability,
        [Description("Money available for betting, used for sizing. Default: this account's buying power.")] decimal? bankroll = null,
        [Description("Share of the full Kelly stake to use, 0-1. A quarter is a common, more cautious choice.")] decimal kelly_fraction = 0.25m,
        [Description("Most dollars to stake whatever Kelly says.")] decimal? max_stake = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var side = Money.ParseOutcome(outcome);
        BetMath.Probability(probability, "probability");
        if (kelly_fraction is <= 0 or > 1) throw new ArgumentException("'kelly_fraction' must be above 0 and at most 1.");
        var rules = await planner.GetRulesAsync(market_slug, ct);
        var step = rules.MinQuantity ?? 0.01m;
        var book = await planner.GetBookAsync(market_slug, ct);
        var best = book.TakerLevels(side, TradeAction.Buy).FirstOrDefault()?.Price
            ?? throw new ArgumentException("Nobody is selling this outcome right now, so there is no price to analyze.");
        bankroll ??= (await api.GetAsync("/v1/account/balances", null, ct)).Items("balances").FirstOrDefault(b => b.Str("currency") == "USD").Dec("buyingPower")
            ?? throw new ArgumentException("Could not read buying power. Give 'bankroll'.");

        decimal CostAt(decimal price) => price + fees.Raw(Money.ForOutcome(price, side), 1, rules.IsCombo, side == Outcome.Yes);
        var cost = CostAt(best);
        var kelly = BetMath.Kelly(probability, cost);
        var stake = Math.Min(bankroll.Value * kelly * kelly_fraction, max_stake ?? decimal.MaxValue);

        // Never buy past the price where the edge is gone, however large the stake.
        var limit = book.TakerLevels(side, TradeAction.Buy).Where(l => CostAt(l.Price) < probability).Select(l => (decimal?)l.Price).LastOrDefault();
        var fill = stake > 0 && limit is not null ? book.Estimate(side, TradeAction.Buy, null, stake, limit, step, fees, rules.IsCombo) : null;
        var perContract = fill is { Filled: > 0 } ? fill.NetCash(TradeAction.Buy) / fill.Filled : (decimal?)null;
        return new
        {
            market = rules.Slug, title = rules.Title, outcome, outcome_label = side == Outcome.Yes ? rules.YesLabel : rules.NoLabel,
            your_probability = probability,
            best_price = best,
            cost_with_fee = Money.Round4(cost),
            breakeven_probability = Money.Round4(cost),
            edge = Money.Round4(probability - cost),
            expected_profit_per_contract = Money.Round4(BetMath.ExpectedValue(probability, cost)),
            expected_return = Money.Round4((probability - cost) / cost),
            has_edge = probability > cost,
            full_kelly_share_of_bankroll = Money.Round4(kelly),
            bankroll,
            suggested = perContract is { } c ? new
            {
                contracts = fill!.Filled, total_cost = fill.NetCash(TradeAction.Buy), average_price = fill.AveragePrice, limit_price = fill.WorstPrice,
                fees = fill.Fees,
                expected_profit = Money.Cents((probability - c) * fill.Filled),
                profit_if_right = Money.Cents(fill.Filled - fill.NetCash(TradeAction.Buy)),
                loss_if_wrong = Money.Cents(fill.NetCash(TradeAction.Buy)),
            } : null,
            note = (probability > cost ? "" : "At your probability this bet loses money on average. ") + FeeNote,
        };
    });

    [McpServerTool(Name = "analyze_position", ReadOnly = true)]
    [Description("Compares selling a position now with holding it: exact exit proceeds from the live book, payoffs, and the win probability at which holding beats selling.")]
    public Task<string> AnalyzePosition(string market_slug,
        [Description("Your estimated chance, 0-1, that the outcome you hold wins. Adds a sell-or-hold comparison.")] decimal? probability = null,
        [Description("Your average entry price for the outcome you hold. Needed for profit figures on NO positions.")] decimal? entry_price = null,
        CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        if (probability is { } p0) BetMath.Probability(p0, "probability");
        if (entry_price is { } e0) BetMath.Probability(e0, "entry_price");
        var rules = await planner.GetRulesAsync(market_slug, ct);
        var positions = await api.GetAsync("/v1/portfolio/positions", new Query { { "market", rules.Slug } }, ct);
        var h = Holding.From(rules.Slug, positions["positions"]?[rules.Slug]) ?? throw new ArgumentException($"You have no open position in '{rules.Slug}'.");
        var fill = (await planner.GetBookAsync(rules.Slug, ct)).Estimate(h.Outcome, TradeAction.Sell, h.Quantity, null, null, rules.MinQuantity ?? 0.01m, fees, rules.IsCombo);
        var proceeds = fill.NetCash(TradeAction.Sell);
        var entry = entry_price ?? h.EntryPrice;
        var cost = entry * h.Quantity;
        var breakeven = fill.Filled > 0 ? Money.Round4(proceeds / fill.Filled) : (decimal?)null;
        return new
        {
            market = rules.Slug, title = rules.Title, outcome = h.Outcome.ToString().ToLowerInvariant(),
            outcome_label = h.Outcome == Outcome.Yes ? rules.YesLabel : rules.NoLabel,
            contracts = h.Quantity,
            entry_price = entry is { } e ? Money.Round4(e) : (decimal?)null,
            sell_now = new
            {
                contracts_sellable = fill.Filled, average_price = fill.AveragePrice, worst_price = fill.WorstPrice, fees = fill.Fees, net_proceeds = proceeds,
                profit = proceeds - entry * fill.Filled is { } s ? Money.Cents(s) : (decimal?)null,
            },
            hold = new
            {
                payout_if_wins = h.Quantity,
                profit_if_wins = h.Quantity - cost is { } w ? Money.Cents(w) : (decimal?)null,
                loss_if_loses = cost is { } l ? Money.Cents(l) : (decimal?)null,
                expected_payout = probability * h.Quantity is { } x ? Money.Cents(x) : (decimal?)null,
            },
            hold_if_win_probability_above = breakeven,
            better_on_average = probability is { } p && breakeven is { } b ? p > b ? "hold" : "sell" : null,
            note = (entry is null ? "Give entry_price for profit figures: Polymarket does not document how it reports the cost of NO positions. " : "") + FeeNote,
        };
    });

    [McpServerTool(Name = "analyze_event", ReadOnly = true)]
    [Description("Compares prices across an event's markets: implied chance of each outcome with the bookmaker-style margin removed, plus a check for mispriced sets. Only meaningful for markets where exactly one outcome can win, such as 'who will win the title'.")]
    public Task<string> AnalyzeEvent(string event_slug,
        [Description("Only markets of this type, as shown by get_event, e.g. futures.")] string? market_type = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var e = (await api.GetPublicAsync($"/v1/events/slug/{PolymarketApi.Segment(event_slug, "event_slug")}", null, ct))["event"];
        var groups = e.Items("markets").Where(m => m.Flag("closed") is not true)
            .GroupBy(m => m.Str("sportsMarketType") ?? m.Str("marketType") ?? "other")
            .Where(g => market_type is null || g.Key.Equals(market_type, StringComparison.OrdinalIgnoreCase)).ToList();
        if (groups.Count == 0) throw new ArgumentException("This event has no open markets of that type.");
        return new
        {
            @event = event_slug,
            title = e.Str("title"),
            groups = groups.Select(g => EventPricing.Analyze(g.Key, [.. g.Select(m =>
                new EventPricing.Quote(m.Str("slug")!, m.Str("title") ?? m.Str("question"), m.Dec("bestBidQuote"), m.Dec("bestAskQuote")))], fees)).ToList(),
            note = "Assumes exactly one market per group resolves YES. Check the rules: ties, late additions or outcomes with no market break that. Confirm sizes with get_quotes and estimate_fill before acting.",
        };
    });

    [McpServerTool(Name = "scan_markets", ReadOnly = true)]
    [Description("Screens open markets by price, spread and start time, to find liquid or soon-to-start candidates. Checks up to 500 markets.")]
    public Task<string> ScanMarkets(string[]? categories = null, [Description("Market types, e.g. moneyline.")] string[]? market_types = null,
        [Description("Lowest YES ask.")] decimal min_price = 0.05m, [Description("Highest YES ask.")] decimal max_price = 0.95m,
        [Description("Widest bid-ask spread in dollars.")] decimal max_spread = 0.03m,
        [Description("Only markets starting within this many hours from now.")] int? starts_within_hours = null,
        [Description("'spread' (tightest first) or 'start_time' (soonest first).")] string sort_by = "spread",
        [Description("Results, 1-50.")] int limit = 20, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        ToolSupport.Limit(limit, 50);
        if (sort_by is not ("spread" or "start_time")) throw new ArgumentException("'sort_by' must be 'spread' or 'start_time'.");
        var now = time.GetUtcNow();
        var found = new List<(System.Text.Json.Nodes.JsonObject Market, decimal Spread, DateTimeOffset? Start)>();
        var scanned = 0;
        var more = true;
        for (var offset = 0; offset < 500 && more; offset += 100)
        {
            var page = (await api.GetPublicAsync("/v1/markets", new Query
            {
                { "limit", 100 }, { "offset", offset }, { "active", true }, { "closed", false }, { "categories", categories }, { "marketTypes", market_types },
            }, ct)).Items("markets").ToList();
            scanned += page.Count;
            more = page.Count == 100;
            foreach (var m in page)
            {
                if (m.Dec("bestBidQuote") is not { } bid || m.Dec("bestAskQuote") is not { } ask) continue;
                var start = m.Time("gameStartTime");
                if (ask < min_price || ask > max_price || ask - bid > max_spread) continue;
                if (starts_within_hours is { } h && (start is null || start < now || start > now.AddHours(h))) continue;
                found.Add((m, ask - bid, start));
            }
        }
        var sorted = sort_by == "spread" ? found.OrderBy(f => f.Spread).ThenBy(f => f.Start) : found.OrderBy(f => f.Start ?? DateTimeOffset.MaxValue).ThenBy(f => f.Spread);
        return new { scanned, more_markets_not_scanned = more, matches = found.Count, markets = sorted.Take(limit).Select(f => JsonShaping.MarketSummary(f.Market)).ToList() };
    });

    [McpServerTool(Name = "convert_odds", ReadOnly = true, OpenWorld = false)]
    [Description("Converts odds between probability, percent, decimal and American formats, to compare a sportsbook line with a market price. Sportsbook odds include the book's margin.")]
    public Task<string> ConvertOdds(decimal value, [Description("Format of value: probability, percent, decimal or american.")] string format) =>
        ToolSupport.Run(() => Task.FromResult<object?>(BetMath.Describe(BetMath.FromOdds(format, value))));
}
