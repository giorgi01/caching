using CachingDemo.Services;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------
// Registrations — one per slide
// ---------------------------------------------------------------------------

builder.Services.AddSingleton<SlowDatabase>();

// SLIDE: IMemoryCache — the workhorse
builder.Services.AddMemoryCache(o => o.SizeLimit = 1024);

// SLIDE: IDistributedCache — Redis-backed, shared across instances
// abortConnect=false => app starts even if Redis is briefly down
var redisConn = builder.Configuration.GetConnectionString("Redis")
                ?? "localhost:6379,abortConnect=false";
builder.Services.AddStackExchangeRedisCache(o =>
{
    o.Configuration = redisConn;
    o.InstanceName  = "demo:";          // key prefix in Redis
});

// SLIDE: HybridCache — L1 (memory) + L2 (the Redis IDistributedCache above)
builder.Services.AddHybridCache(o =>
{
    o.DefaultEntryOptions = new HybridCacheEntryOptions
    {
        Expiration           = TimeSpan.FromMinutes(5),  // L2 (Redis) TTL
        LocalCacheExpiration = TimeSpan.FromMinutes(1),  // L1 (memory) TTL — keep shorter
    };
});

// SLIDE: Output caching in ASP.NET Core
builder.Services.AddOutputCache(o =>
{
    o.AddPolicy("Products", b => b
        .Expire(TimeSpan.FromSeconds(15))
        .SetVaryByQuery("id")
        .Tag("products"));
});

var app = builder.Build();
app.UseOutputCache();

// ---------------------------------------------------------------------------
// 0. Baseline — no cache at all
// ---------------------------------------------------------------------------
app.MapGet("/db/products/{id:int}", async (int id, SlowDatabase db) =>
    await Timed.RunAsync(db, "no cache (direct DB)", () => db.GetProductAsync(id)));

// ---------------------------------------------------------------------------
// 1. IMemoryCache — cache-aside inside the process
//    First call: slow (miss). Repeat: instant. Restart the app: cold again.
// ---------------------------------------------------------------------------
app.MapGet("/memory/products/{id:int}", async (int id, IMemoryCache cache, SlowDatabase db) =>
    await Timed.RunAsync(db, "IMemoryCache (in-process)", () =>
        cache.GetOrCreateAsync($"product:{id}", entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            entry.SlidingExpiration = TimeSpan.FromMinutes(1);
            entry.SetSize(1);                              // counts against SizeLimit
            return db.GetProductAsync(id);
        })));

// ---------------------------------------------------------------------------
// 2. IDistributedCache — Redis, byte[] in / byte[] out, manual serialization
//    Restart the app and call again: STILL a hit (the copy lives in Redis).
// ---------------------------------------------------------------------------
app.MapGet("/distributed/products/{id:int}", async (int id, IDistributedCache cache, SlowDatabase db) =>
    await Timed.RunAsync(db, "IDistributedCache (Redis)", async () =>
    {
        var key = $"product:{id}";

        var bytes = await cache.GetAsync(key);
        if (bytes is not null)
            return JsonSerializer.Deserialize<Product>(bytes);

        var product = await db.GetProductAsync(id);        // miss -> load
        if (product is not null)
            await cache.SetAsync(key,
                JsonSerializer.SerializeToUtf8Bytes(product),
                new DistributedCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5)
                });
        return product;
    }));

// ---------------------------------------------------------------------------
// 3. HybridCache — L1 + L2 + stampede protection + tags, in one call
// ---------------------------------------------------------------------------
app.MapGet("/hybrid/products/{id:int}", async (int id, HybridCache cache, SlowDatabase db) =>
    await Timed.RunAsync(db, "HybridCache (L1 + Redis L2)", async () =>
        await cache.GetOrCreateAsync(
            $"product:{id}",
            async ct => await db.GetProductAsync(id, ct),
            tags: ["products"])));

// ---------------------------------------------------------------------------
// 4. Invalidation — "delete on write" (slide: Invalidation & key design)
//    Updates the DB, then evicts every caching layer so the next read is fresh.
// ---------------------------------------------------------------------------
app.MapPost("/products/{id:int}/rename", async (
    int id, string newName,
    SlowDatabase db, IMemoryCache memory, IDistributedCache distributed,
    HybridCache hybrid, IOutputCacheStore outputCache, CancellationToken ct) =>
{
    var updated = await db.UpdateProductAsync(id, newName, ct);

    memory.Remove($"product:{id}");                        // L: in-process
    await distributed.RemoveAsync($"product:{id}", ct);    // L: Redis
    await hybrid.RemoveByTagAsync("products", ct);         // L: hybrid, whole tag family
    await outputCache.EvictByTagAsync("products", ct);     // L: cached HTTP responses

    return Results.Ok(new
    {
        message = "DB updated and ALL cache layers evicted — next read reloads fresh data",
        updated
    });
});

