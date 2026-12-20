using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx.Configuration;
using BepInEx.Logging;
using UnityEngine;

namespace DemosaicPlugin
{
    /// <summary>
    /// 配置定义（Mono / IL2CPP 共用同一套节名与默认值）。
    /// 旧版本的配置键会在首次加载时自动迁移，用户手改过的值不会丢。
    /// </summary>
    internal sealed class DemosaicSettings
    {
        private const string SectionGeneral = "General";
        private const string SectionScan = "Scan";
        private const string SectionDetection = "Detection";
        private const string SectionAdvanced = "Advanced";

        /// <summary>Shader 属性生效阈值的配置键，引擎在热重载时需要按名识别。</summary>
        public const string ShaderPropertyThresholdKey = "ShaderPropertyValueThreshold";
        private const int CurrentConfigSchemaVersion = 2;

        private readonly ConfigFile _config;
        private readonly ManualLogSource _log;

        public ConfigEntry<bool> EnablePlugin;
        public ConfigEntry<RemoveMode> RemoveModeEntry;
        public ConfigEntry<KeyCode> TogglePluginKey;
        public ConfigEntry<KeyCode> ManualScanKey;
        public ConfigEntry<KeyCode> ExportSceneKey;
        public ConfigEntry<bool> IncludeInactiveObjects;
        public ConfigEntry<bool> DetectParentObjectNames;
        public ConfigEntry<bool> LogProcessedObjects;

        public ConfigEntry<float> PeriodicScanInterval;
        public ConfigEntry<float> WatchlistRecheckInterval;
        public ConfigEntry<float> SceneLoadScanDelay;
        public ConfigEntry<int> ScanBatchSize;
        public ConfigEntry<float> ScanTimeBudgetMs;
        public ConfigEntry<bool> ReverifyProcessedRenderers;
        public ConfigEntry<bool> EnableRealtimeObjectHook;

        public ConfigEntry<string> ObjectNameKeywords;
        public ConfigEntry<string> MaterialNameKeywords;
        public ConfigEntry<string> ShaderNameKeywords;
        public ConfigEntry<string> MeshNameKeywords;
        public ConfigEntry<string> TextureKeywords;
        public ConfigEntry<string> ComponentNameKeywords;
        public ConfigEntry<string> ShaderPropertyKeywords;
        public ConfigEntry<float> ShaderPropertyValueThreshold;
        public ConfigEntry<string> ExclusionKeywords;
        public ConfigEntry<bool> EnableTextureDetection;

        public ConfigEntry<bool> DisableMethods;
        public ConfigEntry<string> MethodDisableKeywords;
        public ConfigEntry<string> MethodExcludeKeywords;
        public ConfigEntry<string> MethodPatchTargetAssemblies;
        public ConfigEntry<bool> EnableCameraEffectDetection;
        public ConfigEntry<string> CameraEffectKeywords;
        public ConfigEntry<bool> EnableDecalDetection;
        public ConfigEntry<bool> EnableUiMosaicDetection;
        public ConfigEntry<bool> EnableTextureOverride;
        public ConfigEntry<string> TextureOverrideDir;
        public ConfigEntry<bool> EnableBakedTextureSmooth;
        public ConfigEntry<string> BakedTextureSmoothKeywords;
        public ConfigEntry<int> BakedTextureSmoothGridSize;
        public ConfigEntry<bool> EnableMaterialSetterHook;
        public ConfigEntry<int> ConfigSchemaVersion;
        public ConfigEntry<bool> EnableMosaicSwitchOff;
        public ConfigEntry<string> MosaicSwitchComponentTypes;
        public ConfigEntry<string> MosaicSwitchFieldKeywords;
        public ConfigEntry<string> MosaicSwitchApplyMethods;
        public ConfigEntry<float> MosaicSwitchColorAlpha;
        public ConfigEntry<float> MosaicSwitchRecheckInterval;
        public ConfigEntry<KeyCode> ExportSwitchKey;
        public ConfigEntry<KeyCode> ScanCandidatesKey;
        public ConfigEntry<string> MosaicGateMemberKeywords;
        public ConfigEntry<bool> EnableMaterialMosaicOff;
        public ConfigEntry<string> MosaicMaterialPropertyKeywords;
        public ConfigEntry<string> MosaicMaterialShaderKeywords;
        public ConfigEntry<bool> MosaicForceRepatch;
        public ConfigEntry<bool> EnableMosaicKeywordOff;
        public ConfigEntry<bool> EnableStaticMosaicOff;
        public ConfigEntry<bool> EnableStaticMosaicAutoDiscover;
        public ConfigEntry<string> StaticMosaicAutoTypePatterns;
        public ConfigEntry<string> StaticMosaicTypeNames;
        public ConfigEntry<string> StaticMosaicSwitchMembers;
        public ConfigEntry<string> StaticMosaicBlockMethods;
        public ConfigEntry<float> StaticMosaicRecheckInterval;

