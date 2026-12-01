using System.Runtime.InteropServices;

namespace SamaLcd.Themes;

/// <summary>Master volume of the default playback device via Core Audio (no extra dependencies).</summary>
internal sealed class AudioVolume
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int NotImpl1();
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, nint activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(nint p);
        int UnregisterControlChangeNotify(nint p);
        int GetChannelCount(out uint count);
        int SetMasterVolumeLevel(float level, ref Guid ctx);
        int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        int GetMasterVolumeLevel(out float level);
        int GetMasterVolumeLevelScalar(out float level);
        int SetChannelVolumeLevel(uint ch, float level, ref Guid ctx);
        int SetChannelVolumeLevelScalar(uint ch, float level, ref Guid ctx);
        int GetChannelVolumeLevel(uint ch, out float level);
        int GetChannelVolumeLevelScalar(uint ch, out float level);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    private IAudioEndpointVolume? _vol;

    public static AudioVolume? TryCreate()
    {
        try { return new AudioVolume(); } catch { return null; }
    }

    private IAudioEndpointVolume? Endpoint()
    {
        if (_vol != null) return _vol;
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
        if (en.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out var dev) != 0) return null;
        var iid = typeof(IAudioEndpointVolume).GUID;
        if (dev.Activate(ref iid, 23 /*CLSCTX_ALL*/, 0, out var o) != 0) return null;
        return _vol = (IAudioEndpointVolume)o;
    }

    public double? Percent()
    {
        try
        {
            var e = Endpoint();
            if (e == null) return null;
            e.GetMute(out bool mute);
            if (mute) return 0;
            e.GetMasterVolumeLevelScalar(out float level);
            return Math.Round(level * 100);
        }
        catch
        {
            _vol = null; // default device changed or audio service restarted
            return null;
        }
    }
}
