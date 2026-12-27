namespace PolymarketMcp.Server.Trading;

public enum Outcome { Yes, No }
public enum TradeAction { Buy, Sell }

public static class Money
{
    /// <summary>Drops trailing zeros, so 10.00 is sent as 10.</summary>
    public static decimal Trim(decimal value) => value / 1.0000000000000000000000000000m;
    public static string Text(decimal value) => Trim(value).ToString(System.Globalization.CultureInfo.InvariantCulture);
    public static decimal Cents(decimal value) => Math.Round(value, 2, MidpointRounding.ToEven);
    public static decimal Round4(decimal value) => Trim(Math.Round(value, 4));

    /// <summary>Converts between YES and NO prices. Works in both directions.</summary>
    public static decimal ForOutcome(decimal price, Outcome outcome) => outcome == Outcome.Yes ? price : 1 - price;
    public static bool Aligned(decimal value, decimal step) => step <= 0 || value % step == 0;
    public static decimal FloorTo(decimal value, decimal step) => step <= 0 ? value : Math.Floor(value / step) * step;

    public static Outcome ParseOutcome(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "yes" => Outcome.Yes,
        "no" => Outcome.No,
        _ => throw new ArgumentException("'outcome' must be 'yes' or 'no'."),
    };

    public static TradeAction ParseAction(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "buy" => TradeAction.Buy,
        "sell" => TradeAction.Sell,
        _ => throw new ArgumentException("'action' must be 'buy' or 'sell'."),
    };
}
