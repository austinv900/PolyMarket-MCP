using PolymarketMcp.Server.Auth;
using PolymarketMcp.Server.Options;

namespace PolymarketMcp.Server.Trading;

/// <summary>Limits that hold no matter what the model asks for.</summary>
public sealed class TradeGuard(ServerOptions options, ICurrentAccount account)
{
    public bool HasCap => options.MaxOrderCostUsd is not null;

    public void EnsureCanTrade()
    {
        if (options.ReadOnly) throw new ArgumentException("Trading is turned off on this server (READ_ONLY=true).");
        if (!account.Scopes.Contains(Scopes.Trade))
            throw new ArgumentException($"This sign-in is read-only. Sign in again with the {Scopes.Trade} scope to trade.");
    }

    public void EnsureWithinCap(decimal? cost)
    {
        if (options.MaxOrderCostUsd is not { } cap) return;
        if (cost is null) throw new ArgumentException("Refused: this server caps order cost and the cost of this trade could not be determined.");
        if (cost > cap)
            throw new ArgumentException($"Refused: this could cost up to ${Money.Round4(cost.Value)}, above this server's limit of ${Money.Text(cap)} per order.");
    }
}
