using System.Text.Json.Nodes;
using PolymarketMcp.Server.Api;

namespace PolymarketMcp.Server.Trading;

/// <summary>Totals up account activity: realized profit, settled results and cash movements.</summary>
public sealed class Performance
{
    private readonly Dictionary<string, decimal> _byMarket = [];
    private readonly HashSet<string> _seen = [];

    public int Trades { get; private set; }
    public int VoidedTrades { get; private set; }
    public decimal Volume { get; private set; }
    public decimal TradingPnl { get; private set; }
    public decimal SettlementPnl { get; private set; }
    public int Won { get; private set; }
    public int Lost { get; private set; }
    public decimal Deposits { get; private set; }
    public decimal Withdrawals { get; private set; }
    public decimal Rewards { get; private set; }
    public IReadOnlyDictionary<string, decimal> ByMarket => _byMarket;

    public static DateTimeOffset? TimeOf(JsonNode activity) =>
        activity["trade"].Time("createTime") ?? activity["positionResolution"].Time("updateTime") ??
        activity["accountBalanceChange"].Time("createTime") ?? activity["accountBalanceChange"].Time("updateTime");

    public void Add(JsonNode activity)
    {
        var type = activity.Str("type");
        switch (type)
        {
            case "ACTIVITY_TYPE_TRADE":
                var trade = activity["trade"];
                if (trade.Str("id") is { } id && !_seen.Add(id)) return;
                // The exchange reversed these, so they must not count towards results.
                if (trade.Str("state") is "TRADE_STATE_BUSTED" or "TRADE_STATE_REJECTED") { VoidedTrades++; return; }
                Trades++;
                Volume += (trade.Dec("price") ?? 0) * (trade.Dec("qtyDecimal") ?? trade.Dec("qty") ?? 0);
                TradingPnl += Book(trade.Str("marketSlug"), trade.Dec("realizedPnl"));
                return;
            case "ACTIVITY_TYPE_POSITION_RESOLUTION":
                var resolution = activity["positionResolution"];
                var change = (resolution?["afterPosition"].Dec("realized") ?? 0) - (resolution?["beforePosition"].Dec("realized") ?? 0);
                SettlementPnl += Book(resolution.Str("marketSlug"), change);
                if (change > 0) Won++;
                else if (change < 0) Lost++;
                return;
        }

        var cash = activity["accountBalanceChange"];
        if (cash.Str("status") != "ACCOUNT_BALANCE_CHANGE_STATUS_COMPLETED") return;
        var amount = cash.Dec("amount") ?? 0;
        if (type == "ACTIVITY_TYPE_ACCOUNT_DEPOSIT") Deposits += Math.Abs(amount);
        else if (type == "ACTIVITY_TYPE_ACCOUNT_WITHDRAWAL") Withdrawals += Math.Abs(amount);
        else if (type is "ACTIVITY_TYPE_REFERRAL_BONUS" or "ACTIVITY_TYPE_TAKER_FEE_REBATE" or "ACTIVITY_TYPE_LIQUIDITY_PROGRAM") Rewards += amount;
    }

    private decimal Book(string? market, decimal? pnl)
    {
        if (pnl is not { } value || value == 0) return 0;
        if (market is not null) _byMarket[market] = _byMarket.GetValueOrDefault(market) + value;
        return value;
    }
}
