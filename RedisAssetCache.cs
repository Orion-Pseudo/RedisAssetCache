using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using log4net;
using Mono.Addins;
using Nini.Config;
using OpenMetaverse;
using OpenSim.Framework;
using OpenSim.Region.Framework.Interfaces;
using OpenSim.Region.Framework.Scenes;
using OpenSim.Services.Interfaces;
using StackExchange.Redis;

[assembly: Addin("RedisAssetCache", "1.0.0")]
[assembly: AddinDependency("OpenSim.Region.Framework", OpenSim.VersionInfo.VersionNumber)]

namespace RedisAssetCache
{
    [Extension(Path = "/OpenSim/RegionModules", NodeName = "RegionModule", Id = "RedisAssetCache")]
    public class RedisAssetCache : ISharedRegionModule, IAssetCache, IBakedTextureModule
    {
        private static readonly ILog m_log = LogManager.GetLogger(MethodBase.GetCurrentMethod().DeclaringType);

        private static readonly byte[] MagicHeader = Encoding.ASCII.GetBytes("OSRC");
        private static readonly byte[] BakesMagicHeader = Encoding.ASCII.GetBytes("OSRB");
        private const byte FormatVersion = 1;

        private bool m_Enabled;
        private int m_LogLevel = 0;

        // Redis settings
        private string m_ConnectionString = "127.0.0.1:6379,abortConnect=false,connectTimeout=1000,syncTimeout=1000";
        private string m_KeyPrefix = "opensim:asset:";
        private string m_NegKeyPrefix = "opensim:neg:";
        private TimeSpan? m_RedisExpiry = TimeSpan.FromHours(168);
        private TimeSpan? m_RedisTempExpiry = TimeSpan.FromHours(24);
        private int m_MaxAssetSizeBytes = 64 * 1024 * 1024;
        private bool m_ShareNegativeInRedis = true;

        // Redis baked avatar textures (IBakedTextureModule, replaces XBakes)
        private bool m_BakesEnabled = false;
        private string m_BakesKeyPrefix = "opensim:bakes:";
        private TimeSpan? m_BakesExpiry = TimeSpan.FromHours(720);

        // Local L1 memory cache settings
        private bool m_MemoryCacheEnabled = true;
        private TimeSpan m_MemoryCacheTimeout = TimeSpan.FromMinutes(15);
        private int m_MemoryCacheMaxItems = 2048;

        // Negative cache settings
        private bool m_NegativeCacheEnabled = true;
        private TimeSpan m_NegativeCacheTimeout = TimeSpan.FromSeconds(120);
        private bool m_NegativeCacheSliding = false;
        private const int NegativeCacheMaxItems = 8192;

        // Runtime state
        private ConnectionMultiplexer m_Redis;
        private readonly ConcurrentDictionary<string, MemEntry> m_MemoryCache = new ConcurrentDictionary<string, MemEntry>();
        private readonly ConcurrentDictionary<string, DateTime> m_NegativeCache = new ConcurrentDictionary<string, DateTime>();
        private int m_PruneInProgress;
        private int m_NegPruneInProgress;
        private long m_LastErrorLogTicks;

        // Stats
        private long m_L1Hits;
        private long m_L2Hits;
        private long m_Misses;
        private long m_NegativeHits;
        private long m_Writes;
        private long m_RedisErrors;
        private long m_BakesHits;
        private long m_BakesMisses;
        private long m_BakesWrites;

        private sealed class MemEntry
        {
            public AssetBase Asset;
            public DateTime ExpiresUtc;
            public long LastAccessTicks;
        }

        public string Name => "RedisAssetCache";
        public Type ReplaceableInterface => null;

