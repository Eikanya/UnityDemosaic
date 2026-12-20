using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace DemosaicPlugin
{
    /// <summary>
    /// 插件核心协调器。Mono 与 IL2CPP 变体共用，负责生命周期、主循环节拍、
    /// 分帧扫描/后置管线调度、监视列表复核、实时对象/材质热路径编排以及 Harmony 补丁安装。
    /// 各专项去码策略与诊断逻辑均已解耦为独立组件。
    /// </summary>
    internal sealed class DemosaicEngine
    {
        public static DemosaicEngine Instance { get; private set; }

        /// <summary>引擎使用的日志源，供补丁等静态上下文复用。</summary>
        public ManualLogSource Log => _log;

        /// <summary>插件总开关状态，供 Harmony Prefix 在热禁用时即时放行。</summary>
        internal bool IsPluginEnabled => _settings.EnablePlugin.Value;

        /// <summary>实时 SetActive / Instantiate 对象拦截开关状态。</summary>
        internal bool IsRealtimeObjectHookEnabled => _settings.EnablePlugin.Value && _settings.EnableRealtimeObjectHook.Value;

        /// <summary>静态马赛克系统拦截开关状态，供 Harmony Prefix 在热禁用时即时放行。</summary>
        internal bool IsStaticMosaicOffEnabled => _settings.EnablePlugin.Value && _settings.EnableStaticMosaicOff.Value;

        /// <summary>材质 setter hook 递归保护：处理期间不再触发 hook。用计数支持嵌套。</summary>
        private static int _materialGuardDepth;

        public static bool IsProcessingMaterial => _materialGuardDepth > 0;

        /// <summary>进入材质处理区，须以 using 成对释放（可安全嵌套）。</summary>
        public static MaterialGuard EnterMaterialGuard()
        {
            _materialGuardDepth++;
            return default;
        }

        /// <summary>零大小 using 守卫，Dispose 时退出材质处理区。</summary>
        public readonly struct MaterialGuard : IDisposable
        {
            public void Dispose() => _materialGuardDepth--;
        }

        private struct WatchEntry
        {
            public Renderer Renderer;
            public int RendererId;
        }

        /// <summary>全场景扫描结束后的分帧后置阶段，避免尾帧单帧尖峰。</summary>
        private enum PostScanStage : byte
        {
            Idle = 0,
            CameraEffects = 1,
            DecalsAndProjectors = 2,
            UiGraphics = 3,
            MosaicSwitches = 4,
            MaterialFixAndTrim = 5
        }

        private const float RootActivationRetrySeconds = 1f;
        private const float HotkeyCooldownSeconds = 0.25f;
        private const int CleanRootCacheCap = 20000;
        private const int ProcessedRendererIdLimit = 32768;
        /// <summary>单次 SetActive/Instantiate 热路径同步处理的子树 Renderer 上限，超出部分压入分帧队列。</summary>
        private const int InlineSubtreeLimit = 32;

        private readonly ManualLogSource _log;
        private readonly ConfigFile _config;
        private readonly DemosaicSettings _settings;
        private readonly MosaicDetector _detector;
        private readonly MosaicProcessor _processor;
        private readonly TransparentMaterialProvider _materialProvider;
        private readonly CameraAndDecalCleaner _cameraAndDecalCleaner;
        private readonly UiMosaicCleaner _uiCleaner;
        private readonly TextureOverrideController _textureOverride;
        private readonly MaterialMosaicFixer _materialFixer;
        private readonly MosaicSwitchController _switchController;
        private readonly StaticMosaicController _staticController;
        private readonly MosaicDiagnostics _diagnostics;

        private readonly HashSet<int> _processedRendererIds = new HashSet<int>();
        private readonly List<Renderer> _scanTargets = new List<Renderer>();
        private readonly Queue<Renderer> _deferredRenderers = new Queue<Renderer>();
        private readonly HashSet<int> _deferredRendererIds = new HashSet<int>();
        private readonly Stopwatch _scanWatch = new Stopwatch();
        private readonly Stopwatch _watchRecheckWatch = new Stopwatch();

        private List<WatchEntry> _watchList = new List<WatchEntry>();
        private List<WatchEntry> _watchScratch = new List<WatchEntry>();
        private readonly HashSet<int> _watchIds = new HashSet<int>();
        private readonly Dictionary<int, float> _cleanRootRetryAt = new Dictionary<int, float>();

#if DEMOSAIC_IL2CPP
        private Action<Scene, LoadSceneMode> _sceneLoadedAction;
        private Action<Scene> _sceneUnloadedAction;
#else
        private UnityEngine.Events.UnityAction<Scene, LoadSceneMode> _sceneLoadedAction;
        private UnityEngine.Events.UnityAction<Scene> _sceneUnloadedAction;
#endif

        private Harmony _harmony;
        private bool _materialSetterPatched;
        private bool _activated;
        private bool _scanning;
        private int _scanIndex;
        private PostScanStage _postScanStage = PostScanStage.Idle;
        private float _delayTimer = -1f;
        private float _periodicTimer;
        private float _watchTimer;
        private float _switchTimer;
        private float _staticTimer;
        private float _lastHotkeyAt = -1f;

        private readonly object _pendingEventsLock = new object();
        private readonly HashSet<string> _pendingChangedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private volatile bool _pendingConfigReload;
        private volatile bool _pendingAssemblyRescan;

        private static int _lastMaterialHookFrame = -1;
        private static readonly HashSet<int> MaterialHookFrameDedup = new HashSet<int>();

        private DemosaicEngine(ManualLogSource log, ConfigFile config, DemosaicSettings settings)
        {
            _log = log;
            _config = config;
            _settings = settings;
            _detector = new MosaicDetector(settings, log);
            _materialProvider = new TransparentMaterialProvider(log);
            _processor = new MosaicProcessor(settings, log, _detector, _materialProvider);
            _cameraAndDecalCleaner = new CameraAndDecalCleaner(settings, log, _detector);
            _uiCleaner = new UiMosaicCleaner(settings, log, _detector);
            _textureOverride = new TextureOverrideController(settings, log);
            _materialFixer = new MaterialMosaicFixer(settings, log, _detector);
            _switchController = new MosaicSwitchController(settings, log, _materialFixer);
            _staticController = new StaticMosaicController(settings, log);
            _diagnostics = new MosaicDiagnostics(
                settings, log, _materialFixer, _switchController, _staticController, _textureOverride, BuildRuntimeSummary);
        }

        private string BuildRuntimeSummary()
        {
            return $"# Status: Enabled={_settings.EnablePlugin.Value} | Mode={_settings.RemoveModeEntry.Value} | " +
                   $"ProcessedRenderers={_processedRendererIds.Count} | Watchlist={_watchList.Count} | " +
                   $"MaterialFixTargets={_materialFixer.TrackedCount} | DeferredQueue={_deferredRenderers.Count}";
        }

        public static DemosaicEngine Create(ManualLogSource log, ConfigFile config)
        {
            SafeInput.Log = log;

            var settings = DemosaicSettings.Bind(config, log);
            var engine = new DemosaicEngine(log, config, settings);
            try
            {
                engine.Initialize();
                Instance = engine;
                return engine;
            }
            catch
            {
                engine.Dispose();
                throw;
            }
        }

        private void Initialize()
        {
            _config.SettingChanged += OnSettingChanged;
            _config.ConfigReloaded += OnConfigReloaded;
            AppDomain.CurrentDomain.AssemblyLoad += OnAssemblyLoaded;
            TryActivate();
        }

        private void OnAssemblyLoaded(object sender, AssemblyLoadEventArgs args)
        {
            var asm = args?.LoadedAssembly;
            if (asm == null || asm.IsDynamic) return;

            string name;
            try { name = asm.GetName().Name; }
            catch { return; }
            if (string.IsNullOrEmpty(name) || RuntimeInterop.IsFrameworkAssembly(name)) return;

            _pendingAssemblyRescan = true;
        }

        private void TryActivate()
        {
            if (_activated) return;

            if (!_settings.EnablePlugin.Value)
            {
                _log.LogInfo("插件已在配置中被禁用，等待配置开启。");
                return;
            }

            _activated = true;
            _materialProvider.TryCreate();

            if (_settings.EnableMosaicSwitchOff.Value)
                _switchController.ResolveTypes();

            if (_settings.EnableStaticMosaicOff.Value)
                _staticController.ResolveTypes();

            _textureOverride.WarmupIndex();

#if DEMOSAIC_IL2CPP
            _sceneLoadedAction = new Action<Scene, LoadSceneMode>(OnSceneLoaded);
            _sceneUnloadedAction = new Action<Scene>(OnSceneUnloaded);
#else
            _sceneLoadedAction = new UnityEngine.Events.UnityAction<Scene, LoadSceneMode>(OnSceneLoaded);
            _sceneUnloadedAction = new UnityEngine.Events.UnityAction<Scene>(OnSceneUnloaded);
#endif
            SceneManager.sceneLoaded += _sceneLoadedAction;
            SceneManager.sceneUnloaded += _sceneUnloadedAction;

            if (SceneManager.GetActiveScene().isLoaded)
                _delayTimer = Mathf.Max(0f, _settings.SceneLoadScanDelay.Value);

            _log.LogInfo($"Demosaic {DemosaicVersion.Value} 加载成功，处理模式: {_settings.RemoveModeEntry.Value}");
        }

        public void Dispose()
        {
            _config.SettingChanged -= OnSettingChanged;
            _config.ConfigReloaded -= OnConfigReloaded;
            AppDomain.CurrentDomain.AssemblyLoad -= OnAssemblyLoaded;

            if (_sceneLoadedAction != null)
            {
                SceneManager.sceneLoaded -= _sceneLoadedAction;
                _sceneLoadedAction = null;
            }
            if (_sceneUnloadedAction != null)
            {
                SceneManager.sceneUnloaded -= _sceneUnloadedAction;
                _sceneUnloadedAction = null;
            }

            CancelPendingWork();
            _diagnostics.FlushExport();
            _processor.ClearSnapshots();
            _textureOverride.Dispose();
            ResetProcessedSets();

            _materialGuardDepth = 0;
            _lastMaterialHookFrame = -1;
            MaterialHookFrameDedup.Clear();
            _harmony = null;
            _staticController.Dispose();
            MaterialMosaicFixer.ReleaseStaticResources();
            SafeInput.Reset();

            if (Instance == this) Instance = null;
        }

        private void CancelPendingWork()
        {
            _scanning = false;
            _postScanStage = PostScanStage.Idle;
            _delayTimer = -1f;
            _scanTargets.Clear();
            _deferredRenderers.Clear();
            _deferredRendererIds.Clear();
            _diagnostics.CancelExport();
        }

        // =====================================================================
        // 每帧驱动
        // =====================================================================
        public void Update(float deltaTime)
        {
            DrainPendingEvents();
            ProcessHotkeys();
            _diagnostics.Update();

            if (!_settings.EnablePlugin.Value) return;

            if (_delayTimer >= 0f)
            {
                _delayTimer -= deltaTime;
                if (_delayTimer < 0f)
                    StartScan();
            }

            float interval = Mathf.Max(0f, _settings.PeriodicScanInterval.Value);
            if (interval > 0f)
            {
                _periodicTimer += deltaTime;
                if (_periodicTimer >= interval)
                {
                    _periodicTimer = 0f;
                    StartScan();
                }
            }

            float watchInterval = Mathf.Max(0f, _settings.WatchlistRecheckInterval.Value);
            if (watchInterval > 0f)
            {
                _watchTimer += deltaTime;
                if (_watchTimer >= watchInterval)
                {
                    _watchTimer = 0f;
                    ProcessWatchlistRecheck();
                }
            }

            if (_settings.EnableMosaicSwitchOff.Value || _settings.EnableMaterialMosaicOff.Value)
            {
                float switchInterval = _settings.MosaicSwitchRecheckInterval.Value;
                if (switchInterval > 0f)
                {
                    float due = Mathf.Max(0.25f, switchInterval);
                    _switchTimer += deltaTime;
                    if (_switchTimer >= due || (_switchController.IsDirty && _switchTimer >= 0.25f))
                    {
                        _switchTimer = 0f;
                        _switchController.ProcessSwitches();
                        _switchController.ClearDirty();
                        _materialFixer.ApplyBatch();
                    }
                }
            }

            if (_settings.EnableStaticMosaicOff.Value && _staticController.NeedsRecheck())
            {
                float staticInterval = _settings.StaticMosaicRecheckInterval.Value;
                if (staticInterval > 0f)
                {
                    _staticTimer += deltaTime;
                    if (_staticTimer >= Mathf.Max(0.25f, staticInterval))
                    {
                        _staticTimer = 0f;
                        _staticController.Process();
                    }
                }
            }

            ProcessDeferredRenderers();
            ProcessScanBatch();
            ProcessPostScanStage();
        }

        private void ProcessHotkeys()
        {
            if (!Application.isFocused) return;

            float now = Time.unscaledTime;
            if (now - _lastHotkeyAt < HotkeyCooldownSeconds) return;

            // F7：一键对比开关（启用/暂停均可触发）
            if (SafeInput.GetKeyDown(_settings.TogglePluginKey.Value))
            {
                _lastHotkeyAt = now;
                bool next = !_settings.EnablePlugin.Value;
                _settings.EnablePlugin.Value = next;
                _log.LogInfo(next ? "热键触发：已启用去马赛克插件。" : "热键触发：已临时关闭去马赛克插件并尝试恢复原状。");
                return;
            }

            // F8：分帧可疑马赛克全维诊断（暂停态也可用，便于先还原有码原状再抓特征）
            if (SafeInput.GetKeyDown(_settings.ScanCandidatesKey.Value))
            {
                _lastHotkeyAt = now;
                _diagnostics.ToggleCandidateScan();
                return;
            }

            // F9：开关组件 + 静态系统 + 材质修复目标导出（暂停态也可用）
            if (SafeInput.GetKeyDown(_settings.ExportSwitchKey.Value))
            {
                _lastHotkeyAt = now;
                _log.LogInfo("开始导出马赛克开关组件与静态系统信息...");
                _diagnostics.DumpMosaicSwitches();
                return;
            }

            // F11：分帧场景渲染器流式导出（暂停态也可用，导出中再按可取消）
            if (SafeInput.GetKeyDown(_settings.ExportSceneKey.Value))
            {
                _lastHotkeyAt = now;
                _diagnostics.ToggleExport();
                return;
            }

            // F10：手动全场景重扫与外部贴图热重载
            if (SafeInput.GetKeyDown(_settings.ManualScanKey.Value))
            {
                _lastHotkeyAt = now;
                if (!_settings.EnablePlugin.Value)
                {
                    _log.LogInfo("插件当前处于暂停状态，请先启用插件后再执行手动重扫。");
                    return;
                }
                _log.LogInfo("手动扫描热键触发。");
                RequestFullScan();
            }
        }

        private void OnSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            _log.LogInfo($"场景已加载: {scene.name}，准备延迟扫描。");
            if (mode == LoadSceneMode.Single)
                _processor.ClearSnapshots();
            ResetProcessedSets();
            _delayTimer = Mathf.Max(0f, _settings.SceneLoadScanDelay.Value);
            _switchController.MarkDirty();
            // 切场景时部分游戏会重置静态马赛克总开关为 true，立即压回一次，消除 1 秒闪回窗口
            if (_settings.EnablePlugin.Value && _settings.EnableStaticMosaicOff.Value)
                _staticController.Process();
        }

        private void OnSceneUnloaded(Scene scene)
        {
            CancelPendingWork();
            _processor.ClearSnapshots();
            _cameraAndDecalCleaner.ClearDisabledHistory();
            _uiCleaner.ClearDisabledHistory();
            _textureOverride.OnSceneUnloaded();
            ResetProcessedSets();
            _detector.ClearCache();
            _materialFixer.ResetCaches();
            _switchController.OnSceneUnloaded();
        }

        private void ResetProcessedSets()
        {
            _processedRendererIds.Clear();
            _detector.ClearRendererMemo();
            _cameraAndDecalCleaner.ResetProcessed();
            _uiCleaner.ResetProcessed();
            _textureOverride.ResetCheckedMaterials();
            _watchList.Clear();
            _watchScratch.Clear();
            _watchIds.Clear();
            _watchTimer = 0f;
            _cleanRootRetryAt.Clear();
            _materialFixer.ResetTargets();
            _switchController.ResetProcessed();
        }

        private void RestoreAllModified()
        {
            int restoredRenderers = _processor.RestoreAll();
            int restoredTextures = _textureOverride.RestoreAll();
            _cameraAndDecalCleaner.RestoreAll();
            _uiCleaner.RestoreAll();
            _processedRendererIds.Clear();
            _cleanRootRetryAt.Clear();
            if (restoredRenderers > 0 || restoredTextures > 0)
                _log.LogInfo($"已恢复 {restoredRenderers} 个对象/渲染器、{restoredTextures} 个替换贴图槽的原始状态。");
        }

        public void RequestFullScan()
        {
            CancelPendingWork();
            _textureOverride.ReloadFromDisk();
            ResetProcessedSets();
            _detector.ClearCache();
            StartScan();
        }

        private void OnConfigReloaded(object sender, EventArgs e)
        {
            _pendingConfigReload = true;
        }

        private void OnSettingChanged(object sender, SettingChangedEventArgs e)
        {
            var key = e.ChangedSetting?.Definition?.Key;
            if (string.IsNullOrEmpty(key)) return;

            lock (_pendingEventsLock)
                _pendingChangedKeys.Add(key);
        }

        private void DrainPendingEvents()
        {
            if (_pendingAssemblyRescan)
            {
                _pendingAssemblyRescan = false;
                _switchController.OnAssemblyLoaded();
                _staticController.OnAssemblyLoaded();
                _diagnostics.OnAssemblyLoaded();
            }

            if (_pendingConfigReload)
            {
                _pendingConfigReload = false;
                lock (_pendingEventsLock)
                    _pendingChangedKeys.Clear();
                ApplyConfigReloadOnMainThread();
                return;
            }

            string[] keys = null;
            lock (_pendingEventsLock)
            {
                if (_pendingChangedKeys.Count > 0)
                {
                    keys = new string[_pendingChangedKeys.Count];
                    _pendingChangedKeys.CopyTo(keys);
                    _pendingChangedKeys.Clear();
                }
            }

            if (keys == null) return;
            for (int i = 0; i < keys.Length; i++)
                ApplySettingChangedOnMainThread(keys[i]);
        }

        private void ApplyConfigReloadOnMainThread()
        {
            _settings.RefreshKeywords();
            _switchController.ResetCache();
            _staticController.ResetCache();
            _diagnostics.ResetGateCache();
            _materialFixer.ResetCaches();
            _detector.ClearCache();
            ResetProcessedSets();

            if (_settings.EnablePlugin.Value)
            {
                TryActivate();
                if (_settings.EnableMaterialSetterHook.Value && !_materialSetterPatched && _harmony != null)
                    ApplyMaterialSetterPatches(_harmony);
                _textureOverride.ReloadFromDisk();
                _staticController.Process();
                StartScan();
                _log.LogInfo("配置文件已整文件重载，已刷新缓存并重新扫描。");
            }
            else
            {
                CancelPendingWork();
                RestoreAllModified();
                _log.LogInfo("配置文件已重载且插件处于禁用状态，已停止扫描并恢复已记录状态。");
            }
        }

        private void ApplySettingChangedOnMainThread(string key)
        {
            if (key == null) return;

            if (key == "EnablePlugin")
            {
                if (_settings.EnablePlugin.Value)
                {
                    TryActivate();
                    _staticController.Process();
                    RequestFullScan();
                    _log.LogInfo("插件已启用，开始扫描。");
                }
                else
                {
                    CancelPendingWork();
                    RestoreAllModified();
                    _log.LogInfo("插件已禁用，已停止扫描并恢复已记录的原始材质/对象状态。");
                }
                return;
            }

            if (key == "EnableUiMosaicDetection")
            {
                if (_settings.EnableUiMosaicDetection.Value)
                {
                    if (_settings.EnablePlugin.Value)
                        _uiCleaner.ProcessUiGraphics();
                }
                else
                {
                    _uiCleaner.RestoreAll();
                }
                return;
            }

            if (key == "EnableCameraEffectDetection" || key == "EnableDecalDetection")
            {
                if (!_settings.EnableCameraEffectDetection.Value && !_settings.EnableDecalDetection.Value)
                {
                    _cameraAndDecalCleaner.RestoreAll();
                }
                else if (_settings.EnablePlugin.Value)
                {
                    _cameraAndDecalCleaner.ResetProcessed();
                    if (_settings.EnableCameraEffectDetection.Value)
                        _cameraAndDecalCleaner.ProcessCameraEffects();
                    if (_settings.EnableDecalDetection.Value)
                        _cameraAndDecalCleaner.ProcessDecalsAndProjectors();
                }
                _log.LogInfo($"配置 {key} 已更新。");
                return;
            }

            if (key == "DisableMethods" || key == "MethodDisableKeywords" ||
                key == "MethodExcludeKeywords" || key == "MethodPatchTargetAssemblies")
            {
                _settings.RefreshKeywords();
                _log.LogInfo($"配置 {key} 已更新（方法拦截补丁仅在启动时安装，修改后需重启游戏生效）。");
                return;
            }

            if (key == "EnableTextureOverride" || key == "TextureOverrideDir" ||
                key == "EnableBakedTextureSmooth" || key == "BakedTextureSmoothKeywords" ||
                key == "BakedTextureSmoothGridSize")
            {
                _settings.RefreshKeywords();
                _textureOverride.ReloadFromDisk();
                if (_settings.EnablePlugin.Value && _textureOverride.HasOverrides)
                    StartScan();
                _log.LogInfo($"配置 {key} 已更新，已刷新烘焙贴图替换/柔化状态。");
                return;
            }

            if (key.StartsWith("MosaicSwitch", StringComparison.OrdinalIgnoreCase) ||
                key == "EnableMosaicSwitchOff" || key == "MosaicForceRepatch")
            {
                _settings.RefreshKeywords();
                _switchController.ResetCache();
                _switchController.MarkDirty();
                _log.LogInfo($"配置 {key} 已更新，已重新解析马赛克开关组件并安排复查。");
                return;
            }

            if (key.StartsWith("MosaicMaterial", StringComparison.OrdinalIgnoreCase) ||
                key == "EnableMaterialMosaicOff" || key == "EnableMosaicKeywordOff")
            {
                _settings.RefreshKeywords();
                _materialFixer.ResetCaches();
                _materialFixer.ResetTargets();
                if (_settings.EnablePlugin.Value && _settings.EnableMaterialMosaicOff.Value)
                    StartScan();
                _log.LogInfo($"配置 {key} 已更新，已刷新材质马赛克修复状态。");
                return;
            }

            if (key == "MosaicGateMemberKeywords")
            {
                _settings.RefreshKeywords();
                _diagnostics.ResetGateCache();
                _log.LogInfo("配置 MosaicGateMemberKeywords 已更新，已重置门控组件解析缓存。");
                return;
            }

            if (key == "EnableMaterialSetterHook")
            {
                if (_settings.EnableMaterialSetterHook.Value && !_materialSetterPatched && _harmony != null)
                    ApplyMaterialSetterPatches(_harmony);
                _log.LogInfo($"配置 EnableMaterialSetterHook 已更新为 {_settings.EnableMaterialSetterHook.Value}。");
                return;
            }

            if (key.StartsWith("StaticMosaic", StringComparison.OrdinalIgnoreCase) ||
                key == "EnableStaticMosaicOff" || key == "EnableStaticMosaicAutoDiscover")
            {
                _settings.RefreshKeywords();
                _staticController.ResetCache();
                if (_settings.EnablePlugin.Value)
                    _staticController.Process();
                _log.LogInfo($"配置 {key} 已更新，已重新解析静态马赛克系统。");
                return;
            }

            if (key.IndexOf("Keywords", StringComparison.OrdinalIgnoreCase) >= 0 ||
                key == "EnableTextureDetection" || key == "DetectParentObjectNames" ||
                key == DemosaicSettings.ShaderPropertyThresholdKey)
            {
                _settings.RefreshKeywords();
                _detector.ClearCache();
                ResetProcessedSets();
                if (_settings.EnablePlugin.Value)
                    StartScan();
                _log.LogInfo("关键词配置已更新，已重新扫描。");
                return;
            }

            if (key == "RemoveMode")
            {
                RestoreAllModified();
                ResetProcessedSets();
                if (_settings.EnablePlugin.Value)
                    StartScan();
                _log.LogInfo($"处理模式已切换为 {_settings.RemoveModeEntry.Value}，已还原旧状态并重新扫描。");
                return;
            }

            if (key == "LogProcessedObjects" || key == "ReverifyProcessedRenderers")
            {
                ResetProcessedSets();
                if (_settings.EnablePlugin.Value)
                    StartScan();
                _log.LogInfo($"配置 {key} 已更新，已重新扫描。");
            }
        }

        // =====================================================================
        // 分帧扫描与后置分阶段调度
        // =====================================================================
        private void StartScan()
        {
            _scanTargets.Clear();
            if (SceneObjectFinder.FillRenderers(_scanTargets, _settings.IncludeInactiveObjects.Value) == 0)
            {
                _scanning = false;
                _postScanStage = PostScanStage.CameraEffects;
                return;
            }

            _scanIndex = 0;
            _scanning = true;
            _postScanStage = PostScanStage.Idle;
        }

        private void ProcessScanBatch()
        {
            if (!_scanning) return;

            int batchSize = Mathf.Max(1, _settings.ScanBatchSize.Value);
            double budgetMs = Mathf.Max(0.5f, _settings.ScanTimeBudgetMs.Value);

            _scanWatch.Restart();
            int processed = 0;
            bool trackMaterialFix = _settings.EnableMaterialMosaicOff.Value;
            bool applyTextureOverrides = _textureOverride.HasOverrides;

            while (_scanIndex < _scanTargets.Count && processed < batchSize)
            {
                var renderer = _scanTargets[_scanIndex++];
                processed++;
                if (renderer != null)
                {
                    ProcessRendererWithPriority(renderer, trackMaterialFix);
                    if (applyTextureOverrides)
                        _textureOverride.ApplyToRenderer(renderer);
                }

                if ((processed & 31) == 0 && _scanWatch.Elapsed.TotalMilliseconds >= budgetMs)
                    break;
            }

            _scanWatch.Stop();

            if (_scanIndex >= _scanTargets.Count)
            {
                _scanning = false;
                _scanTargets.Clear();
                // 扫描结束后分帧执行后置清理，避免单帧性能尖峰
                _postScanStage = PostScanStage.CameraEffects;
            }
        }

        private void ProcessPostScanStage()
        {
            if (_postScanStage == PostScanStage.Idle) return;

            switch (_postScanStage)
            {
                case PostScanStage.CameraEffects:
                    _cameraAndDecalCleaner.ProcessCameraEffects();
                    _postScanStage = PostScanStage.DecalsAndProjectors;
                    break;

                case PostScanStage.DecalsAndProjectors:
                    _cameraAndDecalCleaner.ProcessDecalsAndProjectors();
                    _postScanStage = PostScanStage.UiGraphics;
                    break;

                case PostScanStage.UiGraphics:
                    _uiCleaner.ProcessUiGraphics();
                    _postScanStage = PostScanStage.MosaicSwitches;
                    break;

                case PostScanStage.MosaicSwitches:
                    _switchController.ProcessSwitches();
                    _postScanStage = PostScanStage.MaterialFixAndTrim;
                    break;

                case PostScanStage.MaterialFixAndTrim:
                    _materialFixer.ApplyBatch();
                    _detector.TrimCachesIfOversized();
                    _materialFixer.TrimCachesIfOversized();
                    _processor.PruneDeadSnapshots();
                    _cameraAndDecalCleaner.PruneDeadReferences();
                    _uiCleaner.PruneDeadReferences();
                    _textureOverride.TrimCachesIfOversized();
                    if (_processedRendererIds.Count > ProcessedRendererIdLimit)
                        _processedRendererIds.Clear();
                    _postScanStage = PostScanStage.Idle;
                    break;
            }
        }

        /// <summary>消化大型对象子树激活时推入的延迟队列（受单帧时间预算约束）。</summary>
        private void ProcessDeferredRenderers()
        {
            if (_deferredRenderers.Count == 0) return;

            double budgetMs = Mathf.Max(0.5f, _settings.ScanTimeBudgetMs.Value);
            bool trackMaterialFix = _settings.EnableMaterialMosaicOff.Value;
            bool applyTextureOverrides = _textureOverride.HasOverrides;
            _scanWatch.Restart();
            int processed = 0;

            while (_deferredRenderers.Count > 0)
            {
                var r = _deferredRenderers.Dequeue();
                if (r != null)
                {
                    _deferredRendererIds.Remove(r.GetInstanceID());
                    ProcessRendererWithPriority(r, trackMaterialFix);
                    if (applyTextureOverrides)
                        _textureOverride.ApplyToRenderer(r);
                }

                processed++;
                if ((processed & 15) == 0 && _scanWatch.Elapsed.TotalMilliseconds >= budgetMs)
                    break;
            }

            _scanWatch.Stop();
            if (_deferredRenderers.Count == 0)
                _deferredRendererIds.Clear();
        }

        /// <summary>统一优先级：无损原地材质修复严格先于破坏性材质替换（ProcessRenderer）。</summary>
        private bool ProcessRendererWithPriority(Renderer renderer, bool trackMaterialFix)
        {
            if (trackMaterialFix)
            {
                _materialFixer.TrackTarget(renderer);
                if (_materialFixer.IsTracked(renderer.GetInstanceID()))
                    _materialFixer.FixSingle(renderer);
            }
            return ProcessRenderer(renderer);
        }

        public bool ProcessRenderer(Renderer renderer)
        {
            if (renderer == null || !_settings.EnablePlugin.Value) return false;

            int rendererId = renderer.GetInstanceID();

            if (_processedRendererIds.Contains(rendererId))
            {
                if (!_settings.ReverifyProcessedRenderers.Value) return false;
                if (!_detector.HasMosaicMaterial(renderer)) return false;
            }

            if (!_detector.IsMosaic(renderer))
            {
                if (_detector.HasDormantMaterial(renderer))
                    AddWatch(renderer, rendererId);
                return false;
            }

            _processor.Process(renderer);
            _detector.InvalidateRendererMemo(rendererId);
            _processedRendererIds.Add(rendererId);
            AddWatch(renderer, rendererId);
            return true;
        }

        public void ProcessGameObject(GameObject go)
        {
            if (go == null || !_settings.EnablePlugin.Value) return;

            int rootId = go.GetInstanceID();
            if (_cleanRootRetryAt.TryGetValue(rootId, out var retryAt) && Time.unscaledTime < retryAt)
                return;

            bool trackMaterialFix = _settings.EnableMaterialMosaicOff.Value;
            if (trackMaterialFix)
            {
                var selfRenderer = go.GetComponent<Renderer>();
                if (selfRenderer != null)
                {
                    _materialFixer.TrackTarget(selfRenderer);
                    if (_materialFixer.IsTracked(selfRenderer.GetInstanceID()))
                        _materialFixer.FixSingle(selfRenderer);
                }
            }

            if (_detector.IsMosaic(go))
            {
                _processor.Process(go);
                var hitRenderers = go.GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < hitRenderers.Length; i++)
                {
                    var r = hitRenderers[i];
                    if (r == null) continue;
                    int rId = r.GetInstanceID();
                    _detector.InvalidateRendererMemo(rId);
                    _processedRendererIds.Add(rId);
                    AddWatch(r, rId);
                }
                return;
            }

            var renderers = go.GetComponentsInChildren<Renderer>(true);
            bool anyProcessed = false;
            bool hasMaterialFix = false;
            bool deferredOverflow = false;

            int inlineCount = Math.Min(renderers.Length, InlineSubtreeLimit);
            for (int i = 0; i < inlineCount; i++)
            {
                var r = renderers[i];
                if (r == null) continue;
                if (trackMaterialFix)
                {
                    _materialFixer.TrackTarget(r);
                    if (_materialFixer.IsTracked(r.GetInstanceID()))
                    {
                        _materialFixer.FixSingle(r);
                        hasMaterialFix = true;
                    }
                }
                if (ProcessRenderer(r))
                    anyProcessed = true;
                if (_textureOverride.HasOverrides)
                    _textureOverride.ApplyToRenderer(r);
            }

            // 超大子树（如整套场景/UI 根节点）超出部分压入分帧队列，防止单帧阻塞
            if (renderers.Length > InlineSubtreeLimit)
            {
                deferredOverflow = true;
                for (int i = InlineSubtreeLimit; i < renderers.Length; i++)
                {
                    var r = renderers[i];
                    if (r == null) continue;
                    if (_deferredRendererIds.Add(r.GetInstanceID()))
                        _deferredRenderers.Enqueue(r);
                }
            }

            if (hasMaterialFix)
            {
                anyProcessed = true;
                _switchController.MarkDirty();
            }

            if (!anyProcessed && !deferredOverflow)
            {
                if (_cleanRootRetryAt.Count >= CleanRootCacheCap)
                    _cleanRootRetryAt.Clear();
                _cleanRootRetryAt[rootId] = Time.unscaledTime + RootActivationRetrySeconds;
            }
        }

        // =====================================================================
        // 监视列表
        // =====================================================================
        private void AddWatch(Renderer renderer, int rendererId)
        {
            if (_watchIds.Add(rendererId))
                _watchList.Add(new WatchEntry { Renderer = renderer, RendererId = rendererId });
        }

        private void ProcessWatchlistRecheck()
        {
            if (_watchList.Count == 0) return;

            double budgetMs = Mathf.Max(0.5f, _settings.ScanTimeBudgetMs.Value);
            _watchRecheckWatch.Restart();
            _watchScratch.Clear();

            int processed = 0;
            bool budgetOut = false;

            for (int i = 0; i < _watchList.Count; i++)
            {
                var entry = _watchList[i];

                if (budgetOut)
                {
                    _watchScratch.Add(entry);
                    continue;
                }

                if (entry.Renderer == null)
                {
                    _watchIds.Remove(entry.RendererId);
                    continue;
                }

                ProcessRenderer(entry.Renderer);

                bool keep = _processedRendererIds.Contains(entry.RendererId) ||
                            _detector.HasDormantMaterial(entry.Renderer);
                if (keep)
                    _watchScratch.Add(entry);
                else
                    _watchIds.Remove(entry.RendererId);

                processed++;
                if ((processed & 31) == 0 && _watchRecheckWatch.Elapsed.TotalMilliseconds >= budgetMs)
                    budgetOut = true;
            }

            _watchRecheckWatch.Stop();

            var swap = _watchList;
            _watchList = _watchScratch;
            _watchScratch = swap;
        }

        // =====================================================================
        // 材质 setter hook 回调
        // =====================================================================
        internal bool MaterialSetterHookEnabled => _settings.EnableMaterialSetterHook.Value;

        internal void OnMaterialAssigned(Renderer renderer)
        {
            if (renderer == null || IsProcessingMaterial) return;
            if (!_settings.EnablePlugin.Value || !_settings.EnableMaterialSetterHook.Value) return;

            try
            {
                int rendererId = renderer.GetInstanceID();

                int currentFrame = Time.frameCount;
                if (currentFrame != _lastMaterialHookFrame)
                {
                    _lastMaterialHookFrame = currentFrame;
                    MaterialHookFrameDedup.Clear();
                }
                if (!MaterialHookFrameDedup.Add(rendererId)) return;

                _detector.InvalidateRendererMemo(rendererId);
                _detector.InvalidateRendererMaterials(renderer);

                if (_settings.EnableMaterialMosaicOff.Value)
                {
                    _materialFixer.TrackTarget(renderer);
                    if (_materialFixer.IsTracked(rendererId))
                        _materialFixer.FixSingle(renderer);
                }

                if (_textureOverride.HasOverrides)
                    _textureOverride.ApplyToRenderer(renderer);

                if (_detector.IsMosaic(renderer))
                {
                    using (EnterMaterialGuard())
                    {
                        _processor.Process(renderer);
                        _detector.InvalidateRendererMemo(rendererId);
                        _processedRendererIds.Add(rendererId);
                        AddWatch(renderer, rendererId);
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"材质 setter hook 处理异常: {ex.Message}");
            }
        }

        // =====================================================================
        // Harmony 补丁安装
        // =====================================================================
        public void InstallPatches(Harmony harmony)
        {
            _harmony = harmony;
            _staticController.AttachHarmony(harmony);

            try
            {
                harmony.PatchAll(typeof(DemosaicEngine).Assembly);
                ApplyInstantiatePatches(harmony);

                if (_settings.EnableMaterialSetterHook.Value)
                    ApplyMaterialSetterPatches(harmony);

                if (_settings.DisableMethods.Value)
                    PatchMethodsByName(harmony);

                _staticController.Process();

                _log.LogInfo("Harmony 补丁应用成功，已启用实时对象拦截。");
            }
            catch (Exception e)
            {
                _log.LogError("Harmony 补丁应用失败: " + e);
            }
        }

        private void ApplyInstantiatePatches(Harmony harmony)
        {
            var postfix = new HarmonyMethod(typeof(DemosaicPatches), nameof(DemosaicPatches.InstantiatePostfix));

            foreach (var method in AccessTools.GetDeclaredMethods(typeof(Object)))
            {
                if (method.Name != nameof(Object.Instantiate)) continue;
                if (method.IsGenericMethodDefinition || method.ContainsGenericParameters) continue;

                try
                {
                    harmony.Patch(method, postfix: postfix);
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"跳过 Instantiate 重载 {method}: {ex.Message}");
                }
            }
        }

        private void ApplyMaterialSetterPatches(Harmony harmony)
        {
#if DEMOSAIC_IL2CPP
            _log.LogWarning("IL2CPP 运行时不支持 Renderer 材质 setter Hook（会递归崩溃），已跳过；" +
                            "动态材质变更改由 SetActive / Instantiate 事件与监视列表兜底。");
#else
            var postfix = new HarmonyMethod(typeof(DemosaicPatches), nameof(DemosaicPatches.MaterialSetterPostfix));
            int patched = 0;

            patched += TryPatch(harmony, AccessTools.PropertySetter(typeof(Renderer), "material"), postfix);
            patched += TryPatch(harmony, AccessTools.PropertySetter(typeof(Renderer), "sharedMaterial"), postfix);
            patched += TryPatch(harmony, AccessTools.PropertySetter(typeof(Renderer), "materials"), postfix);
            patched += TryPatch(harmony, AccessTools.PropertySetter(typeof(Renderer), "sharedMaterials"), postfix);

            if (patched > 0)
            {
                _materialSetterPatched = true;
                _log.LogInfo($"已 Hook {patched} 个 Renderer 材质 setter，可实时捕获动态材质变更。");
            }
#endif
        }

        private int TryPatch(Harmony harmony, MethodInfo method, HarmonyMethod postfix)
        {
            if (method == null) return 0;
            try
            {
                harmony.Patch(method, postfix: postfix);
                return 1;
            }
            catch (Exception ex)
            {
                _log.LogDebug($"材质 setter patch 失败: {ex.Message}");
                return 0;
            }
        }

        private void PatchMethodsByName(Harmony harmony)
        {
            var keywords = _settings.MethodDisableKeywordArray;
            if (keywords == null || keywords.Length == 0) return;

            var excludeKeywords = _settings.MethodExcludeKeywordArray;
            var assemblyNames = DemosaicSettings.Parse(_settings.MethodPatchTargetAssemblies.Value);
            if (assemblyNames.Length == 0) return;

            var prefix = new HarmonyMethod(typeof(DemosaicPatches), nameof(DemosaicPatches.GenericDisablePrefix));
            int patchedCount = 0;
            int skipped = 0;

            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;
                var name = assembly.GetName().Name;
                if (string.IsNullOrEmpty(name)) continue;

                bool targeted = false;
                for (int i = 0; i < assemblyNames.Length; i++)
                {
                    if (string.Equals(assemblyNames[i], name, StringComparison.OrdinalIgnoreCase))
                    {
                        targeted = true;
                        break;
                    }
                }
                if (!targeted) continue;

                Type[] types;
                try { types = assembly.GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch { continue; }
                if (types == null) continue;

                for (int t = 0; t < types.Length; t++)
                {
                    var type = types[t];
                    if (type == null) continue;

                    MethodInfo[] methods;
                    try
                    {
                        methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic |
                                                  BindingFlags.Instance | BindingFlags.Static);
                    }
                    catch { continue; }

                    for (int m = 0; m < methods.Length; m++)
                    {
                        var method = methods[m];
                        if (method.IsSpecialName || method.IsGenericMethod || method.ContainsGenericParameters ||
                            method.IsAbstract || method.ReturnType != typeof(void))
                            continue;

                        string methodName = method.Name;
                        if (!MosaicDetector.ContainsAny(methodName, keywords)) continue;
                        if (MosaicDetector.ContainsAny(methodName, excludeKeywords))
                        {
                            skipped++;
                            _log.LogDebug($"排除跳过: {type.FullName}.{methodName}");
                            continue;
                        }

                        try
                        {
                            harmony.Patch(method, prefix: prefix);
                            patchedCount++;
                            _log.LogDebug($"已拦截: {type.FullName}.{methodName}");
                        }
                        catch (Exception ex)
                        {
                            _log.LogDebug($"拦截失败: {type.FullName}.{methodName} - {ex.Message}");
                        }
                    }
                }
            }

            _log.LogInfo($"方法拦截完成，共拦截 {patchedCount} 个方法，排除跳过 {skipped} 个。");
        }
    }
}
