using System;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Win2DCanvasComposite = Microsoft.Graphics.Canvas.CanvasComposite;

namespace MovieTime.App.Views;

/// <summary>
/// A native compositor backdrop blur for playback surfaces, with a dark tint and a solid fallback.
/// The source is sampled by the Windows compositor; independent video surfaces may not be included.
/// </summary>
public sealed class HudBackdropBlurBrush : XamlCompositionBrushBase
{
    private Compositor? _compositor;
    private CompositionBackdropBrush? _backdropBrush;
    private CompositionEffectFactory? _effectFactory;
    private bool _isConnected;

    public Compositor? Compositor
    {
        get => _compositor;
        set
        {
            if (ReferenceEquals(_compositor, value))
            {
                return;
            }

            _compositor = value;
            if (_isConnected)
            {
                ReleaseCompositionResources();
                CreateCompositionBrush();
            }
        }
    }

    public HudBackdropBlurBrush()
    {
        FallbackColor = Color.FromArgb(0xB8, 0x09, 0x0B, 0x12);
    }

    protected override void OnConnected()
    {
        _isConnected = true;
        CreateCompositionBrush();
    }

    protected override void OnDisconnected()
    {
        _isConnected = false;
        ReleaseCompositionResources();
    }

    private void CreateCompositionBrush()
    {
        if (!_isConnected || _compositor == null || CompositionBrush != null)
        {
            return;
        }

        try
        {
            var blur = new GaussianBlurEffect
            {
                Name = "HudBackdropBlur",
                BlurAmount = 18f,
                Source = new CompositionEffectSourceParameter("Backdrop")
            };
            var tint = new ColorSourceEffect
            {
                Color = Color.FromArgb(0x48, 0x09, 0x0B, 0x12)
            };
            var composite = new CompositeEffect
            {
                Mode = Win2DCanvasComposite.SourceOver
            };
            composite.Sources.Add(blur);
            composite.Sources.Add(tint);

            _effectFactory = _compositor.CreateEffectFactory(composite);
            var effectBrush = _effectFactory.CreateBrush();
            _backdropBrush = _compositor.CreateBackdropBrush();
            effectBrush.SetSourceParameter("Backdrop", _backdropBrush);
            CompositionBrush = effectBrush;
        }
        catch (Exception)
        {
            ReleaseCompositionResources();
            try
            {
                CompositionBrush = _compositor.CreateColorBrush(FallbackColor);
            }
            catch (Exception)
            {
                // XamlCompositionBrushBase uses FallbackColor if the compositor cannot provide a brush.
            }
        }
    }

    private void ReleaseCompositionResources()
    {
        var compositionBrush = CompositionBrush;
        CompositionBrush = null;
        compositionBrush?.Dispose();
        _backdropBrush?.Dispose();
        _backdropBrush = null;
        _effectFactory?.Dispose();
        _effectFactory = null;
    }
}
