# 通用去马赛克插件 (Demosaic Plugin)

一个面向 Unity 游戏的 BepInEx 6 插件，通过多维特征识别并移除马赛克/审查效果。支持 Mono 与 IL2CPP 双后端。

## 功能概览

### 检测能力

- **多维关键词匹配**：对象名、材质名、Shader 名、Shader 属性名、Mesh 名、组件名、纹理名（Mono）
- **Shader 属性值感知**：属性名命中后还要读材质上的当前值，值为关闭（未超过 `ShaderPropertyValueThreshold`）不判为马赛克
- **Camera 后处理检测**：自动禁用 Camera 上名称匹配关键词的 MonoBehaviour 后处理组件
- **Decal/Projector 检测**：检测 Built-in RP 的 Projector 和 URP 的 DecalProjector 材质
- **Renderer 材质 setter Hook**：实时捕获游戏运行时动态赋值的马赛克材质（零延迟）
- **动态方法拦截**：按方法名关键词禁用游戏中施加马赛克的函数（高级功能）
- **组件开关归零**：关闭挂在组件字段上的马赛克开关（如 LightID 的 `LIDPenetrator.enableMosaic`），**不替换材质槽**，适合"马赛克与本体共用同一材质"的游戏
- **静态马赛克系统关闭**：关闭整局共用一个静态类、在 URP RenderGraph 全屏 Pass 里合成的马赛克（如 `RosyutsuH.GenitalMosaic`、`InWatch.Rendering.GenitalMosaic`），关静态总开关 + 拦每相机回调，**不碰任何 Renderer / 材质**
- **材质属性归零与马赛克 Pass 精准禁用**：自动归零材质上的马赛克属性、关闭马赛克 Shader Keyword，并枚举材质内所有渲染通道（Pass），**精准关闭命名的马赛克 Pass（如 `LID_MOSAIC`）及配套抓屏 `GrabPass`（`""`）**，完美保留同材质前序 Pass 的器官渲染与顶点形变
- **白名单排除**：排除词机制防止误伤正常对象

### 处理模式

| 模式 | 说明 | 风险 |
|------|------|------|
| **Smart**（默认） | 仅替换 Renderer 中匹配马赛克关键词的材质槽为透明，保留同对象上的非马赛克材质 | 最低 |
| Transparent | 替换全部材质为透明 | 中 |
| Disable | 禁用整个 GameObject | 中 |
| Destroy（仅 Mono） | 物理销毁对象 | 高，可能导致 NullReference |

### 第三与第四条处理路径：组件开关归零 + 同材质马赛克 Pass 精准禁用（`EnableMosaicSwitchOff` / `EnableMaterialMosaicOff`）

有些游戏的马赛克既不是独立物件、也不在独立材质槽上，而是**与器官本体共用同一个模型、同一个材质**（典型如 `PaconeSoft.LightID.LIDPenetrator` 打补丁生成的 `Hidden/LIDPatched/...` 合成 Shader）：

```csharp
// 1. 组件侧字段（LIDPenetrator）
enableMosaic  = true;      // 主开关
mosaicMinPx   = 4f;        // 最小马赛克块（像素）
mosaicRatio   = 10f;       // 块大小比例
mosaicColor.a = 1f;        // 颜色与混合比例
ApplyToMaterial();         // 同步给材质

// 2. 材质/Shader 侧内部流水线（Hidden/LIDPatched/.../Opaque 共 5 个 Pass）
// Pass 0: "FORWARD"        -> 绘制器官本体 + LightID 物理插入顶点形变
// Pass 1: "FORWARD_ADD"    -> 附加光源 + LightID 顶点形变
// Pass 2: "SHADOW_CASTER"  -> 投射阴影
// Pass 3: "" (GrabPass)    -> 将刚画好器官的屏幕抓屏至 _LIDMosaicBGTexture
// Pass 4: "LID_MOSAIC"     -> 用 Geometry + Pixel Shader 在器官包围框上绘制网格马赛克
```

