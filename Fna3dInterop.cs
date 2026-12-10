using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework.Graphics;

namespace RadianceCascadesTML;

/// <summary>
/// Direct native interop with the FNA3D library that is already loaded in the
/// Terraria process. The managed FNA.dll does not declare the SysRenderer
/// extension (FNA3D_SysRenderer.h), so we P/Invoke it ourselves - the Windows
/// loader resolves "FNA3D" against the already-loaded game module.
///
/// Layouts must match FNA3D_SysRenderer.h (EXT version 0):
///   { uint32 version; uint32 rendererType; union { ...; uint8 filler[64]; } }
/// </summary>
internal static class Fna3dInterop
{
	public const uint ExtVersion = 0;
	public const uint RendererTypeD3D11 = 2; // FNA3D_RENDERER_TYPE_D3D11_EXT

	[DllImport("FNA3D", CallingConvention = CallingConvention.Cdecl)]
	private static extern void FNA3D_GetSysRendererEXT(IntPtr fna3dDevice, IntPtr sysRendererOut);

	[DllImport("FNA3D", CallingConvention = CallingConvention.Cdecl)]
	private static extern IntPtr FNA3D_CreateSysTextureEXT(IntPtr fna3dDevice, IntPtr sysTexture);

	[DllImport("FNA3D", CallingConvention = CallingConvention.Cdecl)]
	private static extern void FNA3D_AddDisposeTexture(IntPtr fna3dDevice, IntPtr fna3dTexture);

	[StructLayout(LayoutKind.Sequential)]
	public struct SysRendererEXT
	{
		public uint Version;
		public uint RendererType;
		public IntPtr Device;    // union: d3d11.device  (ID3D11Device*)
		public IntPtr Context;   // union: d3d11.context (ID3D11DeviceContext*)
		// union filler[64]: 16 used + 48 pad
		public ulong Pad0, Pad1, Pad2, Pad3, Pad4, Pad5;
	}

	[StructLayout(LayoutKind.Sequential)]
	public struct SysTextureEXT
	{
		public uint Version;
		public uint RendererType;
		public IntPtr Handle;     // ID3D11Resource*
		public IntPtr ShaderView; // ID3D11ShaderResourceView*
		public ulong Pad0, Pad1, Pad2, Pad3, Pad4, Pad5;
	}

	private static FieldInfo _glDeviceField;
	private static FieldInfo _nativeTexField;
	private static Func<Texture, IntPtr> _getTexHandle;
	private static PropertyInfo _texWidthProp;
	private static PropertyInfo _texHeightProp;

	/// <summary>Zero-boxing read of FNA's private <c>Texture.texture</c> (FNA3D_Texture*).</summary>
	public static IntPtr GetTextureHandle(Texture tex)
	{
		if (tex == null) return IntPtr.Zero;
		if (_getTexHandle == null)
		{
			_nativeTexField ??= typeof(Texture).GetField("texture",
				BindingFlags.NonPublic | BindingFlags.Instance)
				?? throw new InvalidOperationException("FNA Texture.texture field not found (FNA layout changed?)");
			var dm = new DynamicMethod("FnaGetTexHandle", typeof(IntPtr), new[] { typeof(Texture) },
				typeof(Fna3dInterop).Module, skipVisibility: true);
			ILGenerator il = dm.GetILGenerator();
			il.Emit(OpCodes.Ldarg_0);
			il.Emit(OpCodes.Ldfld, _nativeTexField);
			il.Emit(OpCodes.Ret);
			_getTexHandle = (Func<Texture, IntPtr>)dm.CreateDelegate(typeof(Func<Texture, IntPtr>));
		}
		return _getTexHandle(tex);
	}

	public static void Reset()
	{
		_glDeviceField = null;
		_nativeTexField = null;
		_getTexHandle = null;
		_texWidthProp = null;
		_texHeightProp = null;
	}

	/// <summary>FNA3D_Device* hidden in FNA's GraphicsDevice (internal readonly IntPtr GLDevice).</summary>
	public static IntPtr GetFna3dDevice(GraphicsDevice device)
	{
		_glDeviceField ??= typeof(GraphicsDevice).GetField("GLDevice",
			BindingFlags.NonPublic | BindingFlags.Instance)
			?? throw new InvalidOperationException("FNA GraphicsDevice.GLDevice field not found (FNA layout changed?)");
		return (IntPtr)_glDeviceField.GetValue(device);
	}

