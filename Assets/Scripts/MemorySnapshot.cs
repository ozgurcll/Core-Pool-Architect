using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Profiling;

namespace ResourceSystem.Diagnostics
{
    // ─────────────────────────────────────────────────────────────────
    //  MEMORY SNAPSHOT
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Belirli bir andaki sistem ve asset bellek durumunun tam görüntüsü.
    /// MemoryMonitor ve ResourceManager tarafından üretilir.
    /// </summary>
    public sealed class MemorySnapshot
    {
        // ── Identity ─────────────────────────────────────────────────
        public readonly Guid   Id        = Guid.NewGuid();
        public readonly float  Timestamp = Time.realtimeSinceStartup;
        public readonly int    FrameNumber = Time.frameCount;

        // ── System memory ────────────────────────────────────────────
        public long TotalAllocatedBytes  { get; init; }
        public long ManagedHeapBytes     { get; init; }
        public long NativeReservedBytes  { get; init; }
        public long NativeUnusedBytes    { get; init; }
        public long GfxDriverBytes       { get; init; }
        public int  SystemRamMB          { get; init; }

        // ── Asset budget ─────────────────────────────────────────────
        public long AssetBudgetBytes     { get; init; }
        public long AssetUsedBytes       { get; init; }
        public float BudgetRatio         => AssetBudgetBytes > 0
            ? Mathf.Clamp01((float)AssetUsedBytes / AssetBudgetBytes) : 0f;

        // ── Asset counts ─────────────────────────────────────────────
        public int LoadedAssetCount      { get; init; }
        public int LoadingAssetCount     { get; init; }
        public int FailedAssetCount      { get; init; }
        public int TotalActiveRefs       { get; init; }

        // ── Pool summary ─────────────────────────────────────────────
        public int PoolCount             { get; init; }
        public int PoolObjectsTotal      { get; init; }
        public int PoolObjectsInUse      { get; init; }

        // ── Pressure ─────────────────────────────────────────────────
        public Memory.MemoryPressureLevel PressureLevel { get; init; }

        // ── Per-asset breakdown (optional) ───────────────────────────
        public IReadOnlyList<AssetMemoryEntry> AssetBreakdown { get; init; }

        // ── Computed helpers ────────────────────────────────────────
        public long TotalAllocatedMB => TotalAllocatedBytes / (1024 * 1024);
        public long ManagedHeapMB    => ManagedHeapBytes    / (1024 * 1024);
        public long AssetUsedMB      => AssetUsedBytes      / (1024 * 1024);
        public long AssetBudgetMB    => AssetBudgetBytes    / (1024 * 1024);
        public long RemainingBudgetMB => (AssetBudgetBytes - AssetUsedBytes) / (1024 * 1024);

        public bool IsUnderPressure => PressureLevel >= Memory.MemoryPressureLevel.Warning;
        public bool IsCritical      => PressureLevel >= Memory.MemoryPressureLevel.Critical;

        // ─────────────────────────────────────────────────────────────
        //  FACTORY
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Anlık sistem verilerinden snapshot oluşturur.
        /// </summary>
        public static MemorySnapshot Capture(
            long assetBudget,
            long assetUsed,
            int loadedCount,
            int loadingCount,
            int failedCount,
            int activeRefs,
            int poolCount,
            int poolTotal,
            int poolInUse,
            Memory.MemoryPressureLevel pressure,
            IReadOnlyList<AssetMemoryEntry> breakdown = null)
        {
            return new MemorySnapshot
            {
                TotalAllocatedBytes = Profiler.GetTotalAllocatedMemoryLong(),
                ManagedHeapBytes    = GC.GetTotalMemory(false),
                NativeReservedBytes = Profiler.GetTotalReservedMemoryLong(),
                NativeUnusedBytes   = Profiler.GetTotalUnusedReservedMemoryLong(),
                GfxDriverBytes      = Profiler.GetAllocatedMemoryForGraphicsDriver(),
                SystemRamMB         = SystemInfo.systemMemorySize,

                AssetBudgetBytes    = assetBudget,
                AssetUsedBytes      = assetUsed,

                LoadedAssetCount    = loadedCount,
                LoadingAssetCount   = loadingCount,
                FailedAssetCount    = failedCount,
                TotalActiveRefs     = activeRefs,

                PoolCount           = poolCount,
                PoolObjectsTotal    = poolTotal,
                PoolObjectsInUse    = poolInUse,

                PressureLevel       = pressure,
                AssetBreakdown      = breakdown,
            };
        }

