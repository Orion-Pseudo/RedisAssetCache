# RedisAssetCache QA Regression Checklist

Run through this checklist before tagging a release or rolling out to production OpenSimulator regions.

## 1. Startup & Configuration
- [X] **Clean Module Load:** Start OpenSimulator with `AssetCaching = "RedisAssetCache"` under `[Modules]` — verify `[REDIS ASSET CACHE]: Enabled. Connected=True` appears in the console/log with zero assembly-load or Mono.Addins errors.
- [X] **Config Parameters Respected:** Confirm `rcache status` reflects your configured `MemoryCacheMaxItems`, `MemoryCacheEnabled`, `RedisBakesEnabled`, and `Connected: True`.
- [X] **No Password Leakage:** Check `OpenSim.log` to confirm `RedisConnectionString` / Redis passwords are never written to logs.

## 2. L1 Local Memory & L2 Shared Redis Caching
- [X] **Initial Populate & L1 Hits:** Teleport into a textured/mesh region, run `rcache status` — confirm `Redis Writes > 0`, `L1 Memory Items > 0`, and `Redis Errors: 0`.
- [X] **L2 Shared Redis Hits Across Simulators:** Clear L1 (`rcache clear`) on Sim A — or teleport to a second simulator (Sim B) pointing at the same Redis server — and rez/load a shared mesh or texture; verify `L2 Redis` hits increment on Sim B without querying ROBUST.
- [X] **L1 Eviction Cap:** On a busy region exceeding `MemoryCacheMaxItems`, verify `L1 Memory Items` stays bounded near the configured cap (pruning cleanly to ~75% without stalling simulator threads).

## 3. Asset Serialization & Type Fidelity
- [X] **Mixed Asset Types:** Verify textures, meshes, sculpts, animations, sounds, scripts, and notecards all load cleanly from L2 Redis (after `rcache clear` so they deserialize from Redis binary format, not L1 memory).
- [X] **Shared MIME Type Preservation:** Confirm assets sharing MIME types (e.g., meshes/textures/scripts) preserve their exact `AssetType` after deserialization from Redis.
- [X] **Upload & Edit Invalidation (`replace = true` / `Expire`):** Upload a new texture/sound and edit/save an existing notecard or script — confirm the updated version loads immediately with no stale cached data.
- [X] **Temporary / Local Baked Textures (No All-White Avatars):** Run `rcache clear` (clearing local L1 memory only) and log in from a second PC or cleared viewer cache — verify existing avatars and bots still fetch their `Temporary`/`Local` baked textures cleanly from L2 Redis instead of rendering all-white.
- [X] **Large Asset Cap (`MaxAssetSizeBytes`):** Confirm assets larger than `MaxAssetSizeBytes` bypass Redis cleanly without errors.

## 4. Negative Caching & Self-Healing
- [X] **Negative Cache Hit:** Requesting a known-missing UUID increments `Neg` hits on subsequent lookups instead of repeatedly hammering ROBUST.
- [X] **Shared Negative Invalidation:** When a valid asset is cached (`Cache()`), confirm any matching local and Redis negative marker (`opensim:neg:<uuid>`) is cleared immediately.
- [X] **Corrupt / Empty Payload Self-Healing:** Confirm empty/null-data assets are never written to L1 or Redis, and any corrupted Redis value (test with `redis-cli SET opensim:asset:<uuid> "corrupt"`) is automatically purged and re-fetched from ROBUST on read.

## 5. Redis Baked Avatar Textures (`RedisBakesEnabled = true`)
- [X] **Initial Bake Store:** Log in or edit avatar appearance (BOM layer / clothing / skin) — confirm `rcache status` shows `Redis Bakes: Enabled` with `stores` incrementing and avatar renders cleanly (no gray/cloud avatar).
- [X] **Cross-Region & Relog Bake Hits:** Teleport to another simulator sharing Redis (or relog) — verify `Redis Bakes` `hits` increment and avatar appearance loads immediately without re-baking.
- [X] **Clear Bakes:** Run `rcache clear bakes`, edit appearance or relog — verify bakes re-store cleanly with zero errors.

## 6. Fail-Open Resilience & Reconnect
- [X] **Redis Down at Startup:** Start a test simulator pointing at an unreachable Redis host/port (`abortConnect=false`) — verify OpenSimulator still boots normally, falls back to ROBUST, and logs rate-limited warnings (at most once per 30 s at `LogLevel = 0`).
- [X] **Redis Restart Mid-Session:** Stop and restart the Redis service while a simulator is live with an avatar logged in — verify the region never freezes or crashes, continues serving assets from L1/ROBUST, and logs `[REDIS ASSET CACHE]: Connection to Redis restored.` once Redis returns.

## 7. Console Commands & Redis Server Health
- [X] **`rcache status`:** Prints accurate hit-rate percentage, L1/L2/Neg/Miss counts, writes, errors, and Redis Bakes counters.
- [X] **`rcache clear` (L1 only):** Clears local L1 memory and negative caches without touching Redis keys.
- [X] **`rcache clear redis` / `rcache clear bakes` / `rcache clear all`:** Batched key deletion (`SCAN` + `DEL`) completes quickly without blocking simulator ticks and reports queued deletion count.
- [X] **Redis Memory Policy:** Verify your Redis server has `maxmemory` and `maxmemory-policy allkeys-lru` configured so Redis never OOMs under long-term grid growth.
