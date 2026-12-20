using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;
#if DEMOSAIC_IL2CPP
using Il2CppInterop.Runtime;
#endif

namespace DemosaicPlugin
{
    /// <summary>
    /// 相机后处理（MonoBehaviour / URP ScriptableRendererFeature）与贴花/投影（Projector / URP DecalProjector）清理器。
    /// </summary>
    internal sealed class CameraAndDecalCleaner
    {
        private readonly DemosaicSettings _settings;
        private readonly ManualLogSource _log;
        private readonly MosaicDetector _detector;

        private const int ProcessedIdLimit = 32768;

        private readonly HashSet<int> _processedCameraEffectIds = new HashSet<int>();
        private readonly HashSet<int> _processedDecalIds = new HashSet<int>();
        private readonly List<Behaviour> _disabledBehaviours = new List<Behaviour>();
        private readonly List<object> _disabledUrpFeatures = new List<object>();
        private bool _urpFeaturesPending = true;

        private Type _decalProjectorType;
        private PropertyInfo _decalMaterialProperty;
        private bool _decalProjectorResolved;

        private Type _urpFeatureType;
        private MethodInfo _urpFeatureSetActive;
        private PropertyInfo _urpFeatureIsActive;
        private bool _urpFeatureResolved;

        private bool _commandBufferResolved;
        private Type _cameraEventType;
        private Array _cameraEventValues;
        private MethodInfo _getCommandBuffersMethod;
        private MethodInfo _removeCommandBufferMethod;
        private PropertyInfo _commandBufferNameProp;

        public CameraAndDecalCleaner(DemosaicSettings settings, ManualLogSource log, MosaicDetector detector)
        {
            _settings = settings;
            _log = log;
            _detector = detector;
        }

        public void ResetProcessed()
        {
            _processedCameraEffectIds.Clear();
            _processedDecalIds.Clear();
            _urpFeaturesPending = true;
        }

        public void ClearDisabledHistory()
        {
            _disabledBehaviours.Clear();
            _disabledUrpFeatures.Clear();
        }

        /// <summary>清理已销毁对象的死引用并限制长会话 ID 集合规模。</summary>
        public void PruneDeadReferences()
        {
            for (int i = _disabledBehaviours.Count - 1; i >= 0; i--)
            {
                if (_disabledBehaviours[i] == null)
                    _disabledBehaviours.RemoveAt(i);
            }
            if (_processedCameraEffectIds.Count > ProcessedIdLimit)
                _processedCameraEffectIds.Clear();
            if (_processedDecalIds.Count > ProcessedIdLimit)
                _processedDecalIds.Clear();
        }

        /// <summary>恢复本会话中禁用的相机后处理脚本、Projector/Decal 及 URP RendererFeature。</summary>
        public void RestoreAll()
        {
            for (int i = 0; i < _disabledBehaviours.Count; i++)
            {
                var b = _disabledBehaviours[i];
                if (b != null)
                {
                    try { b.enabled = true; }
                    catch (Exception) { }
                }
            }
            _disabledBehaviours.Clear();

            if (_urpFeatureSetActive != null)
            {
                for (int i = 0; i < _disabledUrpFeatures.Count; i++)
                {
                    var feat = _disabledUrpFeatures[i];
                    if (feat == null) continue;
                    try { _urpFeatureSetActive.Invoke(feat, new object[] { true }); }
                    catch (Exception) { }
                }
            }
            _disabledUrpFeatures.Clear();
            _processedCameraEffectIds.Clear();
            _processedDecalIds.Clear();
        }

        public void ProcessCameraEffects()
        {
            if (!_settings.EnableCameraEffectDetection.Value) return;

            var keywords = _settings.CameraEffectKeywordArray;
            if (keywords == null || keywords.Length == 0) return;

            var cameras = SceneObjectFinder.FindObjects<Camera>(_settings.IncludeInactiveObjects.Value);
            for (int i = 0; i < cameras.Count; i++)
            {
                var cam = cameras[i];
                if (cam == null) continue;

                var components = cam.gameObject.GetComponents<MonoBehaviour>();
                for (int j = 0; j < components.Length; j++)
                {
                    var comp = components[j];
                    if (comp == null) continue;

                    int compId = comp.GetInstanceID();
                    if (_processedCameraEffectIds.Contains(compId)) continue;

                    string typeName = RuntimeInterop.GetComponentTypeName(comp);
                    if (string.IsNullOrEmpty(typeName)) continue;
                    if (!MosaicDetector.ContainsAny(typeName, keywords)) continue;

                    comp.enabled = false;
                    _disabledBehaviours.Add(comp);
                    _processedCameraEffectIds.Add(compId);
                    _log.LogInfo($"已禁用 Camera 后处理组件: {typeName} (on {cam.gameObject.name})");
                }

                ProcessCameraCommandBuffers(cam, keywords);
            }

            // URP ScriptableRendererFeature 属于全局管线资产，仅在启动/切场景/配置变更时检查一次，
            // 不再在周期扫描中重复调用 Resources.FindObjectsOfTypeAll。
            if (_urpFeaturesPending)
            {
                _urpFeaturesPending = false;
                ProcessUrpRendererFeatures(keywords);
            }
        }

