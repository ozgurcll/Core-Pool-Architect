using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;
using UnityEngine.SceneManagement;
using ResourceSystem.Addressables;

namespace ResourceSystem.Bootstrap
{
    // ─────────────────────────────────────────────────────────────────
    //  SCENE LOAD OPTIONS
    // ─────────────────────────────────────────────────────────────────

    public sealed class SceneLoadOptions
    {
        /// <summary>Yükleme modu (Additive veya Single).</summary>
        public LoadSceneMode LoadMode { get; set; } = LoadSceneMode.Single;

        /// <summary>
        /// Sahne aktivasyonunu asset preload bitene kadar ertele.
        /// True ise sahne 90%'da bekler, preload tamamlanınca aktive edilir.
        /// </summary>
        public bool WaitForPreload { get; set; } = true;

        /// <summary>Geçiş sırasında minimum gösterilecek yükleme süresi (ms). UX için.</summary>
        public int MinLoadingScreenMs { get; set; } = 500;

        /// <summary>Önceki sahnenin manifest'i unload edilsin mi?</summary>
        public bool UnloadPreviousManifest { get; set; } = true;

        /// <summary>Geçiş öncesi pool'lar trim edilsin mi?</summary>
        public bool TrimPoolsOnTransition { get; set; } = true;

        public static SceneLoadOptions Default => new();
    }

    // ─────────────────────────────────────────────────────────────────
    //  SCENE LOAD PROGRESS
    // ─────────────────────────────────────────────────────────────────

    public sealed class SceneLoadProgress
    {
        public float UnloadProgress  { get; internal set; }   // 0..1
        public float AssetProgress   { get; internal set; }   // 0..1
        public float SceneProgress   { get; internal set; }   // 0..1
        public string CurrentStep    { get; internal set; }

        /// <summary>Ağırlıklı toplam ilerleme (0..1).</summary>
        public float TotalProgress =>
            UnloadProgress * 0.1f +
            AssetProgress  * 0.6f +
            SceneProgress  * 0.3f;
    }

    // ─────────────────────────────────────────────────────────────────
    //  SCENE RESOURCE LOADER
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Sahne geçişlerini kaynak yönetimiyle entegre eden katman.
    ///
    /// Adımlar:
    /// 1. Önceki sahnenin manifest'ini unload et
    /// 2. Pool'ları trim et
    /// 3. Yeni sahnenin manifest asset'lerini preload et
    /// 4. Sahneyi async yükle (allowSceneActivation = false ile beklet)
    /// 5. Preload tamamlanınca sahneyi aktive et
    ///
    /// Kullanım:
    /// <code>
    /// var loader = new SceneResourceLoader(bootstrap);
    /// var progress = new SceneLoadProgress();
    /// await loader.LoadSceneAsync("GameLevel_01", manifest, progress, ct);
    /// </code>
    /// </summary>
    public sealed class SceneResourceLoader
    {
        // ── Dependencies ─────────────────────────────────────────────
        private readonly ResourceSystemBootstrap _bootstrap;

        // ── State ────────────────────────────────────────────────────
        private AssetManifestSO _currentManifest;
        private bool            _isLoading;

        // ── Events ───────────────────────────────────────────────────
        public event Action<string>              OnSceneLoadStarted;
        public event Action<string>              OnSceneLoadCompleted;
        public event Action<string, string>      OnSceneLoadFailed;
        public event Action<SceneLoadProgress>   OnProgressUpdated;

        // ── Properties ───────────────────────────────────────────────
        public bool IsLoading => _isLoading;

        // ── Constructor ──────────────────────────────────────────────
        public SceneResourceLoader(ResourceSystemBootstrap bootstrap)
        {
            _bootstrap = bootstrap ?? throw new ArgumentNullException(nameof(bootstrap));
        }

