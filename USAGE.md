# UnityDemosaic 使用教程与配置手册

本手册涵盖安装部署、日常用法、烘焙贴图柔化与外部替换、全部配置项说明以及新游戏排障流程。

---

## 一、安装指南

### 1. 判断目标游戏的 Unity 后端

打开游戏根目录查看文件结构：
- 存在 `GameAssembly.dll` → **IL2CPP 游戏**
- 存在 `MonoBleedingEdge/` 且 `<游戏名>_Data/Managed/` 下有大量 `.dll` → **Mono 游戏**

### 2. 下载并安装 BepInEx 6

1. 访问 BepInEx 6 官方 Bleeding Edge 构建页：<https://builds.bepinex.dev/projects/bepinex_be>
2. 下载与游戏位数（通常 `win-x64`）及后端匹配的压缩包：
   - Mono 游戏：`BepInEx-Unity.Mono-win-x64-6.0.0-be.xxx.zip`
   - IL2CPP 游戏：`BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.xxx.zip`
3. 将压缩包全部内容解压到游戏根目录（与游戏 `.exe` 同级）。

### 3. 安装 Demosaic 插件

将对应变体的 DLL 放入 `<游戏根目录>/BepInEx/plugins/`：
- Mono 游戏：放入 `demosaic-mono.dll`
- IL2CPP 游戏：放入 `Demosaic.IL2CPP.dll`

### 4. 验证安装成功

启动游戏一次后，打开 `<游戏根目录>/BepInEx/LogOutput.log`，看到类似以下日志即表示加载正常：

```text
[Info   :  Demosaic] 透明材质创建成功，使用着色器: Universal Render Pipeline/Unlit
[Info   :  Demosaic] Demosaic 1.9.0 加载成功，处理模式: Smart
[Info   :  Demosaic] Harmony 补丁应用成功，已启用实时对象拦截。
```

首次启动会自动生成配置文件 `<游戏根目录>/BepInEx/config/demosaic.cfg`。

---

## 二、日常使用与热键

插件默认**开箱即用**，无需任何手工配置即可自动覆盖绝大多数常规马赛克、LightID 材质马赛克与 URP 静态全屏 Pass 马赛克。

| 默认热键 | 配置键 | 用途说明 |
|----------|--------|----------|
| `F10` | `ManualScanKey` | 画面出现漏码时按一次强制全场景重扫；同时会从磁盘热重载外部替换贴图 |
| `F11` | `ExportSceneKey` | 分帧流式导出当前场景 Renderer 的完整层级路径、激活态、材质、Shader、主贴图与 Mesh 到独立报告文件（导出中再按可取消） |
| `F8` | `ScanCandidatesKey` | 分帧全维诊断：输出运行时摘要、可疑对象、静态马赛克系统、贴图替换/柔化状态、URP RendererFeature、Decal、门控组件、Shader 变体与资产清单到独立报告文件（扫描中再按可取消） |
| `F9` | `ExportSwitchKey` | 导出实例开关组件、静态马赛克系统与已接管材质修复目标到独立报告文件 |
| `None`（关闭） | `TogglePluginKey` | 一键切换插件开关：关闭时自动恢复原材质/原贴图/原可见态，推荐设为 `F7` 实时对比效果 |

> - `F8`、`F9`、`F11` 的详细报告默认写入 `<游戏根目录>/BepInEx/plugins/Demosaic/Reports/`，控制台仅输出简洁摘要与文件路径，避免刷屏 `LogOutput.log`。
> - 即使按 `F7` 临时暂停了插件，`F8` / `F9` / `F11` 仍可正常触发，便于先还原有码原状再抓取原始马赛克特征。
> - 所有热键均仅在游戏窗口聚焦时响应并带有防抖保护；若与其他 Mod 冲突，在 `demosaic.cfg` 中修改对应 `KeyCode` 或改为 `None` 即可。

---

## 三、烘焙块状贴图柔化与外部热替换

部分游戏除了运行时马赛克外，其贴图本身在打包前就被降采样成了像素块（例如 32×32 放大到 2048×2048）。插件提供两级无改包方案：

### 方案 A：GPU 自动去块柔化（默认开启，零手工）

无需解包游戏资产或准备任何图片。当颜色贴图名命中 `BakedTextureSmoothKeywords`（默认 `pussy,vulva`，自动跳过法线与遮罩贴图）时，插件会在 GPU 上将贴图降采样到 `BakedTextureSmoothGridSize`（默认 `32`）去除硬方块台阶，再通过多级双线性滤波平滑放大并生成 Mipmap。

- 若柔化后仍见轻微方格感，可将 `BakedTextureSmoothGridSize` 调小（如 `24` 或 `16`）；
- 若觉得画面偏糊，可调大至 `48` 或 `64`，或将 `EnableBakedTextureSmooth` 设为 `false` 关闭。

### 方案 B：外部 PNG/JPG 按名热替换（优先级高于自动柔化）

如果已有重绘或烘焙好的高清贴图，无需重打包游戏主资源文件：

