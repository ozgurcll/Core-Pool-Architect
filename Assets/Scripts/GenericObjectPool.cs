using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Profiling;
using ResourceSystem.Diagnostics;

namespace ResourceSystem.Core
{
    // ─────────────────────────────────────────────────────────────────
    //  POOL STATS  (diagnostics payload)
    // ─────────────────────────────────────────────────────────────────

    public readonly struct PoolStats
    {
        public readonly string PoolId;
        public readonly string TypeName;
        public readonly int    Available;
        public readonly int    InUse;
        public readonly int    Total;
        public readonly int    TotalSpawned;
        public readonly int    TotalReleased;
        public readonly int    TotalExpansions;
        public readonly int    TotalInvalidCulled;
        public readonly bool   PreloadComplete;
        public readonly float  FillRatio;      // InUse / max

        internal PoolStats(string id, string typeName, int avail, int inUse,
                           int totalSpawned, int totalReleased,
                           int totalExpansions, int totalInvalidCulled,
                           bool preloadComplete, int maxSize)
        {
            PoolId              = id;
            TypeName            = typeName;
            Available           = avail;
            InUse               = inUse;
            Total               = avail + inUse;
            TotalSpawned        = totalSpawned;
            TotalReleased       = totalReleased;
            TotalExpansions     = totalExpansions;
            TotalInvalidCulled  = totalInvalidCulled;
            PreloadComplete     = preloadComplete;
            FillRatio           = maxSize > 0 ? (float)inUse / maxSize : 0f;
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  GENERIC OBJECT POOL
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Tip-güvenli, async-preload destekli, diagnostics entegre generic obje havuzu.
    ///
    /// Özellikler:
    /// - IPoolable contract (OnSpawn / OnDespawn / IsValid)
    /// - Async PreloadAsync + WarmUpAsync
    /// - using-compatible PoolHandle{T} ve PoolBatchHandle{T}
    /// - Context-aware spawn (IPoolableWithContext)
    /// - Auto-expand ve idle timeout trim
    /// - Unity Profiler marker desteği
    /// - PoolDiagnostics entegrasyonu
    /// - PreloadAsync eşzamanlılık koruması için SemaphoreSlim
    /// - Unity main-thread için optimize edilmiş senkron Get/Release
    /// </summary>
    public sealed class GenericObjectPool<T> : IPool, IPoolReleaser<T>
        where T : Component, IPoolable
    {
        // ── Core state ───────────────────────────────────────────────
        private readonly Queue<T>   _available = new();
        private readonly HashSet<T> _inUse     = new();
        private readonly Transform  _parent;
        private readonly T          _prefab;
        private readonly PoolConfig _config;
        private readonly string     _poolId;

        // ── Timing (idle timeout) ────────────────────────────────────
        private readonly Dictionary<T, float> _idleTimestamps = new();

        // ── Concurrency ──────────────────────────────────────────────
        private readonly SemaphoreSlim _semaphore = new(1, 1);

        // ── Counters ─────────────────────────────────────────────────
        private int  _totalSpawned;
        private int  _totalReleased;
        private int  _totalExpansions;
        private int  _totalInvalidCulled;
        private bool _preloadComplete;
        private bool _isPreloading;
        private bool _isDisposed;

        // ── Profiler markers ─────────────────────────────────────────
        private readonly CustomSampler _spawnSampler;
        private readonly CustomSampler _releaseSampler;

        // ── Events ───────────────────────────────────────────────────
        public event Action<T>           OnSpawned;
        public event Action<T>           OnReleased;
        public event Action              OnPreloadComplete;
        public event Action<int, int>    OnCapacityChanged;      // (available, inUse)
        public event Action<PoolStats>   OnStatsUpdated;

        // ── Properties ───────────────────────────────────────────────
        public string PoolId          => _poolId;
        public Type   ElementType     => typeof(T);
        public int    AvailableCount  => _available.Count;
        public int    InUseCount      => _inUse.Count;
        public int    TotalCount      => _available.Count + _inUse.Count;
        public bool   PreloadComplete => _preloadComplete;
        public bool   IsDisposed      => _isDisposed;

        // ─────────────────────────────────────────────────────────────
        //  CONSTRUCTOR
        // ─────────────────────────────────────────────────────────────

        /// <param name="prefab">Kopyalanacak prefab component referansı.</param>
        /// <param name="parent">Havuz objelerinin parent Transform'u (null = scene root).</param>
        /// <param name="config">Pool yapılandırması. Null ise PoolConfig.Default kullanılır.</param>
        /// <param name="poolId">Diagnostics için benzersiz ID. Null ise tip adı kullanılır.</param>
        public GenericObjectPool(
            T prefab,
            Transform parent  = null,
            PoolConfig? config = null,
            string poolId     = null)
        {
            _prefab = prefab ?? throw new ArgumentNullException(nameof(prefab));
            _config = config ?? PoolConfig.Default;
            _parent = parent;
            _poolId = poolId ?? $"Pool<{typeof(T).Name}>";

            if (_config.profilerMarkers)
            {
                _spawnSampler   = CustomSampler.Create($"{_poolId}.Spawn");
                _releaseSampler = CustomSampler.Create($"{_poolId}.Release");
            }

            PoolDiagnostics.Register(this);

            if (_config.verboseLogging)
                Debug.Log($"[{_poolId}] Oluşturuldu. Config: init={_config.initialSize} max={_config.maxSize}");
        }

        // ─────────────────────────────────────────────────────────────
        //  PRELOAD
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// initialSize kadar objeyi async olarak oluşturur.
        /// Her frame'de preloadBatchPerFrame kadar obje oluşturarak frame drop'u önler.
        /// </summary>
        public async Task PreloadAsync(
            IProgress<float> progress  = null,
            CancellationToken ct       = default)
        {
            ThrowIfDisposed();
            if (_preloadComplete || _isPreloading) { progress?.Report(1f); return; }

            _isPreloading = true;
            try
            {
                int target    = Mathf.Max(0, _config.initialSize - TotalCount);
                int batch     = Mathf.Max(1, _config.preloadBatchPerFrame);
                int created   = 0;

                while (created < target)
                {
                    ct.ThrowIfCancellationRequested();

                    await _semaphore.WaitAsync(ct);
                    try
                    {
                        int thisBatch = Mathf.Min(batch, target - created);
                        for (int i = 0; i < thisBatch; i++)
                        {
                            if (ExceedsMax()) break;
                            _available.Enqueue(CreateInstance());
                            created++;
                        }
                    }
                    finally { _semaphore.Release(); }

                    progress?.Report(target > 0 ? (float)created / target : 1f);
                    await Task.Yield();
                }

                _preloadComplete = true;
                progress?.Report(1f);
                OnPreloadComplete?.Invoke();

                if (_config.verboseLogging)
                    Debug.Log($"[{_poolId}] Preload tamamlandı: {_available.Count} obje hazır.");
            }
            finally
            {
                _isPreloading = false;
            }
        }

        /// <summary>
        /// Havuzu en az minimumSize obje içerecek şekilde senkron doldurur.
        /// Bölge yüklemesi sırasında küçük bir stall kabul edildiğinde kullanılır.
        /// </summary>
        public void WarmUp(int minimumSize)
        {
            int needed = minimumSize - _available.Count;
            if (needed <= 0) return;

            for (int i = 0; i < needed && !ExceedsMax(); i++)
                _available.Enqueue(CreateInstance());

            if (minimumSize >= _config.initialSize)
                _preloadComplete = true;
        }

        /// <summary>WarmUp'ın async versiyonu — frame'e nefes aldırarak doldurur.</summary>
        public async Task WarmUpAsync(int minimumSize, CancellationToken ct = default)
        {
            int needed = minimumSize - _available.Count;
            if (needed <= 0) return;

            for (int i = 0; i < needed && !ExceedsMax(); i++)
            {
                ct.ThrowIfCancellationRequested();
                _available.Enqueue(CreateInstance());
                if (i % _config.preloadBatchPerFrame == 0)
                    await Task.Yield();
            }
        }

        // ─────────────────────────────────────────────────────────────
        //  GET
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Havuzdan bir obje al. Tüm objeler kullanımdaysa ve autoExpand açıksa yeni oluşturur.
        /// Havuz dolu ve expand kapalıysa null döner.
        /// </summary>
        public T Get()
        {
            ThrowIfDisposed();

            if (!_preloadComplete && _config.syncFallbackOnGet)
                WarmUp(_config.initialSize);

            _spawnSampler?.Begin();

            T instance = DequeueValid();

            if (instance == null)
            {
                if (_config.createIfEmpty && CanExpand())
                {
                    if (_config.autoExpand)
                    {
                        ExpandPool();
                        instance = DequeueValid();
                    }

                    if (instance == null && !ExceedsMax())
                        instance = CreateInstance();
                }

                if (instance == null)
                {
                    if (_config.verboseLogging)
                        Debug.LogWarning($"[{_poolId}] Havuz tükendi, null döndürülüyor.");
                    _spawnSampler?.End();
                    return null;
                }
            }

            ActivateInstance(instance);
            _spawnSampler?.End();
            return instance;
        }

        /// <summary>
        /// Tip-güvenli context ile spawn — IPoolableWithContext implemente eden tipler için.
        /// </summary>
        public T Get<TContext>(TContext context)
            where TContext : struct
        {
            var instance = Get();
            if (instance == null) return null;

            if (instance is IPoolableWithContext<TContext> contextual)
                contextual.OnSpawn(context);

            return instance;
        }

        /// <summary>
        /// using bloğu ile otomatik Release için PoolHandle döner.
        /// </summary>
        public PoolHandle<T> GetHandle()
            => new PoolHandle<T>(Get(), this);

        /// <summary>
        /// Aynı anda birden fazla obje almak için batch handle döner.
        /// </summary>
        public PoolBatchHandle<T> GetBatchHandle(int count)
        {
            var arr   = new T[count];
            int taken = 0;

            for (int i = 0; i < count; i++)
            {
                arr[i] = Get();
                if (arr[i] != null) taken++;
            }

            return new PoolBatchHandle<T>(arr, taken, this);
        }

        /// <summary>
        /// Şart sağlanana kadar bekleyerek async obje al.
        /// waitCondition null ise direkt döner.
        /// </summary>
        public async Task<T> GetAsync(
            Func<bool> waitCondition = null,
            int timeoutMs            = 5000,
            CancellationToken ct     = default)
        {
            ThrowIfDisposed();

            if (!_preloadComplete)
                await PreloadAsync(ct: ct);

            if (waitCondition != null)
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                linked.CancelAfter(timeoutMs);

                while (!waitCondition())
                {
                    linked.Token.ThrowIfCancellationRequested();
                    await Task.Yield();
                }
            }

            return Get();
        }

        // ─────────────────────────────────────────────────────────────
        //  RELEASE
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Objeyi havuza iade et. PoolHandle.Dispose() bu metodu çağırır.
        /// </summary>
        public void Release(T instance)
        {
            if (instance == null || _isDisposed) return;

            if (!_inUse.Remove(instance))
            {
                Debug.LogWarning($"[{_poolId}] '{instance.name}' bu havuza ait değil veya zaten iade edildi.");
                return;
            }

            _releaseSampler?.Begin();

            instance.OnDespawn();
            instance.gameObject.SetActive(false);

            if (instance.IsValid && !ExceedsMax())
            {
                instance.transform.SetParent(_parent, false);
                _available.Enqueue(instance);

                if (_config.idleTimeoutSeconds > 0)
                    _idleTimestamps[instance] = Time.realtimeSinceStartup;
            }
            else
            {
                // Kapasite aşıldıysa veya obje bozuksa yok et
                SafeDestroy(instance.gameObject);
            }

            _releaseSampler?.End();

            _totalReleased++;
            OnReleased?.Invoke(instance);
            PoolDiagnostics.NotifyReleased(_poolId);
            OnCapacityChanged?.Invoke(_available.Count, _inUse.Count);
            BroadcastStats();
        }

        /// <summary>Kullanımdaki tüm objeleri serbest bırak.</summary>
        public void ReleaseAll()
        {
            var snapshot = new List<T>(_inUse);
            foreach (var obj in snapshot)
                Release(obj);
        }

        // ─────────────────────────────────────────────────────────────
        //  TRIM
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Havuzu targetSize'a düşür. minRetainSize'ın altına inmez.
        /// </summary>
        public int TrimTo(int targetSize)
        {
            targetSize = Mathf.Max(targetSize, _config.minRetainSize);
            int removed = 0;

            while (_available.Count > targetSize)
            {
                var obj = _available.Dequeue();
                if (obj != null)
                {
                    _idleTimestamps.Remove(obj);
                    SafeDestroy(obj.gameObject);
                    removed++;
                }
            }

            if (_config.verboseLogging)
                Debug.Log($"[{_poolId}] Trim: {removed} obje kaldırıldı. Kalan: {_available.Count}");

            BroadcastStats();
            return removed;
        }

        /// <summary>Havuzdaki tüm boş objeleri temizler.</summary>
        public void Clear() => TrimTo(0);

        /// <summary>
        /// idleTimeoutSeconds'ı aşan bekleyen objeleri temizle.
        /// Her frame çağrılmak yerine periyodik bir coroutine'den çağrılması önerilir.
        /// </summary>
        public int TrimIdle()
        {
            if (_config.idleTimeoutSeconds <= 0) return 0;

            float now     = Time.realtimeSinceStartup;
            int   removed = 0;

            var stale = new List<T>();
            foreach (var kvp in _idleTimestamps)
                if (now - kvp.Value > _config.idleTimeoutSeconds)
                    stale.Add(kvp.Key);

            foreach (var obj in stale)
            {
                _idleTimestamps.Remove(obj);
                // Queue'dan çıkarmak O(n) ama trim sık değil
                var temp = new Queue<T>(_available);
                _available.Clear();
                while (temp.Count > 0)
                {
                    var item = temp.Dequeue();
                    if (item != obj) _available.Enqueue(item);
                    else
                    {
                        SafeDestroy(obj.gameObject);
                        removed++;
                    }
                }
            }

            return removed;
        }

        // ─────────────────────────────────────────────────────────────
        //  DIAGNOSTICS
        // ─────────────────────────────────────────────────────────────

        public PoolStats GetStats() => new(
            _poolId, typeof(T).Name,
            _available.Count, _inUse.Count,
            _totalSpawned, _totalReleased,
            _totalExpansions, _totalInvalidCulled,
            _preloadComplete, _config.maxSize);

        // ─────────────────────────────────────────────────────────────
        //  INTERNALS
        // ─────────────────────────────────────────────────────────────

        private T DequeueValid()
        {
            while (_available.Count > 0)
            {
                var candidate = _available.Dequeue();
                _idleTimestamps.Remove(candidate);

                if (candidate != null && candidate.IsValid)
                    return candidate;

                // Bozuk obje — yok et
                if (candidate != null)
                    SafeDestroy(candidate.gameObject);

                _totalInvalidCulled++;
            }
            return null;
        }

        private void ActivateInstance(T instance)
        {
            _inUse.Add(instance);
            instance.gameObject.SetActive(true);
            instance.OnSpawn();

            _totalSpawned++;
            OnSpawned?.Invoke(instance);
            PoolDiagnostics.NotifySpawned(_poolId);
            OnCapacityChanged?.Invoke(_available.Count, _inUse.Count);
            BroadcastStats();
        }

        private void ExpandPool()
        {
            int step = Mathf.Max(1, _config.expandStep);
            for (int i = 0; i < step && !ExceedsMax(); i++)
                _available.Enqueue(CreateInstance());

            _totalExpansions++;

            if (_config.verboseLogging)
                Debug.Log($"[{_poolId}] Genişletildi (+{step}). Toplam: {TotalCount}");
        }

        private T CreateInstance()
        {
            var go = UnityEngine.Object.Instantiate(_prefab.gameObject, _parent);
            go.SetActive(false);
            go.name = $"{_prefab.name}_pooled_{TotalCount:D4}";

            var comp = go.GetComponent<T>();

            if (comp is IPoolOwned owned)
                owned.OwnerPoolId = _poolId;

            return comp;
        }

        private bool ExceedsMax() =>
            _config.maxSize > 0 && TotalCount >= _config.maxSize;

        private bool CanExpand() =>
            _config.maxSize == 0 || TotalCount < _config.maxSize;

        private void BroadcastStats()
        {
            if (OnStatsUpdated != null)
                OnStatsUpdated.Invoke(GetStats());
        }

        private void ThrowIfDisposed()
        {
            if (_isDisposed)
                throw new ObjectDisposedException(_poolId);
        }

        // ─────────────────────────────────────────────────────────────
        //  IDisposable
        // ─────────────────────────────────────────────────────────────

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            ReleaseAll();

            while (_available.Count > 0)
            {
                var obj = _available.Dequeue();
                if (obj != null)
                    SafeDestroy(obj.gameObject);
            }

            _idleTimestamps.Clear();
            _semaphore.Dispose();

            PoolDiagnostics.Unregister(_poolId);

            if (_config.verboseLogging)
                Debug.Log($"[{_poolId}] Disposed.");
        }

        private static void SafeDestroy(GameObject go)
        {
            if (go == null) return;
            if (Application.isPlaying)
                UnityEngine.Object.Destroy(go);
            else
                UnityEngine.Object.DestroyImmediate(go);
        }
    }
}
