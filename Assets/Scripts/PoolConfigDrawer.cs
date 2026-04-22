#if UNITY_EDITOR
using UnityEngine;
using UnityEditor;
using ResourceSystem.Core;
using ResourceSystem.Addressables;

namespace ResourceSystem.Editor
{
    // ─────────────────────────────────────────────────────────────────
    //  POOL CONFIG SO CUSTOM INSPECTOR
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// PoolConfigSO için özel inspector — kapasiteyi görsel bar ile gösterir
    /// ve ayarların anlamını inline tooltip benzeri etiketlerle açıklar.
    /// </summary>
    [CustomEditor(typeof(PoolConfigSO))]
    public sealed class PoolConfigSOInspector : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            serializedObject.Update();

            var config = (PoolConfigSO)target;

            // ── Capacity ──────────────────────────────────────────────
            DrawSection("Kapasite");

            var propInitial = serializedObject.FindProperty("initialSize");
            var propMax     = serializedObject.FindProperty("maxSize");

            EditorGUILayout.PropertyField(propInitial);
            EditorGUILayout.PropertyField(propMax);

            // Görsel kapasite bar
            if (config.maxSize > 0 && config.initialSize >= 0)
            {
                float ratio = (float)config.initialSize / Mathf.Max(config.maxSize, 1);
                DrawProgressBar($"Initial / Max  ({config.initialSize} / {config.maxSize})", ratio,
                    Color.Lerp(Color.green, Color.yellow, ratio));
            }

            // ── Expansion ─────────────────────────────────────────────
            DrawSection("Büyüme");
            EditorGUILayout.PropertyField(serializedObject.FindProperty("autoExpand"));
            if (config.autoExpand)
                EditorGUILayout.PropertyField(serializedObject.FindProperty("expandStep"));