        // 解析后的关键词缓存（避免每次判定都 Split）
        public string[] ObjectKeywordArray;
        public string[] MaterialKeywordArray;
        public string[] ShaderKeywordArray;
        public string[] MeshKeywordArray;
        public string[] TextureKeywordArray;
        public string[] ComponentKeywordArray;
        public string[] ShaderPropertyKeywordArray;
        public string[] ExclusionKeywordArray;
        public string[] MethodDisableKeywordArray;
        public string[] MethodExcludeKeywordArray;
        public string[] CameraEffectKeywordArray;
        public string[] MosaicSwitchTypeKeywordArray;
        public string[] MosaicSwitchFieldKeywordArray;
        public string[] MosaicSwitchMethodArray;
        public string[] MosaicGateMemberArray;
        public string[] MosaicMaterialPropertyArray;
        public string[] MosaicMaterialShaderArray;
        public string[] StaticMosaicTypeNameArray;
        public string[] StaticMosaicAutoTypePatternArray;
        public string[] StaticMosaicSwitchMemberArray;
        public string[] StaticMosaicBlockMethodArray;
        public string[] BakedTextureSmoothKeywordArray;

        private DemosaicSettings(ConfigFile config, ManualLogSource log)
        {
            _config = config;
            _log = log;
        }

        public static DemosaicSettings Bind(ConfigFile config, ManualLogSource log)
        {
            var settings = new DemosaicSettings(config, log);
            // 必须在 BindAll() 之前快照磁盘上的旧配置，并暂时关闭 SaveOnConfigSet，
            // 避免 50+ 次 Bind() 触发 50+ 次同步落盘 I/O 以及提前写出新键短路迁移。
            var legacySnapshot = settings.ReadLegacySnapshot();
            bool prevSaveOnConfigSet = config.SaveOnConfigSet;
            config.SaveOnConfigSet = false;
            try
            {
                settings.BindAll();
                settings.ImportLegacyValues(legacySnapshot);
                settings.UpgradeSchemaDefaults(legacySnapshot);
            }
            finally
            {
                config.SaveOnConfigSet = prevSaveOnConfigSet;
            }

            try
            {
                config.Save();
            }
            catch (Exception ex)
            {
                log?.LogWarning($"保存配置文件失败（将继续使用内存配置）: {ex.Message}");
            }

            settings.RefreshKeywords();
            return settings;
        }

        private static ConfigDescription Desc(string description, AcceptableValueBase acceptableValues = null)
        {
            return new ConfigDescription(description, acceptableValues);
        }

