using ModelContextProtocol;
using PolymarketMcp.Server.Auth;
using PolymarketMcp.Server.Options;
using PolymarketMcp.Server.Tools;
using PolymarketMcp.Server.Trading;

namespace PolymarketMcp.Tests;

public class TradingTests
{
    private static OrderInput Order(string outcome = "yes", string action = "buy", decimal? price = 0.60m, decimal? quantity = 10, decimal? cash = null,
        string type = "limit", string? tif = null, string? expires = null, bool postOnly = false, decimal slippage = 0.02m) => new()
    {
        market_slug = Kit.Slug, outcome = outcome, action = action, price = price, quantity = quantity, cash_amount = cash,
        order_type = type, time_in_force = tif, expires_at = expires, post_only = postOnly, max_slippage = slippage,
    };

    private static TradingTools Tools(FakePolymarket fake, ServerOptions? options = null, string[]? scopes = null) =>
        new(Kit.Api(fake), Kit.Planner(fake), new TradeGuard(options ?? Kit.Options(), new SignedInAccount(Kit.Creds(), scopes ?? Scopes.All)));

    [Theory]
    [InlineData("yes", "buy", "0.60", "0.6", "ORDER_INTENT_BUY_LONG")]
    [InlineData("yes", "sell", "0.60", "0.6", "ORDER_INTENT_SELL_LONG")]
    [InlineData("no", "buy", "0.40", "0.6", "ORDER_INTENT_BUY_SHORT")]
    [InlineData("no", "sell", "0.40", "0.6", "ORDER_INTENT_SELL_SHORT")]
    public async Task The_exchange_always_gets_the_yes_price(string outcome, string action, string price, string sent, string intent)
    {
        var fake = Kit.Market(held: outcome == "yes" ? 50 : -50);
        await Tools(fake).PlaceOrder(Order(outcome, action, Kit.D(price)), ct: Kit.Ct);
        var call = fake.Single("POST", "/v1/orders");
        Assert.Equal((sent, intent), ((string)call.Body!["price"]!["value"]!, (string)call.Body["intent"]!));
        Assert.Equal("MANUAL_ORDER_INDICATOR_AUTOMATIC", (string)call.Body["manualOrderIndicator"]!);
        Assert.False(string.IsNullOrEmpty(call.IdempotencyKey));
    }

    [Theory]
    [InlineData("yes", "buy", "0.62")]  // best ask 0.60 + 0.02
    [InlineData("yes", "sell", "0.57")] // best bid 0.59 - 0.02
    [InlineData("no", "buy", "0.57")]   // NO ask 0.41 + 0.02 = 0.43
    [InlineData("no", "sell", "0.62")]  // NO bid 0.40 - 0.02 = 0.38
    public async Task Market_orders_have_a_worst_price(string outcome, string action, string yesPrice)
    {
        var plan = await Kit.Planner(Kit.Market(held: outcome == "yes" ? 50 : -50)).PlanAsync(Order(outcome, action, price: null, type: "market"), Kit.Ct);
        Assert.Equal(("ORDER_TYPE_LIMIT", "TIME_IN_FORCE_IMMEDIATE_OR_CANCEL", yesPrice),
            ((string)plan.Body["type"]!, (string)plan.Body["tif"]!, (string)plan.Body["price"]!["value"]!));
    }

    [Fact]
    public async Task Cash_orders_never_cost_more_than_the_budget()
    {
        for (var cash = 5m; cash < 60; cash += 0.37m)
        {
            var plan = await Kit.Planner(Kit.Market()).PlanAsync(Order(quantity: null, cash: cash), Kit.Ct);
            Assert.InRange(plan.MaxCost, 0, cash);
        }
    }

