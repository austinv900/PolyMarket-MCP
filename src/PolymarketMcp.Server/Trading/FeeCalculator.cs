using PolymarketMcp.Server.Options;

namespace PolymarketMcp.Server.Trading;

/// <summary>Taker fees from https://docs.polymarket.us/fees, before any rebate.</summary>
public sealed class FeeCalculator(ServerOptions options)
{
    /// <summary>Unrounded fee. <paramref name="yesPrice"/> is the execution price and <paramref name="buysYes"/> the exchange direction.</summary>
    public decimal Raw(decimal yesPrice, decimal quantity, bool combo = false, bool buysYes = true)
    {
        var theta = options.TakerFeeCoefficient;
        var p = yesPrice;
        if (!combo) return theta * quantity * p * (1 - p);

        var x = buysYes ? p : 1 - p;
        return quantity * x * (theta * (1 - x) + 0.06m * Pow(1 - x, 4)) + 0.60m * Pow(p, 8) * quantity * p * (1 - p);
    }

    public decimal ForFill(decimal yesPrice, decimal quantity, bool combo = false, bool buysYes = true) =>
        Money.Cents(Raw(yesPrice, quantity, combo, buysYes));

    private static decimal Pow(decimal value, int power)
    {
        var result = 1m;
        for (var i = 0; i < power; i++) result *= value;
        return result;
    }
}
