using PolymarketMcp.Server.Options;

namespace PolymarketMcp.Server.Auth;

/// <summary>The account behind the current request.</summary>
public interface ICurrentAccount
{
    PolymarketCredentials Credentials { get; }
    IReadOnlyCollection<string> Scopes { get; }
}

public sealed record SignedInAccount(PolymarketCredentials Credentials, IReadOnlyCollection<string> Scopes) : ICurrentAccount
{
    public override string ToString() => Credentials.ToString();
}

/// <summary>
/// HTTP mode: reads the account that <see cref="PolymarketAuthHandler"/> attached to this very request.
/// The transport is stateless, so there is no session through which one caller could reach another's account.
/// </summary>
public sealed class HttpCurrentAccount(IHttpContextAccessor accessor) : ICurrentAccount
{
    internal static readonly object ItemKey = new();

    private SignedInAccount Account =>
        accessor.HttpContext?.Items[ItemKey] as SignedInAccount
        ?? throw new InvalidOperationException("No signed-in Polymarket account on this request.");

    public PolymarketCredentials Credentials => Account.Credentials;
    public IReadOnlyCollection<string> Scopes => Account.Scopes;
}

/// <summary>Stdio mode: a single account taken from the environment. Public market data works without one.</summary>
public sealed class EnvironmentAccount(ServerOptions options) : ICurrentAccount
{
    private readonly PolymarketCredentials? _credentials =
        options.KeyId is null && options.SecretKey is null ? null : PolymarketCredentials.Parse(options.KeyId, options.SecretKey);

    public PolymarketCredentials Credentials => _credentials
        ?? throw new ArgumentException("This tool needs a Polymarket account. Set POLYMARKET_KEY_ID and POLYMARKET_SECRET_KEY.");
    public IReadOnlyCollection<string> Scopes => Auth.Scopes.All;
}
