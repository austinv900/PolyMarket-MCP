using System.Threading.RateLimiting;
using PolymarketMcp.Server.Options;

namespace PolymarketMcp.Server.Api;

/// <summary>
/// Keeps the whole process under Polymarket's limits. They apply per source IP, so all accounts share these buckets.
/// </summary>
public sealed class RequestThrottle : IDisposable
{
    private readonly TokenBucketRateLimiter _general;
    private readonly PartitionedRateLimiter<string> _slow;

    public RequestThrottle(ServerOptions options)
    {
        var rps = options.RequestsPerSecond;
        _general = new TokenBucketRateLimiter(Bucket(Math.Max(1, rps / 4), TimeSpan.FromSeconds(1.0 / rps), 500));
        _slow = PartitionedRateLimiter.Create<string, string>(key =>
            RateLimitPartition.GetTokenBucketLimiter(key, _ => Bucket(1, TimeSpan.FromMilliseconds(1050), 50)));
    }

    public async Task WaitAsync(string method, string path, CancellationToken ct)
    {
        if (SlowGroup(method, path) is { } group)
        {
            using var slow = await _slow.AcquireAsync(group, 1, ct);
            Check(slow);
        }
        using var lease = await _general.AcquireAsync(1, ct);
        Check(lease);
    }

    /// <summary>Endpoints documented at 1 request/s. Combo and RFQ creation share one bucket.</summary>
    internal static string? SlowGroup(string method, string path) => (method, path) switch
    {
        ("POST", "/v1/combos" or "/v1/rfqs") => "create",
        ("GET", "/v1/rfqs" or "/v1/rfqs/quotes" or "/v1/rfqs/trades" or "/v1/rfqs/user-id") => path,
        _ => null,
    };

    private static void Check(RateLimitLease lease)
    {
        if (!lease.IsAcquired) throw new PolymarketApiException("This server is too busy: its Polymarket request queue is full. Try again shortly.");
    }

    private static TokenBucketRateLimiterOptions Bucket(int burst, TimeSpan period, int queue) => new()
    {
        TokenLimit = burst,
        TokensPerPeriod = 1,
        ReplenishmentPeriod = period,
        QueueLimit = queue,
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
        AutoReplenishment = true,
    };

    public void Dispose()
    {
        _general.Dispose();
        _slow.Dispose();
    }
}
