# UnityDemosaic

![Version](https://img.shields.io/badge/version-1.9.0-blue)
![BepInEx](https://img.shields.io/badge/BepInEx-6.0.0--be-orange)
![Unity](https://img.shields.io/badge/Unity-Mono%20%7C%20IL2CPP-black)
![RenderPipeline](https://img.shields.io/badge/Pipeline-Built--in%20%7C%20URP%20%7C%20HDRP-brightgreen)

面向 Unity 游戏的通用去马赛克 BepInEx 6 插件，原生支持 **Mono** 与 **IL2CPP** 双后端，覆盖从对象材质槽、Shader 属性/Pass、URP 全屏后处理到烘焙块状贴图的全链路无损去码。

[核心特性](#核心特性) · [兼容矩阵](#兼容矩阵) · [快速开始](#快速开始) · [热键速查](#热键速查) · [从源码编译](#从源码编译) · [完整使用手册](USAGE.md)

---

## 核心特性

- **六层无损优先去码管线**
  1. **静态 URP 全屏 Pass 通用自动发现**：无需填写游戏命名空间，按「静态类 + 关键词 + URP 回调签名」自动拦截 `RenderPipelineManager` 全屏马赛克 Pass 并压回静态开关。
  2. **组件开关归零**：自动关闭 `LIDPenetrator` 等组件字段/属性型马赛克开关，完整保留器官本体。
  3. **材质 / MPB / Pass 原地修复**：归零材质与 `MaterialPropertyBlock` 马赛克属性、关闭局部/全局 Shader Keyword、精准禁用独立马赛克 Pass（如 `LID_MOSAIC` 与无名 `GrabPass`）并阻断 LightID 顶点变形。
  4. **对象与材质槽智能替换（`Smart` 模式）**：综合对象名、父链、材质、Shader、属性值、网格、纹理与组件多维检测，仅透明化马赛克材质槽而不影响角色本体。
  5. **相机后处理 / 贴花 / UI 覆盖层清理**：自动禁用 Camera 后处理脚本、URP `ScriptableRendererFeature`、Built-in `CommandBuffer`、`Projector` / `DecalProjector` 与 UGUI 覆盖层（含 `RawImage` 贴图检测）。
  6. **烘焙块状贴图两级方案**：内置 **GPU 自动去块柔化**（零解包平滑 32×32 等块状颜色贴图），并支持 `BepInEx/plugins/Demosaic/Textures/` 目录**外部 PNG/JPG 按名热替换**。
- **运行时完全可逆**：记录已修改对象、贴图槽、后处理与 UI 的原始快照，关闭插件或按对比热键即可一键恢复原状；支持运行中热改 `demosaic.cfg`。
- **低开销与内存安全**：分帧扫描 + 单帧耗时预算 + 后置分阶段管线 + 大子树延迟队列；全链路采用 `unscaledTime` 免疫暂停冻结；弱引用快照与切场景显存自动回收，不阻碍 Unity 资产卸载。
- **独立诊断报告**：`F8` / `F9` / `F11` 均采用分帧/流式落盘至 `BepInEx/plugins/Demosaic/Reports/`，不刷屏 `LogOutput.log`，且在插件暂停态下仍可随时排障。

---

## 兼容矩阵

| 维度 | 支持范围 |
|------|----------|
| **脚本后端** | Unity Mono (`netstandard2.1`) / Unity IL2CPP (`net6.0`) |
| **渲染管线** | Built-in RP / URP / HDRP（自动按当前管线挑选透明着色器） |
| **输入系统** | 旧版 `UnityEngine.Input` / 新版 `Unity.InputSystem` / `BepInEx.UnityInput` |
| **插件框架** | BepInEx 6 Bleeding Edge (`6.0.0-be.*`) |
| **已实测引擎** | Unity 2019–2022 LTS、Unity 6000（6.x） |

---

## 快速开始

> 完整配置项说明、烘焙贴图调参、外部 PNG 命名规范与新游戏排障指南请参阅 **[使用教程与配置手册 (USAGE.md)](USAGE.md)**。

### 1. 安装 BepInEx 6

前往 **[BepInEx 6 Bleeding Edge 官方下载页](https://builds.bepinex.dev/projects/bepinex_be)**，根据目标游戏后端下载对应压缩包并解压到游戏根目录（与游戏 `.exe` 同级）：

- **Mono 游戏**（目录含 `MonoBleedingEdge/`）：下载 `BepInEx-Unity.Mono-win-x64-...zip`
- **IL2CPP 游戏**（目录含 `GameAssembly.dll`）：下载 `BepInEx-Unity.IL2CPP-win-x64-...zip`

### 2. 安装插件

将对应变体的 DLL 放入 `<游戏根目录>/BepInEx/plugins/`：

- Mono 游戏：`demosaic-mono.dll`
- IL2CPP 游戏：`Demosaic.IL2CPP.dll`

### 3. 启动验证

启动游戏后，插件默认以 `Smart` 模式开箱即用，配置文件自动生成于 `BepInEx/config/demosaic.cfg`。打开 `BepInEx/LogOutput.log` 看到 `Demosaic 1.9.0 加载成功` 即安装完成。

---

## 热键速查

| 默认热键 | 配置项 | 功能说明 |
|----------|--------|----------|
| `F10` | `ManualScanKey` | 手动全场景重扫，并从磁盘热重载外部替换贴图 |
| `F11` | `ExportSceneKey` | 分帧流式导出场景 Renderer（层级路径 / 激活态 / 材质 / Shader / 主贴图 / Mesh）到独立报告，再按取消 |
| `F8` | `ScanCandidatesKey` | 分帧全维诊断（管线摘要 / 可疑对象 / 静态系统 / 贴图柔化 / URP Feature / Decal / Shader 变体 / 资产清单），再按取消 |
| `F9` | `ExportSwitchKey` | 导出实例开关组件、静态马赛克系统与已接管材质修复目标到独立报告 |
| `None`（关闭） | `TogglePluginKey` | 一键切换插件开关并恢复/重新去码，用于前后对比（推荐设为 `F7`） |

> `F8` / `F9` / `F11` 报告默认保存至 `<游戏根目录>/BepInEx/plugins/Demosaic/Reports/`；即使按 `F7` 临时暂停插件仍可触发排障。

---

## 项目结构

```text
UnityDemosaic/
├── Directory.Build.props          # 唯一版本号与共享 MSBuild 配置
├── Demosaic.Core/                 # Mono / IL2CPP 共享核心代码（经 csproj Link 编入）
│   ├── DemosaicEngine.cs          # 生命周期、主循环调度、分帧扫描与配置热重载
│   ├── DemosaicSettings.cs        # 配置定义、旧键迁移与架构增量升级
│   ├── MosaicDetector.cs          # 多维马赛克检测与材质级缓存
│   ├── MosaicProcessor.cs         # Smart / Transparent / Disable / Destroy 与快照恢复
│   ├── MaterialMosaicFixer.cs     # 材质属性 / MPB / Keyword / Pass 原地修复
│   ├── MosaicSwitchController.cs  # 实例组件开关自动归零
│   ├── StaticMosaicController.cs  # 静态 URP 全屏 Pass 通用自动发现与拦截
│   ├── CameraAndDecalCleaner.cs   # Camera 后处理、URP RendererFeature 与贴花清理
│   ├── UiMosaicCleaner.cs         # UGUI / Canvas 覆盖层清理
│   ├── TextureOverrideController.cs # 外部贴图热替换与 GPU 自动去块柔化
│   └── MosaicDiagnostics.cs       # F8 / F9 / F11 分帧诊断与独立报告落盘
├── Demosaic-mono/                 # Mono 变体入口与工程
├── Demosaic-il2cpp/               # IL2CPP 变体入口与工程
├── USAGE.md                       # 用户使用教程与完整配置手册
└── AGENTS.md                      # 开发者架构说明与工程规范
```

---

## 从源码编译

前置条件：.NET SDK 6.0+，且已在 `Demosaic-mono/libs/` 与 `Demosaic-il2cpp/libs/` 中放入对应 BepInEx 6 与 Unity 核心 DLL（详见 [AGENTS.md](AGENTS.md)）。

```bash
# 编译 Mono 变体 -> Demosaic-mono/bin/Release/netstandard2.1/demosaic-mono.dll
dotnet build Demosaic-mono/DemosaicPlugin.csproj -c Release

# 编译 IL2CPP 变体 -> Demosaic-il2cpp/bin/Release/net6.0/Demosaic.IL2CPP.dll
dotnet build Demosaic-il2cpp/Demosaic-il2cppPlugin.csproj -c Release
```

---

## 相关文档与说明

- **[使用教程与配置手册 (USAGE.md)](USAGE.md)**：详细安装、配置参数、贴图柔化与热替换教程、常见排障 FAQ。
- **[开发者指南 (AGENTS.md)](AGENTS.md)**：架构分工、Mono/IL2CPP 兼容约束与构建约定。
- **免责声明**：本项目仅供个人学习 Unity 渲染管线、BepInEx 插件架构与着色器调试技术使用，不提供或分发任何受版权保护的游戏资产。
