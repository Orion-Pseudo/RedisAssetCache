# Changelog

All notable changes to **RedisAssetCache** are documented in this file.

## [1.0.0] - 2026-12-30

Initial public MIT-licensed release of **RedisAssetCache** for OpenSimulator 0.9.3+ (.NET 8).

### Features
- **Two-Tier L1 + L2 Caching (`IAssetCache`):** Bounded local L1 memory cache (LRU eviction + TTL) backed by a shared L2 Redis cache across simulator instances via `StackExchange.Redis 2.8.16`, with a dedicated `RedisTempTTLHours` (default `24 h`) TTL for temporary/local assets (including baked avatar textures) so avatars and bots never turn all-white after L1 eviction or on fresh viewer caches.
- **Optional Redis Baked Textures (`IBakedTextureModule`):** Drop-in replacement for ROBUST `XBakes` storing avatar `WearableCacheItem[]` arrays in Redis via background ThreadPool writes.
- **Shared Negative Caching:** Bounded local negative cache (max 8,192 entries with automatic pruning) plus optional Redis-shared negative markers to protect ROBUST from repeated missing-UUID lookups.
- **Compact Binary Serialization & Self-Healing:** Fast magic-header binary encoding preserving full `AssetBase` metadata and exact `AssetType` across shared MIME types; refuses empty payloads and automatically purges corrupt cached entries on read.
- **Fail-Open Resilience:** `abortConnect=false` with 1 s connect/sync timeouts, rate-limited error logging, graceful fallback to ROBUST during Redis outages, and automatic reconnect.
- **Console Management:** `rcache status` telemetry and `rcache clear [redis|bakes|all]` with batched 250-key Redis deletion.
- **Cross-Platform Packaging:** Linux/macOS (`build.sh`) and Windows (`build.ps1`) build & release packaging scripts.
