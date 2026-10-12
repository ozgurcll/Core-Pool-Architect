using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace ResourceSystem.Core
{
    // ─────────────────────────────────────────────────────────────────
    //  WARMUP MODE ENUM
    // ─────────────────────────────────────────────────────────────────

    public enum WarmupMode
    {
        /// <summary>Tüm pool'ları aynı anda paralel yükler. En hızlı, en yüksek peak CPU.</summary>
        Parallel,

        /// <summary>Pool'ları sırayla yükler. Düşük CPU baskısı, uzun süre.</summary>
        Sequential,

        /// <summary>Pool'ları öncelik sırasına göre sıralı yükler.</summary>
        PriorityOrdered,

        /// <summary>Belirli bir batch size ile yükler, her batch arasında 1 frame bekler.</summary>
        Batched,

        /// <summary>Sahne yükleme sürecine bağlı, LoadingScreen progress ile senkron.</summary>
        LoadingScreenSynced,
    }

    // ─────────────────────────────────────────────────────────────────
    //  WARMUP ENTRY
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Bir pool'un warmup tanımı — registry ile birlikte kullanılır.
    /// </summary>
    public sealed class WarmupEntry
    {
        public string   PoolId      { get; set; }
        public int      Priority    { get; set; }   // Düşük = önce yükle
        public int      MinSize     { get; set; }
        public bool     Critical    { get; set; }   // False ise background'da yüklenebilir
        public Func<Task> WarmupTask { get; set; }  // Gerçek warmup çalıştırıcı

        public static WarmupEntry For<T>(
            GenericObjectPool<T> pool,
            int minSize   = 0,
            int priority  = 100,
            bool critical = false)
            where T : Component, IPoolable
        {
            return new WarmupEntry
            {
                PoolId    = pool.PoolId,
                Priority  = priority,
                MinSize   = minSize,
                Critical  = critical,
                WarmupTask = () => minSize > 0
                    ? pool.WarmUpAsync(minSize)
                    : pool.PreloadAsync(),
            };
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  POOL WARMUP STRATEGY
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Pool'ların nasıl ve ne zaman preload edileceğini kontrol eden strateji sınıfı.
    ///
    /// Örnek:
    /// <code>
    /// var strategy = new PoolWarmupStrategy(WarmupMode.PriorityOrdered);
    /// strategy.Add(WarmupEntry.For(bulletPool,  priority: 10, critical: true));
    /// strategy.Add(WarmupEntry.For(vfxPool,     priority: 50));
    /// strategy.Add(WarmupEntry.For(enemyPool,   priority: 30));
    ///
    /// await strategy.ExecuteAsync(progress, cancellationToken);
    /// </code>
    /// </summary>
    public sealed class PoolWarmupStrategy
    {
        // ── State ────────────────────────────────────────────────────
        private readonly List<WarmupEntry> _entries    = new();
        private readonly WarmupMode        _mode;
        private readonly int               _batchSize;

        // ── Events ───────────────────────────────────────────────────
        public event Action<string> OnPoolWarmedUp;    // poolId
        public event Action<string> OnPoolFailed;      // poolId

        // ── Constructor ──────────────────────────────────────────────
        public PoolWarmupStrategy(WarmupMode mode = WarmupMode.PriorityOrdered, int batchSize = 3)
        {
            _mode      = mode;
            _batchSize = Mathf.Max(1, batchSize);
        }

        // ─────────────────────────────────────────────────────────────
        //  BUILDER API
        // ─────────────────────────────────────────────────────────────

        public PoolWarmupStrategy Add(WarmupEntry entry)
        {
            _entries.Add(entry);
            return this;
        }

        public PoolWarmupStrategy Add<T>(
            GenericObjectPool<T> pool,
            int minSize   = 0,
            int priority  = 100,
            bool critical = false)
            where T : Component, IPoolable
        {
            _entries.Add(WarmupEntry.For(pool, minSize, priority, critical));
            return this;
        }

        // ─────────────────────────────────────────────────────────────
        //  EXECUTE
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Seçili stratejiye göre tüm warmup işlemlerini çalıştır.
        /// </summary>
        public async Task ExecuteAsync(
            IProgress<float> progress  = null,
            CancellationToken ct       = default)
        {
            if (_entries.Count == 0) { progress?.Report(1f); return; }

            var sorted = GetSorted();

            switch (_mode)
            {
                case WarmupMode.Parallel:
                    await ExecuteParallel(sorted, progress, ct);
                    break;

                case WarmupMode.Sequential:
                    await ExecuteSequential(sorted, progress, ct);
                    break;

                case WarmupMode.PriorityOrdered:
                    await ExecutePriorityOrdered(sorted, progress, ct);
                    break;

                case WarmupMode.Batched:
                    await ExecuteBatched(sorted, progress, ct);
                    break;

                case WarmupMode.LoadingScreenSynced:
                    await ExecuteLoadingScreenSynced(sorted, progress, ct);
                    break;
            }
        }

        // ─────────────────────────────────────────────────────────────
        //  STRATEGY IMPLEMENTATIONS
        // ─────────────────────────────────────────────────────────────

        private async Task ExecuteParallel(
            List<WarmupEntry> entries,
            IProgress<float> progress,
            CancellationToken ct)
        {
            int done = 0;
            var tasks = new List<Task>();

            foreach (var e in entries)
            {
                var entry = e;
                tasks.Add(WarmupEntryAsync(entry));
            }

            await Task.WhenAll(tasks);

            async Task WarmupEntryAsync(WarmupEntry entry)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    await entry.WarmupTask();
                    OnPoolWarmedUp?.Invoke(entry.PoolId);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[WarmupStrategy] {entry.PoolId} başarısız: {ex.Message}");
                    OnPoolFailed?.Invoke(entry.PoolId);
                }

                done++;
                progress?.Report((float)done / entries.Count);
            }
        }

        private async Task ExecuteSequential(
            List<WarmupEntry> entries,
            IProgress<float> progress,
            CancellationToken ct)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var e = entries[i];

                try
                {
                    await e.WarmupTask();
                    OnPoolWarmedUp?.Invoke(e.PoolId);
                }
                catch (Exception ex)
                {
                    Debug.LogError($"[WarmupStrategy] {e.PoolId} başarısız: {ex.Message}");
                    OnPoolFailed?.Invoke(e.PoolId);
                }

                progress?.Report((float)(i + 1) / entries.Count);
            }
        }

        private async Task ExecutePriorityOrdered(
            List<WarmupEntry> entries,
            IProgress<float> progress,
            CancellationToken ct)
        {
            // Critical önce senkron, geri kalanlar parallel
            var critical    = entries.FindAll(e => e.Critical);
            var nonCritical = entries.FindAll(e => !e.Critical);

            int done  = 0;
            int total = entries.Count;

            // Critical'ları sıralı bekle
            foreach (var e in critical)
            {
                ct.ThrowIfCancellationRequested();
                try   { await e.WarmupTask(); OnPoolWarmedUp?.Invoke(e.PoolId); }
                catch { OnPoolFailed?.Invoke(e.PoolId); }
                progress?.Report((float)(++done) / total);
            }

            // NonCritical'ları parallel (eşzamanlı coroutine-tarzı) yükle
            var tasks = new List<Task>();
            foreach (var e in nonCritical)
            {
                var entry = e;
                tasks.Add(RunNonCriticalAsync(entry));
            }

            await Task.WhenAll(tasks);

            async Task RunNonCriticalAsync(WarmupEntry entry)
            {
                ct.ThrowIfCancellationRequested();
                try   { await entry.WarmupTask(); OnPoolWarmedUp?.Invoke(entry.PoolId); }
                catch { OnPoolFailed?.Invoke(entry.PoolId); }
                done++;
                progress?.Report((float)done / total);
            }
        }

        private async Task ExecuteBatched(
            List<WarmupEntry> entries,
            IProgress<float> progress,
            CancellationToken ct)
        {
            int done = 0;

            for (int i = 0; i < entries.Count; i += _batchSize)
            {
                ct.ThrowIfCancellationRequested();

                var batch = entries.GetRange(i, Mathf.Min(_batchSize, entries.Count - i));
                var tasks = new List<Task>();

                foreach (var e in batch)
                {
                    var entry = e;
                    tasks.Add(RunBatchEntryAsync(entry));
                }

                await Task.WhenAll(tasks);
                done += batch.Count;
                progress?.Report((float)done / entries.Count);

                await Task.Yield(); // Batch'ler arası frame

                async Task RunBatchEntryAsync(WarmupEntry entry)
                {
                    ct.ThrowIfCancellationRequested();
                    try   { await entry.WarmupTask(); OnPoolWarmedUp?.Invoke(entry.PoolId); }
                    catch { OnPoolFailed?.Invoke(entry.PoolId); }
                }
            }
        }

        private async Task ExecuteLoadingScreenSynced(
            List<WarmupEntry> entries,
            IProgress<float> progress,
            CancellationToken ct)
        {
            // Loading ekranı ile eşzamanlı: toplam %80'e kadar pool yükle,
            // kalan %20'si sahne aktivasyonuna bırak.
            float poolShare = 0.8f;

            for (int i = 0; i < entries.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var e = entries[i];

                try   { await e.WarmupTask(); OnPoolWarmedUp?.Invoke(e.PoolId); }
                catch { OnPoolFailed?.Invoke(e.PoolId); }

                float p = (float)(i + 1) / entries.Count * poolShare;
                progress?.Report(p);
            }

            progress?.Report(1f);
        }

        // ─────────────────────────────────────────────────────────────
        //  HELPERS
        // ─────────────────────────────────────────────────────────────

        private List<WarmupEntry> GetSorted()
        {
            var list = new List<WarmupEntry>(_entries);
            list.Sort((a, b) => a.Priority.CompareTo(b.Priority));
            return list;
        }
    }
}
