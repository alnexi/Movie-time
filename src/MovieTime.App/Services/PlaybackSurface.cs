using System;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SharpDX;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using SharpDX.Mathematics.Interop;

namespace MovieTime.App.Services;

/// <summary>
/// The Direct3D11 composition swap chain one playback session renders into, independent of the XAML
/// element that displays it.
/// </summary>
/// <remarks>
/// <para>
/// LibVLC's Windows Direct3D11 video output reads the Direct3D11 context and the swap chain once, when
/// the video output opens, and keeps presenting into that swap chain for as long as the media is open.
/// A new WinUI <c>VideoView</c> element would create a new swap chain and raise a new set of swap chain
/// options, which forces a new LibVLC instance and loses the playing picture. This surface therefore
/// owns the device and the swap chain for the whole playback session, and the original playback
/// window and the Floating Mini Player simply take turns displaying the same swap chain through their
/// own <see cref="SwapChainPanel"/>.
/// </para>
/// <para>
/// Rebinding detaches the old panel (<c>SetSwapChain(null)</c>) before attaching the new one
/// (<c>SetSwapChain(swapChain)</c>), on the UI thread the panels belong to, as the SwapChainPanel
/// contract requires. The swap chain objects stay alive until the playback session is disposed, so
/// LibVLC's video output never presents into a released surface.
/// </para>
/// </remarks>
public sealed class PlaybackSurface : IDisposable
{
    // Swap chain private data LibVLC reads each frame to know the size to render at; the same
    // well-known GUIDs LibVLCSharp's own WinUI VideoView sets.
    private static readonly Guid SwapChainWidthGuid = new(0xf1b59347, 0x1643, 0x411a, 0xad, 0x6b, 0xc7, 0x80, 0x17, 0x7a, 0x06, 0xb6);
    private static readonly Guid SwapChainHeightGuid = new(0x6ea976a0, 0x9d60, 0x4bb7, 0xa5, 0xa9, 0x7d, 0xd1, 0x18, 0x7f, 0xc9, 0xbd);

    private readonly ILogger? _logger;

    private SharpDX.Direct3D11.Device? _device;
    private DeviceContext? _context;
    private SharpDX.DXGI.Device3? _device3;
    private SwapChain1? _swapChain;
    private SwapChain2? _swapChain2;
    private string[]? _swapChainOptions;

    private SwapChainPanel? _panel;
    private SwapChainPanel? _pendingPanel;
    private bool _isAttached;
    private bool _isReadyRaised;
    private bool _isDisposed;

    public PlaybackSurface(ILogger? logger = null)
    {
        _logger = logger;
    }

    /// <summary>
    /// Raised once, when the swap chain has been created and attached to a panel, with the LibVLC
    /// options that bind its video output to this surface.
    /// </summary>
    public event Action<string[]>? Ready;

    public bool IsReady => _swapChain is not null && _swapChainOptions is { Length: > 0 };

    public string[]? SwapChainOptions => _swapChainOptions?.ToArray();

    public SwapChainPanel? AttachedPanel => _panel;

    /// <summary>
    /// Displays this session's video in <paramref name="panel"/>. The panel that was displaying it is
    /// detached first, and the same swap chain is attached to the new one when it is loaded and has a
    /// size. Returns false only when the surface has been disposed.
    /// </summary>
    public bool Bind(SwapChainPanel panel)
    {
        ArgumentNullException.ThrowIfNull(panel);

        if (_isDisposed)
        {
            return false;
        }

        try
        {
            if (ReferenceEquals(_panel, panel) && _isAttached)
            {
                UpdateScale();
                UpdateSize();
                RaiseReady();
                return true;
            }

            // Detach the panel currently presenting before the next one is attached, so the swap chain
            // is only ever associated with the panel that is meant to show it. A previous panel whose
            // window has already closed must not stop the new panel from receiving the swap chain.
            if (_panel != null && !ReferenceEquals(_panel, panel))
            {
                var previous = _panel;
                _panel = null;
                _isAttached = false;
                try
                {
                    DetachPanel(previous);
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "[Playback] Could not detach the previous SwapChainPanel; attaching the new panel.");
                }

                try
                {
                    UnsubscribeLayout(previous);
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "[Playback] Could not detach layout events from the previous SwapChainPanel.");
                }
            }

