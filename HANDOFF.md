# RadianceCascadesTML — 交接文档

> 本文件只记录**已被确认的做法**、**已实测的事实**、**仍然有效的约束**和**当前待办**。
> 过期的计划、审查报告和事故叙事不在这里堆积——它们在 git 历史里（见文末「已归档的文档」）。
> 面向用户的说明在 [README.md](README.md)，天空系统在 [SKY_HANDOFF.md](SKY_HANDOFF.md)。

## 1. 目标与硬约束

在 tModLoader（Terraria 1.4.4 / FNA3D D3D11）里用 **Radiance Cascades 全局光照**替换原版光照：

- 保留原版 tile 美术（不改画法、不改玩法语义）；
- 光照必须是"延迟渲染"：几何 / 材质来自**原版真实绘制的结果**，不是自己重建；
- 最终合成写回原版 RT，UI / 光标不受影响。

由此定下、不再讨论的决定：

- **天际线是一个常数**（地表高度，`skyLineGridY` / `R_SkyLine`），不是逐列函数。
- **数据来源只有一个**：原版的真实绘制。覆盖率来自我们自己的伴随 G-Buffer，
  **不是**原版层 RT 的 alpha（规则来历见 AGENTS.md「不能妥协的规则」1）。
- 早期"扫 tile / 自建几何"的整条路线已删除并被否决（`TileFeed`、`WorldGrid`、
  `WorldDataTex`、`EmitterTex`、`VanillaLight`、`SkyProfileTex`），不要重走。
- "像素级等价"的验收对象是**覆盖率**：我们每层 G-Buffer 的覆盖要与原版对应层的覆盖对得上，
  由 `tools/verify_dumps.py` 机械检查，不需要人工判断。

## 2. 模块地图

| 层 | 文件 | 职责 |
|---|---|---|
| 入口 / 生命周期 | `RadianceCascadesTML.cs`、`RadiancePlayer.cs`、`LightingSystem.cs` | `Mod.Load/Unload`、全部 `On_*` 钩子、每帧编排 |
| 调度与补丁 | `ManagedRtDispatcher.cs`、`PatchScope.cs`（含 `RtScroll`）、`DirtyTiles.cs`、`TileDrawFastPath.cs`、`VanillaLightStripper.cs`、`VanillaLightThrottle.cs`、`UpdateTimer.cs`、`LightingEngineProbe.cs` | 世界层何时重画、条带修复、把原版光查询强制为白 |
| 捕获 | `DrawCaptureSystem.cs`、`TileVertexCapture.cs`、`TileEmitMaskCache.cs`、`PbrMaterialRegistry.cs`、`DynamicLightCapture.cs`、`Fna3dInterop.cs` | pass 边界、顶点流、材质语义、动态光、FNA3D 互操作 |
| GPU | `RadianceGpu/`（`HostContext`、`SpikeGpu`、`RadianceRenderer.*`、`GiConfig`、`LayerGbuffer`、`GpuTex`、`GpuProbe`、`CbStructs`、`D3DStateScope`、`PngDump`、`SolarWind.cs`）+ `Shaders/` | D3D11 宿主与整条 compute 链 |
| 天空 | `Sky/` + `Shaders/{SkyDome,CloudBake,CloudReshade,FogVolume,FogComposite}.hlsl` + `RadianceGpu/RadianceRenderer.{Sky,Clouds}.cs` | 见 SKY_HANDOFF |
| 配置 / UI | `ConfigIdx.cs`、`ConfigPresets.cs`、`QualityPanel.cs`、`GpuAutoConfig.cs`、`Ui/`、`UiViewport.cs`、`Loc.cs`、`AtomicFile.cs` | 面板、预设、GPU 分级、本地化、配置落盘 |
| 诊断 / 自动化 | `RcProfiler.cs`、`RcDiag.cs`、`RcLog.cs`、`AutoTest.cs`、`PathBench.cs`、`Ui/PathBenchWindow.cs`、`LightStressTest.cs`、`ShowcaseTour.cs`、`tools/` | 遥测、诊断环、路径基准、验收脚本 |

