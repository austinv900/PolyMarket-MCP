using System.Text.Json.Nodes;
using PolymarketMcp.Server.Api;

namespace PolymarketMcp.Server.Trading;

/// <summary>Price is what one contract of the chosen outcome costs or fetches.</summary>
public sealed record BookLevel(decimal Price, decimal Quantity);

public sealed record FillEstimate(
    decimal Filled, decimal Unfilled, decimal? BestPrice, decimal? AveragePrice, decimal? WorstPrice,
    decimal Notional, decimal Fees, decimal? Slippage, int LevelsUsed)
{
    /// <summary>Cash paid for a buy (fees added) or received for a sell (fees taken off).</summary>
    public decimal NetCash(TradeAction action) => action == TradeAction.Buy ? Notional + Fees : Notional - Fees;
}

/// <summary>The YES order book, viewable from either outcome's side.</summary>
public sealed class OrderBook(IReadOnlyList<BookLevel> bids, IReadOnlyList<BookLevel> offers)
{
    /// <summary>YES bids, highest first.</summary>
    public IReadOnlyList<BookLevel> Bids { get; } = [.. bids.OrderByDescending(l => l.Price)];
    /// <summary>YES offers, lowest first.</summary>
    public IReadOnlyList<BookLevel> Offers { get; } = [.. offers.OrderBy(l => l.Price)];

    public static OrderBook Parse(JsonNode response)
    {
        var data = response["marketData"];
        static List<BookLevel> Read(JsonNode? data, string key) =>
            [.. data.Items(key).Select(l => new BookLevel(l.Dec("px") ?? 0, l.Dec("qty") ?? 0)).Where(l => l.Quantity > 0 && l.Price is > 0 and < 1)];
        return new OrderBook(Read(data, "bids"), Read(data, "offers"));
    }

    /// <summary>Buying YES and selling NO both lift YES offers; the other two hit YES bids.</summary>
    public static bool BuysYes(Outcome outcome, TradeAction action) => (outcome == Outcome.Yes) == (action == TradeAction.Buy);

    /// <summary>Levels a taker would trade against, best first, priced in the chosen outcome.</summary>
    public IEnumerable<BookLevel> TakerLevels(Outcome outcome, TradeAction action) =>
        (BuysYes(outcome, action) ? Offers : Bids).Select(l => l with { Price = Money.ForOutcome(l.Price, outcome) });

    /// <summary>Walks the book for a contract quantity or a cash budget (which includes fees).</summary>
    public FillEstimate Estimate(Outcome outcome, TradeAction action, decimal? quantity, decimal? cash, decimal? limit,
        decimal quantityStep, FeeCalculator fees, bool combo = false)
    {
        decimal filled = 0, notional = 0, feeTotal = 0, spent = 0;
        decimal? best = null, worst = null;
        var levels = 0;
        var buysYes = BuysYes(outcome, action);
        foreach (var level in TakerLevels(outcome, action))
        {
            if (limit is { } l && (action == TradeAction.Buy ? level.Price > l : level.Price < l)) break;
            var yesPrice = Money.ForOutcome(level.Price, outcome);
            decimal take;
            if (quantity is { } q) take = Math.Min(level.Quantity, q - filled);
            else
            {
                var each = level.Price + fees.Raw(yesPrice, 1, combo, buysYes);
                take = Math.Min(level.Quantity, Money.FloorTo((cash!.Value - spent) / each, quantityStep));
            }
            if (take <= 0) break;

            var fee = fees.ForFill(yesPrice, take, combo, buysYes);
            best ??= level.Price;
            worst = level.Price;
            filled += take;
            notional += take * level.Price;
            feeTotal += fee;
            spent += take * level.Price + fee;
            levels++;
            if (take < level.Quantity) break;
        }

        decimal? average = filled > 0 ? notional / filled : null;
        return new FillEstimate(Money.Trim(filled), quantity is { } want ? Money.Trim(want - filled) : 0, best,
            average is { } a ? Money.Trim(Math.Round(a, 6)) : null, worst, Money.Trim(notional), feeTotal,
            average is { } avg && best is { } b ? Money.Trim(Math.Round(Math.Abs(avg - b), 6)) : null, levels);
    }
}
