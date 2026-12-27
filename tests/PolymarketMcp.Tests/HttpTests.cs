using System.Text.Json.Nodes;
using PolymarketMcp.Server.Api;

namespace PolymarketMcp.Tests;

public class HttpTests
{
    [Fact]
    public async Task Signs_the_path_without_the_query()
    {
        var fake = new FakePolymarket().On("GET /v1/orders/open", "{}");
        await Kit.Http(fake).SendSignedAsync(Kit.Creds(), HttpMethod.Get, "/v1/orders/open", new Query { { "slugs", new[] { "a", "b&c" } } }, null, null, Kit.Ct);

        var call = Assert.Single(fake.Calls);
        Assert.Equal("?slugs=a&slugs=b%26c", call.Query);
        var ts = long.Parse(call.Request.Headers.GetValues("X-PM-Timestamp").Single());
        Assert.Equal(Kit.Creds().Sign(ts, "GET", "/v1/orders/open"), call.Request.Headers.GetValues("X-PM-Signature").Single());
    }

    [Fact]
    public async Task Public_calls_carry_no_credentials()
    {
        var fake = new FakePolymarket().On("GET /v1/markets", "{}");
        await Kit.Http(fake).GetPublicAsync("/v1/markets", null, Kit.Ct);
        Assert.Null(fake.Calls.Single().KeyId);
    }

    [Fact]
    public async Task A_failed_write_is_never_repeated_and_is_marked_uncertain()
    {
        var fake = new FakePolymarket().On("POST /v1/orders", "{}", 503);
        var ex = await Assert.ThrowsAsync<PolymarketApiException>(() =>
            Kit.Http(fake).SendSignedAsync(Kit.Creds(), HttpMethod.Post, "/v1/orders", null, new JsonObject(), "k", Kit.Ct));
        Assert.True(ex.OutcomeUnknown);
        Assert.Single(fake.Calls);
    }

    [Fact]
    public async Task Rate_limited_requests_are_retried()
    {
        var n = 0;
        var fake = new FakePolymarket().On("GET /v1/x", _ => ++n < 2 ? (429, "{}") : (200, """{"ok":true}"""));
        Assert.True((await Kit.Http(fake).GetPublicAsync("/v1/x", null, Kit.Ct)).Flag("ok"));
        Assert.Equal(2, n);
    }

    [Fact]
    public async Task Errors_include_the_exchange_reason()
    {
        var fake = new FakePolymarket().On("GET /v1/x", """{"message":"bad","details":[{"reason":"POST_ONLY_WOULD_CROSS"}]}""", 400);
        var ex = await Assert.ThrowsAsync<PolymarketApiException>(() => Kit.Http(fake).GetPublicAsync("/v1/x", null, Kit.Ct));
        Assert.Contains("bad [POST_ONLY_WOULD_CROSS]", ex.Message);
        Assert.False(ex.OutcomeUnknown);
    }

    [Theory]
    [InlineData("../v1/orders")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a?x=1")]
    [InlineData("")]
    public void Path_segments_cannot_reach_other_endpoints(string value) =>
        Assert.Throws<ArgumentException>(() => PolymarketApi.Segment(value, "slug"));

    [Fact]
    public void Slow_endpoints_get_their_own_limit()
    {
        Assert.Equal(RequestThrottle.SlowGroup("POST", "/v1/combos"), RequestThrottle.SlowGroup("POST", "/v1/rfqs"));
        Assert.NotNull(RequestThrottle.SlowGroup("GET", "/v1/rfqs/quotes"));
        Assert.Null(RequestThrottle.SlowGroup("POST", "/v1/orders"));
    }

    [Fact]
    public void Pruning_keeps_exact_quantities_and_flattens_money()
    {
        var node = JsonNode.Parse("""{"netPosition":"20","netPositionDecimal":"19.6","qtySold":"3","icon":"x","empty":[],"cost":{"value":"1.50","currency":"USD"}}""");
        Assert.Equal("""{"netPositionDecimal":"19.6","qtySold":"3","cost":"1.50"}""", JsonShaping.Prune(node)!.ToJsonString());
    }
}
