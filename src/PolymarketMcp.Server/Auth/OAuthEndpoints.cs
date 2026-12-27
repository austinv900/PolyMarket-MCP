using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using PolymarketMcp.Server.Options;

namespace PolymarketMcp.Server.Auth;

/// <summary>
/// A small OAuth 2.1 authorization server where client_id is a Polymarket Key ID and client_secret its Secret Key.
/// Bots use client_credentials. Interactive clients such as claude.ai use authorization_code with PKCE.
/// </summary>
public static class OAuthEndpoints
{
    public static string BaseUrl(HttpRequest request, ServerOptions options) =>
        options.PublicBaseUrl ?? $"{request.Scheme}://{request.Host}";

    public static void MapPolymarketOAuth(this IEndpointRouteBuilder app)
    {
        app.MapGet("/.well-known/oauth-protected-resource", ResourceMetadata);
        app.MapGet("/.well-known/oauth-protected-resource/mcp", ResourceMetadata);
        app.MapGet("/.well-known/oauth-authorization-server", (HttpRequest request, ServerOptions options) =>
        {
            var url = BaseUrl(request, options);
            return Results.Json(new
            {
                issuer = url,
                authorization_endpoint = url + "/oauth/authorize",
                token_endpoint = url + "/oauth/token",
                scopes_supported = Scopes.All,
                response_types_supported = new[] { "code" },
                grant_types_supported = new[] { "client_credentials", "authorization_code", "refresh_token" },
                token_endpoint_auth_methods_supported = new[] { "client_secret_basic", "client_secret_post" },
                code_challenge_methods_supported = new[] { "S256" },
                authorization_response_iss_parameter_supported = true,
            });
        });
        app.MapGet("/oauth/authorize", Authorize);
        app.MapPost("/oauth/token", TokenAsync);
    }

    private static IResult ResourceMetadata(HttpRequest request, ServerOptions options)
    {
        var url = BaseUrl(request, options);
        return Results.Json(new
        {
            resource = url + "/mcp",
            authorization_servers = new[] { url },
            scopes_supported = Scopes.All,
            bearer_methods_supported = new[] { "header" },
            resource_name = "Polymarket US MCP server",
        });
    }

    /// <summary>
    /// Issues a code without a login page. That is safe because a code is worthless alone: redeeming it takes the
    /// matching Secret Key, which only the account owner's client has.
    /// </summary>
    private static IResult Authorize(HttpRequest request, ServerOptions options, TokenSealer tokens)
    {
        string? Param(string name) => request.Query[name] is { Count: 1 } v ? v[0] : null;

        var keyId = Param("client_id");
        var redirect = Param("redirect_uri");
        // Never redirect until both of these are known to be good.
        if (string.IsNullOrWhiteSpace(keyId) || keyId.Length > 128)
            return Results.Text("client_id is missing. Use your Polymarket Key ID as the OAuth client ID.", statusCode: 400);
        if (redirect is null || !IsAllowedRedirect(redirect, options))
            return Results.Text("This redirect_uri is not allowed. Add its host to ALLOWED_REDIRECT_HOSTS.", statusCode: 400);

        IResult Back(params (string Name, string? Value)[] values)
        {
            var target = new StringBuilder(redirect);
            var separator = redirect.Contains('?') ? '&' : '?';
            foreach (var (name, value) in values.Append(("state", Param("state"))).Append(("iss", BaseUrl(request, options))))
            {
                if (value is null) continue;
                target.Append(separator).Append(name).Append('=').Append(Uri.EscapeDataString(value));
                separator = '&';
            }
            return Results.Redirect(target.ToString());
        }

        if (Param("response_type") != "code") return Back(("error", "unsupported_response_type"));
        if (Param("code_challenge_method") != "S256" || Param("code_challenge") is not { Length: 43 } challenge)
            return Back(("error", "invalid_request"), ("error_description", "PKCE with S256 is required."));
        if (Scopes.Resolve(Param("scope"), Scopes.All) is not { } scopes) return Back(("error", "invalid_scope"));

        return Back(("code", tokens.SealCode(keyId, scopes, redirect, challenge)));
    }

