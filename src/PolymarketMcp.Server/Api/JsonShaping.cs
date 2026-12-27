using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PolymarketMcp.Server.Api;

/// <summary>Reads loosely typed API JSON and trims it down for a model to read.</summary>
public static class JsonShaping
{
    private static readonly HashSet<string> Noise = new(StringComparer.Ordinal)
    {
        "image", "icon", "logo", "color", "colorPrimary", "providerId", "providerIds", "chatChannel", "imageDisplayType",
        "singlesRfqConfig", "ep3SyncedAt", "ep3Status", "streamProvider", "streamRequiresAuth", "manualActivation",
        "safeName", "sortType", "payoutEstimateMessage", "payoutEstimateTime", "iconUrl", "imageUrl", "headshot",
        // Rounded quantities that Polymarket deprecated in favour of the *Decimal fields.
        "netPosition", "qtyBought", "qtySold", "qtyAvailable", "bodPosition", "qty",
    };

    /// <summary>Copies a node without artwork, internal fields and empty values. USD amounts become plain strings.</summary>
    public static JsonNode? Prune(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                if (IsUsd(o)) return JsonValue.Create(o["value"]!.ToString());
                var copy = new JsonObject();
                foreach (var (key, value) in o)
                {
                    // Only drop a rounded quantity when its exact replacement is there.
                    if (IsNoise(key) && !(key is "netPosition" or "qtyBought" or "qtySold" or "qtyAvailable" or "bodPosition" or "qty"
                        && !o.ContainsKey(key + "Decimal"))) continue;
                    if (Prune(value) is { } kept) copy[key] = kept;
                }
                return copy.Count == 0 ? null : copy;
            case JsonArray a:
                var items = new JsonArray();
                foreach (var item in a)
                    if (Prune(item) is { } kept) items.Add(kept);
                return items.Count == 0 ? null : items;
            case JsonValue v when v.GetValueKind() == JsonValueKind.String && v.ToString().Length == 0:
                return null;
            default:
                return node?.DeepClone();
        }
    }

    private static bool IsNoise(string key) =>
        Noise.Contains(key) || key.EndsWith("Icon", StringComparison.Ordinal) || key.EndsWith("IconDark", StringComparison.Ordinal);

    private static bool IsUsd(JsonObject o) =>
        o.Count == 2 && o["value"] is JsonValue && o["currency"]?.ToString() == "USD";

    public static string? Str(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.ToString() is { Length: > 0 } s ? s : null;

    public static bool? Flag(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? node[key]!.GetValue<bool>() : null;

    /// <summary>Reads a decimal from a number, a numeric string, or an Amount object.</summary>
    public static decimal? Dec(this JsonNode? node, string key)
    {
        if (node is not JsonObject o || o[key] is not { } v) return null;
        if (v is JsonObject amount) return amount.Dec("value");
        return v is JsonValue && decimal.TryParse(v.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    public static DateTimeOffset? Time(this JsonNode? node, string key) =>
        DateTimeOffset.TryParse(node.Str(key), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;

    public static IEnumerable<JsonObject> Items(this JsonNode? node, string key) =>
        node is JsonObject o && o[key] is JsonArray a ? a.OfType<JsonObject>() : [];

    /// <summary>One-line view of a market: the fields needed to pick it and trade it.</summary>
    public static object MarketSummary(JsonObject m)
    {
        var bid = m.Dec("bestBidQuote");
        var ask = m.Dec("bestAskQuote");
        return new
        {
            slug = m.Str("slug"),
            title = m.Str("title") ?? m.Str("question"),
            question = m.Str("title") is null ? null : m.Str("question"),
            type = m.Str("sportsMarketType") ?? m.Str("marketType"),
            category = m.Str("category"),
            status = m.Str("status"),
            closed = m.Flag("closed") is true ? true : (bool?)null,
            start_time = m.Str("gameStartTime"),
            end_date = m.Str("endDate"),
            yes = SideLabel(m, true),
            no = SideLabel(m, false),
            yes_bid = bid,
            yes_ask = ask,
            tick = m.Dec("orderPriceMinTickSize"),
            min_quantity = m.Dec("minimumTradeQty"),
            combo_enabled = m.Flag("comboEnabled"),
        };
    }

    public static string? SideLabel(JsonNode? market, bool yes) =>
        market.Items("marketSides").FirstOrDefault(s => s.Flag("long") == yes).Str("description");

    public static object EventSummary(JsonObject e, int maxMarkets)
    {
        var markets = e.Items("markets").ToList();
        return new
        {
            id = e.Str("id"),
            slug = e.Str("slug"),
            title = e.Str("title"),
            category = e.Str("category"),
            series = e.Str("seriesSlug"),
            start_time = e.Str("startTime"),
            end_date = e.Str("endDate"),
            live = e.Flag("live"),
            closed = e.Flag("closed") is true ? true : (bool?)null,
            period = e.Str("period"),
            score = e.Str("score"),
            market_count = markets.Count,
            markets = markets.Take(maxMarkets).Select(MarketSummary).ToList(),
        };
    }
}