### 跨模块契约（改这些会同时打断多个模块）

| 契约 | 位置 | 内容 |
|---|---|---|
| 配置编号 | `ConfigIdx.cs` | 74 个 `const int`，`Count` 必须等于 `QualityPanel.Rows.Length`。**唯一允许出现行编号的地方**；其它代码用名字 |
| 层编号 | `DrawCaptureSystem.CaptureLayer` / `LayerGbuffer` | `CaptureLayer` 1..6，GPU 索引 = 值 − 1（Wall 0 … Entity 5） |
| G-Buffer 通道 | `Shaders/GbufferContract.hlsli` | `TileG0`：r 覆盖率、g matId、b 位域（hasWall / gbLayer / fullbright / shape）、a 自发光。层枚举必须与 `PbrMaterialRegistry.SurfaceLayer` 一致 |
| 合并画家序 | `Shaders/BuildGiGbuffer.hlsl` | `Wall → Tile2 → Dynamic → Tile → Water`，换序 = 半砖 / 斜坡 / 平台边缘全错 |
| 材质语义 | `PbrMaterialRegistry.MatId` | 0..43（43 = `Unknown` 兜底）。`materials.json` 按**名字**存，所以可以重编号 |
| cbuffer ABI | `RadianceGpu/CbStructs.cs` ↔ `Shaders/Common.hlsli` | 逐字段 1:1。`GiFrame` 是 25 × `float4`；`Relight` 是 60 个连续裸 `float`（57 live + 3 pad = 240 B） |
| 恒等变换复原 | `DrawCaptureSystem.DynamicBase/DynamicScale` | `screenPx = (p − val4)·zoom + 1/256`，Dynamic 层与合成贴回共用同一式 |
| 天空总开关 | `Sky/SkyTakeover.cs` 的 `SkySettings.Enabled` | 一个布尔、三个界面（面板行 / 面板头灯 / 编辑器开关） |

依赖红线：

1. **渲染器不许读游戏状态。** `RadianceRenderer` 只吃已经填好的资源和 cbuffer；它一旦开始读
   `Main.*`、`DrawCaptureSystem` 或 `TileVertexCapture`，就没法离线推理，也没法单独测。
2. **捕获层不许自己发起 dispatch。** 捕获只产数据，"什么时候画"的决定全在钩子层。
3. **GPU 层必须是纯 D3D11、同设备同 immediate context。** 进和出才能退化成一次 `CopyResource`。
4. **所有界面文字走 `Loc.Tr(key, fallback)`。** 带参数的句子两种语言占位符必须一致。
5. **钩子必须可逆。** `Unload` 能按装的反序拆干净，且释放排队到主线程（见 §4）。

## 3. 已实测的事实（不要再重新试错）

### 3.1 原版渲染路径

- 瓦片渲染器：`Terraria.GameContent.Drawing.TileDrawing`（`Main.TilesRenderer`），
  `Main.DrawTiles()` → `TilesRenderer.Draw()`，逐瓦片 `Main.spriteBatch.Draw(...)`。
- `Terraria.Graphics.TileBatch` 用在三处：**墙**、**液体**、**视差背景**。只有前两者在被
  捕获的 pass 里；背景那批发生在任何建界之外，不会进 G-buffer。
- 同一批瓦片会被**重复绘制到多个目标**（tileTarget / 屏幕 / water 等），坐标带不同原点。
  过滤方式不是"当前绑定的渲染目标身份"，而是**原版自己的 pass 边界**：
  `On_Main.RenderTiles / RenderTiles2 / RenderWalls / RenderWater` 与 `PostDrawTiles`
  各包一层，采集只在这段窗口内生效。