        private bool TryResolveCommandBufferApi()
        {
            // Scriptable Render Pipeline (URP/HDRP) 不支持 Camera.GetCommandBuffers，强行调用会疯狂刷 Player.log
            try
            {
                if (UnityEngine.Rendering.GraphicsSettings.currentRenderPipeline != null)
                    return false;
            }
            catch (Exception) { }

            if (_commandBufferResolved)
                return _getCommandBuffersMethod != null && _removeCommandBufferMethod != null && _cameraEventValues != null;

            _commandBufferResolved = true;
            try
            {
                _cameraEventType = Type.GetType("UnityEngine.Rendering.CameraEvent, UnityEngine.CoreModule");
                var cbType = Type.GetType("UnityEngine.Rendering.CommandBuffer, UnityEngine.CoreModule");
                if (_cameraEventType != null && cbType != null)
                {
                    _cameraEventValues = Enum.GetValues(_cameraEventType);
                    _getCommandBuffersMethod = typeof(Camera).GetMethod("GetCommandBuffers", new[] { _cameraEventType });
                    _removeCommandBufferMethod = typeof(Camera).GetMethod("RemoveCommandBuffer", new[] { _cameraEventType, cbType });
                    _commandBufferNameProp = cbType.GetProperty("name", BindingFlags.Public | BindingFlags.Instance);
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"CommandBuffer API 解析失败: {ex.Message}");
            }

            return _getCommandBuffersMethod != null && _removeCommandBufferMethod != null && _cameraEventValues != null;
        }

