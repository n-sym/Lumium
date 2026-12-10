// Offline test harness for the sky spline core. Links Sky/SkySpline.cs and Sky/SkyPreset.cs
// directly from the mod via MSBuild (no Terraria/XNA dependency) and stubs the two
// symbols those files need. Run: dotnet run -c Release
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RadianceCascadesTML.Sky;

// --- stubs for the two non-math dependencies of SkyPreset.cs ---
namespace RadianceCascadesTML.Gpu
{
    public static class Log
    {
        public static void Info(string s) => Console.WriteLine("[log] " + s);
        public static void Warn(string s) => Console.WriteLine("[warn] " + s);
    }
}
namespace Terraria
{
    public static class Main { public static string SavePath = ""; }
}

namespace SkyTest
{
    internal static class Program
    {
        private static int _fail;

        private static void Check(bool ok, string what)
        {
            if (!ok) { _fail++; Console.WriteLine("  FAIL " + what); }
        }

        private static int Main()
        {
            Console.WriteLine("=== sky spline offline tests ===");
            var p = SkyAtmospherePreset.CreateDefaultPreset();

            // 1. Phase-1 acceptance: the in-mod self test must pass.
            string st = SkyAtmospherePreset.SelfTest(p);
            Console.WriteLine(st);
            Check(st.Contains("PASS"), "built-in self test");

            // 2. Periodicity: value at 24-eps must equal value at 0+eps for every track.
            float worst = 0f;
            foreach (var t in p.ScalarTracks)
                worst = Math.Max(worst, Math.Abs(t.Evaluate(23.9999f) - t.Evaluate(0.0001f)));
            foreach (var c in p.ColorTracks)
                worst = Math.Max(worst, Math.Abs(c.R.Evaluate(23.9999f) - c.R.Evaluate(0.0001f)));
            Console.WriteLine($"seam continuity worst={worst:E2}");
            Check(worst < 1e-3f, "seam continuity < 1e-3");

            // 3. Monotone mode must never overshoot between two keys.
            var mono = new PeriodicSplineTrack("m", 0f, 1f,
                new SplineKey(6f, 0f), new SplineKey(7f, 1f),
                new SplineKey(18f, 1f), new SplineKey(19f, 0f));
            float lo = 1f, hi = 0f;
            for (float h = 0; h < 24; h += 0.005f)
            {
                float v = mono.Evaluate(h);
                lo = Math.Min(lo, v); hi = Math.Max(hi, v);
            }
            Console.WriteLine($"monotone overshoot range=[{lo:F6},{hi:F6}]");
            Check(lo >= -1e-4f && hi <= 1f + 1e-4f, "monotone no overshoot");

            // 4. Catmull-Rom is smoother but reaches further than Steffen on the same data
            //    (sanity that the modes actually differ).
            var cr = new PeriodicSplineTrack("c", 0f, 2f,
                new SplineKey(6f, 0f, TangentMode.CatmullRom),
                new SplineKey(7f, 1f, TangentMode.CatmullRom),
                new SplineKey(18f, 1f, TangentMode.CatmullRom),
                new SplineKey(19f, 0f, TangentMode.CatmullRom));
            float crLo = 2f, crHi = -1f;
            for (float h = 0; h < 24; h += 0.005f)
            {
                float v = cr.Evaluate(h);
                crLo = Math.Min(crLo, v); crHi = Math.Max(crHi, v);
            }
            Console.WriteLine($"catmull-rom range=[{crLo:F4},{crHi:F4}] (may overshoot)");
            Check(Math.Abs(crHi - 1f) > 1e-4f || Math.Abs(crLo) > 1e-4f, "modes differ");

            // 5. Shape-preserving insert: inserting keys must not move the curve.
            var ins = new PeriodicSplineTrack("i", 0f, 3f,
                new SplineKey(5f, 0.2f), new SplineKey(12f, 1.4f), new SplineKey(19f, 0.3f));
            var sample = new float[480];
            for (int k = 0; k < sample.Length; k++) sample[k] = ins.Evaluate(k / 20f);
            ins.InsertKeyAt(8.37f);
            ins.InsertKeyAt(15.12f);
            float maxDelta = 0f;
            for (int k = 0; k < sample.Length; k++)
                maxDelta = Math.Max(maxDelta, Math.Abs(sample[k] - ins.Evaluate(k / 20f)));
            Console.WriteLine($"insert drift max={maxDelta:F5} keys={ins.Count}");
            Check(ins.Count == 5, "5 keys after two inserts");
            Check(maxDelta < 0.02f, "insert preserves shape (<0.02)");

            // 6. Drag clamping keeps the order and never crosses a neighbour.
            var drag = new PeriodicSplineTrack("d", 0f, 1f,
                new SplineKey(2f, 0.1f), new SplineKey(10f, 0.9f), new SplineKey(20f, 0.4f));
            drag.MoveKey(1, 20.5f, 0.9f);           // try to drag past the neighbour at 20h
            var times = drag.Keys.Select(k => k.Time).ToList();
            Console.WriteLine("drag times: " + string.Join(", ", times.Select(t => t.ToString("F2"))));
            Check(times.SequenceEqual(times.OrderBy(t => t)), "drag keeps ascending order");
            Check(times[1] <= 20f - 0.05f + 1e-4f, "drag clamped before neighbour");

            // 7. Keys across midnight can be dragged across it (wrap-aware clamping).
            var wrap = new PeriodicSplineTrack("w", 0f, 1f,
                new SplineKey(23f, 0.2f), new SplineKey(1f, 0.8f), new SplineKey(12f, 0.5f));
            // after sorting this is [1.0, 12.0, 23.0]; key 0 (01:00) has its predecessor at
            // 23:00, so it must be allowed to travel backwards across midnight to ~23.5.
            int newIdx = wrap.MoveKey(0, 23.5f, 0.8f);
            Console.WriteLine("wrap times: " + string.Join(", ",
                wrap.Keys.Select(k => k.Time.ToString("F2"))) + $" movedIndex={newIdx}");
            float moved = wrap.Keys[newIdx].Time;
            // Strict: the old `|| moved == 1.0` clause made this test pass when the drag did
            // nothing at all, which is precisely the regression it is supposed to catch.
            Check(Math.Abs(moved - 23.5f) < 0.06f,
                "wrap drag crosses midnight to ~23.5");
            var wt = wrap.Keys.Select(k => k.Time).ToList();
            Check(wt.SequenceEqual(wt.OrderBy(t => t)), "wrap drag keeps ascending order");

            // 7b. MoveKey must report the key's index AFTER re-sorting, or a drag would
            //     continue on whichever key landed on the old index.
            var res = new PeriodicSplineTrack("r", 0f, 1f,
                new SplineKey(1f, 0.1f), new SplineKey(12f, 0.5f), new SplineKey(23f, 0.9f));
            int i0 = res.MoveKey(1, 23.5f, 0.5f);      // 12:00 pushed past 23:00
            Console.WriteLine($"resort times: " + string.Join(", ", res.Keys.Select(k => k.Time.ToString("F2"))) +
                              $" returned={i0} time={res.Keys[i0].Time:F2}");
            Check(Math.Abs(res.Keys[i0].Time - 22.95f) < 0.06f, "MoveKey returns the moved key");

            // 8. JSON round trip through the real serialiser.
            string dir = Path.Combine(AppContext.BaseDirectory, "skytest_presets");
            Directory.CreateDirectory(dir);
            string file = Path.Combine(dir, "roundtrip.json");
            Check(SkyPresetIO.Save(p, file), "save");
            var q = SkyAtmospherePreset.CreateDefaultPreset();
            // perturb, then reload
            q.SunIntensity.MoveKey(1, 4.5f, 0.99f);
            Check(SkyPresetIO.Load(q, file), "load");
            float maxdiff = 0f;
            for (float h = 0; h < 24; h += 0.05f)
            {
                maxdiff = Math.Max(maxdiff, Math.Abs(p.SunIntensity.Evaluate(h) - q.SunIntensity.Evaluate(h)));
                for (int ch = 0; ch < 3; ch++)
                {
                    p.SkyHorizonColor.Evaluate(h, out float r1, out float g1, out float b1);
                    q.SkyHorizonColor.Evaluate(h, out float r2, out float g2, out float b2);
                    maxdiff = Math.Max(maxdiff, Math.Max(Math.Abs(r1 - r2), Math.Max(Math.Abs(g1 - g2), Math.Abs(b1 - b2))));
                }
            }
            Console.WriteLine($"json round trip max diff={maxdiff:E2} ({new FileInfo(file).Length} B)");
            Check(maxdiff < 1e-5f, "json round trip exact");

            // 9. Dome shader maths replication (alpha shape + finiteness at every hour).
            //    Mirrors SkyDome.hlsl: aSky = atmoF * strength * authority, where
            //    atmoF = lerp(horizonFactor*0.62, 1, atmo) and horizonFactor = exp(-elev/(0.45*bR)).
            //    The constants below are the CURRENT factory defaults in Sky/SkyTakeover.cs
            //    (DomeStrength=0.96, SkyAuthority=0.52), not the retired 0.75/0.55 values.
            const float domeStrength = 0.96f, domeAuthority = 0.52f;
            float surfaceWeight = domeStrength * domeAuthority;
            Console.WriteLine($"dome replacement weight aSky at surface (strength {domeStrength:F2}, authority {domeAuthority:F2}):");
            foreach (float hour in new[] { 0f, 5f, 9f, 12f, 18.9f, 21f })
            {
                p.SkyZenithColor.Evaluate(hour, out float zr, out float zg, out float zb);
                p.SkyHorizonColor.Evaluate(hour, out float hr, out float hg, out float hb);
                float betaR = Math.Max(0.08f, p.RayleighDensity.Evaluate(hour));
                float betaM = p.AerosolDensity.Evaluate(hour);
                float atmo = 1f;
                float aTop = DomeAlpha(0.00f, betaR, atmo, domeStrength, domeAuthority);
                float aMid = DomeAlpha(0.45f, betaR, atmo, domeStrength, domeAuthority);
                float aHor = DomeAlpha(0.90f, betaR, atmo, domeStrength, domeAuthority);
                float aSpace = DomeAlpha(0.45f, betaR, 0.05f, domeStrength, domeAuthority);
                bool bad = !float.IsFinite(aTop) || !float.IsFinite(aHor) || betaM < 0;
                Console.WriteLine($"  {hour,5:F1}h  aTop={aTop:F3} aMid={aMid:F3} aHor={aHor:F3} aSpace={aSpace:F3}" +
                                  $"  zenith=({zr:F2},{zg:F2},{zb:F2}) horizon=({hr:F2},{hg:F2},{hb:F2}) bR={betaR:F2} bM={betaM:F2}");
                Check(!bad, $"dome weight finite at {hour}h");
                // At sea level the plan's lerp(..., 1, atmo) makes the replacement weight
                // uniform; the vertical gradient lives in the colour, not in the alpha.
                Check(Math.Abs(aTop - surfaceWeight) < 1e-4f,
                    $"surface replacement == strength*authority ({surfaceWeight:F4}) at {hour}h");
                Check(aTop > 0.45f && aTop < 0.55f, $"surface replacement in [0.45,0.55] at {hour}h");
                Check(Math.Abs(aTop - aHor) < 1e-4f, $"uniform replacement at sea level at {hour}h");
                // Space (atmo=0.05) must fade the dome relative to the fully-atmospheric sky.
                // Compare against the surface weight, not against the mid-sky sample: atmoF is
                // already low near the horizon, so aMid is not a meaningful upper bound.
                Check(aSpace > 0.02f && aSpace < aTop, $"space fades the dome out at {hour}h");
            }

            // 10. Exposure sanity: the default preset's noon and midnight output under the CURRENT
            //     shipped SkyTakeover defaults (RadianceScale=1.40, AmbientScale=0.30,
            //     AmbientGamma=0.75). This is a physical-range check, not a claim that the
            //     result is bit-equal to any particular vanilla calibration.
            {
                const float radianceScale = 1.40f, ambientScale = 0.30f, ambientGamma = 0.75f;
                p.SunIrradianceColor.Evaluate(12f, out float sr, out float sg, out float sb);
                float si = p.SunIntensity.Evaluate(12f);
                p.AmbientFloorColor.Evaluate(12f, out float ar, out float ag, out float ab);
                float sunR = sr * si * radianceScale, sunG = sg * si * radianceScale, sunB = sb * si * radianceScale;
                float amR = MathF.Pow(ar, ambientGamma) * ambientScale;
                float amG = MathF.Pow(ag, ambientGamma) * ambientScale;
                float amB = MathF.Pow(ab, ambientGamma) * ambientScale;
                var noonSun = new[] { sunR, sunG, sunB };
                var noonAmb = new[] { amR, amG, amB };
                Console.WriteLine($"noon sun=({sunR:F2},{sunG:F2},{sunB:F2}) preset calibration=(3.50,3.40,3.19)");
                Console.WriteLine($"noon amb=({amR:F3},{amG:F3},{amB:F3}) with scale={ambientScale} gamma={ambientGamma}");
                Check(Math.Abs(sunR - 3.50f) < 0.05f && Math.Abs(sunG - 3.395f) < 0.05f
                      && Math.Abs(sunB - 3.185f) < 0.05f, "noon sun matches current preset calibration");
                foreach (float v in noonSun)
                    Check(float.IsFinite(v) && v > 2.5f && v <= 4.0f, $"noon sun channel bounded (got {v:F2})");
                foreach (float v in noonAmb)
                    Check(float.IsFinite(v) && v > 0.10f && v < 0.30f, $"noon ambient channel bounded (got {v:F3})");

                // and the same at midnight, where the eye is most sensitive to a level change
                p.SunIrradianceColor.Evaluate(0f, out sr, out sg, out sb);
                si = p.SunIntensity.Evaluate(0f);
                p.AmbientFloorColor.Evaluate(0f, out ar, out ag, out ab);
                float mSunR = sr * si * radianceScale, mSunG = sg * si * radianceScale, mSunB = sb * si * radianceScale;
                float mAmR = MathF.Pow(ar, ambientGamma) * ambientScale;
                float mAmG = MathF.Pow(ag, ambientGamma) * ambientScale;
                float mAmB = MathF.Pow(ab, ambientGamma) * ambientScale;
                var midSun = new[] { mSunR, mSunG, mSunB };
                var midAmb = new[] { mAmR, mAmG, mAmB };
                Console.WriteLine($"midnight sun=({mSunR:F3},{mSunG:F3},{mSunB:F3})");
                Console.WriteLine($"midnight amb=({mAmR:F3},{mAmG:F3},{mAmB:F3})");

                foreach (float v in midSun)
                    Check(float.IsFinite(v) && v > 0f && v < 0.10f, $"midnight sun channel dim (got {v:F3})");
                foreach (float v in midAmb)
                    Check(float.IsFinite(v) && v > 0f && v < 0.05f, $"midnight ambient channel dim (got {v:F3})");
                // Noon must be clearly brighter than midnight in every channel, and night must
                // stay cool (blue > red) without pretending to match a retired baseline.
                for (int c = 0; c < 3; c++)
                {
                    Check(noonSun[c] > midSun[c] * 10f, $"sun channel {c} bright at noon vs midnight");
                    Check(noonAmb[c] > midAmb[c] * 2f, $"ambient channel {c} bright at noon vs midnight");
                }
                Check(midSun[2] > midSun[0], "midnight sun stays cool (B > R)");
                Check(midAmb[2] > midAmb[0], "midnight ambient stays cool (B > R)");
            }

            // 11. Colour track custom tangent persistence (FreeSmooth / Broken round-trip)
            {
                var pCustom = SkyAtmospherePreset.CreateDefaultPreset();
                pCustom.SkyHorizonColor.R.SetTangent(2, -0.42f, 0.77f, broken: true);
                pCustom.SkyHorizonColor.G.SetTangent(2, 0.31f, 0.31f, broken: false);
                var dto = SkyPresetIO.ToDto(pCustom);
                var pLoaded = SkyAtmospherePreset.CreateDefaultPreset();
                SkyPresetIO.FromDto(pLoaded, dto);
                var kr = pLoaded.SkyHorizonColor.R.Keys[2];
                var kg = pLoaded.SkyHorizonColor.G.Keys[2];
                Check(kr.Mode == TangentMode.Broken && Math.Abs(kr.InTangent - (-0.42f)) < 1e-5f
                      && Math.Abs(kr.OutTangent - 0.77f) < 1e-5f,
                    "colour track Broken tangents survive ToDto/FromDto round-trip");
                Check(kg.Mode == TangentMode.FreeSmooth && Math.Abs(kg.InTangent - 0.31f) < 1e-5f
                      && Math.Abs(kg.OutTangent - 0.31f) < 1e-5f,
                    "colour track FreeSmooth tangents survive ToDto/FromDto round-trip");
            }

            // 12. 2D Henyey-Greenstein / Rayleigh phase circular integral & open-sky energy conservation
            {
                const int N = 256;
                foreach (float gEff in new[] { 0.0f, 0.35f, 0.62f, 0.78f })
                {
                    double sumHg = 0.0, sumRayleigh = 0.0;
                    for (int i = 0; i < N; i++)
                    {
                        double theta = (i + 0.5) / N * 2.0 * Math.PI;
                        double cosT = Math.Cos(theta - 1.1);
                        double hg2d = (1.0 - gEff * gEff) / Math.Max(0.03, 1.0 + gEff * gEff - 2.0 * gEff * cosT);
                        double rayleigh = (1.0 + 0.35 * cosT * cosT) * 0.8510638;
                        sumHg += hg2d;
                        sumRayleigh += rayleigh;
                    }
                    double meanHg = sumHg / N;
                    double meanRayleigh = sumRayleigh / N;
                    Check(Math.Abs(meanHg - 1.0) < 1e-3, $"2D HG circular mean == 1.0 for g={gEff} (got {meanHg:F5})");
                    Check(Math.Abs(meanRayleigh - 1.0) < 1e-3, $"2D Rayleigh circular mean == 1.0 (got {meanRayleigh:F5})");
                }
            }

            Console.WriteLine(_fail == 0 ? "ALL TESTS PASS" : $"{_fail} FAILURES");
            return _fail == 0 ? 0 : 1;
        }

        // SkyDome.hlsl: elev = saturate((horizonY-uvY)/horizonY); horizonY = 0.88
        private static float DomeAlpha(float uvY, float betaR, float atmo, float strength, float authority)
        {
            const float horizonY = 0.88f;
            float elev = Math.Clamp((horizonY - uvY) / horizonY, 0f, 1f);
            float horizonFactor = MathF.Exp(-elev / Math.Max(0.05f, 0.45f * betaR));
            float atmoF = Math.Clamp(horizonFactor * 0.62f * (1f - atmo) + 1f * atmo, 0f, 1f);
            return Math.Clamp(atmoF * strength * authority, 0f, 1f);
        }
    }
}
