using System.Diagnostics;
using System.IO;

namespace SamaLcd.App;

/// <summary>
/// Picks up a staged build from "..\SamaLcd-update" next to the install folder (written by
/// tools\publish.ps1 while the app is running), then exits, copies it over and restarts.
/// The restart inherits this process's elevation, so there is no UAC prompt.
/// </summary>
public static class Updater
{
    public static string InstallDir => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
    public static string StagingDir => Path.Combine(Path.GetDirectoryName(InstallDir)!, Path.GetFileName(InstallDir) + "-update");

    /// <summary>A complete staged build is present (publish writes "ready" last).</summary>
    public static bool UpdateReady() =>
        File.Exists(Path.Combine(StagingDir, "ready")) && File.Exists(Path.Combine(StagingDir, "SamaLcd.exe"));

    /// <summary>Start a helper that waits for this process to exit, installs the update and relaunches.</summary>
    public static void ApplyAndRestart()
    {
        int pid = Environment.ProcessId;
        string script = Path.Combine(Path.GetTempPath(), "SamaLcd-update.cmd");
        File.WriteAllText(script, $"""
            @echo off
            :wait
            tasklist /FI "PID eq {pid}" | find "{pid}" >nul && (timeout /t 1 /nobreak >nul & goto wait)
            del "{StagingDir}\ready" >nul 2>&1
            robocopy "{StagingDir}" "{InstallDir}" /E /IS /IT /MOVE /R:5 /W:1 /NFL /NDL /NJH /NJS /NP >nul
            rmdir /s /q "{StagingDir}" >nul 2>&1
            start "" "{InstallDir}\SamaLcd.exe"
            del "%~f0"
            """);
        Log.Write("update: installing staged build and restarting");
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        });
    }
}
