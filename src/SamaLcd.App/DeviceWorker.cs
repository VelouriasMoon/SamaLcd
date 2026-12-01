using SamaLcd.Core;
using SkiaSharp;

namespace SamaLcd.App;

/// <summary>
/// Owns one screen: connects (with soft restart), renders content when it changes, sends only the
/// changed pixels, blanks on sleep / monitor-off, and reconnects after errors or unplugging.
/// All serial I/O happens on this worker's thread; other threads only set flags and wake it.
/// </summary>
public sealed class DeviceWorker : IDisposable
{
    private readonly DeviceProfile _profile;
    private readonly Func<AppSettings> _appSettings;
    private readonly Thread _thread;
    private readonly AutoResetEvent _wake = new(false);
    private readonly ManualResetEventSlim _released = new(true);
    private readonly object _lock = new();

    private DeviceSettings _settings;
    private IScreenContent? _content;
    private LcdDevice? _dev;

    private volatile bool _stop, _suspended, _displayOff, _dirty = true, _resetRequested, _brightnessDirty;
    private bool _blank;
    private DateTime? _next;
    private int _failures;

    public event Action? StatusChanged;
    public string Status { get; private set; } = "starting";
    public DeviceProfile Profile => _profile;
    public DeviceSettings Settings { get { lock (_lock) return _settings; } }

    public DeviceWorker(DeviceProfile profile, DeviceSettings settings, Func<AppSettings> appSettings)
    {
        _profile = profile;
        _settings = settings;
        _appSettings = appSettings;
        _thread = new Thread(Run) { IsBackground = true, Name = $"LCD {profile.Name}" };
        _thread.Start();
    }

    // ------------------------------------------------------------------ requests from other threads

    /// <summary>Settings were edited (content, rotation, enabled). Re-render and resend.</summary>
    public void ApplySettings()
    {
        _videoFailed = null;
        _videoAttempts = 0;
        _videoRetryTick = 0;
        lock (_lock)
        {
            _content?.Dispose();
            _content = null;
        }
        _brightnessDirty = true;
        _dirty = true;
        _wake.Set();
    }

    /// <summary>System is going to sleep: blank the screen and release the port. Blocks up to <paramref name="timeoutMs"/>.</summary>
    public void Suspend(int timeoutMs = 3000)
    {
        _released.Reset();
        _suspended = true;
        _wake.Set();
        if (!_released.Wait(timeoutMs)) Log.Write($"{_profile.Name}: suspend timed out");
    }

    /// <summary>System woke up: reconnect from scratch.</summary>
    public void Resume()
    {
        _suspended = false;
        _dirty = true;
        _wake.Set();
    }

    public void SetDisplayOff(bool off)
    {
        _displayOff = off;
        _brightnessDirty = true;
        _dirty = true;
        _wake.Set();
    }

    public void Reset()
    {
        _resetRequested = true;
        _wake.Set();
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        _thread.Join(5000);
        _content?.Dispose();
    }

    // ------------------------------------------------------------------ worker

    private void SetStatus(string s)
    {
        if (s == Status) return;
        Status = s;
        Log.Write($"{_profile.Name}: {s}");
        StatusChanged?.Invoke();
    }

    private void Run()
    {
        while (!_stop)
        {
            try
            {
                Step();
                _failures = 0;
            }
            catch (Exception ex)
            {
                _failures++;
                Log.Write($"{_profile.Name}: error: {ex.GetType().Name}: {ex.Message}");
                Disconnect(blank: false);
                if (DeviceRecovery.IsStaleDeviceError(ex) && !_suspended && TryRecover())
                    continue;
                SetStatus("error, retrying");
                _wake.WaitOne(Math.Min(30000, 2000 * _failures));
            }
        }
        Disconnect(blank: false);
        _released.Set();
    }

    private DateTime _lastRecovery = DateTime.MinValue;

