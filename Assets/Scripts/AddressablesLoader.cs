using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.AddressableAssets;
using UnityEngine.ResourceManagement.AsyncOperations;

namespace ResourceSystem.Addressables
{
    // ─────────────────────────────────────────────────────────────────
    //  LOADER CONFIG
    // ─────────────────────────────────────────────────────────────────

    [Serializable]
    public struct LoaderConfig
    {
        [Tooltip("Eşzamanlı aktif yükleme işlemi sayısı.")]
        [Range(1, 16)] public int maxConcurrentLoads;

        [Tooltip("Yükleme başarısız olursa kaç kez tekrar denenir?")]
        [Range(0, 5)]  public int retryCount;

        [Tooltip("Tekrar denemeler arasındaki bekleme süresi (ms).")]
        [Min(0)]       public int retryDelayMs;

        [Tooltip("Yükleme zaman aşımı (ms). 0 = devre dışı.")]
        [Min(0)]       public int timeoutMs;

        [Tooltip("Yükleme başarısız olduğunda fallback asset kullanılsın mı?")]
        public bool useFallback;

        public static LoaderConfig Default => new()
        {
            maxConcurrentLoads = 4,
            retryCount         = 2,
            retryDelayMs       = 500,
            timeoutMs          = 10000,
            useFallback        = true,
        };
    }

    // ─────────────────────────────────────────────────────────────────
    //  LOAD RESULT
    // ─────────────────────────────────────────────────────────────────