            EditorGUILayout.PropertyField(serializedObject.FindProperty("createIfEmpty"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("syncFallbackOnGet"));

            // ── Preload ───────────────────────────────────────────────
            DrawSection("Preload");
            EditorGUILayout.PropertyField(serializedObject.FindProperty("preloadBatchPerFrame"));

            EditorGUILayout.HelpBox(
                $"Her frame'de en fazla {config.preloadBatchPerFrame} obje oluşturulur. " +
                $"initialSize={config.initialSize} için yaklaşık " +
                $"{Mathf.CeilToInt((float)config.initialSize / config.preloadBatchPerFrame)} frame gerekir.",
                MessageType.Info);

            // ── Cleanup ───────────────────────────────────────────────
            DrawSection("Temizleme");
            EditorGUILayout.PropertyField(serializedObject.FindProperty("idleTimeoutSeconds"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("minRetainSize"));

            // ── Debug ─────────────────────────────────────────────────
            DrawSection("Debug");
            EditorGUILayout.PropertyField(serializedObject.FindProperty("verboseLogging"));
            EditorGUILayout.PropertyField(serializedObject.FindProperty("profilerMarkers"));

            serializedObject.ApplyModifiedProperties();
        }

        private static void DrawSection(string title)
        {
            GUILayout.Space(6);
            EditorGUILayout.LabelField(title, EditorStyles.boldLabel);
            var rect = GUILayoutUtility.GetLastRect();
            rect.y    += EditorGUIUtility.singleLineHeight;
            rect.height = 1;
            EditorGUI.DrawRect(rect, new Color(0.4f, 0.4f, 0.4f));
            GUILayout.Space(2);
        }

        private static void DrawProgressBar(string label, float ratio, Color color)
        {
            var rect = GUILayoutUtility.GetRect(0, 18, GUILayout.ExpandWidth(true));
            rect = EditorGUI.IndentedRect(rect);

            EditorGUI.DrawRect(rect, new Color(0.2f, 0.2f, 0.2f));
            var fill = rect;
            fill.width *= Mathf.Clamp01(ratio);
            EditorGUI.DrawRect(fill, color);

            EditorGUI.LabelField(rect, " " + label, new GUIStyle(EditorStyles.miniLabel)
            {
                normal = { textColor = Color.white }
            });
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  POOL CONFIG STRUCT DRAWER
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// PoolConfig struct'ı için compact property drawer.
    /// Inspector'da inline kullanılabilir.
    /// </summary>
    [CustomPropertyDrawer(typeof(PoolConfig))]
    public sealed class PoolConfigDrawer : PropertyDrawer
    {
        private bool _foldout = true;

        private static readonly string[] _fields = {
            "initialSize", "maxSize", "autoExpand", "expandStep",
            "createIfEmpty", "syncFallbackOnGet", "preloadBatchPerFrame",
            "idleTimeoutSeconds", "minRetainSize", "verboseLogging"
        };

        public override float GetPropertyHeight(SerializedProperty property, GUIContent label)
        {
            if (!_foldout) return EditorGUIUtility.singleLineHeight + 2;
            return (EditorGUIUtility.singleLineHeight + 2) * (_fields.Length + 1) + 4;
        }

        public override void OnGUI(Rect position, SerializedProperty property, GUIContent label)
        {
            EditorGUI.BeginProperty(position, label, property);

            var foldRect = new Rect(position.x, position.y, position.width, EditorGUIUtility.singleLineHeight);
            _foldout = EditorGUI.Foldout(foldRect, _foldout, label, true);

            if (_foldout)
            {
                EditorGUI.indentLevel++;
                float lineH = EditorGUIUtility.singleLineHeight + 2;
                float y     = position.y + lineH;

                foreach (var field in _fields)
                {
                    var fieldRect = new Rect(position.x, y, position.width, EditorGUIUtility.singleLineHeight);
                    var prop      = property.FindPropertyRelative(field);
                    if (prop != null)
                        EditorGUI.PropertyField(fieldRect, prop);
                    y += lineH;
                }

                EditorGUI.indentLevel--;
            }

            EditorGUI.EndProperty();
        }
    }

    // ─────────────────────────────────────────────────────────────────
    //  ASSET MANIFEST SO CUSTOM INSPECTOR
    // ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// AssetManifestSO için özet istatistik gösteren inspector.
    /// </summary>
    [CustomEditor(typeof(ResourceSystem.Addressables.AssetManifestSO))]
    public sealed class AssetManifestSOInspector : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            var manifest = (AssetManifestSO)target;

            // Özet kutucuğu
            int critical = 0, high = 0, normal = 0, low = 0, preload = 0, blocking = 0;
            foreach (var e in manifest.entries)
            {
                switch (e.priority)
                {
                    case Addressables.LoadPriority.Critical: critical++; break;
                    case Addressables.LoadPriority.High:     high++;     break;
                    case Addressables.LoadPriority.Normal:   normal++;   break;
                    case Addressables.LoadPriority.Low:      low++;      break;
                    case Addressables.LoadPriority.Preload:  preload++;  break;
                }
                if (e.blocking) blocking++;
            }

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField($"Toplam Entry: {manifest.entries.Count}", EditorStyles.boldLabel);

            EditorGUILayout.BeginHorizontal();
            ColorLabel($"Critical: {critical}", Color.red);
            ColorLabel($"High: {high}",         new Color(1f, 0.6f, 0f));
            ColorLabel($"Normal: {normal}",     Color.white);
            ColorLabel($"Low: {low}",           Color.yellow);
            ColorLabel($"Preload: {preload}",   Color.gray);
            EditorGUILayout.EndHorizontal();

            if (blocking > 0)
            {
                GUI.color = Color.red;
                EditorGUILayout.LabelField($"⚠ {blocking} blocking entry var — yükleme başarısız olursa sahne durur.");
                GUI.color = Color.white;
            }

            EditorGUILayout.EndVertical();
            GUILayout.Space(4);

            DrawDefaultInspector();
        }

        private static void ColorLabel(string text, Color color)
        {
            GUI.color = color;
            GUILayout.Label(text, EditorStyles.miniLabel);
            GUI.color = Color.white;
        }
    }
}
#endif