- 反编译核对过（tModLoader 自带程序集）：`Main.RenderTiles()` 与 `Main.RenderWalls()` 都在
  **方法体内**、绑定目标之后调用 `GraphicsDevice.Clear(Color.Transparent)`，`RenderTiles()`
  还会先调 `RenderBlack()`。条带修复的清屏保险就建立在这个事实上。
- 原版在每次 `RenderBackground()` 之后**无条件**覆写 `Main.sceneBackgroundPos`，而
  `RenderBackground()` 同时渲染 `backWaterTarget` 与 `backgroundTarget`。所以只有在托管
  pass 本帧真的渲染过背景时，才允许拦截原版的那次调用（`_bgRenderedThisFrame`）。

### 3.2 hook 机制

- tML 的 `On_*` HookGen **不覆盖** `TileBatch` 和 `SpriteBatch` 的私有成员（实测编译失败）。
  因此必须手写 `MonoMod.RuntimeDetour.Hook`，为 `(orig, self, args...)` 显式声明委托类型，
  用 `typeof(X).GetMethod(name, 精确参数类型[])` 定位重载。
- 几何采集点：`TileBatch.FlushRemainingBatch`（原方法**之后**读）、`SpriteBatch.FlushBatch`
  （原方法**之前**读）、`SpriteBatch.DrawPrimitives`（Immediate 模式）、
  `SpriteDrawBuffer.UploadAndBind`。
- 反射一律 `NonPublic|Public`，并且**按类型找字段**：反编译源码标的 `public` 在实装程序集里
  经常不是 public，而一次静默的 name miss 和"这条路根本不存在"无法区分。
- FNA 的 JIT 可以把 `GraphicsDevice.Clear(Color)` 内联进 `Main.RenderTiles`，内联的调用
  没有 call 指令可供 detour。三个 `Clear` 重载都要挂钩，兜底的是不会被内联的
  `(ClearOptions, Vector4, float, int)` 版——另外两个最终都调它。

### 3.3 原版光照规则（反编译 `Terraria.Graphics.Light` 得到）

```
LightDecayThroughAir    = 0.91
LightDecayThroughSolid  = 0.56
LightDecayThroughWater  = (0.88, 0.96, 1.015) * 0.91 = (0.8008, 0.8736, 0.9237)
LightDecayThroughHoney  = (0.75, 0.70, 0.60) * 0.91 = (0.6825, 0.6370, 0.5460)
硬地板: 每个分量 < 0.0185 → 0
```

吸收率换算：`absorption = -ln(T)`（空气 0.094 / 实心 0.580 / 水 ≈0.13 / 蜂蜜 ≈0.45）。
注意 mod 自己的材质表不照抄这些值（例如水的默认吸收率是 0.055 的彩色版本），
它们是用来对照原版行为的。

遮罩判定（`TileLightScanner.GetTileMask` + `LightIsBlocked`）：

```csharp
Solid  ⟺ tile.active() && Main.tileBlockLight[tile.Type] && tile.Slope == 0 && !tile.IsActuated
Water/Honey ⟺ liquid > 128 && !lava   // 其它全部 None
```

发光：`TileLightScanner.GetTileLight(x, y, out Vector3)`（逐格 RGB）。
`Main.tileBlockLight` 是逐 tile 写死的布尔表：云、玻璃、宝石玻璃、气泡都是 `false`（光完全穿过），
冰、树叶块、蜂蜜块是 `true`。

### 3.4 D3D11 / Vortice 坑（都实际踩过）

- 纹理要当渲染目标，创建时必须带 `BindFlags.RenderTarget`，否则 `CreateRenderTargetView` 失败。
- `CopyResource` 在尺寸或格式不一致时**静默失败**（no-op）。屏幕 pass 因此必须跑在 FNA
  目标自己的 DXGI 格式里，否则黑屏。