        // ─────────────────────────────────────────────────────────────
        //  DIFF
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// İki snapshot arasındaki farkı hesapla.
        /// Bellek sızıntısı tespiti için kullanılır.
        /// </summary>
        public MemorySnapshotDiff DiffWith(MemorySnapshot previous) =>
            new MemorySnapshotDiff(previous, this);

        public override string ToString() =>
            $"[Snapshot@{FrameNumber}] " +
            $"Total:{TotalAllocatedMB}MB | Managed:{ManagedHeapMB}MB | " +
            $"Assets:{AssetUsedMB}/{AssetBudgetMB}MB ({BudgetRatio:P0}) | " +
            $"Pressure:{PressureLevel}";
    }

    // ─────────────────────────────────────────────────────────────────
    //  ASSET MEMORY ENTRY
    // ─────────────────────────────────────────────────────────────────

    public readonly struct AssetMemoryEntry
    {
        public readonly string Key;
        public readonly long   Bytes;
        public readonly int    RefCount;
        public readonly Addressables.LoadPriority Priority;

        public long MB => Bytes / (1024 * 1024);

        public AssetMemoryEntry(string key, long bytes, int refCount,
                                Addressables.LoadPriority priority)
        {
            Key      = key;
            Bytes    = bytes;
            RefCount = refCount;
            Priority = priority;
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  SNAPSHOT DIFF
    // ─────────────────────────────────────────────────────────────────

    public readonly struct MemorySnapshotDiff
    {
        public readonly MemorySnapshot Before;
        public readonly MemorySnapshot After;

        public long ManagedHeapDeltaBytes =>
            After.ManagedHeapBytes - Before.ManagedHeapBytes;

        public long AssetUsedDeltaBytes =>
            After.AssetUsedBytes - Before.AssetUsedBytes;

        public int LoadedAssetDelta =>
            After.LoadedAssetCount - Before.LoadedAssetCount;

        public float TimeDeltaSeconds =>
            After.Timestamp - Before.Timestamp;

        /// <summary>Varsayılan sızıntı tespit eşiği (10 MB).</summary>
        public const long DefaultLeakThresholdBytes = 10 * 1024 * 1024;

        /// <summary>Varsayılan eşik ile şüpheli bellek sızıntısı kontrolü.</summary>
        public bool HasMemoryLeak => IsLeak(DefaultLeakThresholdBytes);

        /// <summary>Belirtilen eşik değeri ile bellek sızıntısı şüphesini test eder.</summary>
        public bool IsLeak(long thresholdBytes = DefaultLeakThresholdBytes)
            => ManagedHeapDeltaBytes > thresholdBytes;

        public MemorySnapshotDiff(MemorySnapshot before, MemorySnapshot after)
        {
            Before = before;
            After  = after;
        }

        public override string ToString() =>
            $"Diff [{Before.FrameNumber}→{After.FrameNumber}] " +
            $"ManagedΔ:{ManagedHeapDeltaBytes / 1024}KB | " +
            $"AssetsΔ:{AssetUsedDeltaBytes / 1024}KB | " +
            $"LoadedΔ:{LoadedAssetDelta} | " +
            $"Time:{TimeDeltaSeconds:F2}s" +
            (HasMemoryLeak ? " ⚠ LEAK?" : "");
    }
}
