using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;
#if DEMOSAIC_IL2CPP
using Il2CppInterop.Runtime;
#endif

namespace DemosaicPlugin
{
    /// <summary>
    /// F8（分帧可疑马赛克/静态系统/URP Feature/资产诊断）、F9（开关与修复目标导出）、
    /// F11（分帧场景渲染器流式导出）诊断器。报告默认落盘至 BepInEx/plugins/Demosaic/Reports/。
    /// </summary>
    internal sealed class MosaicDiagnostics
    {
        private enum CandidateScanStage : byte
        {
            Idle = 0,
            Renderers = 1,
            RuntimeAndGates = 2,
            ShadersAndPipeline = 3,
            AssetsAndUi = 4,
            Finalize = 5
        }

        private const int MaxItemsPerSection = 150;
        private const int MaxGateResolveAttempts = 6;
        private const int BufferShrinkThreshold = 65536;

        private static readonly MaterialPropertyBlock SharedProbeBlock = new MaterialPropertyBlock();
        private static readonly int BaseMapPropId = Shader.PropertyToID("_BaseMap");
        private static readonly int MainTexPropId = Shader.PropertyToID("_MainTex");

        private static readonly string[] DefaultCandidateNameKeywords =
        {
            "mosaic", "moza", "mozic", "mazic", "mozaic", "censor", "pixel", "penis", "chinpo",
            "penetrat", "phallus", "genital", "lidpatched", "_lid_", "pacone"
        };

        private static readonly string[] DefaultMosaicAssetKeywords =
        {
            "mosaic", "moza", "mozic", "mazic", "censor", "pixel", "strictmosaic"
        };

        private static readonly string[] CandidatePropertyKeywords = { "mosaic", "pixel", "censor", "moza" };
        private static readonly string[] ExtraShaderNameKeywords = { "lidpatched", "pacone", "mosaic", "censor" };

        private readonly DemosaicSettings _settings;
        private readonly ManualLogSource _log;
        private readonly MaterialMosaicFixer _materialFixer;
        private readonly MosaicSwitchController _switchController;
        private readonly StaticMosaicController _staticController;
        private readonly TextureOverrideController _textureOverride;
        private readonly Func<string> _runtimeSummaryProvider;

        // ── F11 分帧流式导出状态 ──
        private readonly List<Renderer> _exportTargets = new List<Renderer>();
        private readonly StringBuilder _exportLineBuffer = new StringBuilder(512);
        private readonly Stopwatch _workWatch = new Stopwatch();
        private StreamWriter _exportWriter;
        private string _exportFilePath;
        private bool _exporting;
        private int _exportIndex;
        private int _exportWrittenCount;

        // ── F8 分帧诊断扫描状态 ──
        private readonly List<Renderer> _scanTargets = new List<Renderer>();
        private readonly StringBuilder _scanBuffer = new StringBuilder(8192);
        private CandidateScanStage _scanStage = CandidateScanStage.Idle;
        private int _scanIndex;
        private int _scanCandidates;
        private int _scanGates;
        private string[] _mergedCandidateKeywords;
        private string[] _mergedAssetKeywords;

        // ── 门控类型缓存 ──
        private float _gateResolveRetryAt;
        private int _gateResolveAttempts;
        private Type[] _gateTypes;
        private bool _gateTypesResolved;
        private bool _gateTypesWarned;

        public bool IsExporting => _exporting;
        public bool IsScanningCandidates => _scanStage != CandidateScanStage.Idle;

        public MosaicDiagnostics(
            DemosaicSettings settings,
            ManualLogSource log,
            MaterialMosaicFixer materialFixer,
            MosaicSwitchController switchController,
            StaticMosaicController staticController,
            TextureOverrideController textureOverride,
            Func<string> runtimeSummaryProvider = null)
        {
            _settings = settings;
            _log = log;
            _materialFixer = materialFixer;
            _switchController = switchController;
            _staticController = staticController;
            _textureOverride = textureOverride;
            _runtimeSummaryProvider = runtimeSummaryProvider;
        }

        public void OnAssemblyLoaded()
        {
            if (_gateTypesResolved && (_gateTypes == null || _gateTypes.Length == 0))
                ResetGateCache();
        }

        public void ResetGateCache()
        {
            _gateTypes = null;
            _gateTypesResolved = false;
            _gateTypesWarned = false;
            _gateResolveAttempts = 0;
            _gateResolveRetryAt = 0f;
        }

        public void CancelExport()
        {
            if (_exporting)
            {
                _exporting = false;
                _exportTargets.Clear();
                CloseExportWriter();
            }
            if (_scanStage != CandidateScanStage.Idle)
            {
                _scanStage = CandidateScanStage.Idle;
                _scanTargets.Clear();
                ResetBuffer(_scanBuffer, 8192);
            }
        }

        public void FlushExport()
        {
            CloseExportWriter();
            ResetBuffer(_exportLineBuffer, 512);
            ResetBuffer(_scanBuffer, 8192);
        }

        /// <summary>每帧推进 F8 分帧诊断扫描与 F11 分帧场景导出。</summary>
        public void Update()
        {
            if (_scanStage != CandidateScanStage.Idle)
                UpdateCandidateScan();

            if (_exporting)
                UpdateExport();
        }

        // =====================================================================
        // F11：分帧场景渲染器流式导出（再按一次取消）
        // =====================================================================
        public void ToggleExport()
        {
            if (_exporting)
            {
                CancelOnlyExport();
                _log.LogInfo("[Demosaic Export] 已手动取消场景渲染器导出。");
                return;
            }
            StartExport();
        }

        private void CancelOnlyExport()
        {
            _exporting = false;
            _exportTargets.Clear();
            CloseExportWriter();
            ResetBuffer(_exportLineBuffer, 512);
        }

        public void StartExport()
        {
            CancelOnlyExport();

            bool includeInactive = _settings.IncludeInactiveObjects.Value;
            if (SceneObjectFinder.FillRenderers(_exportTargets, includeInactive) == 0)
            {
                _log.LogInfo("[Demosaic Export] 场景中未找到任何渲染器。");
                return;
            }

            _exportFilePath = TryCreateReportPath("scene_export");
            if (_exportFilePath != null)
            {
                try
                {
                    _exportWriter = new StreamWriter(_exportFilePath, false, new UTF8Encoding(false), 16384);
                    _exportWriter.WriteLine($"# Demosaic {DemosaicVersion.Value} Scene Export");
                    _exportWriter.WriteLine($"# Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss} | Scene: {GetActiveSceneName()} | IncludeInactive: {includeInactive} | TotalRenderers: {_exportTargets.Count}");
                    _exportWriter.WriteLine();
                }
                catch (Exception ex)
                {
                    _log.LogWarning($"[Demosaic Export] 创建报告文件失败（回退到日志输出）: {ex.Message}");
                    CloseExportWriter();
                    _exportFilePath = null;
                }
            }

            _exportIndex = 0;
            _exportWrittenCount = 0;
            _exporting = true;
            _log.LogInfo($"[Demosaic Export] 开始分帧导出 {_exportTargets.Count} 个渲染器（再按 F11 可取消）...");
        }

