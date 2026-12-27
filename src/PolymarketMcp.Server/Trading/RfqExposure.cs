using System.Text.Json.Nodes;
using PolymarketMcp.Server.Api;

namespace PolymarketMcp.Server.Trading;

/// <summary>Most a party can pay on an RFQ quote. Null means the size or price is missing.</summary>
public static class RfqExposure
{
    /// <summary>Requester accepting a quote. BUY pays buyPrice; SELL locks up 1 - sellPrice.</summary>
    public static decimal? Requester(JsonNode quote, bool buy) => buy
        ? quote.Dec("buyQtyDecimal") * quote.Dec("buyPrice")
        : quote.Dec("sellQtyDecimal") * (1 - quote.Dec("sellPrice"));

    /// <summary>Quoter confirming a quote. They take the other side of whatever the requester accepted.</summary>
    public static decimal? Quoter(JsonNode quote) => quote.Str("acceptedSide") switch
    {
        "SIDE_BUY" => quote.Dec("buyQtyDecimal") * (1 - quote.Dec("buyPrice")),
        "SIDE_SELL" => quote.Dec("sellQtyDecimal") * quote.Dec("sellPrice"),
        _ => null,
    };

    /// <summary>Worst case for a new two-sided quote. Cash-sized RFQs use the largest contract count that cash could buy.</summary>
    public static decimal? NewQuote(JsonNode rfq, decimal buyPrice, decimal sellPrice)
    {
        var perContract = Math.Max(1 - buyPrice, sellPrice);
        if (rfq.Dec("qtyDecimal") is > 0 and { } quantity) return quantity * perContract;
        var cheapest = Math.Min(buyPrice, 1 - sellPrice);
        return rfq.Dec("cashOrderQty") is > 0 and { } cash && cheapest > 0 ? cash / cheapest * perContract : null;
    }
}
