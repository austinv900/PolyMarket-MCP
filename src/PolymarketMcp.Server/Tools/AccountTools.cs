using System.ComponentModel;
using ModelContextProtocol.Server;
using PolymarketMcp.Server.Api;
using PolymarketMcp.Server.Auth;
using PolymarketMcp.Server.Options;
using PolymarketMcp.Server.Trading;

namespace PolymarketMcp.Server.Tools;

[McpServerToolType]
public sealed class AccountTools(PolymarketApi api, ICurrentAccount account, ServerOptions options, Portfolio portfolio, TimeProvider time)
{
    [McpServerTool(Name = "get_account", ReadOnly = true)]
    [Description("Shows which account is signed in, whether it can trade, this server's order limits, and its balances and buying power.")]
    public Task<string> GetAccount(CancellationToken ct = default) => ToolSupport.Run(async () => new
    {
        key_id = account.Credentials.MaskedKeyId,
        can_trade = !options.ReadOnly && account.Scopes.Contains(Scopes.Trade),
        max_order_cost_usd = options.MaxOrderCostUsd,
        balances = JsonShaping.Prune((await api.GetAsync("/v1/account/balances", null, ct))["balances"]),
    });

    [McpServerTool(Name = "get_positions", ReadOnly = true)]
    [Description("Raw positions as Polymarket reports them. netPositionDecimal is positive for YES contracts and negative for NO. For values and profit, get_portfolio_summary is usually better.")]
    public Task<string> GetPositions([Description("Only this market.")] string? market_slug = null,
        [Description("Page size, 1-100.")] int limit = 50, [Description("nextCursor from the previous page.")] string? cursor = null, CancellationToken ct = default) =>
        ToolSupport.Run(() => ToolSupport.Pruned(api.GetAsync("/v1/portfolio/positions",
            new Query { { "market", market_slug }, { "limit", ToolSupport.Limit(limit, 100) }, { "cursor", cursor } }, ct)));

    [McpServerTool(Name = "get_activities", ReadOnly = true)]
    [Description("Account history, newest first: trades, settlements, deposits, withdrawals and rewards. Trade prices are YES prices.")]
    public Task<string> GetActivities([Description("Only this market.")] string? market_slug = null,
        [Description("Any of: trade, position_resolution, account_deposit, account_advanced_deposit, account_withdrawal, referral_bonus, transfer, taker_fee_rebate, liquidity_program.")] string[]? types = null,
        bool oldest_first = false, [Description("Page size, 1-100.")] int limit = 25, [Description("nextCursor from the previous page.")] string? cursor = null,
        CancellationToken ct = default) => ToolSupport.Run(() => ToolSupport.Pruned(api.GetAsync("/v1/portfolio/activities", new Query
        {
            { "marketSlug", market_slug }, { "limit", ToolSupport.Limit(limit, 100) }, { "cursor", cursor },
            { "sortOrder", oldest_first ? "SORT_ORDER_ASCENDING" : "SORT_ORDER_DESCENDING" },
            { "types", types?.Select(t => ToolSupport.Enum(t, "ACTIVITY_TYPE_", "TRADE", "POSITION_RESOLUTION", "ACCOUNT_DEPOSIT", "ACCOUNT_ADVANCED_DEPOSIT",
                "ACCOUNT_WITHDRAWAL", "REFERRAL_BONUS", "TRANSFER", "TAKER_FEE_REBATE", "LIQUIDITY_PROGRAM")).ToArray() },
        }, ct)));

    [McpServerTool(Name = "get_incentive_earnings", ReadOnly = true)]
    [Description("Rewards this account has earned from incentive programs, by market and day (Eastern Time).")]
    public Task<string> GetIncentiveEarnings([Description("YYYY-MM-DD.")] string? start_date = null, [Description("YYYY-MM-DD.")] string? end_date = null,
        string? market_slug = null, CancellationToken ct = default) => ToolSupport.Run(() => ToolSupport.Pruned(api.GetAsync("/v1/incentives/earnings", new Query
        {
            { "start_date", ToolSupport.ParseDate(start_date, "start_date")?.ToString("yyyy-MM-dd") },
            { "end_date", ToolSupport.ParseDate(end_date, "end_date")?.ToString("yyyy-MM-dd") }, { "market_slug", market_slug },
        }, ct)));

