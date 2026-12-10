using System;

namespace RadianceCascadesTML;

/// <summary>
/// Log verbosity, decided once at load from the environment.
///
/// The default log is deliberately quiet (see LightingSystem: capture is a 10 s heartbeat, the
/// offset block only prints when it changes, settings only when a value changes), because a
/// player's machine must not write 857 KB of repeated lines per 10 minutes. During development
/// the opposite is true: reading the trace is faster than pressing F8 and comparing rings, and
/// there is no reason to keep the disk quiet on a machine that is going to be wiped anyway.
///
///   RCTML_VERBOSE=1   (alias RCTML_DEBUG=1)
///
/// turns every gated line back to its full rate. It changes nothing else: same messages, same
/// order, just no suppression. tools/autotest.ps1 exposes it as -VerboseLog.
/// </summary>
internal static class RcLog
{
    internal static readonly bool Verbose = Read();

    private static bool Read()
    {
        return On(Environment.GetEnvironmentVariable("RCTML_VERBOSE"))
            || On(Environment.GetEnvironmentVariable("RCTML_DEBUG"));
    }

    private static bool On(string v)
        => !string.IsNullOrEmpty(v) && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));
}
