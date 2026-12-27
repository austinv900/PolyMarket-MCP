using System.Text.Json.Nodes;
using PolymarketMcp.Server.Auth;

namespace PolymarketMcp.Server.Api;

/// <summary>Polymarket calls made as the account behind the current MCP request.</summary>
public sealed class PolymarketApi(PolymarketHttp http, ICurrentAccount account)
{
    public Task<JsonNode> GetPublicAsync(string path, Query? query = null, CancellationToken ct = default) =>
        http.GetPublicAsync(path, query, ct);

    public Task<JsonNode> GetAsync(string path, Query? query = null, CancellationToken ct = default) =>
        http.SendSignedAsync(account.Credentials, HttpMethod.Get, path, query, null, null, ct);

    public Task<JsonNode> SendAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct, string? idempotencyKey = null) =>
        http.SendSignedAsync(account.Credentials, method, path, null, body, idempotencyKey, ct);

    /// <summary>Validates an id or slug before it goes into a URL path, so it can't reach another endpoint.</summary>
    public static string Segment(string? value, string name)
    {
        value = value?.Trim() ?? "";
        if (value.Length is 0 or > 256 || !char.IsAsciiLetterOrDigit(value[0]) ||
            !value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':'))
            throw new ArgumentException($"'{name}' is not a valid id or slug.");
        return value;
    }
}
