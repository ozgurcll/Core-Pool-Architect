#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using ResourceSystem.Core;
using ResourceSystem.Diagnostics;

namespace ResourceSystem.Editor
{
    /// <summary>
    /// Tüm aktif pool'ları gerçek zamanlı izleyen ve kontrol eden Unity Editor penceresi.
    /// Window > ResourceSystem > Pool Monitor
    /// </summary>
    public sealed class PoolEditorWindow : EditorWindow
    {
        // ── Layout constants ─────────────────────────────────────────
        private const float ROW_HEIGHT        = 22f;
        private const float HEADER_HEIGHT     = 26f;
        private const float BAR_WIDTH_MAX     = 200f;
        private const float REFRESH_INTERVAL  = 0.25f; // saniye

        // ── State ────────────────────────────────────────────────────
        private List<PoolStats>  _stats          = new();
        private Vector2          _scrollPos;
        private float            _lastRefresh;
        private string           _searchFilter   = "";
        private SortMode         _sortMode       = SortMode.Name;
        private bool             _sortAscending  = true;
        private bool             _showEmpty      = true;
        private bool             _autoRefresh    = true;
        private PoolStats?       _selected;

        // ── Styles (lazy init) ───────────────────────────────────────
        private GUIStyle _headerStyle;
        private GUIStyle _rowStyle;
        private GUIStyle  _rowAltStyle;
        private GUIStyle  _barBgStyle;
        private Texture2D _rowAltTex;
        private bool      _stylesInit;

        // ── Sort enum ────────────────────────────────────────────────
        private enum SortMode { Name, InUse, Available, Total, FillRatio, Spawned }

        // ─────────────────────────────────────────────────────────────
        //  OPEN
        // ─────────────────────────────────────────────────────────────

        [MenuItem("Window/ResourceSystem/Pool Monitor")]
        public static void Open()
        {
            var win = GetWindow<PoolEditorWindow>("Pool Monitor");
            win.minSize = new Vector2(700, 300);
            win.Show();
        }

        // ─────────────────────────────────────────────────────────────
        //  UNITY EDITOR LIFECYCLE
        // ─────────────────────────────────────────────────────────────

        private void OnEnable()
        {
            EditorApplication.update += OnEditorUpdate;
        }

        private void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
            CleanupTextures();
        }

        private void OnDestroy()
        {
            CleanupTextures();
        }

        private void CleanupTextures()
        {
            if (_rowAltTex != null)
            {
                DestroyImmediate(_rowAltTex);
                _rowAltTex = null;
            }
            _stylesInit = false;
        }

        private void OnEditorUpdate()
        {
            if (!_autoRefresh) return;
            if (EditorApplication.timeSinceStartup - _lastRefresh < REFRESH_INTERVAL) return;

            _lastRefresh = (float)EditorApplication.timeSinceStartup;
            _stats = PoolDiagnostics.GetAllStats();
            Repaint();
        }

        // ─────────────────────────────────────────────────────────────
        //  OnGUI
        // ─────────────────────────────────────────────────────────────

        private void OnGUI()
        {
            InitStyles();
            DrawToolbar();
            DrawSummaryBar();
            DrawColumnHeaders();
            DrawPoolList();

            if (_selected.HasValue)
                DrawDetailPanel(_selected.Value);
        }

        // ─────────────────────────────────────────────────────────────
        //  TOOLBAR
        // ─────────────────────────────────────────────────────────────

