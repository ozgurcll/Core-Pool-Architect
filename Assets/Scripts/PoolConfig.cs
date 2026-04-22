using System;
using UnityEngine;

namespace ResourceSystem.Core
{
    /// <summary>
    /// Her pool tipi için inspector'dan düzenlenebilen yapılandırma asset'i.
    /// Create > ResourceSystem > PoolConfig ile oluşturulur.
    /// </summary>
    [CreateAssetMenu(
        menuName = "ResourceSystem/Pool Config",
        fileName = "PoolConfig_New",
        order    = 10)]
    public sealed class PoolConfigSO : ScriptableObject
    {
        [Header("Capacity")]
        [Tooltip("Sahne yüklenirken önceden oluşturulacak obje sayısı.")]
        [Min(0)] public int initialSize = 10;

        [Tooltip("Havuzun tutabileceği maksimum obje sayısı. 0 = sınırsız.")]
        [Min(0)] public int maxSize = 100;

        [Header("Expansion")]
        [Tooltip("Tüm objeler kullanımdayken havuz otomatik büyüsün mü?")]
        public bool autoExpand = true;

        [Tooltip("autoExpand aktifken her seferinde kaç obje eklenir?")]
        [Min(1)] public int expandStep = 5;

        [Tooltip("Havuz dolduğunda obje isteği gelirse yeni oluştur (maxSize'ı aşmadan).")]
        public bool createIfEmpty = true;

        [Header("Preload")]
        [Tooltip("Async preload tamamlanmadan önce Get() çağrılırsa sync fallback uygula.")]
        public bool syncFallbackOnGet = true;

        [Tooltip("Preload sırasında her frame'de oluşturulacak maksimum obje sayısı.")]
        [Range(1, 50)] public int preloadBatchPerFrame = 5;

        [Header("Cleanup")]
        [Tooltip("Havuzda bu süreden uzun bekleyen objeler trim adayı sayılır (saniye). 0 = devre dışı.")]
        [Min(0)] public float idleTimeoutSeconds = 120f;

        [Tooltip("TrimTo çağrıldığında havuzda bırakılacak minimum obje sayısı.")]
        [Min(0)] public int minRetainSize = 2;

        [Header("Diagnostics")]
        [Tooltip("Bu pool için detaylı log çıktısı üret.")]
        public bool verboseLogging = false;

        [Tooltip("Unity Profiler'da bu pool'u ayrı bir marker ile izle.")]
        public bool profilerMarkers = true;

        // ── Runtime validation ───────────────────────────────────────
        private void OnValidate()
        {
            if (maxSize > 0 && initialSize > maxSize)
            {
                initialSize = maxSize;
                Debug.LogWarning($"[PoolConfig:{name}] initialSize, maxSize'ı aşamaz. Düzeltildi.");
            }

            if (minRetainSize > initialSize && initialSize > 0)
                minRetainSize = initialSize;
        }

        // ── Convenience factory ──────────────────────────────────────

        /// <summary>Hızlı prototipleme için kod içinden varsayılan config oluşturur.</summary>
        public static PoolConfigSO CreateDefault(
            int initial = 10, int max = 100, bool expand = true)
        {
            var cfg = CreateInstance<PoolConfigSO>();
            cfg.initialSize   = initial;
            cfg.maxSize       = max;
            cfg.autoExpand    = expand;
            cfg.name          = $"PoolConfig_Runtime_{initial}_{max}";
            return cfg;
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  Lightweight struct versiyonu — ScriptableObject olmadan kullanım
    // ─────────────────────────────────────────────────────────────────

    [Serializable]
    public struct PoolConfig
    {
        [Min(0)] public int  initialSize;
        [Min(0)] public int  maxSize;
        public bool          autoExpand;
        [Min(1)] public int  expandStep;
        public bool          createIfEmpty;
        public bool          syncFallbackOnGet;
        [Range(1, 50)] public int preloadBatchPerFrame;
        [Min(0)] public float idleTimeoutSeconds;
        [Min(0)] public int  minRetainSize;
        public bool          verboseLogging;
        public bool          profilerMarkers;

        public static PoolConfig Default => new()
        {
            initialSize          = 10,
            maxSize              = 100,
            autoExpand           = true,
            expandStep           = 5,
            createIfEmpty        = true,
            syncFallbackOnGet    = true,
            preloadBatchPerFrame = 5,
            idleTimeoutSeconds   = 120f,
            minRetainSize        = 2,
            verboseLogging       = false,
            profilerMarkers      = true,
        };

        /// <summary>ScriptableObject'ten struct'a dönüştür.</summary>
        public static PoolConfig FromSO(PoolConfigSO so) => new()
        {
            initialSize          = so.initialSize,
            maxSize              = so.maxSize,
            autoExpand           = so.autoExpand,
            expandStep           = so.expandStep,
            createIfEmpty        = so.createIfEmpty,
            syncFallbackOnGet    = so.syncFallbackOnGet,
            preloadBatchPerFrame = so.preloadBatchPerFrame,
            idleTimeoutSeconds   = so.idleTimeoutSeconds,
            minRetainSize        = so.minRetainSize,
            verboseLogging       = so.verboseLogging,
            profilerMarkers      = so.profilerMarkers,
        };
    }
}
