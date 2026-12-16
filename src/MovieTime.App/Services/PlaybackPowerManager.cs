using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace MovieTime.App.Services;

public interface IPlaybackPowerRequest
{
    IDisposable? Acquire();
}

/// <summary>Owns one system/display request while any River player is playing.</summary>
public sealed class PlaybackPowerManager(IPlaybackPowerRequest powerRequest) : IDisposable
{
    private readonly HashSet<object> _playing = new(ReferenceEqualityComparer.Instance);
    private readonly object _gate = new();
    private IDisposable? _request;
    private bool _disposed;

    public void SetPlaying(object player, bool playing)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (playing) _playing.Add(player);
            else _playing.Remove(player);

            if (_playing.Count > 0) _request ??= powerRequest.Acquire();
            else Release();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _playing.Clear();
            Release();
        }
    }

    private void Release()
    {
        _request?.Dispose();
        _request = null;
    }
}

/// <summary>Handle-based request; acquisition and release need not occur on the same thread.</summary>
public sealed class WindowsPlaybackPowerRequest(ILogger<WindowsPlaybackPowerRequest> logger) : IPlaybackPowerRequest
{
    private const int DisplayRequired = 0;
    private const int SystemRequired = 1;

    public IDisposable? Acquire()
    {
        var reason = Marshal.StringToHGlobalUni("River is playing video.");
        var context = new ReasonContext { Flags = 1, SimpleReasonString = reason };
        var handle = PowerCreateRequest(ref context);
        if (handle.IsInvalid)
        {
            logger.LogWarning("Failed to create playback power request (Win32 {Error}).", Marshal.GetLastWin32Error());
            FreeReason(handle, reason);
            return null;
        }

        if (!PowerSetRequest(handle, SystemRequired))
        {
            logger.LogWarning("Failed to acquire system power request (Win32 {Error}).", Marshal.GetLastWin32Error());
            FreeReason(handle, reason);
            return null;
        }

        if (!PowerSetRequest(handle, DisplayRequired))
        {
            logger.LogWarning("Failed to acquire display power request (Win32 {Error}).", Marshal.GetLastWin32Error());
            PowerClearRequest(handle, SystemRequired);
            FreeReason(handle, reason);
            return null;
        }

        return new Lease(handle, reason);
    }

    private static void FreeReason(SafeFileHandle handle, IntPtr reason)
    {
        handle.Dispose();
        Marshal.FreeHGlobal(reason);
    }

    private sealed class Lease(SafeFileHandle handle, IntPtr reason) : IDisposable
    {
        public void Dispose()
        {
            PowerClearRequest(handle, DisplayRequired);
            PowerClearRequest(handle, SystemRequired);
            FreeReason(handle, reason);
        }
    }

    // REASON_CONTEXT on Windows x64: two ULONGs followed by a 24-byte union.
    [StructLayout(LayoutKind.Explicit, Size = 32)]
    private struct ReasonContext
    {
        [FieldOffset(0)] public uint Version;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(8)] public IntPtr SimpleReasonString;
    }

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle request, int type);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerClearRequest(SafeFileHandle request, int type);
}
