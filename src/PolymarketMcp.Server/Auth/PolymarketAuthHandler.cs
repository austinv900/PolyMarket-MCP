using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using PolymarketMcp.Server.Options;

namespace PolymarketMcp.Server.Auth;

/// <summary>Accepts an access token (Bearer), or a Key ID and Secret Key sent directly (Basic).</summary>
public sealed class PolymarketAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> schemeOptions, ILoggerFactory logger, UrlEncoder encoder,
    TokenSealer tokens, CredentialVerifier verifier, ServerOptions options)
    : AuthenticationHandler<AuthenticationSchemeOptions>(schemeOptions, logger, encoder)
{
    public const string SchemeName = "Polymarket";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header) || header.Parameter is null)
            return AuthenticateResult.NoResult();

        if (header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
        {
            // Re-check the allow list, so removing a key locks it out right after a restart.
            return tokens.OpenAccess(header.Parameter) is { } t && (options.AllowedKeyIds.Count == 0 || options.AllowedKeyIds.Contains(t.KeyId))
                ? Success(new SignedInAccount(PolymarketCredentials.FromSeed(t.KeyId, t.Seed), t.Scopes))
                : AuthenticateResult.Fail("The access token is invalid or has expired.");
        }

        if (header.Scheme.Equals("Basic", StringComparison.OrdinalIgnoreCase))
        {
            if (ParseBasic(header.Parameter) is not { } credentials) return AuthenticateResult.Fail("Malformed Basic credentials.");
            return await verifier.VerifyAsync(credentials, Context.Connection.RemoteIpAddress, Context.RequestAborted) switch
            {
                Verification.Valid => Success(new SignedInAccount(credentials, Scopes.All)),
                Verification.Invalid => AuthenticateResult.Fail("Polymarket rejected this Key ID and Secret Key."),
                Verification.Throttled => AuthenticateResult.Fail("Too many sign-in attempts. Wait a minute."),
                _ => AuthenticateResult.Fail("Polymarket could not be reached to check this key. Try again."),
            };
        }

        return AuthenticateResult.NoResult();
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        var metadata = OAuthEndpoints.BaseUrl(Request, options) + "/.well-known/oauth-protected-resource/mcp";
        Response.Headers.WWWAuthenticate = $"Bearer resource_metadata=\"{metadata}\"" +
            (Request.Headers.Authorization.Count > 0 ? ", error=\"invalid_token\"" : "");
        return Task.CompletedTask;
    }

    internal static PolymarketCredentials? ParseBasic(string parameter)
    {
        try
        {
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(parameter));
            var colon = pair.IndexOf(':');
            // RFC 6749 clients percent-encode both halves; plain HTTP Basic clients don't. Base64 has no '%', so both work.
            return colon < 1 ? null : PolymarketCredentials.Parse(
                Uri.UnescapeDataString(pair[..colon]), Uri.UnescapeDataString(pair[(colon + 1)..]));
        }
        catch (FormatException) { return null; }
    }

    private AuthenticateResult Success(SignedInAccount account)
    {
        Context.Items[HttpCurrentAccount.ItemKey] = account;
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, account.Credentials.KeyId)], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}
