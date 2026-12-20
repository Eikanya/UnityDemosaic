# Agent Instructions

## 项目结构

本项目包含两个独立的 BepInEx 6 插件变体，通过 `Compile Include` 共享 `Demosaic.Core/` 源码（`Demosaic.Core/` 不是独立项目，勿加 `.csproj`）：

| 目录 | 说明 | 目标框架 |
|------|------|----------|
| `Demosaic-mono/` | Mono 变体入口（`BaseUnityPlugin`） | `netstandard2.1` |
| `Demosaic-il2cpp/` | IL2CPP 变体入口（`BasePlugin` + `PluginLifecycleManager`） | `net6.0` |
| `Demosaic.Core/` | 全部共享核心逻辑（独立组件化，无 partial 上帝类） | 共享源码 |

### `Demosaic.Core/` 模块划分

- `DemosaicEngine.cs`：顶层协调器（生命周期、分帧扫描、后置分阶段管线、监视列表、热路径编排、Harmony 补丁安装）
- `DemosaicSettings.cs`：配置绑定、旧版 INI 迁移、版本增量合并与关键词超串压缩（`ParseCompact`）
- `DemosaicPatches.cs`：Harmony 补丁入口（`SetActive` / `Instantiate` / 材质 setter / 通用方法拦截 / 静态回调拦截）
- `MosaicDetector.cs`：多维马赛克检测与缓存（`PropertyToID`、三态父链与休眠属性重探）
- `MosaicProcessor.cs`：移除执行器（`Smart`/`Transparent`/`Disable`/`Destroy`）与原始状态快照恢复
- `TransparentMaterial.cs`：按当前渲染管线（URP/HDRP/Built-in）构建透明材质并关闭多余 Pass
- `MaterialMosaicFixer.cs`：材质属性、MPB、局部/全局 Keyword、独立马赛克 Pass 及 LightID 顶点变形原地修复
- `MosaicSwitchController.cs`：组件字段型开关（如 `LIDPenetrator`）发现、归零与同步
- `StaticMosaicController.cs`：静态 URP 全屏 Pass 系统通用自动发现（支持 `Il2CppSystem.Object` 与 `Il2CppSystem.Collections.Generic.List<Camera>`）与 Prefix 拦截
- `CameraAndDecalCleaner.cs`：Camera 后处理、URP `ScriptableRendererFeature`、Built-in `CommandBuffer`、`Projector`/`DecalProjector` 清理
- `UiMosaicCleaner.cs`：UGUI / Canvas 覆盖层马赛克清理
- `TextureOverrideController.cs`：外部 PNG/JPG 按名热替换 + 烘焙块状贴图 GPU 自动柔化（零新编译期依赖）
- `MosaicDiagnostics.cs`：F8/F9/F11 诊断与层级路径导出
- `RuntimeInterop.cs` / `SceneObjectFinder.cs` / `SafeInput.cs` / `RemoveMode.cs`：Mono/IL2CPP 兼容层与输入/场景查找封装

## 核心开发铁律

1. **只改 `Demosaic.Core/`**：业务改动集中在共享核心；Mono / IL2CPP 差异统一收口到 `RuntimeInterop` 与 `SceneObjectFinder`，业务层禁止散落 `#if DEMOSAIC_IL2CPP` + `as`。
2. **IL2CPP 禁区**：严禁 Hook `Renderer` 的 4 个材质 setter（`material`/`sharedMaterial`/`materials`/`sharedMaterials`），Harmony detour 回原方法会触发无限递归并击穿线程栈导致进程级闪退；动态材质捕获在 IL2CPP 下走 `SetActive`/`Instantiate` + 监视列表。
3. **无损优先于替换**：处理顺序严格保持「静态 Pass 拦截 → 组件开关归零 → 材质/MPB/Pass 原地修复 → Smart/Transparent 替换」，防止带马赛克属性的本体材质被误透明化。
4. **内部贴图命名红线**：插件运行时生成的 `Texture2D` 严禁包含 `mosaic`/`censor`/`pixel` 等检测关键词（统一用 `CleanTex*` 前缀），防止触发纹理检测自我透明化。
5. **时间与暂停安全**：所有帧驱动增量与冷却/重试时间戳必须使用 `Time.unscaledDeltaTime` 与 `Time.unscaledTime`，确保 `Time.timeScale == 0`（暂停/拍照模式）下逻辑不冻结。
6. **内存与管线安全**：
   - 日常周期扫描禁止调用 `Resources.FindObjectsOfTypeAll`（仅启动/切场景单次或 F8 手动诊断可用）；
   - SRP（URP/HDRP）下严禁调用 Built-in 专用的 `Camera.GetCommandBuffers`；
   - 跨场景资产快照使用 `WeakReference` 或在切场景/周期收尾及时清理死引用；`HideAndDontSave` 纹理在不再引用或 `Dispose()` 时必须显式 `Destroy`。
7. **版本唯一源**：版本号仅在根目录 `Directory.Build.props` 的 `<DemosaicVersion>` 修改，`AssemblyVersion`/`FileVersion`/`[BepInPlugin]` 由构建时自动生成。

## 构建与依赖

### 依赖获取（`libs/` 被 `.gitignore` 排除，首次克隆需填充）

- **BepInEx 6 Bleeding Edge**：从 <https://builds.bepinex.dev/projects/bepinex_be> 下载对应平台构建，将 `BepInEx/core/` 核心 DLL 复制至对应变体的 `libs/`：
  - Mono：`0Harmony.dll`, `BepInEx.Core.dll`, `BepInEx.Unity.Common.dll`, `BepInEx.Unity.Mono.dll`
  - IL2CPP：`0Harmony.dll`, `BepInEx.Core.dll`, `BepInEx.Unity.Common.dll`, `BepInEx.Unity.IL2CPP.dll`, `Il2CppInterop.Runtime.dll`
- **Unity 依赖**：从目标游戏复制核心 DLL 至 `libs/`：
  - Mono（`<游戏>_Data/Managed/`）：`UnityEngine.dll`, `UnityEngine.CoreModule.dll`, `UnityEngine.InputLegacyModule.dll`
  - IL2CPP（`BepInEx/interop/`）：`UnityEngine.CoreModule.dll`, `UnityEngine.InputLegacyModule.dll`, `Il2Cppmscorlib.dll`

### 构建命令（需 .NET SDK 6.0+）

```bash
dotnet build Demosaic-mono/DemosaicPlugin.csproj -c Release
dotnet build Demosaic-il2cpp/Demosaic-il2cppPlugin.csproj -c Release
```

产出路径：
- Mono：`Demosaic-mono/bin/Release/netstandard2.1/demosaic-mono.dll`
- IL2CPP：`Demosaic-il2cpp/bin/Release/net6.0/Demosaic.IL2CPP.dll`

编译约束：C# 10.0、Nullable 禁用、`NoWarn` 保留 `MSB3277;CS0649;CS0169;CS8618`、引用均设 `<Private>false</Private>`。
