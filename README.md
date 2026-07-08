# Caching in .NET — Live Demo

Companion project for the **"Caching in .NET"** knowledge-sharing deck.
Every endpoint maps to a slide, and every response tells you what happened:
how long it took, whether the database was touched, and a plain-English verdict.

The fake database is deliberately **slow (500 ms per query)** and **counts every
query**, so cache hits and misses are impossible to miss:

```json
{
  "strategy": "HybridCache (L1 + Redis L2)",
  "elapsedMs": 1,
  "dbQueriesThisRequest": 0,
  "verdict": "CACHE HIT — served in 1 ms, database untouched",
  "value": { "id": 3, "name": "Product 3", "price": 29.97, "version": 1 }
}
```

## Prerequisites

- .NET 9 SDK
- Docker (for Redis)

## Run it

```bash
docker compose up -d      # starts Redis on localhost:6379
dotnet run                # starts the API on http://localhost:5080
```

Open http://localhost:5080 for the endpoint list, or use `demo.http`
(VS Code REST Client / Rider) to click through the whole session.

> No Docker? The app still starts (`abortConnect=false`), and `/db/*`,
> `/memory/*`, `/stampede/memory`, and `/outputcache/*` work without Redis.

## Demo script (follows the deck)

| # | Deck slide | What to do | What the audience sees |
|---|-----------|------------|------------------------|
| 0 | Why do we cache? | `GET /db/products/1` twice | ~500 ms every single time — this is life without caching |
| 1 | IMemoryCache | `GET /memory/products/1` twice | Miss (~500 ms) then hit (~0 ms). **Restart the app**, call again → cold again (in-process cache dies with the process) |
| 2 | IDistributedCache | `GET /distributed/products/2` twice, then **restart the app** and call again | Still a hit after restart — the copy lives in Redis, not in the process |
| 3 | HybridCache | `GET /hybrid/products/3` twice | Hit comes from L1 memory — fastest path, one line of code |
| 4 | Invalidation | `POST /products/3/rename?newName=X` then `GET /hybrid/products/3` | Delete-on-write: all layers evicted, next read reloads fresh data (`version` incremented) |
| 5 | **Cache stampede** | `GET /stampede/memory` then `GET /stampede/hybrid` | The money demo: 20 parallel misses → **many** DB queries with IMemoryCache, **exactly 1** with HybridCache |
| 6 | Output caching | `GET /outputcache/products/1` twice within 15 s | `generatedAtUtc` is frozen — the handler never ran the second time |
| — | Best practices | `GET /stats` | Total DB queries across the whole demo — "this is what caching saved us" |

### Redis peek (optional, during slide "Redis in 90 seconds")

```bash
docker exec -it caching-demo-redis redis-cli
> KEYS demo:*          # fine on a demo box — NEVER in production (slide 9!)
> TTL demo:product:2   # watch the TTL count down
> GET demo:product:2   # the serialized JSON bytes
```

## Project map

| File | Deck concept |
|------|--------------|
| `Services/SlowDatabase.cs` | The "grinding beans" database from the coffee-shop analogy |
| `Program.cs` → registrations | One `AddXxxCache` block per slide, commented |
| `Program.cs` → `/stampede/*` | Dogpile effect + single-flight, measurable live |
| `docker-compose.yml` | Redis with `allkeys-lru` eviction (slide: every key can expire) |
