using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SamaLcd.Core;

namespace SamaLcd.App;

/// <summary>
/// Converts a theme's background video into what the screen's player expects (H.264 MP4 at the panel's
/// native resolution and orientation, no B-frames, no audio — same settings SAMA uses) and caches it.
/// </summary>
public static class VideoPrep
{
    public static string CacheFolder => Path.Combine(AppSettings.Folder, "cache");

    public static string? FindFfmpeg(string? configured)
    {
        if (!string.IsNullOrEmpty(configured) && File.Exists(configured)) return configured;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), "ffmpeg.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }
        var sama = @"C:\Program Files (x86)\SAMA\SAMA\SAMA_Multi_Eng2\ffmpeg.exe";
        return File.Exists(sama) ? sama : null;
    }

    /// <summary>
    /// Clips shorter than this are repeated end-to-end into one longer file. The screens' video player
    /// degrades when it restarts a loop many times a second (a 0.4 s clip stopped after ~2 minutes),
    /// which is also why SAMA themes with GIFs/short videos "eventually went still".
    /// </summary>
    public const double MinLoopSeconds = 10, TargetLoopSeconds = 30;

    /// <summary>Stable short id for a source video + target format (used for cache and device file names).</summary>
    public static string Id(string source, DeviceProfile profile, PanelRotation rot, bool flip = false)
    {
        var fi = new FileInfo(source);
        var key = $"v2|{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{profile.UsbId}|{rot}|{flip}";
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
    }

    /// <summary>Returns the file to upload (cached), converting and/or loop-extending if necessary.</summary>
    public static string Prepare(string source, DeviceProfile profile, PanelRotation rot, string? ffmpegSetting, Action<string> status,
        bool panelNative = false, bool flip = false)
    {
        if (!File.Exists(source)) throw new FileNotFoundException("background video not found", source);
        Directory.CreateDirectory(CacheFolder);
        string id = Id(source, profile, rot, flip);
        string outFile = Path.Combine(CacheFolder, $"{id}_{profile.PanelWidth}x{profile.PanelHeight}.mp4");
        if (File.Exists(outFile) && new FileInfo(outFile).Length > 0)
        {
            Touch(outFile);
            return outFile;
        }

        string? ffmpeg = FindFfmpeg(ffmpegSetting);
        if (ffmpeg == null)
        {
            if (panelNative) return source; // can't loop-extend, but it is playable as-is
            throw new InvalidOperationException("ffmpeg not found (install it, or set FfmpegPath in settings.json)");
        }

        double duration = Duration(ffmpeg, source);
        int loops = duration > 0 && duration < MinLoopSeconds ? (int)Math.Ceiling(TargetLoopSeconds / duration) - 1 : 0;
        string loopArg = loops > 0 ? $"-stream_loop {loops} " : "";
        string tmp = outFile + ".part.mp4";

        if (panelNative)
        {
            // already encoded for this panel (e.g. imported from SAMA): only repeat short clips, losslessly
            if (loops == 0) return source;
            status("preparing video");
            RunFfmpeg(ffmpeg, $"-hide_banner -y {loopArg}-i \"{source}\" -map 0:v:0 -c copy -an -movflags +faststart -f mp4 \"{tmp}\"");
        }
        else
        {
            // scale/crop to the logical size, then rotate into panel orientation
            var (lw, lh) = profile.LogicalSize(rot);
            // the screen rotates videos 180° itself when flip is on; pre-rotate so the result is upright
            var effective = flip ? rot switch
            {
                PanelRotation.Ccw90 => PanelRotation.Cw90,
                PanelRotation.Cw90 => PanelRotation.Ccw90,
                PanelRotation.Rotate180 => PanelRotation.None,
                _ => PanelRotation.Rotate180,
            } : rot;
            string transpose = effective switch
            {
                PanelRotation.Ccw90 => ",transpose=2",
                PanelRotation.Cw90 => ",transpose=1",
                PanelRotation.Rotate180 => ",transpose=1,transpose=1",
                _ => "",
            };
            string vf = $"scale={lw}:{lh}:force_original_aspect_ratio=increase,crop={lw}:{lh}{transpose},setsar=1:1";
            status("converting video");
            RunFfmpeg(ffmpeg, $"-hide_banner -y {loopArg}-i \"{source}\" -vf \"{vf}\" -c:v libx264 -x264opts bframes=0 -preset faster -crf 20 " +
                              $"-r 24 -an -pix_fmt yuv420p -movflags +faststart -f mp4 \"{tmp}\"");
        }
        if (!File.Exists(tmp)) throw new InvalidOperationException("ffmpeg produced no output");
        File.Move(tmp, outFile, overwrite: true);
        if (loops > 0) Log.Write($"video: {Path.GetFileName(source)} is {duration:0.##} s; repeated {loops + 1}x to reduce loop restarts on the screen");
        return outFile;
    }

    private static void Touch(string file)
    {
        try { File.SetLastWriteTime(file, DateTime.Now); } catch { }
    }

    /// <summary>
    /// Remove leftovers and old conversions: partial files, files unused for 30 days, and the oldest
    /// files beyond 2 GB. Cached files are "used" (touched) whenever a screen plays them.
    /// </summary>
    public static void CleanCache()
    {
        try
        {
            if (!Directory.Exists(CacheFolder)) return;
            var files = new DirectoryInfo(CacheFolder).GetFiles().OrderByDescending(f => f.LastWriteTime).ToList();
            long total = 0;
            int removed = 0;
            foreach (var f in files)
            {
                bool partial = f.Name.EndsWith(".part.mp4", StringComparison.OrdinalIgnoreCase);
                bool stale = DateTime.Now - f.LastWriteTime > TimeSpan.FromDays(30);
                bool overCap = total + f.Length > 2L * 1024 * 1024 * 1024;
                if (partial || stale || overCap)
                {
                    try { f.Delete(); removed++; } catch { }
                    continue;
                }
                total += f.Length;
            }
            if (removed > 0) Log.Write($"cache: removed {removed} old file(s), {total / 1048576.0:0.#} MB kept");
        }
        catch (Exception ex)
        {
            Log.Write($"cache cleanup failed: {ex.Message}");
        }
    }

    /// <summary>Video duration in seconds from ffmpeg's banner, or 0 if unknown.</summary>
    private static double Duration(string ffmpeg, string file)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpeg, $"-hide_banner -i \"{file}\"")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            using var p = Process.Start(psi)!;
            string err = p.StandardError.ReadToEnd();
            p.WaitForExit(10000);
            var m = System.Text.RegularExpressions.Regex.Match(err, @"Duration: (\d+):(\d+):(\d+(?:\.\d+)?)");
            if (!m.Success) return 0;
            return int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 +
                   double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    private static void RunFfmpeg(string ffmpeg, string args)
    {
        Log.Write($"ffmpeg {args}");
        var psi = new ProcessStartInfo(ffmpeg, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        using var p = Process.Start(psi)!;
        p.PriorityClass = ProcessPriorityClass.BelowNormal;
        var errTask = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEnd();
        if (!p.WaitForExit(TimeSpan.FromMinutes(15)))
        {
            try { p.Kill(); } catch { }
            throw new TimeoutException("video conversion took too long");
        }
        string err = errTask.Result;
        if (p.ExitCode != 0)
        {
            var tail = err.Length > 600 ? err[^600..] : err;
            throw new InvalidOperationException($"ffmpeg failed ({p.ExitCode}): {tail}");
        }
    }
}
