using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using PolymarketMcp.Server.Api;

namespace PolymarketMcp.Tests;

/// <summary>Runs the real server, with only Polymarket itself replaced.</summary>
public sealed class ServerTests : IDisposable
{
    private readonly FakePolymarket _fake = new();
    private readonly List<IDisposable> _cleanup = [];
    private const string Callback = "https://claude.ai/api/mcp/auth_callback";

    public ServerTests() => _fake.On("GET /v1/account/balances", c => c.KeyId switch
    {
        "bot-a" => (200, """{"balances":[{"currency":"USD","buyingPower":111}]}"""),
        "bot-b" => (200, """{"balances":[{"currency":"USD","buyingPower":222}]}"""),
        "down" => (500, "{}"),
        _ => (401, "API key not found"),
    });

    private HttpClient Server(params (string, string)[] settings)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("REQUESTS_PER_SECOND", "1000");
            foreach (var (k, v) in settings) b.UseSetting(k, v);
            b.ConfigureTestServices(s => s.AddHttpClient(PolymarketHttp.ClientName).ConfigurePrimaryHttpMessageHandler(() => _fake));
        });
        _cleanup.Add(factory);
        return factory.CreateClient(new() { AllowAutoRedirect = false });
    }

    public void Dispose() => _cleanup.ForEach(d => d.Dispose());

    private static async Task<(HttpStatusCode Status, JsonNode Json)> Token(HttpClient http, params (string, string)[] form)
    {
        using var r = await http.PostAsync("/oauth/token", new FormUrlEncodedContent(form.ToDictionary(f => f.Item1, f => f.Item2)), Kit.Ct);
        return (r.StatusCode, JsonNode.Parse(await r.Content.ReadAsStringAsync(Kit.Ct))!);
    }

    private static async Task<string> SignIn(HttpClient http, string id, byte seed, string? scope = null)
    {
        var (status, json) = await Token(http, [("grant_type", "client_credentials"), ("client_id", id), ("client_secret", Kit.Secret(seed)), .. scope is null ? Array.Empty<(string, string)>() : [("scope", scope)]]);
        Assert.Equal(HttpStatusCode.OK, status);
        return (string)json["access_token"]!;
    }

    private static Task<McpClient> Connect(HttpClient http, string authorization) => McpClient.CreateAsync(new HttpClientTransport(
        new() { Endpoint = new Uri("http://localhost/mcp"), TransportMode = HttpTransportMode.StreamableHttp, AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = authorization } },
        http, ownsHttpClient: false), cancellationToken: Kit.Ct);

    private static async Task<string> Text(McpClient client, string tool, Dictionary<string, object?>? args = null) =>
        ((TextContentBlock)(await client.CallToolAsync(tool, args, cancellationToken: Kit.Ct)).Content[0]).Text;

    [Fact]
    public async Task Each_bot_signs_in_with_its_own_key_and_sees_only_its_own_account()
    {
        var http = Server();
        await using var a = await Connect(http, "Bearer " + await SignIn(http, "bot-a", 1));
        await using var b = await Connect(http, "Bearer " + await SignIn(http, "bot-b", 2));

        // Interleaved on purpose: neither account may leak into the other's calls.
        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(async i => (IsA: i % 2 == 0, Json: await Text(i % 2 == 0 ? a : b, "get_account"))));
        Assert.All(results, r => Assert.Contains(r.IsA ? "111" : "222", r.Json));
        Assert.All(results, r => Assert.DoesNotContain(r.IsA ? "222" : "111", r.Json));
    }

    [Fact]
    public async Task Basic_authentication_works_directly_on_the_mcp_endpoint()
    {
        var http = Server();
        await using var client = await Connect(http, "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"bot-a:{Kit.Secret(1)}")));
        Assert.Contains("111", await Text(client, "get_account"));
    }

    [Fact]
    public async Task Unauthenticated_calls_are_pointed_at_the_sign_in_metadata()
    {
        var http = Server(("PUBLIC_BASE_URL", "https://pm.example.com"));
        using var r = await http.PostAsync("/mcp", new StringContent("{}", Encoding.UTF8, "application/json"), Kit.Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains("resource_metadata=\"https://pm.example.com/.well-known/oauth-protected-resource/mcp\"", r.Headers.WwwAuthenticate.ToString());

        var resource = JsonNode.Parse(await http.GetStringAsync("/.well-known/oauth-protected-resource/mcp", Kit.Ct))!;
        Assert.Equal("https://pm.example.com/mcp", (string)resource["resource"]!);
        var server = JsonNode.Parse(await http.GetStringAsync("/.well-known/oauth-authorization-server", Kit.Ct))!;
        Assert.Equal("https://pm.example.com/oauth/token", (string)server["token_endpoint"]!);
    }

    [Fact]
    public async Task Bad_tokens_and_keys_are_refused()
    {
        var http = Server();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "nonsense");
        using var r = await http.SendAsync(request, Kit.Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);

        (string, string)[] Login(string id) => [("grant_type", "client_credentials"), ("client_id", id), ("client_secret", Kit.Secret(1))];
        var (status, json) = await Token(http, Login("stranger"));
        Assert.Equal((HttpStatusCode.Unauthorized, "invalid_client"), (status, (string)json["error"]!));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await Token(http, Login("down"))).Status);
        Assert.Equal("unsupported_grant_type", (string)(await Token(http, ("grant_type", "password"))).Json["error"]!);
    }

    [Fact]
    public async Task The_allow_list_blocks_other_accounts()
    {
        var http = Server(("ALLOWED_KEY_IDS", "bot-a"));
        await SignIn(http, "bot-a", 1);
        var (status, _) = await Token(http, ("grant_type", "client_credentials"), ("client_id", "bot-b"), ("client_secret", Kit.Secret(2)));
        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.DoesNotContain(_fake.Calls, c => c.KeyId == "bot-b");
    }

    [Fact]
    public async Task Repeated_sign_in_attempts_are_limited()
    {
        var http = Server(("LOGIN_ATTEMPTS_PER_MINUTE", "2"));
        var codes = new List<HttpStatusCode>();
        for (byte i = 1; i <= 3; i++)
            codes.Add((await Token(http, ("grant_type", "client_credentials"), ("client_id", "guess"), ("client_secret", Kit.Secret(i)))).Status);
        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], codes);
    }

    [Fact]
    public async Task Interactive_sign_in_uses_pkce_and_codes_work_once()
    {
        var http = Server();
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var code = await GetCode(http, verifier, "bot-a");

        (string, string)[] Redeem(string id, byte seed, string v, string redirect = Callback) =>
            [("grant_type", "authorization_code"), ("client_id", id), ("client_secret", Kit.Secret(seed)), ("code", code), ("redirect_uri", redirect), ("code_verifier", v)];
        Assert.Equal("invalid_grant", (string)(await Token(http, Redeem("bot-b", 2, verifier))).Json["error"]!);
        Assert.Equal("invalid_grant", (string)(await Token(http, Redeem("bot-a", 1, new string('x', 43)))).Json["error"]!);
        Assert.Equal("invalid_grant", (string)(await Token(http, Redeem("bot-a", 1, verifier, "https://claude.ai/other"))).Json["error"]!);

        var (status, json) = await Token(http, Redeem("bot-a", 1, verifier));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("invalid_grant", (string)(await Token(http, Redeem("bot-a", 1, verifier))).Json["error"]!);

        (string, string)[] Refresh(string id, string secret) => [("grant_type", "refresh_token"), ("client_id", id), ("client_secret", secret), ("refresh_token", (string)json["refresh_token"]!)];
        Assert.Equal(HttpStatusCode.OK, (await Token(http, Refresh("bot-a", Kit.Secret(1)))).Status);
        Assert.Equal("invalid_grant", (string)(await Token(http, Refresh("bot-b", Kit.Secret(2)))).Json["error"]!);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Token(http, Refresh("bot-a", ""))).Status);
    }

    private static async Task<string> GetCode(HttpClient http, string verifier, string id)
    {
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var r = await http.GetAsync($"/oauth/authorize?response_type=code&client_id={id}&redirect_uri={Uri.EscapeDataString(Callback)}&code_challenge={challenge}&code_challenge_method=S256&state=xyz", Kit.Ct);
        Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
        Assert.StartsWith(Callback + "?", r.Headers.Location!.ToString());
        var query = QueryHelpers.ParseQuery(r.Headers.Location.Query);
        Assert.Equal("xyz", query["state"]);
        return query["code"].ToString();
    }

    [Theory]
    [InlineData("https://evil.example/cb")]
    [InlineData("http://claude.ai/cb")]
    [InlineData("https://claude.ai@evil.example/cb")]
    [InlineData("https://claude.ai.evil.example/cb")]
    [InlineData("javascript:alert(1)")]
    [InlineData("https://claude.ai:8443/cb")]
    public async Task Sign_in_never_redirects_to_an_unknown_site(string redirect)
    {
        using var r = await Server().GetAsync($"/oauth/authorize?response_type=code&client_id=bot-a&redirect_uri={Uri.EscapeDataString(redirect)}&code_challenge={new string('a', 43)}&code_challenge_method=S256", Kit.Ct);
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
    }

    [Fact]
    public async Task Read_only_access_is_enforced_by_scope_and_by_server_setting()
    {
        var http = Server();
        await using var reader = await Connect(http, "Bearer " + await SignIn(http, "bot-a", 1, "polymarket:read"));
        Assert.Contains("read-only", await Text(reader, "cancel_all_orders"));
        Assert.False(_fake.Saw("POST", "/v1/orders/open/cancel"));

        var locked = Server(("READ_ONLY", "true"));
        await using var client = await Connect(locked, "Bearer " + await SignIn(locked, "bot-a", 1));
        var names = (await client.ListToolsAsync(cancellationToken: Kit.Ct)).Select(t => t.Name).ToList();
        Assert.Contains("get_portfolio_summary", names);
        Assert.DoesNotContain(names, n => n is "place_order" or "accept_rfq_quote" or "close_position" or "create_combo");
    }

    [Fact]
    public async Task Every_tool_is_described_and_trading_tools_are_marked_as_changing_things()
    {
        var http = Server();
        await using var client = await Connect(http, "Bearer " + await SignIn(http, "bot-a", 1));
        var tools = await client.ListToolsAsync(cancellationToken: Kit.Ct);
        Assert.Equal(tools.Count, tools.Select(t => t.Name).Distinct().Count());
        Assert.All(tools, t => Assert.False(string.IsNullOrWhiteSpace(t.Description), t.Name));
        foreach (var name in new[] { "place_order", "place_orders", "modify_order", "close_position", "accept_rfq_quote" })
        {
            var hints = tools.Single(t => t.Name == name).ProtocolTool.Annotations!;
            Assert.Equal((false, true), (hints.ReadOnlyHint ?? false, hints.DestructiveHint));
        }
    }

    [Fact]
    public async Task Health_check_needs_no_sign_in() => Assert.Contains("ok", await Server().GetStringAsync("/healthz", Kit.Ct));
}