    public static TheoryData<OrderInput, string> BadOrders => new()
    {
        { Order(price: 0.605m), "tick size" },
        { Order(price: 60), "'price' must be from" },
        { Order(price: null), "need a 'price'" },
        { Order(quantity: 1.5m), "multiple of 1" },
        { Order(quantity: -1), "greater than 0" },
        { Order(quantity: null), "exactly one" },
        { Order(cash: 5), "exactly one" },
        { Order(quantity: null, cash: 0.10m), "too little" },
        { Order(outcome: "maybe"), "'outcome'" },
        { Order(type: "market"), "max_slippage" },
        { Order(tif: "gtd"), "expires_at" },
        { Order(tif: "gtd", expires: "2020-01-01"), "in the past" },
        { Order(tif: "ioc", postOnly: true), "post_only" },
        { Order(action: "sell", quantity: 6), "You hold 5 YES" },
        { Order(outcome: "no", action: "sell", price: 0.4m, quantity: 1), "You hold 0 NO" },
    };

    [Theory, MemberData(nameof(BadOrders), DisableDiscoveryEnumeration = true)]
    public async Task Bad_orders_are_refused_before_reaching_the_exchange(OrderInput order, string reason)
    {
        var fake = Kit.Market(held: 5);
        var ex = await Assert.ThrowsAsync<McpException>(() => Tools(fake).PlaceOrder(order, ct: Kit.Ct));
        Assert.Contains(reason, ex.Message);
        Assert.False(fake.Saw("POST", "/v1/orders"));
    }

    [Fact]
    public async Task The_cost_cap_applies_to_single_batch_and_modified_orders()
    {
        var capped = Kit.Options(("MAX_ORDER_COST_USD", "10"));
        var fake = Kit.Market().On("GET /v1/order/o1", $$$"""{"order":{"id":"o1","marketSlug":"{{{Kit.Slug}}}","state":"ORDER_STATE_NEW","intent":"ORDER_INTENT_BUY_LONG","price":{"value":"0.60","currency":"USD"},"quantity":10,"tif":"TIME_IN_FORCE_GOOD_TILL_CANCEL"}}""");
        var tools = Tools(fake, capped);
        Assert.Contains("limit of $10", (await Assert.ThrowsAsync<McpException>(() => tools.PlaceOrder(Order(quantity: 17), ct: Kit.Ct))).Message);
        Assert.Contains("Order 2", (await Assert.ThrowsAsync<McpException>(() => tools.PlaceOrders([Order(), Order(quantity: 17)], Kit.Ct))).Message);
        Assert.Contains("limit of $10", (await Assert.ThrowsAsync<McpException>(() => tools.ModifyOrder("o1", quantity: 17, ct: Kit.Ct))).Message);
        Assert.DoesNotContain(fake.Calls, c => c.Method == "POST");
        await tools.PlaceOrder(Order(quantity: 10), ct: Kit.Ct);
        Assert.True(fake.Saw("POST", "/v1/orders"));
    }

    [Fact]
    public async Task Read_only_servers_and_sign_ins_cannot_trade()
    {
        var fake = Kit.Market();
        foreach (var tools in new[] { Tools(fake, Kit.Options(("READ_ONLY", "true"))), Tools(fake, scopes: [Scopes.Read]) })
        {
            await Assert.ThrowsAsync<McpException>(() => tools.PlaceOrder(Order(), ct: Kit.Ct));
            await Assert.ThrowsAsync<McpException>(() => tools.CancelAllOrders(ct: Kit.Ct));
            await Assert.ThrowsAsync<McpException>(() => tools.ClosePosition(Kit.Slug, ct: Kit.Ct));
        }
        Assert.Empty(fake.Calls);
    }

    [Fact]
    public async Task A_batch_cannot_sell_the_same_contracts_twice()
    {
        var fake = Kit.Market(held: 10);
        var ex = await Assert.ThrowsAsync<McpException>(() => Tools(fake).PlaceOrders([Order(action: "sell", quantity: 6), Order(action: "sell", quantity: 6)], Kit.Ct));
        Assert.Contains("6 of them already in this batch", ex.Message);
    }

