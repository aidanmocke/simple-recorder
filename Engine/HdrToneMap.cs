using System.Runtime.InteropServices;
using Vortice.D3DCompiler;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace SimpleRecorder.Engine;

/// <summary>Turns the HDR desktop (linear, 1.0 = 80 nits) into an ordinary SDR picture. Needed for every HDR monitor: asked
/// for a plain 8-bit picture, Windows ignores the "SDR content brightness" setting and everything comes out far too bright.
/// Normal colours are exact and anything brighter than white is clipped, unless keepHighlights is on: then it is exact up
/// to 75% of white and rolls off smoothly from there to the monitor's peak.</summary>
public sealed class HdrToneMap(double sdrWhiteNits, double peakNits, bool keepHighlights) : IDisposable
{
    const string Shader = """
        Texture2D<float4> Source : register(t0);
        RWTexture2D<unorm float4> Target : register(u0);
        cbuffer Constants : register(b0) { float Scale; float Peak; float KeepHighlights; float Unused; };
        [numthreads(8, 8, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            const float knee = 0.75, room = 0.25;
            float3 c = max(Source[id.xy].rgb, 0) * Scale;
            float m = max(c.r, max(c.g, c.b));
            if (KeepHighlights > 0 && m > knee)
            {
                float t = (m - knee) / room, p = (Peak - knee) / room;
                float y = knee + room * t * (1 + t / (p * p)) / (1 + t);
                c *= min(y, 1) / m;
            }
            c = min(c, 1);
            c = c <= 0.0031308 ? c * 12.92 : 1.055 * pow(max(c, 1e-6), 1 / 2.4) - 0.055;
            Target[id.xy] = float4(c, 1);
        }
        """;

    ID3D11ComputeShader? _shader;
    ID3D11Buffer? _constants;
    ID3D11Texture2D? _source;
    ID3D11ShaderResourceView? _sourceView;
    ID3D11UnorderedAccessView? _targetView;

    /// <summary>Returns the SDR texture that Apply fills. The caller owns it.</summary>
    public ID3D11Texture2D CreateTextures(ID3D11Device device, int width, int height)
    {
        if (_shader == null)
        {
            _shader = device.CreateComputeShader(Compiler.Compile(Shader, "main", "tonemap", "cs_5_0").Span);
            Span<float> values = [(float)(80 / sdrWhiteNits), (float)Math.Max(1.01, peakNits / sdrWhiteNits), keepHighlights ? 1 : 0, 0];
            _constants = device.CreateBuffer(values, BindFlags.ConstantBuffer);
        }
        ReleaseTextures();
        _source = device.CreateTexture2D(new Texture2DDescription(Format.R16G16B16A16_Float, (uint)width, (uint)height, 1, 1, BindFlags.ShaderResource));
        _sourceView = device.CreateShaderResourceView(_source);
        var target = device.CreateTexture2D(new Texture2DDescription(Format.R8G8B8A8_UNorm, (uint)width, (uint)height, 1, 1,
            BindFlags.UnorderedAccess | BindFlags.RenderTarget | BindFlags.ShaderResource));
        _targetView = device.CreateUnorderedAccessView(target);
        return target;
    }

    public void Apply(ID3D11DeviceContext context, ID3D11Texture2D frame, int width, int height)
    {
        context.CopyResource(_source!, frame);
        context.CSSetShader(_shader);
        context.CSSetConstantBuffer(0, _constants);
        context.CSSetShaderResource(0, _sourceView);
        context.CSSetUnorderedAccessView(0, _targetView);
        context.Dispatch((uint)(width + 7) / 8, (uint)(height + 7) / 8, 1);
        context.CSSetUnorderedAccessView(0, null);
        context.CSSetShaderResource(0, null);
    }

    void ReleaseTextures() { _sourceView?.Dispose(); _targetView?.Dispose(); _source?.Dispose(); }

    public void Dispose() { ReleaseTextures(); _constants?.Dispose(); _shader?.Dispose(); }
}
