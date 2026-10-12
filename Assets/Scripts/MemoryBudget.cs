using System;
using UnityEngine;

namespace ResourceSystem.Memory
{
    // ─────────────────────────────────────────────────────────────────
    //  MEMORY TIER — platform bazlı bütçe profili
    // ─────────────────────────────────────────────────────────────────

    public enum MemoryTier
    {
        /// <summary>Low-end mobile: 2GB RAM altı cihazlar.</summary>
        Low    = 0,

        /// <summary>Mid-range: 3-4 GB RAM.</summary>
        Medium = 1,

        /// <summary>High-end mobile / console / PC.</summary>
        High   = 2,

        /// <summary>Manuel override — customBudgetMB kullanılır.</summary>
        Custom = 3,

        /// <summary>Otomatik — Cihaz RAM'ine göre belirlenir.</summary>
        Auto   = 4,
    }

    // ─────────────────────────────────────────────────────────────────
    //  PRESSURE THRESHOLD CONFIG
    // ─────────────────────────────────────────────────────────────────

    [Serializable]
    public struct PressureThresholds
    {
        [Tooltip("Bu oran aşılınca Low öncelikli assetler unload edilir. (0..1)")]
        [Range(0f, 1f)] public float warningRatio;

        [Tooltip("Bu oran aşılınca Normal öncelikli assetler unload edilir. (0..1)")]
        [Range(0f, 1f)] public float criticalRatio;

        [Tooltip("Bu oran aşılınca GC.Collect zorla çağrılır. (0..1)")]
        [Range(0f, 1f)] public float emergencyRatio;

        public static PressureThresholds Default => new()
        {
            warningRatio   = 0.70f,
            criticalRatio  = 0.85f,
            emergencyRatio = 0.95f,
        };
    }

    // ─────────────────────────────────────────────────────────────────
    //  MEMORY BUDGET SO
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Platform bazlı bellek bütçelerini ve baskı eşiklerini tutan ScriptableObject.
    /// Create > ResourceSystem > Memory Budget ile oluşturulur.
    /// </summary>
    [CreateAssetMenu(
        menuName = "ResourceSystem/Memory Budget",
        fileName = "MemoryBudget",
        order    = 11)]
    public sealed class MemoryBudget : ScriptableObject
    {
        [Header("Tier Detection")]
        [Tooltip("Manuel tier seçimi. Auto ise cihaz RAM'ine göre belirlenir.")]
        public MemoryTier overrideTier = MemoryTier.Auto;

        [Header("Budgets per Tier (MB)")]
        [Tooltip("Low tier toplam asset bütçesi.")]
        [Min(64)] public int lowTierBudgetMB  = 128;

        [Tooltip("Medium tier toplam asset bütçesi.")]
        [Min(64)] public int mediumTierBudgetMB = 256;

        [Tooltip("High tier toplam asset bütçesi.")]
        [Min(64)] public int highTierBudgetMB  = 512;

        [Tooltip("Custom override bütçesi (overrideTier = Custom ise kullanılır).")]
        [Min(64)] public int customBudgetMB   = 256;

        [Header("Pool Memory Limits (MB)")]
        [Tooltip("Tüm pool'ların toplam estimated memory kullanım sınırı.")]
        [Min(32)] public int poolBudgetMB = 64;

        [Header("Pressure Thresholds")]
        public PressureThresholds thresholds = PressureThresholds.Default;

        [Header("Monitoring")]
        [Tooltip("Bellek izleme polling aralığı (saniye).")]
        [Min(0.1f)] public float monitorIntervalSeconds = 2f;

        [Tooltip("Her baskı tepkisi arasında geçmesi gereken minimum süre (saniye). Flood önleme.")]
        [Min(1f)] public float pressureCooldownSeconds = 5f;

        // ── Runtime API ──────────────────────────────────────────────

        /// <summary>Aktif bütçeyi byte cinsinden döndürür.</summary>
        public long GetBudgetBytes()
        {
            var activeTier = overrideTier == MemoryTier.Auto ? DetectAndApplyTier() : overrideTier;

            long mb = activeTier switch
            {
                MemoryTier.Low    => lowTierBudgetMB,
                MemoryTier.Medium => mediumTierBudgetMB,
                MemoryTier.High   => highTierBudgetMB,
                MemoryTier.Custom => customBudgetMB,
                _                 => customBudgetMB,
            };
            return mb * 1024L * 1024L;
        }

        public long GetPoolBudgetBytes() => poolBudgetMB * 1024L * 1024L;

        /// <summary>
        /// Cihaz RAM miktarına göre otomatik tier belirler ve uygular.
        /// </summary>
        public MemoryTier DetectAndApplyTier()
        {
            if (overrideTier != MemoryTier.Auto)
                return overrideTier;

            int ramMB = SystemInfo.systemMemorySize;

            MemoryTier detected = ramMB switch
            {
                < 2048  => MemoryTier.Low,
                < 4096  => MemoryTier.Medium,
                _       => MemoryTier.High,
            };

            overrideTier = detected;
            Debug.Log($"[MemoryBudget] Sistem RAM: {ramMB} MB → Tier: {detected}");
            return detected;
        }

        private void OnValidate()
        {
            if (thresholds.warningRatio >= thresholds.criticalRatio)
            {
                thresholds.warningRatio = thresholds.criticalRatio - 0.1f;
                Debug.LogWarning("[MemoryBudget] warning eşiği critical'dan büyük olamaz. Düzeltildi.");
            }

            if (thresholds.criticalRatio >= thresholds.emergencyRatio)
            {
                thresholds.criticalRatio = thresholds.emergencyRatio - 0.05f;
                Debug.LogWarning("[MemoryBudget] critical eşiği emergency'den büyük olamaz. Düzeltildi.");
            }
        }
    }
}
