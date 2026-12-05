using System.Drawing.Drawing2D;
using SkiaSharp;

namespace System.Drawing;

public sealed partial class Graphics
{
    // The four-tap shader costs about 76 ms for a full 1080p software render
    // on macOS ARM64. Bound the visible work before choosing it for a repaint.
    private const int BilinearShaderPixelBudget = 256 * 1024;

    // Keep interpolation in premultiplied bytes until the last rounding step.
    // A coordinate grid of 1/2048 matches the scaled Windows reference rasters.
    private static readonly Lazy<SKRuntimeEffect?> BilinearSampler = new(() => SKRuntimeEffect.CreateShader("""
        uniform shader pixels;
        half4 main(float2 position) {
            float2 samplePosition = position - 0.5;
            float2 fraction = floor(fract(samplePosition) * 2048.0 + 0.5) / 2048.0;
            float2 first = floor(samplePosition) + 0.5;
            float4 upperLeft = floor(float4(pixels.eval(first)) * 255.0 + 0.5);
            float4 upperRight = floor(float4(pixels.eval(first + float2(1, 0))) * 255.0 + 0.5);
            float4 lowerLeft = floor(float4(pixels.eval(first + float2(0, 1))) * 255.0 + 0.5);
            float4 lowerRight = floor(float4(pixels.eval(first + float2(1, 1))) * 255.0 + 0.5);
            float4 upper = mix(upperLeft, upperRight, fraction.x);
            float4 lower = mix(lowerLeft, lowerRight, fraction.x);
            return half4(floor(mix(upper, lower, fraction.y) + 0.5) / 255.0);
        }
        """, out _));

    // Round the destination contribution before adding the sampled source.
    private static readonly Lazy<SKRuntimeEffect?> BilinearCompositor = new(() => SKRuntimeEffect.CreateBlender("""
        half4 main(half4 source, half4 destination) {
            float4 sourceByte = floor(float4(source) * 255.0 + 0.5);
            float4 destinationByte = floor(float4(destination) * 255.0 + 0.5);
            return half4((sourceByte + floor(destinationByte * (255.0 - sourceByte.a) / 255.0 + 0.5)) / 255.0);
        }
        """, out _));

    private SKShader CreateImageShader(SKImage picture, SKShaderTileMode tileX, SKShaderTileMode tileY,
        SKSamplingOptions sampling, SKMatrix matrix, SKPaint paint, bool useBilinearSampler)
    {
        if (useBilinearSampler && BilinearSampler.Value is { } sampler)
        {
            using var blender = CompositingMode == CompositingMode.SourceOver
                ? BilinearCompositor.Value?.ToBlender()
                : null;
            if (blender is not null || CompositingMode == CompositingMode.SourceCopy)
            {
                var nearest = new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);
                using var pixels = picture.ToShader(tileX, tileY, nearest);
                using var children = new SKRuntimeEffectChildren(sampler);
                children.Add("pixels", pixels);

                using var uniforms = new SKRuntimeEffectUniforms(sampler);
                if (sampler.ToShader(uniforms, children, matrix) is { } shader)
                {
                    if (blender is not null) paint.Blender = blender;
                    return shader;
                }
            }
        }

        return picture.ToShader(tileX, tileY, sampling, matrix);
    }

    private bool FitsBilinearShaderBudget(SKRect source)
    {
        var bounds = _canvas.TotalMatrix.MapRect(source);
        var clip = _canvas.DeviceClipBounds;
        var visibleWidth = MathF.Min(bounds.Right, clip.Right) - MathF.Max(bounds.Left, clip.Left);
        var visibleHeight = MathF.Min(bounds.Bottom, clip.Bottom) - MathF.Max(bounds.Top, clip.Top);
        return visibleWidth > 0 && visibleHeight > 0 && visibleWidth * visibleHeight <= BilinearShaderPixelBudget;
    }
}
