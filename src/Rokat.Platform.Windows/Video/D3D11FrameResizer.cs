using System.Runtime.InteropServices;
using System.Text;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace Rokat.Platform.Windows.Video;

/// <summary>Downsamples borrowed BGRA textures with bytewise bilinear GPU sampling before CPU readback.</summary>
internal sealed partial class D3D11FrameResizer : IDisposable
{
    private static readonly Lazy<(byte[] Vertex, byte[] Pixel)> Shaders = new(() =>
        (CompileShader("VSMain", "vs_4_0"), CompileShader("PSMain", "ps_4_0")));

    private readonly ID3D11Device _device;
    private readonly ID3D11DeviceContext _context;
    private readonly int _sourceWidth;
    private readonly int _sourceHeight;
    private readonly int _width;
    private readonly int _height;
    private readonly nint[] _sourcePointers = new nint[2];
    private readonly ID3D11ShaderResourceView?[] _sourceViews = new ID3D11ShaderResourceView?[2];
    private int _nextSourceView;
    private readonly ID3D11VertexShader? _vertex;
    private readonly ID3D11PixelShader? _pixel;
    private readonly ID3D11SamplerState? _sampler;
    private readonly ID3D11RasterizerState? _rasterizer;
    private readonly ID3D11BlendState? _blend;
    private readonly ID3D11DepthStencilState? _depth;
    private readonly ID3D11Texture2D? _output;
    private readonly ID3D11RenderTargetView? _target;
    private ID3D11Texture2D? _sampleableInput;
    private ID3D11ShaderResourceView? _inputView;
    private bool _disposed;

    internal D3D11FrameResizer(ID3D11Device device, ID3D11DeviceContext context,
        int sourceWidth, int sourceHeight, int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(sourceHeight, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        _device = device;
        _context = context;
        _sourceWidth = sourceWidth;
        _sourceHeight = sourceHeight;
        _width = width;
        _height = height;
        try
        {
            var shaders = Shaders.Value;
            _vertex = device.CreateVertexShader(shaders.Vertex);
            _pixel = device.CreatePixelShader(shaders.Pixel);
            _sampler = device.CreateSamplerState(SamplerDescription.LinearClamp);
            _rasterizer = device.CreateRasterizerState(RasterizerDescription.CullNone);
            _blend = device.CreateBlendState(BlendDescription.Opaque);
            _depth = device.CreateDepthStencilState(DepthStencilDescription.None);
            _output = device.CreateTexture2D(Description(width, height, BindFlags.RenderTarget));
            _target = device.CreateRenderTargetView(_output);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Returns a borrowed target valid until the next resize or disposal; the caller owns no extra texture reference.</summary>
    internal ID3D11Texture2D Resize(ID3D11Texture2D source)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var description = source.Description;
        if (description.Width != _sourceWidth || description.Height != _sourceHeight ||
            description.Format != Format.B8G8R8A8_UNorm || description.SampleDescription.Count != 1)
            throw new NotSupportedException("GPU capture scaling requires a matching single-sample BGRA texture.");

        var input = GetInputView(source, description.BindFlags);
        try
        {
            _context.IASetInputLayout(null);
            _context.IASetPrimitiveTopology(PrimitiveTopology.TriangleList);
            _context.VSSetShader(_vertex);
            _context.PSSetShader(_pixel);
            _context.PSSetSampler(0, _sampler);
            _context.PSSetShaderResource(0, input);
            _context.RSSetState(_rasterizer);
            _context.RSSetViewport(0, 0, _width, _height);
            _context.OMSetBlendState(_blend);
            _context.OMSetDepthStencilState(_depth);
            _context.OMSetRenderTargets(_target!);
            _context.Draw(3, 0);
        }
        finally
        {
            // WGC may recycle the source on the next frame. Do not leave either texture bound.
            _context.PSSetShaderResource(0, null!);
            _context.OMSetRenderTargets((ID3D11RenderTargetView)null!);
        }

        return _output!;
    }

    private ID3D11ShaderResourceView GetInputView(ID3D11Texture2D source, BindFlags flags)
    {
        if ((flags & BindFlags.ShaderResource) != 0)
        {
            // WGC uses a pool of two textures. Cache at most two views, each retaining
            // its resource, so a recycled COM address cannot alias a different texture.
            for (var index = 0; index < _sourceViews.Length; index++)
                if (_sourcePointers[index] == source.NativePointer && _sourceViews[index] is { } existing)
                    return existing;
            var view = _device.CreateShaderResourceView(source);
            var slot = _nextSourceView++ & 1;
            _sourceViews[slot]?.Dispose();
            _sourceViews[slot] = view;
            _sourcePointers[slot] = source.NativePointer;
            return view;
        }

        // A capture surface need not be sampleable. This copy stays on the GPU;
        // staging and managed pixels still have only the transmission dimensions.
        if (_sampleableInput is null)
        {
            _sampleableInput =
                _device.CreateTexture2D(Description(_sourceWidth, _sourceHeight, BindFlags.ShaderResource));
            _inputView = _device.CreateShaderResourceView(_sampleableInput);
        }

        _context.CopyResource(_sampleableInput, source);
        return _inputView!;
    }

    private static Texture2DDescription Description(int width, int height, BindFlags flags)
    {
        return new Texture2DDescription
        {
            Width = checked((uint)width),
            Height = checked((uint)height),
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = flags
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        // The capture owner supplies a dedicated immediate context.
        _context.ClearState();
        foreach (var view in _sourceViews) view?.Dispose();
        _inputView?.Dispose();
        _sampleableInput?.Dispose();
        _target?.Dispose();
        _output?.Dispose();
        _depth?.Dispose();
        _blend?.Dispose();
        _rasterizer?.Dispose();
        _sampler?.Dispose();
        _pixel?.Dispose();
        _vertex?.Dispose();
    }

    private static byte[] CompileShader(string entry, string target)
    {
        var source = Encoding.UTF8.GetBytes(ShaderSource);
        var result = D3DCompile(source, (nuint)source.Length, null, 0, 0, entry, target,
            (1u << 11) | (1u << 15), 0, out var code, out var errors);
        using var compiled = code == 0 ? null : new Blob(code);
        using var diagnostics = errors == 0 ? null : new Blob(errors);
        Marshal.ThrowExceptionForHR(result);
        return compiled?.AsSpan().ToArray() ??
               throw new InvalidOperationException("Capture scaling shader compilation returned no bytecode.");
    }

    [LibraryImport("d3dcompiler_47.dll", EntryPoint = "D3DCompile")]
    [UnmanagedCallConv(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int D3DCompile([In] byte[] source, nuint sourceLength,
        [MarshalAs(UnmanagedType.LPStr)] string? sourceName, nint defines, nint include,
        [MarshalAs(UnmanagedType.LPStr)] string entry, [MarshalAs(UnmanagedType.LPStr)] string target,
        uint flags, uint effectFlags, out nint code, out nint errors);

    private const string ShaderSource = """
                                        Texture2D<float4> Source : register(t0);
                                        SamplerState LinearClamp : register(s0);
                                        struct Vertex { float4 Position : SV_Position; float2 UV : TEXCOORD0; };
                                        Vertex VSMain(uint id : SV_VertexID)
                                        {
                                            Vertex result;
                                            result.UV = float2((id << 1) & 2, id & 2);
                                            result.Position = float4(result.UV * float2(2, -2) + float2(-1, 1), 0, 1);
                                            return result;
                                        }
                                        float4 PSMain(Vertex input) : SV_Target { return Source.Sample(LinearClamp, input.UV); }
                                        """;
}