1. 将 `.png` / `.jpg` / `.jpeg` 放入 `<游戏根目录>/BepInEx/plugins/Demosaic/Textures/`（支持子目录分类存放，也可通过 `TextureOverrideDir` 自定义路径）。
2. 文件名与游戏内原贴图名保持一致（不含扩展名，不区分大小写），例如：
   - `Eku_pussy_Fair.png`
   - `Eku_pussy_Normal.png`
   - `selestia_pussy_Base color.png`
3. 色彩空间自动识别：名称或槽位含 `Normal`/`Bump`/`Mask`/`Rough`/`Metal`/`AO` 等自动走 Linear，其余走 sRGB；如需强制指定，可命名为 `<贴图名>.linear.png` 或 `<贴图名>.srgb.png`。
4. 游戏运行中修改磁盘上的 PNG 后，直接按 **`F10`** 即可热重载生效，无需重启游戏。

---

## 四、配置项参考（`BepInEx/config/demosaic.cfg`）

### `[General]` 通用设置

| 配置项 | 默认值 | 说明 |
|--------|--------|------|
| `EnablePlugin` | `true` | 插件总开关；运行时关闭会自动恢复已记录的原始材质、贴图与组件状态 |
| `RemoveMode` | `Smart` | `Smart`=仅透明化马赛克材质槽（推荐）；`Transparent`=整对象透明；`Disable`=隐藏对象；`Destroy`=销毁对象 |
| `TogglePluginKey` | `None` | 一键开关并对比有码/无码的热键 |
| `ManualScanKey` | `F10` | 手动全场景重扫 + 外部贴图热重载 |
| `ExportSceneKey` | `F11` | 导出场景 Renderer 信息 |
| `IncludeInactiveObjects` | `true` | 扫描时包含未激活对象，提前处理隐藏马赛克 |
| `DetectParentObjectNames` | `true` | 沿父节点链向上匹配对象名关键词 |
| `LogProcessedObjects` | `false` | 逐条打印处理日志（日常保持关闭，排障时打开） |

### `[Scan]` 扫描与性能设置

| 配置项 | 默认值 | 说明 |
|--------|--------|------|
| `PeriodicScanInterval` | `10` | 全场景周期重扫间隔（秒），`0` 禁用（大场景或低配机推荐设为 `0`） |
| `WatchlistRecheckInterval` | `2` | 监视列表复核间隔（秒），仅复查曾命中或带休眠马赛克属性的极少数对象 |
| `SceneLoadScanDelay` | `1.5` | 切场景后首次扫描延迟（秒） |
| `ScanBatchSize` | `500` | 单帧最多处理的 Renderer 数量 |
| `ScanTimeBudgetMs` | `2` | 分帧扫描单帧耗时预算（毫秒） |
| `ReverifyProcessedRenderers` | `true` | 复核已处理 Renderer，防止游戏将材质改回马赛克 |
| `EnableRealtimeObjectHook` | `true` | 启用 `SetActive`/`Instantiate` 实时拦截；纯静态 Pass 型游戏可关闭以进一步减负 |

### `[Detection]` 检测关键词

| 配置项 | 默认值 | 说明 |
|--------|--------|------|
| `ObjectNameKeywords` | `mosaic,censor,...` | GameObject 名关键词（逗号分隔，子串匹配） |
| `MaterialNameKeywords` | `mosaic,censor,...` | 材质名关键词 |
| `ShaderNameKeywords` | `mosaic,pixelate,...` | Shader 名关键词（勿填入与本体共用的 `LIDPatched`） |
| `MeshNameKeywords` | `censor,mosaic,...` | Mesh 名关键词 |
| `TextureKeywords` | `mosaic,censor,censored,mozaic` | 纹理名关键词 |
| `ComponentNameKeywords` | *(空)* | 挂载组件类型名关键词 |
| `ShaderPropertyKeywords` | `_PixelSize,_BlockSize,_MosaicFactor,...` | 激活态数值属性名关键词 |
| `ShaderPropertyValueThreshold` | `0` | 数值属性大于此值才判为有码（`<=` 视为休眠态并加入监视列表） |
| `ExclusionKeywords` | *(空)* | 白名单排除词，对象名或父节点名命中时跳过（用于修复误伤） |
| `EnableTextureDetection` | Mono `true` / IL2CPP `false` | 是否启用纹理名检测 |

### `[Advanced]` 高级去码与诊断

