using System.Buffers.Binary;
using System.IO.Ports;
using System.Text;

namespace SamaLcd.Core;

public class LcdProtocolException(string message) : IOException(message);

/// <summary>
/// One connection to a display. Not thread-safe: use from a single worker.
/// Frames passed in are BGRA in panel orientation, PanelWidth x PanelHeight.
/// </summary>
public sealed class LcdDevice : IDisposable
{
    private SerialPort? _port;
    private byte[]? _prev;         // last frame the device has (panel orientation)
    private bool _prevHadMask;
    private uint _seq;
    private int _pollsSinceFull;
    private long _lastPoll;

    public string PortName { get; }
    public DeviceProfile Profile { get; }
    public string? Identity { get; private set; }   // e.g. "chs_8inch.dev1_rom1.90"
    public double RomVersion { get; private set; }
    public bool IsOpen => _port?.IsOpen == true;
    public Action<string>? Log { get; set; }

    public LcdDevice(string portName, DeviceProfile profile)
    {
        PortName = portName;
        Profile = profile;
    }

    public int FrameBytes => Profile.PanelWidth * Profile.PanelHeight * 4;

    // ---------------------------------------------------------------- transport

    public void Open()
    {
        Close();
        var p = new SerialPort(PortName, 115200, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = true,
            RtsEnable = true,
            ReadTimeout = 100,
            WriteTimeout = 5000,
            ReadBufferSize = 64 * 1024,
            WriteBufferSize = 1024 * 1024,
        };
        p.Open();
        _port = p;
        _prev = null;
    }

    public void Close()
    {
        try { _port?.Close(); } catch { /* device may already be gone */ }
        _port?.Dispose();
        _port = null;
        _prev = null;
    }

    public void Dispose() => Close();

    private SerialPort Port => _port ?? throw new InvalidOperationException("device not open");

    private void Send(byte cmd, int length, ReadOnlySpan<byte> payload = default, byte flag = 0)
    {
        var pkt = Protocol.Packet(cmd, length, payload, flag);
        Port.Write(pkt, 0, pkt.Length);
    }

    private void SendBulk(ReadOnlySpan<byte> data)
    {
        var buf = Protocol.Chunk(data);
        Port.Write(buf, 0, buf.Length);
    }

    /// <summary>
    /// Bulk data with one write per 250-byte chunk, so every chunk is its own USB transfer (as SAMA does).
    /// Required for file uploads: the 8" firmware miscounts chunks when they arrive coalesced.
    /// </summary>
    private void SendBulkChunked(ReadOnlySpan<byte> data)
    {
        var buf = Protocol.Chunk(data);
        for (int o = 0; o < buf.Length; o += Protocol.PacketSize)
            Port.Write(buf, o, Protocol.PacketSize);
    }

    private void DiscardInput()
    {
        try { Port.DiscardInBuffer(); } catch (IOException) { }
    }

