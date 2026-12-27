using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using PolymarketMcp.Server.Api;
using PolymarketMcp.Server.Options;

namespace PolymarketMcp.Server.Auth;

public enum Verification { Valid, Invalid, Unavailable, Throttled }

/// <summary>Checks a key against Polymarket itself, so only working keys can sign in.</summary>
public sealed class CredentialVerifier(PolymarketHttp http, ServerOptions options, ILogger<CredentialVerifier> logger) : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 10_000 });
    private readonly PartitionedRateLimiter<string> _attempts = PartitionedRateLimiter.Create<string, string>(ip =>
        RateLimitPartition.GetFixedWindowLimiter(ip, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = options.LoginAttemptsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0,
        }));

    public async Task<Verification> VerifyAsync(PolymarketCredentials credentials, IPAddress? caller, CancellationToken ct)
    {
        if (options.AllowedKeyIds.Count > 0 && !options.AllowedKeyIds.Contains(credentials.KeyId)) return Verification.Invalid;

        var cacheKey = Convert.ToHexString(SHA256.HashData([.. Encoding.UTF8.GetBytes(credentials.KeyId), 0, .. credentials.Seed]));
        if (_cache.TryGetValue(cacheKey, out Verification known)) return known;

        using var lease = _attempts.AttemptAcquire(caller?.ToString() ?? "unknown");
        if (!lease.IsAcquired) return Verification.Throttled;

        Verification result;
        try
        {
            await http.SendSignedAsync(credentials, HttpMethod.Get, "/v1/account/balances", null, null, null, ct);
            result = Verification.Valid;
        }
        catch (PolymarketApiException ex) when (ex.Status == HttpStatusCode.Unauthorized)
        {
            result = Verification.Invalid;
        }
        catch (PolymarketApiException ex)
        {
            logger.LogWarning("Could not verify {Account}: {Reason}", credentials, ex.Message);
            return Verification.Unavailable;
        }

        _cache.Set(cacheKey, result, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = result == Verification.Valid ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(30),
        });
        return result;
    }

    public void Dispose()
    {
        _cache.Dispose();
        _attempts.Dispose();
    }
}
