using System.Diagnostics;
using System.IO;

namespace SamaLcd.App.Editor;

/// <summary>
/// Decodes a theme's background video with ffmpeg into raw BGRA frames at the theme size, looping
/// in real time, so the editor canvas can show what the screen will play.
/// </summary>
public sealed class VideoPreview : IDisposable
{
    private readonly Process _ffmpeg;
    private readonly Thread _reader;
    private readonly object _lock = new();
    private byte[]? _latest;
    private int _version;
    private volatile bool _stop;

    public int Width { get; }
    public int Height { get; }

    /// <param name="uprightFromPanel">The file is pre-rotated for the 8" case (SAMA videos): rotate it back.</param>
    private VideoPreview(string ffmpeg, string file, int width, int height, bool uprightFromPanel)
    {
        Width = width;
        Height = height;
        string rotate = uprightFromPanel ? "transpose=2," : "";
        string vf = $"{rotate}scale={width}:{height}:force_original_aspect_ratio=increase,crop={width}:{height},fps=24";
        var psi = new ProcessStartInfo(ffmpeg,
            $"-hide_banner -loglevel error -stream_loop -1 -re -i \"{file}\" -an -vf \"{vf}\" -f rawvideo -pix_fmt bgra -")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        _ffmpeg = Process.Start(psi)!;
        _ffmpeg.PriorityClass = ProcessPriorityClass.BelowNormal;
        _ffmpeg.ErrorDataReceived += (_, _) => { };
        _ffmpeg.BeginErrorReadLine();
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "Video preview" };
        _reader.Start();
    }

    public static VideoPreview? TryStart(string? file, int width, int height, bool uprightFromPanel)
    {
        if (file == null || !File.Exists(file) || width <= 0 || height <= 0) return null;
        var ffmpeg = VideoPrep.FindFfmpeg(null);
        if (ffmpeg == null) return null;
        try { return new VideoPreview(ffmpeg, file, width, height, uprightFromPanel); }
        catch (Exception ex)
        {
            Log.Write($"editor: video preview failed: {ex.Message}");
            return null;
        }
    }

    private void ReadLoop()
    {
        int size = Width * Height * 4;
        var stream = _ffmpeg.StandardOutput.BaseStream;
        while (!_stop)
        {
            var buf = new byte[size];
            int got = 0;
            while (got < size)
            {
                int n;
                try { n = stream.Read(buf, got, size - got); }
                catch { return; }
                if (n <= 0) return; // ffmpeg ended
                got += n;
            }
            lock (_lock)
            {
                _latest = buf;
                _version++;
            }
        }
    }

    /// <summary>Returns the newest frame if it changed since <paramref name="version"/>.</summary>
    public bool TryGetFrame(ref int version, out byte[]? frame)
    {
        lock (_lock)
        {
            frame = _latest;
            if (_latest == null || _version == version) return false;
            version = _version;
            return true;
        }
    }

    public void Dispose()
    {
        _stop = true;
        try { if (!_ffmpeg.HasExited) _ffmpeg.Kill(); } catch { }
        _ffmpeg.Dispose();
    }
}
