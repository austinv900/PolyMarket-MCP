using System.ComponentModel;
using ModelContextProtocol.Server;
using PolymarketMcp.Server.Api;

namespace PolymarketMcp.Server.Tools;

[McpServerToolType]
public sealed class EventTools(PolymarketApi api)
{
    [McpServerTool(Name = "list_events", ReadOnly = true)]
    [Description("Lists open events (a game, an election, a price question), each with its markets. Filter by category, tag, series or start time.")]
    public Task<string> ListEvents(
        [Description("Category filters, e.g. sports, politics, crypto.")] string[]? categories = null,
        [Description("Tag slug from list_tags.")] string? tag_slug = null,
        [Description("Series IDs from list_series.")] long[]? series_ids = null,
        [Description("Only events in progress (true) or not (false).")] bool? live = null,
        [Description("Earliest start time (ISO-8601).")] string? start_after = null,
        [Description("Latest start time (ISO-8601).")] string? start_before = null,
        [Description("List closed events instead of open ones.")] bool closed = false,
        [Description("Page size, 1-50.")] int limit = 10, int offset = 0,
        [Description("Markets to show per event, 0-50.")] int markets_per_event = 5,
        CancellationToken ct = default) => ToolSupport.Run(async () =>
        {
            var r = await api.GetPublicAsync("/v1/events", new Query
            {
                { "limit", ToolSupport.Limit(limit, 50) }, { "offset", offset }, { "active", closed ? null : true }, { "closed", closed },
                { "categories", categories }, { "tagSlug", tag_slug }, { "seriesId", series_ids }, { "live", live },
                { "startTimeMin", ToolSupport.ParseDate(start_after, "start_after") }, { "startTimeMax", ToolSupport.ParseDate(start_before, "start_before") },
            }, ct);
            return Events(r, limit, offset, markets_per_event);
        });

