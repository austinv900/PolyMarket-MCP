using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol;
using PolymarketMcp.Server.Api;

namespace PolymarketMcp.Server.Tools;

internal static class ToolSupport
{
    private static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Json(object? value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Runs a tool body, turning expected failures into MCP errors with readable messages.</summary>
    public static async Task<string> Run(Func<Task<object?>> body)
    {
        try { return Json(await body()); }
        catch (PolymarketApiException ex)
        {
            throw new McpException(ex.OutcomeUnknown
                ? ex.Message + " This may still have gone through. Check get_open_orders, get_positions and get_activities before trying again."
                : ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException) { throw new McpException(ex.Message); }
    }

    /// <summary>For endpoints passed through as they are, minus the noise.</summary>
    public static async Task<object?> Pruned(Task<JsonNode> call) => JsonShaping.Prune(await call) ?? new JsonObject();

    public static DateTimeOffset? ParseDate(string? value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)) return d;
        throw new ArgumentException($"'{name}' must be an ISO-8601 date or date-time (e.g. 2027-01-31 or 2027-01-31T06:00:00Z), got '{value}'.");
    }

    public static int Limit(int value, int max) =>
        value >= 1 && value <= max ? value : throw new ArgumentException($"'limit' must be from 1 to {max}.");

    public static string Enum(string value, string prefix, params string[] allowed)
    {
        var v = value.Trim().ToUpperInvariant();
        if (v.StartsWith(prefix, StringComparison.Ordinal)) v = v[prefix.Length..];
        return allowed.Contains(v) ? prefix + v : throw new ArgumentException($"'{value}' is not valid. Use one of: {string.Join(", ", allowed).ToLowerInvariant()}.");
    }
}
