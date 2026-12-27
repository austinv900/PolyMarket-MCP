using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PolymarketMcp.Server.Auth;
using PolymarketMcp.Server.Options;

namespace PolymarketMcp.Server.Api;

/// <summary>Sends throttled requests to the Polymarket US API, signing them when credentials are given.</summary>
public sealed class PolymarketHttp(IHttpClientFactory clients, RequestThrottle throttle, ServerOptions options, TimeProvider time)
{
    public const string ClientName = "polymarket";
    private const int MaxAttempts = 3;

    public Task<JsonNode> GetPublicAsync(string path, Query? query, CancellationToken ct) =>
        SendAsync(options.GatewayBaseUrl, HttpMethod.Get, path, query, null, null, null, ct);

    public Task<JsonNode> SendSignedAsync(PolymarketCredentials credentials, HttpMethod method, string path, Query? query,
        JsonNode? body, string? idempotencyKey, CancellationToken ct) =>
        SendAsync(options.ApiBaseUrl, method, path, query, body, credentials, idempotencyKey, ct);

    private async Task<JsonNode> SendAsync(string baseUrl, HttpMethod method, string path, Query? query, JsonNode? body,
        PolymarketCredentials? credentials, string? idempotencyKey, CancellationToken ct)
    {
        var isRead = method == HttpMethod.Get;
        for (var attempt = 1; ; attempt++)
        {
            await throttle.WaitAsync(method.Method, path, ct);
            var uri = new Uri(baseUrl + path + query);

            // Built per attempt, after the throttle wait: signatures are only valid for 30 seconds.
            using var request = new HttpRequestMessage(method, uri);
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
            if (credentials is not null)
            {
                var timestamp = time.GetUtcNow().ToUnixTimeMilliseconds();
                request.Headers.Add("X-PM-Access-Key", credentials.KeyId);
                request.Headers.Add("X-PM-Timestamp", timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
                request.Headers.Add("X-PM-Signature", credentials.Sign(timestamp, method.Method, uri.AbsolutePath));
            }

            HttpStatusCode status;
            string text;
            TimeSpan? retryAfter;
            try
            {
                using var response = await clients.CreateClient(ClientName).SendAsync(request, ct);
                status = response.StatusCode;
                text = await response.Content.ReadAsStringAsync(ct);
                retryAfter = response.Headers.RetryAfter?.Delta;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                throw new PolymarketApiException(
                    ex is OperationCanceledException ? "Polymarket did not answer in time." : "Could not reach Polymarket.",
                    outcomeUnknown: !isRead, inner: ex);
            }

            if ((int)status is >= 200 and < 300) return Parse(text, status, isRead);

            // 429 is raised at the edge before the request is processed, so it is safe to retry for writes too.
            var retryable = status == HttpStatusCode.TooManyRequests ||
                (isRead && status is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout);
            if (!retryable || attempt == MaxAttempts) throw Error(status, text, isRead);

            var delay = retryAfter is { } ra && ra > TimeSpan.Zero ? ra : TimeSpan.FromSeconds(Math.Pow(2, attempt - 1));
            await Task.Delay(delay < TimeSpan.FromSeconds(10) ? delay : TimeSpan.FromSeconds(10), time, ct);
        }
    }

    private static JsonNode Parse(string text, HttpStatusCode status, bool isRead)
    {
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        try { return JsonNode.Parse(text) ?? new JsonObject(); }
        catch (JsonException ex)
        {
            throw new PolymarketApiException("Polymarket returned a response that is not JSON.", status, !isRead, ex);
        }
    }

    private static PolymarketApiException Error(HttpStatusCode status, string text, bool isRead)
    {
        string? message = null;
        var reasons = "";
        try
        {
            if (JsonNode.Parse(text) is JsonObject o)
            {
                message = o["message"]?.ToString();
                if (o["details"] is JsonArray details)
                    reasons = string.Join(", ", details.OfType<JsonObject>().Select(d => d["reason"]?.ToString()).Where(r => !string.IsNullOrEmpty(r)));
            }
        }
        catch (JsonException) { message = text.TrimStart().StartsWith('<') ? null : text.Trim(); }

        if (string.IsNullOrWhiteSpace(message)) message = "no details given";
        if (message.Length > 300) message = message[..300] + "…";
        if (reasons.Length > 0) message += $" [{reasons}]";
        return new PolymarketApiException($"Polymarket returned {(int)status} {status}: {message}", status, !isRead && (int)status >= 500);
    }
}
