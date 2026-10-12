using System;
using UnityEngine;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace ResourceSystem.Addressables
{
    /// <summary>
    /// 64-bit monotonic milisaniye zaman sağlayıcısı.
    /// Environment.TickCount 32-bit olduğundan 24.9 günde taşma yapar ve negatif olur.
    /// Stopwatch.GetTimestamp() tabanlı bu sağlayıcı taşma yapmaz ve sistem saati değişimlerinden etkilenmez.
    /// </summary>
    public static class MonotonicTime
    {
        private static readonly double _tickFrequencyMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;

        public static long NowMs => (long)(System.Diagnostics.Stopwatch.GetTimestamp() * _tickFrequencyMs);
    }

    // ─────────────────────────────────────────────────────────────────
    //  LOAD PRIORITY
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Asset'in oyun içindeki önemi.
    /// Sayısal değer unload sırasını belirler: büyük değer = önce unload.
    /// </summary>
    public enum LoadPriority
    {
        /// <summary>Asla unload edilmez. Core sistemler, UI prefabları.</summary>
        Critical = 0,

        /// <summary>Aktif sahnede sürekli kullanılan assetler. Yalnızca sahne geçişinde unload.</summary>
        High = 1,

        /// <summary>Standart oyun assetleri. Bellek baskısında unload adayı.</summary>
        Normal = 2,

        /// <summary>Arka plan, dekor, ambient assetler. Erken unload adayı.</summary>
        Low = 3,

        /// <summary>Sadece önceden yüklenen; aktif kullanım yoksa hemen silinebilir.</summary>
        Preload = 4,
    }

    // ─────────────────────────────────────────────────────────────────
    //  ASSET STATE
    // ─────────────────────────────────────────────────────────────────

    public enum AssetState
    {
        Unloaded,
        Queued,
        Loading,
        Loaded,
        Failed,
        Unloading,
    }

    // ─────────────────────────────────────────────────────────────────
    //  ASSET ENTRY (internal tracking record)
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// ResourceManager'ın her asset için tuttuğu iç kayıt.
    /// Dışarıya sadece AssetHandle{T} üzerinden erişilir.
    /// </summary>
    public sealed class AssetEntry
    {
        // ── Identity ─────────────────────────────────────────────────
        public string Key          { get; set; }
        public string GroupLabel   { get; set; }    // Addressables label/group

        // ── State ────────────────────────────────────────────────────
        public AssetState   State         { get; set; } = AssetState.Unloaded;
        public LoadPriority Priority      { get; set; }
        public object       Asset         { get; set; }   // Gerçek obje referansı
        public AsyncOperationHandle Handle { get; set; }  // Addressables handle

        // ── Reference Counting ───────────────────────────────────────
        private int _refCount;
        public  int RefCount
        {
            get => _refCount;
            set => _refCount = Mathf.Max(0, value);
        }

        // ── Metrics ──────────────────────────────────────────────────
        public long  LastAccessTick    { get; set; }
        public long  EstimatedBytes    { get; set; }
        public float LoadStartTime     { get; set; }
        public float LoadEndTime       { get; set; }
        public float LoadDurationMs    => (LoadEndTime - LoadStartTime) * 1000f;
        public int   LoadAttempts      { get; set; }
        public string LastError        { get; set; }

        // ── Computed ─────────────────────────────────────────────────
        public bool IsLoaded    => State == AssetState.Loaded;
        public bool IsLoading   => State == AssetState.Loading || State == AssetState.Queued;
        public bool IsFailed    => State == AssetState.Failed;
        public bool IsCritical  => Priority == LoadPriority.Critical;
        public bool HasRefs     => _refCount > 0;

        public long EstimatedMB => EstimatedBytes / (1024 * 1024);

        // ── Ref count helpers ────────────────────────────────────────
        public void AddRef()     => _refCount++;
        public bool RemoveRef()  { _refCount = Mathf.Max(0, _refCount - 1); return _refCount == 0; }

        public override string ToString() =>
            $"[{Key}] State:{State} Priority:{Priority} Refs:{RefCount} Size:{EstimatedMB}MB";
    }

    // ─────────────────────────────────────────────────────────────────
    //  ASSET HANDLE (public API — tip güvenli)
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Kullanıcıya dönen tip-güvenli asset referansı.
    /// IDisposable: Dispose() çağrısı ref count'u düşürür ve gerekirse unload başlatır.
    ///
    /// <code>
    /// using var handle = await resourceManager.LoadAsync{Texture2D}("Textures/Hero");
    /// if (!handle) return;
    /// renderer.material.mainTexture = handle.Asset;
    /// </code>
    /// </summary>
    public readonly struct AssetHandle<T> : IDisposable, IEquatable<AssetHandle<T>>
        where T : UnityEngine.Object
    {
        // ── Data ─────────────────────────────────────────────────────
        public  readonly T      Asset;
        public  readonly string Key;
        private readonly IAssetReleaser _releaser;

        // ── Constructor ──────────────────────────────────────────────
        internal AssetHandle(T asset, string key, IAssetReleaser releaser)
        {
            Asset     = asset;
            Key       = key;
            _releaser = releaser;
        }

        // ── Properties ───────────────────────────────────────────────
        public bool IsValid => Asset != null;

        // ── IDisposable ──────────────────────────────────────────────
        public void Dispose() => _releaser?.Release(Key);

        // ── Operators ────────────────────────────────────────────────
        public static implicit operator T(AssetHandle<T> h)    => h.Asset;
        public static implicit operator bool(AssetHandle<T> h) => h.IsValid;

        // ── Equality ─────────────────────────────────────────────────
        public bool Equals(AssetHandle<T> other) => Key == other.Key && Asset == other.Asset;
        public override bool Equals(object obj)  => obj is AssetHandle<T> h && Equals(h);
        public override int GetHashCode()        => Key?.GetHashCode() ?? 0;

        public static bool operator ==(AssetHandle<T> a, AssetHandle<T> b) => a.Equals(b);
        public static bool operator !=(AssetHandle<T> a, AssetHandle<T> b) => !a.Equals(b);

        public override string ToString() =>
            IsValid ? $"AssetHandle<{typeof(T).Name}>({Key})" : $"AssetHandle<{typeof(T).Name}>(null)";
    }

    // ─────────────────────────────────────────────────────────────────
    //  RELEASER INTERFACE
    // ─────────────────────────────────────────────────────────────────

    public interface IAssetReleaser
    {
        void Release(string key);
    }
}
