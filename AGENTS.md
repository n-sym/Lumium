# AGENTS.md — Lumium (RadianceCascadesTML)

面向 AI Agent 与核心开发者的工程约束、调试约定与踩坑实录。
架构细则与当前模块地图见 [HANDOFF.md](HANDOFF.md)，天空与大气子系统见 [SKY_HANDOFF.md](SKY_HANDOFF.md)。

## 不能妥协的规则

1. **覆盖率只来自伴随缓冲，不许回落到原版 RT 的 alpha。** 早期用它兜底，结果原版 RT 在“世界重画帧”上偶发为空，合并 G-Buffer 一次丢掉约 40% 覆盖率、画面变暗——一整类闪烁来自一个冗余输入。
2. **恒定缓冲字段一律用 `float` 声明。** C# 侧是逐字节拷贝的，`int4` 字段会读到浮点位模式（`3 → 0x40400000 → 1078525952`），`clamp` 会把每次取样钉到纹理边缘。这类错误没有任何 API 报错，只表现为整列常数色带。C# 与 HLSL 两侧结构必须逐字段对齐，唯一来源是 `RadianceGpu/CbStructs.cs` ↔ `Shaders/Common.hlsli`。
3. **`Map(WriteDiscard)` 下没写到的字节是未定义，不是零。** 字节数必须 ≥ 着色器结构体的打包大小；`WriteCb` 对此有断言。
4. **每个 Pass 的取样偏移必须按“该层被光栅化时”的锚点定位**，不能用合并时的实时锚点，否则静态画面会每帧滑动几个像素。锚点按捕获 pass 冻结。
5. **dump 必须拍到真正的合成帧。** 合成 Pass 在 debug view 模式下写的是中间缓冲，覆盖率视图看起来像渲染爆炸；dump 期间 `R_Dbg` 钉到 `0` 且状态写入 `passes/_composite_view.txt` 供校验器断言。
6. **用户可编辑的 JSON 一律经 `AtomicFile` 落盘。** 先写同目录 `.tmp` 再改名，崩溃或断电不会截断上一份好文件；加载失败时先改名为 `.corrupt-<时间戳>`，挪不动则本会话禁止保存。禁止再出现 `File.WriteAllText` 直写配置。
7. **`Mod.Unload` 跑在 tML 的 loading 线程上，主线程还在渲染。** 钩子的 `Dispose()`、GPU 对象、固定句柄和原生内存都必须先清掉静态引用，再排进 `Main.QueueMainThreadAction` 释放。
8. **诊断 / 管线代码不许静默 `catch { }`。** 能抛就抛；交互路径的失败直接告警；每帧都可能触发的失败用 `Logx.WarnThrottled(key, msg)`（每个 key 10 秒一条）。
9. **配置行的编号只存在于 `ConfigIdx.cs`。** 面板不显示行号，文档和日志一律写行的名字（如“`Tile strip scroll` 行”），不写“第 N 行”。

## 单程序集约束

tModLoader 加载器用 `MetadataLoadContext` 扫描 mod 程序集和全部 `dllReferences`，无法加载 SharpGen 生成的显式布局 union。因此整个 mod 必须保持**单程序集**：

- 所有 GPU 代码在 `RadianceGpu/`（namespace `RadianceCascadesTML.Gpu`），Vortice 引用与使用它的代码编译在一起，主程序集通过 `HostContext` / `SpikeGpu` facade 调用。
- 分层而非分程序集：渲染器只消费已填好的资源和 cbuffer，不读 `Main.*`、`DrawCaptureSystem` 或 `TileVertexCapture`。

## 构建、着色器与本地化

- 改动 `Shaders/*.hlsl` 或 `Common.hlsli` 后**必须重新编译并连同 `Shaders/compiled/*.cso` 一起提交**。`fxc` 找不到时构建默认失败（`RequireFxc`），除非显式传 `-p:AllowPrebuiltShaders=true`。
- 打包 `.tmod` 前先退出 tModLoader（否则报 `TML003`）。仅验证 C# 编译：`dotnet msbuild -t:Compile -p:Configuration=Debug`。
- 默认构建使用 `IncludeDevTools=false` 排除测试脚手架（`AutoTest` / `LightStressTest` / `ShowcaseTour` / `LightingEngineProbe`）；跑自动化测试前需用 `-p:IncludeDevTools=true` 编译。
- 所有界面文字走 `Loc.Tr(key, "English fallback")`，`en-US` 与 `zh-Hans` 的格式化占位符必须完全一致；天色编辑器轨道/模式/滑块按下标取词（`UI.Sky.Tracks.0..10`、`Modes.0..5`、`Sliders.0..13`），不可翻译预设 JSON 的轨道 `Name` 键。