    /// <summary>Restart the USB device in Windows (stale connection after resume). Rate-limited.</summary>
    private bool TryRecover()
    {
        if (DateTime.Now - _lastRecovery < TimeSpan.FromSeconds(30)) return false;
        _lastRecovery = DateTime.Now;
        if (!DeviceRecovery.IsElevated)
        {
            SetStatus("stuck after sleep — needs admin to recover");
            return false;
        }
        SetStatus("recovering USB device");
        bool ok = DeviceRecovery.RestartDevice(_profile, m => Log.Write(m));
        // give Windows time to re-enumerate the device and its COM port
        _wake.WaitOne(4000);
        return ok;
    }

    private void Step()
    {
        var settings = Settings;

        if (_suspended || !settings.Enabled)
        {
            Disconnect(blank: true);
            SetStatus(_suspended ? "sleeping" : "disabled");
            _released.Set();
            _wake.WaitOne();
            return;
        }

        if (_dev == null)
        {
            var found = DeviceDiscovery.Find().FirstOrDefault(d => d.Profile == _profile);
            if (found == null)
            {
                SetStatus("not connected");
                _wake.WaitOne(3000);
                return;
            }
            SetStatus($"connecting on {found.Port}");
            var dev = new LcdDevice(found.Port, _profile) { Log = m => Log.Write(m) };
            try
            {
                dev.Connect(_displayOff ? (byte)0 : settings.Brightness, _appSettings().RestartOnConnect, Flip(settings));
            }
            catch
            {
                dev.Dispose();
                throw;
            }
            _dev = dev;
            _blank = _displayOff;
            _dirty = true;
            _playing = null;
            _overVideo = false;
            SetStatus($"connected on {found.Port}");
        }

        if (_resetRequested)
        {
            _resetRequested = false;
            SetStatus("resetting");
            _dev.Restart();
            _dev.EnterImageMode(_displayOff ? (byte)0 : settings.Brightness, Flip(settings));
            _dirty = true;
            _playing = null;
            _overVideo = false;
            _videoFailed = null;
            SetStatus($"connected on {_dev.PortName}");
        }

        if (_displayOff)
        {
            if (!_blank) { _dev.SetBrightness(0); _blank = true; SetStatus("monitors off"); }
            _wake.WaitOne();
            return;
        }

        if (_blank || _brightnessDirty)
        {
            _brightnessDirty = false;
            _blank = false;
            _dev.SetBrightness(settings.Brightness);
            SetStatus($"connected on {_dev.PortName}");
        }

        EnsureVideo(settings);

        var now = DateTime.Now;
        if (_dirty || (_next is DateTime n && now >= n))
        {
            _dirty = false;
            SendFrame(settings, now);
            _next = Content(settings).NextChange(now);
        }

        VideoWatchdog();

        int waitMs = _next is DateTime due ? (int)Math.Clamp((due - DateTime.Now).TotalMilliseconds, 0, int.MaxValue) : -1;
        if (_overVideo && (waitMs < 0 || waitMs > 2000)) waitMs = 2000; // keep watching the video player
        _wake.WaitOne(waitMs);
    }

    private IScreenContent Content(DeviceSettings s)
    {
        lock (_lock)
        {
            return _content ??= s.Content switch
            {
                ContentKind.Image when !string.IsNullOrEmpty(s.ImagePath) => new ImageContent(s.ImagePath),
                ContentKind.Theme when !string.IsNullOrEmpty(s.Theme) =>
                    new ThemeContent(System.IO.Path.IsPathRooted(s.Theme) ? s.Theme : System.IO.Path.Combine(AppSettings.ThemesFolder, s.Theme), Services.Sensors, s),
                _ => new ClockContent(),
            };
        }
    }

    private string? _playing;      // device path of the video currently playing
    private bool _overVideo;       // frames are overlays on top of that video
    private string? _videoFailed;  // source that failed to convert/upload/play; don't retry until settings change