这类马赛克如果用传统方式处理会遇到两难：
- **如果删材质 / 换普通 Shader / 禁用对象**：Pass 0~2 也没了，器官本体会直接消失，或者失去 LightID 插入形变而穿模；
- **如果只改组件字段或材质参数**：在开启了 `LID_SingleVariantMode` 的游戏里，编译后的 Pass 4 GPU 字节码（DXBC）直接裁掉了 `_LID_MosaicEnabled` 分支，并用 `imax(..., 4)` 将马赛克块锁死最小 4 像素、将输出 Alpha 硬编码为 `1.0`，导致 CPU 侧怎么改数值或拦函数都关不掉马赛克。

因此插件通过**“组件 + 材质属性 + 关键字 + Pass 通道”四级联动**彻底解决（默认全自动开启，零配置生效）：
1. **组件开关归零（`EnableMosaicSwitchOff`）**：找到 `LIDPenetrator` 等组件，将 `enableMosaic` / `mosaicRatio` / `mosaicMinPx` / `mosaicColor` 归零并调用 `ApplyToMaterial`；
2. **材质属性与关键字归零（`EnableMaterialMosaicOff` + `EnableMosaicKeywordOff`）**：将材质上的 `_LID_Mosaic*` 等属性归零，并关闭 `[Toggle]` 关联的局部/全局关键字（含 `LID_MOSAIC`）；
3. **同材质马赛克 Pass 手术刀级禁用 + 防块状拉扯变形（核心）**：通过 `material.passCount` 与 `material.GetPassName(p)` 遍历材质所有渲染通道，一旦发现通道名匹配马赛克关键词（如 Pass 4 `"LID_MOSAIC"`），立即调用：
   - `material.SetShaderPassEnabled("LID_MOSAIC", false)` —— 关掉马赛克绘制通道；
   - `material.SetShaderPassEnabled("", false)` —— 同步关掉前序无名 `GrabPass`（断掉抓屏数据源并节省显卡开销）；
   - 将 `_LID_BakedLength` / `_LID_Length` / `_LID_BlendshapeCount` / `_LID_Enabled` 置 `0` 并将 `_LID_Bake` 替换为全零贴图，防止接触动作时被 `MaterialPropertyBlock` 触发粗大块状网格变形；
   - **Pass 0~2（`FORWARD` / `FORWARD_ADD` / `SHADOW_CASTER`）原样保留**，从而同时实现“彻底去码 + 100% 保留原始精细模型与光影”。

### 第五条处理路径：静态马赛克系统关闭（`EnableStaticMosaicOff`）

还有一类更“干净”的实现：马赛克根本不是任何场景对象，而是**整局共用一个静态类**，沿用 URP 的每相机回调
在 RenderGraph 里插一个全屏 Pass（掩膜 → 横纵降采样 → 合成像素块）。典型如 `Roshutsu_H` 的
`RosyutsuH.GenitalMosaic`：

```csharp
static bool Enabled;                               // 私有静态总开关
static Material s_mosaicMaterial;                  // 不挂在任何 Renderer 上
static GenitalMosaic.MosaicPass s_pass;            // ScriptableRenderPass
static void Hook()  => RenderPipelineManager.beginCameraRendering += OnBeginCamera;
static void OnBeginCamera(ScriptableRenderContext ctx, Camera cam) { /* 建帧 + EnqueuePass */ }
```

这类系统**前四条路径全部落空**：对象名/材质名/Shader 名里没有任何马赛克关键词；材质是私有静态字段、
没有材质槽可换；马赛克不在被渲染的材质里，`GetPassName` 也就无从下手。它只有两个可靠关闭点：

| 关闭点 | 作用 | 单独使用的问题 |
|--------|------|----------------|
| 静态总开关（`Enabled = false`） | 系统自己不再建帧 / 不抓屏 | 游戏切场景、改设置、`ResetStatics` 时会写回 `true`，闪回一帧 |
| 每相机回调（拦掉 `OnBeginCamera`） | Pass 永远不入队，稳如老狗 | 系统仍在每帧抓屏 + 降采样，白烧 GPU |

插件两者都做（默认全自动，零配置生效）：按 `StaticMosaicRecheckInterval`（默认 1 秒）把总开关反复压回 `false`，
并用 Harmony Prefix 让 `OnBeginCamera` 直接返回、跳过原方法。**不动任何 Renderer 与材质**，所以本体、光照、
顶点形变都不受影响。

