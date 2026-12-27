namespace PolymarketMcp.Server.Trading;

/// <summary>Prices a set of markets of which exactly one should resolve YES.</summary>
public static class EventPricing
{
    public sealed record Quote(string Slug, string? Title, decimal? YesBid, decimal? YesAsk);

    public static object Analyze(string type, IReadOnlyList<Quote> quotes, FeeCalculator fees)
    {
        // One market covers both outcomes by itself, so compare its YES and NO asks.
        if (quotes.Count == 1)
        {
            var q = quotes[0];
            var mid = (q.YesBid + q.YesAsk) / 2;
            return new { type, market = q.Slug, title = q.Title, yes_bid = q.YesBid, yes_ask = q.YesAsk, implied_yes = mid, margin = q.YesAsk - q.YesBid };
        }

        // With no bid, someone could still sell at 0, so the midpoint is half the ask. With no ask, use the bid.
        var mids = quotes.Select(q => (Quote: q, Mid: q.YesAsk is { } ask ? (ask + (q.YesBid ?? 0)) / 2 : q.YesBid)).ToList();
        var midTotal = mids.Sum(m => m.Mid ?? 0);

        decimal? yesSet = quotes.All(q => q.YesAsk is not null)
            ? quotes.Sum(q => q.YesAsk!.Value + fees.Raw(q.YesAsk.Value, 1)) : null;
        decimal? noSet = quotes.All(q => q.YesBid is not null)
            ? quotes.Sum(q => 1 - q.YesBid!.Value + fees.Raw(q.YesBid.Value, 1)) : null;
        return new
        {
            type,
            markets = quotes.Count,
            sum_of_yes_asks = quotes.Sum(q => q.YesAsk ?? 0),
            sum_of_yes_bids = quotes.Sum(q => q.YesBid ?? 0),
            markets_without_an_ask = quotes.Count(q => q.YesAsk is null),
            buy_every_yes = yesSet is { } y ? new { cost_with_fees = Money.Round4(y), payout = 1m, profit = Money.Round4(1 - y), profitable = y < 1 } : null,
            buy_every_no = noSet is { } n ? new { cost_with_fees = Money.Round4(n), payout = quotes.Count - 1m, profit = Money.Round4(quotes.Count - 1 - n), profitable = n < quotes.Count - 1 } : null,
            outcomes = mids.OrderByDescending(m => m.Mid ?? 0).Take(40).Select(m => new
            {
                market = m.Quote.Slug, title = m.Quote.Title, yes_bid = m.Quote.YesBid, yes_ask = m.Quote.YesAsk,
                fair_probability = midTotal > 0 && m.Mid is { } p ? Money.Round4(p / midTotal) : (decimal?)null,
            }).ToList(),
        };
    }
}
