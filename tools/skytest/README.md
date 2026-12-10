# Offline sky-spline test harness

Runs the pure maths of `Sky/SkySpline.cs` + `Sky/SkyPreset.cs` **without** the game, so the
24 h curve engine can be verified on a machine where Steam / tModLoader cannot start.

```
cd tools/skytest
dotnet run -c Release
```

`Sky/SkySpline.cs`, `Sky/SkyPreset.cs` and `AtomicFile.cs` are linked directly from the mod tree via MSBuild in
`skytest.csproj`, so edits to the mod's spline / preset / persistence code are tested automatically
without copying files. When `SkyPreset.cs` gains a new dependency, add it to `skytest.csproj` — the
harness fails to build otherwise.

## What it asserts

| # | check |
|---|---|
| 1 | the same self test the mod logs at load (finite, in range, monotone step probe) |
| 2 | seam continuity: `V(23.9999) == V(0.0001)` for every track (< 1e-3) |
| 3 | Steffen monotone mode never overshoots (0..1 step stays inside) |
| 4 | Catmull-Rom does overshoot, i.e. the modes are genuinely different |
| 5 | shape-preserving insert: two inserted keys move the curve < 0.02 |
| 6 | drag clamping: a key cannot cross its neighbour |
| 7 | cross-midnight drag works, and `MoveKey` returns the key's index **after** the re-sort |
| 8 | JSON round trip through the real serialiser is exact |
| 9 | dome replacement weight `aSky` (shader maths replicated): finite, uniform at sea level, fades in space |
| 10 | exposure calibration: noon sun/ambient and midnight cool floor match the calibrated preset |
| 11 | colour-track custom tangents (`FreeSmooth` / `Broken`) survive a JSON round trip |

Checks 9 and 10 use constants that are **pinned in `Program.cs`** from the original calibration
(`RadianceScale` 1.40, `AmbientScale` 0.28, `AmbientGamma` 0.65; dome strength 0.75, authority 0.55):
with those and the default preset's `SunIntensity(12h) = 2.50`, the noon state is
`sun (3.50, 3.40, 3.19)` and `ambient (0.149, 0.164, 0.183)`. The shipped `SkySettings` defaults have
moved since (see `Sky/SkyTakeover.cs`), so read these two as a replication of the shader and
evaluator maths, not as the factory calibration.
