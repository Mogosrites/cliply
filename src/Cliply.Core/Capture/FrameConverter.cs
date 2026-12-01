using Cliply.Core.Diagnostics;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice;
using Vortice.Mathematics;

namespace Cliply.Core.Capture;

/// <summary>
/// GPU conversion BGRA (any size) → NV12 (fixed output size, BT.709 limited range) using the
/// D3D11 video processor. Keeps the aspect ratio (letterbox/pillarbox with black bars).
/// All calls must be made while holding <see cref="D3DContext.Lock"/>.
/// </summary>
public sealed class FrameConverter : IDisposable
{
    private readonly D3DContext _d3d;
    private readonly int _fps;
    private ID3D11VideoProcessorEnumerator? _enumerator;
    private ID3D11VideoProcessor? _processor;
    private int _inWidth, _inHeight;
    private ID3D11VideoProcessorInputView? _inputView;
    private IntPtr _inputViewTexture;
    private readonly Dictionary<(IntPtr, int), ID3D11VideoProcessorOutputView> _outputViews = new();

    public int OutputWidth { get; }
    public int OutputHeight { get; }

    public FrameConverter(D3DContext d3d, int outputWidth, int outputHeight, int fps)
    {
        if (!d3d.HasVideoProcessor) throw new NotSupportedException("Die GPU stellt keinen D3D11-Videoprozessor bereit.");
        _d3d = d3d;
        OutputWidth = outputWidth;
        OutputHeight = outputHeight;
        _fps = fps;
        EnsureProcessor(outputWidth, outputHeight);
    }

    private void EnsureProcessor(int inWidth, int inHeight)
    {
        if (_processor != null && inWidth == _inWidth && inHeight == _inHeight) return;
        ReleaseProcessor();

        var desc = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational((uint)_fps, 1),
            InputWidth = (uint)inWidth,
            InputHeight = (uint)inHeight,
            OutputFrameRate = new Rational((uint)_fps, 1),
            OutputWidth = (uint)OutputWidth,
            OutputHeight = (uint)OutputHeight,
            Usage = VideoUsage.PlaybackNormal,
        };
        _d3d.VideoDevice!.CreateVideoProcessorEnumerator(ref desc, out _enumerator).CheckError();

        _enumerator!.CheckVideoProcessorFormat(Format.B8G8R8A8_UNorm, out var inSupport);
        _enumerator.CheckVideoProcessorFormat(Format.NV12, out var outSupport);
        if ((inSupport & VideoProcessorFormatSupport.Input) == 0 || (outSupport & VideoProcessorFormatSupport.Output) == 0)
            throw new NotSupportedException("Der Videoprozessor unterstützt BGRA→NV12 nicht.");

        _d3d.VideoDevice.CreateVideoProcessor(_enumerator, 0, out _processor).CheckError();
        var vc = _d3d.VideoContext!;
        vc.VideoProcessorSetStreamFrameFormat(_processor!, 0, VideoFrameFormat.Progressive);
        vc.VideoProcessorSetStreamAutoProcessingMode(_processor!, 0, false);
        vc.VideoProcessorSetOutputBackgroundColor(_processor!, true,
            new VideoColor { YCbCr = new VideoColorYCbCrA { Y = 16f / 255f, Cb = 0.5f, Cr = 0.5f, A = 1f } });

        if (_d3d.VideoContext1 != null)
        {
            _d3d.VideoContext1.VideoProcessorSetStreamColorSpace1(_processor!, 0, ColorSpaceType.RgbFullG22NoneP709);
            _d3d.VideoContext1.VideoProcessorSetOutputColorSpace1(_processor!, ColorSpaceType.YcbcrStudioG22LeftP709);
        }

        _inWidth = inWidth;
        _inHeight = inHeight;
        Log.Debug("Convert", $"Video processor {inWidth}x{inHeight} -> {OutputWidth}x{OutputHeight} NV12");
    }

    /// <summary>Converts <paramref name="source"/> (or black if null) into the NV12 texture slice.</summary>
    public void Convert(ID3D11Texture2D? source, int srcWidth, int srcHeight, ID3D11Texture2D target, int targetIndex)
    {
        if (source != null) EnsureProcessor(srcWidth, srcHeight);
        var vc = _d3d.VideoContext!;
        var outView = GetOutputView(target, targetIndex);

        var stream = new VideoProcessorStream { Enable = false };
        if (source != null)
        {
            if (_inputView == null || _inputViewTexture != source.NativePointer)
            {
                _inputView?.Dispose();
                var ivd = new VideoProcessorInputViewDescription
                {
                    FourCC = 0,
                    ViewDimension = VideoProcessorInputViewDimension.Texture2D,
                    Texture2D = new Texture2DVideoProcessorInputView { MipSlice = 0, ArraySlice = 0 },
                };
                _d3d.VideoDevice!.CreateVideoProcessorInputView(source, _enumerator!, ivd, out _inputView).CheckError();
                _inputViewTexture = source.NativePointer;
            }

            var dest = FitRect(srcWidth, srcHeight, OutputWidth, OutputHeight);
            vc.VideoProcessorSetStreamSourceRect(_processor!, 0, true, new RawRect(0, 0, srcWidth, srcHeight));
            vc.VideoProcessorSetStreamDestRect(_processor!, 0, true, dest);
            stream.Enable = true;
            stream.InputSurface = _inputView!;
        }
        vc.VideoProcessorSetOutputTargetRect(_processor!, true, new RawRect(0, 0, OutputWidth, OutputHeight));
        vc.VideoProcessorBlt(_processor!, outView, 0, 1, [stream]);
    }

    private ID3D11VideoProcessorOutputView GetOutputView(ID3D11Texture2D target, int index)
    {
        var key = (target.NativePointer, index);
        if (_outputViews.TryGetValue(key, out var view)) return view;

        bool isArray = target.Description.ArraySize > 1;
        var ovd = new VideoProcessorOutputViewDescription
        {
            ViewDimension = isArray ? VideoProcessorOutputViewDimension.Texture2DArray : VideoProcessorOutputViewDimension.Texture2D,
            Texture2D = new Texture2DVideoProcessorOutputView { MipSlice = 0 },
            Texture2DArray = new Texture2DArrayVideoProcessorOutputView { MipSlice = 0, FirstArraySlice = (uint)index, ArraySize = 1 },
        };
        _d3d.VideoDevice!.CreateVideoProcessorOutputView(target, _enumerator!, ovd, out view).CheckError();
        _outputViews[key] = view!;
        if (_outputViews.Count > 128) Log.Warn("Convert", "Unusually many output views cached.");
        return view!;
    }

    /// <summary>Largest rectangle with the source aspect ratio centered in the target (even coordinates).</summary>
    public static RawRect FitRect(int srcW, int srcH, int dstW, int dstH)
    {
        double scale = Math.Min((double)dstW / srcW, (double)dstH / srcH);
        int w = Math.Min(dstW, (int)Math.Round(srcW * scale) & ~1);
        int h = Math.Min(dstH, (int)Math.Round(srcH * scale) & ~1);
        int x = ((dstW - w) / 2) & ~1;
        int y = ((dstH - h) / 2) & ~1;
        return new RawRect(x, y, x + w, y + h);
    }

    private void ReleaseProcessor()
    {
        _inputView?.Dispose();
        _inputView = null;
        _inputViewTexture = IntPtr.Zero;
        foreach (var v in _outputViews.Values) v.Dispose();
        _outputViews.Clear();
        _processor?.Dispose();
        _processor = null;
        _enumerator?.Dispose();
        _enumerator = null;
    }

    public void Dispose() => ReleaseProcessor();
}
