using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;

namespace SamaLcd.App;

/// <summary>
/// Autostart via a scheduled task that runs at logon with highest privileges (no UAC prompt),
/// no time limit and no battery restrictions. Also disables SAMA's own autostart task.
/// </summary>
public static class Autostart
{
    private const string TaskName = "SamaLcd";

    public static bool IsEnabled() => Schtasks($"/Query /TN \"{TaskName}\"", out _) == 0;

    public static bool Enable()
    {
        RemoveLegacyRunKey();
        string user = WindowsIdentity.GetCurrent().Name;
        string exe = Environment.ProcessPath!;
        string xml = $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo><Description>SamaLcd - drives the AIO and case LCD screens</Description></RegistrationInfo>
              <Triggers>
                <LogonTrigger><Enabled>true</Enabled><UserId>{SecurityElement.Escape(user)}</UserId><Delay>PT5S</Delay></LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(user)}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
              </Settings>
              <Actions Context="Author">
                <Exec><Command>{SecurityElement.Escape(exe)}</Command></Exec>
              </Actions>
            </Task>
            """;
        var file = Path.Combine(Path.GetTempPath(), "SamaLcd.task.xml");
        File.WriteAllText(file, xml, System.Text.Encoding.Unicode);
        try
        {
            int rc = Schtasks($"/Create /TN \"{TaskName}\" /XML \"{file}\" /F", out var output);
            Log.Write($"autostart: create task -> {rc}: {output}");
            return rc == 0;
        }
        finally
        {
            File.Delete(file);
        }
    }

    public static bool Disable()
    {
        RemoveLegacyRunKey();
        int rc = Schtasks($"/Delete /TN \"{TaskName}\" /F", out var output);
        Log.Write($"autostart: delete task -> {rc}: {output}");
        return rc == 0;
    }

    /// <summary>SAMA registers "TempMonitor_&lt;brand&gt;" tasks. Returns names of enabled ones.</summary>
    public static List<string> SamaTasks()
    {
        var names = new List<string>();
        if (Schtasks("/Query /FO CSV /NH", out var output) != 0) return names;
        foreach (var line in output.Split('\n'))
        {
            var cols = line.Split("\",\"");
            if (cols.Length < 3) continue;
            string name = cols[0].Trim('"', '\\', '\r');
            string status = cols[2].Trim('"', '\r');
            if (name.StartsWith("TempMonitor", StringComparison.OrdinalIgnoreCase) && !status.Equals("Disabled", StringComparison.OrdinalIgnoreCase))
                names.Add(name);
        }
        return names.Distinct().ToList();
    }

    public static void DisableSamaTasks()
    {
        foreach (var t in SamaTasks())
        {
            int rc = Schtasks($"/Change /TN \"{t}\" /DISABLE", out var output);
            Log.Write($"disable SAMA task {t} -> {rc}: {output}");
        }
    }

    private static void RemoveLegacyRunKey()
    {
        using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
        k?.DeleteValue("SamaLcd", false);
    }

    private static int Schtasks(string args, out string output)
    {
        var psi = new ProcessStartInfo("schtasks.exe", args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        using var p = Process.Start(psi)!;
        output = (p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd()).Trim();
        p.WaitForExit(15000);
        return p.ExitCode;
    }
}