    [Fact]
    public async Task Closing_a_no_position_sells_no()
    {
        var fake = Kit.Market(held: -11);
        await Tools(fake).ClosePosition(Kit.Slug, fraction: 0.5m, ct: Kit.Ct);
        var body = fake.Single("POST", "/v1/orders").Body!;
        Assert.Equal(("ORDER_INTENT_SELL_SHORT", 5m, true), ((string)body["intent"]!, (decimal)body["quantity"]!, (bool)body["synchronousExecution"]!));
    }

    [Fact]
    public async Task Modifying_a_no_order_converts_its_price()
    {
        var fake = Kit.Market()
            .On("GET /v1/order/o1", $$$"""{"order":{"id":"o1","marketSlug":"{{{Kit.Slug}}}","state":"ORDER_STATE_NEW","intent":"ORDER_INTENT_BUY_SHORT","price":{"value":"0.60","currency":"USD"},"quantity":10,"tif":"TIME_IN_FORCE_GOOD_TILL_CANCEL"}}""")
            .On("POST /v1/order/o1/modify", "{}");
        await Tools(fake).ModifyOrder("o1", price: 0.35m, ct: Kit.Ct);
        var body = fake.Single("POST", "/v1/order/o1/modify").Body!;
        Assert.Equal(("0.65", 10m), ((string)body["price"]!["value"]!, (decimal)body["quantity"]!));
    }

    [Fact]
    public async Task Cancels_go_out_for_modified_orders_and_when_the_lookup_fails()
    {
        var fake = new FakePolymarket()
            .On("GET /v1/order/modified", """{"order":{"marketSlug":"m","state":"ORDER_STATE_REPLACED"}}""")
            .On("GET /v1/order/done", """{"order":{"marketSlug":"m","state":"ORDER_STATE_FILLED"}}""")
            .On("POST /v1/order/modified/cancel", "{}").On("POST /v1/order/unknown/cancel", "{}");
        var json = await Tools(fake).CancelOrders(["modified", "unknown", "done"], Kit.Ct);
        Assert.True(fake.Saw("POST", "/v1/order/modified/cancel"));
        Assert.True(fake.Saw("POST", "/v1/order/unknown/cancel"));
        Assert.False(fake.Saw("POST", "/v1/order/done/cancel"));
        Assert.Contains("already filled", json);
    }

    [Fact]
    public async Task An_uncertain_order_reports_the_key_to_retry_with()
    {
        var fake = Kit.Market().On("POST /v1/orders", "oops", 502);
        var ex = await Assert.ThrowsAsync<McpException>(() => Tools(fake).PlaceOrder(Order(), "my-key", Kit.Ct));
        Assert.Contains("may or may not have been placed", ex.Message);
        Assert.Contains("my-key", ex.Message);
        Assert.Equal("my-key", fake.Single("POST", "/v1/orders").IdempotencyKey);
    }

    [Fact]
    public async Task A_rejection_in_the_response_is_shown()
    {
        var fake = Kit.Market().On("POST /v1/orders", """{"id":"o","executions":[{"type":"EXECUTION_TYPE_REJECTED","orderRejectReason":"ORD_REJECT_REASON_INSUFFICIENT_CREDIT_LIMIT","order":{"state":"ORDER_STATE_REJECTED"}}]}""");
        var json = await Tools(fake).PlaceOrder(Order(tif: "ioc"), ct: Kit.Ct);
        Assert.Contains("INSUFFICIENT_CREDIT_LIMIT", json);
        Assert.Contains("\"state\":\"rejected\"", json);
    }

    [Fact]
    public async Task A_capped_server_refuses_quotes_it_cannot_price()
    {
        var fake = new FakePolymarket().On("GET /v1/rfqs/quotes", """{"quotes":[]}""");
        var guard = new TradeGuard(Kit.Options(("MAX_ORDER_COST_USD", "10")), new SignedInAccount(Kit.Creds(), Scopes.All));
        await Assert.ThrowsAsync<McpException>(() => new ComboTradingTools(Kit.Api(fake), guard).AcceptQuote("r1", "q1", "buy", Kit.Ct));
        Assert.DoesNotContain(fake.Calls, c => c.Method == "PUT");
    }
}