            if (_pendingPanel != null && !ReferenceEquals(_pendingPanel, panel))
            {
                try
                {
                    UnsubscribeLayout(_pendingPanel);
                }
                catch (Exception ex)
                {
                    _logger?.LogDebug(ex, "[Playback] Could not detach layout events from the waiting SwapChainPanel.");
                }
            }

            _pendingPanel = null;
            SubscribeLayout(panel);
            _pendingPanel = panel;

            TryAttachPendingPanel();
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[Playback] Failed to bind the playback surface to a SwapChainPanel.");
            return false;
        }
    }

    /// <summary>
    /// Stops displaying the swap chain in <paramref name="panel"/>. The swap chain itself stays alive
    /// for the playback session, so it can be attached to another panel.
    /// </summary>
    public void Unbind(SwapChainPanel panel)
    {
        if (panel == null || _isDisposed)
        {
            return;
        }

        try
        {
            if (ReferenceEquals(_pendingPanel, panel))
            {
                UnsubscribeLayout(panel);
                _pendingPanel = null;
            }

            if (ReferenceEquals(_panel, panel))
            {
                _panel = null;
                _isAttached = false;
                DetachPanel(panel);
                UnsubscribeLayout(panel);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "[Playback] Could not unbind the playback surface from its panel.");
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;

        var panel = _panel ?? _pendingPanel;
        _panel = null;
        _pendingPanel = null;
        _isAttached = false;

        try
        {
            if (panel != null)
            {
                UnsubscribeLayout(panel);

                // Detaching touches the XAML element, so it has to run on the panel's UI thread.
                var dispatcher = panel.DispatcherQueue;
                if (dispatcher != null && !dispatcher.HasThreadAccess)
                {
                    dispatcher.TryEnqueue(() =>
                    {
                        try { DetachPanel(panel); } catch { }
                    });
                }
                else
                {
                    DetachPanel(panel);
                }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "[Playback] Could not detach the playback surface while disposing it.");
        }

        // The swap chain is released after the LibVLC session has been disposed, so the video output
        // has stopped presenting into it before its references are dropped.
        try { _swapChain2?.Dispose(); } catch { }
        _swapChain2 = null;
        try { _device3?.Dispose(); } catch { }
        _device3 = null;
        try { _swapChain?.Dispose(); } catch { }
        _swapChain = null;
        try { _context?.Dispose(); } catch { }
        _context = null;
        try { _device?.Dispose(); } catch { }
        _device = null;
        _swapChainOptions = null;
    }

    // ================= PANEL LIFECYCLE =================

    private void SubscribeLayout(SwapChainPanel panel)
    {
        panel.Loaded -= OnPanelLoaded;
        panel.Loaded += OnPanelLoaded;
        panel.SizeChanged -= OnPanelSizeChanged;
        panel.SizeChanged += OnPanelSizeChanged;
        panel.CompositionScaleChanged -= OnPanelCompositionScaleChanged;
        panel.CompositionScaleChanged += OnPanelCompositionScaleChanged;
    }

    private void UnsubscribeLayout(SwapChainPanel panel)
    {
        panel.Loaded -= OnPanelLoaded;
        panel.SizeChanged -= OnPanelSizeChanged;
        panel.CompositionScaleChanged -= OnPanelCompositionScaleChanged;
    }

    private void OnPanelLoaded(object sender, RoutedEventArgs e) => HandlePanelLayoutChanged(sender as SwapChainPanel);

    private void OnPanelSizeChanged(object sender, SizeChangedEventArgs e) => HandlePanelLayoutChanged(sender as SwapChainPanel);

    private void OnPanelCompositionScaleChanged(SwapChainPanel sender, object args) => HandlePanelLayoutChanged(sender);

    private void HandlePanelLayoutChanged(SwapChainPanel? panel)
    {
        if (_isDisposed || panel == null)
        {
            return;
        }

        if (ReferenceEquals(panel, _pendingPanel))
        {
            TryAttachPendingPanel();
            return;
        }

        if (ReferenceEquals(panel, _panel) && _isAttached)
        {
            // The displayed panel was resized or its composition scale changed: update the size
            // LibVLC reads from the swap chain and the scale transform that maps it to the panel, so
            // the picture stays crisp and fills the window.
            try
            {
                UpdateSize();
                UpdateScale();
            }
            catch (Exception ex)
            {
                _logger?.LogDebug(ex, "[Playback] Could not update the playback surface after a layout change.");
            }
        }
    }

    private void TryAttachPendingPanel()
    {
        if (_isDisposed || _pendingPanel is not { } panel)
        {
            return;
        }

        // A panel that is not loaded or has no size yet cannot receive a composition swap chain. The
        // Loaded and SizeChanged events call back here once layout has given it a size.
        if (!panel.IsLoaded || panel.ActualWidth <= 0 || panel.ActualHeight <= 0)
        {
            return;
        }

        try
        {
            if (_swapChain == null)
            {
                CreateSwapChain(panel);
            }

            if (ReferenceEquals(_panel, panel) && _isAttached)
            {
                _pendingPanel = null;
                UpdateScale();
                UpdateSize();
                RaiseReady();
                return;
            }

            _panel = panel;
            _pendingPanel = null;
            AttachPanel(panel);
            UpdateScale();
            UpdateSize();
            RaiseReady();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "[Playback] Failed to attach the playback surface to its SwapChainPanel.");
        }
    }

    private void RaiseReady()
    {
        if (_isReadyRaised || _isDisposed || _swapChainOptions is not { Length: > 0 } options)
        {
            return;
        }

        _isReadyRaised = true;
        Ready?.Invoke(options);
    }

    // ================= DIRECT3D11 SURFACE =================

    private void CreateSwapChain(SwapChainPanel panel)
    {
        SharpDX.DXGI.Factory2? factory = null;
        try
        {
            factory = new SharpDX.DXGI.Factory2(false);

            const DeviceCreationFlags preferredFlags = DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport;
            _device = TryCreateDevice(factory, preferredFlags)
                ?? TryCreateDevice(factory, DeviceCreationFlags.BgraSupport)
                ?? TryCreateWarpDevice(DeviceCreationFlags.BgraSupport);

            if (_device == null)
            {
                throw new InvalidOperationException("Could not create a Direct3D11 device for the playback surface.");
            }

            var description = new SharpDX.DXGI.SwapChainDescription1
            {
                Width = Math.Max(1, (int)(panel.ActualWidth * panel.CompositionScaleX)),
                Height = Math.Max(1, (int)(panel.ActualHeight * panel.CompositionScaleY)),
                Format = SharpDX.DXGI.Format.B8G8R8A8_UNorm,
                Stereo = false,
                SampleDescription =
                {
                    Count = 1,
                    Quality = 0
                },
                Usage = SharpDX.DXGI.Usage.RenderTargetOutput,
                BufferCount = 2,
                SwapEffect = SharpDX.DXGI.SwapEffect.FlipSequential,
                Flags = SharpDX.DXGI.SwapChainFlags.None,
                AlphaMode = SharpDX.DXGI.AlphaMode.Unspecified
            };

            _swapChain = new SharpDX.DXGI.SwapChain1(factory, _device, ref description);

            using (var dxgiDevice = _device.QueryInterface<SharpDX.DXGI.Device1>())
            {
                dxgiDevice.MaximumFrameLatency = 1;
                _device3 = dxgiDevice.QueryInterface<SharpDX.DXGI.Device3>();
            }

            _swapChain2 = _swapChain.QueryInterface<SharpDX.DXGI.SwapChain2>();
            _context = _device.ImmediateContext;

            // These are the options LibVLCSharp's WinUI VideoView hands to LibVLC. VLC reads them once
            // when its Direct3D11 video output opens and keeps presenting into this swap chain.
            _swapChainOptions = new[]
            {
                $"--winrt-d3dcontext=0x{_context.NativePointer.ToString("x")}",
                $"--winrt-swapchain=0x{_swapChain.NativePointer.ToString("x")}"
            };
        }
        finally
        {
            factory?.Dispose();
        }
    }

    private static SharpDX.Direct3D11.Device? TryCreateDevice(SharpDX.DXGI.Factory2 factory, DeviceCreationFlags flags)
    {
        SharpDX.Direct3D11.Device? device = null;
        var adapterCount = factory.GetAdapterCount();
        for (var index = 0; index < adapterCount; index++)
        {
            SharpDX.DXGI.Adapter? adapter = null;
            try
            {
                adapter = factory.GetAdapter(index);
                device = new SharpDX.Direct3D11.Device(adapter, flags);
                break;
            }
            catch (SharpDXException)
            {
                device?.Dispose();
                device = null;
            }
            finally
            {
                adapter?.Dispose();
            }
        }

        if (device == null)
        {
            // A remote session can list no adapter through the factory, so the default hardware device
            // is tried before falling back to WARP.
            try
            {
                device = new SharpDX.Direct3D11.Device(DriverType.Hardware, flags);
            }
            catch (SharpDXException)
            {
                // The next fallback handles it.
            }
        }

        return device;
    }

    private static SharpDX.Direct3D11.Device? TryCreateWarpDevice(DeviceCreationFlags flags)
    {
        try
        {
            return new SharpDX.Direct3D11.Device(DriverType.Warp, flags);
        }
        catch (SharpDXException)
        {
            return null;
        }
    }

    private void AttachPanel(SwapChainPanel panel)
    {
        using var panelNative = ComObject.As<WinUiSwapChainPanelNative>(panel);
        panelNative.SwapChain = _swapChain;
        _isAttached = true;
    }

    private void DetachPanel(SwapChainPanel panel)
    {
        using var panelNative = ComObject.As<WinUiSwapChainPanelNative>(panel);
        panelNative.SwapChain = null;
        _isAttached = false;
    }

    /// <summary>
    /// Associates width and height private data with the swap chain, so LibVLC knows the size to render
    /// its video at. LibVLC resizes the swap chain buffers itself when the size changes.
    /// </summary>
    private void UpdateSize()
    {
        if (_panel == null || _swapChain == null || _swapChain.IsDisposed)
        {
            return;
        }

        var width = IntPtr.Zero;
        var height = IntPtr.Zero;
        try
        {
            width = Marshal.AllocHGlobal(sizeof(int));
            height = Marshal.AllocHGlobal(sizeof(int));
            var physicalWidth = Math.Max(1, (int)(_panel.ActualWidth * _panel.CompositionScaleX));
            var physicalHeight = Math.Max(1, (int)(_panel.ActualHeight * _panel.CompositionScaleY));
            Marshal.WriteInt32(width, physicalWidth);
            Marshal.WriteInt32(height, physicalHeight);
            _swapChain.SetPrivateData(SwapChainWidthGuid, sizeof(int), width);
            _swapChain.SetPrivateData(SwapChainHeightGuid, sizeof(int), height);
        }
        finally
        {
            Marshal.FreeHGlobal(width);
            Marshal.FreeHGlobal(height);
        }
    }

    /// <summary>
    /// Maps the swap chain's physical pixels to the panel's device-independent pixels, so the picture
    /// is crisp at every display scale instead of being resampled by XAML.
    /// </summary>
    private void UpdateScale()
    {
        if (_panel == null || _swapChain2 == null)
        {
            return;
        }

        _swapChain2.MatrixTransform = new RawMatrix3x2
        {
            M11 = 1.0f / _panel.CompositionScaleX,
            M22 = 1.0f / _panel.CompositionScaleY
        };
    }
}

/// <summary>
/// The WinUI 3 <c>ISwapChainPanelNative</c> interface (from microsoft.ui.xaml.media.dxinterop.h),
/// which SharpDX does not carry: its built-in <c>SharpDX.DXGI.ISwapChainPanelNative</c> is the UWP
/// interface with a different IID and would fail with E_NOINTERFACE on a WinUI 3 SwapChainPanel.
/// </summary>
[Guid("63aad0b8-7c24-40ff-85a8-640d944cc325")]
internal sealed class WinUiSwapChainPanelNative : SharpDX.DXGI.ISwapChainPanelNative
{
    public WinUiSwapChainPanelNative(IntPtr nativePtr) : base(nativePtr)
    {
    }
}
