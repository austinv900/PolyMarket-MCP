using System.Net;

namespace PolymarketMcp.Server.Api;

public sealed class PolymarketApiException(string message, HttpStatusCode? status = null, bool outcomeUnknown = false, Exception? inner = null)
    : Exception(message, inner)
{
    public HttpStatusCode? Status { get; } = status;

    /// <summary>True when a write may have taken effect even though it failed (timeout, dropped connection, 5xx).</summary>
    public bool OutcomeUnknown { get; } = outcomeUnknown;
}