        private void BindAll()
        {
            // ── 通用设置 ──
            EnablePlugin = _config.Bind(SectionGeneral, "EnablePlugin", true,
                Desc("总开关：是否启用去马赛克插件。支持运行中改配置热开关。"));
            RemoveModeEntry = _config.Bind(SectionGeneral, "RemoveMode", RemoveMode.Smart,
                Desc("去码模式（推荐 Smart）：Smart=仅替换马赛克材质槽并保留本体，Transparent=整对象透明，Disable=隐藏对象，Destroy=销毁对象（可能引发报错）。"));
            TogglePluginKey = _config.Bind(SectionGeneral, "TogglePluginKey", KeyCode.None,
                Desc("一键开关插件并恢复/重新去码的对比热键（默认 None 禁用；可设为如 F7 快速对比有码/无码效果）。"));
            ManualScanKey = _config.Bind(SectionGeneral, "ManualScanKey", KeyCode.F10,
                Desc("手动触发全场景重扫的热键（画面出现漏码时按一次）。若与其他插件冲突可改为其他 KeyCode 或 None 禁用。"));
            ExportSceneKey = _config.Bind(SectionGeneral, "ExportSceneKey", KeyCode.F11,
                Desc("导出当前场景全部 Renderer/Material/Shader/Mesh 列表到 LogOutput.log，用于排查未知马赛克关键词。"));
            IncludeInactiveObjects = _config.Bind(SectionGeneral, "IncludeInactiveObjects", true,
                Desc("全场景扫描时是否包含未激活对象（建议保持 true，以便提前处理隐藏的马赛克物件）。"));
            DetectParentObjectNames = _config.Bind(SectionGeneral, "DetectParentObjectNames", true,
                Desc("是否沿父节点链向上检查名称关键词（适配马赛克挂在父节点命名下的游戏）。"));
            LogProcessedObjects = _config.Bind(SectionGeneral, "LogProcessedObjects", false,
                Desc("是否逐条打印每个被处理的对象日志（排障时临时打开，平时关闭以保持日志清爽）。"));

            // ── 扫描与性能设置 ──
            PeriodicScanInterval = _config.Bind(SectionScan, "PeriodicScanInterval", 10f,
                Desc("全场景周期重扫间隔（秒）。0=关闭周期全扫（仅靠切场景扫描+激活拦截+监视列表，最省 CPU，适合大场景或低配机）。",
                    new AcceptableValueRange<float>(0f, 120f)));
            WatchlistRecheckInterval = _config.Bind(SectionScan, "WatchlistRecheckInterval", 2f,
                Desc("监视列表复核间隔（秒，0=禁用）。仅复查曾命中马赛克或带休眠属性的极少数对象，开销极低，用于防止马赛克复发。",
                    new AcceptableValueRange<float>(0f, 30f)));
            SceneLoadScanDelay = _config.Bind(SectionScan, "SceneLoadScanDelay", 1.5f,
                Desc("切换场景后首次全量扫描的延迟时间（秒），给游戏留出动态生成角色的缓冲期。",
                    new AcceptableValueRange<float>(0f, 15f)));
            ScanBatchSize = _config.Bind(SectionScan, "ScanBatchSize", 500,
                Desc("分帧扫描时单帧最多处理的 Renderer 数量（与单帧耗时预算共同限制卡顿）。",
                    new AcceptableValueRange<int>(50, 5000)));
            ScanTimeBudgetMs = _config.Bind(SectionScan, "ScanTimeBudgetMs", 2f,
                Desc("分帧扫描单帧耗时上限（毫秒），默认 2ms 几乎不影响帧率；若追求更快扫完可适当调大至 4~6。",
                    new AcceptableValueRange<float>(0.5f, 16f)));
            ReverifyProcessedRenderers = _config.Bind(SectionScan, "ReverifyProcessedRenderers", true,
                Desc("周期扫描时是否复核已处理过的 Renderer，防止游戏把材质重新切回马赛克。"));
            EnableRealtimeObjectHook = _config.Bind(SectionScan, "EnableRealtimeObjectHook", true,
                Desc("是否启用 GameObject.SetActive / Instantiate 实时对象拦截。纯静态 Pass 型游戏（如 INWATCH/Roshutsu_H）可关闭以进一步降低对象池开销。"));

            // ── 检测关键词设置（逗号分隔，不区分大小写，子串匹配） ──
            ObjectNameKeywords = _config.Bind(SectionDetection, "ObjectNameKeywords",
                "mosaic,censor,censored,pixelate,pixelated,mozic,mazic,mozaic,mozaik,moza",
                Desc("GameObject 对象名关键词（逗号分隔，子串匹配）。注意避免填入过短的通用词导致误伤角色本体。"));
            MaterialNameKeywords = _config.Bind(SectionDetection, "MaterialNameKeywords",
                "mosaic,censor,censored,pixelate,pixelated,mozic,mazic,mozaic,mozaik,moza",
                Desc("材质名关键词（逗号分隔）。已避开宽泛的 pixel，防止误伤像素风/PixelLit/PixelFont 等正常材质。"));
            ShaderNameKeywords = _config.Bind(SectionDetection, "ShaderNameKeywords",
                "mosaic,pixelate,pixelated,censor,moza,mozic,mazic,mozaic,mozaik",
                Desc("Shader 名关键词（逗号分隔）。注意：不要将 LIDPatched 等同时渲染本体的 Shader 填入此处，此类应交由下方组件开关/材质修复处理。"));
            MeshNameKeywords = _config.Bind(SectionDetection, "MeshNameKeywords",
                "censor,censored,mosaic,pixelate,pixelated,moza,mozic,mazic,mozaic,mozaik",
                Desc("网格（Mesh）名关键词（逗号分隔）。Smart 模式下仅网格名命中不会触发整对象全透明回退，以防误伤。"));
            TextureKeywords = _config.Bind(SectionDetection, "TextureKeywords",
                "mosaic,censor,censored,mozaic",
                Desc("材质引用纹理（Texture）名关键词（逗号分隔），需开启 EnableTextureDetection 生效。"));
            ComponentNameKeywords = _config.Bind(SectionDetection, "ComponentNameKeywords", "",
                Desc("挂载组件类型名关键词（逗号分隔，默认留空以节省开销）。仅当马赛克无名称/材质特征但挂有专属脚本时填写。"));
            ShaderPropertyKeywords = _config.Bind(SectionDetection, "ShaderPropertyKeywords",
                "_PixelSize,_BlockSize,_MosaicFactor,_MosaicSize,_MosaicScale,_MosaicStrength,_MosaicIntensity,_MosaicAmount",
                Desc("Shader 数值属性名关键词（逗号分隔）。只有属性值大于 ShaderPropertyValueThreshold 时才判定为激活态马赛克。"));
            ShaderPropertyValueThreshold = _config.Bind(SectionDetection, ShaderPropertyThresholdKey, 0f,
                Desc("Shader 数值属性判定为有码的阈值（> 此值才生效；<= 此值视为休眠态并加入监视列表）。",
                    new AcceptableValueRange<float>(0f, 100f)));
            ExclusionKeywords = _config.Bind(SectionDetection, "ExclusionKeywords", "",
                Desc("白名单排除词（逗号分隔）。对象名或父节点名命中此处将直接跳过，用于修复个别游戏的误伤。"));
#if DEMOSAIC_IL2CPP
            EnableTextureDetection = _config.Bind(SectionDetection, "EnableTextureDetection", false,
                Desc("是否启用纹理名检测（IL2CPP 下遍历纹理属性有一定 interop 开销，默认关闭；常规维度漏码时再开启）。"));
#else
            EnableTextureDetection = _config.Bind(SectionDetection, "EnableTextureDetection", true,
                Desc("是否启用纹理名检测。"));
#endif

            // ── 高级与特殊马赛克系统设置 ──
            EnableCameraEffectDetection = _config.Bind(SectionAdvanced, "EnableCameraEffectDetection", true,
                Desc("启用相机后处理马赛克检测：自动禁用挂在 Camera 上的后处理脚本，以及 URP 全屏 ScriptableRendererFeature。"));
            CameraEffectKeywords = _config.Bind(SectionAdvanced, "CameraEffectKeywords",
                "mosaic,censor,pixelat,moza,mozic,mazic,mozaic,mozaik",
                Desc("相机后处理组件及 URP ScriptableRendererFeature 的名称/类型关键词（逗号分隔）。"));
            EnableDecalDetection = _config.Bind(SectionAdvanced, "EnableDecalDetection", true,
                Desc("禁用材质命中马赛克规则的 Built-in Projector 与 URP DecalProjector 贴花。"));
            EnableUiMosaicDetection = _config.Bind(SectionAdvanced, "EnableUiMosaicDetection", true,
                Desc("禁用名称或材质命中马赛克规则的 UGUI / Canvas 覆盖层（适配 2D / Live2D / Spine 类游戏）。"));
            EnableTextureOverride = _config.Bind(SectionAdvanced, "EnableTextureOverride", true,
                Desc("启用外部贴图按名热替换（适配贴图烘焙型马赛克）：目录为空时零开销；修改 PNG 后按 F10 即可热重载。"));
            TextureOverrideDir = _config.Bind(SectionAdvanced, "TextureOverrideDir", "",
                Desc("外部替换贴图目录（留空=插件同级 Demosaic/Textures；支持子目录与 .png/.jpg，文件名与游戏贴图同名即可，支持 .linear.png/.srgb.png 后缀）。"));
            EnableBakedTextureSmooth = _config.Bind(SectionAdvanced, "EnableBakedTextureSmooth", true,
                Desc("启用烘焙块状贴图 GPU 自动柔化去块：对无外部替换 PNG 但命中关键词的颜色贴图，在 GPU 上降采样+多级双线性平滑消除硬方格。"));
            BakedTextureSmoothKeywords = _config.Bind(SectionAdvanced, "BakedTextureSmoothKeywords", "pussy,vulva",
                Desc("需要自动 GPU 去块柔化的贴图名关键词（逗号分隔，自动跳过法线与遮罩贴图）。"));
            BakedTextureSmoothGridSize = _config.Bind(SectionAdvanced, "BakedTextureSmoothGridSize", 32,
                Desc("GPU 去块柔化的基础网格尺寸（像素，越小柔化越强；INWATCH 的 32×32 块状贴图推荐 32）。",
                    new AcceptableValueRange<int>(8, 256)));
            EnableMaterialSetterHook = _config.Bind(SectionAdvanced, "EnableMaterialSetterHook", true,
                Desc("实时拦截 Renderer 材质赋值事件（仅 Mono 生效；IL2CPP 下因运行时递归限制会自动跳过并由监视列表兜底）。"));
            ConfigSchemaVersion = _config.Bind(SectionAdvanced, "ConfigSchemaVersion", CurrentConfigSchemaVersion,
                Desc("内部配置架构版本号，用于升级时增量合入新增默认关键词（不覆盖用户自定义值），请勿手动修改。"));

            DisableMethods = _config.Bind(SectionAdvanced, "DisableMethods", false,
                Desc("【慎用/需重启】按方法名 Harmony 拦截马赛克相关函数。可能误伤游戏逻辑，仅在常规去码全部失效时开启。"));
            MethodDisableKeywords = _config.Bind(SectionAdvanced, "MethodDisableKeywords", "mosaic,censor,moza",
                Desc("【需重启】方法名拦截关键词（逗号分隔），仅拦截返回 void 的方法。"));
            MethodExcludeKeywords = _config.Bind(SectionAdvanced, "MethodExcludeKeywords",
                "remove,destroy,clear,disable,hide,off,delete,undo,stop,cancel",
                Desc("【需重启】方法拦截排除词（逗号分隔），避免误拦游戏自带的去码/清理方法。"));
            MethodPatchTargetAssemblies = _config.Bind(SectionAdvanced, "MethodPatchTargetAssemblies", "Assembly-CSharp",
                Desc("【需重启】方法拦截扫描的目标程序集名（逗号分隔，如 Assembly-CSharp,LightIDSystem）。"));

            EnableMosaicSwitchOff = _config.Bind(SectionAdvanced, "EnableMosaicSwitchOff", true,
                Desc("关闭组件字段型马赛克开关（如 LightID/LIDPenetrator）：仅修改字段值而不替换材质槽，避免把本体一起隐藏。"));
            MosaicSwitchComponentTypes = _config.Bind(SectionAdvanced, "MosaicSwitchComponentTypes", "LIDPenetrator",
                Desc("马赛克开关组件类型名关键词（逗号分隔）。未在当前游戏找到该类时，前 30 秒后会自动停止扫描，零常驻开销。"));
            MosaicSwitchFieldKeywords = _config.Bind(SectionAdvanced, "MosaicSwitchFieldKeywords",
                "enableMosaic,useMosaic,showMosaic,isMosaic,mosaicEnable,mosaicMode,mosaicRatio,mosaicMinPx,mosaicColor,enableCensor,censorEnable",
                Desc("组件上要归零/关闭的字段或属性名关键词（逗号分隔，支持 bool/float/int/Color/Enum）。"));
            MosaicSwitchApplyMethods = _config.Bind(SectionAdvanced, "MosaicSwitchApplyMethods",
                "ApplyToMaterial,ApplyToMaterials,ApplyMosaic,UpdateMosaic,RefreshMosaic",
                Desc("修改组件开关后尝试调用的同步方法名（逗号分隔，支持无参方法及单 bool 参数方法）。"));
            MosaicSwitchColorAlpha = _config.Bind(SectionAdvanced, "MosaicSwitchColorAlpha", 0f,
                Desc("组件/材质马赛克颜色属性的目标 Alpha 值（通常为 0 完全透明）。",
                    new AcceptableValueRange<float>(0f, 1f)));
            MosaicSwitchRecheckInterval = _config.Bind(SectionAdvanced, "MosaicSwitchRecheckInterval", 1f,
                Desc("组件开关与材质属性修复的复查间隔（秒，0=禁用），用于压回游戏重新写入的马赛克参数。",
                    new AcceptableValueRange<float>(0f, 30f)));
            MosaicForceRepatch = _config.Bind(SectionAdvanced, "MosaicForceRepatch", false,
                Desc("【实验项】修改组件开关后短暂禁用再启用一次该组件，迫使某些缓存型组件重新推送材质。"));

            EnableMaterialMosaicOff = _config.Bind(SectionAdvanced, "EnableMaterialMosaicOff", true,
                Desc("原地归零材质上的马赛克数值属性、关闭马赛克关键字，并针对命中马赛克 Pass/LID 的材质禁用对应 Pass。"));
            MosaicMaterialPropertyKeywords = _config.Bind(SectionAdvanced, "MosaicMaterialPropertyKeywords",
                "mosaic,censor,pixelate",
                Desc("材质上要归零的属性名与要禁用的 Pass 名关键词（逗号分隔）。"));
            MosaicMaterialShaderKeywords = _config.Bind(SectionAdvanced, "MosaicMaterialShaderKeywords", "",
                Desc("限定材质属性修复仅作用于 Shader 名含此关键词的材质（留空=不限制所有 Shader）。"));
            EnableMosaicKeywordOff = _config.Bind(SectionAdvanced, "EnableMosaicKeywordOff", true,
                Desc("在归零材质马赛克属性时，同步关闭对应的局部与全局 Shader Keyword。"));

            EnableStaticMosaicOff = _config.Bind(SectionAdvanced, "EnableStaticMosaicOff", true,
                Desc("关闭整局共用的静态马赛克系统（如 URP 全屏 RenderGraph Pass 型：RosyutsuH.GenitalMosaic、InWatch.Rendering.GenitalMosaic）。"));
            EnableStaticMosaicAutoDiscover = _config.Bind(SectionAdvanced, "EnableStaticMosaicAutoDiscover", true,
                Desc("自动发现静态马赛克系统：按类型短名匹配 + URP 每相机回调签名识别，无需填写游戏命名空间前缀。"));
            StaticMosaicAutoTypePatterns = _config.Bind(SectionAdvanced, "StaticMosaicAutoTypePatterns", "GenitalMosaic,Mosaic,Censor,Moza,Pixelat",
                Desc("自动发现匹配的类型短名关键词（逗号分隔，不区分大小写，不含命名空间）。只接受「静态类 + 含 (ScriptableRenderContext, Camera/List<Camera>) 静态回调」的候选。"));
            StaticMosaicTypeNames = _config.Bind(SectionAdvanced, "StaticMosaicTypeNames", "",
                Desc("静态马赛克系统的显式类型全名（逗号分隔，默认留空；常规情况由上方自动发现通用命中，仅在非标准回调签名或混淆类名时作为兜底填写）。"));
            StaticMosaicSwitchMembers = _config.Bind(SectionAdvanced, "StaticMosaicSwitchMembers", "Enabled",
                Desc("静态类上要强制置为 false 的静态 bool 属性/字段名（逗号分隔）。无此成员的实现（如 INWATCH）只靠方法拦截生效。"));
            StaticMosaicBlockMethods = _config.Bind(SectionAdvanced, "StaticMosaicBlockMethods", "OnBeginCamera,OnBeginCameraRendering,OnBeginContextRendering",
                Desc("静态类上要整段跳过（Harmony Prefix 拦截）的静态方法名（逗号分隔，典型为每相机渲染回调）。"));
            StaticMosaicRecheckInterval = _config.Bind(SectionAdvanced, "StaticMosaicRecheckInterval", 1f,
                Desc("静态马赛克开关复查间隔（秒，0=禁用），用于压回游戏切场景时重新打开的静态总开关。",
                    new AcceptableValueRange<float>(0f, 30f)));

            ScanCandidatesKey = _config.Bind(SectionAdvanced, "ScanCandidatesKey", KeyCode.F8,
                Desc("诊断热键：扫描并导出场景中所有可疑马赛克资产/Shader/UI/门控组件到日志（用于排查新游戏）。"));
            ExportSwitchKey = _config.Bind(SectionAdvanced, "ExportSwitchKey", KeyCode.F9,
                Desc("诊断热键：导出已命中开关组件的全部字段/属性现值及目标材质到日志。"));
            MosaicGateMemberKeywords = _config.Bind(SectionAdvanced, "MosaicGateMemberKeywords",
                "UpdateMosaicVisibility,mosaicRenderers,mosaicScanned,overrideShaderParameters",
                Desc("F8 诊断扫描定位马赛克门控脚本时匹配的成员名关键词（逗号分隔）。"));
        }

