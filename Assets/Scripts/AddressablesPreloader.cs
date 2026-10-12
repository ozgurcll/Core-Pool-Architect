using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace ResourceSystem.Addressables
{
    // ─────────────────────────────────────────────────────────────────
    //  PRELOAD RESULT
    // ─────────────────────────────────────────────────────────────────

    public readonly struct PreloadResult
    {
        public readonly int   Succeeded;
        public readonly int   Failed;
        public readonly int   Skipped;
        public readonly float TotalMs;

        public bool FullSuccess => Failed == 0;
        public int  Total       => Succeeded + Failed + Skipped;

        public PreloadResult(int succeeded, int failed, int skipped, float totalMs)
        {
            Succeeded = succeeded;
            Failed    = failed;
            Skipped   = skipped;
            TotalMs   = totalMs;
        }

        public override string ToString() =>
            $"Preload: {Succeeded} OK / {Failed} FAIL / {Skipped} SKIP — {TotalMs:F0}ms";
    }

    // ─────────────────────────────────────────────────────────────────
    //  ADDRESSABLES PRELOADER
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// AssetManifestSO'ya göre toplu asset yükleme işlemini yürüten katman.
    ///
    /// Yükleme sırası:
    /// 1. Critical (sıralı, blocking)
    /// 2. High (paralel)
    /// 3. Normal (paralel, arka planda)
    /// 4. Low / Preload (arka planda, düşük öncelik)
    /// </summary>
    public sealed class AddressablesPreloader
    {
        // ── Dependencies ─────────────────────────────────────────────
        private readonly AddressablesLoader    _loader;
        private readonly AssetHandleTracker    _tracker;

        // ── Events ───────────────────────────────────────────────────
        public event Action<string>            OnEntryLoaded;     // key
        public event Action<string, string>    OnEntryFailed;     // (key, error)
        public event Action<PreloadResult>     OnPreloadComplete;

        // ── Constructor ──────────────────────────────────────────────
        public AddressablesPreloader(AddressablesLoader loader, AssetHandleTracker tracker)
        {
            _loader  = loader  ?? throw new ArgumentNullException(nameof(loader));
            _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
        }

        // ─────────────────────────────────────────────────────────────
        //  PRELOAD MANIFEST
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// AssetManifestSO'daki tüm preload entry'lerini yükler.
        /// Critical entry'ler sıralı yüklenir; diğerleri önceliğe göre batch'lenir.
        /// </summary>
        public async Task<PreloadResult> PreloadManifestAsync(
            AssetManifestSO manifest,
            IProgress<float> progress  = null,
            CancellationToken ct       = default,
            string groupTag            = null)
        {
            if (manifest == null)
                throw new ArgumentNullException(nameof(manifest));

            float startTime = Time.realtimeSinceStartup;
            int   succeeded = 0, failed = 0, skipped = 0;
            int   total     = 0;

            var preloadEntries = new List<ManifestEntry>(manifest.GetPreloadEntries(groupTag));
            total = preloadEntries.Count;

            if (total == 0)
            {
                progress?.Report(1f);
                return new PreloadResult(0, 0, 0, 0);
            }

            // Önceliğe göre gruplandır
            var groups = new Dictionary<LoadPriority, List<ManifestEntry>>();
            foreach (var e in preloadEntries)
            {
                if (!groups.TryGetValue(e.priority, out var list))
                    groups[e.priority] = list = new List<ManifestEntry>();
                list.Add(e);
            }

            int done = 0;

            // Critical → sıralı
            if (groups.TryGetValue(LoadPriority.Critical, out var criticals))
            {
                foreach (var entry in criticals)
                {
                    ct.ThrowIfCancellationRequested();

                    var (s, f, sk) = await LoadEntryAsync(entry, ct);
                    succeeded += s; failed += f; skipped += sk;
                    done++;
                    progress?.Report((float)done / total);

                    // Blocking entry başarısız olduysa ve failFast açıksa dur
                    if (f > 0 && entry.blocking && manifest.failFastOnCritical)
                    {
                        Debug.LogError($"[Preloader] Blocking asset yüklenemedi: {entry.key} — Preload iptal.");
                        var res = new PreloadResult(succeeded, failed + (total - done), skipped,
                                                    (Time.realtimeSinceStartup - startTime) * 1000f);
                        OnPreloadComplete?.Invoke(res);
                        return res;
                    }
                }
            }

            // High, Normal, Low, Preload → paralel batch'ler
            var remainingPriorities = new[] {
                LoadPriority.High, LoadPriority.Normal, LoadPriority.Low, LoadPriority.Preload
            };

            foreach (var priority in remainingPriorities)
            {
                if (!groups.TryGetValue(priority, out var batch)) continue;

                int chunkSize = manifest.concurrentLoadOverride > 0
                    ? manifest.concurrentLoadOverride
                    : batch.Count;

                for (int i = 0; i < batch.Count; i += chunkSize)
                {
                    int take = Math.Min(chunkSize, batch.Count - i);
                    var tasks = new List<Task<(int s, int f, int sk)>>(take);

                    for (int j = 0; j < take; j++)
                    {
                        var e = batch[i + j];
                        tasks.Add(LoadBatchEntryAsync(e));
                    }

                    var results = await Task.WhenAll(tasks);
                    foreach (var (s, f, sk) in results)
                    {
                        succeeded += s; failed += f; skipped += sk;
                    }
                }

                async Task<(int s, int f, int sk)> LoadBatchEntryAsync(ManifestEntry e)
                {
                    ct.ThrowIfCancellationRequested();
                    var result = await LoadEntryAsync(e, ct);
                    done++;
                    progress?.Report((float)done / total);
                    return result;
                }
            }

            float totalMs = (Time.realtimeSinceStartup - startTime) * 1000f;
            var finalResult = new PreloadResult(succeeded, failed, skipped, totalMs);

            Debug.Log($"[Preloader] {manifest.name}: {finalResult}");
            OnPreloadComplete?.Invoke(finalResult);
            progress?.Report(1f);

            return finalResult;
        }

        // ─────────────────────────────────────────────────────────────
        //  SCENE EXIT CLEANUP
        // ─────────────────────────────────────────────────────────────

        /// <summary>
        /// Sahne geçişinde manifest'teki unloadOnSceneExit=true assetleri serbest bırak.
        /// </summary>
        public int UnloadManifest(AssetManifestSO manifest)
        {
            int count = 0;
            foreach (var entry in manifest.GetExitEntries())
            {
                _tracker.Release(entry.key);
                count++;
            }

            Debug.Log($"[Preloader] Manifest unload: {count} asset serbest bırakıldı.");
            return count;
        }

        // ─────────────────────────────────────────────────────────────
        //  INTERNALS
        // ─────────────────────────────────────────────────────────────

        private async Task<(int succeeded, int failed, int skipped)> LoadEntryAsync(
            ManifestEntry entry,
            CancellationToken ct)
        {
            if (string.IsNullOrEmpty(entry.key)) return (0, 0, 1);

            // Zaten yüklüyse atla
            if (_tracker.IsLoaded(entry.key)) return (0, 0, 1);

            var assetEntry = _tracker.GetOrCreate(entry.key, entry.priority);
            var result     = await _loader.LoadAsync<UnityEngine.Object>(assetEntry, ct: ct);

            if (result.Success)
            {
                _tracker.MarkLoaded(assetEntry);
                OnEntryLoaded?.Invoke(entry.key);
                return (1, 0, 0);
            }

            Debug.LogError($"[Preloader] Yükleme başarısız: {entry.key} — {result.Error}");
            OnEntryFailed?.Invoke(entry.key, result.Error);
            return (0, 1, 0);
        }
    }
}
