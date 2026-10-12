using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Profiling;

namespace ResourceSystem.Diagnostics
{
    // ─────────────────────────────────────────────────────────────────
    //  FRAME PROFILE RECORD
    // ─────────────────────────────────────────────────────────────────

    public readonly struct FrameProfileRecord
    {
        public readonly int   FrameNumber;
        public readonly float Timestamp;
        public readonly float DeltaTime;

        // Pool metrics
        public readonly int   TotalPoolObjects;
        public readonly int   TotalPoolInUse;
        public readonly int   SpawnsThisFrame;
        public readonly int   ReleasesThisFrame;

        // Memory metrics
        public readonly long  ManagedHeapBytes;
        public readonly long  NativeAllocBytes;
        public readonly long  GfxDriverBytes;

        public float PoolUtilization =>
            TotalPoolObjects > 0 ? (float)TotalPoolInUse / TotalPoolObjects : 0f;

        public long  ManagedHeapMB  => ManagedHeapBytes  / (1024 * 1024);
        public long  NativeAllocMB  => NativeAllocBytes   / (1024 * 1024);

        public FrameProfileRecord(
            int frame, float time, float dt,
            int totalObjects, int inUse, int spawns, int releases,
            long managed, long native, long gfx)
        {
            FrameNumber       = frame;
            Timestamp         = time;
            DeltaTime         = dt;
            TotalPoolObjects  = totalObjects;
            TotalPoolInUse    = inUse;
            SpawnsThisFrame   = spawns;
            ReleasesThisFrame = releases;
            ManagedHeapBytes  = managed;
            NativeAllocBytes  = native;
            GfxDriverBytes    = gfx;
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  RESOURCE PROFILER
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Her frame'de pool ve bellek verisi toplayarak ring buffer'a kaydeden profiler.
    /// Editor window ve runtime overlay grafikleri için veri kaynağı.
    ///
    /// Kullanım:
    /// Bir MonoBehaviour'dan Update() içinde Tick() çağrın.
    /// </summary>
    public sealed class ResourceProfiler : IDisposable
    {
        // ── Config ───────────────────────────────────────────────────
        public int HistorySize    { get; set; } = 300;   // ~5 saniye @60fps
        public bool IsEnabled     { get; set; } = true;
        public bool TrackGfxMemory { get; set; } = false; // GPU query pahalı olabilir

        // ── Ring buffer ──────────────────────────────────────────────
        private readonly Queue<FrameProfileRecord> _frames = new();

        // ── Per-frame accumulators ───────────────────────────────────
        private int _spawnsThisFrame;
        private int _releasesThisFrame;
        private int _lastFrameNumber = -1;
        private readonly bool _autoHookPoolDiagnostics;

        // ── Events ───────────────────────────────────────────────────
        public event Action<FrameProfileRecord> OnFrameRecorded;

        // ── Properties ───────────────────────────────────────────────
        public IReadOnlyCollection<FrameProfileRecord> Frames     => _frames;
        public FrameProfileRecord                      LastFrame  { get; private set; }
        public int                                     FrameCount => _frames.Count;

        public ResourceProfiler(bool autoHookPoolDiagnostics = true)
        {
            _autoHookPoolDiagnostics = autoHookPoolDiagnostics;
            if (_autoHookPoolDiagnostics)
            {
                PoolDiagnostics.OnGlobalSpawned  += OnGlobalSpawned;
                PoolDiagnostics.OnGlobalReleased += OnGlobalReleased;
            }
        }

        private void OnGlobalSpawned(string _)  => NotifySpawn();
        private void OnGlobalReleased(string _) => NotifyRelease();

        public void Dispose()
        {
            if (_autoHookPoolDiagnostics)
            {
                PoolDiagnostics.OnGlobalSpawned  -= OnGlobalSpawned;
                PoolDiagnostics.OnGlobalReleased -= OnGlobalReleased;
            }
        }

        // ─────────────────────────────────────────────────────────────
        //  ACCUMULATOR  (GenericObjectPool event'lerinden beslenir)
        // ─────────────────────────────────────────────────────────────

        public void NotifySpawn()   => _spawnsThisFrame++;
        public void NotifyRelease() => _releasesThisFrame++;

        // ─────────────────────────────────────────────────────────────
        //  TICK  (Update() içinden çağrılır)
        // ─────────────────────────────────────────────────────────────

        public void Tick()
        {
            if (!IsEnabled) return;

            int frame = Time.frameCount;
            if (frame == _lastFrameNumber) return; // Aynı frame'de çift kayıt önle
            _lastFrameNumber = frame;

            var snapshot = PoolDiagnostics.TakeSnapshot();

            long gfx = TrackGfxMemory
                ? Profiler.GetAllocatedMemoryForGraphicsDriver()
                : 0;

            var record = new FrameProfileRecord(
                frame:        frame,
                time:         Time.realtimeSinceStartup,
                dt:           Time.deltaTime,
                totalObjects: snapshot.TotalObjects,
                inUse:        snapshot.TotalInUse,
                spawns:       _spawnsThisFrame,
                releases:     _releasesThisFrame,
                managed:      GC.GetTotalMemory(false),
                native:       Profiler.GetTotalAllocatedMemoryLong(),
                gfx:          gfx
            );

            _spawnsThisFrame   = 0;
            _releasesThisFrame = 0;

            AddRecord(record);
            LastFrame = record;
            OnFrameRecorded?.Invoke(record);
        }

        // ─────────────────────────────────────────────────────────────
        //  ANALYSIS
        // ─────────────────────────────────────────────────────────────

        /// <summary>Son N frame için ortalama spawn/frame değerini döndürür.</summary>
        public float GetAverageSpawnsPerFrame(int lastN = 60)
        {
            if (_frames.Count == 0) return 0f;
            var list = new List<FrameProfileRecord>(_frames);
            int take = Mathf.Min(lastN, list.Count);
            float sum = 0;
            for (int i = list.Count - take; i < list.Count; i++)
                sum += list[i].SpawnsThisFrame;
            return sum / take;
        }

        /// <summary>Son N frame'de tepe bellek kullanımını döndürür (bytes).</summary>
        public long GetPeakManagedMemory(int lastN = 60)
        {
            if (_frames.Count == 0) return 0;
            var list = new List<FrameProfileRecord>(_frames);
            int take = Mathf.Min(lastN, list.Count);
            long peak = 0;
            for (int i = list.Count - take; i < list.Count; i++)
                if (list[i].ManagedHeapBytes > peak) peak = list[i].ManagedHeapBytes;
            return peak;
        }

        /// <summary>Mevcut frame verilerini CSV formatında döndürür (export için).</summary>
        public string ExportCSV()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("Frame,Time,DeltaTime,TotalObjects,InUse,Spawns,Releases,ManagedMB,NativeMB");

            foreach (var f in _frames)
            {
                sb.AppendLine(
                    $"{f.FrameNumber},{f.Timestamp:F3},{f.DeltaTime:F4}," +
                    $"{f.TotalPoolObjects},{f.TotalPoolInUse}," +
                    $"{f.SpawnsThisFrame},{f.ReleasesThisFrame}," +
                    $"{f.ManagedHeapMB},{f.NativeAllocMB}");
            }

            return sb.ToString();
        }

        /// <summary>Tüm kaydı temizle.</summary>
        public void Clear() => _frames.Clear();

        // ─────────────────────────────────────────────────────────────
        //  INTERNALS
        // ─────────────────────────────────────────────────────────────

        private void AddRecord(FrameProfileRecord record)
        {
            if (_frames.Count >= HistorySize)
                _frames.Dequeue();
            _frames.Enqueue(record);
        }
    }
}