        public void Initialise(IConfigSource source)
        {
            IConfig moduleConfig = source.Configs["Modules"];
            if (moduleConfig == null)
                return;

            string assetCaching = moduleConfig.GetString("AssetCaching", string.Empty);
            if (!string.Equals(assetCaching, Name, StringComparison.OrdinalIgnoreCase))
                return;

            IConfig cacheConfig = source.Configs["AssetCache"];
            if (cacheConfig != null)
            {
                m_ConnectionString = cacheConfig.GetString("RedisConnectionString", m_ConnectionString);
                m_KeyPrefix = cacheConfig.GetString("KeyPrefix", m_KeyPrefix);
                m_NegKeyPrefix = cacheConfig.GetString("NegativeKeyPrefix", m_NegKeyPrefix);
                m_LogLevel = cacheConfig.GetInt("LogLevel", m_LogLevel);
                m_MaxAssetSizeBytes = cacheConfig.GetInt("MaxAssetSizeBytes", m_MaxAssetSizeBytes);
                m_ShareNegativeInRedis = cacheConfig.GetBoolean("ShareNegativeInRedis", m_ShareNegativeInRedis);

                double redisTtlHours = cacheConfig.GetDouble("RedisTTLHours", 168.0);
                m_RedisExpiry = redisTtlHours > 0 ? TimeSpan.FromHours(redisTtlHours) : (TimeSpan?)null;

                double tempTtlHours = cacheConfig.GetDouble("RedisTempTTLHours", 24.0);
                m_RedisTempExpiry = tempTtlHours > 0 ? TimeSpan.FromHours(tempTtlHours) : m_RedisExpiry;

                m_MemoryCacheEnabled = cacheConfig.GetBoolean("MemoryCacheEnabled", m_MemoryCacheEnabled);
                double memTimeoutMinutes = cacheConfig.GetDouble("MemoryCacheTimeoutMinutes", 15.0);
                m_MemoryCacheTimeout = TimeSpan.FromMinutes(Math.Max(0.5, memTimeoutMinutes));
                m_MemoryCacheMaxItems = Math.Max(64, cacheConfig.GetInt("MemoryCacheMaxItems", m_MemoryCacheMaxItems));

                m_NegativeCacheEnabled = cacheConfig.GetBoolean("NegativeCacheEnabled", m_NegativeCacheEnabled);
                int negSeconds = cacheConfig.GetInt("NegativeCacheTimeout", 120);
                m_NegativeCacheTimeout = TimeSpan.FromSeconds(Math.Max(5, negSeconds));
                m_NegativeCacheSliding = cacheConfig.GetBoolean("NegativeCacheSliding", m_NegativeCacheSliding);

                m_BakesEnabled = cacheConfig.GetBoolean("RedisBakesEnabled", m_BakesEnabled);
                m_BakesKeyPrefix = cacheConfig.GetString("BakesKeyPrefix", m_BakesKeyPrefix);
                double bakesTtlHours = cacheConfig.GetDouble("RedisBakesTTLHours", 720.0);
                m_BakesExpiry = bakesTtlHours > 0 ? TimeSpan.FromHours(bakesTtlHours) : (TimeSpan?)null;
            }

            try
            {
                ConfigurationOptions options = ConfigurationOptions.Parse(m_ConnectionString);
                options.AbortOnConnectFail = false;
                if (options.ConnectTimeout == 5000)
                    options.ConnectTimeout = 1000;
                if (options.SyncTimeout == 5000)
                    options.SyncTimeout = 1000;

                m_Redis = ConnectionMultiplexer.Connect(options);
                m_Redis.ConnectionFailed += (_, args) =>
                    LogRedisError($"Connection failed ({args.FailureType}): {args.Exception?.Message}");
                m_Redis.ConnectionRestored += (_, _) =>
                    m_log.Info("[REDIS ASSET CACHE]: Connection to Redis restored.");
            }
            catch (Exception ex)
            {
                m_log.ErrorFormat("[REDIS ASSET CACHE]: Failed to initialize Redis client ({0}). Running in fail-open mode.", ex.Message);
            }

            m_Enabled = true;
            m_log.InfoFormat(
                "[REDIS ASSET CACHE]: Enabled. Connected={0}, L1Memory={1} (max={2}, ttl={3}m), RedisTTL={4}, NegativeCache={5} ({6}s), RedisBakes={7} (ttl={8})",
                m_Redis != null && m_Redis.IsConnected,
                m_MemoryCacheEnabled,
                m_MemoryCacheMaxItems,
                m_MemoryCacheTimeout.TotalMinutes,
                m_RedisExpiry.HasValue ? $"{m_RedisExpiry.Value.TotalHours:F0}h" : "none (LRU)",
                m_NegativeCacheEnabled,
                m_NegativeCacheTimeout.TotalSeconds,
                m_BakesEnabled,
                m_BakesExpiry.HasValue ? $"{m_BakesExpiry.Value.TotalHours:F0}h" : "none (LRU)");
        }

