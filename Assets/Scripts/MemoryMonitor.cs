using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.Profiling;

namespace ResourceSystem.Memory
{
    // ─────────────────────────────────────────────────────────────────
    //  MEMORY SAMPLE
    // ─────────────────────────────────────────────────────────────────

    public readonly struct MemorySample
    {
        public readonly long   TotalAllocated;      // Toplam Unity allocations
        public readonly long   ManagedHeap;          // C# managed heap
        public readonly long   NativeUnused;         // Unity native unused
        public readonly long   AssetBudgetUsed;      // ResourceManager'ın takip ettiği
        public readonly float  Timestamp;
        public readonly float  BudgetRatio;          // 0..1

        public MemorySample(long total, long managed, long nativeUnused,
                            long assetBudgetUsed, long budget, float time)
        {
            TotalAllocated  = total;
            ManagedHeap     = managed;
            NativeUnused    = nativeUnused;
            AssetBudgetUsed = assetBudgetUsed;
            BudgetRatio     = budget > 0 ? Mathf.Clamp01((float)assetBudgetUsed / budget) : 0f;
            Timestamp       = time;
        }

        public long TotalMB        => TotalAllocated  / (1024 * 1024);
        public long ManagedMB      => ManagedHeap      / (1024 * 1024);
        public long AssetBudgetMB  => AssetBudgetUsed  / (1024 * 1024);

        public override string ToString() =>
            $"Total:{TotalMB}MB | Managed:{ManagedMB}MB | Assets:{AssetBudgetMB}MB ({BudgetRatio:P0})";
    }

    // ─────────────────────────────────────────────────────────────────
    //  MEMORY PRESSURE LEVEL
    // ─────────────────────────────────────────────────────────────────

    public enum MemoryPressureLevel
    {
        Normal    = 0,
        Warning   = 1,
        Critical  = 2,
        Emergency = 3,
    }

    // ─────────────────────────────────────────────────────────────────
    //  MEMORY MONITOR
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Arka planda sürekli çalışarak Unity ve asset bellek kullanımını izler.
    /// Eşik geçişlerinde event fırlatır, örnekleme geçmişini tutar.
    ///
    /// Kullanım:
    /// <code>
    /// var monitor = new MemoryMonitor(budgetSO);
    /// monitor.OnPressureChanged += (level, sample) => HandlePressure(level, sample);
    /// monitor.Start();
    /// </code>
    /// </summary>
    public sealed class MemoryMonitor : IDisposable
    {
        // ── Dependencies ─────────────────────────────────────────────
        private readonly MemoryBudget           _budget;
        private readonly Func<long>               _assetBytesProvider; // ResourceManager'dan beslenir

        // ── State ────────────────────────────────────────────────────
        private CancellationTokenSource          _cts;
        private readonly Queue<MemorySample>     _history;
        private readonly int                     _maxHistorySize;
        private MemoryPressureLevel              _currentLevel = MemoryPressureLevel.Normal;
        private float                            _lastPressureTime = float.NegativeInfinity;
        private bool                             _isRunning;
        private bool                             _isDisposed;

        // ── Events ───────────────────────────────────────────────────

        /// <summary>Yeni örnek alındığında (polling interval'inde).</summary>
        public event Action<MemorySample>                        OnSample;

        /// <summary>Baskı seviyesi değiştiğinde (Normal→Warning, Warning→Critical vb.).</summary>
        public event Action<MemoryPressureLevel, MemorySample>   OnPressureChanged;

        /// <summary>Baskı seviyesi düştüğünde (Critical→Warning gibi).</summary>
        public event Action<MemoryPressureLevel>                  OnPressureRelieved;

        // ── Properties ───────────────────────────────────────────────
        public bool                IsRunning       => _isRunning;
        public MemoryPressureLevel CurrentLevel    => _currentLevel;
        public MemorySample        LastSample      { get; private set; }
        public IReadOnlyCollection<MemorySample> History => _history;

        // ── Constructor ──────────────────────────────────────────────
        public MemoryMonitor(
            MemoryBudget budget,
            Func<long> assetBytesProvider = null,
            int historySize               = 60)
        {
            _budget              = budget ?? throw new ArgumentNullException(nameof(budget));
            _assetBytesProvider  = assetBytesProvider ?? (() => 0L);
            _maxHistorySize      = historySize;
            _history             = new Queue<MemorySample>(historySize);
        }

        // ─────────────────────────────────────────────────────────────
        //  START / STOP
        // ─────────────────────────────────────────────────────────────

        public void Start()
        {
            if (_isRunning || _isDisposed) return;
            _isRunning = true;
            _cts       = new CancellationTokenSource();
            _ = MonitorLoopAsync(_cts.Token);
        }

        public void Stop()
        {
            if (!_isRunning) return;
            _isRunning = false;
            _cts?.Cancel();
        }

