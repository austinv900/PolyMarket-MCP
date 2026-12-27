using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using PolymarketMcp.Server.Api;
using PolymarketMcp.Server.Auth;
using PolymarketMcp.Server.Options;
using PolymarketMcp.Server.Trading;

namespace PolymarketMcp.Tests;

public sealed record Call(string Method, string Path, string Query, string? KeyId, string? IdempotencyKey, JsonNode? Body, HttpRequestMessage Request);

/// <summary>Stands in for Polymarket. Routes match on "METHOD /path"; the latest registration wins.</summary>
public sealed class FakePolymarket : HttpMessageHandler
{
    private readonly Dictionary<string, Func<Call, (int, string)>> _routes = [];
    public List<Call> Calls { get; } = [];

    public FakePolymarket On(string route, string json, int status = 200) => On(route, _ => (status, json));
    public FakePolymarket On(string route, Func<Call, (int, string)> reply) { _routes[route] = reply; return this; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        string? Header(string name) => request.Headers.TryGetValues(name, out var v) ? v.Single() : null;
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct));
        var call = new Call(request.Method.Method, request.RequestUri!.AbsolutePath, request.RequestUri.Query, Header("X-PM-Access-Key"), Header("Idempotency-Key"), body, request);
        lock (Calls) Calls.Add(call);
        var (status, json) = _routes.TryGetValue($"{call.Method} {call.Path}", out var reply) ? reply(call) : (404, """{"code":5,"message":"not found"}""");
        return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    public Call Single(string method, string path) => Calls.Single(c => c.Method == method && c.Path == path);
    public bool Saw(string method, string path) => Calls.Any(c => c.Method == method && c.Path == path);
}

public static class Kit
{
    public const string Slug = "aec-test-a-b";
    public static CancellationToken Ct => TestContext.Current.CancellationToken;
    public static decimal D(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);
    public static string Secret(byte seed) => Convert.ToBase64String(Enumerable.Repeat(seed, 32).ToArray());
    public static PolymarketCredentials Creds(string id = "key-a", byte seed = 1) => PolymarketCredentials.Parse(id, Secret(seed));

    public static ServerOptions Options(params (string, string?)[] settings) => ServerOptions.FromConfiguration(
        new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Item1, s.Item2))).Build());

    public static PolymarketHttp Http(FakePolymarket fake, ServerOptions? options = null)
    {
        options ??= Options(("REQUESTS_PER_SECOND", "1000"));
        return new PolymarketHttp(new Factory(fake), new RequestThrottle(options), options, TimeProvider.System);
    }

    public static PolymarketApi Api(FakePolymarket fake) => new(Http(fake), new SignedInAccount(Creds(), Scopes.All));
    public static OrderPlanner Planner(FakePolymarket fake) => new(Api(fake), new FeeCalculator(Options()), TimeProvider.System);

    /// <summary>YES 0.59 bid / 0.60 ask, tick 0.01, minimum 1 contract.</summary>
    public static FakePolymarket Market(decimal held = 0) => new FakePolymarket()
        .On($"GET /v1/market/slug/{Slug}", $$$"""{"market":{"slug":"{{{Slug}}}","title":"A vs B","orderPriceMinTickSize":0.01,"minimumTradeQty":1,"marketSides":[{"description":"A","long":true},{"description":"B","long":false}]}}""")
        .On($"GET /v1/markets/{Slug}/book", """{"marketData":{"bids":[{"px":{"value":"0.58","currency":"USD"},"qty":"200"},{"px":{"value":"0.59","currency":"USD"},"qty":"100"}],"offers":[{"px":{"value":"0.60","currency":"USD"},"qty":"100"},{"px":{"value":"0.61","currency":"USD"},"qty":"200"}]}}""")
        .On("GET /v1/portfolio/positions", $$$"""{"positions":{"{{{Slug}}}":{"netPosition":"{{{(int)held}}}","netPositionDecimal":"{{{held}}}","cost":{"value":"5","currency":"USD"} } },"eof":true}""")
        .On("POST /v1/orders", """{"id":"order-1","executions":[]}""");

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