- 绑定**已释放的 SRV** 时 D3D11 静默忽略，槽位保留上一次的资源，会读到完全不相干的纹理
  （曾把光场当成覆盖率显示）。传给 shader 的纹理必须由**宿主所有、生命周期稳定**。
- 同一 dispatch 里同一张纹理不能同时是 SRV 和 UAV（运行时会静默解绑 SRV）。
- 每个用到 `SampleLevel` 的 dispatch 都要显式绑 sampler（s0）。
- **Vortice 的 `CSSet*(start, 0, 空数组)` 是 no-op**，槽位保留上一次的资源。只有带 null
  元素的数组（count > 0）或 `CSUnset*` 才真正清槽位；FNA 在游戏过程中从不清 compute 阶段。
- 用 `float[]` 逐字节填的 cbuffer 里不能声明 `int` / `uint` / `bool` 字段，也不能插入
  `float2` / `float3`（fxc 不让向量跨寄存器，会留 4–8 字节的洞）。在中间插一个向量会让后面
  **每一个**字段平移，编译器零报错，画面表现为"所有光照参数同时轻微不对"。加字段只加在末尾，
  或整组用 `float4`。整数在着色器里用 `(int)v.x` 取。

### 3.5 tML 生命周期

- **`Mod.Unload` 跑在 tML 的 loading 线程上，主线程还在渲染。** 钩子的 `Dispose()`、GPU 对象、
  `RasterizerState`、固定句柄和原生内存都要先清掉静态引用，再排进 `Main.QueueMainThreadAction`。
  排队的闭包会让 tML 推迟释放 ALC；游戏退出时泵可能先停，那只是把释放留给进程结束。
- tML 重载 mod 用新的 ALC，静态状态不跨重载保留；但**同一会话内进出世界会保留**。世界级
  状态必须在 `OnWorldUnload` 复位——`ManagedRtDispatcher.OnWorldUnloaded()` 因此同时调用
  `MarkDirty()`，否则上一个世界的图层锚点会带进下一个世界的首帧合成。
- `QualityPanel` 的行表校验跑在静态构造函数里，那时**没有 `Mod` 实例**：只能用
  `Gpu.Log`（默认落到控制台），`Mod.Logger` 在 Release 下根本编不过。

## 4. 工程规则

1. **cbuffer 全 `float`**（来历：`int4` 字段读到浮点位模式，`clamp` 把取样钉到纹理边缘，
   表现为整列常数色带，没有任何 API 报错）。
2. **覆盖率只来自伴随缓冲。**
3. **用户可编辑的 JSON 一律经 `AtomicFile`**：`materials.json`、`quality.json`、
   `sky_settings.json`、`biome_styles.json` 与每个天空预设。写入是 `.tmp` + 改名；加载失败
   先把文件隔离成 `.corrupt-<时间戳>`，挪不动就本会话禁止保存（`QuarantineUnreadable`）。
   不许再出现 `File.WriteAllText` 直写配置。
4. **`Unload` 的释放排队到主线程，逐项隔离。** `LightingSystem.UnhookAndUninstall` 里每个
   子系统单独 `TearDown`，一个抛异常不会让后面的子系统留在已安装状态。
5. **每个 compute 入口在 `finally` 里解绑。** `RecordFrame` / `RecordMergeGbuffers` /
   `RecordRelight` / `RecordFogComposite` 的公开方法只是包一层
   `try { …Core() } finally { UnbindAfterPass(); }`；方法体中途抛异常时，绑着的 CB / sampler
   会把它们引用的一切钉到进程结束。
6. **诊断 / 管线代码不许静默 `catch { }`。** 能抛就抛；交互路径的失败直接告警；每帧都可能
   触发的失败用 `Logx.WarnThrottled(key, msg)`。卸载路径上的 `try { x.Dispose(); } catch { }`
   是例外：清理失败不该掩盖正在传播的原始异常。