    [McpServerTool(Name = "get_portfolio_summary", ReadOnly = true)]
    [Description("Every open position at what it could be sold for now, with payout if it wins, exposure by event and balances. Unrealized profit is only shown for YES positions, because Polymarket does not document how it reports the cost of NO positions.")]
    public Task<string> GetPortfolioSummary(CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var balancesTask = api.GetAsync("/v1/account/balances", null, ct);
        var (all, truncated) = await portfolio.LoadAsync(ct);
        var open = all.Where(h => !h.Expired).ToList();
        var priced = await Task.WhenAll(open.Select(async h => (Holding: h, Exit: await portfolio.ExitPriceAsync(h.Market, h.Outcome, ct))));
        var rows = priced.Select(p => new
        {
            market = p.Holding.Market,
            title = p.Holding.Title,
            @event = p.Holding.EventSlug,
            outcome = p.Holding.Outcome.ToString().ToLowerInvariant(),
            contracts = p.Holding.Quantity,
            entry_price = p.Holding.EntryPrice is { } e ? Money.Round4(e) : (decimal?)null,
            reported_cost = p.Holding.ReportedCost,
            exit_price = p.Exit,
            value_now = p.Exit * p.Holding.Quantity is { } v ? Money.Cents(v) : (decimal?)null,
            unrealized_profit = (p.Exit - p.Holding.EntryPrice) * p.Holding.Quantity is { } u ? Money.Cents(u) : (decimal?)null,
            payout_if_wins = p.Holding.Quantity,
            realized_profit = p.Holding.Realized,
        }).OrderByDescending(r => r.value_now ?? 0).ToList();
        var total = rows.Sum(r => r.value_now ?? 0);
        return new
        {
            balances = JsonShaping.Prune((await balancesTask)["balances"]),
            open_positions = rows.Count,
            total_value_now = total,
            unrealized_profit_yes_positions = rows.Sum(r => r.unrealized_profit ?? 0),
            positions_without_a_buyer = rows.Count(r => r.exit_price is null),
            largest_events = rows.GroupBy(r => r.@event ?? r.market).Select(g => new
            {
                @event = g.Key, positions = g.Count(), value_now = g.Sum(r => r.value_now ?? 0),
                share_of_value = total > 0 ? Math.Round(g.Sum(r => r.value_now ?? 0) / total, 3) : (decimal?)null,
            }).OrderByDescending(g => g.value_now).Take(10).ToList(),
            positions = rows,
            expired_awaiting_settlement = all.Count - open.Count,
            incomplete = truncated ? true : (bool?)null,
            note = "Values use the best bid only and leave out fees and depth. Use analyze_position for an exact exit estimate.",
        };
    });

    [McpServerTool(Name = "get_performance_report", ReadOnly = true)]
    [Description("Realized results over recent days: profit from trading and settlements, win rate on settled markets, best and worst markets, deposits, withdrawals and rewards.")]
    public Task<string> GetPerformanceReport([Description("Days to look back, 1-365.")] int days = 30, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        if (days is < 1 or > 365) throw new ArgumentException("'days' must be from 1 to 365.");
        var since = time.GetUtcNow().AddDays(-days);
        var report = new Performance();
        string? cursor = null;
        var complete = false;
        for (var page = 0; page < 30 && !complete; page++)
        {
            var r = await api.GetAsync("/v1/portfolio/activities", new Query { { "limit", 100 }, { "sortOrder", "SORT_ORDER_DESCENDING" }, { "cursor", cursor } }, ct);
            foreach (var activity in r.Items("activities"))
            {
                if (Performance.TimeOf(activity) is { } t && t < since) { complete = true; break; }
                report.Add(activity);
            }
            var next = r.Str("nextCursor");
            if (r.Flag("eof") is true || next is null || next == cursor) complete = true;
            cursor = next;
        }
        var ranked = report.ByMarket.OrderByDescending(m => m.Value).ToList();
        var settled = report.Won + report.Lost;
        return new
        {
            since,
            incomplete = complete ? (bool?)null : true,
            realized_profit = Money.Cents(report.TradingPnl + report.SettlementPnl),
            from_trading = Money.Cents(report.TradingPnl),
            from_settlements = Money.Cents(report.SettlementPnl),
            settled_won = report.Won,
            settled_lost = report.Lost,
            win_rate = settled > 0 ? Math.Round(report.Won / (decimal)settled, 3) : (decimal?)null,
            trades = report.Trades,
            voided_trades = report.VoidedTrades,
            volume_at_yes_price = Money.Cents(report.Volume),
            best_markets = ranked.Where(m => m.Value > 0).Take(5).Select(m => new { market = m.Key, profit = Money.Cents(m.Value) }).ToList(),
            worst_markets = ranked.Where(m => m.Value < 0).Reverse().Take(5).Select(m => new { market = m.Key, profit = Money.Cents(m.Value) }).ToList(),
            deposits = Money.Cents(report.Deposits),
            withdrawals = Money.Cents(report.Withdrawals),
            rewards_and_rebates = Money.Cents(report.Rewards),
        };
    });
}
