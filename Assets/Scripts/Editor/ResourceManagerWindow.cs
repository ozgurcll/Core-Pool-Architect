#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using UnityEditor;
using ResourceSystem.Bootstrap;
using ResourceSystem.Addressables;
using ResourceSystem.Diagnostics;
using ResourceSystem.Memory;

namespace ResourceSystem.Editor
{
    /// <summary>
    /// Asset yükleme durumu, bellek bütçesi ve unload geçmişini gösteren editor penceresi.
    /// Window > ResourceSystem > Resource Manager
    /// </summary>
    public sealed class ResourceManagerWindow : EditorWindow
    {
        // ── Tabs ─────────────────────────────────────────────────────
        private enum Tab { Assets, Memory, Profiler, Log }
        private Tab _activeTab = Tab.Assets;

        // ── State ────────────────────────────────────────────────────
        private Vector2 _assetScrollPos;
        private Vector2 _logScrollPos;
        private string  _assetSearch   = "";
        private bool    _autoRefresh   = true;
        private float   _lastRefresh;

        private List<AssetEntry>         _assetEntries  = new();
        private List<string>             _eventLog      = new();
        private List<FrameProfileRecord> _profileFrames = new();

        // Graph
        private const int   GRAPH_SAMPLES = 120;
        private float[]     _managedGraph  = new float[GRAPH_SAMPLES];
        private float[]     _assetGraph    = new float[GRAPH_SAMPLES];
        private int         _graphHead;

        // ── Const ────────────────────────────────────────────────────
        private const float REFRESH = 0.3f;

        // ─────────────────────────────────────────────────────────────
        [MenuItem("Window/ResourceSystem/Resource Manager")]
        public static void Open()
        {
            var win = GetWindow<ResourceManagerWindow>("Resource Manager");
            win.minSize = new Vector2(680, 400);
            win.Show();
        }

        // ─────────────────────────────────────────────────────────────
        private void OnEnable()
        {
            EditorApplication.update += OnEditorUpdate;
        }

        private void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
        }

        private void OnEditorUpdate()
        {
            if (!_autoRefresh) return;
            if (EditorApplication.timeSinceStartup - _lastRefresh < REFRESH) return;
            _lastRefresh = (float)EditorApplication.timeSinceStartup;

            RefreshData();
            Repaint();
        }

        // ─────────────────────────────────────────────────────────────
        //  OnGUI
        // ─────────────────────────────────────────────────────────────

        private void OnGUI()
        {
            DrawToolbar();

            switch (_activeTab)
            {
                case Tab.Assets:   DrawAssetsTab();   break;
                case Tab.Memory:   DrawMemoryTab();   break;
                case Tab.Profiler: DrawProfilerTab(); break;
                case Tab.Log:      DrawLogTab();       break;
            }
        }

        // ─────────────────────────────────────────────────────────────
        //  TOOLBAR
        // ─────────────────────────────────────────────────────────────