        private void UpdateExport()
        {
            int batchSize = Mathf.Max(1, _settings.ScanBatchSize.Value);
            double budgetMs = Math.Max(0.5, _settings.ScanTimeBudgetMs.Value);
            bool includeInactive = _settings.IncludeInactiveObjects.Value;

            _workWatch.Restart();
            int processed = 0;

            while (_exportIndex < _exportTargets.Count && processed < batchSize)
            {
                var renderer = _exportTargets[_exportIndex++];
                processed++;

                if (renderer == null) continue;
                if (!includeInactive && (!renderer.enabled || !renderer.gameObject.activeInHierarchy)) continue;

                WriteExportRenderer(renderer);

                if ((processed & 31) == 0 && _workWatch.Elapsed.TotalMilliseconds >= budgetMs)
                    break;
            }

            _workWatch.Stop();

            if (_exportIndex >= _exportTargets.Count)
            {
                string savedPath = _exportFilePath;
                int written = _exportWrittenCount;
                CancelOnlyExport();

                if (savedPath != null)
                    _log.LogInfo($"[Demosaic Export] 导出完成，共写入 {written} 条材质记录 -> {savedPath}");
                else
                    _log.LogInfo($"[Demosaic Export] 导出完成，共输出 {written} 条材质记录。");
            }
        }

        private void WriteExportRenderer(Renderer renderer)
        {
            var go = renderer.gameObject;
            string meshName = RuntimeInterop.GetMeshName(renderer) ?? "N/A";
            string goPath = GetHierarchyPath(go);
            bool isActive = renderer.enabled && go != null && go.activeInHierarchy;

            var materials = RuntimeInterop.GetSharedMaterials(renderer);
            if (materials == null) return;

            for (int i = 0; i < materials.Length; i++)
            {
                var mat = materials[i];
                if (mat == null) continue;

                string shaderName = mat.shader != null ? mat.shader.name : "N/A";
                string mainTexName = GetPrimaryTextureName(mat);

                _exportLineBuffer.Clear();
                _exportLineBuffer.Append("[Demosaic Export] GO: ").Append(goPath)
                    .Append(" | Active: ").Append(isActive ? "1" : "0")
                    .Append(" | Material: ").Append(mat.name)
                    .Append(" | Shader: ").Append(shaderName)
                    .Append(" | MainTex: ").Append(mainTexName)
                    .Append(" | Mesh: ").Append(meshName);

                string line = _exportLineBuffer.ToString();
                if (_exportWriter != null)
                    _exportWriter.WriteLine(line);
                else
                    _log.LogInfo(line);

                _exportWrittenCount++;
            }
        }

        private static string GetPrimaryTextureName(Material mat)
        {
            try
            {
                Texture tex = null;
                if (mat.HasProperty(BaseMapPropId)) tex = mat.GetTexture(BaseMapPropId);
                if (tex == null && mat.HasProperty(MainTexPropId)) tex = mat.GetTexture(MainTexPropId);
                return tex != null ? tex.name : "N/A";
            }
            catch (Exception)
            {
                return "N/A";
            }
        }

        private void CloseExportWriter()
        {
            if (_exportWriter != null)
            {
                try { _exportWriter.Flush(); _exportWriter.Dispose(); }
                catch (Exception) { }
                _exportWriter = null;
            }
            _exportFilePath = null;
        }

        // =====================================================================
        // F9：开关组件 + 静态系统 + 材质修复目标导出
        // =====================================================================
        public void DumpMosaicSwitches()
        {
            var switchTypes = _switchController.GetResolvedTypes();
            if ((switchTypes == null || switchTypes.Length == 0) && _settings.EnableMosaicSwitchOff.Value)
            {
                _switchController.ResolveTypes();
                switchTypes = _switchController.GetResolvedTypes();
            }

            var buffer = new StringBuilder(4096);
            buffer.Append($"# Demosaic {DemosaicVersion.Value} Switch & Fixer Report\n");
            buffer.Append($"# Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss} | Scene: {GetActiveSceneName()}\n");
            if (_runtimeSummaryProvider != null)
                buffer.Append(_runtimeSummaryProvider()).Append('\n');

            int total = 0;
            int converted = 0;
            int matched = 0;

            if (switchTypes == null || switchTypes.Length == 0)
            {
                buffer.Append("\n[Demosaic Switch] 未找到实例马赛克开关组件类型。\n");
            }
            else
            {
                buffer.Append('\n');
                var keywords = _settings.MosaicSwitchFieldKeywordArray;
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

                for (int t = 0; t < switchTypes.Length; t++)
                {
                    var type = switchTypes[t];

                    MethodInfo[] methods = null;
                    PropertyInfo[] properties = null;
                    FieldInfo[] fields = null;
                    try { methods = type.GetMethods(flags); } catch { }
                    try { properties = type.GetProperties(flags); } catch { }
                    try { fields = type.GetFields(flags); } catch { }

                    try
                    {
                        var instances = SceneObjectFinder.FindObjectsOfType(type, true);
                        if (instances == null || instances.Length == 0) continue;

                        for (int i = 0; i < instances.Length; i++)
                        {
                            total++;
                            var raw = instances[i];
                            var target = RuntimeInterop.AsConcreteType(raw, type);

                            buffer.Append("[Demosaic Switch] ").Append(type.FullName);
                            buffer.Append(" | rawType=").Append(raw?.GetType().Name ?? "null");
                            buffer.Append(" | converted=").Append(target != null);
                            if (target == null)
                            {
                                buffer.Append("  <<< 类型还原失败，该实例处理不了\n");
                                continue;
                            }
                            converted++;

                            var behaviour = RuntimeInterop.AsMonoBehaviour(target);
                            buffer.Append(" on '").Append(behaviour != null && behaviour.gameObject != null ? GetHierarchyPath(behaviour.gameObject) : "?").Append('\'');

                            var seenMembers = new HashSet<string>(StringComparer.Ordinal);
                            if (methods != null)
                            {
                                for (int m = 0; m < methods.Length; m++)
                                {
                                    var getter = methods[m];
                                    if (!getter.Name.StartsWith("get_", StringComparison.Ordinal)) continue;
                                    if (getter.GetParameters().Length != 0 || getter.ReturnType == typeof(void)) continue;

                                    string member = getter.Name.Substring(4);
                                    seenMembers.Add(member);
                                    MethodInfo setter;
                                    try { setter = type.GetMethod("set_" + member, flags, null, new[] { getter.ReturnType }, null); }
                                    catch (Exception) { continue; }

                                    try { AppendMember(buffer, member + "(prop)", getter.Invoke(target, null), keywords); }
                                    catch (Exception ex) { buffer.Append(" | ").Append(member).Append("=读取失败(").Append(ex.GetType().Name).Append(')'); }

                                    if (setter != null && keywords != null && MosaicDetector.ContainsAny(member, keywords)) matched++;
                                }
                            }

                            if (properties != null)
                            {
                                for (int p = 0; p < properties.Length; p++)
                                {
                                    var property = properties[p];
                                    if (!property.CanRead || property.GetIndexParameters().Length != 0) continue;
                                    if (!seenMembers.Add(property.Name)) continue;
                                    try { AppendMember(buffer, property.Name + "(prop)", property.GetValue(target), keywords); }
                                    catch { }
                                }
                            }

                            if (fields != null)
                            {
                                for (int f = 0; f < fields.Length; f++)
                                {
                                    var field = fields[f];
                                    if (field.IsLiteral || field.IsStatic) continue;
                                    try { AppendMember(buffer, field.Name + "(field)", field.GetValue(target), keywords); }
                                    catch { }
                                }
                            }

                            AppendSwitchTarget(buffer, target, type);
                            buffer.Append('\n');
                        }
                    }
                    catch (Exception ex)
                    {
                        _log.LogDebug($"导出开关组件失败 ({type.Name}): {ex.Message}");
                    }
                }
            }

            _staticController?.AppendDiagnostics(buffer);
            _materialFixer?.AppendDiagnostics(buffer);

            string summary = $"[Demosaic Switch] 开关实例 {total} 个（还原 {converted} / 命中可写成员 {matched}），材质修复目标 {_materialFixer?.TrackedCount ?? 0} 个。";
            EmitReport("switches", buffer, summary);
        }

