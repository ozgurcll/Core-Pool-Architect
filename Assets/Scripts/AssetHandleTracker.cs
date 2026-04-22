using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ResourceSystem.Addressables
{
    /// <summary>
    /// Yüklü assetlerin referans sayısını ve durumunu takip eden merkezi kayıt.
    ///
    /// ResourceManager bu sınıfı dahili registry olarak kullanır.
    /// LoadAsync → AddRef, Release → RemoveRef, RemoveRef == 0 → unload.
    /// </summary>
    public sealed class AssetHandleTracker : IAssetReleaser
    {
        // ── State ────────────────────────────────────────────────────
        private readonly Dictionary<string, AssetEntry> _entries = new();
        private readonly AddressablesLoader             _loader;

        // ── Events ───────────────────────────────────────────────────
        public event Action<string> OnEntryAdded;
        public event Action<string> OnEntryRemoved;
        public event Action<string> OnRefZero;       // Ref = 0, unload adayı

        // ── Properties ───────────────────────────────────────────────
        public int LoadedCount  => _entries.Count(kvp => kvp.Value.IsLoaded);
        public int TotalEntries => _entries.Count;

        public long TotalEstimatedBytes =>
            _entries.Values.Where(e => e.IsLoaded).Sum(e => e.EstimatedBytes);

        // ── Constructor ──────────────────────────────────────────────
        public AssetHandleTracker(AddressablesLoader loader)
        {
            _loader = loader ?? throw new ArgumentNullException(nameof(loader));
        }

        // ─────────────────────────────────────────────────────────────
        //  ENTRY MANAGEMENT
        // ─────────────────────────────────────────────────────────────

        /// <summary>Varsa mevcut entry'yi döndür, yoksa yeni oluştur.</summary>
        public AssetEntry GetOrCreate(string key, LoadPriority priority = LoadPriority.Normal)
        {
            if (_entries.TryGetValue(key, out var existing))
            {
                // Priority'yi yükseltebilir (daha önemli hale geldi), düşüremez
                if (priority < existing.Priority)
                    existing.Priority = priority;
                return existing;
            }

            var entry = new AssetEntry
            {
                Key      = key,
                Priority = priority,
                State    = AssetState.Unloaded,
            };

            _entries[key] = entry;
            OnEntryAdded?.Invoke(key);
            return entry;
        }

        /// <summary>Entry'yi yüklendi olarak işaretle ve erişim zamanını güncelle.</summary>
        public void MarkLoaded(AssetEntry entry)
        {
            entry.State          = AssetState.Loaded;
            entry.LastAccessTick = Environment.TickCount;
        }

        // ─────────────────────────────────────────────────────────────
        //  REF COUNTING
        // ─────────────────────────────────────────────────────────────

        /// <summary>Asset'e referans ekle.</summary>
        public void AddRef(string key)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                entry.AddRef();
                entry.LastAccessTick = Environment.TickCount;
            }
        }

        /// <summary>
        /// Asset referansını düşür.
        /// Ref count 0'a düşerse OnRefZero tetiklenir ve unload adayı olur.
        /// </summary>
        public void Release(string key)
        {
            if (!_entries.TryGetValue(key, out var entry)) return;

            bool wasZero = entry.RemoveRef();
            if (wasZero)
                OnRefZero?.Invoke(key);
        }

        // ─────────────────────────────────────────────────────────────
        //  IAssetReleaser
        // ─────────────────────────────────────────────────────────────

        /// <summary>AssetHandle{T}.Dispose() bu metodu çağırır.</summary>
        void IAssetReleaser.Release(string key) => Release(key);

        // ─────────────────────────────────────────────────────────────
        //  QUERY
        // ─────────────────────────────────────────────────────────────

        public bool IsLoaded(string key)
            => _entries.TryGetValue(key, out var e) && e.IsLoaded;

        public bool TryGet(string key, out AssetEntry entry)
            => _entries.TryGetValue(key, out entry);

        public IEnumerable<AssetEntry> GetAll() => _entries.Values;

        public IEnumerable<AssetEntry> GetLoaded()
            => _entries.Values.Where(e => e.IsLoaded);

        public IEnumerable<AssetEntry> GetWithZeroRefs()
            => _entries.Values.Where(e => e.IsLoaded && !e.HasRefs && !e.IsCritical);

        public IEnumerable<AssetEntry> GetByPriority(LoadPriority priority)
            => _entries.Values.Where(e => e.Priority == priority);

        // ─────────────────────────────────────────────────────────────
        //  UNLOAD
        // ─────────────────────────────────────────────────────────────

        /// <summary>Entry'yi unload et ve kayıttan kaldır.</summary>
        public bool Unload(string key)
        {
            if (!_entries.TryGetValue(key, out var entry)) return false;
            if (entry.HasRefs)
            {
                Debug.LogWarning($"[AssetTracker] '{key}' hâlâ {entry.RefCount} ref'e sahip. Unload atlandı.");
                return false;
            }

            _loader.ReleaseHandle(entry);
            _entries.Remove(key);
            OnEntryRemoved?.Invoke(key);
            return true;
        }

        /// <summary>Tüm kayıtlı assetleri temizle (Dispose sırasında çağrılır).</summary>
        public void UnloadAll()
        {
            foreach (var entry in _entries.Values)
                _loader.ReleaseHandle(entry);

            _entries.Clear();
        }

        // ─────────────────────────────────────────────────────────────
        //  DIAGNOSTICS
        // ─────────────────────────────────────────────────────────────

        public string GetSummary()
        {
            int loaded  = 0, loading = 0, failed = 0, activeRefs = 0;
            long totalMB = 0;

            foreach (var e in _entries.Values)
            {
                if (e.IsLoaded)  { loaded++;  totalMB += e.EstimatedBytes / (1024 * 1024); }
                if (e.IsLoading) loading++;
                if (e.IsFailed)  failed++;
                activeRefs += e.RefCount;
            }

            return $"Tracker: {loaded} loaded | {loading} loading | {failed} failed | " +
                   $"{activeRefs} active refs | ~{totalMB}MB";
        }
    }
}