        private void DrawToolbar()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);

            foreach (Tab t in System.Enum.GetValues(typeof(Tab)))
            {
                bool active = _activeTab == t;
                if (GUILayout.Toggle(active, t.ToString(), EditorStyles.toolbarButton, GUILayout.Width(90)))
                    _activeTab = t;
            }

            GUILayout.FlexibleSpace();
            _autoRefresh = GUILayout.Toggle(_autoRefresh, "Auto", EditorStyles.toolbarButton, GUILayout.Width(50));

            if (!Application.isPlaying) GUI.enabled = false;

            if (GUILayout.Button("Trim Memory", EditorStyles.toolbarButton, GUILayout.Width(90)))
                ResourceSystemBootstrap.Instance?.Pools.TrimAll(0);

            if (GUILayout.Button("Force GC", EditorStyles.toolbarButton, GUILayout.Width(75)))
            { GC.Collect(); Resources.UnloadUnusedAssets(); }

            GUI.enabled = true;

            EditorGUILayout.EndHorizontal();
        }

        // ─────────────────────────────────────────────────────────────
        //  ASSETS TAB
        // ─────────────────────────────────────────────────────────────

        private void DrawAssetsTab()
        {
            // Search bar
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Label("Ara:", GUILayout.Width(30));
            _assetSearch = EditorGUILayout.TextField(_assetSearch,
                EditorStyles.toolbarSearchField, GUILayout.Width(200));
            GUILayout.FlexibleSpace();
            GUILayout.Label($"Toplam: {_assetEntries.Count}  Yüklü: {_assetEntries.Count(e => e.IsLoaded)}",
                EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();

            // Headers
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            GUILayout.Label("Key",              GUILayout.Width(250));
            GUILayout.Label("Priority",         GUILayout.Width(75));
            GUILayout.Label("State",            GUILayout.Width(80));
            GUILayout.Label("Refs",             GUILayout.Width(45));
            GUILayout.Label("Size",             GUILayout.Width(70));
            GUILayout.Label("Load (ms)",        GUILayout.Width(80));
            GUILayout.Label("Actions",          GUILayout.Width(90));
            EditorGUILayout.EndHorizontal();

            _assetScrollPos = EditorGUILayout.BeginScrollView(_assetScrollPos);

            var filtered = string.IsNullOrEmpty(_assetSearch)
                ? _assetEntries
                : _assetEntries.Where(e => e.Key.ToLower().Contains(_assetSearch.ToLower())).ToList();

            if (filtered.Count == 0)
            {
                EditorGUILayout.HelpBox(
                    Application.isPlaying ? "Asset bulunamadı." : "Play modunda görünür.",
                    MessageType.Info);
            }

            for (int i = 0; i < filtered.Count; i++)
            {
                var entry = filtered[i];
                DrawAssetRow(entry, i);
            }

            EditorGUILayout.EndScrollView();
        }

        private void DrawAssetRow(AssetEntry entry, int index)
        {
            var bg = index % 2 == 0
                ? new Color(0.18f, 0.18f, 0.18f)
                : new Color(0.22f, 0.22f, 0.22f);

            var rect = EditorGUILayout.BeginHorizontal(GUILayout.Height(20));
            EditorGUI.DrawRect(rect, bg);

            // Key (kısalt)
            string shortKey = entry.Key.Length > 38
                ? "..." + entry.Key.Substring(entry.Key.Length - 35)
                : entry.Key;
            GUILayout.Label(shortKey, GUILayout.Width(250));

            // Priority
            GUI.color = PriorityColor(entry.Priority);
            GUILayout.Label(entry.Priority.ToString(), GUILayout.Width(75));
            GUI.color = Color.white;

            // State
            GUI.color = StateColor(entry.State);
            GUILayout.Label(entry.State.ToString(), GUILayout.Width(80));
            GUI.color = Color.white;

            // Refs
            GUI.color = entry.HasRefs ? Color.cyan : Color.gray;
            GUILayout.Label(entry.RefCount.ToString(), GUILayout.Width(45));
            GUI.color = Color.white;

            // Size
            GUILayout.Label($"{entry.EstimatedMB}MB", GUILayout.Width(70));

            // Load time
            GUILayout.Label($"{entry.LoadDurationMs:F0}", GUILayout.Width(80));

            // Action
            if (!Application.isPlaying) GUI.enabled = false;
            if (entry.IsLoaded && !entry.HasRefs && !entry.IsCritical)
            {
                if (GUILayout.Button("Unload", EditorStyles.miniButton, GUILayout.Width(60)))
                {
                    bool unloaded = ResourceSystemBootstrap.Instance?.Scheduler?.UnloadKey(entry.Key)
                                 ?? ResourceSystemBootstrap.Instance?.Tracker?.Unload(entry.Key)
                                 ?? false;
                    AddLog(unloaded ? $"Unloaded: {entry.Key}" : $"Unload failed: {entry.Key}");
                }
            }
            else
            {
                GUILayout.Space(64);
            }
            GUI.enabled = true;

            EditorGUILayout.EndHorizontal();
        }

        // ─────────────────────────────────────────────────────────────
        //  MEMORY TAB
        // ─────────────────────────────────────────────────────────────

        private void DrawMemoryTab()
        {
            var bs = ResourceSystemBootstrap.Instance;

            if (!Application.isPlaying || bs == null)
            {
                EditorGUILayout.HelpBox("Play modunda kullanılabilir.", MessageType.Info);
                return;
            }

            var monitorSample = bs.Monitor?.LastSample;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("Bellek Özeti", EditorStyles.boldLabel);

            if (monitorSample.HasValue)
            {
                var s = monitorSample.Value;
                EditorGUILayout.LabelField("Toplam Allocate",  $"{s.TotalMB} MB");
                EditorGUILayout.LabelField("Managed Heap",     $"{s.ManagedMB} MB");
                EditorGUILayout.LabelField("Asset Bütçe Kullanımı",
                    $"{s.AssetBudgetMB} MB ({s.BudgetRatio:P0})");

                var levelColor = s.BudgetRatio < 0.7f ? Color.green
                               : s.BudgetRatio < 0.9f ? Color.yellow : Color.red;
                GUI.color = levelColor;
                EditorGUILayout.LabelField("Baskı Seviyesi",
                    bs.Monitor.CurrentLevel.ToString());
                GUI.color = Color.white;
            }

            EditorGUILayout.EndVertical();

            GUILayout.Space(6);

            // Graph area
            DrawMemoryGraph();

            GUILayout.Space(6);

            // Tracker özeti
            var trackerSummary = bs.Tracker?.GetSummary() ?? "—";
            EditorGUILayout.HelpBox(trackerSummary, MessageType.None);
        }

        private void DrawMemoryGraph()
        {
            var rect = GUILayoutUtility.GetRect(position.width - 20, 100);
            EditorGUI.DrawRect(rect, new Color(0.1f, 0.1f, 0.1f));

            if (_managedGraph == null) return;

            float maxVal = 1f;
            for (int i = 0; i < GRAPH_SAMPLES; i++)
                if (_managedGraph[i] > maxVal) maxVal = _managedGraph[i];

            float xStep = rect.width / GRAPH_SAMPLES;

            for (int i = 1; i < GRAPH_SAMPLES; i++)
            {
                int prev = (i - 1 + _graphHead) % GRAPH_SAMPLES;
                int curr = (i     + _graphHead) % GRAPH_SAMPLES;

                float x0 = rect.x + (i - 1) * xStep;
                float x1 = rect.x + i       * xStep;
                float y0 = rect.yMax - (_managedGraph[prev] / maxVal) * rect.height;
                float y1 = rect.yMax - (_managedGraph[curr] / maxVal) * rect.height;

                Handles.color = Color.green;
                Handles.DrawLine(new Vector3(x0, y0), new Vector3(x1, y1));

                float ay0 = rect.yMax - (_assetGraph[prev] / maxVal) * rect.height;
                float ay1 = rect.yMax - (_assetGraph[curr] / maxVal) * rect.height;

                Handles.color = Color.cyan;
                Handles.DrawLine(new Vector3(x0, ay0), new Vector3(x1, ay1));
            }

            GUI.Label(new Rect(rect.x + 4, rect.y + 4, 150, 16),
                "● Managed  ● Asset", EditorStyles.miniLabel);
        }

        // ─────────────────────────────────────────────────────────────
        //  PROFILER TAB
        // ─────────────────────────────────────────────────────────────

        private void DrawProfilerTab()
        {
            var bs = ResourceSystemBootstrap.Instance;

            if (!Application.isPlaying || bs?.Profiler == null)
            {
                EditorGUILayout.HelpBox("Play modunda kullanılabilir.", MessageType.Info);
                return;
            }

            var profiler = bs.Profiler;
            var last     = profiler.LastFrame;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField($"Frame: {last.FrameNumber}", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Pool Obj Total",  last.TotalPoolObjects.ToString());
            EditorGUILayout.LabelField("Pool In Use",     last.TotalPoolInUse.ToString());
            EditorGUILayout.LabelField("Spawns/Frame",    last.SpawnsThisFrame.ToString());
            EditorGUILayout.LabelField("Releases/Frame",  last.ReleasesThisFrame.ToString());
            EditorGUILayout.LabelField("Managed Heap",   $"{last.ManagedHeapMB} MB");
            EditorGUILayout.LabelField("Utilization",    $"{last.PoolUtilization:P0}");
            EditorGUILayout.EndVertical();

            GUILayout.Space(6);
            EditorGUILayout.LabelField($"Ort. Spawn/Frame (son 60): {profiler.GetAverageSpawnsPerFrame():F1}");

            if (GUILayout.Button("CSV Export (Console)", GUILayout.Width(180)))
                Debug.Log(profiler.ExportCSV());
        }

        // ─────────────────────────────────────────────────────────────
        //  LOG TAB
        // ─────────────────────────────────────────────────────────────

        private void DrawLogTab()
        {
            EditorGUILayout.BeginHorizontal(EditorStyles.toolbar);
            if (GUILayout.Button("Temizle", EditorStyles.toolbarButton, GUILayout.Width(70)))
                _eventLog.Clear();
            GUILayout.FlexibleSpace();
            GUILayout.Label($"{_eventLog.Count} kayıt", EditorStyles.miniLabel);
            EditorGUILayout.EndHorizontal();

            _logScrollPos = EditorGUILayout.BeginScrollView(_logScrollPos);
            for (int i = _eventLog.Count - 1; i >= 0; i--)
                GUILayout.Label(_eventLog[i], EditorStyles.miniLabel);
            EditorGUILayout.EndScrollView();
        }

        // ─────────────────────────────────────────────────────────────
        //  REFRESH DATA
        // ─────────────────────────────────────────────────────────────

        private void RefreshData()
        {
            var bs = ResourceSystemBootstrap.Instance;
            if (bs == null || !Application.isPlaying) return;

            if (bs.Tracker != null)
                _assetEntries = bs.Tracker.GetAll().ToList();

            if (bs.Monitor != null)
            {
                var sample = bs.Monitor.LastSample;
                _managedGraph[_graphHead] = sample.ManagedHeap / (1024f * 1024f);
                _assetGraph[_graphHead]   = sample.AssetBudgetUsed  / (1024f * 1024f);
                _graphHead = (_graphHead + 1) % GRAPH_SAMPLES;
            }
        }

        private void AddLog(string msg)
        {
            _eventLog.Add($"[{System.DateTime.Now:HH:mm:ss}] {msg}");
            if (_eventLog.Count > 500) _eventLog.RemoveAt(0);
        }

        // ─────────────────────────────────────────────────────────────
        //  HELPERS
        // ─────────────────────────────────────────────────────────────

        private static Color PriorityColor(LoadPriority p) => p switch
        {
            LoadPriority.Critical => Color.red,
            LoadPriority.High     => new Color(1f, 0.5f, 0f),
            LoadPriority.Normal   => Color.white,
            LoadPriority.Low      => Color.yellow,
            LoadPriority.Preload  => Color.gray,
            _                     => Color.white,
        };

        private static Color StateColor(AssetState s) => s switch
        {
            AssetState.Loaded   => Color.green,
            AssetState.Loading  => Color.yellow,
            AssetState.Queued   => Color.cyan,
            AssetState.Failed   => Color.red,
            AssetState.Unloaded => Color.gray,
            _                   => Color.white,
        };
    }
}
#endif
