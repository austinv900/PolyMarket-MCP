using System.Globalization;

namespace PolymarketMcp.Server.Options;

/// <summary>Server settings, read once at startup from environment variables.</summary>
public sealed class ServerOptions
{
    public bool IsStdio { get; init; }
    public string ApiBaseUrl { get; init; } = "https://api.polymarket.us";
    public string GatewayBaseUrl { get; init; } = "https://gateway.polymarket.us";

    /// <summary>Stdio mode only. HTTP callers always sign in with their own keys.</summary>
    public string? KeyId { get; init; }
    public string? SecretKey { get; init; }

    public string? PublicBaseUrl { get; init; }
    public byte[]? TokenEncryptionKey { get; init; }
    public TimeSpan AccessTokenLifetime { get; init; } = TimeSpan.FromMinutes(60);
    public TimeSpan RefreshTokenLifetime { get; init; } = TimeSpan.FromDays(30);
    public IReadOnlySet<string> AllowedKeyIds { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> AllowedRedirectHosts { get; init; } =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "claude.ai", "claude.com" };
    public int LoginAttemptsPerMinute { get; init; } = 30;

    public bool ReadOnly { get; init; }
    public decimal? MaxOrderCostUsd { get; init; }
    public decimal TakerFeeCoefficient { get; init; } = 0.0695m;
    public int RequestsPerSecond { get; init; } = 20;

    public static ServerOptions FromConfiguration(IConfiguration c)
    {
        var defaults = new ServerOptions();
        return new ServerOptions
        {
            IsStdio = Text(c, "MCP_TRANSPORT")?.ToLowerInvariant() switch
            {
                null or "http" => false,
                "stdio" => true,
                var other => throw Bad("MCP_TRANSPORT", $"must be 'http' or 'stdio', got '{other}'"),
            },
            ApiBaseUrl = Url(c, "POLYMARKET_API_URL") ?? defaults.ApiBaseUrl,
            GatewayBaseUrl = Url(c, "POLYMARKET_GATEWAY_URL") ?? defaults.GatewayBaseUrl,
            KeyId = Text(c, "POLYMARKET_KEY_ID"),
            SecretKey = Text(c, "POLYMARKET_SECRET_KEY"),
            PublicBaseUrl = Url(c, "PUBLIC_BASE_URL"),
            TokenEncryptionKey = Key(c, "TOKEN_ENCRYPTION_KEY"),
            AccessTokenLifetime = TimeSpan.FromMinutes(Int(c, "ACCESS_TOKEN_MINUTES", 60, 1, 1440)),
            RefreshTokenLifetime = TimeSpan.FromDays(Int(c, "REFRESH_TOKEN_DAYS", 30, 1, 365)),
            AllowedKeyIds = Set(c, "ALLOWED_KEY_IDS", StringComparer.Ordinal) ?? defaults.AllowedKeyIds,
            AllowedRedirectHosts = Set(c, "ALLOWED_REDIRECT_HOSTS", StringComparer.OrdinalIgnoreCase) ?? defaults.AllowedRedirectHosts,
            LoginAttemptsPerMinute = Int(c, "LOGIN_ATTEMPTS_PER_MINUTE", 30, 1, 10_000),
            ReadOnly = Bool(c, "READ_ONLY"),
            MaxOrderCostUsd = Dec(c, "MAX_ORDER_COST_USD") is { } cap
                ? cap > 0 ? cap : throw Bad("MAX_ORDER_COST_USD", "must be greater than 0 (use READ_ONLY=true to block trading)")
                : null,
            TakerFeeCoefficient = Dec(c, "TAKER_FEE_COEFFICIENT") is { } fee
                ? fee is >= 0 and <= 1 ? fee : throw Bad("TAKER_FEE_COEFFICIENT", "must be between 0 and 1")
                : defaults.TakerFeeCoefficient,
            RequestsPerSecond = Int(c, "REQUESTS_PER_SECOND", 20, 1, 1000),
        };
    }

    // Blank values count as unset: compose files pass VAR= for anything left empty.
    private static string? Text(IConfiguration c, string name) =>
        string.IsNullOrWhiteSpace(c[name]) ? null : c[name]!.Trim();

    private static string? Url(IConfiguration c, string name)
    {
        if (Text(c, name) is not { } v) return null;
        return Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
            ? v.TrimEnd('/')
            : throw Bad(name, "must be an absolute http(s) URL");
    }

    private static byte[]? Key(IConfiguration c, string name)
    {
        if (Text(c, name) is not { } v) return null;
        var buffer = new byte[v.Length];
        return Convert.TryFromBase64String(v, buffer, out var n) && n == 32
            ? buffer[..32]
            : throw Bad(name, "must be 32 random bytes in base64 (openssl rand -base64 32)");
    }

    private static HashSet<string>? Set(IConfiguration c, string name, StringComparer comparer) =>
        Text(c, name)?.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(comparer);

    // Safety switches must not silently fall back to "off" on a typo.
    private static bool Bool(IConfiguration c, string name) => Text(c, name)?.ToLowerInvariant() switch
    {
        null or "false" or "0" or "no" => false,
        "true" or "1" or "yes" => true,
        _ => throw Bad(name, "must be true or false"),
    };

    private static int Int(IConfiguration c, string name, int fallback, int min, int max)
    {
        if (Text(c, name) is not { } v) return fallback;
        return int.TryParse(v, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n
            : throw Bad(name, $"must be a whole number from {min} to {max}");
    }

    private static decimal? Dec(IConfiguration c, string name)
    {
        if (Text(c, name) is not { } v) return null;
        return decimal.TryParse(v, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)
            ? n
            : throw Bad(name, "must be a number");
    }

    private static InvalidOperationException Bad(string name, string why) => new($"Invalid configuration: {name} {why}.");
}