        // =====================================================================
        // F8：分帧可疑马赛克全维诊断（再按一次取消）
        // =====================================================================
        public void ToggleCandidateScan()
        {
            if (_scanStage != CandidateScanStage.Idle)
            {
                _scanStage = CandidateScanStage.Idle;
                _scanTargets.Clear();
                ResetBuffer(_scanBuffer, 8192);
                _log.LogInfo("[Demosaic Scan] 已手动取消可疑马赛克诊断扫描。");
                return;
            }
            StartCandidateScan();
        }

        public void StartCandidateScan()
        {
            _scanTargets.Clear();
            ResetBuffer(_scanBuffer, 8192);

            _mergedCandidateKeywords = MergeKeywords(
                DefaultCandidateNameKeywords,
                _settings.ObjectKeywordArray,
                _settings.MaterialKeywordArray,
                _settings.ShaderKeywordArray,
                _settings.BakedTextureSmoothKeywordArray);

            _mergedAssetKeywords = MergeKeywords(
                DefaultMosaicAssetKeywords,
                _settings.MaterialKeywordArray,
                _settings.ShaderKeywordArray,
                _settings.TextureKeywordArray,
                _settings.BakedTextureSmoothKeywordArray);

            SceneObjectFinder.FillRenderers(_scanTargets, true);

            _scanBuffer.Append($"# Demosaic {DemosaicVersion.Value} Diagnostics Report\n");
            _scanBuffer.Append($"# Time: {DateTime.Now:yyyy-MM-dd HH:mm:ss} | Scene: {GetActiveSceneName()} | Pipeline: {GetRenderPipelineSummary()}\n");
            if (_runtimeSummaryProvider != null)
                _scanBuffer.Append(_runtimeSummaryProvider()).Append('\n');
            _scanBuffer.Append('\n');

            _scanIndex = 0;
            _scanCandidates = 0;
            _scanGates = 0;
            _scanStage = CandidateScanStage.Renderers;
            _log.LogInfo($"[Demosaic Scan] 开始分帧诊断（场景 Renderer {_scanTargets.Count} 个，再按 F8 可取消）...");
        }

        private void UpdateCandidateScan()
        {
            switch (_scanStage)
            {
                case CandidateScanStage.Renderers:
                    StepScanRenderers();
                    break;
                case CandidateScanStage.RuntimeAndGates:
                    _staticController?.AppendDiagnostics(_scanBuffer);
                    _textureOverride?.AppendDiagnostics(_scanBuffer);
                    _materialFixer?.AppendDiagnostics(_scanBuffer);
                    AppendMosaicGates(_scanBuffer, ref _scanGates);
                    _scanStage = CandidateScanStage.ShadersAndPipeline;
                    break;
                case CandidateScanStage.ShadersAndPipeline:
                    AppendUrpRendererFeatures(_scanBuffer);
                    AppendProjectorsAndDecals(_scanBuffer);
                    AppendLoadedShaderVariants(_scanBuffer);
                    _scanStage = CandidateScanStage.AssetsAndUi;
                    break;
                case CandidateScanStage.AssetsAndUi:
                    AppendAssetScan(_scanBuffer);
                    _scanStage = CandidateScanStage.Finalize;
                    break;
                case CandidateScanStage.Finalize:
                {
                    int totalRenderers = _scanTargets.Count;
                    string summary = $"[Demosaic Scan] 诊断完成：扫描 {totalRenderers} 个 Renderer，可疑 {_scanCandidates} 个，门控组件 {_scanGates} 个。";
                    EmitReport("scan", _scanBuffer, summary);
                    _scanStage = CandidateScanStage.Idle;
                    _scanTargets.Clear();
                    ResetBuffer(_scanBuffer, 8192);
                    break;
                }
            }
        }

        private void StepScanRenderers()
        {
            int batchSize = Mathf.Max(1, _settings.ScanBatchSize.Value);
            double budgetMs = Math.Max(0.5, _settings.ScanTimeBudgetMs.Value);

            _workWatch.Restart();
            int processed = 0;

            while (_scanIndex < _scanTargets.Count && processed < batchSize)
            {
                var renderer = _scanTargets[_scanIndex++];
                processed++;
                if (renderer != null)
                    InspectCandidateRenderer(renderer);

                if ((processed & 31) == 0 && _workWatch.Elapsed.TotalMilliseconds >= budgetMs)
                    break;
            }

            _workWatch.Stop();

            if (_scanIndex >= _scanTargets.Count)
            {
                if (_scanCandidates == 0)
                    _scanBuffer.Append("[Demosaic Scan] 场景 Renderer 中未发现明显可疑候选。\n");
                _scanStage = CandidateScanStage.RuntimeAndGates;
            }
        }