        public void RefreshKeywords()
        {
            ObjectKeywordArray = ParseCompact(ObjectNameKeywords.Value);
            MaterialKeywordArray = ParseCompact(MaterialNameKeywords.Value);
            ShaderKeywordArray = ParseCompact(ShaderNameKeywords.Value);
            MeshKeywordArray = ParseCompact(MeshNameKeywords.Value);
            TextureKeywordArray = ParseCompact(TextureKeywords.Value);
            ComponentKeywordArray = ParseCompact(ComponentNameKeywords.Value);
            ShaderPropertyKeywordArray = ParseCompact(ShaderPropertyKeywords.Value);
            ExclusionKeywordArray = ParseCompact(ExclusionKeywords.Value);
            MethodDisableKeywordArray = ParseCompact(MethodDisableKeywords.Value);
            MethodExcludeKeywordArray = ParseCompact(MethodExcludeKeywords.Value);
            CameraEffectKeywordArray = ParseCompact(CameraEffectKeywords.Value);
            MosaicSwitchTypeKeywordArray = ParseCompact(MosaicSwitchComponentTypes.Value);
            MosaicSwitchFieldKeywordArray = ParseCompact(MosaicSwitchFieldKeywords.Value);
            MosaicSwitchMethodArray = Parse(MosaicSwitchApplyMethods.Value);
            MosaicGateMemberArray = ParseCompact(MosaicGateMemberKeywords.Value);
            MosaicMaterialPropertyArray = ParseCompact(MosaicMaterialPropertyKeywords.Value);
            MosaicMaterialShaderArray = ParseCompact(MosaicMaterialShaderKeywords.Value);
            StaticMosaicTypeNameArray = Parse(StaticMosaicTypeNames.Value);
            StaticMosaicAutoTypePatternArray = ParseCompact(StaticMosaicAutoTypePatterns.Value);
            StaticMosaicSwitchMemberArray = ParseCompact(StaticMosaicSwitchMembers.Value);
            StaticMosaicBlockMethodArray = Parse(StaticMosaicBlockMethods.Value);
            BakedTextureSmoothKeywordArray = ParseCompact(BakedTextureSmoothKeywords.Value);
        }