7. **`.hlsl` 改了必须重新生成 `.cso` 并一起提交。** `.cso` 入库，是显式允许预编译着色器时
   打进包里的那份。csproj 找不到 fxc 时是硬错误（`RequireFxc`），只有显式传
   `-p:AllowPrebuiltShaders=true` 才退回带旧 `.cso` 的构建。
8. **dump 期间把 `R_Dbg` 钉到 0**，并把当时的视图写进 `passes/_composite_view.txt`，供
   `verify_dumps.py` 断言。
9. **文档和日志里写行的名字，不写编号。** 面板不显示行号，编号已经漂过不止一次。

## 5. 增量 RT 依赖的不变量

条带滚动与脏矩形修复（`ManagedRtDispatcher` / `PatchScope` / `RtScroll` / `DirtyTiles`）的
正确性建立在下面几条上。动它们之前先确认这些还成立。

- **层 RT 可以持久化，因为它是 albedo，不是"亮着的世界"。** `VanillaLightStripper` 打开时，
  物块绘制用到的每个光查询都返回白，`Main.DrawSurfaceBG` 的时刻染色也被剥掉。于是
  `tileTarget` 的一个像素只取决于三样东西：该处 tile 的外观、纹理、内容原点 `origin`。
  光照、时刻、飞过的弹幕 / NPC / 粒子都不碰它（它们在合成时才叠上去）。
- **相机移动不需要重画。** 合成时纹元 `t` 被放到世界位置 `origin + t`（`sceneTilePos`），
  所以滞后的锚点仍是像素精确的世界图像，直到可见窗口走出 RT 边缘。
- **唯一让纹元失效的是"tile 绘制会对它输出什么"发生了变化。** 这就是整个损伤模型。
- **水是例外**：`RenderWater` → `LiquidRenderer` 有自己的滚动缓存和跨帧状态，复现不了。
  水永远直通、整帧。

| 脏区类别 | 精确性 | 处理 |
|---|---|---|
| 世界编辑（`WorldGen.*Frame` 钩子） | 精确（按钩子，32×32 tile 的块级超集） | `DirtyTiles` 标脏，走整帧 |
| 相机重定锚 | 精确（离开 RT 的条带本来就没画过） | 条带修复 |
| 自动画（帧计数、风吹、mod 的 `AnimateTile`） | **没有精确模型** | 每 600 个逻辑刻一次错峰全量刷新兜底 |

- **执行器的四个旋钮**：`GraphicsDevice.Clear` 在 `PatchScope.Active` 期间被丢弃；换成开了
  scissor 的光栅化状态；`GetScreenDrawArea` 与墙层的范围被收窄到条带；画之前先用**不透明混合
  的四边形**擦除条带（不是 `Clear`，否则被移除的 tile 会留鬼影）。原版的方法体原样运行、
  在原位运行，这就是"条带 == 整帧对应区域"最便宜的证明。
- **不复制 `Main.RenderTiles` 的方法体，也不走"捕获后自己重放"。** 后者会把"像素一致"这个
  论断的最后一段挪进我们自己的管线（混合、sampler、`1/256` 的变换微调）。
- **只收窄 solid tile 与 wall 两层。** `RenderTiles2(solidLayer: false)` 进入时会清
  `TileDrawing._specialsCount` 与 `_specialTilesCount`，把范围收窄到条带会让条带外的树冠、
  吊灯、藤蔓、传送塔消失，所以 Tile2 永远整帧。墙层要等 `IL_WallDrawing.DrawWalls` 的范围
  钩子装成功才参与（`WallRangeHooked`，装不上就回落到整帧）。
- **滚动必须锁步。** 层 RT 前进而伴随 G-Buffer 留在原地，`MergedG0` 里会出现一道空遮挡的
  断崖，BlockLight 与 TemporalResolve 会被天光灌满。`ShiftCompanion` 拒绝时本次不修。
