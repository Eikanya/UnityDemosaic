using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DemosaicPlugin
{
    /// <summary>
    /// UI / Canvas 覆盖层马赛克清理器（覆盖 2D / Live2D / Spine / GAL 中不走 3D Renderer 的 UGUI Image/RawImage）。
    /// 通过反射解析 UnityEngine.UI.Graphic，无编译期依赖，支持原始状态恢复。
    /// </summary>
    internal sealed class UiMosaicCleaner
    {
        private readonly DemosaicSettings _settings;
        private readonly ManualLogSource _log;
        private readonly MosaicDetector _detector;

        private readonly HashSet<int> _processedGraphicIds = new HashSet<int>();
        private readonly List<Behaviour> _disabledGraphics = new List<Behaviour>();

        private bool _resolved;
        private Type _graphicType;
        private PropertyInfo _materialForRenderingProp;
        private PropertyInfo _materialProp;
        private PropertyInfo _mainTextureProp;

        public UiMosaicCleaner(DemosaicSettings settings, ManualLogSource log, MosaicDetector detector)
        {
            _settings = settings;
            _log = log;
            _detector = detector;
        }

        private const int ProcessedIdLimit = 32768;

        public void ResetProcessed()
        {
            _processedGraphicIds.Clear();
        }

        public void ClearDisabledHistory()
        {
            _disabledGraphics.Clear();
        }

        public void PruneDeadReferences()
        {
            for (int i = _disabledGraphics.Count - 1; i >= 0; i--)
            {
                if (_disabledGraphics[i] == null)
                    _disabledGraphics.RemoveAt(i);
            }
            if (_processedGraphicIds.Count > ProcessedIdLimit)
                _processedGraphicIds.Clear();
        }

        public void RestoreAll()
        {
            for (int i = 0; i < _disabledGraphics.Count; i++)
            {
                var b = _disabledGraphics[i];
                if (b != null)
                {
                    try { b.enabled = true; }
                    catch (Exception) { }
                }
            }
            _disabledGraphics.Clear();
            _processedGraphicIds.Clear();
        }

        public void ProcessUiGraphics()
        {
            if (!_settings.EnableUiMosaicDetection.Value) return;
            if (!TryResolveGraphicType()) return;

            try
            {
                var graphics = SceneObjectFinder.FindObjectsOfType(_graphicType, _settings.IncludeInactiveObjects.Value);
                if (graphics == null || graphics.Length == 0) return;

                var mode = _settings.RemoveModeEntry.Value;
                bool verbose = _settings.LogProcessedObjects.Value;

                for (int i = 0; i < graphics.Length; i++)
                {
                    var raw = graphics[i];
                    if (raw == null) continue;

                    int id = raw.GetInstanceID();
                    if (_processedGraphicIds.Contains(id)) continue;

                    var behaviour = RuntimeInterop.AsMonoBehaviour(raw);
                    if (behaviour == null || !behaviour.enabled) continue;
                    var go = behaviour.gameObject;
                    if (go == null) continue;

                    bool hit = _detector.IsObjectNameOrParentMosaic(go);
                    if (!hit && (_materialForRenderingProp != null || _materialProp != null || _mainTextureProp != null))
                    {
                        var concrete = RuntimeInterop.AsConcreteType(raw, _graphicType);
                        if (concrete != null)
                        {
                            Material mat = null;
                            try
                            {
                                var matProp = _materialForRenderingProp ?? _materialProp;
                                if (matProp != null) mat = RuntimeInterop.AsMaterial(matProp.GetValue(concrete));
                            }
                            catch (Exception) { }
                            if (mat != null && _detector.CheckMaterialFull(mat))
                                hit = true;

                            if (!hit && _settings.EnableTextureDetection.Value && _mainTextureProp != null &&
                                _settings.TextureKeywordArray.Length > 0)
                            {
                                try
                                {
                                    var tex = _mainTextureProp.GetValue(concrete) as Texture;
                                    if (tex != null && MosaicDetector.ContainsAny(tex.name, _settings.TextureKeywordArray))
                                        hit = true;
                                }
                                catch (Exception) { }
                            }
                        }
                    }

                    if (!hit) continue;

                    // 白名单排除保护
                    if (IsExcludedByNameOrParent(go)) continue;

                    if (mode == RemoveMode.Destroy)
                    {
                        Object.Destroy(go);
                    }
                    else
                    {
                        behaviour.enabled = false;
                        _disabledGraphics.Add(behaviour);
                    }

                    _processedGraphicIds.Add(id);
                    if (verbose)
                        _log.LogInfo($"已去除 UI 覆盖层马赛克 ({mode}): {go.name}");
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"UI Graphic 马赛克检测跳过: {ex.Message}");
            }
        }

        private bool IsExcludedByNameOrParent(GameObject go)
        {
            var exclusions = _settings.ExclusionKeywordArray;
            if (exclusions == null || exclusions.Length == 0) return false;
            var current = go.transform;
            while (current != null)
            {
                if (MosaicDetector.ContainsAny(current.name, exclusions))
                    return true;
                current = current.parent;
            }
            return false;
        }

        private bool TryResolveGraphicType()
        {
            if (_resolved) return _graphicType != null;
            _resolved = true;
            try
            {
                _graphicType = Type.GetType("UnityEngine.UI.Graphic, UnityEngine.UI");
                if (_graphicType != null)
                {
                    _materialForRenderingProp = _graphicType.GetProperty("materialForRendering", BindingFlags.Public | BindingFlags.Instance);
                    _materialProp = _graphicType.GetProperty("material", BindingFlags.Public | BindingFlags.Instance);
                    _mainTextureProp = _graphicType.GetProperty("mainTexture", BindingFlags.Public | BindingFlags.Instance);
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"UnityEngine.UI.Graphic 解析失败: {ex.Message}");
            }
            return _graphicType != null;
        }
    }
}