`INWATCH`（`InWatch.Rendering.GenitalMosaic`，2026-12 适配）是同一架构的变体：**没有静态 bool 总开关**，
由 `[RuntimeInitializeOnLoadMethod(BeforeSceneLoad)] Install()` 直接挂 `RenderPipelineManager.beginContextRendering`
与 `beginCameraRendering`，并在 `OnBeginCameraRendering` 里 `EnqueuePass`（`GenitalMosaicPass`：Mask/MaskRows/Cells/
Spread/ColorRows/CellColor/Composite/Solid，shader 由 `Resources.Load("GenitalMosaic")` 加载）。因此它只需方法拦截：
`StaticMosaicBlockMethods` 同时列 `OnBeginCameraRendering,OnBeginContextRendering`，总开关成员列表无匹配项也无妨。
> 注意：若该游戏的私密部位**贴图本身**已是马赛克（如 INWATCH 的 `*_pussy_*` 为 32×32 放大到 2048 的像素块），
> 关掉 Pass 只能去掉屏幕空间叠加层，贴图里的块状像素仍要靠替换贴图解决——模型与 UV 没有问题，重新建模无效。

**通用自动发现（1.8.2 起，默认开启，不需要游戏前缀）**：`EnableStaticMosaicAutoDiscover=true` 时，插件扫描所有已加载
程序集（IL2CPP 下额外按名加载 `Assembly-CSharp` interop），挑出同时满足以下三点的类型：

1. 静态类：`Abstract + Sealed`、基类 `System.Object`；
2. 短名（不含命名空间）命中 `StaticMosaicAutoTypePatterns`（默认 `GenitalMosaic`：`RosyutsuH.GenitalMosaic`、
   `InWatch.Rendering.GenitalMosaic`，以及任意命名空间的 `*GenitalMosaic` 都会命中）；
3. 至少有一个静态方法签名为 `(ScriptableRenderContext, Camera)` 或 `(ScriptableRenderContext, List<Camera>)`
   （URP 的每相机 / 每帧回调；**按签名收集，不依赖方法名**，`OnBeginCamera` 与 `OnBeginCameraRendering` /
   `OnBeginContextRendering` 都能自动拦截），或显式配置了 `StaticMosaicBlockMethods` 里的方法名。

命中的类型与显式配置去重后统一处理：强制 `StaticMosaicSwitchMembers` 里的静态 bool 为 `false`（没有该成员就只拦截），
并给回调挂 Prefix 返回 `false`（Pass 永不入队），日志会标注 `已关闭静态马赛克系统（自动发现）: <全名> | ...`。
换新游戏时只要它沿用“静态类 + URP 全屏 Pass”的写法且类型名含 `GenitalMosaic`，零配置即生效；命名不同就改
`StaticMosaicAutoTypePatterns`，完全不需写命名空间前缀。显式 `StaticMosaicTypeNames` 仍保留，可作兜底或关闭自动发现后使用。

> 不 Hook 材质 setter 的那条 IL2CPP 递归崩溃结论与此无关：那边是 DMD 包装器“回原方法”又落进同一 detour；
> 这里 Prefix 返回 false 根本不进原方法，不存在自递归。

### 性能设计

