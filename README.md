# Lumium

> 为 Terraria（tModLoader）实现的基于 Direct3D 11 延迟渲染与 **Radiance Cascades** 全局光照模组（内部模组名：`RadianceCascadesTML`）。

Lumium 将原版泰拉瑞亚的逐格查表光照替换为运行在 GPU 上的实时全局光照与大气渲染管线。它在渲染阶段直接捕获游戏实际提交的地形、背景墙、液体与动态图元，重建为分层 G-Buffer，在 FNA 自身的 Direct3D 11 设备上通过 Compute Shader 求解级联辐射度、定向阴影与参与介质散射，最终合成回原版屏幕渲染目标。原版像素美术保持不变，只重构其上的光影与大气表现。

## 核心特性

- **真实几何遮蔽**：通过 MonoMod 钩子直接读取 `TileBatch` 与 `SpriteBatch` 的变换前顶点，逐像素光栅化为分层 G-Buffer；光线会在实体物块、斜坡、平台和树冠处准确遮挡，不再从墙角漏光。
- **Radiance Cascades 全局光照**：基于有向距离场（JFA / SDF）与级联辐射度求解漫反射光照与彩色反弹，火把、岩浆、晶莹宝石块、发光蘑菇及油漆物块会向周围表面自然溢色。
- **大气天穹与体积光**：支持带柔和半影的日月定向光照、Rayleigh/Mie 大气散射天穹、参与介质体积雾与丁达尔光束，并内置 24 小时天空/群系样条曲线编辑器（也可一键关闭天色接管，仅保留 GI）。
- **语义 PBR 材质系统**：内置 43 类语义材质（`MatId 0..42`），驱动吸光率、粗糙度、高光与自发光权重；所有属性均可在游戏内实时吸色编辑并持久化。
- **增量 RT 与自动性能分级**：支持世界渲染目标的条带滚动与增量局部更新；启动时自动评估显卡性能并匹配 GI 精度，内置 3 套视觉风格预设（Natural / Vibrant / Plain）、4 档性能预设（Quality / Balanced / Speed / Ultra Speed）以及实时帧时间遥测与固定路径 A/B 基准工具。

## 运行要求与使用

- **系统与硬件**：仅支持 **Windows**，需要支持 Compute Shader（`cs_5_0`）的 **Direct3D 11** 硬件显卡。非 Windows 平台加载时会直接报错中止；检测到软件渲染器（WARP）时会自动禁用 GI。
- **游戏版本**：tModLoader Stable（`net8.0`）。
- **联机模式**：纯客户端模组（`side = Client`），多人联机时服务端与其他未安装该模组的玩家均不受影响。

### 游戏内操作

- **`F6`**（可在「设置 → 控制」修改）：打开 / 关闭控制面板。面板内的 **`GI enabled`** 开关可随时一键回退原版光照，无需重启。
- **导出诊断数据**：默认未绑定快捷键，排查卡顿或反馈问题时可在「设置 → 控制」中自行绑定。
- **配置文件路径**：
  - 画质与性能配置：`Documents/My Games/Terraria/tModLoader/ModConfigs/RadianceCascadesTML/quality.json`
  - 天空与群系预设：`Documents/My Games/Terraria/tModLoader/ModConfigs/RadianceCascadesTML_SkyPresets/`
  - 语义材质覆写：`Documents/My Games/Terraria/tModLoader/RadianceCascades/materials.json`

## 渲染管线概览

```text
Vanilla Draw Hooks (TileBatch / SpriteBatch pre-transform vertices)
  └─> Layered RGBA8 G-Buffers: Wall / Tile2 / Tile / Water / Dynamic / Entity
        │  (Incremental RT scroll & dirty-rect updates via ManagedRtDispatcher)
        ▼
BuildGiGbuffer.hlsl (Painter's order merge → MergedG0 + MergedAlbedo)
        ▼
GI & Atmosphere Passes (D3D11 Compute, cs_5_0)
  ├─> JFA → SDF → RcCascade → TemporalResolve → ScatterMip / Bloom
  ├─> BlockLight → CornerLight
  └─> SkyDome / CloudReshade / FogVolume
        ▼
Relight.hlsl (Full-screen composite → CopyResource back to FNA render target)
```

完整的渲染目标与数据流架构图见 [docs/rt_pipeline_architecture.svg](docs/rt_pipeline_architecture.svg)（交互式 HTML 版本见 [docs/rt_pipeline_architecture.html](docs/rt_pipeline_architecture.html)）。

