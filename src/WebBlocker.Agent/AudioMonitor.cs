using System.Diagnostics;
using System.Runtime.InteropServices;

namespace WebBlocker.Agent;

/// <summary>
/// Which programs are playing sound right now, from the Windows audio session list (the
/// same list the volume mixer shows). Used so watching a video counts as browsing even
/// without touching the mouse. Call from the watcher's (MTA) thread.
/// </summary>
internal sealed class AudioMonitor
{
    private const int eRender = 0, eMultimedia = 1, CLSCTX_ALL = 0x17, AudioSessionStateActive = 1;
    private static readonly Guid IID_IAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");

    private IAudioSessionManager2? _manager;
    private DateTime _nextDeviceCheck;
    private readonly Dictionary<uint, string?> _names = [];

    /// <summary>Lower-case process names with an active (playing) audio session.</summary>
    public HashSet<string> PlayingProcesses()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            // Re-read the default device now and then, in case it changed (headphones plugged in).
            if (_manager is null || DateTime.UtcNow >= _nextDeviceCheck)
            {
                _manager = OpenDefaultDevice();
                _nextDeviceCheck = DateTime.UtcNow.AddSeconds(30);
            }
            if (_manager is null || _manager.GetSessionEnumerator(out var sessions) != 0 || sessions is null) return result;

            sessions.GetCount(out var count);
            for (var i = 0; i < count; i++)
            {
                if (sessions.GetSession(i, out var raw) != 0 || raw is not IAudioSessionControl2 session) continue;
                if (session.GetState(out var state) == 0 && state == AudioSessionStateActive
                    && session.GetProcessId(out var pid) == 0 && Name(pid) is { } name)
                    result.Add(name);
            }
        }
        catch (COMException)
        {
            _manager = null;   // device went away; try again next time
        }
        catch (InvalidCastException)
        {
            _manager = null;
        }
        return result;
    }

    private static IAudioSessionManager2? OpenDefaultDevice()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        if (enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out var device) != 0 || device is null) return null;
        var iid = IID_IAudioSessionManager2;
        return device.Activate(ref iid, CLSCTX_ALL, 0, out var manager) == 0 ? manager as IAudioSessionManager2 : null;
    }

    private string? Name(uint pid)
    {
        if (_names.TryGetValue(pid, out var name)) return name;
        try { using var p = Process.GetProcessById((int)pid); name = p.ProcessName; }
        catch (ArgumentException) { name = null; }
        if (_names.Count > 200) _names.Clear();
        _names[pid] = name;
        return name;
    }

    // ---- Core Audio COM interfaces (only the methods used, in vtable order) ----------------

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out nint devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, nint activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(nint sessionGuid, int flags, out nint control);
        [PreserveSig] int GetSimpleAudioVolume(nint sessionGuid, int flags, out nint volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object? session);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out nint name);
        [PreserveSig] int SetDisplayName(nint name, nint eventContext);
        [PreserveSig] int GetIconPath(out nint path);
        [PreserveSig] int SetIconPath(nint path, nint eventContext);
        [PreserveSig] int GetGroupingParam(out Guid grouping);
        [PreserveSig] int SetGroupingParam(nint grouping, nint eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(nint client);
        [PreserveSig] int UnregisterAudioSessionNotification(nint client);
        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out nint id);
        [PreserveSig] int GetSessionInstanceIdentifier(out nint id);
        [PreserveSig] int GetProcessId(out uint pid);
    }
}
