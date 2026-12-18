using System.Runtime.InteropServices;

namespace CardputerRemote.Win;

/// Master volume of the default playback device via Core Audio (IAudioEndpointVolume).
/// Every call creates and releases its own COM objects, so it is safe from any thread.
internal static class AudioVolume
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorCom { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        // (GetDevice, Register/UnregisterEndpointNotificationCallback follow; not used)
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float levelDB, ref Guid ctx);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid ctx);
        [PreserveSig] int GetMasterVolumeLevel(out float levelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDB, ref Guid ctx);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid ctx);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    private static T With<T>(Func<IAudioEndpointVolume, T> f)
    {
        object? enumObj = null, devObj = null, volObj = null;
        try
        {
            enumObj = new MMDeviceEnumeratorCom();
            var en = (IMMDeviceEnumerator)enumObj;
            Marshal.ThrowExceptionForHR(en.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out var dev));
            devObj = dev;
            var iid = typeof(IAudioEndpointVolume).GUID;
            Marshal.ThrowExceptionForHR(dev.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out volObj));
            return f((IAudioEndpointVolume)volObj);
        }
        finally
        {
            foreach (var o in new[] { volObj, devObj, enumObj })
                if (o != null && Marshal.IsComObject(o)) Marshal.ReleaseComObject(o);
        }
    }

    /// 0..100, or throws.
    public static int Get() => With(v => { Marshal.ThrowExceptionForHR(v.GetMasterVolumeLevelScalar(out var l)); return (int)Math.Round(l * 100); });

    public static void Set(int percent) => With(v =>
    {
        var g = Guid.Empty;
        Marshal.ThrowExceptionForHR(v.SetMasterVolumeLevelScalar(Math.Clamp(percent, 0, 100) / 100f, ref g));
        if (percent > 0) v.SetMute(false, ref g);
        return 0;
    });

    public static bool GetMute() => With(v => { Marshal.ThrowExceptionForHR(v.GetMute(out var m)); return m; });

    public static void SetMute(bool mute) => With(v => { var g = Guid.Empty; Marshal.ThrowExceptionForHR(v.SetMute(mute, ref g)); return 0; });
}
