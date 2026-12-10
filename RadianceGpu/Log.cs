using System;

namespace RadianceCascadesTML.Gpu;

/// <summary>Log shim so the ported SharpPort renderer code compiles unchanged;
/// the main assembly installs a sink that forwards to tML's logger.</summary>
public static class Log
{
    public static Action<string> Sink = s => Console.WriteLine("[gpu] " + s);
    public static void Info(string s) => Sink(s);
    public static void Warn(string s) => Sink("WARN " + s);
}