        public void PostInitialise()
        {
            if (!m_Enabled)
                return;

            if (MainConsole.Instance != null)
            {
                MainConsole.Instance.Commands.AddCommand(
                    "Assets", false, "rcache status", "rcache status",
                    "Display RedisAssetCache status and hit-rate statistics.",
                    HandleConsoleStatus);

                MainConsole.Instance.Commands.AddCommand(
                    "Assets", false, "rcache clear", "rcache clear [redis|bakes|all]",
                    "Clear local L1 memory/negative cache ('redis' purges assets/neg, 'bakes' purges baked textures, 'all' purges both).",
                    HandleConsoleClear);
            }
        }

        public void AddRegion(Scene scene)
        {
            if (!m_Enabled)
                return;

            scene.RegisterModuleInterface<IAssetCache>(this);
            if (m_BakesEnabled)
                scene.RegisterModuleInterface<IBakedTextureModule>(this);
        }

        public void RemoveRegion(Scene scene)
        {
            if (!m_Enabled)
                return;

            scene.UnregisterModuleInterface<IAssetCache>(this);
            if (m_BakesEnabled)
                scene.UnregisterModuleInterface<IBakedTextureModule>(this);
        }

        public void RegionLoaded(Scene scene) { }

        public void Close()
        {
            if (!m_Enabled)
                return;

            m_MemoryCache.Clear();
            m_NegativeCache.Clear();

            if (m_Redis != null)
            {
                try
                {
                    m_Redis.Dispose();
                }
                catch { }
                m_Redis = null;
            }
        }

        // ---------------- IAssetCache implementation ----------------

        public void Cache(AssetBase asset, bool replace = false)
        {
            if (!m_Enabled || asset == null || string.IsNullOrEmpty(asset.ID))
                return;

            string id = asset.ID;
            if (string.Equals(id, UUID.ZeroString, StringComparison.Ordinal))
                return;

            // Never cache empty/null-data payloads — prevents transient bad reads from poisoning L1/Redis
            if (asset.Data == null || asset.Data.Length == 0)
                return;

            m_NegativeCache.TryRemove(id, out _);

            if (m_MemoryCacheEnabled)
                SafeStoreInMemory(id, asset);

            IDatabase db = GetDatabase();

            // Always clear any shared negative marker even for local/temporary assets
            if (db != null && m_ShareNegativeInRedis)
            {
                try
                {
                    db.KeyDelete(NegKey(id), CommandFlags.FireAndForget);
                }
                catch { }
            }

            // Store Temporary/Local assets (which include ALL OpenSim baked avatar textures!) in Redis
            // using the shorter RedisTempTTLHours TTL so avatars/bots never turn all-white when L1
            // memory expires (15m) or when viewers connect from another computer with a cold disk cache.
            if (asset.Data.Length > m_MaxAssetSizeBytes)
                return;

            if (db == null)
                return;

            try
            {
                bool isTempOrLocal = asset.Temporary || asset.Local;
                byte[] payload = SerializeAsset(asset);
                TimeSpan? expiry = isTempOrLocal ? (m_RedisTempExpiry ?? m_RedisExpiry) : m_RedisExpiry;
                When when = (replace || isTempOrLocal) ? When.Always : When.NotExists;
                db.StringSet(AssetKey(id), payload, expiry, when);

                Interlocked.Increment(ref m_Writes);
                if (m_LogLevel >= 2)
                    m_log.DebugFormat("[REDIS ASSET CACHE]: Cached {0} ({1} bytes)", id, payload.Length);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref m_RedisErrors);
                LogRedisError($"Cache({id}) failed: {ex.Message}");
            }
        }

