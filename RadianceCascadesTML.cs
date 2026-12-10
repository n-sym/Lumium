using System;
using Terraria.ModLoader;

namespace RadianceCascadesTML
{
	public class RadianceCascadesTML : Mod
	{
		internal static void EnsureWindows()
		{
			if (!OperatingSystem.IsWindows())
				throw new PlatformNotSupportedException("Lumium (RadianceCascadesTML) only supports Windows (Direct3D 11 required). Non-Windows platforms are not supported.");
		}

		public override void Load()
		{
			try
			{
				EnsureWindows();
			}
			catch (PlatformNotSupportedException ex)
			{
				Logger.Fatal(ex.Message);
				throw;
			}

#if RC_DEV_TOOLS
			// test scaffolding: RC_AUTOTEST=1 makes the mod drive the main menu and
			// enter a world by itself (see AutoTest.cs). No-op otherwise.
			if (System.Environment.GetEnvironmentVariable("RC_AUTOTEST") == "1")
				AutoTest.Install(s => Logger.Info(s));
#endif
			Logx.Sink = s => Logger.Info(s);
			Gpu.Log.Sink = s => Logger.Info(s);
		}

		public override void Unload()
		{
#if RC_DEV_TOOLS
			AutoTest.Uninstall();
#endif
			Logx.Sink = null;
			Gpu.Log.Sink = static s => Console.WriteLine("[gpu] " + s);
		}
	}
}