        // ─────────────────────────────────────────────────────────────
        //  SAMPLE (tek seferlik)
        // ─────────────────────────────────────────────────────────────

        /// <summary>Anlık bellek örneği al (monitor çalışmıyor olsa da kullanılabilir).</summary>
        public MemorySample TakeSample()
        {
            long budget     = _budget.GetBudgetBytes();
            long assetBytes = _assetBytesProvider();

            var sample = new MemorySample(
                total:          Profiler.GetTotalAllocatedMemoryLong(),
                managed:        GC.GetTotalMemory(false),
                nativeUnused:   Profiler.GetTotalUnusedReservedMemoryLong(),
                assetBudgetUsed: assetBytes,
                budget:         budget,
                time:           Time.realtimeSinceStartup
            );

            AddToHistory(sample);
            LastSample = sample;
            return sample;
        }

        // ─────────────────────────────────────────────────────────────
        //  TREND ANALYSIS
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Son N örnekteki ortalama bellek artış hızını byte/saniye olarak döndürür.
        /// Negatif değer = bellek azalıyor.
        /// </summary>
        public float GetMemoryTrendBytesPerSecond(int lastNSamples = 10)
        {
            if (_history.Count < 2) return 0f;

            var samples = new List<MemorySample>(_history);
            int start   = Mathf.Max(0, samples.Count - lastNSamples);

            float dt     = samples[^1].Timestamp - samples[start].Timestamp;
            if (dt <= 0) return 0f;

            long  dBytes = samples[^1].TotalAllocated - samples[start].TotalAllocated;
            return dBytes / dt;
        }

        /// <summary>
        /// Mevcut artış hızıyla bütçenin kaç saniyede dolacağını tahmin eder.
        /// Sonsuzluk = artış yok.
        /// </summary>
        public float EstimateSecondsUntilBudgetFull()
        {
            var sample    = LastSample;
            float trendBps = GetMemoryTrendBytesPerSecond();
            if (trendBps <= 0) return float.PositiveInfinity;

            long budget   = _budget.GetBudgetBytes();
            long remaining = budget - sample.AssetBudgetUsed;
            return remaining / trendBps;
        }

        // ─────────────────────────────────────────────────────────────
        //  INTERNALS
        // ─────────────────────────────────────────────────────────────

        private async Task MonitorLoopAsync(CancellationToken ct)
        {
            float interval = _budget.monitorIntervalSeconds;

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(interval), ct);

                    var sample = TakeSample();
                    OnSample?.Invoke(sample);
                    EvaluatePressure(sample);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Debug.LogError($"[MemoryMonitor] Loop hatası: {ex.Message}");
                }
            }

            _isRunning = false;
        }

        internal void EvaluatePressure(MemorySample sample)
        {
            var thresholds = _budget.thresholds;
            float ratio    = sample.BudgetRatio;

            MemoryPressureLevel newLevel = ratio switch
            {
                _ when ratio >= thresholds.emergencyRatio => MemoryPressureLevel.Emergency,
                _ when ratio >= thresholds.criticalRatio  => MemoryPressureLevel.Critical,
                _ when ratio >= thresholds.warningRatio   => MemoryPressureLevel.Warning,
                _                                          => MemoryPressureLevel.Normal,
            };

            if (newLevel == _currentLevel) return;

            bool increasing = newLevel > _currentLevel;

            // Cooldown — aynı tepkiyi çok sık tetikleme
            if (increasing)
            {
                float now = Time.realtimeSinceStartup;
                bool isEmergencyOrCriticalEscalation = newLevel == MemoryPressureLevel.Emergency ||
                                                      (newLevel == MemoryPressureLevel.Critical && _currentLevel < MemoryPressureLevel.Critical);

                // Acil durumlar (Emergency / Critical sıçraması) cooldown tarafından engellenmez
                if (!isEmergencyOrCriticalEscalation)
                {
                    if (now - _lastPressureTime < _budget.pressureCooldownSeconds) return;
                }

                _lastPressureTime = now;
            }

            var prev = _currentLevel;
            _currentLevel = newLevel;

            if (increasing)
            {
                Debug.LogWarning($"[MemoryMonitor] Baskı artıyor: {prev} → {newLevel} | {sample}");
                OnPressureChanged?.Invoke(newLevel, sample);
            }
            else
            {
                Debug.Log($"[MemoryMonitor] Baskı azaldı: {prev} → {newLevel}");
                OnPressureRelieved?.Invoke(newLevel);
            }
        }

        private void AddToHistory(MemorySample sample)
        {
            if (_history.Count >= _maxHistorySize)
                _history.Dequeue();
            _history.Enqueue(sample);
        }

        public void Dispose()
        {
            if (_isDisposed) return;
            _isDisposed = true;
            Stop();
            _cts?.Dispose();
        }
    }
}
