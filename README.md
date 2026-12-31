# RedisAssetCache

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-purple.svg)](https://dotnet.microsoft.com/)
[![OpenSimulator 0.9.3+](https://img.shields.io/badge/OpenSimulator-0.9.3%2B-green.svg)](http://opensimulator.org/)

**RedisAssetCache** is a standalone, MIT-licensed shared **L1 memory + L2 Redis asset cache** (and optional **Redis Baked Texture module**) for **OpenSimulator 0.9.3+**.

Replace slow disk-based `FlotsamAssetCache` folders and ROBUST `XBakes` bottlenecks across multi-VM grids with a single shared in-memory Redis cluster — with zero custom OpenSimulator core patches and automatic fail-open resilience.

---

## Why RedisAssetCache?

- **Two-Tier L1 + L2 Architecture:** Hot textures and meshes serve in **0 ms** from each simulator's bounded local L1 memory cache, while L2 Redis shares cached assets instantly across every simulator VM on your grid (dramatically cutting ROBUST asset server load and region boot/rez times).
- **Optional Redis Bakes (`IBakedTextureModule`):** Replaces ROBUST `XBakes` by storing baked avatar textures (`WearableCacheItem[]`) directly in Redis using asynchronous background writes — speeding up logins, teleports, and BOM appearance loading.
- **Shared Negative Caching:** Prevents missing/deleted Hypergrid UUIDs from repeatedly hammering ROBUST, with automatic bounded local pruning and immediate invalidation when assets are uploaded or updated.
- **Compact Binary Serialization:** Stores full `AssetBase` metadata and payloads with a lightweight magic-header binary format (preserving exact `AssetType` even across shared MIME types) and automatic self-healing if a corrupt or empty entry is ever encountered.
- **Fail-Open Resilience:** Built on `StackExchange.Redis` with `abortConnect=false` and short timeouts — if Redis restarts or goes unreachable, simulators never hang or crash, fall back cleanly to L1 + ROBUST with rate-limited warning logs, and auto-reconnect when Redis returns.
- **Zero Disk Churn:** Eliminates millions of tiny `FlotsamAssetCache` files and filesystem inode exhaustion on simulator VMs.

---

## Deployment Topologies & Use Cases

| Topology | How to Deploy | Best For |
|---|---|---|
| **Standalone / Single-Host Multi-Instance** | Run Redis locally (`127.0.0.1:6379`) alongside one or more `OpenSim.dll` processes on the same machine. | Replacing disk-heavy `FlotsamAssetCache` folders, sharing RAM cache across multiple region instances, and preserving warm cache across simulator restarts. |
| **Multi-VM / Multi-Server Closed Grid** *(Proxmox, KVM, LAN cluster)* | Run one central Redis VM/container on your private LAN alongside ROBUST; point every simulator VM at it with `MemoryCacheEnabled = true` and `RedisBakesEnabled = true`. | Maximizing cross-VM cache hit rates, slashing ROBUST asset/XBakes HTTP load, and speeding up region boots, teleports, and mesh rezzing. |
| **Multi-Datacenter Trusted Grid** | Connect remote simulator hosts to Redis over a private tunnel (**WireGuard / Tailscale**) or Redis TLS (`ssl=true`) with strong auth; increase `MemoryCacheMaxItems` (`4096+`) so hot assets serve locally from L1. | Geographically distributed trusted hosts that still want shared L2 caching without exposing Redis to the public internet. |
| **Open / Distributed Grid** *(OSGrid-style third-party regions)* | Keep Redis **private to each region operator's own cluster** (do not expose a central grid Redis port to untrusted public hosts). Operators hosting multiple regions on an open grid run their own local/LAN Redis instance to share downloads across their sims. | Third-party region hosts who want faster rezzing, lower WAN bandwidth usage, and zero `FlotsamAssetCache` disk churn without any security risk to the central grid. |

> **Security Note:** Never expose Redis port `6379` directly to the public internet. Bind Redis to `127.0.0.1` or a private LAN/VPN interface, require a strong `requirepass` (or Redis 6+ ACL user), and use TLS (`ssl=true`) if crossing untrusted networks.

---

## Requirements

- **OpenSimulator 0.9.3+** running on **.NET 8**
- **Redis 6+** (or Valkey / Dragonfly / KeyDB — any Redis-compatible server)

### Recommended Redis Server Configuration (`redis.conf`)

Configure a memory ceiling with LRU eviction so Redis automatically keeps your hottest grid assets in RAM without ever running out of memory:

```conf
maxmemory 2gb
maxmemory-policy allkeys-lru
save ""
appendonly no
```

*(Adjust `maxmemory` to fit your grid size; disabling RDB/AOF persistence is recommended for pure cache workloads.)*

---

## Installation (Prebuilt Release)

1. Download `RedisAssetCache-v1.0.0.tar.gz` (Linux/macOS) or `RedisAssetCache-v1.0.0.zip` (Windows) from the **GitHub Releases** page and extract it.
2. Copy the DLLs from `bin/` into your OpenSimulator `bin/` directory:
   - `RedisAssetCache.dll`
   - `StackExchange.Redis.dll`
   - `Pipelines.Sockets.Unofficial.dll`
   - `System.IO.Pipelines.dll`
   - `Microsoft.Extensions.Logging.Abstractions.dll`
3. Update `OpenSim.ini` (or include [RedisCache.ini.example](RedisCache.ini.example) from `config-include/`):

```ini
[Modules]
    AssetCaching = "RedisAssetCache"

[AssetCache]
    RedisConnectionString = "127.0.0.1:6379,password=YOUR_REDIS_PASSWORD,abortConnect=false,connectTimeout=1000,syncTimeout=1000"
    KeyPrefix = "opensim:asset:"
    NegativeKeyPrefix = "opensim:neg:"
    RedisTTLHours = 168
    RedisTempTTLHours = 24
    MemoryCacheEnabled = true
    MemoryCacheTimeoutMinutes = 15
    MemoryCacheMaxItems = 2048
    NegativeCacheEnabled = true
    NegativeCacheTimeout = 120
    ShareNegativeInRedis = true

    ; Optional: replace ROBUST XBakes with Redis (comment out [XBakes] URL when enabled)
    RedisBakesEnabled = false
    BakesKeyPrefix = "opensim:bakes:"
    RedisBakesTTLHours = 720
```

4. Restart OpenSimulator and verify `[REDIS ASSET CACHE]: Enabled. Connected=True` appears in the console.

---

## Building from Source

Requires the **.NET 8 SDK** (`dotnet --version` ≥ 8.0).

Point `OPENSIM_LIB_DIR` at an existing OpenSimulator 0.9.3+ `bin/` folder (or copy the 8 reference DLLs listed in [refs/README.md](refs/README.md) into `refs/`):

**Linux / macOS:**
```bash
chmod +x build.sh
OPENSIM_LIB_DIR=/path/to/opensim/bin ./build.sh

# Or build + package release archives (.tar.gz and .zip):
OPENSIM_LIB_DIR=/path/to/opensim/bin ./build.sh --package
```

**Windows (PowerShell):**
```powershell
.\build.ps1 -OpenSimLibDir "C:\path\to\opensim\bin"

# Or build + package release archive (.zip):
.\build.ps1 -OpenSimLibDir "C:\path\to\opensim\bin" -Package
```

Ready-to-deploy DLLs are staged in `dist/`.

---

## Console Commands

| Command | Description |
|---|---|
| `rcache status` | Displays Redis connection status, L1/negative entry counts, hit-rate breakdown (`L1`, `L2 Redis`, `Neg`, `Miss`), writes, errors, and Redis Bakes stats. |
| `rcache clear` | Clears local L1 memory and local negative caches on this simulator (leaves Redis intact). |
| `rcache clear redis` | Clears local caches and purges all asset & negative keys (`KeyPrefix*`, `NegativeKeyPrefix*`) from Redis in batched deletes. |
| `rcache clear bakes` | Clears local caches and purges all baked avatar texture keys (`BakesKeyPrefix*`) from Redis. |
| `rcache clear all` | Clears local caches and purges both asset/negative and baked texture keys from Redis. |

---

## Testing & QA

See [QA_CHECKLIST.md](QA_CHECKLIST.md) for the full release regression checklist covering L1/L2 sharing, serialization fidelity, negative caching, Redis Bakes, fail-open resilience, and console commands.

---

## License

MIT License — see [LICENSE](LICENSE).

RedisAssetCache is an independent community project and is not affiliated with or endorsed by the OpenSimulator project or Redis Ltd.