- **滚动的位精确性**：按整数纹元的相机步长平移内容，小数部分留在 `sceneTilePos −
  screenPosition` 里，不在像素里。
- 每次条带修复后校验 `ClearSuppressed` **在本次期间增加过**；没有增加说明 detour 被绕过
  （层已被整帧清空），执行器把自己禁用（`_broken`）并回落整帧。

失效模式（都发生过）：

- 层 RT 重建时还有修复在飞 → 必须全部变成整帧（`MarkAll`），否则合成出一条垃圾带。
- scissor 留到后面的 `Clear` / blit 上 → 每次 `Begin`/`End` 都要 `try/finally`。
- 离开 RT 边缘时条带擦不到旧像素 → 靠近世界边缘直接回落整帧。
- 相机锚点为 NaN（刚 `MarkDirty` / 重建）→ 让 `TryPatch` 拒绝，不要把 NaN 变成
  `int.MinValue` 再去取绝对值。

## 6. 诊断与验证设施

- **控制面板**：**`F6`**（`ToggleSettingsPanel`，可改键）。`GI enabled` 一行一键回退原版渲染；
  `Relight view` 切 `R_Dbg` 的各个诊断缓冲；`Diagnostics`（诊断与监控）页底部是实时遥测看板
  （`Reset` 清空统计窗口，`HUD` 开关屏幕浮窗），同页的 `Bench` 打开固定路径基准。
- **`RcProfiler`**：滚动帧间隔分位（`p50 / p90 / p99`），约 4 Hz 重算；`FrameTimeSummary()`
  进 `[stat]` 行；`BreakContinuity()` / `ResetStats()` 在进出世界与 A/B 前调用，否则暂停、
  切出、开地图的那几帧会污染分位数。
- **`RcDiag`**：16384 帧的零分配环，每帧在 `EndCpu(Cpu_TotalFrame)` 之后采样；键位
  `ExportDiagnostics` **默认未绑定**（不是 F8），或 `RCTML_DIAG=1` 在进世界 20 秒后自动导出。
  落盘 `radiance_rts/diag_<timestamp>.txt`。
- **`PathBench`**：60 Hz 逻辑刻录制玩家与相机轨迹，确定性回放（瞬移到起点 → 预热 → 清空
  统计 → 逐刻回放 → 导出）。无头模式 `RC_AUTOTEST=1` + `RC_BENCH_PATH=<slot>`
  （`RC_BENCH_AB=1` 做 Vanilla vs Incremental，`RC_BENCH_OUT=<dir>` 指定输出）。
  回放只在单人世界可用。
- **日志**：`[rc]` 生命周期 / 捕获统计，`[stat]` 每秒一行，`[patch]` 条带执行器，
  `[rc-bench]` 路径基准。`[rc] capture:` 末尾的 `vc` 段出现 `/SORTn` 必须当故障看。

工具（都在 `tools/`，README 有命令）：

| 工具 | 做什么 |
|---|---|
| `fetch-libs.ps1` | 按固定版本 + SHA-256 还原 `lib/` |
| `l10n_check.py` | 本地化键与占位符校验 |
| `autotest.ps1` → `verify_dumps.py` | 拉起游戏、等满 12 帧、落盘 dump，再校验覆盖率 IoU / 帧间差 / `relightDbg==0` |
| `stress_test.ps1` | 地狱动态光源数量梯度压测（16..1024） |
| `ab_march.ps1` | 同一确定性场景里对 RC march 开关做顺序 A/B |
| `ab_image_diff.py` / `ab_mean_luma.py` | 逐帧比较两组 dump；比较最终合成帧的平均亮度 |
| `bench_path.ps1` | 无头回放一条录好的路径，同时采样 CPU / GPU 频率 |
| `skytest/` | 天色样条数学的离线测试，不需要游戏 |

## 7. 已失败的路线（不要重走）

