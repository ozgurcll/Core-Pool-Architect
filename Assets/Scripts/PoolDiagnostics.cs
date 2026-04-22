using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResourceSystem.Diagnostics
{
    /// <summary>
    /// Tüm aktif pool'ların istatistiklerini merkezileştiren singleton diagnostics kaydı.
    ///
    /// GenericObjectPool otomatik olarak kayıt/silme yapar.
    /// Editor window ve runtime overlay bu sınıfı kullanır.
    /// </summary>
    public static class PoolDiagnostics
    {
        // ── Registry ─────────────────────────────────────────────────
        private static readonly Dictionary<string, Func<Core.PoolStats>> _statsProviders = new();
        private static readonly object _lock = new();

        // ── Events ───────────────────────────────────────────────────
        public static event Action<string>             OnPoolRegistered;
        public static event Action<string>             OnPoolUnregistered;
        public static event Action<Core.PoolStats>     OnStatsSnapshot;

        // ── Properties ───────────────────────────────────────────────
        public static int RegisteredPoolCount
        {
            get { lock (_lock) return _statsProviders.Count; }
        }

        // ─────────────────────────────────────────────────────────────
        //  REGISTRATION (GenericObjectPool çağırır)
        // ─────────────────────────────────────────────────────────────

        public static void Register<T>(Core.GenericObjectPool<T> pool)
            where T : Component, Core.IPoolable
        {
            lock (_lock)
            {
                _statsProviders[pool.PoolId] = pool.GetStats;
                OnPoolRegistered?.Invoke(pool.PoolId);
            }
        }

        public static void Unregister(string poolId)
        {
            lock (_lock)
            {
                _statsProviders.Remove(poolId);
                OnPoolUnregistered?.Invoke(poolId);
            }
        }

        // ─────────────────────────────────────────────────────────────
        //  QUERY
        // ─────────────────────────────────────────────────────────────

        /// <summary>Belirli bir pool'un istatistiklerini anlık olarak döndürür.</summary>
        public static Core.PoolStats? GetStats(string poolId)
        {
            lock (_lock)
            {
                return _statsProviders.TryGetValue(poolId, out var fn) ? fn() : null;
            }
        }

        /// <summary>Tüm kayıtlı pool'ların istatistiklerini döndürür.</summary>
        public static List<Core.PoolStats> GetAllStats()
        {
            lock (_lock)
            {
                var list = new List<Core.PoolStats>(_statsProviders.Count);
                foreach (var fn in _statsProviders.Values)
                    list.Add(fn());
                return list;
            }
        }

        /// <summary>Tüm pool'lar toplamındaki aktif obje sayısını döndürür.</summary>
        public static int GetTotalInUse()
        {
            lock (_lock)
                return _statsProviders.Values.Sum(fn => fn().InUse);
        }

        /// <summary>Kullanım oranı eşiğini aşan pool'ları döndürür (fill ratio > threshold).</summary>
        public static List<Core.PoolStats> GetOverutilized(float threshold = 0.9f)
        {
            lock (_lock)
                return _statsProviders.Values
                    .Select(fn => fn())
                    .Where(s => s.FillRatio >= threshold)
                    .ToList();
        }

        /// <summary>Hiç kullanılmamış (InUse = 0, TotalSpawned = 0) pool'ları döndürür.</summary>
        public static List<Core.PoolStats> GetUnusedPools()
        {
            lock (_lock)
                return _statsProviders.Values
                    .Select(fn => fn())
                    .Where(s => s.TotalSpawned == 0)
                    .ToList();
        }

        // ─────────────────────────────────────────────────────────────
        //  SNAPSHOT
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Tüm pool'ların anlık görüntüsünü alır ve event fırlatır.
        /// Periyodik olarak çağrılabilir (örn. saniyede bir).
        /// </summary>
        public static GlobalPoolSnapshot TakeSnapshot()
        {
            var stats    = GetAllStats();
            var snapshot = new GlobalPoolSnapshot(stats, Time.realtimeSinceStartup);

            foreach (var s in stats)
                OnStatsSnapshot?.Invoke(s);

            return snapshot;
        }

        // ─────────────────────────────────────────────────────────────
        //  LOGGING
        // ─────────────────────────────────────────────────────────────

        /// <summary>Tüm pool istatistiklerini konsola yaz.</summary>
        public static void LogAll()
        {
            var stats = GetAllStats();
            Debug.Log($"[PoolDiagnostics] {stats.Count} pool kayıtlı:");
            foreach (var s in stats)
            {
                Debug.Log($"  [{s.PoolId}] " +
                          $"Available:{s.Available} | InUse:{s.InUse} | Total:{s.Total} | " +
                          $"Spawned:{s.TotalSpawned} | Released:{s.TotalReleased} | " +
                          $"Fill:{s.FillRatio:P0} | " +
                          $"InvalidCulled:{s.TotalInvalidCulled}");
            }
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  GLOBAL POOL SNAPSHOT
    // ─────────────────────────────────────────────────────────────────

    public readonly struct GlobalPoolSnapshot
    {
        public readonly IReadOnlyList<Core.PoolStats> PoolStats;
        public readonly float Timestamp;

        public readonly int TotalAvailable;
        public readonly int TotalInUse;
        public readonly int TotalObjects;
        public readonly int TotalSpawned;
        public readonly int TotalReleased;
        public readonly int PoolCount;

        public GlobalPoolSnapshot(List<Core.PoolStats> stats, float timestamp)
        {
            PoolStats = stats;
            Timestamp = timestamp;

            TotalAvailable = 0;
            TotalInUse     = 0;
            TotalObjects   = 0;
            TotalSpawned   = 0;
            TotalReleased  = 0;
            PoolCount      = stats.Count;

            foreach (var s in stats)
            {
                TotalAvailable += s.Available;
                TotalInUse     += s.InUse;
                TotalObjects   += s.Total;
                TotalSpawned   += s.TotalSpawned;
                TotalReleased  += s.TotalReleased;
            }
        }

        public override string ToString() =>
            $"Pools:{PoolCount} | Available:{TotalAvailable} | InUse:{TotalInUse} | " +
            $"Total:{TotalObjects} | Spawned:{TotalSpawned} | Released:{TotalReleased}";
    }
}
