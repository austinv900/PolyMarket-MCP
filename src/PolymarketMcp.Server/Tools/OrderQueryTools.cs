using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using PolymarketMcp.Server.Api;
using PolymarketMcp.Server.Trading;

namespace PolymarketMcp.Server.Tools;

[McpServerToolType]
public sealed class OrderQueryTools(PolymarketApi api, OrderPlanner planner, TimeProvider time)
{
    [McpServerTool(Name = "get_open_orders", ReadOnly = true)]
    [Description("Orders still working on the book. Prices are for the outcome each order trades, so a NO order shows its NO price.")]
    public Task<string> GetOpenOrders([Description("Only these markets.")] string[]? market_slugs = null, CancellationToken ct = default) => ToolSupport.Run(async () =>
        new { orders = (await api.GetAsync("/v1/orders/open", new Query { { "slugs", market_slugs } }, ct)).Items("orders").Select(OrderView.Describe).ToList() });

    [McpServerTool(Name = "get_order", ReadOnly = true)]
    [Description("State of one order: filled, remaining, average price and fees paid.")]
    public Task<string> GetOrder(string order_id, CancellationToken ct = default) => ToolSupport.Run(async () => OrderView.Describe(await Fetch(order_id, ct)));

    [McpServerTool(Name = "wait_for_order", ReadOnly = true)]
    [Description("Waits until an order is filled, canceled, rejected or expired, or until the timeout, then returns its state.")]
    public Task<string> WaitForOrder(string order_id, [Description("Seconds to wait, 1-60.")] int timeout_seconds = 30, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var deadline = time.GetUtcNow().AddSeconds(Math.Clamp(timeout_seconds, 1, 60));
        while (true)
        {
            var order = await Fetch(order_id, ct);
            var final = OrderView.IsFinal(OrderView.State(order));
            if (final || time.GetUtcNow() >= deadline) return new { finished = final, order = OrderView.Describe(order) };
            await Task.Delay(TimeSpan.FromSeconds(2), time, ct);
        }
    });

    [McpServerTool(Name = "preview_order", ReadOnly = true)]
    [Description("Checks an order without placing it. Returns the exact terms, the most it can cost, and Polymarket's own preview. Use this and confirm with the user before place_order.")]
    public Task<string> PreviewOrder(OrderInput order, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var plan = await planner.PlanAsync(order, ct);
        var preview = await api.SendAsync(HttpMethod.Post, "/v1/order/preview", new JsonObject { ["request"] = plan.Body.DeepClone() }, ct);
        return new { plan = plan.Describe(), exchange_preview = OrderView.Describe(preview["order"]) };
    });

    private async Task<JsonNode?> Fetch(string id, CancellationToken ct) =>
        (await api.GetAsync($"/v1/order/{PolymarketApi.Segment(id, "order_id")}", null, ct))["order"];
}
