using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using ResourceSystem.Core;
using ResourceSystem.Memory;
using ResourceSystem.Addressables;
using ResourceSystem.Diagnostics;

namespace ResourceSystem.Bootstrap
{
    /// <summary>
    /// Tüm ResourceSystem katmanlarını ayağa kaldıran ve birbirine bağlayan bootstrap bileşeni.
    ///
    /// Hierarchy'de bir GameObject'e ekleyin ve Inspector'dan yapılandırın.
    /// DontDestroyOnLoad opsiyoneldir; single-scene projelerde gerekli değildir.
    ///
    /// Başlatma sırası:
    /// 1. MemoryBudget tier detection
    /// 2. AddressablesLoader + AssetHandleTracker
    /// 3. PoolRegistry
    /// 4. MemoryMonitor başlat
    /// 5. MemoryPressureHandler bağla
    /// 6. İlk sahne manifest'ini preload et
    /// 7. Oyun başlangıç event'ini fırlat
    /// </summary>
    public sealed class ResourceSystemBootstrap : MonoBehaviour
    {
        // ── Inspector ────────────────────────────────────────────────
        [Header("Configuration")]
        [SerializeField] private MemoryBudget      memoryBudget;
        [SerializeField] private AssetManifestSO      initialManifest;

        [Header("Loader Settings")]
        [SerializeField] private LoaderConfig         loaderConfig = LoaderConfig.Default;

        [Header("Lifecycle")]
        [SerializeField] private bool dontDestroyOnLoad = true;
        [SerializeField] private bool autoStartMonitor  = true;

        [Header("Debug")]
        [SerializeField] private bool verboseBootstrap = true;

        // ── Public API (singleton) ───────────────────────────────────
        public static ResourceSystemBootstrap Instance { get; private set; }

        // ── Sub-systems (read-only public access) ────────────────────
        public AddressablesLoader    Loader      { get; private set; }
        public AssetHandleTracker    Tracker     { get; private set; }
        public AddressablesPreloader Preloader   { get; private set; }
        public PoolRegistry          Pools       { get; private set; }
        public MemoryMonitor         Monitor     { get; private set; }
        public MemoryPressureHandler Pressure    { get; private set; }
        public UnloadScheduler       Scheduler   { get; private set; }
        public ResourceProfiler      Profiler    { get; private set; }

        // ── State ────────────────────────────────────────────────────
        public bool  IsReady          { get; private set; }
        public float InitializationMs { get; private set; }

        // ── Events ───────────────────────────────────────────────────
        public static event Action              OnSystemReady;
        public static event Action<string>      OnInitError;

        private static TaskCompletionSource<bool> _readyTcs = new();

        // ─────────────────────────────────────────────────────────────
        //  UNITY LIFECYCLE
        // ─────────────────────────────────────────────────────────────

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }

            Instance = this;

            if (dontDestroyOnLoad)
                DontDestroyOnLoad(gameObject);

            InitializeCore();
        }

        private async void Start()
        {
            var cts = new CancellationTokenSource();

            try
            {
                await InitializeAsync(cts.Token);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[Bootstrap] Başlatma hatası: {ex.Message}");
                OnInitError?.Invoke(ex.Message);
            }
            finally
            {
                cts.Dispose();
            }
        }

        private void Update()
        {
            Profiler?.Tick();
        }

        private void OnDestroy()
        {
            Shutdown();
        }

        // ─────────────────────────────────────────────────────────────
        //  INIT
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Senkron çekirdek sistemleri ilklendirir (Awake aşamasında otomatik çağrılır).
        /// </summary>
        public void InitializeCore()
        {
            if (Loader != null) return;

            // 1. Memory budget
            var budget = memoryBudget ?? ScriptableObject.CreateInstance<MemoryBudget>();
            budget.DetectAndApplyTier();
            Log($"Memory tier belirlendi. Bütçe: {budget.GetBudgetBytes() / (1024 * 1024)}MB");

            // 2. Addressables katmanı
            Loader  = new AddressablesLoader(loaderConfig);
            Tracker = new AssetHandleTracker(Loader);
            Log("AddressablesLoader hazır.");

            // 3. Preloader
            Preloader = new AddressablesPreloader(Loader, Tracker);
            Preloader.OnEntryLoaded  += key => Log($"  ✓ {key}");
            Preloader.OnEntryFailed  += (key, err) => Debug.LogError($"  ✗ {key}: {err}");

            // 4. Pool registry
            Pools = new PoolRegistry(transform);
            Log("PoolRegistry hazır.");

            // 5. Unload scheduler
            Scheduler = new UnloadScheduler(
                entryProvider: Tracker.GetAll,
                unloadAction:  key => Tracker.Unload(key));

            // 6. Memory monitor
            Monitor = new MemoryMonitor(
                budget,
                assetBytesProvider: () => Tracker.TotalEstimatedBytes);

            // 7. Pressure handler
            Pressure = new MemoryPressureHandler(Monitor, Scheduler, Pools);
            Pressure.Enable();
            Log("MemoryPressureHandler aktif.");

            // 8. Profiler
            Profiler = new ResourceProfiler();

            // 9. Monitor başlat
            if (autoStartMonitor)
            {
                Monitor.Start();
                Log("MemoryMonitor başlatıldı.");
            }
        }

        public async Task InitializeAsync(CancellationToken ct = default)
        {
            float startTime = Time.realtimeSinceStartup;
            Log("Başlatılıyor...");

            InitializeCore();

            // 10. İlk manifest preload
            if (initialManifest != null)
            {
                Log($"Initial manifest yükleniyor: {initialManifest.name}");
                var result = await Preloader.PreloadManifestAsync(initialManifest, ct: ct);
                Log($"Manifest sonucu: {result}");
            }

            // Hazır
            IsReady           = true;
            InitializationMs  = (Time.realtimeSinceStartup - startTime) * 1000f;

            _readyTcs.TrySetResult(true);
            Log($"Sistem hazır. Başlatma süresi: {InitializationMs:F0}ms");
            OnSystemReady?.Invoke();
        }

        // ─────────────────────────────────────────────────────────────
        //  SHUTDOWN
        // ─────────────────────────────────────────────────────────────

        public void Shutdown()
        {
            Log("Kapatılıyor...");

            Pressure?.Dispose();
            Monitor?.Dispose();
            Pools?.Dispose();
            Tracker?.UnloadAll();
            Loader?.Dispose();
            Profiler?.Dispose();

            IsReady   = false;
            Instance  = null;
            _readyTcs = new TaskCompletionSource<bool>();

            Log("Sistem kapatıldı.");
        }

        // ─────────────────────────────────────────────────────────────
        //  CONVENIENCE API
        // ─────────────────────────────────────────────────────────────

        /// <summary>Global olarak ResourceSystem hazır olana kadar bekler.</summary>
        public static async Task WhenReadyAsync(CancellationToken ct = default)
        {
            if (Instance != null && Instance.IsReady) return;
            using (ct.Register(() => _readyTcs.TrySetCanceled()))
            {
                await _readyTcs.Task;
            }
        }

        /// <summary>Sistem hazır değilse bekle.</summary>
        public async Task WaitUntilReadyAsync(CancellationToken ct = default)
        {
            if (IsReady) return;
            using (ct.Register(() => _readyTcs.TrySetCanceled()))
            {
                await _readyTcs.Task;
            }
        }

        private void Log(string msg)
        {
            if (verboseBootstrap)
                Debug.Log($"[Bootstrap] {msg}");
        }
    }
}
