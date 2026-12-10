# Sky & sun takeover — status and hand-off

> **Status as of 2026-12-05.** The sky takeover, biome style registry, cloud reshading,
> volumetric fog and the Underworld hell dome are all live and have been verified on
> screen (live pass finished 2026-12-04). The settings panel keybind is **`F6`**.
> Project-wide rules and the module map live in [HANDOFF.md](HANDOFF.md).

## Status

| item | state |
|---|---|
| spline engine, 11 channels, JSON presets | done |
| four-stage environment modifier stack | done |
| dome shader + the `SetBackColor` / dome-draw hooks | done |
| editor (keys, handles, insert / delete, zoom, HSB, preset cycler, `t` / `f(t)` readout bars) | done |
| participating-media fog and Tyndall shafts (opt-in; strength 0 = bit-identical) | done |
| biome style registry + editor, cloud reshading, Underworld hell dome | done |
| master switch (one boolean, three surfaces) | done — see below |
| RC cascade sharing the Rayleigh / Mie phase function, chromatic penumbra | done |
| editor localisation (tracks / modes / sliders by index, buttons and toggles by key) | done |
| sun-disc takeover | **skipped by decision** — vanilla draws the sprite; `SunDiskSize` only shapes the inner aureole and the eclipse diamond-ring corona |
| clock scrubbing writing `Main.time` | **rejected by decision** — preview only |
| compatibility (other mods' `CustomSky`, painted-cloud look, full-resolution dome cost) | accepted risk, not investigated |

## Where things live

| file | role |
|---|---|
| `Sky/SkySpline.cs` | periodic 24 h cubic Hermite tracks, 6 tangent modes, wrap segment, shape-preserving insert, wrap-aware drag |
| `Sky/SkyPreset.cs` | 11 channels, default preset, JSON DTO, self test (`SkyPresetIO`) |
| `Sky/SkyEnvironment.cs` | `RuntimeEnvironmentContext`, `SkyTime` (`Main.time` ↔ 24 h, sun / moon orbit), sampling + preview-hour override |
| `Sky/SkyEvaluator.cs` | 4-stage modifier stack → `ResolvedSkyState` (+ exposure calibration) |
| `Sky/SkyTakeover.cs` | ModSystem: settings (`SkySettings`), `SetBackColor` hook, dome draw hook, `SampleSolar` for the GI chain |
| `Sky/BiomeStyleRegistry.cs` / `Sky/BiomeStyleEditor.cs` | per-biome tint / sun / fog profiles (14 biomes incl. Blood Moon and Eclipse), persisted in `biome_styles.json` |
| `Sky/CloudReshader.cs` | directional reshade of vanilla's cloud textures |
| `Sky/FogDynamics.cs` | humidity / aerosol baselines and the weather lag that drive the fog density |
| `Sky/SkySplineWindow.cs` | editor window (opened from the F6 panel header `[Sky]` button) |
| `UiViewport.cs` | the single definition of UI space (see its header for the vanilla evidence) |
| `Shaders/SkyDome.hlsl` | Rayleigh / Mie gradient + HG aureole (cs_5_0) |
| `Shaders/CloudBake.hlsl`, `Shaders/CloudReshade.hlsl` | cloud reshading |
| `Shaders/FogVolume.hlsl`, `Shaders/FogComposite.hlsl` | volumetric fog and Tyndall shafts, and the screen composite that applies them |
| `RadianceGpu/RadianceRenderer.Sky.cs`, `RadianceRenderer.Clouds.cs` | dome / cloud dispatch + PNG dump + Relight fog inputs |
| `tools/skytest/` | offline harness for the spline maths (README there) |

User files, all under `ModConfigs/RadianceCascadesTML_SkyPresets/`: `sky_user.json` and one
`<preset>.json` per saved preset, `sky_settings.json`, `biome_styles.json`. Delete a file to
get its defaults back. All of them are written through `AtomicFile`.

## Verified

* `dotnet build -c Release` → 0 errors; every `.hlsl` is compiled by fxc, so shader
  syntax / DXBC is real.
* `tools/skytest` → ALL TESTS PASS without the game (see its README for what the ten
  checks do, and for the two that use pinned early-calibration constants).
* In game: `[sky] sky self-test: PASS`, `compute PSO ok: SkyDome.hlsl`, and a 9000-frame
  session with no `[sky]` warning and unchanged frame time.
* Both `SkyTakeover` and `CloudReshader` have `OnDeviceReset()`; `LightingSystem` calls
  them whenever FNA recreates the device.

## Design decisions (and why)

1. **No sun-disc takeover.** Vanilla builds the disc colour as
   `new Color(255f*num13, sunColor.G*num13, sunColor.B*num13, 255f*num13)` — the red channel
   is hardcoded 255, so `sunColor` cannot hide it; replacing the disc means skipping
   `On_Main.DrawSunAndMoon`, losing the moon, moon phases and the main-menu sun drag.
   **Consequence:** the `Sun Disk Size` channel is inert as a disc control. The dome's disc
   term is gated on `AmbientAndDisk.w` (`f[23]`), which is always 0; `ResolvedSkyState.SunDiskSize`
   shapes only the inner circumsolar aureole and the eclipse corona. Keep the channel for
   JSON compatibility.
2. **Preset numbers are calibrated, not used raw.** `RadianceScale`, `AmbientScale` and
   `AmbientGamma` scale the preset's irradiance and ambient floor onto the levels the world
   was lit with before the takeover existed. Without them, enabling the sky would also make
   the world several times brighter. The shipped values are the ones in `SkyTakeover.cs`.
3. **`ColorOfTheSkies` is a hue transfer**, not an absolute colour: vanilla's luminance is
   preserved exactly and only the chromaticity is rotated. That value also encodes the
   authored day/night + cloud + biome brightness every background texture was painted for.
4. **Time scrubbing previews; it does not write `Main.time`.** `SkySettings.PreviewHours`
   affects the sky evaluation only and is never persisted.
5. **No 2D air extinction inside Merge.** It would change GI propagation independently of
   the fog toggle; fog stays a composite-time effect.
6. **`UiViewport`**: UI space is `Main.screenWidth/Height` as-is (`SetZoom_UI` already
   divided by `UIScale`, and `SetZoom_Scaled` scales the mouse *and* the screen size
   together). Only scissor rects multiply by `UIScale`.

## Master switch (one boolean, three surfaces)

`SkySettings.Enabled` is the whole system's on/off, and it is deliberately **not** duplicated:
three surfaces drive the same boolean.

| surface | how |
|---|---|
| F6 panel → **Visual** tab → **Sky, Fog & Tyndall** section → **Sky takeover** row (`ConfigIdx.SkyRow`, a basic row) | the row is a live *mirror*: `SyncSkyRow()` copies the truth in at the top of every input frame; `ApplySkyRow()` writes through only on an explicit click on that row. Presets and right-click resets copy `Defaults[]` wholesale, so they must not silently re-enable the sky — the next frame's sync puts the real value back. |
| F6 panel header → **`[Sky]`** button | green / red LED shows the state without opening a tab; the tooltip spells it out when off |
| sky window → **`[x] Takeover`** | same `SkyTakeover.SetMasterEnabled`, so both paths log and persist identically |

Off means, from the very next frame:

* `SkyTakeover.Active == false` → the `SetBackColor` hook returns before evaluating, so
  `ColorOfTheSkies`, `sunColor` and `moonColor` are vanilla's, untouched;
* no dome (`TryDrawDome` already gates on `Active`);
* `SampleSolar` returns the pre-takeover `Weather.ComputeSolarState` table, so the GI chain
  keeps exactly the light levels it had before the feature existed (the "0 change" gate);
* Relight fog is **not** gated on `Active`: volumetric fog and Tyndall are unified across
  takeover ON and OFF and driven by their own settings (`SkySettings.FogEnabled`, `FogAuto` /
  `FogStrength`) plus the `FogFinalScale` master multiplier. They only require a valid fog
  volume (`FogCompositeActive` in `RadianceRenderer.Sky.cs`).

Nothing is discarded: preset, curves, sliders and `sky_settings.json` all stay, so flipping it
back on is instant and lossless. The switch writes its file immediately rather than riding the
curve autosave.

## Tuning

`SkySettings` are live sliders in the editor. The defaults below are the shipped values;
the authority column says which way to turn the knob when the picture looks wrong.

| knob | default | what it controls | if it looks wrong |
|---|---|---|---|
| `Sky authority` | 0.52 | how much of vanilla's painted sky the dome replaces at sea level (uniform weight; the vertical gradient is in the colour) | too "flat / analytic" → lower; vanilla clouds invisible → lower; tint weak → raise |
| `Dome strength` | 0.96 | master multiplier on the dome (replacement *and* the added halo) | 0 = feature off |
| `Aureole gain` | 0.35 | brightness of the Mie halo around the sun / moon sprite | too much glare at noon → lower; dusk halo invisible → raise |
| `Hue authority` | 0.60 | how far `ColorOfTheSkies` is rotated towards the physical chromaticity | clouds / parallax lose their art → lower |
| `Radiance scale` | 1.40 | RC exposure of the sun irradiance | see the regression gate below |
| `Ambient scale` / `Ambient gamma` | 0.30 / 0.75 | level and curve of the ambient floor | night too bright or too black → these |

Fog (independent of the takeover; only needs a valid fog volume): `Fog strength` 0.55, `Fog density` 1.0, `Fog knee` 0.20,
`Fog depth` 1.0, Tyndall scale 1.0. `Fog strength` = 0 must change nothing: the shader returns
its input and the whole block is gated on `R_FogStrength > 0.0001`.

### Regression gate (what must not change)

1. With the takeover **off** (the **Sky takeover** row, or `[x] Takeover` in the editor): the
   sky must look byte-for-byte like before the feature. `SampleSolar` falls back to
   `Weather.ComputeSolarState`, `OverrideBackground` returns vanilla, and the dome is not drawn.
   Volumetric fog / Tyndall is **not** part of this gate: it is unified across takeover ON and
   OFF and keeps running from its own fog settings (see above).
2. With `[x] Takeover` **on**: the GI **brightness** must not jump — only the sky's colour and
   the sun halo. If the terrain gets brighter / darker when toggling, the calibration
   (`RadianceScale` / `AmbientScale` / `AmbientGamma`) is off.
3. The sun and the moon rise on the **left** and set on the right (`SkyTime.OrbitAngle` runs
   from `PI + 0.04` down to `-0.04` over the day / night progress).

### How to look at it without waiting for the clock

* Editor → **Preview hour** slider. 5.2 dawn, 12 noon, 18.8 sunset, 0 midnight.
* Editor → `[x] Dome dumps` writes `skydome_<hour>h.png` (dome texture only, with the state
  that produced it logged) into the presets folder — check the fxc packing and the daytime
  gradient there first, it is the cheapest signal.
* The F6 panel's `Relight view` shows the GI light field on its own (view 1), which is where a
  wrong sky colour shows up before it reaches the composite.

### Things worth an eye after touching the evaluator

1. Noon open sky: horizon warmer than zenith; sun halo visible; parallax mountains and clouds
   share the tint; **no** double-darkening band where the parallax layer meets the sky.
2. Sunset: the vanilla sun sprite takes the warm tint (`sunColor`), the halo blooms.
3. Under a roof / in a cave mouth: penumbra still soft, nothing pops when the dome's depth
   fade below the surface kicks in.
4. Space (`Main.atmo → 0`): sky goes black, stars visible, halo still there.
5. Rain: sky desaturates, halo widens, night stays dark.
6. Editor visual: the two readout bars under the canvas — `t` is the domain (hours 0..24,
   majors at 0 / 6 / 12 / 18, dawn / dusk marks) and `f(t)` is the image of the selected
   track (colour ramp for a colour track, filled curve for a scalar track). Both share the
   canvas x scale, both carry the playhead, and dragging a key must move them live.

## Implementation notes

The RC cascade (`Shaders/RcCascade.hlsl`) and the deferred composite (`Shaders/Relight.hlsl`)
share the resolved sky's chromatic Zenith / Horizon / Ambient channels and the Rayleigh / Mie
phase parameters when `SkyTakeover.Active` is true, falling back to the legacy monochrome
polynomials when off:

1. **`GiFrame` carries four sky blocks** (`RadianceGpu/CbStructs.cs` ↔ `Shaders/Common.hlsli`;
   the whole buffer is 25 × `float4`):
   * `G_SkyAndMisc.w`: `1.0` when `SunSkyLight && SkyTakeoverActive`, else `0.0`.
   * `G_SkyZenith`: `(zenith.rgb, betaR)`  ·  `G_SkyHorizon`: `(horizon.rgb, betaM)`  ·
     `G_SkyAmbientAniso`: `(ambient.rgb, g)`
2. **`EvaluateSkyPhaseRadiance` in `RcCascade.hlsl`:**
   * Diffuse sky dome: an elevation-dependent Rayleigh gradient between horizon and zenith,
     blended with the ground ambient for downward rays and a circumsolar Mie blush, normalised
     so its hemisphere mean luminance matches `sunColor`.
   * Directional beam: a 2D Henyey-Greenstein kernel (Poisson form, unit circular mean for
     every `g < 1`) blended with a Rayleigh dipole, driven by `betaM` and `g`.
3. **Chromatic open-sky reference and coloured penumbra** (`SpikeGpu`, `Relight.hlsl`):
   the hemisphere-blended open-sky RGB feeds `RelightSunR/G/B`; in the sky branch of Relight
   the penumbra stays white in unoccluded open sky and takes the dome's chromaticity only
   under overhangs and roofs.
4. **`SkyDome.hlsl`:** `SunDiskSize` scales the circumsolar core and the eclipse moon
   occultation / diamond-ring corona.

Colour tracks are serialised with 13 floats per key (DTO `V = 2`) so custom `FreeSmooth` /
`Broken` tangents survive a round trip; `V = 1` files still load. When a colour track's three
channels end up with different key counts, the exporter holds the shorter channels at their
last key instead of failing the save.

# Accepted risks (not investigated by decision)

1. Other mods' `CustomSky` (`SkyManager`) draw after our dome; their sky may cover it.
2. Vanilla's painted clouds live in the sky texture, so part of them is replaced at the
   default authority.
3. `DomeResScale` ships at 0.5 (half-resolution dome), which is known to be free; a
   full-resolution dome has never been measured.
