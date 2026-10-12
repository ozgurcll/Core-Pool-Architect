using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using ResourceSystem.Addressables;

namespace ResourceSystem.Memory
{
    // ─────────────────────────────────────────────────────────────────
    //  UNLOAD CANDIDATE
    // ─────────────────────────────────────────────────────────────────

    internal sealed class UnloadCandidate : IComparable<UnloadCandidate>
    {
        public string       Key;
        public LoadPriority Priority;
        public int          RefCount;
        public long         LastAccessTick;
        public long         EstimatedBytes;
        public float        Score;          // Yüksek skor = önce unload

        /// <summary>
        /// Skoru hesapla: düşük öncelik + eski erişim + büyük boyut = yüksek skor.
        /// </summary>
        public void CalculateScore()
        {
            float priorityWeight = (int)Priority * 30f;
            long  elapsedMs      = Math.Max(0L, MonotonicTime.NowMs - LastAccessTick);
            float ageWeight      = Mathf.Clamp(elapsedMs / 1000f, 0f, 100f);
            float sizeWeight     = Mathf.Clamp(EstimatedBytes / (1024f * 1024f), 0f, 50f); // MB

            Score = priorityWeight + ageWeight + sizeWeight;
        }

        public int CompareTo(UnloadCandidate other) =>
            other.Score.CompareTo(Score); // Yüksek skor önce (max-heap davranışı)
    }

    // ─────────────────────────────────────────────────────────────────
    //  UNLOAD SCHEDULER
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Asset'lerin hangi sırayla unload edileceğini belirleyen priority queue tabanlı zamanlayıcı.
    /// ResourceManager ile birlikte çalışır; asset listesini dışarıdan alır.
    ///
    /// Strateji seçenekleri:
    /// - Priority-based: Önce Preload, sonra Low, sonra Normal
    /// - LRU: En az kullanılan önce
    /// - Size-based: En büyük asset önce
    /// - Composite: Üçünün ağırlıklı kombinasyonu
    /// </summary>
    public sealed class UnloadScheduler
    {
        // ── Asset registry bağlantısı ────────────────────────────────
        private readonly Func<IEnumerable<AssetEntry>> _entryProvider;
        private readonly Action<string>                 _unloadAction;

        // ── Stats ────────────────────────────────────────────────────
        private int  _totalScheduled;
        private int  _totalExecuted;
        private long _totalBytesFreed;

        // ── Events ───────────────────────────────────────────────────
        public event Action<string, long> OnAssetUnloaded;   // (key, freedBytes)
        public event Action<int, long>    OnBatchCompleted;  // (count, totalBytes)

        // ── Properties ───────────────────────────────────────────────
        public int  TotalScheduled  => _totalScheduled;
        public int  TotalExecuted   => _totalExecuted;
        public long TotalBytesFreed => _totalBytesFreed;

        // ── Constructor ──────────────────────────────────────────────

        /// <param name="entryProvider">Mevcut asset girişlerini döndüren factory.</param>
        /// <param name="unloadAction">Bir asset'i unload eden eylem (key alır).</param>
        public UnloadScheduler(
            Func<IEnumerable<AssetEntry>> entryProvider,
            Action<string> unloadAction)
        {
            _entryProvider = entryProvider ?? throw new ArgumentNullException(nameof(entryProvider));
            _unloadAction  = unloadAction  ?? throw new ArgumentNullException(nameof(unloadAction));
        }

        // ─────────────────────────────────────────────────────────────
        //  PUBLIC UNLOAD METHODS
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Belirtilen öncelik seviyesindeki veya daha düşük olan,
        /// ref count'u 0 olan tüm assetleri unload et.
        /// </summary>
        public int UnloadByPriority(LoadPriority minPriority)
        {
            var candidates = GetCandidates()
                .Where(c => c.Priority >= minPriority)
                .ToList();

            return ExecuteUnload(candidates);
        }

        /// <summary>
        /// En az kullanılan assetleri unload et; keepCount kadar en son kullanılanı koru.
        /// </summary>
        public int UnloadLRU(int keepCount = 10)
        {
            var all = GetCandidates()
                .OrderBy(c => c.LastAccessTick)
                .ToList();

            int removeCount = Mathf.Max(0, all.Count - keepCount);
            return ExecuteUnload(all.Take(removeCount).ToList());
        }

