using System;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RadianceCascadesTML.Gpu;

/// <summary>
/// A 2D texture plus the views it was created with. D3D11 has no descriptor
/// heaps/root signatures: a view IS the binding, so this one object is all a
/// pass needs (bind <see cref="Srv"/> at tN, <see cref="Uav"/> at uN).
/// </summary>
public sealed class GpuTex : IDisposable
{
    public readonly ID3D11Texture2D Tex;
    public readonly ID3D11ShaderResourceView Srv;
    public readonly ID3D11UnorderedAccessView Uav;
    public readonly int W, H;
    public readonly Format Format;

    private GpuTex(ID3D11Texture2D tex, ID3D11ShaderResourceView srv,
        ID3D11UnorderedAccessView uav, int w, int h, Format fmt)
    {
        Tex = tex; Srv = srv; Uav = uav; W = w; H = h; Format = fmt;
    }

    public static GpuTex Create(ID3D11Device dev, string name, Format fmt, int w, int h,
        bool srv = true, bool uav = false, SubresourceData? init = null, bool rt = false)
    {
        var desc = new Texture2DDescription
        {
            Width = (uint)w,
            Height = (uint)h,
            MipLevels = 1,
            ArraySize = 1,
            Format = fmt,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = (rt ? BindFlags.RenderTarget : BindFlags.None)
                      | (srv ? BindFlags.ShaderResource : BindFlags.None)
                      | (uav ? BindFlags.UnorderedAccess : BindFlags.None),
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None,
        };
        ID3D11Texture2D tex = null;
        ID3D11ShaderResourceView s = null;
        ID3D11UnorderedAccessView u = null;
        try
        {
            tex = init.HasValue
                ? dev.CreateTexture2D(desc, init.Value)
                : dev.CreateTexture2D(desc);
            s = srv ? dev.CreateShaderResourceView(tex, null) : null;
            u = uav ? dev.CreateUnorderedAccessView(tex, null) : null;
        }
        catch
        {
            // partial creation (view creation failing after the texture exists) must not
            // leak the COM objects that were already made
            u?.Dispose(); s?.Dispose(); tex?.Dispose();
            throw;
        }
        Log.Info($"  tex {name} {w}x{h} {fmt} srv={srv} uav={uav}");
        return new GpuTex(tex, s, u, w, h, fmt);
    }

    public void Dispose()
    {
        Uav?.Dispose();
        Srv?.Dispose();
        Tex?.Dispose();
    }
}
