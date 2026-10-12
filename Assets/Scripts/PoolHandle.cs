using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace ResourceSystem.Core
{
    /// <summary>
    /// Pool'dan alınan bir objeyi sarmalayan tip-güvenli, RAII-style handle.
    ///
    /// using bloğu ile kullanıldığında Dispose() otomatik Release() çağırır:
    /// <code>
    /// using var h = pool.GetHandle();
    /// if (!h) return;               // IsValid kontrolü
    /// h.Value.transform.position = spawnPos;
    /// </code>
    ///
    /// Manuel Release tercih ediliyorsa:
    /// <code>
    /// var h = pool.GetHandle();
    /// // ... kullan ...
    /// h.Dispose();
    /// </code>
    /// </summary>
    public readonly struct PoolHandle<T> : IDisposable, IEquatable<PoolHandle<T>>
        where T : Component, IPoolable
    {
        // ── Data ────────────────────────────────────────────────────
        public  readonly T    Value;
        private readonly IPoolReleaser<T> _releaser;
        private readonly bool _isValid;

        // ── Constructor ─────────────────────────────────────────────
        internal PoolHandle(T value, IPoolReleaser<T> releaser)
        {
            Value     = value;
            _releaser = releaser;
            _isValid  = value != null && value.IsValid;
        }

        // ── Properties ──────────────────────────────────────────────

        /// <summary>Handle'ın geçerli ve kullanılabilir olup olmadığı.</summary>
        public bool IsValid => _isValid && Value != null && Value.IsValid;

        // ── IDisposable ─────────────────────────────────────────────

        /// <summary>
        /// Objeyi havuza iade eder.
        /// using bloğu sonunda otomatik çağrılır.
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose()
        {
            if (_isValid && Value != null)
                _releaser?.Release(Value);
        }

        // ── Operators ───────────────────────────────────────────────

        /// <summary>Handle'ı bool olarak değerlendir: null/invalid = false.</summary>
        public static implicit operator bool(PoolHandle<T> h) => h.IsValid;

        /// <summary>Handle'dan doğrudan component'e erişim.</summary>
        public static implicit operator T(PoolHandle<T> h)    => h.Value;

        // ── Equality ────────────────────────────────────────────────
        public bool Equals(PoolHandle<T> other) => Value == other.Value;
        public override bool Equals(object obj) => obj is PoolHandle<T> h && Equals(h);
        public override int GetHashCode()       => Value != null ? Value.GetHashCode() : 0;

        public static bool operator ==(PoolHandle<T> a, PoolHandle<T> b) => a.Equals(b);
        public static bool operator !=(PoolHandle<T> a, PoolHandle<T> b) => !a.Equals(b);

        public override string ToString() =>
            IsValid ? $"PoolHandle<{typeof(T).Name}>({Value.name})" : "PoolHandle<>(null)";
    }

    // ─────────────────────────────────────────────────────────────────
    //  Releaser interface — pool'un handle'a bağımlılığını tersine çevirir
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// PoolHandle'ın Release() çağırmak için tuttuğu soyut arayüz.
    /// GenericObjectPool bu arayüzü implemente eder;
    /// böylece handle, pool'un tüm implementasyonunu bilmek zorunda kalmaz.
    /// </summary>
    public interface IPoolReleaser<T> where T : Component, IPoolable
    {
        void Release(T instance);
    }

    // ─────────────────────────────────────────────────────────────────
    //  Batch handle — birden fazla objeyi tek using bloğunda yönet
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Aynı anda birden fazla pool objesini RAII ile yöneten koleksiyon handle.
    /// <code>
    /// using var batch = pool.GetBatchHandle(5);
    /// foreach (var bullet in batch.Values) bullet.Fire();
    /// </code>
    /// </summary>
    public readonly struct PoolBatchHandle<T> : IDisposable
        where T : Component, IPoolable
    {
        public  readonly T[]              Values;
        public  readonly int              Count;
        private readonly IPoolReleaser<T> _releaser;

        internal PoolBatchHandle(T[] values, int count, IPoolReleaser<T> releaser)
        {
            Values    = values;
            Count     = count;
            _releaser = releaser;
        }

        public T this[int i] => Values[i];

        public void Dispose()
        {
            if (_releaser == null || Values == null) return;
            for (int i = 0; i < Values.Length; i++)
            {
                var val = Values[i];
                if (val != null)
                {
                    Values[i] = null;
                    _releaser.Release(val);
                }
            }
        }
    }
}
