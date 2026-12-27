using System.Globalization;

namespace PolymarketMcp.Server.Trading;

public static class BetMath
{
    /// <summary>
    /// Kelly stake as a share of bankroll for a contract that costs <paramref name="cost"/> (fees included) and pays $1.
    /// Zero when there is no edge.
    /// </summary>
    public static decimal Kelly(decimal probability, decimal cost) =>
        cost is <= 0 or >= 1 ? 0 : Math.Max(0, (probability - cost) / (1 - cost));

    public static decimal ExpectedValue(decimal probability, decimal cost) => probability - cost;

    public static decimal FromOdds(string format, decimal value) => format.Trim().ToLowerInvariant() switch
    {
        "probability" => Bounded(value, "A probability"),
        "percent" => Bounded(value / 100, "A percentage as a probability"),
        "decimal" when value > 1 => 1 / value,
        "decimal" => throw new ArgumentException("Decimal odds must be greater than 1."),
        "american" when value >= 100 => 100 / (value + 100),
        "american" when value <= -100 => -value / (-value + 100),
        "american" => throw new ArgumentException("American odds must be at least +100 or at most -100."),
        _ => throw new ArgumentException("'format' must be probability, percent, decimal or american."),
    };

    public static object Describe(decimal p)
    {
        var american = p >= 0.5m ? -100 * p / (1 - p) : 100 * (1 - p) / p;
        return new
        {
            probability = Money.Round4(p),
            percent = Money.Trim(Math.Round(p * 100, 2)),
            @decimal = Money.Round4(1 / p),
            american = Math.Round(american, 0).ToString("+0;-0", CultureInfo.InvariantCulture),
            profit_per_dollar = Money.Round4((1 - p) / p),
        };
    }

    public static decimal Probability(decimal value, string name) =>
        value is > 0 and < 1 ? value : throw new ArgumentException($"'{name}' must be between 0 and 1, for example 0.62.");

    private static decimal Bounded(decimal p, string what) =>
        p is > 0 and < 1 ? p : throw new ArgumentException($"{what} must be between 0 and 1.");
}
