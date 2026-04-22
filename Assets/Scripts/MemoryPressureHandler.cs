using System;
using System.Collections.Generic;
using UnityEngine;
using ResourceSystem.Addressables;

namespace ResourceSystem.Memory
{
    // ─────────────────────────────────────────────────────────────────
    //  PRESSURE RESPONSE CONFIG
    // ─────────────────────────────────────────────────────────────────

    [Serializable]
    public struct PressureResponseConfig
    {
        [Tooltip("Warning seviyesinde unload edilecek minimum öncelik.")]
        public LoadPriority warningUnloadMinPriority;

        [Tooltip("Critical seviyesinde unload edilecek minimum öncelik.")]
        public LoadPriority criticalUnloadMinPriority;

        [Tooltip("Emergency seviyesinde pool'lar trim edilsin mi?")]
        public bool emergencyTrimPools;

        [Tooltip("Emergency seviyesinde GC.Collect zorla çağrılsın mı?")]
        public bool emergencyForceGC;

        [Tooltip("Emergency seviyesinde Resources.UnloadUnusedAssets() çağrılsın mı?")]
        public bool emergencyUnloadUnused;

        public static PressureResponseConfig Default => new()
        {
            warningUnloadMinPriority  = LoadPriority.Preload,
            criticalUnloadMinPriority = LoadPriority.Low,
            emergencyTrimPools        = true,
            emergencyForceGC          = true,
            emergencyUnloadUnused     = true,
        };
    }

    // ─────────────────────────────────────────────────────────────────
    //  MEMORY PRESSURE HANDLER
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// MemoryMonitor'ün fırlattığı pressure event'lerine reaktif tepkiler veren sınıf.
    ///
    /// MemoryMonitor → MemoryPressureHandler → UnloadScheduler / PoolRegistry
    ///
    /// Kullanım:
    /// <code>
    /// var handler = new MemoryPressureHandler(monitor, scheduler, poolRegistry, config);
    /// handler.Enable();
    /// </code>
    /// </summary>
    public sealed class MemoryPressureHandler : IDisposable
    {
        // ── Dependencies ─────────────────────────────────────────────
        private readonly MemoryMonitor             _monitor;
        private readonly UnloadScheduler           _scheduler;
        private readonly Core.PoolRegistry         _poolRegistry;
        private readonly PressureResponseConfig    _config;

        // ── Custom response delegates ─────────────────────────────────
        private readonly List<(MemoryPressureLevel level, Action<MemorySample> action)>
            _customResponders = new();

        // ── State ────────────────────────────────────────────────────
        private bool _isEnabled;
        private bool _isDisposed;
        private int  _totalResponses;
        private int  _totalUnloaded;

        // ── Events ───────────────────────────────────────────────────
        public event Action<MemoryPressureLevel, int> OnResponseExecuted; // (level, unloadedCount)

        // ── Properties ───────────────────────────────────────────────
        public bool IsEnabled      => _isEnabled;
        public int  TotalResponses => _totalResponses;
        public int  TotalUnloaded  => _totalUnloaded;

        // ── Constructor ──────────────────────────────────────────────
        public MemoryPressureHandler(
            MemoryMonitor monitor,
            UnloadScheduler scheduler,
            Core.PoolRegistry poolRegistry = null,
            PressureResponseConfig? config  = null)
        {
            _monitor      = monitor      ?? throw new ArgumentNullException(nameof(monitor));
            _scheduler    = scheduler    ?? throw new ArgumentNullException(nameof(scheduler));
            _poolRegistry = poolRegistry;
            _config       = config ?? PressureResponseConfig.Default;
        }

        // ─────────────────────────────────────────────────────────────
        //  ENABLE / DISABLE
        // ─────────────────────────────────────────────────────────────

        public void Enable()
        {
            if (_isEnabled || _isDisposed) return;
            _isEnabled = true;
            _monitor.OnPressureChanged += HandlePressure;
        }

        public void Disable()
        {
            if (!_isEnabled) return;
            _isEnabled = false;
            _monitor.OnPressureChanged -= HandlePressure;
        }

        // ─────────────────────────────────────────────────────────────
        //  CUSTOM RESPONDERS
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Belirli bir pressure seviyesi için özel tepki ekle.
        /// Sistem tepkisinden SONRA çağrılır.
        /// </summary>
        public MemoryPressureHandler OnPressure(
            MemoryPressureLevel level,
            Action<MemorySample> action)
        {
            _customResponders.Add((level, action));
            return this;
        }

        // ─────────────────────────────────────────────────────────────
        //  CORE HANDLER
        // ─────────────────────────────────────────────────────────────

        private void HandlePressure(MemoryPressureLevel level, MemorySample sample)
        {
            if (!_isEnabled || _isDisposed) return;

            int unloaded = 0;

            switch (level)
            {
                case MemoryPressureLevel.Warning:
                    unloaded = RespondWarning(sample);
                    break;

                case MemoryPressureLevel.Critical:
                    unloaded = RespondCritical(sample);
                    break;

                case MemoryPressureLevel.Emergency:
                    unloaded = RespondEmergency(sample);
                    break;
            }

            _totalResponses++;
            _totalUnloaded += unloaded;

            OnResponseExecuted?.Invoke(level, unloaded);

            // Custom responders
            foreach (var (responseLevel, action) in _customResponders)
                if (responseLevel == level)
                    SafeInvoke(action, sample);
        }

        // ─────────────────────────────────────────────────────────────
        //  RESPONSE IMPLEMENTATIONS
        // ─────────────────────────────────────────────────────────────

        private int RespondWarning(MemorySample sample)
        {
            Debug.Log($"[PressureHandler] WARNING tepkisi. Ratio: {sample.BudgetRatio:P0}");
            return _scheduler.UnloadByPriority(_config.warningUnloadMinPriority);
        }

        private int RespondCritical(MemorySample sample)
        {
            Debug.LogWarning($"[PressureHandler] CRITICAL tepkisi. Ratio: {sample.BudgetRatio:P0}");

            int unloaded = _scheduler.UnloadByPriority(_config.criticalUnloadMinPriority);
            unloaded    += _scheduler.UnloadLRU(keepCount: 10);

            // Pool'ları da trim et
            _poolRegistry?.TrimAll(0);

            return unloaded;
        }

        private int RespondEmergency(MemorySample sample)
        {
            Debug.LogError($"[PressureHandler] EMERGENCY tepkisi! Ratio: {sample.BudgetRatio:P0}");

            // Tüm unload-eligible assetleri temizle
            int unloaded = _scheduler.UnloadAll(respectRefCount: true);

            if (_config.emergencyTrimPools)
                _poolRegistry?.TrimAll(0);

            if (_config.emergencyUnloadUnused)
                Resources.UnloadUnusedAssets();

            if (_config.emergencyForceGC)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
            }

            return unloaded;
        }

        private static void SafeInvoke(Action<MemorySample> action, MemorySample sample)
        {
            try   { action(sample); }
            catch (Exception ex) { Debug.LogError($"[PressureHandler] Custom responder hatası: {ex.Message}"); }
        }

        // ─────────────────────────────────────────────────────────────
        //  IDisposable
        // ─────────────────────────────────────────────────────────────

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            Disable();
            _customResponders.Clear();
        }
    }
}