        private void InspectCandidateRenderer(Renderer renderer)
        {
            var materials = RuntimeInterop.GetSharedMaterials(renderer);
            if (materials == null) return;

            var go = renderer.gameObject;
            string goName = go != null ? go.name : "?";
            string reason = null;
            var details = new StringBuilder(160);

            int printedMaterials = 0;
            for (int m = 0; m < materials.Length; m++)
            {
                var material = materials[m];
                if (material == null) continue;

                var shader = material.shader;
                string shaderName = shader != null ? shader.name : "N/A";

                if (reason == null && MosaicDetector.ContainsAny(goName, _mergedCandidateKeywords)) reason = "对象名命中";
                if (reason == null && MosaicDetector.ContainsAny(material.name, _mergedCandidateKeywords)) reason = "材质名命中";
                if (reason == null && MosaicDetector.ContainsAny(shaderName, _mergedCandidateKeywords)) reason = "Shader名命中";

                if (printedMaterials++ >= 4) continue;

                details.Append(" | mat[").Append(m).Append("]=").Append(material.name)
                       .Append(" shader=").Append(shaderName)
                       .Append(" kw=[").Append(JoinShaderKeywords(material)).Append(']');

                if (shader == null) continue;

                var props = _materialFixer.GetShaderProps(shader);
                int printedTextures = 0;
                for (int p = 0; p < props.Length; p++)
                {
                    var entry = props[p];
                    bool nameMatched = MosaicDetector.ContainsAny(entry.Name, CandidatePropertyKeywords);

                    if (!nameMatched)
                    {
                        if (entry.Type != ShaderPropertyType.Texture) continue;
                        if (printedTextures++ >= 12) continue;
                    }

                    bool on;
                    string valueText;
                    try
                    {
                        if (entry.Type == ShaderPropertyType.Float || entry.Type == ShaderPropertyType.Range)
                        {
                            float number = material.GetFloat(entry.NameId);
                            on = number != 0f;
                            valueText = number.ToString();
                        }
                        else if (entry.Type == ShaderPropertyType.Int)
                        {
                            int number = material.GetInt(entry.NameId);
                            on = number != 0;
                            valueText = number.ToString();
                        }
                        else if (entry.Type == ShaderPropertyType.Color)
                        {
                            var color = material.GetColor(entry.NameId);
                            on = color.a != 0f;
                            valueText = color.ToString();
                        }
                        else if (entry.Type == ShaderPropertyType.Texture)
                        {
                            var texture = material.GetTexture(entry.NameId);
                            valueText = texture != null ? string.Concat("tex:", texture.name) : "tex:null";
                            on = texture != null && MosaicDetector.ContainsAny(texture.name, _mergedAssetKeywords);
                        }
                        else
                        {
                            on = true;
                            valueText = "(非数值类型)";
                        }
                    }
                    catch (Exception ex)
                    {
                        details.Append(" | ").Append(entry.Name).Append("=读取失败(").Append(ex.GetType().Name).Append(')');
                        continue;
                    }

                    details.Append(" | ").Append(entry.Name).Append('=').Append(valueText);
                    if (on)
                    {
                        details.Append("<ON>");
                        if (reason == null) reason = "属性/贴图命中";
                    }
                }
            }

            if (reason == null) return;

            _scanCandidates++;
            if (_scanCandidates <= MaxItemsPerSection)
            {
                _scanBuffer.Append("[Demosaic Scan] ").Append(reason).Append(" | GO='").Append(GetHierarchyPath(go)).Append('\'');
                if (HasPropertyBlock(renderer)) _scanBuffer.Append(" | 有 MaterialPropertyBlock");
                _scanBuffer.Append(details).Append('\n');
            }
            else if (_scanCandidates == MaxItemsPerSection + 1)
            {
                _scanBuffer.Append($"[Demosaic Scan] ... 候选超过 {MaxItemsPerSection} 条，后续已省略\n");
            }
        }

        // =====================================================================
        // 管线与渲染特性诊断（URP RendererFeature / Projector / DecalProjector）
        // =====================================================================
        private void AppendUrpRendererFeatures(StringBuilder buffer)
        {
            var featureType = RuntimeInterop.FindTypeByName("UnityEngine.Rendering.Universal.ScriptableRendererFeature");
            if (featureType == null) return;

            try
            {
#if DEMOSAIC_IL2CPP
                var features = Resources.FindObjectsOfTypeAll(Il2CppType.From(featureType));
#else
                var features = Resources.FindObjectsOfTypeAll(featureType);
#endif
                if (features == null) return;

                var isActiveProp = featureType.GetProperty("isActive", BindingFlags.Public | BindingFlags.Instance);
                buffer.Append($"\n[Demosaic URP] 已加载 ScriptableRendererFeature {features.Length} 个：\n");

                int printed = 0;
                for (int i = 0; i < features.Length; i++)
                {
                    var obj = features[i];
                    if (obj == null) continue;
                    if (printed++ >= MaxItemsPerSection)
                    {
                        buffer.Append("   ... 其余已省略\n");
                        break;
                    }

                    var concrete = RuntimeInterop.AsConcreteType(obj, featureType);
                    string typeName = concrete != null ? concrete.GetType().FullName : obj.GetType().FullName;
                    string activeText = "?";
                    if (concrete != null && isActiveProp != null)
                    {
                        try { activeText = isActiveProp.GetValue(concrete)?.ToString() ?? "?"; }
                        catch (Exception) { }
                    }

                    bool hit = MosaicDetector.ContainsAny(obj.name, _settings.CameraEffectKeywordArray) ||
                               MosaicDetector.ContainsAny(typeName, _settings.CameraEffectKeywordArray);

                    buffer.Append("   - name='").Append(obj.name)
                          .Append("' type=").Append(typeName)
                          .Append(" isActive=").Append(activeText)
                          .Append(hit ? "  <<< 命中后处理关键词\n" : "\n");
                }
                if (features.Length == 0) buffer.Append("   (无)\n");
            }
            catch (Exception ex)
            {
                _log.LogDebug($"枚举 URP ScriptableRendererFeature 失败: {ex.Message}");
            }
        }