    /// <summary>Make the screen play the content's background video (convert + upload once), or stop it.</summary>
    private void EnsureVideo(DeviceSettings s)
    {
        var dev = _dev!;
        var content = Content(s);
        var src = content.BackgroundVideo;
        if (src == null || src == _videoFailed)
        {
            if (_overVideo)
            {
                dev.EnterImageMode(s.Brightness, Flip(s));
                _overVideo = false;
                _playing = null;
                _dirty = true;
            }
            return;
        }
        var rot = s.Rotation ?? _profile.DefaultRotation;
        string devPath;
        string local;
        try
        {
            // Decide first whether anything needs to happen: this runs on every screen update, and
            // touching the slot table saves settings.json (it used to rewrite the file every second).
            string id = VideoPrep.Id(src, _profile, rot, Flip(s) != 0);
            if (_playing != null && _playingId == id) return;
            if (Environment.TickCount64 < _videoRetryTick) return;
            devPath = dev.VideoDirectory + $"samalcd_slot{SlotFor(s, id)}.mp4";
            _playingId = null;
            // problems here are about the file itself (missing, ffmpeg failure)
            local = VideoPrep.Prepare(src, _profile, rot, _appSettings().FfmpegPath, SetStatus, content.BackgroundVideoPanelNative, Flip(s) != 0);
        }
        catch (Exception ex)
        {
            VideoProblem(src, $"cannot prepare video: {ex.Message}");
            return;
        }

        // Talking to the screen: any error here (no reply, timeouts) propagates to the normal
        // reconnect/USB-recovery path and the video is retried afterwards. It must never mark the
        // video as failed — that left a black background after the screen hung once.
        long size = new System.IO.FileInfo(local).Length;
        if (_forceUpload || dev.FileSize(devPath) != size)
        {
            _forceUpload = false;
            SetStatus("uploading video");
            int lastPct = -1;
            using (var fs = System.IO.File.OpenRead(local))
            {
                dev.Upload(devPath, fs, new Progress(p =>
                {
                    int pct = (int)(p * 100);
                    if (pct / 5 != lastPct / 5) { lastPct = pct; SetStatus($"uploading video {pct}%"); }
                }));
            }
            // SAMA soft-restarts the screen after every upload
            dev.Restart();
            dev.EnterImageMode(s.Brightness, Flip(s));
        }
        if (!dev.StartVideo(devPath, s.Brightness))
        {
            VideoProblem(src, $"screen refused to play {devPath}");
            return;
        }
        _videoAttempts = 0;
        _playing = devPath;
        _playingId = VideoPrep.Id(src, _profile, rot, Flip(s) != 0);
        _overVideo = true;
        _videoStartTick = _lastProgressTick = Environment.TickCount64;
        _lastRender = -1;
        _dirty = true;
        SetStatus($"connected on {dev.PortName} (video)");
    }

    /// <summary>SAMA's imgFlip: the screen rotates stored videos 180°. SAMA always enabled it for the 8" case.</summary>
    private byte Flip(DeviceSettings s) => (s.FlipVideo ?? _profile == DeviceProfile.Case8) ? (byte)1 : (byte)0;

    public const int VideoSlotCount = 4;
    private string? _playingId;
    private bool _forceUpload;

    /// <summary>Slot holding this video on the screen; picks (and claims) the least recently used one if new.</summary>
    private int SlotFor(DeviceSettings s, string id)
    {
        lock (AppSettings.SaveLock)
        {
            var slots = s.VideoSlots;
            var hit = slots.FirstOrDefault(x => x.Id == id);
            if (hit == null)
            {
                int free = Enumerable.Range(0, VideoSlotCount).FirstOrDefault(i => slots.All(x => x.Slot != i), -1);
                if (free >= 0)
                {
                    hit = new VideoSlot { Slot = free, Id = id };
                    slots.Add(hit);
                }
                else
                {
                    hit = slots.OrderBy(x => x.LastUsed).First();
                    hit.Id = id;
                    _forceUpload = true; // the slot holds another video: always overwrite
                }
            }
            hit.LastUsed = DateTime.Now;
        }
        try { _appSettings().Save(); } catch { }
        return s.VideoSlots.First(x => x.Id == id).Slot;
    }