        private void DrawToolbar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);

            // Search
            GUILayout.Label("Ara:", GUILayout.Width(30));
            _searchFilter = EditorGUILayout.TextField(_searchFilter,
                EditorStyles.toolbarSearchField, GUILayout.Width(180));

            GUILayout.Space(8);

            // Filters
            _showEmpty    = GUILayout.Toggle(_showEmpty, "Boşları Göster", EditorStyles.toolbarButton, GUILayout.Width(100));
            _autoRefresh  = GUILayout.Toggle(_autoRefresh, "Auto Refresh", EditorStyles.toolbarButton, GUILayout.Width(90));

            GUILayout.FlexibleSpace();

            // Actions
            if (!Application.isPlaying) GUI.enabled = false;

            if (GUILayout.Button("Tümünü Trim", EditorStyles.toolbarButton, GUILayout.Width(90)))
                TrimAllPools();

            if (GUILayout.Button("Tümünü Release", EditorStyles.toolbarButton, GUILayout.Width(110)))
                ReleaseAllPools();

            GUI.enabled = true;

            if (GUILayout.Button("Snapshot", EditorStyles.toolbarButton, GUILayout.Width(75)))
                LogSnapshot();

            EditorGUILayout.EndHorizontal();
        }

        // ─────────────────────────────────────────────────────────────
        //  SUMMARY BAR
        // ─────────────────────────────────────────────────────────────

        private void DrawSummaryBar()
        {
            if (_stats == null || _stats.Count == 0) return;

            int totalAvail = 0, totalInUse = 0, totalSpawned = 0;
            foreach (var s in _stats)
            {
                totalAvail   += s.Available;
                totalInUse   += s.InUse;
                totalSpawned += s.TotalSpawned;
            }

            var rect = EditorGUILayout.BeginHorizontal();
            GUI.Box(rect, GUIContent.none, EditorStyles.helpBox);

            GUILayout.Label($"Pool: {_stats.Count}", GUILayout.Width(70));
            GUILayout.Label($"Available: {totalAvail}", GUILayout.Width(100));

            GUI.color = totalInUse > 0 ? Color.cyan : Color.white;
            GUILayout.Label($"InUse: {totalInUse}", GUILayout.Width(90));
            GUI.color = Color.white;

            GUILayout.Label($"Toplam Spawn: {totalSpawned}", GUILayout.Width(130));

            if (!Application.isPlaying)
            {
                GUI.color = new Color(1f, 0.8f, 0.2f);
                GUILayout.Label("▶ Play modunda veri görünür");
                GUI.color = Color.white;
            }

            EditorGUILayout.EndHorizontal();
            GUILayout.Space(2);
        }

        // ─────────────────────────────────────────────────────────────
        //  COLUMN HEADERS
        // ─────────────────────────────────────────────────────────────

        private void DrawColumnHeaders()
        {
            EditorGUILayout.BeginHorizontal(_headerStyle);

            DrawSortButton("Pool ID",   SortMode.Name,      200);
            DrawSortButton("Available", SortMode.Available,  75);
            DrawSortButton("In Use",    SortMode.InUse,      65);
            DrawSortButton("Total",     SortMode.Total,      60);
            DrawSortButton("Fill",      SortMode.FillRatio, 180);
            DrawSortButton("Spawned",   SortMode.Spawned,    70);
            GUILayout.Label("Expand", GUILayout.Width(55));
            GUILayout.Label("Actions", GUILayout.Width(120));

            EditorGUILayout.EndHorizontal();
        }

        private void DrawSortButton(string label, SortMode mode, float width)
        {
            string arrow = _sortMode == mode ? (_sortAscending ? " ▲" : " ▼") : "";
            if (GUILayout.Button(label + arrow, EditorStyles.miniButtonMid, GUILayout.Width(width)))
            {
                if (_sortMode == mode) _sortAscending = !_sortAscending;
                else { _sortMode = mode; _sortAscending = true; }
            }
        }

        // ─────────────────────────────────────────────────────────────
        //  POOL LIST
        // ─────────────────────────────────────────────────────────────

        private void DrawPoolList()
        {
            if (_stats == null || _stats.Count == 0)
            {
                GUILayout.Space(20);
                EditorGUILayout.HelpBox(
                    Application.isPlaying
                        ? "Kayıtlı pool bulunamadı."
                        : "Pool verileri Play modunda görünür.",
                    MessageType.Info);
                return;
            }

            var filtered = FilterAndSort(_stats);

            _scrollPos = EditorGUILayout.BeginScrollView(_scrollPos);

            for (int i = 0; i < filtered.Count; i++)
            {
                var stat    = filtered[i];
                var rowStyle = i % 2 == 0 ? _rowStyle : _rowAltStyle;

                DrawPoolRow(stat, rowStyle);
            }

            EditorGUILayout.EndScrollView();
        }

        private void DrawPoolRow(PoolStats stat, GUIStyle style)
        {
            bool isSelected = _selected.HasValue && _selected.Value.PoolId == stat.PoolId;
            if (isSelected) GUI.backgroundColor = new Color(0.3f, 0.6f, 1f, 0.3f);

            EditorGUILayout.BeginHorizontal(style, GUILayout.Height(ROW_HEIGHT));

            // Pool ID
            if (GUILayout.Button(stat.PoolId, EditorStyles.label, GUILayout.Width(200)))
                _selected = isSelected ? null : (PoolStats?)stat;

            // Available
            GUI.color = stat.Available > 0 ? Color.green : Color.gray;
            GUILayout.Label(stat.Available.ToString(), GUILayout.Width(75));
            GUI.color = Color.white;

            // In Use
            GUI.color = stat.InUse > 0 ? Color.cyan : Color.gray;
            GUILayout.Label(stat.InUse.ToString(), GUILayout.Width(65));
            GUI.color = Color.white;

            // Total
            GUILayout.Label(stat.Total.ToString(), GUILayout.Width(60));

            // Fill bar
            DrawFillBar(stat.FillRatio);

            // Spawned
            GUILayout.Label(stat.TotalSpawned.ToString(), GUILayout.Width(70));

            // Preload
            GUI.color = stat.PreloadComplete ? Color.green : Color.yellow;
            GUILayout.Label(stat.PreloadComplete ? "✓" : "…", GUILayout.Width(55));
            GUI.color = Color.white;

            // Actions
            if (!Application.isPlaying) GUI.enabled = false;

            if (GUILayout.Button("Trim", EditorStyles.miniButton, GUILayout.Width(40)))
                TrimPool(stat.PoolId);

            if (GUILayout.Button("Release All", EditorStyles.miniButton, GUILayout.Width(75)))
                ReleasePool(stat.PoolId);

            GUI.enabled = true;
            GUI.backgroundColor = Color.white;

            EditorGUILayout.EndHorizontal();
        }

        private void DrawFillBar(float ratio)
        {
            var rect = GUILayoutUtility.GetRect(BAR_WIDTH_MAX, ROW_HEIGHT - 6, GUILayout.Width(BAR_WIDTH_MAX));
            rect.y    += 3;
            rect.height -= 3;

            // Arka plan
            EditorGUI.DrawRect(rect, new Color(0.2f, 0.2f, 0.2f));

            // Doluluk
            var fillRect  = rect;
            fillRect.width = rect.width * Mathf.Clamp01(ratio);
            Color barColor = ratio < 0.6f ? Color.green : ratio < 0.85f ? Color.yellow : Color.red;
            EditorGUI.DrawRect(fillRect, barColor);

            // Label
            EditorGUI.LabelField(rect, $"{ratio:P0}", new GUIStyle(EditorStyles.miniLabel)
            {
                alignment = TextAnchor.MiddleCenter,
                normal    = { textColor = Color.white }
            });
        }

        // ─────────────────────────────────────────────────────────────
        //  DETAIL PANEL
        // ─────────────────────────────────────────────────────────────

        private void DrawDetailPanel(PoolStats stat)
        {
            GUILayout.Space(4);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.LabelField($"Detay: {stat.PoolId}", EditorStyles.boldLabel);

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.BeginVertical();
            EditorGUILayout.LabelField("Tip",            stat.TypeName);
            EditorGUILayout.LabelField("Available",      stat.Available.ToString());
            EditorGUILayout.LabelField("In Use",         stat.InUse.ToString());
            EditorGUILayout.LabelField("Total",          stat.Total.ToString());
            EditorGUILayout.EndVertical();

            EditorGUILayout.BeginVertical();
            EditorGUILayout.LabelField("Toplam Spawn",   stat.TotalSpawned.ToString());
            EditorGUILayout.LabelField("Toplam Release", stat.TotalReleased.ToString());
            EditorGUILayout.LabelField("Expansions",     stat.TotalExpansions.ToString());
            EditorGUILayout.LabelField("Invalid Culled", stat.TotalInvalidCulled.ToString());
            EditorGUILayout.LabelField("Preload",        stat.PreloadComplete ? "Tamamlandı" : "Bekleniyor");
            EditorGUILayout.EndVertical();
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        // ─────────────────────────────────────────────────────────────
        //  FILTER & SORT
        // ─────────────────────────────────────────────────────────────

        private List<PoolStats> FilterAndSort(List<PoolStats> source)
        {
            var result = new List<PoolStats>(source.Count);

            foreach (var s in source)
            {
                if (!_showEmpty && s.Total == 0) continue;
                if (!string.IsNullOrEmpty(_searchFilter) &&
                    !s.PoolId.ToLower().Contains(_searchFilter.ToLower())) continue;
                result.Add(s);
            }

            result.Sort((a, b) =>
            {
                int cmp = _sortMode switch
                {
                    SortMode.Name      => string.Compare(a.PoolId,      b.PoolId,      System.StringComparison.Ordinal),
                    SortMode.InUse     => a.InUse.CompareTo(b.InUse),
                    SortMode.Available => a.Available.CompareTo(b.Available),
                    SortMode.Total     => a.Total.CompareTo(b.Total),
                    SortMode.FillRatio => a.FillRatio.CompareTo(b.FillRatio),
                    SortMode.Spawned   => a.TotalSpawned.CompareTo(b.TotalSpawned),
                    _                  => 0
                };
                return _sortAscending ? cmp : -cmp;
            });

            return result;
        }

        // ─────────────────────────────────────────────────────────────
        //  ACTIONS
        // ─────────────────────────────────────────────────────────────

        private void TrimAllPools()
        {
            if (Bootstrap.ResourceSystemBootstrap.Instance != null)
                Bootstrap.ResourceSystemBootstrap.Instance.Pools.TrimAll(0);
        }

        private void TrimPool(string poolId)
        {
            if (Bootstrap.ResourceSystemBootstrap.Instance?.Pools != null &&
                Bootstrap.ResourceSystemBootstrap.Instance.Pools.TryGetPoolById(poolId, out var pool))
            {
                int removed = pool.TrimTo(0);
                Debug.Log($"[PoolEditor] {poolId} trim edildi. ({removed} obje kaldırıldı)");
            }
        }

        private void ReleaseAllPools()
        {
            if (Bootstrap.ResourceSystemBootstrap.Instance != null)
                Bootstrap.ResourceSystemBootstrap.Instance.Pools.ReleaseAll();
        }

        private void ReleasePool(string poolId)
        {
            if (Bootstrap.ResourceSystemBootstrap.Instance?.Pools != null &&
                Bootstrap.ResourceSystemBootstrap.Instance.Pools.TryGetPoolById(poolId, out var pool))
            {
                pool.ReleaseAll();
                Debug.Log($"[PoolEditor] {poolId} için tüm objeler havuza iade edildi.");
            }
        }

        private void LogSnapshot()
        {
            PoolDiagnostics.LogAll();
        }

        // ─────────────────────────────────────────────────────────────
        //  STYLE INIT
        // ─────────────────────────────────────────────────────────────

        private void InitStyles()
        {
            if (_stylesInit) return;
            _stylesInit = true;

            _headerStyle = new GUIStyle(EditorStyles.toolbar)
            {
                fontStyle = FontStyle.Bold,
                fontSize  = 11,
            };

            _rowStyle = new GUIStyle(GUI.skin.label)
            {
                padding = new RectOffset(4, 4, 2, 2),
            };

            if (_rowAltTex == null)
                _rowAltTex = MakeTex(1, 1, new Color(0.1f, 0.1f, 0.1f, 0.2f));

            _rowAltStyle = new GUIStyle(_rowStyle)
            {
                normal = { background = _rowAltTex }
            };
        }

        private static Texture2D MakeTex(int w, int h, Color col)
        {
            var tex = new Texture2D(w, h) { hideFlags = HideFlags.DontSave };
            var pixels = new Color[w * h];
            for (int i = 0; i < pixels.Length; i++) pixels[i] = col;
            tex.SetPixels(pixels);
            tex.Apply();
            return tex;
        }
    }
}
#endif
