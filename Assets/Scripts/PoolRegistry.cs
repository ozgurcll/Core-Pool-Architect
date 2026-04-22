using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace ResourceSystem.Core
{
    /// <summary>
    /// Farklı tipteki pool'ları tek noktadan kaydeden, sorgulayan ve yaşam döngüsünü yöneten merkezi kayıt.
    ///
    /// Kullanım:
    /// <code>
    /// var registry = new PoolRegistry(parentTransform);
    /// registry.Register(bulletPrefab, new PoolConfig { initialSize = 20 });
    /// await registry.PreloadAllAsync();
    ///
    /// var bullet = registry.Get{Bullet}();
    /// registry.Release(bullet);
    /// </code>
    /// </summary>
    public sealed class PoolRegistry : IDisposable
    {
        // ── State ────────────────────────────────────────────────────
        private readonly Dictionary<Type, object>  _pools      = new();
        private readonly Dictionary<string, object> _poolsById  = new();
        private readonly Transform                  _defaultParent;
        private bool _isDisposed;

        // ── Events ───────────────────────────────────────────────────
        public event Action<string>       OnPoolRegistered;
        public event Action<string>       OnPoolUnregistered;
        public event Action<float>        OnPreloadProgress;   // 0..1

        // ── Constructor ──────────────────────────────────────────────
        public PoolRegistry(Transform defaultParent = null)
        {
            _defaultParent = defaultParent;
        }

        // ─────────────────────────────────────────────────────────────
        //  REGISTER
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Yeni bir pool kaydeder.
        /// Aynı tip zaten kayıtlıysa hata fırlatır; önce Unregister() çağırın.
        /// </summary>
        public GenericObjectPool<T> Register<T>(
            T prefab,
            PoolConfig? config  = null,
            Transform parent    = null,
            string poolId       = null)
            where T : Component, IPoolable
        {
            ThrowIfDisposed();

            var key = typeof(T);
            if (_pools.ContainsKey(key))
                throw new InvalidOperationException(
                    $"[PoolRegistry] {key.Name} zaten kayıtlı. Önce Unregister<{key.Name}>() çağırın.");

            var pool = new GenericObjectPool<T>(
                prefab,
                parent ?? _defaultParent,
                config,
                poolId ?? $"Pool<{key.Name}>");

            _pools[key]       = pool;
            _poolsById[pool.PoolId] = pool;

            OnPoolRegistered?.Invoke(pool.PoolId);
            return pool;
        }

        /// <summary>
        /// ScriptableObject config ile kayıt.
        /// </summary>
        public GenericObjectPool<T> Register<T>(
            T prefab,
            PoolConfigSO configSO,
            Transform parent = null,
            string poolId    = null)
            where T : Component, IPoolable
            => Register(prefab, PoolConfig.FromSO(configSO), parent, poolId);

        /// <summary>
        /// Kayıtlı bir pool'u kaldırır ve Dispose eder.
        /// </summary>
        public bool Unregister<T>() where T : Component, IPoolable
        {
            var key = typeof(T);
            if (!_pools.TryGetValue(key, out var obj)) return false;

            var pool = (GenericObjectPool<T>)obj;
            _poolsById.Remove(pool.PoolId);
            _pools.Remove(key);
            pool.Dispose();

            OnPoolUnregistered?.Invoke(pool.PoolId);
            return true;
        }

        // ─────────────────────────────────────────────────────────────
        //  QUERY
        // ─────────────────────────────────────────────────────────────

        /// <summary>Kayıtlı pool'u döndürür. Bulunamazsa hata fırlatır.</summary>
        public GenericObjectPool<T> GetPool<T>() where T : Component, IPoolable
        {
            ThrowIfDisposed();

            if (_pools.TryGetValue(typeof(T), out var obj))
                return (GenericObjectPool<T>)obj;

            throw new KeyNotFoundException(
                $"[PoolRegistry] Pool<{typeof(T).Name}> kayıtlı değil. Önce Register() çağırın.");
        }

        /// <summary>ID ile pool'a eriş (tip bilgisi olmadan).</summary>
        public bool TryGetPoolById(string id, out object pool)
            => _poolsById.TryGetValue(id, out pool);

        /// <summary>Tip kayıtlı mı?</summary>
        public bool IsRegistered<T>() where T : Component, IPoolable
            => _pools.ContainsKey(typeof(T));

        // ─────────────────────────────────────────────────────────────
        //  CONVENIENCE PASS-THROUGH
        // ─────────────────────────────────────────────────────────────

        /// <summary>Kısa yol: kayıtlı pool'dan obje al.</summary>
        public T Get<T>() where T : Component, IPoolable
            => GetPool<T>().Get();

        /// <summary>Kısa yol: kayıtlı pool'dan RAII handle al.</summary>
        public PoolHandle<T> GetHandle<T>() where T : Component, IPoolable
            => GetPool<T>().GetHandle();

        /// <summary>Kısa yol: objeyi ait olduğu pool'a iade et.</summary>
        public void Release<T>(T instance) where T : Component, IPoolable
            => GetPool<T>().Release(instance);

        // ─────────────────────────────────────────────────────────────
        //  LIFECYCLE
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Kayıtlı tüm pool'ları async olarak preload eder.
        /// Önce Critical olmayan, sonra kritik olabilecek sırayla yüklenir.
        /// </summary>
        public async Task PreloadAllAsync(
            IProgress<float> progress  = null,
            CancellationToken ct       = default)
        {
            ThrowIfDisposed();

            int total = _pools.Count;
            int done  = 0;

            foreach (var kvp in _pools)
            {
                ct.ThrowIfCancellationRequested();

                // Reflection ile generic PreloadAsync çağır
                var poolType    = kvp.Value.GetType();
                var preloadInfo = poolType.GetMethod("PreloadAsync");

                if (preloadInfo != null)
                {
                    var subProgress = new Progress<float>(p =>
                    {
                        float overall = (done + p) / total;
                        OnPreloadProgress?.Invoke(overall);
                        progress?.Report(overall);
                    });

                    var task = (Task)preloadInfo.Invoke(kvp.Value,
                        new object[] { subProgress, ct });

                    await task;
                }

                done++;
            }

            progress?.Report(1f);
        }

        /// <summary>Tüm pool'lardaki kullanımdaki objeleri serbest bırak.</summary>
        public void ReleaseAll()
        {
            foreach (var pool in _pools.Values)
            {
                var releaseAll = pool.GetType().GetMethod("ReleaseAll");
                releaseAll?.Invoke(pool, null);
            }
        }

        /// <summary>Tüm pool'ları hedef boyuta trim et.</summary>
        public void TrimAll(int targetSize = 0)
        {
            foreach (var pool in _pools.Values)
            {
                var trimTo = pool.GetType().GetMethod("TrimTo");
                trimTo?.Invoke(pool, new object[] { targetSize });
            }
        }

        /// <summary>Tüm pool'larda idle timeout trim çalıştır.</summary>
        public void TrimIdleAll()
        {
            foreach (var pool in _pools.Values)
            {
                var trimIdle = pool.GetType().GetMethod("TrimIdle");
                trimIdle?.Invoke(pool, null);
            }
        }

        // ─────────────────────────────────────────────────────────────
        //  IDisposable
        // ─────────────────────────────────────────────────────────────

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            foreach (var pool in _pools.Values)
                (pool as IDisposable)?.Dispose();

            _pools.Clear();
            _poolsById.Clear();
        }

        private void ThrowIfDisposed()
        {
            if (_isDisposed)
                throw new ObjectDisposedException(nameof(PoolRegistry));
        }
    }
}
