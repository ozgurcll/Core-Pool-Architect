using UnityEditor;
using System.IO;

public class CSProjectPostprocessor : AssetPostprocessor
{
    private static void OnGeneratedCSProjectFiles()
    {
        string[] csprojFiles = Directory.GetFiles(Directory.GetCurrentDirectory(), "*.csproj", SearchOption.AllDirectories);

        foreach (string csprojFile in csprojFiles)
        {
            string content = File.ReadAllText(csprojFile);

            if (content.Contains("<LangVersion>9.0</LangVersion>"))
            {
                content = content.Replace("<LangVersion>9.0</LangVersion>", "<LangVersion>10.0</LangVersion>");
                File.WriteAllText(csprojFile, content);
                UnityEngine.Debug.Log($"Updated LangVersion to 10.0 in {csprojFile}");
            }
        }
    }
}