    internal static bool IsAllowedRedirect(string value, ServerOptions options)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 || value.Contains('#') ||
            value.Any(char.IsControl) || value.Contains('\\')) return false;
        if (uri.Scheme == "http") return uri.Host is "localhost" or "127.0.0.1" or "[::1]";
        return uri.Scheme == "https" && uri.IsDefaultPort && options.AllowedRedirectHosts.Contains(uri.Host);
    }

    private static async Task<IResult> TokenAsync(HttpContext context, ServerOptions options, TokenSealer tokens,
        CredentialVerifier verifier, UsedCodes used, ILoggerFactory loggers)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!context.Request.HasFormContentType) return Error("invalid_request", "Send application/x-www-form-urlencoded.");
        var form = await context.Request.ReadFormAsync(context.RequestAborted);
        string? Param(string name) => form[name] is { Count: 1 } v ? v[0] : null;

        var grant = Param("grant_type");
        if (grant is not ("client_credentials" or "authorization_code" or "refresh_token")) return Error("unsupported_grant_type");

        PolymarketCredentials credentials;
        if (AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header) &&
            header.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
        {
            if (PolymarketAuthHandler.ParseBasic(header.Parameter ?? "") is not { } parsed)
                return Error("invalid_client", "Use the Key ID as client_id and the Secret Key as client_secret.", 401);
            credentials = parsed;
        }
        else
        {
            try { credentials = PolymarketCredentials.Parse(Param("client_id"), Param("client_secret")); }
            catch (FormatException ex) { return Error("invalid_client", ex.Message, 401); }
        }

        switch (await verifier.VerifyAsync(credentials, context.Connection.RemoteIpAddress, context.RequestAborted))
        {
            case Verification.Invalid: return Error("invalid_client", "Polymarket rejected this Key ID and Secret Key, or it is not allowed here.", 401);
            case Verification.Throttled: return Error("temporarily_unavailable", "Too many sign-in attempts. Wait a minute.", 429);
            case Verification.Unavailable: return Error("temporarily_unavailable", "Polymarket could not be reached to check this key.", 503);
        }

        IReadOnlyCollection<string> allowed = Scopes.All;
        if (grant == "authorization_code")
        {
            if (tokens.OpenCode(Param("code")) is not { } code || code.KeyId != credentials.KeyId ||
                code.RedirectUri != Param("redirect_uri") || !PkceMatches(Param("code_verifier"), code.Challenge) || !used.TryUse(code))
                return Error("invalid_grant");
            allowed = code.Scopes;
        }
        else if (grant == "refresh_token")
        {
            if (tokens.OpenRefresh(Param("refresh_token")) is not { } refresh || refresh.KeyId != credentials.KeyId) return Error("invalid_grant");
            allowed = refresh.Scopes;
        }

        if (Scopes.Resolve(grant == "authorization_code" ? null : Param("scope"), allowed) is not { } scopes) return Error("invalid_scope");
        loggers.CreateLogger("PolymarketMcp.OAuth").LogInformation("{Account} signed in ({Grant})", credentials, grant);

        var response = new Dictionary<string, object>
        {
            ["access_token"] = tokens.SealAccess(credentials, scopes),
            ["token_type"] = "Bearer",
            ["expires_in"] = (int)options.AccessTokenLifetime.TotalSeconds,
            ["scope"] = string.Join(' ', scopes),
        };
        // Bots simply ask again with their credentials, so only interactive clients get a refresh token.
        if (grant != "client_credentials") response["refresh_token"] = tokens.SealRefresh(credentials.KeyId, [.. allowed]);
        return Results.Json(response);
    }

    private static bool PkceMatches(string? verifier, string challenge) =>
        verifier is { Length: >= 43 and <= 128 } && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))), Encoding.ASCII.GetBytes(challenge));

    private static IResult Error(string code, string? description = null, int status = 400) =>
        Results.Json(description is null ? new Dictionary<string, string> { ["error"] = code }
            : new Dictionary<string, string> { ["error"] = code, ["error_description"] = description }, statusCode: status);
}

/// <summary>Remembers redeemed authorization codes until they expire, so each works once.</summary>
public sealed class UsedCodes(TimeProvider time)
{
    private readonly ConcurrentDictionary<string, long> _used = new();

    public bool TryUse(TokenSealer.AuthorizationCode code)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        foreach (var (id, exp) in _used)
            if (exp < now) _used.TryRemove(id, out _);
        return _used.TryAdd(code.Id, code.Exp);
    }
}