| 配置项 | 默认值 | 说明 |
|--------|--------|------|
| `EnableCameraEffectDetection` | `true` | 禁用 Camera 后处理脚本、URP `ScriptableRendererFeature` 与 Built-in `CommandBuffer` |
| `CameraEffectKeywords` | `mosaic,censor,pixelat,...` | 相机后处理关键词 |
| `EnableDecalDetection` | `true` | 禁用马赛克 `Projector` 与 URP `DecalProjector` |
| `EnableUiMosaicDetection` | `true` | 禁用名称或材质命中的 UGUI / Canvas 覆盖层 |
| `EnableMaterialSetterHook` | `true` | 实时捕获材质赋值（仅 Mono 生效，IL2CPP 自动跳过） |
| `EnableMosaicSwitchOff` | `true` | 关闭组件字段型马赛克开关（如 `LIDPenetrator`） |
| `MosaicSwitchComponentTypes` | `LIDPenetrator` | 开关组件类型名关键词 |
| `MosaicSwitchFieldKeywords` | `enableMosaic,mosaicRatio,...` | 组件上要归零的字段/属性关键词 |
| `MosaicSwitchApplyMethods` | `ApplyToMaterial,...` | 改完开关后调用的同步方法名 |
| `MosaicSwitchColorAlpha` | `0` | 颜色型马赛克属性目标 Alpha |
| `MosaicSwitchRecheckInterval` | `1` | 组件开关与材质属性复查间隔（秒） |
| `EnableMaterialMosaicOff` | `true` | 原地归零材质与 MPB 属性、关闭马赛克 Pass 与 LightID 变形 |
| `MosaicMaterialPropertyKeywords` | `mosaic,censor,pixelate` | 材质原地修复的属性名/Pass 名关键词 |
| `MosaicMaterialShaderKeywords` | *(空)* | 限定材质原地修复仅作用于指定 Shader（留空=不限） |
| `EnableMosaicKeywordOff` | `true` | 同步关闭局部与全局马赛克 Shader Keyword |
| `EnableStaticMosaicOff` | `true` | 关闭静态类 + URP 全屏 Pass 型马赛克系统 |
| `EnableStaticMosaicAutoDiscover` | `true` | 按「静态类 + 短名关键词 + URP 回调签名」通用自动发现 |
| `StaticMosaicAutoTypePatterns` | `GenitalMosaic,Mosaic,Censor,Moza,Pixelat` | 静态系统自动发现短名关键词 |
| `StaticMosaicTypeNames` | *(空)* | 静态系统显式类型全名（仅非标准签名或混淆类名时兜底填写） |
| `StaticMosaicSwitchMembers` | `Enabled` | 要强制置 `false` 的静态 bool 开关成员名 |
| `StaticMosaicBlockMethods` | `OnBeginCamera,OnBeginCameraRendering,OnBeginContextRendering` | 显式拦截的静态方法名 |
| `StaticMosaicRecheckInterval` | `1` | 静态开关复查间隔（无开关成员时自动停止轮询） |
| `EnableTextureOverride` | `true` | 启用外部贴图按名热替换 |
| `TextureOverrideDir` | *(空)* | 外部贴图目录（留空=插件同级 `Demosaic/Textures/`） |
| `EnableBakedTextureSmooth` | `true` | 启用烘焙块状贴图 GPU 自动去块柔化 |
| `BakedTextureSmoothKeywords` | `pussy,vulva` | 需要 GPU 去块柔化的颜色贴图关键词 |
| `BakedTextureSmoothGridSize` | `32` | GPU 去块柔化基础网格尺寸（8~256） |
| `DisableMethods` | `false` | 【慎用/需重启】按方法名拦截返回 `void` 的马赛克函数 |
| `ScanCandidatesKey` / `ExportSwitchKey` | `F8` / `F9` | 诊断热键 |

---

## 五、新游戏排障与常见问题

### 1. 马赛克没有自动去掉怎么排查？
1. 进入有马赛克的画面，先按 **`F8`**，再按 **`F11`**，然后查看 `BepInEx/LogOutput.log`。
2. 在 `[Demosaic Scan]` / `[Demosaic Export]` 中根据层级路径 `GO: Root/.../Node` 找到马赛克对象、材质或 Shader 名。
3. 根据类型对症填配置后按 **`F10`** 测试：
   - 独立马赛克物件/材质槽 → 关键词填入 `ObjectNameKeywords` / `MaterialNameKeywords` / `ShaderNameKeywords`；
   - 与器官共用材质的属性型马赛克 → 填入 `MosaicMaterialPropertyKeywords`（**不要**填进 `ShaderNameKeywords`，否则会把本体一起变透明）；
   - URP 全屏 Pass 型且命名特殊 → 短名关键词填入 `StaticMosaicAutoTypePatterns`，或将全名填入 `StaticMosaicTypeNames`。

### 2. 角色衣服、器官或界面被误透明化怎么办？
1. 打开 `LogProcessedObjects = true` 或按 `F11` 查看被误伤对象的名称/父节点路径。
2. 将该对象的特征词填入 `ExclusionKeywords`（白名单），保存后按 `F10` 或切场景即可。

### 3. 大型场景如何进一步降低 CPU / 内存占用？
- 将 `PeriodicScanInterval` 设为 `0`（关闭 10 秒全场景重扫，仅保留切场景扫描、实时拦截与监视列表）；
- 若目标游戏属于纯静态 URP 全屏 Pass 型（日志显示 `已关闭静态马赛克系统` 且场景内无对象型马赛克），可将 `EnableRealtimeObjectHook` 设为 `false`，彻底消除对象池 `SetActive` 回调开销。
