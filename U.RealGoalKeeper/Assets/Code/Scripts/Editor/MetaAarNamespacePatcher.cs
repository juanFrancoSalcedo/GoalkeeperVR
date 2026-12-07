using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEngine;

/// <summary>
/// Patches the duplicate "com.oculus.Integration" Android namespace that Meta XR AARs ship with.
/// Unity 6.3+ uses Gradle 9 / AGP 9, which requires every AAR module to have a unique namespace,
/// so Android builds fail with:
///   Namespace 'com.oculus.Integration' is used in multiple modules and/or libraries.
/// The patch is re-applied automatically before every Android build (and survives package cache wipes).
/// Remove this once the Meta XR SDK version in the project ships unique namespaces.
/// </summary>
public class MetaAarNamespacePatcher : IPreprocessBuildWithReport
{
    public int callbackOrder => -100;

    private const string Tag = "[MetaAarNamespacePatcher]";

    private static readonly (string packagePrefix, string aarRelativePath, string newNamespace)[] Patches =
    {
        ("com.meta.xr.sdk.core", "Plugins/AndroidOpenXR/OVRPlugin.aar", "com.oculus.Integration.core"),
        ("com.meta.xr.sdk.interaction", "Runtime/Plugins/Android/InteractionSdk.aar", "com.oculus.Integration.interaction"),
        ("com.meta.xr.sdk.voice", "Lib/Telemetry/Plugins/SDKTelemetry.aar", "com.oculus.Integration.telemetry"),
    };

    public void OnPreprocessBuild(BuildReport report)
    {
        if (report.summary.platform != BuildTarget.Android)
            return;

        ApplyAll();
    }

    [MenuItem("Build/Patch Meta AAR Namespaces")]
    public static void PatchManually()
    {
        ApplyAll();
        UnityEngine.Debug.Log($"{Tag} Done.");
    }

    private static void ApplyAll()
    {
        string sevenZip = GetSevenZipPath();
        if (!File.Exists(sevenZip))
        {
            UnityEngine.Debug.LogError($"{Tag} 7za not found at: {sevenZip}");
            return;
        }

        string packageCache = Path.GetFullPath(
            Path.Combine(Application.dataPath, "..", "Library", "PackageCache"));

        foreach (var (prefix, relativePath, newNamespace) in Patches)
            PatchAar(sevenZip, packageCache, prefix, relativePath, newNamespace);
    }

    // EditorApplication.sevenZipPath was added in Unity 6.3; fall back to the bundled path.
    private static string GetSevenZipPath()
    {
        var prop = typeof(EditorApplication).GetProperty(
            "sevenZipPath",
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);

        if (prop != null)
            return (string)prop.GetValue(null);

        string exe = Application.platform == RuntimePlatform.WindowsEditor ? "7z.exe" : "7za";
        return Path.Combine(EditorApplication.applicationContentsPath, "Tools", exe);
    }

    private static void PatchAar(string sevenZip, string packageCache, string packagePrefix,
                                 string aarRelativePath, string newNamespace)
    {
        string[] candidates = Directory.GetDirectories(
            packageCache, packagePrefix + "@*", SearchOption.TopDirectoryOnly);

        if (candidates.Length == 0)
        {
            UnityEngine.Debug.LogWarning($"{Tag} Package '{packagePrefix}' not found in PackageCache.");
            return;
        }

        foreach (string packageDir in candidates)
        {
            string aarPath = Path.Combine(
                packageDir, aarRelativePath.Replace('/', Path.DirectorySeparatorChar));

            if (!File.Exists(aarPath))
            {
                UnityEngine.Debug.LogWarning($"{Tag} AAR not found: {aarPath}");
                continue;
            }

            PatchSingleAar(sevenZip, aarPath, newNamespace);
        }
    }

    private static void PatchSingleAar(string sevenZip, string aarPath, string newNamespace)
    {
        string tmpDir = Path.Combine(
            Path.GetTempPath(), "MetaAarPatch_" + Path.GetFileNameWithoutExtension(aarPath));

        if (Directory.Exists(tmpDir))
            Directory.Delete(tmpDir, recursive: true);
        Directory.CreateDirectory(tmpDir);

        try
        {
            Run7za(sevenZip, $"x \"{aarPath}\" -o\"{tmpDir}\" -y");

            string manifestPath = Path.Combine(tmpDir, "AndroidManifest.xml");
            if (!File.Exists(manifestPath))
            {
                UnityEngine.Debug.LogWarning(
                    $"{Tag} No AndroidManifest.xml inside {Path.GetFileName(aarPath)}");
                return;
            }

            string xml = File.ReadAllText(manifestPath);
            string patched = PatchPackageAttribute(xml, newNamespace, out bool changed);

            if (!changed)
            {
                UnityEngine.Debug.Log(
                    $"{Tag} {Path.GetFileName(aarPath)} already has namespace {newNamespace}, skipping.");
                return;
            }

            File.WriteAllText(manifestPath, patched);

            File.Delete(aarPath);
            Run7za(sevenZip, $"a \"{aarPath}\" \"{tmpDir}{Path.DirectorySeparatorChar}*\" -tzip -mx=5");

            UnityEngine.Debug.Log($"{Tag} Patched {Path.GetFileName(aarPath)} -> {newNamespace}");
        }
        finally
        {
            if (Directory.Exists(tmpDir))
                Directory.Delete(tmpDir, recursive: true);
        }
    }

    private static void Run7za(string sevenZip, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = sevenZip,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var proc = Process.Start(psi);
        string stdout = proc.StandardOutput.ReadToEnd();
        string stderr = proc.StandardError.ReadToEnd();
        proc.WaitForExit();

        if (proc.ExitCode != 0)
            throw new Exception($"{Tag} 7za failed (exit {proc.ExitCode}):\n{stdout}\n{stderr}");
    }

    private static string PatchPackageAttribute(string xml, string newNamespace, out bool changed)
    {
        Match match = Regex.Match(xml, @"(?<=\bpackage="")[^""]*");
        if (!match.Success || match.Value == newNamespace)
        {
            changed = false;
            return xml;
        }

        changed = true;
        return xml.Substring(0, match.Index) + newNamespace + xml.Substring(match.Index + match.Length);
    }
}