1. **自建解析几何**（用 3 位形状码近似斜坡 / 半砖）——对不上精灵，且格子级台阶明显。
2. **按纹理指针查材质表**（`TextureAssets.Tile[]`）——涂漆系统用的是 RenderTarget，查不到。
3. **按 `src == null` / 纹理尺寸过滤 RT 合成 draw**——挡不住 `src` 非空的 RT 重放。
4. **把 draw 位置转成世界坐标再画进屏幕空间 buffer**——坐标系错位，整批 quad 落到屏幕外。
5. **用 try/catch 包住整条 G-buffer 管线**——把"从未成功执行"伪装成"轻微异常"。
6. **左右摇摆地改消光 / 材质**（`hasExtinction`、`blockAmbient`、foliage opaque）——
   都没有证据支撑，只是掩盖了下游的真问题。
7. **为背景另加半影项**——Radiance Cascades 天然产生半影。第一版把已遮挡的值再乘一次
   阴影比（黑像素 5.7% → 37.2%），`pow(≈0)` 还放大噪声造成 10.8% 帧间跳变。
8. **拿原版层 RT 的 alpha 当覆盖率兜底**——见 README 规则 1。
9. **性能上的死路**：`cap = 2` 的步数消融（RC 时间减半，品质崩）；`prec` 4 → 2（射线数 −75%，
   画面明显块状）；优化 JFA 与 C# 捕获（天花板太低，瓶颈在 RC 级联本身）。
10. **三个程序集**（为了绕开 tML 加载器的限制）——换成单程序集 + 分层，见 README。

## 8. 验收口径

- **"死黑"不是缺陷。** 原版光照本来就会被多层 tile 吸收到 0，地下大片纯黑是正常的。
  通过条件是：**不得出现规则化、一眼就不像正常画面的图案**——整列常数带、方块状切割、
  周期性跳变、饱和二值掩膜。绝对黑像素比例本身不作为判据。
- **覆盖率是机械可验的**：每层与原版对应层的 IoU、静止相机的帧间差、`_composite_view.txt`
  里 `relightDbg==0`，三项都由 `verify_dumps.py` 检查。先确认它没有把"检查没跑起来"当 PASS。
- **性能对比只在固定预设的单轮 A/B 之间进行。** 相邻两档预设之间 RC 耗时能差一倍以上，
  采集窗口里换过档的 diag 没有可比性。云、天穹和 UI 不在 GI 的时间戳区间内，要单独计时。
- **0 变化门**：关掉天空接管 / GI 时，画面必须与原版一致；打开时地形亮度不能跳。
- **跨世界与重载**：进出世界、开关 GI、重载 mod 之后不应残留上一个世界的锚点、缓存或
  排队的诊断输出。

## 9. 当前状态与待办

- 仓库：`Documents/My Games/Terraria/tModLoader/ModSources/RadianceCascadesTML`，
  分支 `local`（没有远端）。显示名 **Lumium**，内部名 `RadianceCascadesTML`。
- 文档基准日：2026-12-05。本文件里的数量（行数、缓冲大小、文件清单）都以当天的代码为准，
  改了对应代码就同步改这里。

```bash
dotnet build RadianceCascadesTML.csproj -c Debug           # 必须关闭 tModLoader，否则 TML003
dotnet msbuild -t:Compile -p:Configuration=Release          # 只验编译；Debug 与 Release 都应通过
python tools/l10n_check.py                                  # en-US / zh-Hans 键与占位符
cd tools/skytest && dotnet run -c Release                   # 天色样条离线测试
pwsh -File tools/autotest.ps1; python tools/verify_dumps.py # 退出码 0 通过 / 1 失败 / 2 样本无效
```

已知未结事项（2026-12-05 核对过代码）：

1. `QualityPanel.AutoSolveHierarchy` 里边距的 clamp 上限是 64，而滑块最大是 48；
   级联数写回时没有 clamp（滑块范围 4..10）。行为上无害，是两处不一致。