    private int _videoAttempts;
    private long _videoRetryTick;

    /// <summary>A problem with the video itself: retry a few times, then give up until settings change.</summary>
    private void VideoProblem(string src, string message)
    {
        _videoAttempts++;
        Log.Write($"{_profile.Name}: video problem ({_videoAttempts}/3): {message}");
        if (_videoAttempts >= 3)
        {
            _videoFailed = src;
            SetStatus("video failed (see log)");
        }
        else
        {
            _videoRetryTick = Environment.TickCount64 + 10_000;
            SetStatus("video problem, retrying");
        }
    }

    private long _videoStartTick, _lastProgressTick;
    private int _lastRender = -1;
    private readonly List<long> _videoRecoveries = [];

    /// <summary>
    /// The screens' video player can stall or crash after a long time (it answers polls with a frozen or
    /// reset renderCnt, or not at all). Restart playback when the frame counter stops advancing, and
    /// soft-restart the screen if that keeps happening.
    /// </summary>
    private void VideoWatchdog()
    {
        var dev = _dev;
        if (!_overVideo || dev == null) return;
        long now = Environment.TickCount64;
        if (now - dev.LastPollTick >= 2000) dev.Poll(); // static overlays send no frames, so poll here
        var st = dev.LastPoll;
        if (st.Answered && st.RenderCount is int c)
        {
            if (c > _lastRender && c > 0)
            {
                _lastRender = c;
                _lastProgressTick = now;
                return;
            }
            if (c < _lastRender) _lastRender = c; // player restarted from 0: not progress
        }
        if (now - _videoStartTick < 8000 || now - _lastProgressTick < 8000) return;

        _videoRecoveries.RemoveAll(t => now - t > 120_000);
        _videoRecoveries.Add(now);
        bool hung = !st.Answered;
        Log.Write($"{_profile.Name}: video stalled (answered={st.Answered}, renderCnt={st.RenderCount?.ToString() ?? "-"}); " +
                  (_videoRecoveries.Count >= 3 || hung ? "soft-restarting the screen" : "restarting playback"));
        if (_videoRecoveries.Count >= 3 || hung)
        {
            _videoRecoveries.Clear();
            _resetRequested = true;
        }
        _playing = null; // EnsureVideo plays it again on the next step
        _videoStartTick = _lastProgressTick = now;
        _wake.Set();
    }

    private sealed class Progress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }

    private SKSurface? _surface;
    private (int W, int H) _surfaceSize;

    private void SendFrame(DeviceSettings s, DateTime now)
    {
        var rot = s.Rotation ?? _profile.DefaultRotation;
        var (w, h) = _profile.LogicalSize(rot);
        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (_surface == null || _surfaceSize != (w, h))
        {
            _surface?.Dispose();
            _surface = SKSurface.Create(info);
            _surfaceSize = (w, h);
        }
        var canvas = _surface.Canvas;
        canvas.Save();
        Content(s).Render(canvas, w, h, now);
        canvas.Restore();

        var pixels = new byte[w * h * 4];
        // the screen composites overlays with straight (non-premultiplied) alpha, like GDI+ ARGB
        var readInfo = info.WithAlphaType(SKAlphaType.Unpremul);
        unsafe
        {
            fixed (byte* p = pixels) _surface.ReadPixels(readInfo, (nint)p, w * 4, 0, 0);
        }
        _dev!.SendFrame(FrameEncoder.ToPanel(pixels, w, h, rot), _overVideo);
    }

    private void Disconnect(bool blank)
    {
        var dev = _dev;
        _dev = null;
        if (dev == null) return;
        try
        {
            // Note: cmd 135 (SAMA's "release") is deliberately not sent; its effect is unknown and it
            // might hand the screen back to on-device playback with the backlight on.
            if (blank && dev.IsOpen) dev.SetBrightness(0);
        }
        catch (Exception ex)
        {
            Log.Write($"{_profile.Name}: disconnect: {ex.Message}");
        }
        dev.Dispose();
    }
}