    public readonly struct LoadResult<T> where T : UnityEngine.Object
    {
        public readonly T      Asset;
        public readonly bool   Success;
        public readonly string Error;
        public readonly float  DurationMs;
        public readonly int    Attempts;

        public LoadResult(T asset, float durationMs, int attempts)
        {
            Asset      = asset;
            Success    = asset != null;
            Error      = null;
            DurationMs = durationMs;
            Attempts   = attempts;
        }

        public LoadResult(string error, float durationMs, int attempts)
        {
            Asset      = null;
            Success    = false;
            Error      = error;
            DurationMs = durationMs;
            Attempts   = attempts;
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  ADDRESSABLES LOADER
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Addressables yükleme işlemlerini yöneten motor katmanı.
    /// Retry, timeout, concurrent load limit ve progress takibini yönetir.
    /// </summary>
    public class AddressablesLoader : IDisposable
    {
        // ── State ────────────────────────────────────────────────────
        private readonly SemaphoreSlim               _semaphore;
        private readonly LoaderConfig                _config;
        private readonly Dictionary<string, Task>    _inFlight = new();    // Tekrar yüklemeleri önle
        private readonly Dictionary<Type, UnityEngine.Object> _fallbacks = new();

        // ── Stats ────────────────────────────────────────────────────
        private int   _totalLoads;
        private int   _totalFailures;
        private int   _totalRetries;
        private float _totalLoadTimeMs;

        private bool _isDisposed;

        // ── Events ───────────────────────────────────────────────────
        public event Action<string>         OnLoadStarted;
        public event Action<string, float>  OnLoadCompleted;   // (key, durationMs)
        public event Action<string, string> OnLoadFailed;      // (key, error)
        public event Action<string, int>    OnLoadRetrying;    // (key, attempt)

        // ── Properties ───────────────────────────────────────────────
        public int   TotalLoads       => _totalLoads;
        public int   TotalFailures    => _totalFailures;
        public int   TotalRetries     => _totalRetries;
        public float AverageLoadMs    => _totalLoads > 0 ? _totalLoadTimeMs / _totalLoads : 0f;
        public int   ActiveLoads      => _config.maxConcurrentLoads - _semaphore.CurrentCount;

        // ── Constructor ──────────────────────────────────────────────
        public AddressablesLoader(LoaderConfig? config = null)
        {
            _config    = config ?? LoaderConfig.Default;
            _semaphore = new SemaphoreSlim(_config.maxConcurrentLoads, _config.maxConcurrentLoads);
        }

        // ─────────────────────────────────────────────────────────────
        //  REGISTER FALLBACKS
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Yükleme başarısız olduğunda kullanılacak fallback asset'i kaydet.
        /// </summary>
        public void RegisterFallback<T>(T fallback) where T : UnityEngine.Object
            => _fallbacks[typeof(T)] = fallback;

        // ─────────────────────────────────────────────────────────────
        //  LOAD
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Tek bir asset'i Addressables üzerinden yükler.
        /// Retry ve timeout mekanizmaları dahildir.
        /// </summary>
        public async Task<LoadResult<T>> LoadAsync<T>(
            AssetEntry entry,
            IProgress<float> progress  = null,
            CancellationToken ct       = default)
            where T : UnityEngine.Object
        {
            ThrowIfDisposed();

            float startTime = Time.realtimeSinceStartup;

            // Aynı key için paralel yüklemeyi önle
            if (_inFlight.TryGetValue(entry.Key, out var existing))
            {
                await existing;
                return entry.IsLoaded
                    ? new LoadResult<T>((T)entry.Asset, 0f, 0)
                    : new LoadResult<T>("Concurrent load failed", 0f, 0);
            }

            var loadTask = LoadWithRetryAsync<T>(entry, progress, ct);
            _inFlight[entry.Key] = loadTask;

            try
            {
                await loadTask;
            }
            finally
            {
                _inFlight.Remove(entry.Key);
            }

            float duration = (Time.realtimeSinceStartup - startTime) * 1000f;

            if (entry.IsLoaded)
            {
                _totalLoads++;
                _totalLoadTimeMs += duration;
                OnLoadCompleted?.Invoke(entry.Key, duration);
                return new LoadResult<T>((T)entry.Asset, duration, entry.LoadAttempts);
            }

            _totalFailures++;
            return new LoadResult<T>(entry.LastError ?? "Unknown error", duration, entry.LoadAttempts);
        }

        // ─────────────────────────────────────────────────────────────
        //  RELEASE
        // ─────────────────────────────────────────────────────────────

        /// <summary>Addressables handle'ı serbest bırak.</summary>
        public virtual void ReleaseHandle(AssetEntry entry)
        {
            if (entry == null || !entry.Handle.IsValid()) return;

            try
            {
                UnityEngine.AddressableAssets.Addressables.Release(entry.Handle);
                entry.Asset  = null;
                entry.State  = AssetState.Unloaded;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Loader] Handle release hatası [{entry.Key}]: {ex.Message}");
            }
        }

        // ─────────────────────────────────────────────────────────────
        //  STATS
        // ─────────────────────────────────────────────────────────────

        public string GetStatsString() =>
            $"Loads:{_totalLoads} | Failures:{_totalFailures} | Retries:{_totalRetries} | AvgMs:{AverageLoadMs:F1}";

        // ─────────────────────────────────────────────────────────────
        //  INTERNALS
        // ─────────────────────────────────────────────────────────────

        private async Task LoadWithRetryAsync<T>(
            AssetEntry entry,
            IProgress<float> progress,
            CancellationToken ct)
            where T : UnityEngine.Object
        {
            int maxAttempts = _config.retryCount + 1;
            entry.LoadAttempts = 0;

            while (entry.LoadAttempts < maxAttempts)
            {
                int attempt = entry.LoadAttempts + 1;
                entry.LoadAttempts++;
                entry.State = AssetState.Loading;

                if (attempt > 1)
                {
                    OnLoadRetrying?.Invoke(entry.Key, attempt);
                    _totalRetries++;

                    if (_config.retryDelayMs > 0)
                        await Task.Delay(_config.retryDelayMs, ct);
                }
                else
                {
                    OnLoadStarted?.Invoke(entry.Key);
                }

                bool success = await LoadSingleAsync<T>(entry, progress, ct);

                if (success)
                {
                    entry.State = AssetState.Loaded;
                    return;
                }

                if (ct.IsCancellationRequested) break;
            }

            // Tüm denemeler başarısız — fallback dene
            if (_config.useFallback && _fallbacks.TryGetValue(typeof(T), out var fallback))
            {
                Debug.LogWarning($"[Loader] Fallback kullanılıyor: {entry.Key}");
                entry.Asset = fallback;
                entry.State = AssetState.Loaded;
                return;
            }

            entry.State = AssetState.Failed;
            OnLoadFailed?.Invoke(entry.Key, entry.LastError);
        }

        private async Task<bool> LoadSingleAsync<T>(
            AssetEntry entry,
            IProgress<float> progress,
            CancellationToken ct)
            where T : UnityEngine.Object
        {
            await _semaphore.WaitAsync(ct);

            try
            {
                using var timeoutCts = _config.timeoutMs > 0
                    ? CancellationTokenSource.CreateLinkedTokenSource(ct)
                    : null;

                timeoutCts?.CancelAfter(_config.timeoutMs);
                var loadCt = timeoutCts?.Token ?? ct;

                entry.LoadStartTime = Time.realtimeSinceStartup;

                AsyncOperationHandle<T> handle;
                try
                {
                    handle       = UnityEngine.AddressableAssets.Addressables.LoadAssetAsync<T>(entry.Key);
                    entry.Handle = handle;
                }
                catch (Exception ex)
                {
                    entry.LastError = $"Load başlatılamadı: {ex.Message}";
                    return false;
                }

                // Progress takibi
                while (!handle.IsDone)
                {
                    loadCt.ThrowIfCancellationRequested();
                    progress?.Report(handle.PercentComplete);
                    await Task.Yield();
                }

                entry.LoadEndTime = Time.realtimeSinceStartup;

                if (handle.Status == AsyncOperationStatus.Succeeded && handle.Result != null)
                {
                    entry.Asset          = handle.Result;
                    entry.EstimatedBytes = EstimateSize(handle.Result);
                    entry.LastAccessTick = Environment.TickCount;
                    progress?.Report(1f);
                    return true;
                }

                entry.LastError = handle.OperationException?.Message ?? "Addressables yükleme başarısız";
                UnityEngine.AddressableAssets.Addressables.Release(handle);
                return false;
            }
            catch (OperationCanceledException)
            {
                entry.LastError = "Timeout veya iptal";
                entry.State     = AssetState.Failed;
                return false;
            }
            catch (Exception ex)
            {
                entry.LastError = ex.Message;
                return false;
            }
            finally
            {
                _semaphore.Release();
            }
        }

        private static long EstimateSize(UnityEngine.Object asset) => asset switch
        {
            Texture2D   tex  => (long)tex.width * tex.height * GetBytesPerPixel(tex.format),
            Texture3D   t3d  => (long)t3d.width * t3d.height * t3d.depth * 4,
            AudioClip   clip => (long)(clip.frequency * clip.channels * (clip.length) * 2),
            Mesh        mesh => (long)(mesh.vertexCount * 48 + mesh.triangles.Length * 4),
            AnimationClip ac => (long)(ac.length * 1000 * 64),
            _                => 512 * 1024L,  // 512 KB default
        };

        private static long GetBytesPerPixel(TextureFormat fmt) => fmt switch
        {
            TextureFormat.RGBA32   => 4,
            TextureFormat.RGB24    => 3,
            TextureFormat.RGBA4444 => 2,
            TextureFormat.DXT1     => 1,
            TextureFormat.DXT5     => 1,
            TextureFormat.ETC2_RGB => 1,
            _                      => 4,
        };

        private void ThrowIfDisposed()
        {
            if (_isDisposed) throw new ObjectDisposedException(nameof(AddressablesLoader));
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            _semaphore.Dispose();
        }
    }
}
