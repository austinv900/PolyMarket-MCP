using System.Text.Json;
using System.Text.Json.Nodes;
using PolymarketMcp.Server.Trading;

namespace PolymarketMcp.Tests;

public class MathTests
{
    private static readonly FeeCalculator Fees = new(Kit.Options());

    // Expected values are the worked examples from https://docs.polymarket.us/fees.
    [Theory]
    [InlineData("0.50", false, true, "1.74")]
    [InlineData("0.10", false, true, "0.63")]
    [InlineData("0.10", true, true, "1.02")]
    [InlineData("0.25", true, true, "1.78")]
    [InlineData("0.75", true, false, "2.90")]
    [InlineData("0.90", true, true, "2.95")]
    public void Fees_match_the_published_schedule(string price, bool combo, bool buysYes, string expected) =>
        Assert.Equal(Kit.D(expected), Fees.ForFill(Kit.D(price), 100, combo, buysYes));

    private static OrderBook Book() => new(
        [new(0.58m, 200), new(0.59m, 100)],
        [new(0.61m, 200), new(0.60m, 100)]);

    [Theory]
    [InlineData(Outcome.Yes, TradeAction.Buy, "0.60", "0.605")]
    [InlineData(Outcome.Yes, TradeAction.Sell, "0.59", "0.585")]
    [InlineData(Outcome.No, TradeAction.Buy, "0.41", "0.415")]
    [InlineData(Outcome.No, TradeAction.Sell, "0.40", "0.395")]
    public void Fills_walk_the_right_side_of_the_book(Outcome outcome, TradeAction action, string best, string average)
    {
        var fill = Book().Estimate(outcome, action, 200, null, null, 1, Fees);
        Assert.Equal((200m, Kit.D(best), Kit.D(average), 2), (fill.Filled, fill.BestPrice, fill.AveragePrice, fill.LevelsUsed));
        Assert.Equal(0.005m, fill.Slippage);
    }

    [Fact]
    public void Limits_and_thin_books_leave_a_remainder()
    {
        Assert.Equal(400, Book().Estimate(Outcome.Yes, TradeAction.Buy, 500, null, 0.60m, 1, Fees).Unfilled);
        Assert.Equal(200, Book().Estimate(Outcome.Yes, TradeAction.Buy, 500, null, null, 1, Fees).Unfilled);
    }

    [Fact]
    public void Cash_budgets_cover_fees()
    {
        var fill = Book().Estimate(Outcome.Yes, TradeAction.Buy, null, 100, null, 1, Fees);
        Assert.InRange(fill.NetCash(TradeAction.Buy), 99, 100.01m);
    }

    [Fact]
    public void Kelly_is_zero_without_an_edge()
    {
        Assert.Equal(0.2m, BetMath.Kelly(0.6m, 0.5m));
        Assert.Equal(0, BetMath.Kelly(0.5m, 0.5m));
        Assert.Equal(0, BetMath.Kelly(0.3m, 0.5m));
    }

    [Theory]
    [InlineData("american", "-150", "0.6")]
    [InlineData("american", "300", "0.25")]
    [InlineData("decimal", "4", "0.25")]
    [InlineData("percent", "62", "0.62")]
    public void Odds_convert(string format, string value, string expected) => Assert.Equal(Kit.D(expected), BetMath.FromOdds(format, Kit.D(value)));

    [Theory]
    [InlineData("american", "50")]
    [InlineData("decimal", "1")]
    [InlineData("probability", "1.5")]
    [InlineData("hongkong", "1")]
    public void Impossible_odds_are_refused(string format, string value) =>
        Assert.Throws<ArgumentException>(() => BetMath.FromOdds(format, Kit.D(value)));

