# Polymarket US MCP Server

A self-hosted [Model Context Protocol](https://modelcontextprotocol.io) server for the
[Polymarket US API](https://docs.polymarket.us/getting-started/welcome), built with .NET 11 and the official MCP C# SDK
and packaged as a Docker image. Several bots can share one server, each signed in to its own Polymarket account.

> **This server can spend real money.** Set `MAX_ORDER_COST_USD`, or `READ_ONLY=true`, until you trust your setup.
> It is an unofficial project, and nothing it returns is financial advice.

## Quick start

```bash
cp .env.example .env      # every setting is optional
docker compose up -d --build
curl http://localhost:8080/healthz
```

Create an API key at [polymarket.us/developer](https://polymarket.us/developer). You get a **Key ID** and a
**Secret Key**, and those are the login:

| OAuth setting | Polymarket value |
|---|---|
| Client ID | Key ID |
| Client secret | Secret Key |

## Connect a client

**Bots (OAuth client credentials).** Any OAuth library works. By hand:

```bash
curl http://localhost:8080/oauth/token \
  -d grant_type=client_credentials \
  --data-urlencode "client_id=$KEY_ID" \
  --data-urlencode "client_secret=$SECRET_KEY"
# {"access_token":"...","token_type":"Bearer","expires_in":3600,...}
```

Send `Authorization: Bearer <access_token>` to `http://localhost:8080/mcp`, and ask for a new token when it expires.

**Clients that only support fixed headers.** Send the key as HTTP Basic. For example, Claude Code:

```bash
claude mcp add --transport http polymarket http://localhost:8080/mcp \
  --header "Authorization: Basic $(printf '%s:%s' "$KEY_ID" "$SECRET_KEY" | base64 -w0)"
```

**claude.ai and other interactive clients.** Add a custom connector with the URL `https://your-host/mcp`, and enter the
Key ID and Secret Key as the OAuth client ID and secret in its advanced settings. This needs a public HTTPS address and
`PUBLIC_BASE_URL`. For clients on other sites, add their host to `ALLOWED_REDIRECT_HOSTS`.

**One account over stdio.** No sign-in, no open port:

```json
{
  "mcpServers": {
    "polymarket": {
      "command": "docker",
      "args": ["run", "-i", "--rm", "-e", "MCP_TRANSPORT=stdio", "-e", "POLYMARKET_KEY_ID", "-e", "POLYMARKET_SECRET_KEY",
               "ghcr.io/austinv900/polymarket-mcp:latest"],
      "env": { "POLYMARKET_KEY_ID": "...", "POLYMARKET_SECRET_KEY": "..." }
    }
  }
}
```

### Read-only sign-in

Ask for `scope=polymarket:read` to get a token that can't trade. Without a scope you get both `polymarket:read` and
`polymarket:trade`.

## Tools

| Area | Tools |
|---|---|
| Find markets | `search_markets` `list_markets` `scan_markets` `get_market` `list_events` `get_event` `list_series` `list_sports` `list_sport_events` `list_teams` `list_players` `list_tags` |
| Prices | `get_quotes` `get_order_book` `get_price_history` `get_settlement` `get_asset_price_history` |
| Betting analysis | `estimate_fill` `analyze_bet` `analyze_position` `analyze_event` `convert_odds` |
| Account | `get_account` `get_positions` `get_portfolio_summary` `get_performance_report` `get_activities` |
| Orders | `preview_order` `place_order` `place_orders` `modify_order` `cancel_orders` `cancel_all_orders` `close_position` `get_open_orders` `get_order` `wait_for_order` |
| Combos and RFQs | `create_combo` `get_combo` `create_rfq` `list_rfqs` `close_rfq` `list_rfq_quotes` `accept_rfq_quote` `create_rfq_quote` `confirm_rfq_quote` `delete_rfq_quote` `list_rfq_trades` `get_rfq_user_id` |
| Rewards | `list_incentives` `get_incentive_earnings` |

The analysis tools are additions, not Polymarket endpoints:

- **`estimate_fill`** walks the live book for the real average price, slippage and fees.
- **`analyze_bet`** compares your probability with the price after fees, and suggests a Kelly stake.
- **`analyze_position`** compares selling now with holding, and gives the win probability where they break even.
- **`analyze_event`** strips the margin out of an event's prices and flags mispriced sets of outcomes.
- **`scan_markets`** screens for tight spreads, price ranges and upcoming start times.
- **`get_portfolio_summary`** and **`get_performance_report`** show exposure, open value, realized profit and win rate.

## How trading behaves

- **Prices are for the outcome you name.** Polymarket's API always wants the YES price, even for NO orders. Here you give
  the NO price for a NO order and the server converts it.
- **Market orders have a worst price.** They go out as immediate-or-cancel limit orders, at most `max_slippage` (default
  $0.02) from the best price. Polymarket's own market orders have no such limit by default.
- **You can only sell what you hold.** On the exchange, overselling opens the opposite position.
- **Uncertain orders are never resent automatically.** If a connection drops mid-order, the error includes the
  `idempotency_key` to retry with, so the order can't be placed twice.
- **Orders are declared as automated**, as the exchange requires.
- **The cost cap is per order**, not per day or per account. It also covers accepting and making RFQ quotes.

## Configuration

Settings are environment variables. A mistyped value stops the server from starting.

| Variable | Default | Purpose |
|---|---|---|
| `TOKEN_ENCRYPTION_KEY` | random | 32 bytes in base64. Set it to keep clients signed in across restarts or to run replicas |
| `PUBLIC_BASE_URL` | from request | Public address, without `/mcp` |
| `ALLOWED_KEY_IDS` | any | Key IDs that may sign in |
| `ALLOWED_REDIRECT_HOSTS` | `claude.ai,claude.com` | Where interactive sign-in may return to. localhost always works |
| `ACCESS_TOKEN_MINUTES` / `REFRESH_TOKEN_DAYS` | `60` / `30` | Token lifetimes |
| `LOGIN_ATTEMPTS_PER_MINUTE` | `30` | Per IP address |
| `READ_ONLY` | `false` | Removes every tool that can trade |
| `MAX_ORDER_COST_USD` | none | Refuses orders that could cost more |
| `TAKER_FEE_COEFFICIENT` | `0.0695` | Fee rate for estimates, before rebates |
| `REQUESTS_PER_SECOND` | `20` | Shared by all accounts, since Polymarket limits by IP address |
| `MCP_TRANSPORT` | `http` | `http` or `stdio` |
| `POLYMARKET_KEY_ID`, `POLYMARKET_SECRET_KEY` | none | Stdio mode only |

## Security

- **Use HTTPS for anything beyond localhost.** Clients send their Secret Key when they sign in.
- Behind a reverse proxy, set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so sign-in limits see each client's address
  instead of the proxy's. Only do this if clients can't reach the container directly.
- Keys are checked with Polymarket at sign-in. They are never logged or written to disk. An access token contains the
  Secret Key in encrypted form, so guard `TOKEN_ENCRYPTION_KEY` as carefully as the keys themselves.
- Every request is authenticated by itself, with no shared sessions, so one bot can't reach another's account.
- Access tokens can't be revoked one by one. To cut off a bot, revoke its key at Polymarket, or remove it from
  `ALLOWED_KEY_IDS` and restart.

## Development

```bash
dotnet test --solution PolymarketMcp.slnx   # needs the .NET 11 SDK
docker build --target test .                # or without it
```

Tests use a fake Polymarket and never place orders.

### Releases

| Event | Published |
|---|---|
| Pull request | Nothing; builds, tests and smoke-tests the image |
| Push to `main` | `:edge` |
| Tag `v1.2.3` | `:1.2.3`, `:1.2`, `:latest` and a GitHub release |

Images go to `ghcr.io/austinv900/polymarket-mcp` with no setup. To push to Docker Hub too, add these under
**Settings → Secrets and variables → Actions**: a variable `DOCKERHUB_USERNAME` and a secret `DOCKERHUB_TOKEN`
(an access token with write permission). Until then that step is skipped with a warning.

## Not covered

WebSocket streams (use `wait_for_order` to wait for a fill), the v2 order endpoints, batch modify, and partner and institutional APIs.