// ---------------------------------------------------------------------------
// 5. Cache stampede (dogpile) — the money demo
//    Fires 20 concurrent requests for ONE cold key and reports how many
//    times the database was actually queried.
//      /stampede/memory -> IMemoryCache.GetOrCreateAsync: usually MANY queries
//      /stampede/hybrid -> HybridCache: exactly 1 (single-flight)
// ---------------------------------------------------------------------------
app.MapGet("/stampede/memory", async (IMemoryCache cache, SlowDatabase db) =>
{
    var key = $"stampede:{Guid.NewGuid():N}";              // fresh key = guaranteed cold
    var before = db.QueryCount;

    var tasks = Enumerable.Range(0, 20).Select(_ =>
        cache.GetOrCreateAsync(key, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
            entry.SetSize(1);
            return db.GetProductAsync(1);
        }));
    await Task.WhenAll(tasks);

    var queries = db.QueryCount - before;
    return Results.Ok(new
    {
        strategy = "IMemoryCache.GetOrCreateAsync — NOT a lock",
        concurrentRequests = 20,
        databaseQueries = queries,
        verdict = $"{queries} identical queries hit the DB at once — that's a stampede"
    });
});

app.MapGet("/stampede/hybrid", async (HybridCache cache, SlowDatabase db) =>
{
    var key = $"stampede:{Guid.NewGuid():N}";
    var before = db.QueryCount;

    var tasks = Enumerable.Range(0, 20).Select(_ =>
        cache.GetOrCreateAsync(key,
            async ct => await db.GetProductAsync(1, ct)).AsTask());
    await Task.WhenAll(tasks);

    var queries = db.QueryCount - before;
    return Results.Ok(new
    {
        strategy = "HybridCache — built-in single-flight",
        concurrentRequests = 20,
        databaseQueries = queries,
        verdict = queries == 1
            ? "only ONE loader ran; the other 19 callers reused its result"
            : $"{queries} queries (expected 1)"
    });
});

// ---------------------------------------------------------------------------
// 6. Output caching — the whole HTTP response is the cache entry (15 s TTL)
//    Watch generatedAtUtc: it freezes for 15 seconds, then refreshes.
// ---------------------------------------------------------------------------
app.MapGet("/outputcache/products/{id:int}", async (int id, SlowDatabase db) =>
    {
        var product = await db.GetProductAsync(id);
        return Results.Ok(new
        {
            note = "entire response cached for 15 s — repeat calls skip this handler completely",
            generatedAtUtc = DateTime.UtcNow.ToString("HH:mm:ss.fff"),
            product
        });
    })
    .CacheOutput("Products");

// ---------------------------------------------------------------------------
// Stats — watch the DB counter climb (or not)
// ---------------------------------------------------------------------------
app.MapGet("/stats", (SlowDatabase db) => Results.Ok(new
{
    totalDatabaseQueries = db.QueryCount,
    queryDelayMs = SlowDatabase.QueryDelayMs
}));

app.MapPost("/stats/reset", (SlowDatabase db) =>
{
    db.ResetCounter();
    return Results.Ok(new { message = "DB query counter reset to 0" });
});

app.MapGet("/", () => Results.Text(
    """
    Caching in .NET — live demo (companion to the knowledge-sharing deck)

      GET  /db/products/1               baseline: no cache, always ~500 ms
      GET  /memory/products/1           IMemoryCache        (slide 5)
      GET  /distributed/products/1      IDistributedCache   (slide 6)   requires Redis
      GET  /hybrid/products/1           HybridCache         (slide 7)   requires Redis
      POST /products/1/rename?newName=X delete-on-write invalidation (slide 12)
      GET  /stampede/memory             20 parallel misses -> many DB queries (slide 13)
      GET  /stampede/hybrid             20 parallel misses -> exactly 1 query (slide 13)
      GET  /outputcache/products/1      whole-response caching, 15 s (slide 14)
      GET  /stats                       total DB queries so far
      POST /stats/reset                 reset the counter

    Start Redis first:  docker compose up -d
    """));

app.Run();