2. csproj 找不到 fxc 时是硬错误（`RequireFxc`）；只有显式传
   `-p:AllowPrebuiltShaders=true` 才会退回带旧 `.cso` 的构建。
3. 开发脚手架（`AutoTest`、`PathBench`、`RC_*` 环境变量）无条件编进 `.tmod`；
   `#if DEBUG` 拦不住，因为发布包也是 Debug 配置。
4. `build.txt` 的 `version` 自首次提交起是 0.1，`author` 是模型名；
   `description.txt` 里中英混排的 `[English]` 标记 tML 不识别，会原样显示。
5. `TileEmitMaskCache` 首次用到某个 tile 类型时，会在渲染路径上同步回读整张 tile 图集
   （上限 4M 像素），造成一次性的卡顿；按类型缓存后不再重复。
6. `tools/skytest` 第 9、10 项用的标定常量是早期数值，已与 `SkySettings` 的默认值不同
   （见其 README）；它们验证的是数学复刻，不是出厂标定。
7. `RcCascade.hlsl` 的 c0 快路径把 `i` 而不是 `kkBase + i` 传给 `FetchParentProbeSingle`。
   当前等价（c0 每探针只有一个方向组），只有当 c0 变体被用在别的 shift 上才会出错。

性能优化候选（来自 2026-11-29 的实测基线，之后没有再核对；瓶颈当时是 RC 级联这一个 pass，
动之前先用逐级联的 GPU 时间戳确认它还是瓶颈）：

- **高层级联的 4 条子射线共享一次 march。** `effShift ≥ 4` 时 4 条射线整段落在同一个 GI
  纹素里，差别只在最后取哪个父方向；只 march 中心方向、步进量按角展宽保守化，估算 RC −50%。
  需要同场景 A/B + `verify_dumps.py`，再人眼看树冠、墙角、细柱。
- **`Cascade merge fix` 用 TileClamp 1x（Mode 4）代替 Bilinear 4x。** 两者目的相同
  （修硬件双线性跨 tile 泄漏），后者每个方向 4 次重投影 march，前者 1 次 march + 4 次读。
  需要比较接缝。
- **薄介质的解析光学深度。** 树叶 / 水 / 平台现在走逐步积分；在 JFA 里多算一层"介质到
  空气的距离"，march 进入介质时用一次 `exp()` 代替。风险中高（新 pass + 新编码）。
- **改设置时整域重建。** 只有 margin / precision 变、像素尺寸没变时，当时 14 张层 RT 也会
  全部重新分配，实测过 265 ms 的最坏帧；可以改成复用旧的。

## 附：已归档的文档

以下文件已从仓库删除。需要历史上下文时用 `git show <提交>:<路径>` 查看，不要把结论
直接当现状用——它们描述的代码大多已经不存在。

| 文件 | 是什么 | 最后所在提交 |
|---|---|---|
| `REVIEW.md` | 2026-11-29 的项目审查报告（基线 `90fda6b`） | `d91d048` |
| `CBUFFER_ABI_AUDIT.md` | 常量缓冲 ABI 审计 | `684d6fd` |
| `todo.md` | 天光 / 地狱光的实现规划 | `0f02692` |
| `VERTEX_STREAM_MIGRATION.md` | 顶点流迁移的作战计划（只入库过未完成的早期版本；完成后的版本一直是本地文件，要点见 README 踩坑 3–7） | `9b30264` |
| `docs/DirtyRectDesign.md` | 脏矩形渲染的设计稿（要点已并入本文 §5） | `fc94d27` |
| `docs/MATERIAL_COVERAGE_AUDIT.md` | 材质分类覆盖审计 | `fc94d27` |
| `docs/index.html` | 旧架构说明页（已由 `rt_pipeline_architecture.html` 取代） | `fc94d27` |
| `tools/arch_index.js` 等 | 旧架构图浏览器的生成链 | `6fe7698` |