        // ─────────────────────────────────────────────────────────────
        //  LOAD SCENE
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Manifest-driven sahne geçişini yürütür.
        /// progress nesnesi tüm aşamalarda güncellenir.
        /// </summary>
        public async Task LoadSceneAsync(
            string sceneName,
            AssetManifestSO nextManifest,
            SceneLoadProgress progress      = null,
            SceneLoadOptions options        = null,
            CancellationToken ct            = default)
        {
            if (_isLoading)
                throw new InvalidOperationException("[SceneLoader] Zaten bir yükleme işlemi aktif.");

            options  ??= SceneLoadOptions.Default;
            progress ??= new SceneLoadProgress();

            _isLoading = true;
            OnSceneLoadStarted?.Invoke(sceneName);

            float startTime = Time.realtimeSinceStartup;

            try
            {
                // ── Adım 1: Önceki manifest unload ───────────────────
                if (options.UnloadPreviousManifest && _currentManifest != null)
                {
                    progress.CurrentStep = "Önceki sahne temizleniyor...";
                    NotifyProgress(progress);

                    _bootstrap.Preloader.UnloadManifest(_currentManifest);
                    progress.UnloadProgress = 1f;
                    NotifyProgress(progress);
                }

                // ── Adım 2: Pool trim ─────────────────────────────────
                if (options.TrimPoolsOnTransition)
                {
                    progress.CurrentStep = "Havuzlar temizleniyor...";
                    _bootstrap.Pools.TrimAll(0);
                    _bootstrap.Pools.TrimIdleAll();
                }

                // ── Adım 3: Yeni manifest preload ────────────────────
                if (nextManifest != null)
                {
                    progress.CurrentStep = $"Asset'ler yükleniyor: {nextManifest.name}";
                    NotifyProgress(progress);

                    var assetProgress = new Progress<float>(p =>
                    {
                        progress.AssetProgress = p;
                        NotifyProgress(progress);
                    });

                    var result = await _bootstrap.Preloader.PreloadManifestAsync(
                        nextManifest, assetProgress, ct);

                    if (!result.FullSuccess)
                        Debug.LogWarning($"[SceneLoader] {result.Failed} asset yüklenemedi: {sceneName}");
                }
                else
                {
                    progress.AssetProgress = 1f;
                }

                // ── Adım 4: Minimum loading screen süresi ─────────────
                float elapsed = (Time.realtimeSinceStartup - startTime) * 1000f;
                if (elapsed < options.MinLoadingScreenMs)
                {
                    int remaining = options.MinLoadingScreenMs - (int)elapsed;
                    await Task.Delay(remaining, ct);
                }

                // ── Adım 5: Scene async yükle ────────────────────────
                progress.CurrentStep = $"Sahne yükleniyor: {sceneName}";
                NotifyProgress(progress);

                var sceneOp = SceneManager.LoadSceneAsync(sceneName, options.LoadMode);

                if (options.WaitForPreload)
                    sceneOp.allowSceneActivation = false;

                while (!sceneOp.isDone)
                {
                    ct.ThrowIfCancellationRequested();

                    // Unity'nin progress'i 0.9'da durur allowSceneActivation=false iken
                    float normalizedProgress = options.WaitForPreload
                        ? Mathf.Clamp01(sceneOp.progress / 0.9f)
                        : sceneOp.progress;

                    progress.SceneProgress = normalizedProgress;
                    NotifyProgress(progress);

                    // Preload bitti, sahneyi aktive et
                    if (!sceneOp.allowSceneActivation && sceneOp.progress >= 0.9f)
                        sceneOp.allowSceneActivation = true;

                    await Task.Yield();
                }

                // ── Tamamlandı ────────────────────────────────────────
                progress.SceneProgress = 1f;
                progress.CurrentStep   = "Hazır!";
                NotifyProgress(progress);

                _currentManifest = nextManifest;

                float totalMs = (Time.realtimeSinceStartup - startTime) * 1000f;
                Debug.Log($"[SceneLoader] '{sceneName}' yüklendi. Süre: {totalMs:F0}ms");
                OnSceneLoadCompleted?.Invoke(sceneName);
            }
            catch (OperationCanceledException)
            {
                Debug.LogWarning($"[SceneLoader] '{sceneName}' yükleme iptal edildi.");
                throw;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[SceneLoader] '{sceneName}' yükleme hatası: {ex.Message}");
                OnSceneLoadFailed?.Invoke(sceneName, ex.Message);
                throw;
            }
            finally
            {
                _isLoading = false;
            }
        }

        // ─────────────────────────────────────────────────────────────
        //  ADDITIVE SCENE HELPERS
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Additive mod ile bir sahneyi yükler (çoklu sahne setup için).
        /// </summary>
        public Task LoadAdditiveAsync(
            string sceneName,
            AssetManifestSO manifest = null,
            CancellationToken ct     = default)
            => LoadSceneAsync(sceneName, manifest,
               options: new SceneLoadOptions
               {
                   LoadMode              = LoadSceneMode.Additive,
                   UnloadPreviousManifest = false,
                   TrimPoolsOnTransition  = false,
               }, ct: ct);

        /// <summary>
        /// Additive yüklenen sahneyi unload et.
        /// </summary>
        public async Task UnloadAdditiveAsync(string sceneName, AssetManifestSO manifest = null)
        {
            if (manifest != null)
                _bootstrap.Preloader.UnloadManifest(manifest);

            var op = SceneManager.UnloadSceneAsync(sceneName);
            while (!op.isDone)
                await Task.Yield();
        }

        // ─────────────────────────────────────────────────────────────
        //  INTERNALS
        // ─────────────────────────────────────────────────────────────

        private void NotifyProgress(SceneLoadProgress progress)
            => OnProgressUpdated?.Invoke(progress);
    }
}