        private void AppendProjectorsAndDecals(StringBuilder buffer)
        {
            var decalType = RuntimeInterop.FindTypeByName("UnityEngine.Rendering.Universal.DecalProjector");
            if (decalType != null)
            {
                try
                {
                    var decals = SceneObjectFinder.FindObjectsOfType(decalType, true);
                    if (decals != null && decals.Length > 0)
                    {
                        var matProp = decalType.GetProperty("material", BindingFlags.Public | BindingFlags.Instance);
                        buffer.Append($"\n[Demosaic Decal] 场景 URP DecalProjector {decals.Length} 个：\n");
                        int printed = 0;
                        for (int i = 0; i < decals.Length; i++)
                        {
                            if (printed++ >= MaxItemsPerSection)
                            {
                                buffer.Append("   ... 其余已省略\n");
                                break;
                            }
                            var concrete = RuntimeInterop.AsConcreteType(decals[i], decalType);
                            var behaviour = RuntimeInterop.AsMonoBehaviour(concrete);
                            var mat = concrete != null && matProp != null ? RuntimeInterop.AsMaterial(matProp.GetValue(concrete)) : null;
                            buffer.Append("   - GO='").Append(behaviour != null ? GetHierarchyPath(behaviour.gameObject) : "?")
                                  .Append("' enabled=").Append(behaviour != null && behaviour.enabled)
                                  .Append(" mat='").Append(mat != null ? mat.name : "null")
                                  .Append("' shader=").Append(mat != null && mat.shader != null ? mat.shader.name : "N/A")
                                  .Append('\n');
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"枚举 DecalProjector 失败: {ex.Message}");
                }
            }
        }

        // =====================================================================
        // 报告落盘与基础工具
        // =====================================================================
        private void EmitReport(string prefix, StringBuilder content, string summaryLine)
        {
            string filePath = TryCreateReportPath(prefix);
            if (filePath != null)
            {
                try
                {
                    File.WriteAllText(filePath, content.ToString(), new UTF8Encoding(false));
                    _log.LogInfo($"{summaryLine} 详细报告已保存 -> {filePath}");
                    return;
                }
                catch (Exception ex)
                {
                    _log.LogWarning($"写入诊断报告失败（回退到日志输出）: {ex.Message}");
                }
            }

            // 回退：按段输出，避免单条超大字符串冲爆控制台
            const int chunkSize = 8000;
            string full = content.ToString();
            for (int offset = 0; offset < full.Length; offset += chunkSize)
            {
                int len = Math.Min(chunkSize, full.Length - offset);
                _log.LogInfo(full.Substring(offset, len));
            }
            _log.LogInfo(summaryLine);
        }

        private static string TryCreateReportPath(string prefix)
        {
            try
            {
                string dir = Path.Combine(Paths.PluginPath, "Demosaic", "Reports");
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                string fileName = $"{prefix}_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
                return Path.Combine(dir, fileName);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string GetRenderPipelineSummary()
        {
            try
            {
                var rp = GraphicsSettings.currentRenderPipeline;
                if (rp == null) return "Built-in RP";
#if DEMOSAIC_IL2CPP
                string typeName = rp.GetIl2CppType()?.FullName ?? rp.GetType().FullName;
#else
                string typeName = rp.GetType().FullName;
#endif
                return $"{typeName} ({rp.name})";
            }
            catch (Exception)
            {
                return "Unknown";
            }
        }

        private static string GetActiveSceneName()
        {
            try
            {
                var scene = SceneManager.GetActiveScene();
                return string.IsNullOrEmpty(scene.name) ? "<Unnamed>" : scene.name;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private static string[] MergeKeywords(params string[][] sources)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int s = 0; s < sources.Length; s++)
            {
                var arr = sources[s];
                if (arr == null) continue;
                for (int i = 0; i < arr.Length; i++)
                {
                    if (!string.IsNullOrEmpty(arr[i]))
                        set.Add(arr[i]);
                }
            }
            var result = new string[set.Count];
            set.CopyTo(result);
            return result;
        }

        private static void ResetBuffer(StringBuilder buffer, int defaultCapacity)
        {
            buffer.Clear();
            if (buffer.Capacity > BufferShrinkThreshold)
                buffer.Capacity = defaultCapacity;
        }

        private static string GetHierarchyPath(GameObject go)
        {
            if (go == null) return "?";
            var t = go.transform;
            if (t == null || t.parent == null) return go.name;

            var parts = new List<string>(8);
            int depth = 0;
            while (t != null && depth < 12)
            {
                parts.Add(t.name);
                t = t.parent;
                depth++;
            }
            parts.Reverse();
            return string.Join("/", parts);
        }

        private static bool HasPropertyBlock(Renderer renderer)
        {
            try
            {
                SharedProbeBlock.Clear();
                renderer.GetPropertyBlock(SharedProbeBlock);
                return !SharedProbeBlock.isEmpty;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static void AppendMember(StringBuilder buffer, string name, object value, string[] keywords)
        {
            buffer.Append(" | ").Append(name).Append('=').Append(value);
            if (keywords != null && MosaicDetector.ContainsAny(name, keywords)) buffer.Append('*');
        }

        private void AppendSwitchTarget(StringBuilder buffer, object target, Type type)
        {
            try
            {
                var renderer = MosaicSwitchController.TryGetTargetRenderer(target, type);
                if (renderer == null)
                {
                    buffer.Append(" | target=N/A");
                    return;
                }

                buffer.Append(" | target='").Append(renderer.name).Append('\'');
                if (HasPropertyBlock(renderer)) buffer.Append(" | 有 MaterialPropertyBlock");
                var materials = RuntimeInterop.GetSharedMaterials(renderer);
                if (materials == null) return;

                for (int i = 0; i < materials.Length && i < 4; i++)
                {
                    var material = materials[i];
                    if (material == null) continue;
                    buffer.Append(" | mat[").Append(i).Append("]=").Append(material.name)
                          .Append(" shader=").Append(material.shader != null ? material.shader.name : "N/A")
                          .Append(" keywords=[").Append(JoinShaderKeywords(material)).Append(']');
                    AppendMaterialPropertyProbes(buffer, material, _settings.MosaicSwitchFieldKeywordArray);
                }
            }
            catch (Exception ex)
            {
                buffer.Append(" | target 读取失败: ").Append(ex.Message);
            }
        }

        private void AppendMaterialPropertyProbes(StringBuilder buffer, Material material, string[] keywords)
        {
            var shader = material.shader;
            if (shader == null || keywords == null || keywords.Length == 0) return;

            try
            {
                var props = _materialFixer.GetShaderProps(shader);
                int printedTextures = 0;
                for (int i = 0; i < props.Length; i++)
                {
                    var entry = props[i];
                    bool matched = MosaicDetector.ContainsAny(entry.Name, keywords);

                    if (!matched)
                    {
                        if (entry.Type != ShaderPropertyType.Texture) continue;
                        if (printedTextures++ >= 12) continue;
                    }

                    buffer.Append(" | ").Append(entry.Name).Append('=');
                    switch (entry.Type)
                    {
                        case ShaderPropertyType.Float:
                        case ShaderPropertyType.Range:
                            buffer.Append(material.GetFloat(entry.NameId));
                            break;
                        case ShaderPropertyType.Int:
                            buffer.Append(material.GetInt(entry.NameId));
                            break;
                        case ShaderPropertyType.Color:
                            buffer.Append(material.GetColor(entry.NameId));
                            break;
                        case ShaderPropertyType.Texture:
                        {
                            var texture = material.GetTexture(entry.NameId);
                            buffer.Append(texture != null ? "tex:" + texture.name : "tex:null");
                            break;
                        }
                        default:
                            buffer.Append("(非数值类型)");
                            break;
                    }
                    if (matched) buffer.Append('*');
                }
            }
            catch (Exception ex)
            {
                buffer.Append(" | shader 属性读取失败: ").Append(ex.Message);
            }
        }

        private static string JoinShaderKeywords(Material material)
        {
            try
            {
                var keywords = material.shaderKeywords;
                if (keywords == null) return string.Empty;

#if DEMOSAIC_IL2CPP
                var parts = new string[keywords.Length];
                for (int i = 0; i < keywords.Length; i++) parts[i] = keywords[i];
                return string.Join(" ", parts);
#else
                return string.Join(" ", keywords);
#endif
            }
            catch (Exception)
            {
                return "N/A";
            }
        }

        private void AppendAssetScan(StringBuilder buffer)
        {
            var assetKeywords = _mergedAssetKeywords ?? DefaultMosaicAssetKeywords;

            // ① 材质
            try
            {
#if DEMOSAIC_IL2CPP
                var materials = Resources.FindObjectsOfTypeAll(Il2CppType.From(typeof(Material)));
#else
                var materials = Resources.FindObjectsOfTypeAll(typeof(Material));
#endif
                if (materials != null)
                {
                    buffer.Append($"\n[Demosaic Asset] 已加载 Material {materials.Length} 个，命中候选：\n");
                    int found = 0;
                    for (int i = 0; i < materials.Length; i++)
                    {
                        var material = RuntimeInterop.AsConcreteType(materials[i], typeof(Material)) as Material;
                        if (material == null) continue;

                        var shader = material.shader;
                        string shaderName = shader != null ? shader.name : "N/A";
                        if (!MosaicDetector.ContainsAny(material.name, assetKeywords) &&
                            !MosaicDetector.ContainsAny(shaderName, assetKeywords)) continue;

                        found++;
                        if (found <= MaxItemsPerSection)
                        {
                            buffer.Append("   - mat='").Append(material.name).Append("' shader=").Append(shaderName);
                            AppendMaterialPropertyProbes(buffer, material, assetKeywords);
                            buffer.Append('\n');
                        }
                    }
                    if (found == 0) buffer.Append("   (无)\n");
                    else if (found > MaxItemsPerSection) buffer.Append($"   ... 其余 {found - MaxItemsPerSection} 个已省略\n");
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"材质扫描失败: {ex.Message}");
            }

            // ② 贴图名（含烘焙柔化关键词）
            try
            {
#if DEMOSAIC_IL2CPP
                var textures = Resources.FindObjectsOfTypeAll(Il2CppType.From(typeof(Texture2D)));
#else
                var textures = Resources.FindObjectsOfTypeAll(typeof(Texture2D));
#endif
                if (textures != null)
                {
                    buffer.Append($"[Demosaic Asset] 已加载 Texture2D {textures.Length} 个，命中候选：\n");
                    int found = 0;
                    for (int i = 0; i < textures.Length; i++)
                    {
                        var texture = RuntimeInterop.AsConcreteType(textures[i], typeof(Texture2D)) as Texture2D;
                        if (texture == null) continue;
                        if (!MosaicDetector.ContainsAny(texture.name, assetKeywords)) continue;

                        found++;
                        if (found <= MaxItemsPerSection)
                        {
                            buffer.Append("   - tex='").Append(texture.name).Append("' ")
                                  .Append(texture.width).Append('x').Append(texture.height)
                                  .Append(" format=").Append(texture.format).Append('\n');
                        }
                    }
                    if (found == 0) buffer.Append("   (无)\n");
                    else if (found > MaxItemsPerSection) buffer.Append($"   ... 其余 {found - MaxItemsPerSection} 个已省略\n");
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"贴图扫描失败: {ex.Message}");
            }

            // ③ UI 图形
            try
            {
                var graphicType = Type.GetType("UnityEngine.UI.Graphic, UnityEngine.UI");
                if (graphicType == null)
                {
                    buffer.Append("[Demosaic Asset] 未加载 UnityEngine.UI，跳过 UI 扫描。\n");
                }
                else
                {
#if DEMOSAIC_IL2CPP
                    var graphics = Resources.FindObjectsOfTypeAll(Il2CppType.From(graphicType));
#else
                    var graphics = Resources.FindObjectsOfTypeAll(graphicType);
#endif
                    if (graphics != null)
                    {
                        var materialProperty = graphicType.GetProperty("material");
                        buffer.Append($"[Demosaic Asset] 已加载 UI Graphic {graphics.Length} 个，命中候选：\n");

                        int found = 0;
                        for (int i = 0; i < graphics.Length; i++)
                        {
                            var graphic = RuntimeInterop.AsConcreteType(graphics[i], graphicType);
                            if (graphic == null) continue;

                            Material material = null;
                            try
                            {
                                if (materialProperty != null) material = RuntimeInterop.AsMaterial(materialProperty.GetValue(graphic));
                            }
                            catch (Exception) { }

                            var shader = material != null ? material.shader : null;
                            string shaderName = shader != null ? shader.name : null;
                            if (!MosaicDetector.ContainsAny(shaderName, assetKeywords) &&
                                !(material != null && MosaicDetector.ContainsAny(material.name, assetKeywords))) continue;

                            found++;
                            if (found <= MaxItemsPerSection)
                            {
                                string goName = "?";
                                var behaviour = RuntimeInterop.AsMonoBehaviour(graphic);
                                if (behaviour != null && behaviour.gameObject != null) goName = GetHierarchyPath(behaviour.gameObject);

                                buffer.Append("   - UI='").Append(goName)
                                      .Append("' mat='").Append(material != null ? material.name : "null")
                                      .Append("' shader=").Append(shaderName ?? "N/A").Append('\n');
                            }
                        }
                        if (found == 0) buffer.Append("   (无)\n");
                        else if (found > MaxItemsPerSection) buffer.Append($"   ... 其余 {found - MaxItemsPerSection} 个已省略\n");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"UI 扫描失败: {ex.Message}");
            }

            // ④ 全量 Renderer（含隐藏/未实例化）
            try
            {
#if DEMOSAIC_IL2CPP
                var allRenderers = Resources.FindObjectsOfTypeAll(Il2CppType.From(typeof(Renderer)));
#else
                var allRenderers = Resources.FindObjectsOfTypeAll(typeof(Renderer));
#endif
                if (allRenderers != null)
                {
                    buffer.Append($"[Demosaic Asset] 全部 Renderer（含隐藏/未实例化）{allRenderers.Length} 个，命中候选：\n");
                    int found = 0;
                    for (int i = 0; i < allRenderers.Length; i++)
                    {
                        var renderer = RuntimeInterop.AsConcreteType(allRenderers[i], typeof(Renderer)) as Renderer;
                        if (renderer == null) continue;

                        var materials = RuntimeInterop.GetSharedMaterials(renderer);
                        if (materials == null) continue;

                        string hit = null;
                        for (int m = 0; m < materials.Length; m++)
                        {
                            var material = materials[m];
                            if (material == null) continue;
                            string shaderName = material.shader != null ? material.shader.name : "N/A";
                            if (!MosaicDetector.ContainsAny(material.name, assetKeywords) && !MosaicDetector.ContainsAny(shaderName, assetKeywords)) continue;
                            hit = string.Concat("mat[", m, "]=", material.name, " shader=", shaderName);
                            break;
                        }
                        if (hit == null) continue;

                        found++;
                        if (found <= MaxItemsPerSection)
                        {
                            var go = renderer.gameObject;
                            buffer.Append("   - GO='").Append(go != null ? go.name : "?")
                                  .Append("' renderer='").Append(renderer.name).Append('\'')
                                  .Append(" active=").Append(go != null && go.activeInHierarchy)
                                  .Append(" scene=").Append(GetSceneName(go))
                                  .Append(" hideFlags=").Append(renderer.hideFlags)
                                  .Append(' ').Append(hit).Append('\n');
                        }
                    }
                    if (found == 0) buffer.Append("   (无)\n");
                    else if (found > MaxItemsPerSection) buffer.Append($"   ... 其余 {found - MaxItemsPerSection} 个已省略\n");
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"全量 Renderer 扫描失败: {ex.Message}");
            }

            // ⑤ CanvasRenderer
            try
            {
                var canvasRendererType = Type.GetType("UnityEngine.CanvasRenderer, UnityEngine.UIModule");
                if (canvasRendererType == null)
                {
                    buffer.Append("[Demosaic Asset] 未加载 UnityEngine.UIModule，跳过 CanvasRenderer 扫描。\n");
                }
                else
                {
#if DEMOSAIC_IL2CPP
                    var canvasRenderers = Resources.FindObjectsOfTypeAll(Il2CppType.From(canvasRendererType));
#else
                    var canvasRenderers = Resources.FindObjectsOfTypeAll(canvasRendererType);
#endif
                    var countProperty = canvasRendererType.GetProperty("materialCount");
                    var getMaterialMethod = canvasRendererType.GetMethod("GetMaterial", new[] { typeof(int) });

                    if (canvasRenderers != null && countProperty != null && getMaterialMethod != null)
                    {
                        buffer.Append($"[Demosaic Asset] 已加载 CanvasRenderer {canvasRenderers.Length} 个，命中候选：\n");
                        int found = 0;
                        var indexArg = new object[1];
                        for (int i = 0; i < canvasRenderers.Length; i++)
                        {
                            var canvasRenderer = RuntimeInterop.AsConcreteType(canvasRenderers[i], canvasRendererType);
                            if (canvasRenderer == null) continue;

                            int materialCount;
                            try { materialCount = (int)countProperty.GetValue(canvasRenderer); } catch (Exception) { continue; }

                            for (int m = 0; m < materialCount && m < 4; m++)
                            {
                                Material material = null;
                                indexArg[0] = m;
                                try { material = RuntimeInterop.AsMaterial(getMaterialMethod.Invoke(canvasRenderer, indexArg)); }
                                catch (Exception) { continue; }
                                if (material == null) continue;

                                string shaderName = material.shader != null ? material.shader.name : "N/A";
                                if (!MosaicDetector.ContainsAny(material.name, assetKeywords) && !MosaicDetector.ContainsAny(shaderName, assetKeywords)) continue;

                                found++;
                                if (found <= MaxItemsPerSection)
                                {
                                    var component = RuntimeInterop.AsComponent(canvasRenderers[i]);
                                    var go = component != null ? component.gameObject : null;
                                    buffer.Append("   - GO='").Append(go != null ? go.name : "?")
                                          .Append("' active=").Append(go != null && go.activeInHierarchy)
                                          .Append(" mat='").Append(material.name).Append("' shader=").Append(shaderName).Append('\n');
                                }
                                break;
                            }
                        }
                        if (found == 0) buffer.Append("   (无)\n");
                        else if (found > MaxItemsPerSection) buffer.Append($"   ... 其余 {found - MaxItemsPerSection} 个已省略\n");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"CanvasRenderer 扫描失败: {ex.Message}");
            }

            // ⑥ Camera CommandBuffer（仅 Built-in RP 支持；SRP 下调用会触发引擎警告刷屏）
            try
            {
                if (GraphicsSettings.currentRenderPipeline != null)
                {
                    buffer.Append("[Demosaic Asset] 当前为 SRP (URP/HDRP) 管线，跳过 Built-in Camera CommandBuffer 扫描。\n");
                }
                else
                {
                    var cameraEventType = Type.GetType("UnityEngine.Rendering.CameraEvent, UnityEngine.CoreModule");
                    var getCommandBuffers = cameraEventType != null
                        ? typeof(Camera).GetMethod("GetCommandBuffers", new[] { cameraEventType })
                        : null;

                    if (getCommandBuffers == null)
                    {
                        buffer.Append("[Demosaic Asset] 取不到 Camera.GetCommandBuffers，跳过相机后处理扫描。\n");
                    }
                    else
                    {
                        var cameras = Camera.allCameras;
                        buffer.Append($"[Demosaic Asset] 相机 {cameras.Length} 个的 CommandBuffer：\n");
                        int found = 0;
                        var eventArg = new object[1];
                        for (int i = 0; i < cameras.Length; i++)
                        {
                            var camera = cameras[i];
                            if (camera == null) continue;

                            foreach (var cameraEvent in Enum.GetValues(cameraEventType))
                            {
                                eventArg[0] = cameraEvent;
                                Array buffers;
                                try { buffers = getCommandBuffers.Invoke(camera, eventArg) as Array; }
                                catch (Exception) { continue; }
                                if (buffers == null) continue;

                                for (int b = 0; b < buffers.Length; b++)
                                {
                                    var commandBuffer = buffers.GetValue(b);
                                    if (commandBuffer == null) continue;
                                    found++;

                                    string bufferName = null;
                                    try
                                    {
                                        var nameProperty = commandBuffer.GetType().GetProperty("name");
                                        if (nameProperty != null) bufferName = nameProperty.GetValue(commandBuffer) as string;
                                    }
                                    catch (Exception) { }

                                    buffer.Append("   - cam='").Append(camera.name).Append("' event=").Append(cameraEvent)
                                          .Append(" buffer='").Append(bufferName ?? "?").Append("'\n");
                                }
                            }
                        }
                        if (found == 0) buffer.Append("   (无)\n");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"相机 CommandBuffer 扫描失败: {ex.Message}");
            }
        }

        private static string GetSceneName(GameObject go)
        {
            try
            {
                if (go == null) return "?";
                var scene = go.scene;
                return string.IsNullOrEmpty(scene.name) ? "<无场景>" : scene.name;
            }
            catch (Exception)
            {
                return "?";
            }
        }

        private bool ResolveGateTypes()
        {
            if (_gateTypesResolved) return _gateTypes != null && _gateTypes.Length > 0;
            if (Time.unscaledTime < _gateResolveRetryAt) return false;

            var keywords = _settings.MosaicGateMemberArray;
            if (keywords == null || keywords.Length == 0)
            {
                _gateResolveRetryAt = Time.unscaledTime + 5f;
                return false;
            }

            var found = new List<Type>(2);
            var assemblies = RuntimeInterop.CollectGameAssemblies();
            for (int a = 0; a < assemblies.Count; a++)
            {
                Type[] types;
                try { types = assemblies[a].GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch { continue; }
                if (types == null) continue;

                for (int i = 0; i < types.Length; i++)
                {
                    var type = types[i];
                    if (type == null || type.IsAbstract || !typeof(MonoBehaviour).IsAssignableFrom(type)) continue;
                    if (!HasGateMember(type, keywords)) continue;
                    if (!found.Contains(type)) found.Add(type);
                }
            }

            if (found.Count == 0)
            {
                _gateResolveAttempts++;
                if (_gateResolveAttempts >= MaxGateResolveAttempts)
                {
                    _gateTypesResolved = true;
                    _log.LogDebug($"未找到马赛克门控组件（成员签名 [{string.Join(",", keywords)}]），已停止定期重试。");
                }
                else
                {
                    _gateResolveRetryAt = Time.unscaledTime + 5f;
                    if (!_gateTypesWarned)
                    {
                        _gateTypesWarned = true;
                        _log.LogDebug($"暂未找到马赛克门控组件（成员签名 [{string.Join(",", keywords)}]），将有限重试。");
                    }
                }
                return false;
            }

            _gateTypes = found.ToArray();
            _gateTypesResolved = true;
            var names = new string[_gateTypes.Length];
            for (int i = 0; i < _gateTypes.Length; i++) names[i] = _gateTypes[i].FullName;
            _log.LogInfo($"马赛克门控组件已就绪: {string.Join(", ", names)}");
            return true;
        }

        private static bool HasGateMember(Type type, string[] keywords)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            MethodInfo[] methods = null;
            try { methods = type.GetMethods(flags); } catch (Exception) { }
            if (methods != null)
            {
                for (int i = 0; i < methods.Length; i++)
                {
                    string name = methods[i].Name;
                    if (name.StartsWith("get_", StringComparison.Ordinal)) name = name.Substring(4);
                    else if (name.StartsWith("set_", StringComparison.Ordinal)) name = name.Substring(4);
                    if (MosaicDetector.ContainsAny(name, keywords)) return true;
                }
            }

            FieldInfo[] fields = null;
            try { fields = type.GetFields(flags); } catch (Exception) { }
            if (fields != null)
            {
                for (int i = 0; i < fields.Length; i++)
                {
                    if (fields[i].Name.StartsWith("Native", StringComparison.Ordinal)) continue;
                    if (MosaicDetector.ContainsAny(fields[i].Name, keywords)) return true;
                }
            }
            return false;
        }

        private void AppendMosaicGates(StringBuilder buffer, ref int reported)
        {
            if (!ResolveGateTypes()) return;

            var keywords = _settings.MosaicGateMemberArray;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            buffer.Append('\n');
            for (int t = 0; t < _gateTypes.Length; t++)
            {
                var type = _gateTypes[t];
                try
                {
                    var instances = SceneObjectFinder.FindObjectsOfType(type, true);
                    if (instances == null || instances.Length == 0) continue;

                    MethodInfo[] methods = null;
                    FieldInfo[] fields = null;
                    try { methods = type.GetMethods(flags); } catch (Exception) { }
                    try { fields = type.GetFields(flags); } catch (Exception) { }

                    for (int i = 0; i < instances.Length; i++)
                    {
                        var target = RuntimeInterop.AsConcreteType(instances[i], type);
                        if (target == null) continue;

                        reported++;
                        var behaviour = RuntimeInterop.AsMonoBehaviour(target);
                        string goName = behaviour != null && behaviour.gameObject != null ? GetHierarchyPath(behaviour.gameObject) : "?";
                        buffer.Append("[Demosaic Gate] ").Append(type.FullName).Append(" on '").Append(goName).Append('\'');

                        if (methods != null)
                        {
                            for (int m = 0; m < methods.Length; m++)
                            {
                                var getter = methods[m];
                                if (!getter.Name.StartsWith("get_", StringComparison.Ordinal)) continue;
                                if (getter.GetParameters().Length != 0 || getter.ReturnType == typeof(void)) continue;

                                string member = getter.Name.Substring(4);
                                if (!MosaicDetector.ContainsAny(member, keywords) && !MosaicDetector.ContainsAny(member, CandidatePropertyKeywords)) continue;

                                object value;
                                try { value = getter.Invoke(target, null); } catch (Exception) { continue; }
                                AppendMemberOrList(buffer, member, value);
                            }
                        }

                        if (fields != null)
                        {
                            for (int f = 0; f < fields.Length; f++)
                            {
                                var field = fields[f];
                                if (field.IsStatic || field.IsLiteral) continue;
                                if (field.Name.StartsWith("Native", StringComparison.Ordinal)) continue;
                                if (!MosaicDetector.ContainsAny(field.Name, keywords)) continue;
                                try { AppendMemberOrList(buffer, field.Name + "(field)", field.GetValue(target)); }
                                catch (Exception) { }
                            }
                        }

                        buffer.Append('\n');
                    }
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"门控组件导出失败 ({type.Name}): {ex.Message}");
                }
            }
        }

        private void AppendMemberOrList(StringBuilder buffer, string name, object value)
        {
            if (value == null)
            {
                buffer.Append(" | ").Append(name).Append("=null");
                return;
            }

            var valueType = value.GetType();
            PropertyInfo countProperty = null;
            PropertyInfo itemProperty = null;
            try
            {
                countProperty = valueType.GetProperty("Count", BindingFlags.Public | BindingFlags.Instance);
                itemProperty = valueType.GetProperty("Item", BindingFlags.Public | BindingFlags.Instance,
                    null, null, new[] { typeof(int) }, null);
            }
            catch (Exception) { }

            if (countProperty == null || itemProperty == null || countProperty.PropertyType != typeof(int))
            {
                if (!(value is string) && !valueType.IsPrimitive && !valueType.IsEnum && !(value is Object))
                {
                    PropertyInfo[] subProperties = null;
                    try { subProperties = valueType.GetProperties(BindingFlags.Public | BindingFlags.Instance); }
                    catch (Exception) { }
                    if (subProperties != null && subProperties.Length > 0)
                    {
                        buffer.Append(" | ").Append(name).Append("={");
                        int printed = 0;
                        for (int i = 0; i < subProperties.Length && printed < 12; i++)
                        {
                            var sub = subProperties[i];
                            if (!sub.CanRead || sub.GetIndexParameters().Length != 0) continue;
                            object subValue;
                            try { subValue = sub.GetValue(value); }
                            catch (Exception) { continue; }
                            if (printed > 0) buffer.Append(", ");
                            buffer.Append(sub.Name).Append('=').Append(subValue);
                            printed++;
                        }
                        buffer.Append('}');
                        return;
                    }
                }

                buffer.Append(" | ").Append(name).Append('=').Append(value);
                return;
            }

            int count;
            try { count = (int)countProperty.GetValue(value); }
            catch (Exception) { count = -1; }

            buffer.Append(" | ").Append(name).Append("(列表 ").Append(count).Append(" 项)=");
            if (count <= 0) return;

            var indexArg = new object[1];
            for (int i = 0; i < count && i < 16; i++)
            {
                object element;
                indexArg[0] = i;
                try { element = itemProperty.GetValue(value, indexArg); }
                catch (Exception ex) { buffer.Append(" <第").Append(i).Append("项读取失败:").Append(ex.GetType().Name).Append('>'); break; }

                buffer.Append("\n      [").Append(i).Append("] ");
                var renderer = element as Renderer;
                if (renderer != null)
                {
                    buffer.Append("Renderer '").Append(renderer.name).Append('\'');
                    AppendRendererState(buffer, renderer, CandidatePropertyKeywords);
                    buffer.Append('\n');
                    continue;
                }

                if (element is Object unityObject) buffer.Append(unityObject.name);
                else buffer.Append(element);
                buffer.Append('\n');
            }
        }

        private void AppendRendererState(StringBuilder buffer, Renderer renderer, string[] propertyKeywords)
        {
            if (HasPropertyBlock(renderer)) buffer.Append(" 有MPB");
            var materials = RuntimeInterop.GetSharedMaterials(renderer);
            if (materials == null) return;

            for (int i = 0; i < materials.Length && i < 4; i++)
            {
                var material = materials[i];
                if (material == null) continue;
                buffer.Append(" | mat[").Append(i).Append("]=").Append(material.name)
                      .Append(" shader=").Append(material.shader != null ? material.shader.name : "N/A")
                      .Append(" kw=[").Append(JoinShaderKeywords(material)).Append(']');
                AppendMaterialPropertyProbes(buffer, material, propertyKeywords);
            }
        }

        private void AppendLoadedShaderVariants(StringBuilder buffer)
        {
            var keywords = _settings.MosaicMaterialShaderArray;

            try
            {
#if DEMOSAIC_IL2CPP
                var all = Resources.FindObjectsOfTypeAll(Il2CppType.From(typeof(Shader)));
#else
                var all = Resources.FindObjectsOfTypeAll(typeof(Shader));
#endif
                if (all == null) return;

                buffer.Append($"\n[Demosaic Shader] 内存中已加载 Shader {all.Length} 个，命中候选变体：\n");
                int found = 0;
                for (int i = 0; i < all.Length; i++)
                {
                    var shader = RuntimeInterop.AsConcreteType(all[i], typeof(Shader)) as Shader;
                    if (shader == null) continue;

                    string shaderName = shader.name;
                    if (!MosaicDetector.ContainsAny(shaderName, keywords) &&
                        !MosaicDetector.ContainsAny(shaderName, ExtraShaderNameKeywords) &&
                        !MosaicDetector.ContainsAny(shaderName, _settings.ShaderKeywordArray)) continue;

                    found++;
                    if (found <= MaxItemsPerSection)
                    {
                        int propCount = -1;
                        try { propCount = shader.GetPropertyCount(); } catch (Exception) { }
                        buffer.Append("   - ").Append(shaderName)
                              .Append("  (Shader 属性 ").Append(propCount)
                              .Append(" 个, InstanceID ").Append(shader.GetInstanceID()).Append(")\n");
                    }
                }
                if (found == 0) buffer.Append("   (无)\n");
                else if (found > MaxItemsPerSection) buffer.Append($"   ... 其余 {found - MaxItemsPerSection} 个已省略\n");
            }
            catch (Exception ex)
            {
                _log.LogDebug($"枚举 Shader 变体失败: {ex.Message}");
            }
        }
    }
}