    /// <summary>Read one reply (NUL-terminated UTF-8). Returns "" on timeout.</summary>
    private string Reply(int timeoutMs = 1000)
    {
        var buf = new byte[16384];
        int len = 0;
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline && len < buf.Length)
        {
            try
            {
                int n = Port.Read(buf, len, buf.Length - len);
                if (n > 0)
                {
                    len += n;
                    // replies arrive in one USB transfer; give a short grace period for the rest
                    deadline = Math.Min(deadline, Environment.TickCount64 + 30);
                }
            }
            catch (TimeoutException) { if (len > 0) break; }
        }
        int z = Array.IndexOf(buf, (byte)0, 0, len);
        return Encoding.UTF8.GetString(buf, 0, z >= 0 ? z : len);
    }

    private string Request(byte cmd, int length, ReadOnlySpan<byte> payload = default, byte flag = 0, int timeoutMs = 1000)
    {
        DiscardInput();
        Send(cmd, length, payload, flag);
        var r = Reply(timeoutMs);
        if (cmd != Cmd.Poll || !r.StartsWith("needReSend:0", StringComparison.Ordinal))
            Log?.Invoke($"{PortName} cmd {cmd} -> '{r}'");
        return r;
    }

    // ---------------------------------------------------------------- basic commands

    public string Hello()
    {
        var r = Request(Cmd.Hello, 1, [0xC5, 0xD3]);
        if (string.IsNullOrEmpty(r)) throw new LcdProtocolException($"{PortName}: no reply to hello");
        Identity = r;
        int i = r.IndexOf("rom", StringComparison.Ordinal);
        if (i >= 0 && double.TryParse(r.AsSpan(i + 3), System.Globalization.CultureInfo.InvariantCulture, out var v))
            RomVersion = v;
        return r;
    }

    public void SetBrightness(byte value) => Send(Cmd.Brightness, 1, [value]);

    /// <summary>
    /// Soft-restart the display's on-device service (cmd 130) and reconnect.
    /// Clears stuck render states (e.g. deltas accepted but never drawn after video playback).
    /// The COM port can briefly disappear while the device restarts.
    /// </summary>
    public void Restart(int timeoutMs = 15000)
    {
        Send(Cmd.AfterUpload, 1, [0]);
        Close();
        Thread.Sleep(1500);
        var deadline = Environment.TickCount64 + timeoutMs;
        Exception? last = null;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                Open();
                Hello();
                Log?.Invoke($"{PortName}: restarted");
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LcdProtocolException)
            {
                last = ex;
                Close();
                Thread.Sleep(500);
            }
        }
        throw new LcdProtocolException($"{PortName}: device did not come back after restart ({last?.Message})");
    }

    /// <summary>Open, identify and reset the device so it is ready for frames. Use for every new session.</summary>
    public void Connect(byte brightness, bool restart = true, byte flip = 0)
    {
        Open();
        Hello();
        if (restart) Restart();
        EnterImageMode(brightness, flip);
    }

    public void StopMedia()
    {
        Send(Cmd.StopRender, 1, [0]);
        Thread.Sleep(200);
        Request(Cmd.StopMedia, 1, [0]);
        _prev = null;
    }

    /// <summary>Persist settings on the device: brightness, startup mode, flip, sleep delay.</summary>
    public void SaveConfig(byte brightness, byte startMode = 0, byte flip = 0, byte sleepDelay = 0) =>
        Send(Cmd.SaveConfig, 5, [brightness, startMode, 0, flip, sleepDelay]);

    /// <summary>Tell the device we are going away (SAMA sends this before closing).</summary>
    public void Release()
    {
        try { Send(Cmd.Release, 1, [0]); } catch { }
    }

    /// <summary>Prepare the device for PC-rendered frames (same sequence SAMA uses).</summary>
    public void EnterImageMode(byte brightness, byte flip = 0)
    {
        StopMedia();
        if (Profile.OrientationCommand is byte o) Send(Cmd.Orientation, 1, [o]);
        SetBrightness(brightness);
        SaveConfig(brightness, 0, flip);
        Send(Cmd.EnterImageMode, 1, [0]);
        Port.Write(Enumerable.Repeat((byte)0x2C, Protocol.PacketSize).ToArray(), 0, Protocol.PacketSize);
        SetBrightness(brightness);
        Thread.Sleep(100);
    }

    // ---------------------------------------------------------------- frames

    /// <summary>Send a complete frame (opaque background mode).</summary>
    public void SendFullFrame(byte[] frame)
    {
        CheckFrame(frame);
        for (int k = 0; k < 2; k++)   // SAMA always sends it twice
        {
            DiscardInput();
            Send(Cmd.FullFrame, frame.Length);
            SendBulk(frame);
            var r = Reply(3000);
            Log?.Invoke($"{PortName} full frame -> '{r}'");
            if (!r.Contains("full_png_sucess")) throw new LcdProtocolException($"{PortName}: full frame not acknowledged ('{r}')");
        }
        _prev = (byte[])frame.Clone();
        _prevHadMask = false;
        _seq = 0;
        _pollsSinceFull = 0;
    }

    /// <summary>Send a complete overlay frame on top of a playing video.</summary>
    public void SendFullOverlay(byte[] frame)
    {
        CheckFrame(frame);
        DiscardInput();
        Send(Cmd.FullOverlay, frame.Length);
        SendBulk(frame);
        var mask = FrameEncoder.EncodeMask(frame);
        Send(Cmd.OverlayMask, mask.Length + 2);
        SendBulk([.. mask, Protocol.Magic1, Protocol.Magic2]);
        var r = Reply(3000);
        Log?.Invoke($"{PortName} full overlay -> '{r}'");
        _prev = (byte[])frame.Clone();
        _prevHadMask = true;
        _seq = 0;
    }

    /// <summary>
    /// Send only what changed since the last frame. Returns false if nothing changed (nothing sent).
    /// Falls back to a full frame when needed. With <paramref name="overVideo"/>, includes the visibility mask.
    /// </summary>
    public bool SendFrame(byte[] frame, bool overVideo = false)
    {
        CheckFrame(frame);
        // 4-byte (BGRA) models composite overlays over the video using the alpha channel themselves:
        // SAMA sends them ordinary full frames and deltas. Only 3-byte models use the 202/208 overlay
        // frames plus visibility mask (verified in the SAMA capture for both screens).
        overVideo &= Profile.DeltaBytesPerPixel == 3;
        if (_prev == null || _prevHadMask != overVideo)
        {
            if (overVideo) SendFullOverlay(frame); else SendFullFrame(frame);
            return true;
        }
        var delta = FrameEncoder.EncodeDelta(_prev, frame, Profile.DeltaBytesPerPixel);
        if (delta == null)
        {
            if (overVideo) SendFullOverlay(frame); else SendFullFrame(frame);
            return true;
        }
        if (delta.Length == 0) return false;

        byte[] mask = overVideo ? FrameEncoder.EncodeMask(frame) : [];
        Span<byte> hdr = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(hdr, _seq);
        BinaryPrimitives.WriteInt32BigEndian(hdr[4..], mask.Length);
        var body = new byte[delta.Length + mask.Length + 2];
        delta.CopyTo(body, 0);
        mask.CopyTo(body, delta.Length);
        body[^2] = Protocol.Magic1;
        body[^1] = Protocol.Magic2;

        Send(Cmd.DeltaFrame, body.Length, hdr);
        SendBulk(body);
        _seq++;
        _prev = (byte[])frame.Clone();

        // SAMA polls once per second; polling after every frame caps animations at ~8 fps
        if (Environment.TickCount64 - _lastPoll < 1000) return true;
        var st = Poll();
        if (st.NeedResend)
        {
            Log?.Invoke($"{PortName}: device requested resend");
            _prev = null;
            return SendFrame(frame, overVideo);
        }
        return true;
    }

    /// <summary>Result of a status poll (cmd 207).</summary>
    /// <param name="Answered">The device replied at all.</param>
    /// <param name="RenderCount">Frames rendered by the on-device video player (climbs while a video plays).</param>
    public readonly record struct PollStatus(bool Answered, bool NeedResend, int? RenderCount);

    public PollStatus LastPoll { get; private set; }
    public long LastPollTick => _lastPoll;

    /// <summary>Ask the device for its status: whether it wants a resend, and the video frame counter.</summary>
    public PollStatus Poll()
    {
        _lastPoll = Environment.TickCount64;
        var r = Request(Cmd.Poll, 1, [0], timeoutMs: 1500);
        if (_pollsSinceFull++ < 3) Log?.Invoke($"{PortName} poll after full frame: '{r}'");
        int? count = null;
        int i = r.IndexOf("renderCnt:", StringComparison.Ordinal);
        if (i >= 0)
        {
            var digits = new string(r.Skip(i + 10).TakeWhile(char.IsDigit).ToArray());
            if (int.TryParse(digits, out var c)) count = c;
        }
        LastPoll = new PollStatus(r.Length > 0, r.Contains("needReSend:1"), count);
        return LastPoll;
    }

    /// <summary>Forget what the device shows, forcing the next frame to be sent in full.</summary>
    public void Invalidate() => _prev = null;

    private void CheckFrame(byte[] frame)
    {
        if (frame.Length != FrameBytes)
            throw new ArgumentException($"frame must be {Profile.PanelWidth}x{Profile.PanelHeight} BGRA ({FrameBytes} bytes)");
    }

    // ---------------------------------------------------------------- storage / video

    /// <summary>Storage info as reported: "total-used-free-..." (KB).</summary>
    public string StorageInfo() => Request(Cmd.StorageInfo, 1, [0]);

    public string[] ListDirectory(string dir)
    {
        var r = Request(Cmd.ListDir, dir.Length, Encoding.ASCII.GetBytes(dir));
        // "result:dir:file:a.mp4/b.mp4/"
        int i = r.IndexOf("file:", StringComparison.Ordinal);
        return i < 0 ? [] : r[(i + 5)..].Split('/', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>File size on the device, or 0 if missing.</summary>
    public long FileSize(string path)
    {
        var r = Request(Cmd.FileSize, path.Length, Encoding.ASCII.GetBytes(path));
        // a missing file is reported as "0"; no reply at all means the device is not responding
        if (r.Length == 0) throw new LcdProtocolException($"{PortName}: no reply to file size query");
        return long.TryParse(r.Trim(), out var v) ? v : 0;
    }

    /// <summary>The storage root for videos on this device (SD card or internal flash).</summary>
    public string VideoDirectory =>
        Identity?.Contains("8inch", StringComparison.Ordinal) == true ? "/mnt/UDISK/video/" : "/mnt/SDCARD/video/";

    public void Upload(string devicePath, Stream data, IProgress<double>? progress = null)
    {
        if (devicePath.Length > Protocol.PacketSize - 14) throw new ArgumentException("path too long");
        StopMedia();
        long size = data.Length;
        var name = Encoding.ASCII.GetBytes(devicePath);
        var payload = new byte[name.Length + 4];
        name.CopyTo(payload, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(name.Length), (uint)size);
        // SAMA writes the size little-endian after the path (byte i = size >> 8*i)
        var r = Request(Cmd.CreateFile, name.Length, payload);
        if (!r.Contains("create_success")) throw new LcdProtocolException($"{PortName}: create failed ('{r}')");

        var buf = new byte[Protocol.ChunkData * 1024];
        long sent = 0;
        int read;
        while ((read = data.Read(buf, 0, buf.Length)) > 0)
        {
            SendBulkChunked(buf.AsSpan(0, read));
            sent += read;
            progress?.Report((double)sent / size);
        }
        // the device acknowledges once the file is written (slower storage needs more time)
        var done = Reply(30000 + (int)Math.Min(int.MaxValue - 30000, size / 50));
        Log?.Invoke($"{PortName} upload -> '{done}'");
        if (!done.Contains("file_rev_done")) throw new LcdProtocolException($"{PortName}: upload not confirmed ('{done}')");
        if (FileSize(devicePath) != size) throw new LcdProtocolException($"{PortName}: size mismatch after upload");
    }

    /// <summary>Play a stored video in a loop and prepare for overlay frames on top of it.</summary>
    public bool StartVideo(string devicePath, byte brightness)
    {
        if (!PlayVideo(devicePath)) return false;
        Send(Cmd.EnterImageMode, 1, [0]);
        Port.Write(Enumerable.Repeat((byte)0x2C, Protocol.PacketSize).ToArray(), 0, Protocol.PacketSize);
        SetBrightness(brightness);
        Thread.Sleep(100);
        return true;
    }

    public bool PlayVideo(string devicePath)
    {
        var r = Request(Cmd.PlayVideo, devicePath.Length, Encoding.ASCII.GetBytes(devicePath), flag: 1, timeoutMs: 3000);
        _prev = null;
        return r.Contains("play_video_success");
    }
}