	/// <summary>GetSysRendererEXT: hands out FNA's native D3D11 device + immediate context.</summary>
	public static unsafe void GetSysRenderer(IntPtr fna3dDevice, out IntPtr d3dDevice, out IntPtr d3dContext)
	{
		if (fna3dDevice == IntPtr.Zero)
			throw new NotSupportedException("FNA3D device handle is null (FNA not initialised?)");

		SysRendererEXT sr = default;
		sr.Version = ExtVersion;
		// RendererType is an OUTPUT of the call, not an input. Pre-seeding it with the value
		// we then validate made the check below a tautology: a mismatched FNA3D (EXT version
		// or non-D3D11 backend) left Device/Context at 0, the check passed, and the first
		// ID3D11Device call dereferenced null inside the game process.
		FNA3D_GetSysRendererEXT(fna3dDevice, new IntPtr(&sr));
		if (sr.RendererType != RendererTypeD3D11)
			throw new NotSupportedException($"FNA3D backend is not D3D11 (type={sr.RendererType})");
		if (sr.Device == IntPtr.Zero || sr.Context == IntPtr.Zero)
			throw new NotSupportedException(
				$"FNA3D_GetSysRendererEXT returned no device/context (version={sr.Version}, type={sr.RendererType})");
		d3dDevice = sr.Device;
		d3dContext = sr.Context;
	}

	/// <summary>CreateSysTextureEXT: wrap OUR ID3D11Resource+SRV as a FNA3D_Texture* (AddRef'd).</summary>
	public static unsafe IntPtr CreateSysTexture(IntPtr fna3dDevice, IntPtr resource, IntPtr shaderView)
	{
		SysTextureEXT st = default;
		st.Version = ExtVersion;
		st.RendererType = RendererTypeD3D11;
		st.Handle = resource;
		st.ShaderView = shaderView;
		return FNA3D_CreateSysTextureEXT(fna3dDevice, new IntPtr(&st));
	}

	/// <summary>
	/// FNA3D_Texture* -> ID3D11Resource* (ID3D11Texture2D). The FNA3D D3D11
	/// driver casts the opaque texture handle to D3D11Texture whose FIRST field
	/// is the ID3D11Resource (FNA3D_Driver_D3D11.c:87 "Cast FNA3D_Texture* to
	/// this!"). Layout-verified against the shipped 2024-12-11 build.
	/// </summary>
	public static unsafe IntPtr GetNativeD3D11Resource(IntPtr fna3dTexture)
	{
		if (fna3dTexture == IntPtr.Zero)
			throw new InvalidOperationException("FNA3D texture handle is null");
		return *(IntPtr*)fna3dTexture;
	}

	/// <summary>
	/// Redirect a managed Texture2D's native FNA3D_Texture* to an externally
	/// created texture (the sys-texture wrapper). The dummy texture the managed
	/// constructor allocated is queued for destruction via FNA3D_AddDisposeTexture
	/// (the same call Texture.Dispose makes), so repeated redirects - dome resizes,
	/// cloud atlas growth, debug rebinding - no longer leak one dummy each.
	/// </summary>
	public static void RedirectTexture(Texture2D tex, IntPtr fna3dTexture)
	{
		IntPtr old = GetTextureHandle(tex);
		_nativeTexField.SetValue(tex, fna3dTexture);
		if (old != IntPtr.Zero && old != fna3dTexture)
		{
			IntPtr dev = GetFna3dDevice(tex.GraphicsDevice);
			if (dev != IntPtr.Zero)
				FNA3D_AddDisposeTexture(dev, old);
		}
	}

	/// <summary>
	/// Redirects the native FNA3D texture AND updates managed Texture2D.Width/Height so
	/// SpriteBatch sourceRectangle UV normalization divides by the real atlas dimensions.
	/// </summary>
	public static void RedirectTexture(Texture2D tex, IntPtr fna3dTexture, int width, int height)
	{
		RedirectTexture(tex, fna3dTexture);
		_texWidthProp ??= typeof(Texture2D).GetProperty("Width", BindingFlags.Public | BindingFlags.Instance)
			?? throw new InvalidOperationException("FNA Texture2D.Width property not found");
		_texHeightProp ??= typeof(Texture2D).GetProperty("Height", BindingFlags.Public | BindingFlags.Instance)
			?? throw new InvalidOperationException("FNA Texture2D.Height property not found");
		_texWidthProp.SetValue(tex, width);
		_texHeightProp.SetValue(tex, height);
	}
}