- 分批扫描（每帧处理数量 + **每帧时间预算**双约束）
- 材质/Shader/组件/**对象名/父链**检测结果全部缓存（父链为三态缓存，无命中也记录）
- **监视列表（watchlist）**：只收录「曾被判定为马赛克」与「材质带马赛克属性但当前值为关闭」的 Renderer，默认每 2 秒复核一次；不做场景对象发现，也不触碰无关 Renderer
- 材质 setter Hook 帧内去重
- 透明材质 GC 防护（`HideAndDontSave`）+ 被回收后自动重建
- 事件驱动（Instantiate / SetActive / 材质赋值）+ 低频完整场景重扫兜底
- 激活去抖：同一根对象在 1 秒内被反复 `SetActive(true)`（对象池常见）时，跳过整棵子树的递归评估
- 完整场景重扫会复核已处理对象（可关闭），防止游戏把材质改回马赛克后失效

## 安装

### Mono 游戏

1. 安装 [BepInEx 6.x for Mono](https://github.com/BepInEx/BepInEx/releases)
2. 编译 `Demosaic-mono` 项目，或使用预编译 DLL
3. 将 `demosaic-mono.dll` 放入 `BepInEx/plugins/`
4. 启动游戏，在 `BepInEx/config/demosaic.cfg` 中调整配置

### IL2CPP 游戏

1. 安装 [BepInEx 6.x for IL2CPP](https://github.com/BepInEx/BepInEx/releases)
2. 编译 `Demosaic-il2cpp` 项目，或使用预编译 DLL
3. 将 `Demosaic.IL2CPP.dll` 放入 `BepInEx/plugins/`
4. 启动游戏，在 `BepInEx/config/demosaic.cfg` 中调整配置

## 配置说明

> 自 v1.6.0 起两个变体共用同一套配置（`BepInEx/config/demosaic.cfg`，节名 `General / Scan / Detection / Advanced`）。
> 旧配置键（`1. 通用` 等中文节名、`General.Enable`、`Remove.Mode`）会在首次启动时自动迁移。

### 通用设置（`General`）

| 配置项 | 默认值 | 说明 |
|--------|--------|------|
| `EnablePlugin` | `true` | 是否启用插件。可运行时切换：改回 `true` 会立即完成激活并全量扫描，改为 `false` 只停止扫描，已处理对象保持现状 |
| `RemoveMode` | `Smart` | 处理模式：Disable / Destroy / Transparent / Smart |
| `ManualScanKey` | `F10` | 手动全场景扫描热键 |
| `ExportSceneKey` | `F11` | 导出场景 Renderer 信息到日志 |
| `IncludeInactiveObjects` | `true` | 是否扫描未激活对象 |
| `DetectParentObjectNames` | `true` | 检测父节点名称（适合 MosaicRoot/Quad 层级） |
| `LogProcessedObjects` | `false` | 是否记录每个处理对象的日志 |

### 扫描设置（`Scan`）

| 配置项 | 默认值 | 说明 |
|--------|--------|------|
| `PeriodicScanInterval` | `10` | **完整场景重扫**间隔（秒），`0` 禁用。重新发现并逐维度评估全部 Renderer，开销较大 |
| `WatchlistRecheckInterval` | `2` | 只复核监视列表（曾命中马赛克 + 材质属性处于关闭状态的 Renderer）的间隔（秒），`0` 禁用。马赛克复发与改值激活主要靠它 |
| `SceneLoadScanDelay` | `1.5` | 场景加载后延迟扫描时间（秒） |
| `ScanBatchSize` | `500` | 每帧最多处理的对象数量 |
| `ScanTimeBudgetMs` | `2.0` | **每帧扫描时间预算（毫秒）**，超过即让出本帧，防止掉帧 |
| `ReverifyProcessedRenderers` | `true` | 复核已处理对象（完整重扫与监视列表都走这条判定），游戏把材质改回马赛克时可再次处理 |

### 检测关键词（`Detection`）

| 配置项 | 默认值 | 说明 |
|--------|--------|------|
| `ObjectNameKeywords` | `mosaic,censor,censored,pixelate,pixelated,mozic,mazic,mozaic,mozaik,moza` | 对象名关键词（逗号分隔，子串匹配） |
| `MaterialNameKeywords` | `mosaic,censor,censored,pixelate,pixelated,mozic,mazic,mozaic,mozaik,moza` | 材质名关键词（已避开宽泛的 `pixel` 以防误伤像素风/字体材质） |
| `ShaderNameKeywords` | `mosaic,pixelate,pixelated,censor,moza,mozic,mazic,mozaic,mozaik` | Shader 名关键词 |
| `ShaderPropertyKeywords` | `_PixelSize,_BlockSize,_MosaicFactor,_MosaicSize,_MosaicScale,_MosaicStrength,_MosaicIntensity,_MosaicAmount` | Shader 属性名关键词 |
| `ShaderPropertyValueThreshold` | `0` | 数值型属性（Float / Range / Int）**大于**此值才判定马赛克生效；`0` 表示只要非 0 就算生效。Color / Vector / Texture 类属性仍按名命中 |
| `MeshNameKeywords` | `censor,censored,mosaic,pixelate,pixelated,moza,mozic,mazic,mozaic,mozaik` | 网格名关键词 |
| `TextureKeywords` | `mosaic,censor,censored,mozaic` | 纹理名关键词 |
| `EnableTextureDetection` | Mono `true` / IL2CPP `false` | 是否启用纹理名检测（IL2CPP 下有 interop 开销，默认关闭） |
| `ComponentNameKeywords` | *(空)* | 组件名关键词 |
| `ExclusionKeywords` | *(空)* | 白名单关键词，命中后不处理 |

### 高级功能（`Advanced`）

| 配置项 | 默认值 | 说明 |
|--------|--------|------|
| `EnableCameraEffectDetection` | `true` | Camera 后处理组件及 URP `ScriptableRendererFeature` 检测 |
| `CameraEffectKeywords` | `mosaic,censor,pixelat,moza,mozic,mazic,mozaic,mozaik` | Camera 后处理组件及 URP `ScriptableRendererFeature` 关键词 |
| `EnableDecalDetection` | `true` | Projector/DecalProjector 检测 |
| `EnableMaterialSetterHook` | `true` | Renderer 材质 setter 实时 Hook。**IL2CPP 下会被自动跳过**（见下方"IL2CPP 不 Hook 材质 setter"） |
| `EnableMosaicSwitchOff` | `true` | 关闭「马赛克开关挂在组件字段上」的马赛克（详见上文"第三条处理路径"） |
| `MosaicSwitchComponentTypes` | `LIDPenetrator` | 目标组件类型名关键词（同时匹配类型短名与全名），留空则关闭本功能 |
| `MosaicSwitchFieldKeywords` | `enableMosaic,useMosaic,showMosaic,isMosaic,mosaicEnable,mosaicMode,mosaicRatio,mosaicMinPx,mosaicColor,enableCensor,censorEnable` | 要归零/关闭的字段或属性名关键词，逗号分隔（支持 `bool` / `float` / `int` / `Color` / `Enum`） |
| `MosaicSwitchApplyMethods` | `ApplyToMaterial,ApplyToMaterials,ApplyMosaic,UpdateMosaic,RefreshMosaic` | 字段改完后调用的同步方法名（支持无参方法及单 `bool` 参数方法，留空表示不做额外同步） |
| `MosaicSwitchColorAlpha` | `0` | Color 类字段要设置的 alpha 值（本作 0 = 完全原图；语义相反的游戏改成 1） |
| `MosaicSwitchRecheckInterval` | `1` | 组件开关复查间隔（秒），`0` 禁用 |
| `ExportSwitchKey` | `F9` | 导出场景中的马赛克开关组件（字段现值 + 目标材质 shaderKeywords）到日志 |
| `ScanCandidatesKey` | `F8` | 扫描并导出场景可疑马赛克物件、材质属性与门控组件到日志 |
| `EnableMaterialMosaicOff` | `true` | 归零材质上的马赛克属性，并自动禁用材质内的马赛克 Shader Pass（如 `LID_MOSAIC` 与配套无名 `GrabPass`） |
| `MosaicMaterialPropertyKeywords` | `mosaic,censor,pixelate` | 材质上要处理的马赛克属性名 / Pass 名关键词，逗号分隔 |
| `MosaicMaterialShaderKeywords` | *(空)* | 限定仅处理 Shader 名含此关键词的材质（留空表示不限制） |
| `EnableMosaicKeywordOff` | `true` | 同时关闭材质局部与全局的马赛克 Shader Keyword（含 `[Toggle]` 关键字与 `LID_MOSAIC`） |
| `EnableStaticMosaicOff` | `true` | 关闭整局共用的静态马赛克系统（URP 全屏 Pass 型，详见“第五条处理路径”） |
| `EnableStaticMosaicAutoDiscover` | `true` | 自动发现静态马赛克系统：按类型短名匹配 + URP 回调签名识别，不需要游戏命名空间前缀 |
| `StaticMosaicAutoTypePatterns` | `GenitalMosaic` | 自动发现匹配的类型短名关键词（逗号分隔，不区分大小写）；候选必须同时是静态类且带 URP 每相机回调 |
| `StaticMosaicTypeNames` | `RosyutsuH.GenitalMosaic,InWatch.Rendering.GenitalMosaic` | 显式指定的静态类型全名（逗号分隔）；开启自动发现时可不填，找不到会每 5 秒重试（上限 6 次，新程序集加载后自动重试） |
| `StaticMosaicSwitchMembers` | `Enabled` | 要强制置 `false` 的静态 bool 成员名（逗号分隔，属性/字段都支持）；无此成员的实现（INWATCH）只靠方法拦截 |
| `StaticMosaicBlockMethods` | `OnBeginCamera,OnBeginCameraRendering,OnBeginContextRendering` | 要整段跳过的静态方法名（逗号分隔，典型是 URP 每相机回调） |
| `StaticMosaicRecheckInterval` | `1` | 静态系统复查间隔（秒），`0` 禁用 |
| `MosaicForceRepatch` | `false` | 修改组件开关后重启一次组件（实验项，默认关） |
| `DisableMethods` | `false` | 方法名拦截（谨慎使用） |
| `MethodDisableKeywords` | `mosaic,censor,moza` | 方法拦截关键词 |
| `MethodExcludeKeywords` | `remove,destroy,clear,disable,hide,off,delete,undo,stop,cancel` | 方法排除词（防止误杀去马赛克方法） |
| `MethodPatchTargetAssemblies` | `Assembly-CSharp` | 目标程序集 |

## 使用方法

### 基本使用

1. 安装后启动游戏，插件自动以 Smart 模式工作
2. 如果马赛克未被去除，按 `F11` 导出场景信息到 `BepInEx/LogOutput.log`
3. 在日志中找到马赛克对象的名称/材质/Shader，将关键词添加到对应配置
4. 按 `F10` 强制重新扫描

### 场景导出格式

```text
[Demosaic Export] GO: CensorPlane | Material: mosaic_mat | Shader: Unlit/Mosaic | Mesh: Plane
```

### Smart 模式原理

```
Renderer 材质槽:
  [0] body_skin     → 不含关键词 → 保留 ✓
  [1] mosaic_overlay → 含 "mosaic" → 替换为透明 ✓
  [2] hair_material  → 不含关键词 → 保留 ✓
```

仅替换命中马赛克关键词的材质槽，保留身体、头发等非马赛克材质。

## 编译

### 前置条件

- .NET SDK 6.0+
- 各变体的 `libs/` 目录已填充（见 [AGENTS.md](AGENTS.md) 获取依赖来源）

### 构建命令

```bash
# IL2CPP 变体
dotnet build Demosaic-il2cpp/Demosaic-il2cppPlugin.csproj -c Release

# Mono 变体
dotnet build Demosaic-mono/DemosaicPlugin.csproj -c Release
```

产出路径：
- IL2CPP: `Demosaic-il2cpp/bin/Release/net6.0/Demosaic.IL2CPP.dll`
- Mono: `Demosaic-mono/bin/Release/netstandard2.1/demosaic-mono.dll`

## 常见问题

### 整个角色或 UI 消失

关键词过宽导致误判。解决方案：
1. 将角色关键对象名添加到 `ExclusionKeywords`
2. 收窄 `ComponentNameKeywords` 和 `ObjectNameKeywords`
3. 确认使用 Smart 模式（非 Disable/Destroy）
4. 若误伤来自 Shader 属性维度（Shader 声明了 `_PixelSize` 之类但效果并未开启），收窄 `ShaderPropertyKeywords`，或把 `ShaderPropertyValueThreshold` 调到 `1`

### 玩具/道具激活时马赛克有延迟

插件已 Hook：
- `GameObject.SetActive` → 激活时立即检测
- `Object.Instantiate` → 新生成对象立即检测
- `Renderer.material/sharedMaterials` setter → 动态材质赋值立即检测

如果仍有延迟，可能是游戏通过 Shader 参数（如 `_MosaicFactor`）激活马赛克。这类材质会被放进监视列表，默认在 `WatchlistRecheckInterval`（2 秒）内重新读取属性值并处理；把该值调小即可更快响应，要零延迟则用 `DisableMethods` 拦截对应函数。

### 透明模式不生效

插件按以下顺序查找可用 Shader 创建透明材质：
1. `Universal Render Pipeline/Lit`（URP）
2. `HDRP/Lit` / `HD Render Pipeline/Lit`
3. `Standard`
4. `Standard (Specular setup)`
5. `Unlit/Transparent`
6. `Unlit/Color`
7. `Sprites/Default`

如果全部不可用（极端裁剪），Smart/Transparent 模式将降级为 Disable。

### 某个部位（例如男性性器官）去不了码，或者反而整个消失了

这是**两种失败模式同时存在**的典型症状，根因通常不是关键词没调好，而是这个部位的马赛克**长在它自己的材质/组件/Shader Pass 上**：

| 症状 | 机制 |
|------|------|
| 去不了码 | 马赛克是同材质追加的独立 Pass（如 `Hidden/LIDPatched/...` 的 `GrabPass` + `LID_MOSAIC` Pass）或组件字段（如 `LIDPenetrator.enableMosaic`），对象名 / 材质名 / Shader 名里**一个关键词都没有** ⇒ 名字维度全部落空 |
| 反而消失 / 失去形变 | 一旦靠名字维度匹配上并走 Smart/Transparent 替换材质槽或换普通 Shader，由于马赛克与器官本体及 LightID 形变**共用同一个材质与 Shader** ⇒ 本体一起透明或失去插入形变 |

排查顺序：

1. 按 `F11` 或 `F8` 导出场景，找到那个部位的 `GO / Material / Shader / Mesh`：
   ```
   [Demosaic Export] GO: MALE_penis | Material: Panis_Mat (Instance) | Shader: Hidden/LIDPatched/<hash>/Opaque | Mesh: MALE_penis
   ```
   Shader 名带 `LIDPatched` 就属于同材质内嵌马赛克（Pass 0~2 画器官与形变，Pass 3 `""` GrabPass，Pass 4 `"LID_MOSAIC"` 画网格马赛克）。
2. 按 `F9` 导出开关组件，确认字段现值与目标材质：
   ```
   [Demosaic Switch] PaconeSoft.LightID.LIDPenetrator on 'Penis' | enableMosaic=False* | ... | mat[0]=Penis-D.001 (Instance) shader=Hidden/LIDPatched/.../Opaque
   ```
3. 靠默认开启的 `EnableMaterialMosaicOff` + `EnableMosaicSwitchOff` 自动关掉材质内的 `LID_MOSAIC` Pass、无名 `GrabPass` 以及材质/组件属性即可 —— **不要**把 `LIDPatched` / 部位名加进 `ShaderNameKeywords` / `ObjectNameKeywords`，否则会把整个材质槽替换成透明，导致器官本体消失。

> 判断"码是烤在贴图里、还是运行时效果"：看该 Shader/组件有没有开关与尺寸参数（`_LID_MosaicMinPx` / `_LID_MosaicRatio`）或独立马赛克 Pass（`LID_MOSAIC`）。
> 只要存在这些属性或 Pass，就说明**贴图本身无码**，只是在渲染流水线末尾被追加的 Pass 像素化覆盖了，精准禁用对应 Pass 即可还原清晰贴图与形变。


### IL2CPP 不 Hook 材质 setter

IL2CPP 下 `Renderer` 的四个材质 setter（`material` / `sharedMaterial` / `materials` / `sharedMaterials`）**一律不 Hook**：
Harmony 给 il2cpp 原生方法装 detour 后，DMD 包装器"回原方法"的路径会再次落进同一 detour，形成无限递归并击穿线程栈保护页，
表现为进程级闪退（`Fatal error. AccessViolationException @ set_sharedMaterial`，catch 不住）。
因此 `EnableMaterialSetterHook` 在 IL2CPP 下会被跳过并打一行警告，动态材质变更改由 `SetActive` / `Instantiate` 事件与监视列表兜底。

### 日志里一条命中都没有，马赛克却还在（URP 全屏 Pass 型）

前四条路径全哑、F11 导出里也找不到任何带 `mosaic` 字样的对象/材质 —— 说明马赛克不在场景里，而在渲染回调里。
排查顺序：

1. 反查程序集里的静态类名（`Assembly-CSharp` 的 `#Strings` 堆搜 `mosaic`），找形如 `XxxMosaic` 的**静态类**
   （不是 MonoBehaviour —— `FindObjectsOfType` 永远拿不到它）；
2. 看它有没有 `ScriptableRenderPass` 嵌套类、`OnBeginCamera(ScriptableRenderContext, Camera)`、
   `RenderPipelineManager.beginCameraRendering` 订阅 —— 有就是本型；
3. 把类型全名与总开关成员填进 `StaticMosaicTypeNames` / `StaticMosaicSwitchMembers`，
   把每相机回调填进 `StaticMosaicBlockMethods`，日志会打印一行
   `已关闭静态马赛克系统: <类型> | 开关置 false: ... | 已拦截: ...`；
4. 若关掉回调后马赛克消失、但出现穿模/漏出，说明该回调还顺带做了遮挡处理（cutout），
   把 `StaticMosaicBlockMethods` 清空，只保留总开关归零即可。

### 日志里看不到输出

- `BepInEx/config/BepInEx.cfg` 的 `[Logging.Disk] AppendLog = false` 会让**每次启动都清空重写** `LogOutput.log`，上次导出的内容重启即消失；要留存改成 `true`。
- `[Logging.Disk] LogLevels` 默认不含 `Debug`，插件的 `LogDebug` 全部被丢弃；排查时把 `Debug` 加上。
- 排障期间可把 `InstantFlushing` 改成 `true`，硬崩时尾部日志不丢（平时保持 `false`，有性能开销）。



### IL2CPP 纹理检测默认关闭

IL2CPP 环境下 `GetTexturePropertyNameIDs` 可能触发 `AccessViolationException`，因此纹理名检测默认关闭（Mono 默认开启）。
需要靠纹理识别时，把 `Detection.EnableTextureDetection` 设为 `true` 并自行承担风险；更稳妥的做法是用材质名或 Shader 属性名替代。

## 项目结构

业务逻辑统一放在 `Demosaic.Core/`，两个变体通过 `<Compile Include="..\Demosaic.Core\**\*.cs" />` 链接同一份源码，
只在 `DEMOSAIC_IL2CPP` 条件下走各自的运行时分支（`TryCast`、`Il2CppReferenceArray`、事件委托类型等）。

| 文件 | 职责 |
|------|------|
| `Demosaic.Core/DemosaicEngine.cs` | 引擎主文件：生命周期、场景扫描（时间预算分批）、监视列表、事件钩子、Camera/Decal 检测、导出、Harmony 安装 |
| `Demosaic.Core/DemosaicEngine.Switch.cs` | 引擎 partial：组件开关归零（类型解析、实例缓存、字段反射计划） |
| `Demosaic.Core/DemosaicEngine.MaterialFix.cs` | 引擎 partial：材质马赛克属性归零、关键字关闭、同材质马赛克 Shader Pass（如 `LID_MOSAIC` + `GrabPass`）精准禁用 |
| `Demosaic.Core/DemosaicEngine.StaticSystem.cs` | 引擎 partial：静态马赛克系统关闭（静态总开关归零 + 每相机回调拦截，见“第五条处理路径”） |
| `Demosaic.Core/DemosaicEngine.Diagnostics.cs` | 引擎 partial：F8 候选扫描 / F9 开关导出 / 资源与门控诊断 |
| `Demosaic.Core/DemosaicSettings.cs` | 配置定义、关键词解析、旧版配置迁移 |
| `Demosaic.Core/MosaicDetector.cs` | 多维判定 + 全维度缓存 |
| `Demosaic.Core/MosaicProcessor.cs` | 四种处理模式 |
| `Demosaic.Core/TransparentMaterial.cs` | 透明材质工厂（URP/Built-in 兼容，永不主动销毁） |
| `Demosaic.Core/RuntimeInterop.cs` | 屏蔽 Mono / IL2CPP 类型差异 |
| `Demosaic.Core/SceneObjectFinder.cs`、`SafeInput.cs`、`DemosaicPatches.cs` | 场景查找 / 输入兼容 / Harmony 补丁 |
| `Demosaic-mono/demosaic-mono.cs`、`Demosaic-il2cpp/demosaic-il2cpp.cs` | 变体入口（各约 40 行） |

版本号唯一来源：根目录 `Directory.Build.props` 的 `DemosaicVersion`，构建时生成 `DemosaicVersion.g.cs`，
`[BepInPlugin]` 与程序集版本都取自它。


## 许可

MIT