    [McpServerTool(Name = "get_event", ReadOnly = true)]
    [Description("One event with its markets, by slug or ID.")]
    public Task<string> GetEvent(string? event_slug = null, [Description("Numeric event ID, instead of a slug.")] long? event_id = null,
        [Description("Markets to show, 1-200.")] int max_markets = 50, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var r = await api.GetPublicAsync(
            event_slug is not null ? $"/v1/events/slug/{PolymarketApi.Segment(event_slug, "event_slug")}"
            : event_id is not null ? $"/v1/events/{event_id}" : throw new ArgumentException("Give 'event_slug' or 'event_id'."), null, ct);
        return r["event"] is System.Text.Json.Nodes.JsonObject e ? JsonShaping.EventSummary(e, Math.Clamp(max_markets, 1, 200)) : JsonShaping.Prune(r);
    });

    [McpServerTool(Name = "list_series", ReadOnly = true)]
    [Description("Lists recurring series, such as a league season, whose IDs can filter list_events.")]
    public Task<string> ListSeries([Description("Page size, 1-100.")] int limit = 50, int offset = 0, bool active_only = true, CancellationToken ct = default) =>
        ToolSupport.Run(async () => new
        {
            series = (await api.GetPublicAsync("/v1/series", new Query { { "limit", ToolSupport.Limit(limit, 100) }, { "offset", offset }, { "active", active_only ? true : null } }, ct))
                .Items("series").Select(s => new { id = s.Str("id"), slug = s.Str("slug"), title = s.Str("title"), recurrence = s.Str("recurrence") }).ToList(),
        });

    [McpServerTool(Name = "list_sports", ReadOnly = true)]
    [Description("Lists sports and their leagues, with how many events and markets are open. Use the slugs with list_sport_events.")]
    public Task<string> ListSports([Description("Leave out leagues with nothing open.")] bool active_only = true, CancellationToken ct = default) => ToolSupport.Run(async () => new
    {
        sports = (await api.GetPublicAsync("/v2/sports", null, ct)).Items("sports").Select(s => new
        {
            name = s.Str("name"),
            slug = s.Str("slug"),
            leagues = s.Items("leagues").Where(l => !active_only || l.Dec("activeEventCount") > 0)
                .Select(l => new { name = l.Str("name"), slug = l.Str("slug"), events = l.Dec("activeEventCount"), markets = l.Dec("activeMarketCount") }).ToList(),
        }).Where(s => !active_only || s.leagues.Count > 0).ToList(),
    });

    [McpServerTool(Name = "list_sport_events", ReadOnly = true)]
    [Description("Games or futures for a league (e.g. nfl, nba) or a whole sport (e.g. football).")]
    public Task<string> ListSportEvents(
        [Description("League slug, e.g. nfl.")] string? league = null, [Description("Sport slug, e.g. football. Used if league is not given.")] string? sport = null,
        [Description("'sport' for games or 'futures'.")] string type = "sport",
        [Description("Page size, 1-50.")] int limit = 10, int offset = 0,
        [Description("Markets to show per event, 0-50.")] int markets_per_event = 5, CancellationToken ct = default) => ToolSupport.Run(async () =>
    {
        var path = league is not null ? $"/v2/leagues/{PolymarketApi.Segment(league, "league")}/events"
            : sport is not null ? $"/v2/sports/{PolymarketApi.Segment(sport, "sport")}/events" : throw new ArgumentException("Give 'league' or 'sport'.");
        var r = await api.GetPublicAsync(path, new Query { { "limit", ToolSupport.Limit(limit, 50) }, { "offset", offset }, { "type", type } }, ct);
        return Events(r, limit, offset, markets_per_event);
    });

    [McpServerTool(Name = "list_teams", ReadOnly = true)]
    [Description("Looks up sports teams by league, name or abbreviation, including win-loss record.")]
    public Task<string> ListTeams(string[]? leagues = null, string[]? names = null, string[]? abbreviations = null,
        [Description("Page size, 1-100.")] int limit = 40, int offset = 0, CancellationToken ct = default) =>
        ToolSupport.Run(() => ToolSupport.Pruned(api.GetPublicAsync("/v1/sports/teams", new Query
        {
            { "limit", ToolSupport.Limit(limit, 100) }, { "offset", offset }, { "filters.league", leagues }, { "filters.name", names }, { "filters.abbreviation", abbreviations },
        }, ct)));

    [McpServerTool(Name = "list_players", ReadOnly = true)]
    [Description("Looks up sports players by name, league or team ID.")]
    public Task<string> ListPlayers(string[]? names = null, string? league = null, [Description("Team IDs from list_teams.")] long[]? team_ids = null,
        [Description("Page size, 1-100.")] int limit = 25, int offset = 0, CancellationToken ct = default) =>
        ToolSupport.Run(() => ToolSupport.Pruned(api.GetPublicAsync("/v1/sports/players", new Query
        {
            { "limit", ToolSupport.Limit(limit, 100) }, { "offset", offset }, { "filters.name", names }, { "filters.league", league }, { "filters.teamId", team_ids },
        }, ct)));

    [McpServerTool(Name = "list_tags", ReadOnly = true)]
    [Description("Lists topic tags, optionally matching some text or under a parent tag. Use a slug with list_events.")]
    public Task<string> ListTags([Description("Text to match in the tag label.")] string? query = null, string? parent_slug = null,
        [Description("Page size, 1-100.")] int limit = 30, int offset = 0, CancellationToken ct = default) =>
        ToolSupport.Run(() => ToolSupport.Pruned(api.GetPublicAsync("/v2/tags", new Query
        {
            { "limit", ToolSupport.Limit(limit, 100) }, { "offset", offset }, { "query", query }, { "parentSlug", parent_slug },
        }, ct)));

    private static object Events(System.Text.Json.Nodes.JsonNode r, int limit, int offset, int marketsPerEvent)
    {
        var events = r.Items("events").Select(e => JsonShaping.EventSummary(e, Math.Clamp(marketsPerEvent, 0, 50))).ToList();
        return new { events, next_offset = events.Count == limit ? offset + limit : (int?)null };
    }
}