        public void CacheNegative(string id)
        {
            if (!m_Enabled || !m_NegativeCacheEnabled || string.IsNullOrEmpty(id))
                return;

            StoreNegativeLocally(id);

            if (m_ShareNegativeInRedis)
            {
                IDatabase db = GetDatabase();
                if (db != null)
                {
                    try
                    {
                        db.StringSet(NegKey(id), "1", m_NegativeCacheTimeout, When.Always, CommandFlags.FireAndForget);
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref m_RedisErrors);
                        LogRedisError($"CacheNegative({id}) failed: {ex.Message}");
                    }
                }
            }
        }

        /// <summary>
        /// OpenSim IAssetCache.Get convention:
        ///   returns false (asset = null) => NEGATIVE cache hit (do not query backend)
        ///   returns true  (asset != null) => POSITIVE cache hit
        ///   returns true  (asset == null) => Cache MISS (caller should fetch from ROBUST)
        /// </summary>
        public bool Get(string id, out AssetBase asset)
        {
            asset = null;
            if (!m_Enabled || string.IsNullOrEmpty(id))
                return true;

            if (string.Equals(id, UUID.ZeroString, StringComparison.Ordinal))
                return false;

            if (IsNegativelyCachedLocally(id))
            {
                Interlocked.Increment(ref m_NegativeHits);
                return false;
            }

            if (m_MemoryCacheEnabled && TryGetFromMemory(id, out asset))
            {
                Interlocked.Increment(ref m_L1Hits);
                return true;
            }

            IDatabase db = GetDatabase();
            if (db != null)
            {
                try
                {
                    RedisValue val;
                    bool negExists = false;

                    if (m_NegativeCacheEnabled && m_ShareNegativeInRedis)
                    {
                        RedisValue[] vals = db.StringGet(new RedisKey[] { AssetKey(id), NegKey(id) });
                        val = vals[0];
                        negExists = vals[1].HasValue;
                    }
                    else
                    {
                        val = db.StringGet(AssetKey(id));
                    }

                    if (val.HasValue)
                    {
                        byte[] raw = (byte[])val;
                        asset = DeserializeAsset(raw);
                        if (asset != null)
                        {
                            Interlocked.Increment(ref m_L2Hits);
                            if (m_LogLevel >= 2)
                                m_log.DebugFormat("[REDIS ASSET CACHE]: L2 hit {0} ({1} bytes)", id, raw.Length);
                        }
                        else
                        {
                            // Self-heal corrupted or 0-byte cached entries so caller re-fetches from ROBUST
                            db.KeyDelete(AssetKey(id), CommandFlags.FireAndForget);
                            LogRedisError($"Get({id}) discarded invalid/empty cached payload; purged key.");
                        }
                    }
                    else if (negExists)
                    {
                        StoreNegativeLocally(id);
                        Interlocked.Increment(ref m_NegativeHits);
                        return false;
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref m_RedisErrors);
                    LogRedisError($"Get({id}) failed: {ex.Message}");
                }

                if (asset != null)
                {
                    if (m_MemoryCacheEnabled)
                        SafeStoreInMemory(id, asset);
                    return true;
                }
            }

            Interlocked.Increment(ref m_Misses);
            return true;
        }

        public AssetBase GetCached(string id)
        {
            Get(id, out AssetBase asset);
            return asset;
        }

        public bool GetFromMemory(string id, out AssetBase asset)
        {
            asset = null;
            if (!m_Enabled || string.IsNullOrEmpty(id))
                return true;

            if (string.Equals(id, UUID.ZeroString, StringComparison.Ordinal))
                return false;

            if (IsNegativelyCachedLocally(id))
            {
                Interlocked.Increment(ref m_NegativeHits);
                return false;
            }

            if (m_MemoryCacheEnabled && TryGetFromMemory(id, out asset))
            {
                Interlocked.Increment(ref m_L1Hits);
                return true;
            }

            return true;
        }

        public bool Check(string id)
        {
            if (!m_Enabled || string.IsNullOrEmpty(id))
                return false;

            if (m_MemoryCacheEnabled && TryGetFromMemory(id, out _))
                return true;

            IDatabase db = GetDatabase();
            if (db == null)
                return false;

            try
            {
                return db.KeyExists(AssetKey(id));
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref m_RedisErrors);
                LogRedisError($"Check({id}) failed: {ex.Message}");
                return false;
            }
        }

        public void Expire(string id)
        {
            if (!m_Enabled || string.IsNullOrEmpty(id))
                return;

            m_MemoryCache.TryRemove(id, out _);
            m_NegativeCache.TryRemove(id, out _);

            IDatabase db = GetDatabase();
            if (db == null)
                return;

            try
            {
                db.KeyDelete(new RedisKey[] { AssetKey(id), NegKey(id) }, CommandFlags.FireAndForget);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref m_RedisErrors);
                LogRedisError($"Expire({id}) failed: {ex.Message}");
            }
        }

        public void Clear()
        {
            m_MemoryCache.Clear();
            m_NegativeCache.Clear();
        }

        // ---------------- IBakedTextureModule implementation (replaces XBakes) ----------------

        public WearableCacheItem[] Get(UUID id)
        {
            if (!m_Enabled || !m_BakesEnabled || id == UUID.Zero)
                return null;

            IDatabase db = GetDatabase();
            if (db == null)
            {
                Interlocked.Increment(ref m_BakesMisses);
                return null;
            }

            try
            {
                RedisValue val = db.StringGet(BakesKey(id));
                if (!val.HasValue)
                {
                    Interlocked.Increment(ref m_BakesMisses);
                    return null;
                }

                byte[] raw = (byte[])val;
                WearableCacheItem[] items = DeserializeBakes(raw);
                if (items == null || items.Length == 0)
                {
                    db.KeyDelete(BakesKey(id), CommandFlags.FireAndForget);
                    Interlocked.Increment(ref m_BakesMisses);
                    return null;
                }

                Interlocked.Increment(ref m_BakesHits);
                if (m_LogLevel >= 1)
                    m_log.InfoFormat("[REDIS BAKES]: Read {0} baked textures for {1} ({2} bytes)", items.Length, id, raw.Length);
                return items;
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref m_RedisErrors);
                Interlocked.Increment(ref m_BakesMisses);
                LogRedisError($"Bakes Get({id}) failed: {ex.Message}");
                return null;
            }
        }

        public void Store(UUID id)
        {
            // No-op in OpenSim (matches XBakesModule)
        }

        public void UpdateMeshAvatar(UUID id)
        {
            // No-op in OpenSim (matches XBakesModule)
        }

        public void Store(UUID id, WearableCacheItem[] data)
        {
            if (!m_Enabled || !m_BakesEnabled || id == UUID.Zero || data == null || data.Length == 0)
                return;

            byte[] payload;
            int validCount;
            try
            {
                payload = SerializeBakes(data, out validCount);
            }
            catch (Exception ex)
            {
                LogRedisError($"Bakes Serialize({id}) failed: {ex.Message}");
                return;
            }

            if (validCount == 0 || payload == null || payload.Length == 0)
                return;

            // Write asynchronously off the appearance thread (matches XBakesModule FireAndForget)
            ThreadPool.QueueUserWorkItem(_ =>
            {
                IDatabase db = GetDatabase();
                if (db == null)
                    return;

                try
                {
                    db.StringSet(BakesKey(id), payload, m_BakesExpiry, When.Always);
                    Interlocked.Increment(ref m_BakesWrites);
                    if (m_LogLevel >= 1)
                        m_log.InfoFormat("[REDIS BAKES]: Stored {0} baked textures for {1} ({2} bytes)", validCount, id, payload.Length);
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref m_RedisErrors);
                    LogRedisError($"Bakes Store({id}) failed: {ex.Message}");
                }
            });
        }

        // ---------------- Internal helpers ----------------

        private string AssetKey(string id) => m_KeyPrefix + id;
        private string NegKey(string id) => m_NegKeyPrefix + id;
        private string BakesKey(UUID id) => m_BakesKeyPrefix + id.ToString();

        private IDatabase GetDatabase()
        {
            ConnectionMultiplexer mux = m_Redis;
            if (mux == null || !mux.IsConnected)
                return null;
            return mux.GetDatabase();
        }

        private bool IsNegativelyCachedLocally(string id)
        {
            if (!m_NegativeCacheEnabled)
                return false;

            if (!m_NegativeCache.TryGetValue(id, out DateTime expiresUtc))
                return false;

            DateTime now = DateTime.UtcNow;
            if (now <= expiresUtc)
            {
                if (m_NegativeCacheSliding)
                    m_NegativeCache[id] = now.Add(m_NegativeCacheTimeout);
                return true;
            }

            m_NegativeCache.TryRemove(id, out _);
            return false;
        }

        private bool TryGetFromMemory(string id, out AssetBase asset)
        {
            asset = null;
            if (!m_MemoryCache.TryGetValue(id, out MemEntry entry))
                return false;

            DateTime now = DateTime.UtcNow;
            if (now > entry.ExpiresUtc)
            {
                m_MemoryCache.TryRemove(id, out _);
                return false;
            }

            entry.LastAccessTicks = now.Ticks;
            asset = entry.Asset;
            return asset != null;
        }

        private void SafeStoreInMemory(string id, AssetBase asset)
        {
            try
            {
                StoreInMemory(id, asset);
            }
            catch (Exception ex)
            {
                LogRedisError($"L1 memory cache update failed for {id}: {ex.Message}");
            }
        }

        private void StoreInMemory(string id, AssetBase asset)
        {
            DateTime now = DateTime.UtcNow;
            m_MemoryCache[id] = new MemEntry
            {
                Asset = asset,
                ExpiresUtc = now.Add(m_MemoryCacheTimeout),
                LastAccessTicks = now.Ticks
            };

            if (m_MemoryCache.Count > m_MemoryCacheMaxItems)
                PruneMemoryCache();
        }

        private void StoreNegativeLocally(string id)
        {
            m_NegativeCache[id] = DateTime.UtcNow.Add(m_NegativeCacheTimeout);
            if (m_NegativeCache.Count > NegativeCacheMaxItems)
                PruneNegativeCache();
        }

        private void PruneNegativeCache()
        {
            if (Interlocked.CompareExchange(ref m_NegPruneInProgress, 1, 0) != 0)
                return;

            try
            {
                DateTime now = DateTime.UtcNow;
                var snapshot = m_NegativeCache.ToArray();
                int activeCount = 0;

                foreach (var kv in snapshot)
                {
                    if (now > kv.Value)
                        m_NegativeCache.TryRemove(kv.Key, out _);
                    else
                        activeCount++;
                }

                int excess = activeCount - (int)(NegativeCacheMaxItems * 0.75);
                if (excess > 0)
                {
                    var soonest = snapshot
                        .Where(kv => now <= kv.Value)
                        .OrderBy(kv => kv.Value)
                        .Take(excess)
                        .Select(kv => kv.Key);

                    foreach (string key in soonest)
                        m_NegativeCache.TryRemove(key, out _);
                }
            }
            finally
            {
                Interlocked.Exchange(ref m_NegPruneInProgress, 0);
            }
        }

        private void PruneMemoryCache()
        {
            if (Interlocked.CompareExchange(ref m_PruneInProgress, 1, 0) != 0)
                return;

            try
            {
                DateTime now = DateTime.UtcNow;
                var snapshot = m_MemoryCache.ToArray();
                int activeCount = 0;

                foreach (var kv in snapshot)
                {
                    if (now > kv.Value.ExpiresUtc)
                        m_MemoryCache.TryRemove(kv.Key, out _);
                    else
                        activeCount++;
                }

                int excess = activeCount - (int)(m_MemoryCacheMaxItems * 0.75);
                if (excess > 0)
                {
                    var oldest = snapshot
                        .Where(kv => now <= kv.Value.ExpiresUtc)
                        .OrderBy(kv => kv.Value.LastAccessTicks)
                        .Take(excess)
                        .Select(kv => kv.Key);

                    foreach (string key in oldest)
                        m_MemoryCache.TryRemove(key, out _);
                }
            }
            finally
            {
                Interlocked.Exchange(ref m_PruneInProgress, 0);
            }
        }

        private void LogRedisError(string message)
        {
            long now = DateTime.UtcNow.Ticks;
            long prev = Interlocked.Read(ref m_LastErrorLogTicks);
            if (m_LogLevel >= 2 || now - prev > TimeSpan.FromSeconds(30).Ticks)
            {
                if (Interlocked.CompareExchange(ref m_LastErrorLogTicks, now, prev) == prev || m_LogLevel >= 2)
                    m_log.WarnFormat("[REDIS ASSET CACHE]: {0}", message);
            }
        }

        // ---------------- Compact binary serialization ----------------

        private static byte[] SerializeAsset(AssetBase asset)
        {
            byte[] data = asset.Data ?? Array.Empty<byte>();
            using var ms = new MemoryStream(data.Length + 192);
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            bw.Write(MagicHeader);
            bw.Write(FormatVersion);
            bw.Write(asset.FullID.Guid.ToByteArray());
            bw.Write(asset.ID ?? string.Empty);
            bw.Write(asset.Name ?? string.Empty);
            bw.Write(asset.Description ?? string.Empty);
            bw.Write(asset.Type);
            bw.Write(asset.Metadata?.CreatorID ?? string.Empty);
            bw.Write(asset.Metadata?.ContentType ?? string.Empty);
            bw.Write((asset.Metadata?.CreationDate ?? DateTime.UtcNow).ToBinary());
            bw.Write((int)asset.Flags);
            bw.Write(asset.Local);
            bw.Write(asset.Temporary);
            bw.Write(data.Length);
            if (data.Length > 0)
                bw.Write(data);

            bw.Flush();
            return ms.ToArray();
        }

        private static AssetBase DeserializeAsset(byte[] raw)
        {
            if (raw == null || raw.Length < 25)
                return null;

            using var ms = new MemoryStream(raw, writable: false);
            using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            byte[] magic = br.ReadBytes(4);
            if (magic.Length != 4 ||
                magic[0] != MagicHeader[0] || magic[1] != MagicHeader[1] ||
                magic[2] != MagicHeader[2] || magic[3] != MagicHeader[3])
                return null;

            byte version = br.ReadByte();
            if (version != FormatVersion)
                return null;

            byte[] guidBytes = br.ReadBytes(16);
            UUID fullId = new UUID(new Guid(guidBytes));
            string id = br.ReadString();
            string name = br.ReadString();
            string description = br.ReadString();
            sbyte type = br.ReadSByte();
            string creatorId = br.ReadString();
            string contentType = br.ReadString();
            long creationBinary = br.ReadInt64();
            AssetFlags flags = (AssetFlags)br.ReadInt32();
            bool local = br.ReadBoolean();
            bool temporary = br.ReadBoolean();
            int dataLen = br.ReadInt32();
            if (dataLen <= 0 || dataLen > raw.Length)
                return null;

            byte[] data = br.ReadBytes(dataLen);
            if (data.Length != dataLen)
                return null;

            var asset = new AssetBase(fullId, name, type, creatorId)
            {
                Description = description,
                Flags = flags,
                Local = local,
                Temporary = temporary,
                Data = data
            };

            if (!string.IsNullOrEmpty(id))
                asset.ID = id;
            if (!string.IsNullOrEmpty(contentType))
                asset.Metadata.ContentType = contentType;
            // Re-apply Type after ContentType because AssetMetadata.set_ContentType maps shared MIME types back to a single AssetType
            asset.Type = type;
            asset.Metadata.CreationDate = DateTime.FromBinary(creationBinary);

            return asset;
        }

        private static byte[] SerializeBakes(WearableCacheItem[] items, out int validCount)
        {
            validCount = 0;
            var encoded = new System.Collections.Generic.List<(WearableCacheItem Item, byte[] AssetBytes)>(items.Length);

            foreach (var item in items)
            {
                if (item == null || item.TextureAsset == null || item.TextureAsset.Data == null || item.TextureAsset.Data.Length == 0)
                    continue;

                byte[] assetBytes = SerializeAsset(item.TextureAsset);
                encoded.Add((item, assetBytes));
            }

            validCount = encoded.Count;
            if (validCount == 0)
                return Array.Empty<byte>();

            int approxSize = 16;
            foreach (var entry in encoded)
                approxSize += 40 + entry.AssetBytes.Length;

            using var ms = new MemoryStream(approxSize);
            using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            bw.Write(BakesMagicHeader);
            bw.Write(FormatVersion);
            bw.Write(validCount);

            foreach (var entry in encoded)
            {
                bw.Write(entry.Item.TextureIndex);
                bw.Write(entry.Item.CacheId.Guid.ToByteArray());
                UUID texId = entry.Item.TextureID != UUID.Zero ? entry.Item.TextureID : entry.Item.TextureAsset.FullID;
                bw.Write(texId.Guid.ToByteArray());
                bw.Write(entry.AssetBytes.Length);
                bw.Write(entry.AssetBytes);
            }

            bw.Flush();
            return ms.ToArray();
        }

        private static WearableCacheItem[] DeserializeBakes(byte[] raw)
        {
            if (raw == null || raw.Length < 9)
                return null;

            using var ms = new MemoryStream(raw, writable: false);
            using var br = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            byte[] magic = br.ReadBytes(4);
            if (magic.Length != 4 ||
                magic[0] != BakesMagicHeader[0] || magic[1] != BakesMagicHeader[1] ||
                magic[2] != BakesMagicHeader[2] || magic[3] != BakesMagicHeader[3])
                return null;

            byte version = br.ReadByte();
            if (version != FormatVersion)
                return null;

            int count = br.ReadInt32();
            if (count <= 0 || count > 64)
                return null;

            var list = new System.Collections.Generic.List<WearableCacheItem>(count);
            for (int i = 0; i < count; i++)
            {
                uint texIndex = br.ReadUInt32();
                byte[] cacheGuid = br.ReadBytes(16);
                byte[] texGuid = br.ReadBytes(16);
                if (cacheGuid.Length != 16 || texGuid.Length != 16)
                    return null;

                int assetLen = br.ReadInt32();
                if (assetLen <= 0 || assetLen > raw.Length)
                    return null;

                byte[] assetBytes = br.ReadBytes(assetLen);
                if (assetBytes.Length != assetLen)
                    return null;

                AssetBase asset = DeserializeAsset(assetBytes);
                if (asset == null)
                    continue;

                UUID texId = new UUID(new Guid(texGuid));
                list.Add(new WearableCacheItem
                {
                    TextureIndex = texIndex,
                    CacheId = new UUID(new Guid(cacheGuid)),
                    TextureID = texId != UUID.Zero ? texId : asset.FullID,
                    TextureAsset = asset
                });
            }

            return list.Count > 0 ? list.ToArray() : null;
        }

        // ---------------- Console commands ----------------

        private void HandleConsoleStatus(string module, string[] args)
        {
            long l1 = Interlocked.Read(ref m_L1Hits);
            long l2 = Interlocked.Read(ref m_L2Hits);
            long neg = Interlocked.Read(ref m_NegativeHits);
            long miss = Interlocked.Read(ref m_Misses);
            long writes = Interlocked.Read(ref m_Writes);
            long errors = Interlocked.Read(ref m_RedisErrors);
            long total = l1 + l2 + neg + miss;
            double hitPct = total > 0 ? ((l1 + l2 + neg) * 100.0 / total) : 0.0;

            m_log.InfoFormat("[REDIS ASSET CACHE] Status:");
            m_log.InfoFormat("  Redis Connected : {0}", m_Redis != null && m_Redis.IsConnected);
            m_log.InfoFormat("  L1 Memory Items : {0} / {1} (Enabled={2})", m_MemoryCache.Count, m_MemoryCacheMaxItems, m_MemoryCacheEnabled);
            m_log.InfoFormat("  Local Neg Items : {0}", m_NegativeCache.Count);
            m_log.InfoFormat("  Hit Rate        : {0:F1}% ({1} L1, {2} L2 Redis, {3} Neg, {4} Miss)", hitPct, l1, l2, neg, miss);
            m_log.InfoFormat("  Redis Writes    : {0} | Redis Errors: {1}", writes, errors);
            if (m_BakesEnabled)
            {
                long bh = Interlocked.Read(ref m_BakesHits);
                long bm = Interlocked.Read(ref m_BakesMisses);
                long bw = Interlocked.Read(ref m_BakesWrites);
                m_log.InfoFormat("  Redis Bakes     : Enabled ({0} hits, {1} misses, {2} stores)", bh, bm, bw);
            }
            else
            {
                m_log.InfoFormat("  Redis Bakes     : Disabled");
            }
        }

        private void HandleConsoleClear(string module, string[] args)
        {
            Clear();
            m_log.Info("[REDIS ASSET CACHE]: Cleared local L1 memory and negative caches.");

            string scope = args.Length >= 3 ? args[2] : string.Empty;
            bool clearAssets = string.Equals(scope, "redis", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase);
            bool clearBakes = string.Equals(scope, "bakes", StringComparison.OrdinalIgnoreCase)
                           || string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase);

            if (clearAssets || clearBakes)
            {
                if (m_Redis == null || !m_Redis.IsConnected)
                {
                    m_log.Warn("[REDIS ASSET CACHE]: Cannot clear Redis — not connected.");
                    return;
                }

                try
                {
                    long deleted = 0;
                    IDatabase db = m_Redis.GetDatabase();
                    var prefixes = new System.Collections.Generic.List<string>();
                    if (clearAssets)
                    {
                        prefixes.Add(m_KeyPrefix);
                        prefixes.Add(m_NegKeyPrefix);
                    }
                    if (clearBakes)
                        prefixes.Add(m_BakesKeyPrefix);

                    const int batchSize = 250;
                    var batch = new List<RedisKey>(batchSize);

                    foreach (var endpoint in m_Redis.GetEndPoints())
                    {
                        IServer server = m_Redis.GetServer(endpoint);
                        if (server.IsReplica)
                            continue;

                        foreach (string prefix in prefixes)
                        {
                            foreach (RedisKey key in server.Keys(pattern: prefix + "*", pageSize: 500))
                            {
                                batch.Add(key);
                                deleted++;
                                if (batch.Count >= batchSize)
                                {
                                    db.KeyDelete(batch.ToArray(), CommandFlags.FireAndForget);
                                    batch.Clear();
                                }
                            }
                        }
                    }

                    if (batch.Count > 0)
                        db.KeyDelete(batch.ToArray(), CommandFlags.FireAndForget);

                    m_log.InfoFormat("[REDIS ASSET CACHE]: Queued deletion of {0} keys from Redis ({1}).", deleted, scope);
                }
                catch (Exception ex)
                {
                    m_log.ErrorFormat("[REDIS ASSET CACHE]: Error clearing Redis keys: {0}", ex.Message);
                }
            }
        }
    }
}
