#if UNITY_EDITOR
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using ResourceSystem.Addressables;

namespace ResourceSystem.Editor
{
    /// <summary>
    /// AssetManifestSO için detaylı özet istatistikler ve grup analizi gösteren özel inspector.
    /// </summary>
    [CustomEditor(typeof(AssetManifestSO))]
    public sealed class AssetManifestSOInspector : UnityEditor.Editor
    {
        public override void OnInspectorGUI()
        {
            var manifest = (AssetManifestSO)target;

            // Özet istatistikler
            int critical = 0, high = 0, normal = 0, low = 0, preload = 0, blocking = 0;
            var groups = new HashSet<string>();

            foreach (var e in manifest.entries)
            {
                switch (e.priority)
                {
                    case LoadPriority.Critical: critical++; break;
                    case LoadPriority.High:     high++;     break;
                    case LoadPriority.Normal:   normal++;   break;
                    case LoadPriority.Low:      low++;      break;
                    case LoadPriority.Preload:  preload++;  break;
                }
                if (e.blocking) blocking++;
                if (!string.IsNullOrEmpty(e.groupTag)) groups.Add(e.groupTag);
            }

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField($"Toplam Entry: {manifest.entries.Count} | Gruplar: {groups.Count}", EditorStyles.boldLabel);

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

            if (manifest.concurrentLoadOverride > 0)
            {
                EditorGUILayout.HelpBox($"Özel Eşzamanlılık Sınırı: En fazla {manifest.concurrentLoadOverride} paralel indirme.", MessageType.Info);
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
