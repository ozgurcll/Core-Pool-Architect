using System;
using System.Collections.Generic;
using UnityEngine;

namespace ResourceSystem.Addressables
{
    // ─────────────────────────────────────────────────────────────────
    //  MANIFEST ENTRY
    // ─────────────────────────────────────────────────────────────────

    [Serializable]
    public sealed class ManifestEntry
    {
        [Tooltip("Addressables key veya label.")]
        public string key;

        [Tooltip("Asset'in yükleme önceliği.")]
        public LoadPriority priority = LoadPriority.Normal;

        [Tooltip("Sahne yüklenirken bu asset yüklensin mi?")]
        public bool preloadOnSceneLoad = true;

        [Tooltip("Sahne geçişinde otomatik unload edilsin mi?")]
        public bool unloadOnSceneExit = true;

        [Tooltip("Bu asset eksikse sahne yüklenmesini engelle.")]
        public bool blocking = false;

        [Tooltip("İsteğe bağlı grup etiketi (organizasyon için).")]
        public string groupTag;
    }

    // ─────────────────────────────────────────────────────────────────
    //  ASSET MANIFEST SO
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Bir sahnenin ihtiyaç duyduğu asset'leri ve yükleme parametrelerini tanımlayan ScriptableObject.
    ///
    /// Her sahne için ayrı bir manifest oluşturun:
    /// Create > ResourceSystem > Asset Manifest
    ///
    /// Kullanım:
    /// <code>
    /// // Inspector'da manifest'i ResourceSystemBootstrap'e atayın
    /// // veya runtime'da:
    /// await resourceManager.PreloadManifestAsync(manifest, progress, ct);
    /// </code>
    /// </summary>
    [CreateAssetMenu(
        menuName = "ResourceSystem/Asset Manifest",
        fileName = "AssetManifest_SceneName",
        order    = 12)]
    public sealed class AssetManifestSO : ScriptableObject
    {
        [Header("Identity")]
        [Tooltip("Bu manifest'in ait olduğu sahne adı (otomatik eşleştirme için).")]
        public string sceneName;

        [Tooltip("Manifest versiyonu — büyük değişikliklerde artırın.")]
        public int version = 1;

        [Header("Entries")]
        [Tooltip("Bu sahnenin kullanacağı asset listesi.")]
        public List<ManifestEntry> entries = new();

        [Header("Load Settings")]
        [Tooltip("Paralel yükleme maksimum thread sayısı. 0 = loader default.")]
        [Range(0, 16)] public int concurrentLoadOverride = 0;

        [Tooltip("Critical asset'ler yüklenemezse tüm sahne yüklemeyi durdur.")]
        public bool failFastOnCritical = true;

        // ── Convenience queries ──────────────────────────────────────

        /// <summary>Belirtilen önceliğe eşit veya daha yüksek öncelikli entry'leri döndürür.</summary>
        public IEnumerable<ManifestEntry> GetByMinPriority(LoadPriority min)
        {
            foreach (var e in entries)
                if (e.priority <= min) yield return e;
        }

        /// <summary>Belirtilen grup etiketine ait entry'leri döndürür.</summary>
        public IEnumerable<ManifestEntry> GetByGroupTag(string tag)
        {
            foreach (var e in entries)
                if (string.Equals(e.groupTag, tag, StringComparison.OrdinalIgnoreCase)) yield return e;
        }

        /// <summary>Sahne yüklenirken preload edilmesi gereken entry'ler (opsiyonel grup filtresi ile).</summary>
        public IEnumerable<ManifestEntry> GetPreloadEntries(string groupTag = null)
        {
            foreach (var e in entries)
            {
                if (!e.preloadOnSceneLoad) continue;
                if (!string.IsNullOrEmpty(groupTag) && !string.Equals(e.groupTag, groupTag, StringComparison.OrdinalIgnoreCase))
                    continue;
                yield return e;
            }
        }

        /// <summary>Blocking (kritik) entry'lerin listesi.</summary>
        public IEnumerable<ManifestEntry> GetBlockingEntries()
        {
            foreach (var e in entries)
                if (e.blocking) yield return e;
        }

        /// <summary>Sahne çıkışında unload edilecek entry'ler.</summary>
        public IEnumerable<ManifestEntry> GetExitEntries()
        {
            foreach (var e in entries)
                if (e.unloadOnSceneExit) yield return e;
        }

        /// <summary>Tüm key'lerin listesi.</summary>
        public List<string> GetAllKeys()
        {
            var keys = new List<string>(entries.Count);
            foreach (var e in entries) keys.Add(e.key);
            return keys;
        }

        // ── Validation ───────────────────────────────────────────────
        private void OnValidate()
        {
            var seen = new HashSet<string>();
            foreach (var e in entries)
            {
                if (string.IsNullOrWhiteSpace(e.key))
                    Debug.LogWarning($"[AssetManifest:{name}] Boş key tespit edildi.");
                else if (!seen.Add(e.key))
                    Debug.LogWarning($"[AssetManifest:{name}] Tekrar eden key: {e.key}");
            }
        }
    }
}
