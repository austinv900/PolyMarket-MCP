using System.Text.Json.Nodes;
using PolymarketMcp.Server.Api;

namespace PolymarketMcp.Server.Trading;

/// <summary>Shows exchange orders with prices converted to the outcome that was traded.</summary>
public static class OrderView
{
    public static object Describe(JsonNode? order)
    {
        var intent = OrderPlanner.ParseIntent(order.Str("intent"));
        decimal? Price(string key) => order.Dec(key) is { } p && p > 0 ? Money.Trim(intent is { } i ? Money.ForOutcome(p, i.Outcome) : p) : null;
        return new
        {
            order_id = order.Str("id"),
            market = order.Str("marketSlug"),
            title = order?["marketMetadata"].Str("title"),
            outcome = intent?.Outcome.ToString().ToLowerInvariant(),
            action = intent?.Action.ToString().ToLowerInvariant(),
            state = State(order),
            price = Price("price"),
            average_fill_price = Price("avgPx"),
            quantity = order.Dec("quantity"),
            filled = order.Dec("cumQuantity"),
            remaining = order.Dec("leavesQuantity"),
            fees_paid = order.Dec("commissionNotionalTotalCollected"),
            time_in_force = order.Str("tif"),
            expires_at = order.Str("goodTillTime"),
            created = order.Str("createTime"),
        };
    }

    public static string? State(JsonNode? order) => order.Str("state")?.Replace("ORDER_STATE_", "").ToLowerInvariant();

    /// <summary>"replaced" is left out: an order can still be working after it was modified.</summary>
    public static bool IsFinal(string? state) => state is "filled" or "canceled" or "rejected" or "expired";

    /// <summary>Summarises the events returned by a synchronous order. Null when there are none.</summary>
    public static object? FromExecutions(JsonNode response)
    {
        var executions = response.Items("executions").ToList();
        if (executions.Count == 0) return null;
        var rejected = executions.LastOrDefault(e => e.Str("type") == "EXECUTION_TYPE_REJECTED");
        return new
        {
            order = Describe(executions[^1]["order"]),
            reject_reason = rejected.Str("orderRejectReason"),
            message = executions[^1].Str("text"),
        };
    }
}