        public static string[] Parse(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
            var parts = raw.Split(',');
            var result = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                var trimmed = parts[i].Trim();
                if (trimmed.Length > 0) result.Add(trimmed);
            }
            return result.ToArray();
        }

        /// <summary>
        /// 解析用于不区分大小写子串匹配的关键词列表：去重并剔除被更短关键词包含的冗余超串
        /// （例如同时存在 "moza" 与 "mozaic" 时仅保留 "moza"，语义等价但显著减少匹配次数）。
        /// </summary>
        public static string[] ParseCompact(string raw)
        {
            var parsed = Parse(raw);
            if (parsed.Length <= 1) return parsed;

            // 按长度升序排列，确保短词优先保留
            Array.Sort(parsed, (a, b) => a.Length.CompareTo(b.Length));
            var compact = new List<string>(parsed.Length);
            for (int i = 0; i < parsed.Length; i++)
            {
                var candidate = parsed[i];
                bool covered = false;
                for (int j = 0; j < compact.Count; j++)
                {
                    if (candidate.IndexOf(compact[j], StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        covered = true;
                        break;
                    }
                }
                if (!covered) compact.Add(candidate);
            }
            return compact.ToArray();
        }

        /// <summary>
        /// 迁移 1.5.0 及更早版本的配置键（Mono 变体用 "1. 通用" 等节名，IL2CPP 变体用 General/Enable 等键名）。
        /// 直接读取 cfg 文本文件，避免依赖 BepInEx 内部 API。
        /// 旧节会留在文件里（BepInEx 保存时不删未知小节），但**只在对应新键尚未写入文件时才迁移**，
        /// 因此不会覆盖用户对新键的后续修改；想彻底清理旧节需手工删除。
        /// </summary>
        private Dictionary<string, string> ReadLegacySnapshot()
        {
            try
            {
                string path = _config.ConfigFilePath;
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
                return ReadIni(path);
            }
            catch (Exception ex)
            {
                _log?.LogDebug($"读取旧配置快照失败: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 版本升级增量合并：对已存在旧版 cfg 的用户，仅追加新版本新增的默认关键词，
        /// 绝不覆盖用户已经自定义的值。
        /// </summary>
        private void UpgradeSchemaDefaults(Dictionary<string, string> legacySnapshot)
        {
            if (legacySnapshot == null || legacySnapshot.Count == 0)
            {
                ConfigSchemaVersion.Value = CurrentConfigSchemaVersion;
                return;
            }

            int diskVersion = 1;
            if (legacySnapshot.TryGetValue(SectionAdvanced + "||ConfigSchemaVersion", out var rawVer) &&
                int.TryParse(rawVer, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedVer))
            {
                diskVersion = parsedVer;
            }

            if (diskVersion >= CurrentConfigSchemaVersion)
                return;

            int merged = 0;
            merged += MergeMissingTokens(StaticMosaicAutoTypePatterns, "GenitalMosaic", "Mosaic", "Censor", "Moza", "Pixelat");
            merged += MergeMissingTokens(StaticMosaicBlockMethods, "OnBeginCamera", "OnBeginCameraRendering", "OnBeginContextRendering");

            ConfigSchemaVersion.Value = CurrentConfigSchemaVersion;
            if (merged > 0)
                _log?.LogInfo($"配置已增量升级（v{diskVersion}→v{CurrentConfigSchemaVersion}）：向 {merged} 个列表追加了新增默认项（保留用户自定义值）。");
        }

        private static int MergeMissingTokens(ConfigEntry<string> entry, params string[] defaults)
        {
            if (entry == null || defaults == null || defaults.Length == 0) return 0;
            var existing = Parse(entry.Value);
            var set = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            var list = new List<string>(existing);
            bool added = false;

            for (int i = 0; i < defaults.Length; i++)
            {
                if (set.Add(defaults[i]))
                {
                    list.Add(defaults[i]);
                    added = true;
                }
            }

            if (!added) return 0;
            entry.Value = string.Join(",", list);
            return 1;
        }

        private void ImportLegacyValues(Dictionary<string, string> legacy)
        {
            try
            {
                if (legacy == null || legacy.Count == 0) return;

                int migrated = 0;
                migrated += Migrate(legacy, EnablePlugin, "1. 通用|EnablePlugin", "General|Enable");
                migrated += Migrate(legacy, RemoveModeEntry, "1. 通用|RemoveMode", "Remove|Mode");
                migrated += Migrate(legacy, ManualScanKey, "1. 通用|ManualScanKey", "General|ForceScanHotkey");
                migrated += Migrate(legacy, ExportSceneKey, "1. 通用|ExportSceneKey", "General|ExportSceneKey");
                migrated += Migrate(legacy, IncludeInactiveObjects, "1. 通用|IncludeInactiveObjects", "General|IncludeInactiveObjects");
                migrated += Migrate(legacy, DetectParentObjectNames, "1. 通用|DetectParentObjectNames", "General|DetectParentObjectNames");
                migrated += Migrate(legacy, LogProcessedObjects, "1. 通用|LogProcessedObjects", "General|LogProcessedObjects");

                migrated += Migrate(legacy, PeriodicScanInterval, "2. 扫描|PeriodicScanInterval", "Scan|PeriodicScanInterval");
                migrated += Migrate(legacy, SceneLoadScanDelay, "2. 扫描|SceneLoadScanDelay", "Scan|SceneLoadScanDelay");
                migrated += Migrate(legacy, ScanBatchSize, "2. 扫描|ScanBatchSize", "Scan|ScanBatchSize");

                migrated += Migrate(legacy, ObjectNameKeywords, "3. 关键词|ObjectNameKeywords", "Detection|ObjectNameKeywords");
                migrated += Migrate(legacy, MaterialNameKeywords, "3. 关键词|MaterialNameKeywords", "Detection|MaterialNameKeywords");
                migrated += Migrate(legacy, ShaderNameKeywords, "3. 关键词|ShaderNameKeywords", "Detection|ShaderNameKeywords");
                migrated += Migrate(legacy, MeshNameKeywords, "3. 关键词|MeshNameKeywords", "Detection|MeshNameKeywords");
                migrated += Migrate(legacy, TextureKeywords, "3. 关键词|TextureKeywords", "Detection|TextureKeywords");
                migrated += Migrate(legacy, ComponentNameKeywords, "3. 关键词|ComponentNameKeywords", "Detection|ComponentNameKeywords");
                migrated += Migrate(legacy, ShaderPropertyKeywords, "3. 关键词|ShaderPropertyKeywords", "Detection|ShaderPropertyKeywords");
                migrated += Migrate(legacy, ExclusionKeywords, "3. 关键词|ExclusionKeywords", "Detection|ExclusionKeywords");

                migrated += Migrate(legacy, DisableMethods, "4. 高级|DisableMethods", "Advanced|DisableMethods");
                migrated += Migrate(legacy, MethodDisableKeywords, "4. 高级|MethodDisableKeywords", "Advanced|MethodDisableKeywords");
                migrated += Migrate(legacy, MethodExcludeKeywords, "4. 高级|MethodExcludeKeywords", "Advanced|MethodExcludeKeywords");
                migrated += Migrate(legacy, MethodPatchTargetAssemblies, "4. 高级|AssemblyNamesToPatch", "Advanced|MethodPatchTargetAssemblies");
                migrated += Migrate(legacy, EnableCameraEffectDetection, "4. 高级|EnableCameraEffectDetection", "Advanced|EnableCameraEffectDetection");
                migrated += Migrate(legacy, CameraEffectKeywords, "4. 高级|CameraEffectKeywords", "Advanced|CameraEffectKeywords");
                migrated += Migrate(legacy, EnableDecalDetection, "4. 高级|EnableDecalDetection", "Advanced|EnableDecalDetection");
                migrated += Migrate(legacy, EnableMaterialSetterHook, "4. 高级|EnableMaterialSetterHook", "Advanced|EnableMaterialSetterHook");

                if (migrated > 0)
                {
                    _log?.LogInfo($"已从旧版配置迁移 {migrated} 个设置项（旧节保留在文件里但已不再生效，可手工删除）。");
                }
            }
            catch (Exception ex)
            {
                _log?.LogDebug($"旧配置迁移跳过: {ex.Message}");
            }
        }

        private static int Migrate<T>(Dictionary<string, string> legacy, ConfigEntry<T> entry, params string[] legacyKeys)
        {
            if (entry == null) return 0;

            // 新键已存在于 cfg ⇒ 说明此前已迁移过（或用户自己改过），一律不再用旧值覆盖。
            // 旧实现缺这道保护，而 BepInEx 保存配置时不会删除未知小节 ⇒ 老节永远留在文件里，
            // 每次启动都把用户对新键的修改覆盖回去。
            var currentLookup = entry.Definition.Section + "||" + entry.Definition.Key;
            if (legacy.ContainsKey(currentLookup)) return 0;

            for (int i = 0; i < legacyKeys.Length; i++)
            {
                var key = legacyKeys[i];
                if (key == null) continue;
                var separator = key.IndexOf('|');
                if (separator <= 0) continue;

                var definition = new ConfigDefinition(key.Substring(0, separator), key.Substring(separator + 1));
                var lookup = definition.Section + "||" + definition.Key;
                if (!legacy.TryGetValue(lookup, out var rawValue)) continue;
                if (string.IsNullOrWhiteSpace(rawValue)) continue;

                try
                {
                    entry.SetSerializedValue(rawValue.Trim());
                    return 1;
                }
                catch (Exception)
                {
                    // 值无法解析时保留默认值
                }
            }
            return 0;
        }

        private static Dictionary<string, string> ReadIni(string path)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var section = string.Empty;

            foreach (var rawLine in File.ReadAllLines(path))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;

                if (line[0] == '[')
                {
                    var end = line.IndexOf(']');
                    section = end > 1 ? line.Substring(1, end - 1).Trim() : string.Empty;
                    continue;
                }

                var separator = line.IndexOf('=');
                if (separator <= 0) continue;

                var key = line.Substring(0, separator).Trim();
                var value = line.Substring(separator + 1).Trim();
                map[section + "||" + key] = value;
            }

            return map;
        }
    }
}