        /// <summary>
        /// En büyük assetleri önce unload ederek targetBytes kadar yer aç.
        /// </summary>
        public int UnloadToTarget(long targetBytes)
        {
            var candidates = GetCandidates()
                .OrderByDescending(c => c.EstimatedBytes)
                .ToList();

            long freed = 0;
            int  count = 0;

            foreach (var c in candidates)
            {
                if (freed >= targetBytes) break;
                Unload(c);
                freed += c.EstimatedBytes;
                count++;
            }

            _totalBytesFreed += freed;
            OnBatchCompleted?.Invoke(count, freed);
            return count;
        }

        /// <summary>
        /// Composite skor bazlı unload: öncelik + yaş + boyut.
        /// En yüksek skorlu (en az değerli) assetler önce unload edilir.
        /// </summary>
        public int UnloadComposite(int maxCount = int.MaxValue, long targetBytes = 0)
        {
            var candidates = GetCandidates();
            foreach (var c in candidates) c.CalculateScore();

            var sorted = candidates.OrderByDescending(c => c.Score).ToList();

            long freed = 0;
            int  count = 0;

            foreach (var c in sorted)
            {
                if (count >= maxCount) break;
                if (targetBytes > 0 && freed >= targetBytes) break;

                Unload(c);
                freed += c.EstimatedBytes;
                count++;
            }

            _totalBytesFreed += freed;
            OnBatchCompleted?.Invoke(count, freed);
            return count;
        }

        /// <summary>
        /// Ref count = 0 olan tüm assetleri unload et.
        /// respectRefCount = false ise kullanımdaki assetleri de kaldırır (sadece emergency'de).
        /// </summary>
        public int UnloadAll(bool respectRefCount = true)
        {
            var candidates = respectRefCount
                ? GetCandidates()
                : _entryProvider()
                    .Where(e => !e.IsCritical && e.IsLoaded)
                    .Select(EntryToCandidate)
                    .ToList();

            return ExecuteUnload(candidates);
        }

        /// <summary>Belirli bir key'i unload et (ref count = 0 gerektirir).</summary>
        public bool UnloadKey(string key)
        {
            var entry = _entryProvider().FirstOrDefault(e => e.Key == key);
            if (entry == null || entry.RefCount > 0 || !entry.IsLoaded) return false;

            _unloadAction(key);
            _totalExecuted++;
            _totalBytesFreed += entry.EstimatedBytes;
            OnAssetUnloaded?.Invoke(key, entry.EstimatedBytes);
            return true;
        }

        // ─────────────────────────────────────────────────────────────
        //  QUERY
        // ─────────────────────────────────────────────────────────────

        /// <summary>Unload adaylarının toplam byte boyutunu döndürür.</summary>
        public long GetReclaimableBytes()
            => GetCandidates().Sum(c => c.EstimatedBytes);

        /// <summary>Öncelik seviyesine göre unload adayı sayısını döndürür.</summary>
        public int GetCandidateCount(LoadPriority minPriority)
            => GetCandidates().Count(c => c.Priority >= minPriority);

        /// <summary>Scheduler istatistiklerini string olarak döndürür.</summary>
        public string GetStatsString() =>
            $"Scheduled:{_totalScheduled} | Executed:{_totalExecuted} | Freed:{_totalBytesFreed / (1024 * 1024)}MB";

        // ─────────────────────────────────────────────────────────────
        //  INTERNALS
        // ─────────────────────────────────────────────────────────────

        private List<UnloadCandidate> GetCandidates()
        {
            return _entryProvider()
                .Where(e => e.IsLoaded && e.RefCount == 0 && !e.IsCritical)
                .Select(EntryToCandidate)
                .ToList();
        }

        private static UnloadCandidate EntryToCandidate(AssetEntry e) => new()
        {
            Key            = e.Key,
            Priority       = e.Priority,
            RefCount       = e.RefCount,
            LastAccessTick = e.LastAccessTick,
            EstimatedBytes = e.EstimatedBytes,
        };

        private int ExecuteUnload(IEnumerable<UnloadCandidate> candidates)
        {
            int  count = 0;
            long freed = 0;

            foreach (var c in candidates)
            {
                Unload(c);
                freed += c.EstimatedBytes;
                count++;
            }

            _totalBytesFreed += freed;
            if (count > 0)
                OnBatchCompleted?.Invoke(count, freed);

            return count;
        }

        private void Unload(UnloadCandidate candidate)
        {
            _unloadAction(candidate.Key);
            _totalScheduled++;
            _totalExecuted++;
            OnAssetUnloaded?.Invoke(candidate.Key, candidate.EstimatedBytes);
        }
    }
}