        private void ProcessCameraCommandBuffers(Camera camera, string[] keywords)
        {
            if (!TryResolveCommandBufferApi()) return;

            try
            {
                for (int e = 0; e < _cameraEventValues.Length; e++)
                {
                    var evt = _cameraEventValues.GetValue(e);
                    Array buffers;
                    try { buffers = _getCommandBuffersMethod.Invoke(camera, new[] { evt }) as Array; }
                    catch (Exception) { continue; }
                    if (buffers == null || buffers.Length == 0) continue;

                    for (int b = 0; b < buffers.Length; b++)
                    {
                        var cb = buffers.GetValue(b);
                        if (cb == null) continue;

                        string cbName = null;
                        try { cbName = _commandBufferNameProp?.GetValue(cb) as string; }
                        catch (Exception) { }

                        if (string.IsNullOrEmpty(cbName) || !MosaicDetector.ContainsAny(cbName, keywords))
                            continue;

                        try
                        {
                            _removeCommandBufferMethod.Invoke(camera, new[] { evt, cb });
                            _log.LogInfo($"已移除 Camera CommandBuffer: '{cbName}' (cam={camera.name}, event={evt})");
                        }
                        catch (Exception ex)
                        {
                            _log.LogDebug($"移除 CommandBuffer '{cbName}' 失败: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"Camera CommandBuffer 清理跳过: {ex.Message}");
            }
        }

        public void ProcessDecalsAndProjectors()
        {
            if (!_settings.EnableDecalDetection.Value) return;

            try
            {
                var projectors = SceneObjectFinder.FindObjects<Projector>(_settings.IncludeInactiveObjects.Value);
                for (int i = 0; i < projectors.Count; i++)
                {
                    var proj = projectors[i];
                    if (proj == null) continue;

                    int projId = proj.GetInstanceID();
                    if (_processedDecalIds.Contains(projId)) continue;

                    var mat = proj.material;
                    if (mat != null && _detector.CheckMaterialFull(mat))
                    {
                        proj.enabled = false;
                        _disabledBehaviours.Add(proj);
                        _processedDecalIds.Add(projId);
                        _log.LogInfo($"已禁用 Projector: {proj.gameObject.name} (材质: {mat.name})");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"Projector 检测跳过: {ex.Message}");
            }

            ProcessDecalProjectors();
        }

        private bool TryResolveUrpRendererFeature()
        {
            if (_urpFeatureResolved)
                return _urpFeatureType != null && _urpFeatureSetActive != null;

            _urpFeatureResolved = true;
            try
            {
                _urpFeatureType =
                    Type.GetType("UnityEngine.Rendering.Universal.ScriptableRendererFeature, Unity.RenderPipelines.Universal.Runtime")
                    ?? Type.GetType("UnityEngine.Rendering.Universal.ScriptableRendererFeature, Unity.RenderPipelines.Universal");

                if (_urpFeatureType != null)
                {
                    _urpFeatureSetActive = _urpFeatureType.GetMethod("SetActive", new[] { typeof(bool) });
                    _urpFeatureIsActive = _urpFeatureType.GetProperty("isActive", BindingFlags.Public | BindingFlags.Instance);
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"ScriptableRendererFeature 类型解析失败: {ex.Message}");
            }

            return _urpFeatureType != null && _urpFeatureSetActive != null;
        }

        private void ProcessUrpRendererFeatures(string[] keywords)
        {
            if (!TryResolveUrpRendererFeature()) return;

            try
            {
#if DEMOSAIC_IL2CPP
                var features = Resources.FindObjectsOfTypeAll(Il2CppType.From(_urpFeatureType));
#else
                var features = Resources.FindObjectsOfTypeAll(_urpFeatureType);
#endif
                if (features == null) return;

                for (int i = 0; i < features.Length; i++)
                {
                    var raw = features[i];
                    if (raw == null) continue;

                    int id = raw.GetInstanceID();
                    if (_processedCameraEffectIds.Contains(id)) continue;

                    string assetName = raw.name;
                    string typeName;
#if DEMOSAIC_IL2CPP
                    typeName = raw.GetIl2CppType()?.Name;
#else
                    typeName = raw.GetType().Name;
#endif
                    if (!MosaicDetector.ContainsAny(assetName, keywords) &&
                        !MosaicDetector.ContainsAny(typeName, keywords))
                        continue;

                    var concrete = RuntimeInterop.AsConcreteType(raw, _urpFeatureType);
                    if (concrete == null) continue;

                    if (_urpFeatureIsActive != null &&
                        _urpFeatureIsActive.GetValue(concrete) is bool active && !active)
                    {
                        _processedCameraEffectIds.Add(id);
                        continue;
                    }

                    _urpFeatureSetActive.Invoke(concrete, new object[] { false });
                    _disabledUrpFeatures.Add(concrete);
                    _processedCameraEffectIds.Add(id);
                    _log.LogInfo($"已禁用 URP ScriptableRendererFeature: {typeName ?? "?"} (name={assetName})");
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"URP ScriptableRendererFeature 检测跳过: {ex.Message}");
            }
        }

        private bool TryResolveDecalProjector()
        {
            if (_decalProjectorResolved)
                return _decalProjectorType != null && _decalMaterialProperty != null;

            _decalProjectorResolved = true;
            try
            {
                _decalProjectorType =
                    Type.GetType("UnityEngine.Rendering.Universal.DecalProjector, Unity.RenderPipelines.Universal.Runtime")
                    ?? Type.GetType("UnityEngine.Rendering.Universal.DecalProjector, Unity.RenderPipelines.Universal");

                if (_decalProjectorType != null)
                    _decalMaterialProperty = _decalProjectorType.GetProperty("material")
                                             ?? _decalProjectorType.GetProperty("m_Material");
            }
            catch (Exception ex)
            {
                _log.LogDebug($"DecalProjector 类型解析失败: {ex.Message}");
            }

            if (_decalProjectorType == null)
                _log.LogDebug("未找到 DecalProjector 类型（游戏未使用 URP Decal），跳过 Decal 检测。");
            else if (_decalMaterialProperty == null)
                _log.LogDebug("DecalProjector 的 material 属性不可用，跳过 Decal 检测。");

            return _decalProjectorType != null && _decalMaterialProperty != null;
        }

        private void ProcessDecalProjectors()
        {
            if (!TryResolveDecalProjector()) return;

            try
            {
                var decals = SceneObjectFinder.FindObjectsOfType(_decalProjectorType, true);
                if (decals == null || decals.Length == 0) return;

                for (int i = 0; i < decals.Length; i++)
                {
                    var raw = decals[i];
                    if (raw == null) continue;

                    int decalId = raw.GetInstanceID();
                    if (_processedDecalIds.Contains(decalId)) continue;

                    var concrete = RuntimeInterop.AsConcreteType(raw, _decalProjectorType);
                    var behaviour = RuntimeInterop.AsMonoBehaviour(raw);
                    if (concrete == null || behaviour == null) continue;

                    var mat = RuntimeInterop.AsMaterial(_decalMaterialProperty.GetValue(concrete));
                    if (mat != null && _detector.CheckMaterialFull(mat))
                    {
                        behaviour.enabled = false;
                        _disabledBehaviours.Add(behaviour);
                        _processedDecalIds.Add(decalId);
                        _log.LogInfo($"已禁用 DecalProjector: {behaviour.gameObject.name} (材质: {mat.name})");
                    }
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"DecalProjector 检测跳过: {ex.Message}");
            }
        }
    }
}
