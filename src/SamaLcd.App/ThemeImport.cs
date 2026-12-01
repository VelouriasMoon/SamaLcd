using System.Diagnostics;
using System.IO;
using SamaLcd.Themes;

namespace SamaLcd.App;

/// <summary>Imports SAMA's .turtheme files: TurthemeExport (bundled, .NET Framework) dumps them, SamaImporter converts.</summary>
public static class ThemeImport
{
    public const string SamaDir = @"C:\Program Files (x86)\SAMA\SAMA\SAMA_Multi_Eng2";

    /// <summary>SAMA resolution folders for the screens we drive.</summary>
    public static readonly string[] Folders = ["480480r", "8001280"];

    public static string ExporterPath => Path.Combine(AppContext.BaseDirectory, "tools", "TurthemeExport", "TurthemeExport.exe");

    public static bool Available => File.Exists(ExporterPath) && Directory.Exists(Path.Combine(SamaDir, "theme"));

    /// <returns>(imported, failed, warnings) counts</returns>
    public static (int Imported, int Failed, int Warnings) ImportAll(Action<string> status)
    {
        string tmp = Path.Combine(Path.GetTempPath(), "SamaLcd-import-" + Guid.NewGuid().ToString("N")[..8]);
        int ok = 0, failed = 0, warn = 0;
        try
        {
            foreach (var res in Folders)
            {
                var src = Path.Combine(SamaDir, "theme", res);
                if (!Directory.Exists(src)) continue;
                status($"exporting SAMA themes ({res})");
                var psi = new ProcessStartInfo(ExporterPath, $"\"{src}\" \"{tmp}\" --sama \"{SamaDir}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                using var p = Process.Start(psi)!;
                var err = p.StandardError.ReadToEndAsync();
                Log.Write("import: " + p.StandardOutput.ReadToEnd().Trim().Replace(Environment.NewLine, " | "));
                p.WaitForExit();
                if (err.Result.Length > 0) Log.Write("import errors: " + err.Result.Trim());
            }
            foreach (var raw in Directory.Exists(tmp) ? Directory.GetDirectories(tmp).SelectMany(Directory.GetDirectories) : [])
            {
                try
                {
                    status($"converting {Path.GetFileName(raw)}");
                    var r = SamaImporter.Import(raw, AppSettings.ThemesFolder, SamaDir);
                    ok++;
                    warn += r.Warnings.Count;
                    if (r.Warnings.Count > 0) Log.Write($"import {r.Name}: {string.Join("; ", r.Warnings)}");
                }
                catch (Exception ex)
                {
                    failed++;
                    Log.Write($"import {raw} failed: {ex.Message}");
                }
            }
        }
        finally
        {
            try { Directory.Delete(tmp, recursive: true); } catch { }
        }
        return (ok, failed, warn);
    }
}