### 校验与自动化验收命令

```powershell
python tools/l10n_check.py                         # 本地化键与占位符校验
cd tools/skytest && dotnet run -c Release          # 天色样条数学离线测试
pwsh -File tools/autotest.ps1                      # 需先以 -p:IncludeDevTools=true 构建
python tools/verify_dumps.py                       # 0 通过 / 1 失败 / 2 样本无效
pwsh -File tools/stress_test.ps1                   # 动态光源梯度压测
pwsh -File tools/bench_path.ps1 -Path <slot> [-AB] # 固定路径无头回放与 A/B 采样
```

`autotest.ps1` 会检查是否已有 `dotnet tModLoader.dll` 进程在跑，存在则直接报错，避免双实例争抢 GPU。`GpuAutoConfig.HasAnyTestEnvVar()` 覆盖的测试环境变量一旦被设置，会自动关闭 `quality.json` 读写，防止实验值污染用户配置。

## 踩坑实录（每条都付出过一次启动的时间）

1. **为什么是 D3D11 only**：D3D11 打不开 D3D12 建的共享资源（`OpenSharedResource1` → `E_INVALIDARG`），跨 API 共享需要 `MISC_SHARED_NTHANDLE` 与 `MISC_SHARED` 组合、返回 Win32 HANDLE 而非 COM 指针，而 D3D12 又拒收 `fxc` 的 SM5.0 DXBC compute PSO。留在 FNA 自己的设备上，进和出都退化成普通 `CopyResource`，没有共享句柄、没有跨 API fence。
2. **FNA 内部指针入口**：`GraphicsDevice.GLDevice` 即 `FNA3D_Device*`；`Texture.texture` 是反射注入 / 取原生 D3D11 资源的入口（见 `Fna3dInterop.cs`）。
3. **从 `Draw` 参数复原四边形会丢掉旋转**：表现为树冠在 G-Buffer 里站着不动而 albedo 在摆动。原版把 origin / scale / rotation / flip 全都烘进了顶点，唯一忠实的来源是批处理器自己的顶点数组。
4. **两个批处理器的 flush 语义相反**：
   - `TileBatch.FlushRemainingBatch` 必须**在原方法之后**读——它负责把最后一段待定 run 登记进 `BatchDraws`，在那之前纹理列表是残的。
   - `SpriteBatch.FlushBatch` 必须**在原方法之前**读——它会把自己真正用到的顶点生成出来，并把 `numSprites` 归零。
5. **一个批处理器有两种 flush 形态**：`SpriteSortMode.Deferred` 把精灵攒在 `vertexInfo[]` / `textureInfo[]` 里直到 `FlushBatch`；`Immediate` 则在每次 `Draw` 时立即生成精灵并走 `DrawPrimitives`，`FlushBatch` 时 `numSprites` 为 0。`PostDrawTiles` 用前者画世界，用后者画帽子架 / 展示人偶，两条路径都要挂钩。
6. **`SpriteBatch+VertexPositionColorTexture4` 是私有嵌套结构**：只能按内存布局读。`Marshal.OffsetOf` 实测 96 字节 / sprite、24 字节 / 顶点，`x/y` 在 `+0/+4`、`uv` 在 `+16/+20`，与 `UpdateVertexBuffer` 中 `count * 96` 的上传量自洽。反射按名字猜字段会静默拿到 0。
7. **批处理器交出的四角顺序是 `TL, TR, BL, BR`（“Z”序而非环序）**：按扇形 `(0,1,2)+(0,2,3)` 三角化会得到 `(TL,TR,BL)` 与 `(TL,BL,BR)`，**每个 sprite 的右下三角永远不会被填充**——全屏约 30% 无覆盖、边界呈 45° 斜线、且没有任何多画的像素（“无 false positive”极易误导排查方向）。正确拆法是跨 `TR/BR` 边：`(TL,TR,BR) + (TL,BR,BL)`。
8. **像素着色器不会自动拿到顶点着色器的 cbuffer**：只调 `VSSetConstantBuffer` 时，PS 中 cbuffer 字段一律读 0 且无任何 API 报错，表现为“诊断开关改了完全没生效”。
9. **Vortice 的 `CSSet*(start, 0, 空数组)` 是 no-op**：槽位会保留上一次的资源。清 compute 槽位只能传包含 `null` 元素的数组（`count > 0`）或使用 `CSUnset*`。FNA 在运行过程中从不清 compute 阶段，漏解绑的 CB / sampler 会把其引用的一切资源钉到进程结束。