## 从源码构建

由于 `.csproj` 引用了 tModLoader 生成的 `..\tModLoader.targets`，仓库必须克隆到 tModLoader 的 `ModSources` 目录下，且目录名保持为 `RadianceCascadesTML`：

```powershell
cd "$HOME\Documents\My Games\Terraria\tModLoader\ModSources"
git clone https://github.com/n-sym/Lumium.git RadianceCascadesTML
cd RadianceCascadesTML
```

### 1. 拉取原生 D3D11 绑定依赖

`lib/` 不提交至仓库，首次构建前运行脚本从 NuGet 拉取固定版本并校验 SHA-256（Vortice.Direct3D11 / DXGI / DirectX / Mathematics 与 SharpGen.Runtime）：

```powershell
pwsh -File tools/fetch-libs.ps1
# 如需国内镜像源：
# pwsh -File tools/fetch-libs.ps1 -Source https://nuget.cdn.azure.cn/v3-flatcontainer
```

### 2. 编译与打包

构建前请先关闭正在运行的 tModLoader（否则 `.tmod` 文件会被占用）：

```powershell
dotnet build RadianceCascadesTML.csproj -c Debug
```

常用构建选项：

- **着色器编译**：修改 `Shaders/*.hlsl` 时，构建目标会自动调用 `fxc` 重新编译至 `Shaders/compiled/*.cso`（预编译 `.cso` 随仓库提交）。本机未安装 Windows SDK / `fxc` 时，可附加 `-p:AllowPrebuiltShaders=true` 直接使用仓库内已编译的着色器。
- **仅检查 C# 编译**：`dotnet msbuild -t:Compile -p:Configuration=Debug`（跳过 `fxc` 与 `.tmod` 打包）。
- **启用开发测试脚手架**：默认构建通过 `IncludeDevTools=false` 排除自动化测试与压测模块（`AutoTest`、`LightStressTest`、`ShowcaseTour`、`LightingEngineProbe`）；如需运行自动化验收，传 `-p:IncludeDevTools=true` 编译。

### 3. 离线校验

```powershell
python tools/l10n_check.py                 # 检查 en-US / zh-Hans 本地化键对齐与占位符一致性
cd tools/skytest && dotnet run -c Release  # 天色样条数学离线单元测试
```

## 目录结构

```text
├── RadianceGpu/        # D3D11 渲染后端、Pass 调度、常量缓冲结构与 GPU 封装（与主程序集单包编译）
├── Shaders/            # HLSL Compute / VS / PS 着色器源码及 compiled/*.cso
├── Sky/                # 24 小时天空样条、群系风格、云层重着色与体积雾参数
├── Ui/                 # F6 控制面板、材质编辑器与路径基准 UI 组件
├── Localization/       # en-US / zh-Hans 本地化 hjson
├── docs/               # 渲染管线架构图（SVG / HTML）
├── tools/              # 依赖拉取、本地化校验、天色单测与自动化验收脚本
└── *.cs                # tModLoader 钩子、顶点捕获、增量 RT 调度与诊断系统
```

## 兼容性与已知限制

- 与其他修改原版光照系统或接管渲染管线的模组不兼容。
- 合成贴回与 Dynamic 层通过代数方式反解 `GameViewMatrix.TransformationMatrix`；若其他模组通过 `ModifyTransformMatrix` 修改世界变换矩阵，可能导致屏幕对齐偏移。
- 玩家、NPC、弹幕等实体目前基于捕获的屏幕 Albedo 进行重光照，缺少地形层级的法线与细分材质信息。
- 切换游戏分辨率时会重建层 G-Buffer 与 GI 目标，期间会丢失 1 帧光照。
- 模组采用单程序集设计（GPU 代码与主逻辑在同一程序集中分层隔离），以规避 tModLoader `MetadataLoadContext` 无法解析 SharpGen 显式布局 union 的限制。

## 开发者文档

面向维护者与贡献者的内部管线约束、调试环境变量、自动化验收流程及常见踩坑记录，详见：

- [HANDOFF.md](HANDOFF.md) — 模块地图、工程不变量与调试参考
- [SKY_HANDOFF.md](SKY_HANDOFF.md) — 天空与大气接管实现说明

## 许可证与致谢

本项目基于 [MIT License](LICENSE) 开源。

Direct3D 11 托管绑定使用 [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows) 与 SharpGen.Runtime，相关第三方声明见 [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt)。