    [Fact]
    public void Event_pricing_finds_an_underpriced_set_only_when_every_outcome_is_quoted()
    {
        static JsonElement Run(params EventPricing.Quote[] q) => JsonSerializer.SerializeToElement(EventPricing.Analyze("futures", q, Fees));
        var cheap = Run(new("a", null, 0.40m, 0.41m), new("b", null, 0.40m, 0.41m)).GetProperty("buy_every_yes");
        Assert.True(cheap.GetProperty("profitable").GetBoolean());
        Assert.False(Run(new("a", null, 0.49m, 0.50m), new("b", null, 0.49m, 0.50m)).GetProperty("buy_every_yes").GetProperty("profitable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, Run(new("a", null, 0.40m, null), new("b", null, 0.40m, 0.41m)).GetProperty("buy_every_yes").ValueKind);
    }

    [Fact]
    public void Entry_price_is_only_claimed_where_the_api_documents_it()
    {
        Assert.Equal(0.5m, Holding.From("m", JsonNode.Parse("""{"netPositionDecimal":"10","cost":{"value":"5","currency":"USD"}}"""))!.EntryPrice);
        var no = Holding.From("m", JsonNode.Parse("""{"netPositionDecimal":"-10","cost":{"value":"5","currency":"USD"}}"""))!;
        Assert.Equal((Outcome.No, 10m, null), (no.Outcome, no.Quantity, no.EntryPrice));
        Assert.Null(Holding.From("m", JsonNode.Parse("""{"netPositionDecimal":"0"}""")));
    }

    [Fact]
    public void Performance_ignores_voided_and_repeated_trades()
    {
        var p = new Performance();
        void Add(string json) => p.Add(JsonNode.Parse(json)!);
        Add("""{"type":"ACTIVITY_TYPE_TRADE","trade":{"id":"1","marketSlug":"m","state":"TRADE_STATE_CLEARED","price":{"value":"0.5","currency":"USD"},"qtyDecimal":"10","realizedPnl":{"value":"2","currency":"USD"}}}""");
        Add("""{"type":"ACTIVITY_TYPE_TRADE","trade":{"id":"1","state":"TRADE_STATE_CLEARED","realizedPnl":{"value":"2","currency":"USD"}}}""");
        Add("""{"type":"ACTIVITY_TYPE_TRADE","trade":{"id":"2","state":"TRADE_STATE_BUSTED","realizedPnl":{"value":"99","currency":"USD"}}}""");
        Add("""{"type":"ACTIVITY_TYPE_POSITION_RESOLUTION","positionResolution":{"marketSlug":"m","beforePosition":{"realized":{"value":"2","currency":"USD"}},"afterPosition":{"realized":{"value":"-3","currency":"USD"}}}}""");
        Add("""{"type":"ACTIVITY_TYPE_ACCOUNT_DEPOSIT","accountBalanceChange":{"status":"ACCOUNT_BALANCE_CHANGE_STATUS_PENDING","amount":{"value":"50","currency":"USD"}}}""");
        Assert.Equal((1, 1, 5m, 2m, -5m, 0, 1, 0m), (p.Trades, p.VoidedTrades, p.Volume, p.TradingPnl, p.SettlementPnl, p.Won, p.Lost, p.Deposits));
        Assert.Equal(-3, p.ByMarket["m"]);
    }

    [Fact]
    public void Rfq_exposure_covers_both_sides()
    {
        var quote = JsonNode.Parse("""{"buyPrice":"0.30","sellPrice":"0.20","buyQtyDecimal":"100","sellQtyDecimal":"100","acceptedSide":"SIDE_BUY"}""")!;
        Assert.Equal(30, RfqExposure.Requester(quote, true));
        Assert.Equal(80, RfqExposure.Requester(quote, false));
        Assert.Equal(70, RfqExposure.Quoter(quote));
        Assert.Equal(70, RfqExposure.NewQuote(JsonNode.Parse("""{"qtyDecimal":"100"}""")!, 0.30m, 0.20m));
        Assert.Null(RfqExposure.NewQuote(JsonNode.Parse("{}")!, 0.30m, 0.20m));
    }
}
