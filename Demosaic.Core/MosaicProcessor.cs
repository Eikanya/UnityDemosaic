using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;

namespace DemosaicPlugin
{
    /// <summary>
    /// 马赛克处理器。
    /// 设计要点：
    /// 1. 处理模式每次从配置实时读取，配置热改无需重建处理器（旧版重建会连带销毁已生效的透明材质）；
    /// 2. 透明材质由 <see cref="TransparentMaterialProvider"/> 统一提供且永不主动销毁。
    /// </summary>
    internal sealed class MosaicProcessor
    {
        private readonly DemosaicSettings _settings;
        private readonly ManualLogSource _log;
        private readonly MosaicDetector _detector;
        private readonly TransparentMaterialProvider _materialProvider;

        private struct RendererSnapshot
        {
            public Renderer Renderer;
            public Material[] OriginalMaterials;
            public UnityEngine.Rendering.ShadowCastingMode ShadowCastingMode;
            public bool ReceiveShadows;
            public bool ShadowsCaptured;
        }

        private const int MaxSnapshotCount = 512;

        private readonly Dictionary<int, Material[]> _transparentArrays = new Dictionary<int, Material[]>();
        private readonly Dictionary<int, RendererSnapshot> _rendererSnapshots = new Dictionary<int, RendererSnapshot>();
        private readonly Dictionary<int, GameObject> _disabledObjects = new Dictionary<int, GameObject>();
        private Material _arraySourceMaterial;

        public void ClearSnapshots()
        {
            _rendererSnapshots.Clear();
            _disabledObjects.Clear();
        }

        /// <summary>剔除场景内已被游戏销毁对象的死快照，防止阻止 Resources.UnloadUnusedAssets 回收旧材质与贴图。</summary>
        public void PruneDeadSnapshots()
        {
            if (_rendererSnapshots.Count > 0)
            {
                List<int> dead = null;
                foreach (var kvp in _rendererSnapshots)
                {
                    if (kvp.Value.Renderer == null)
                    {
                        dead = dead ?? new List<int>(8);
                        dead.Add(kvp.Key);
                    }
                }
                if (dead != null)
                {
                    for (int i = 0; i < dead.Count; i++)
                        _rendererSnapshots.Remove(dead[i]);
                }
            }

            if (_disabledObjects.Count > 0)
            {
                List<int> dead = null;
                foreach (var kvp in _disabledObjects)
                {
                    if (kvp.Value == null)
                    {
                        dead = dead ?? new List<int>(8);
                        dead.Add(kvp.Key);
                    }
                }
                if (dead != null)
                {
                    for (int i = 0; i < dead.Count; i++)
                        _disabledObjects.Remove(dead[i]);
                }
            }
        }

        /// <summary>恢复本场景内所有被透明化或禁用的对象，用于热关插件或一键对比有码/无码。</summary>
        public int RestoreAll()
        {
            int restored = 0;
            using (DemosaicEngine.EnterMaterialGuard())
            {
                foreach (var kvp in _rendererSnapshots)
                {
                    var snap = kvp.Value;
                    if (snap.Renderer == null) continue;
                    try
                    {
                        if (snap.OriginalMaterials != null)
                            RuntimeInterop.SetSharedMaterials(snap.Renderer, snap.OriginalMaterials);
                        if (snap.ShadowsCaptured)
                        {
                            snap.Renderer.shadowCastingMode = snap.ShadowCastingMode;
                            snap.Renderer.receiveShadows = snap.ReceiveShadows;
                        }
                        _detector.InvalidateRendererMemo(kvp.Key);
                        restored++;
                    }
                    catch
                    {
                    }
                }

                foreach (var kvp in _disabledObjects)
                {
                    var go = kvp.Value;
                    if (go == null) continue;
                    try
                    {
                        go.SetActive(true);
                        restored++;
                    }
                    catch
                    {
                    }
                }
            }

            _rendererSnapshots.Clear();
            _disabledObjects.Clear();
            return restored;
        }

        private void CaptureRendererSnapshot(Renderer renderer, Material[] currentMaterials)
        {
            if (renderer == null || currentMaterials == null) return;
            int id = renderer.GetInstanceID();
            if (_rendererSnapshots.ContainsKey(id)) return;
            if (_rendererSnapshots.Count >= MaxSnapshotCount)
            {
                PruneDeadSnapshots();
                if (_rendererSnapshots.Count >= MaxSnapshotCount) return;
            }

            var copy = new Material[currentMaterials.Length];
            for (int i = 0; i < currentMaterials.Length; i++)
                copy[i] = currentMaterials[i];

            var snap = new RendererSnapshot
            {
                Renderer = renderer,
                OriginalMaterials = copy
            };
            try
            {
                snap.ShadowCastingMode = renderer.shadowCastingMode;
                snap.ReceiveShadows = renderer.receiveShadows;
                snap.ShadowsCaptured = true;
            }
            catch
            {
            }
            _rendererSnapshots[id] = snap;
        }

        private void DisableObjectTracked(GameObject go)
        {
            if (go == null) return;
            int id = go.GetInstanceID();
            if (go.activeSelf && !_disabledObjects.ContainsKey(id))
            {
                if (_disabledObjects.Count >= MaxSnapshotCount)
                    PruneDeadSnapshots();
                if (_disabledObjects.Count < MaxSnapshotCount)
                    _disabledObjects[id] = go;
            }
            go.SetActive(false);
        }

        public MosaicProcessor(DemosaicSettings settings, ManualLogSource log, MosaicDetector detector,
            TransparentMaterialProvider materialProvider)
        {
            _settings = settings;
            _log = log;
            _detector = detector;
            _materialProvider = materialProvider;
        }

        public void Process(GameObject go)
        {
            if (go == null) return;

            using (DemosaicEngine.EnterMaterialGuard())
            {
                var mode = _settings.RemoveModeEntry.Value;
                bool verbose = _settings.LogProcessedObjects.Value;
                if (verbose) _log?.LogInfo($"去除马赛克 ({mode}): {go.name}");

                var material = mode == RemoveMode.Transparent || mode == RemoveMode.Smart
                    ? _materialProvider.Get()
                    : null;

                switch (mode)
                {
                    case RemoveMode.Disable:
                        DisableObjectTracked(go);
                        break;

                    case RemoveMode.Destroy:
                        Object.Destroy(go);
                        break;

                    case RemoveMode.Transparent:
                    {
                        if (material == null)
                        {
                            _log?.LogWarning($"无法对 {go.name} 应用透明模式，降级为禁用对象。");
                            DisableObjectTracked(go);
                            break;
                        }

                        var renderer = go.GetComponent<Renderer>();
                        if (renderer != null)
                        {
                            var materials = RuntimeInterop.GetSharedMaterials(renderer);
                            if (materials != null && materials.Length > 0)
                            {
                                CaptureRendererSnapshot(renderer, materials);
                                RuntimeInterop.SetSharedMaterials(renderer, GetTransparentMaterials(materials.Length, material));
                                DisableShadows(renderer);
                            }
                            else
                            {
                                _log?.LogWarning($"无法对 {go.name} 应用透明模式，降级为禁用对象。");
                                DisableObjectTracked(go);
                            }
                        }
                        else
                        {
                            // 空父节点：尝试透明化子 Renderer，无子 Renderer 时再降级为禁用
                            var children = go.GetComponentsInChildren<Renderer>(true);
                            if (children.Length == 0)
                            {
                                DisableObjectTracked(go);
                            }
                            else
                            {
                                for (int i = 0; i < children.Length; i++)
                                {
                                    var child = children[i];
                                    if (child == null) continue;
                                    var childMats = RuntimeInterop.GetSharedMaterials(child);
                                    if (childMats == null || childMats.Length == 0) continue;
                                    CaptureRendererSnapshot(child, childMats);
                                    RuntimeInterop.SetSharedMaterials(child, GetTransparentMaterials(childMats.Length, material));
                                    DisableShadows(child);
                                }
                            }
                        }
                        break;
                    }

                    case RemoveMode.Smart:
                    {
                        if (material == null)
                        {
                            _log?.LogWarning($"无法对 {go.name} 应用智能模式，降级为禁用对象。");
                            DisableObjectTracked(go);
                            break;
                        }

                        var renderer = go.GetComponent<Renderer>();
                        if (renderer != null)
                        {
                            ProcessSmart(renderer, material);
                        }
                        else
                        {
                            // 空父节点被名称命中：逐个替换子 Renderer 的马赛克材质槽，而不是整棵树禁用
                            var children = go.GetComponentsInChildren<Renderer>(true);
                            for (int i = 0; i < children.Length; i++)
                                ProcessSmart(children[i], material);
                        }
                        break;
                    }
                }
            }
        }

        public void Process(Renderer renderer)
        {
            if (renderer == null) return;

            using (DemosaicEngine.EnterMaterialGuard())
            {
                var mode = _settings.RemoveModeEntry.Value;
                var material = mode == RemoveMode.Transparent || mode == RemoveMode.Smart
                    ? _materialProvider.Get()
                    : null;

                switch (mode)
                {
                    case RemoveMode.Smart when material != null:
                        ProcessSmart(renderer, material);
                        return;

                    case RemoveMode.Transparent when material != null:
                    {
                        var materials = RuntimeInterop.GetSharedMaterials(renderer);
                        if (materials != null && materials.Length > 0)
                        {
                            CaptureRendererSnapshot(renderer, materials);
                            RuntimeInterop.SetSharedMaterials(renderer, GetTransparentMaterials(materials.Length, material));
                            DisableShadows(renderer);
                            if (_settings.LogProcessedObjects.Value)
                                _log?.LogInfo($"已去除马赛克 (透明模式): {renderer.name}");
                            return;
                        }
                        break;
                    }
                }

                if (_settings.LogProcessedObjects.Value)
                    _log?.LogInfo($"已去除马赛克 ({_settings.RemoveModeEntry.Value}): {renderer.name}");

                if (_settings.RemoveModeEntry.Value == RemoveMode.Destroy)
                    Object.Destroy(renderer.gameObject);
                else
                    DisableObjectTracked(renderer.gameObject);
            }
        }

        /// <summary>仅替换命中马赛克关键词的材质槽，保留同对象上的非马赛克材质。</summary>
        private void ProcessSmart(Renderer renderer, Material transparentMaterial)
        {
            var materials = RuntimeInterop.GetSharedMaterials(renderer);
            if (materials == null || materials.Length == 0)
            {
                if (_detector != null && _detector.IsObjectNameOrParentMosaic(renderer.gameObject))
                    DisableObjectTracked(renderer.gameObject);
                return;
            }

            bool changed = false;
            bool allTransparent = true;
            for (int i = 0; i < materials.Length; i++)
            {
                if (materials[i] == null) continue;
                if (IsMosaicMaterial(materials[i]))
                {
                    if (!changed) CaptureRendererSnapshot(renderer, materials);
                    materials[i] = transparentMaterial;
                    changed = true;
                }
                else if (materials[i] != transparentMaterial)
                {
                    allTransparent = false;
                }
            }

            if (changed)
            {
                RuntimeInterop.SetSharedMaterials(renderer, materials);
                // 仅当全部材质槽均已透明化时关闭阴影，避免误关角色本体的正常阴影
                if (allTransparent)
                    DisableShadows(renderer);
                if (_settings.LogProcessedObjects.Value)
                    _log?.LogInfo($"已去除马赛克 (智能模式 - 仅替换马赛克材质槽): {renderer.name}");
                return;
            }

            // 没有材质命中时，只有在对象名/父节点名命中的情况下才整体透明，
            // 避免"网格名/组件名命中"把整块皮肤误伤掉
            if (_detector != null && _detector.IsObjectNameOrParentMosaic(renderer.gameObject))
            {
                CaptureRendererSnapshot(renderer, materials);
                RuntimeInterop.SetSharedMaterials(renderer, GetTransparentMaterials(materials.Length, transparentMaterial));
                DisableShadows(renderer);
                if (_settings.LogProcessedObjects.Value)
                    _log?.LogInfo($"已去除马赛克 (智能模式 - 全透明回退): {renderer.name}");
            }
            else if (_settings.LogProcessedObjects.Value)
            {
                _log?.LogWarning($"跳过智能模式全透明回退以避免假阳性: {renderer.name} (仅网格名或组件名命中)");
            }
        }

        private bool IsMosaicMaterial(Material mat)
        {
            if (mat == null) return false;

            // 与检测器共用完整判定维度（材质名 + Shader名 + Shader属性 + 纹理名），并自动缓存
            return _detector.CheckMaterialFull(mat);
        }

        private Material[] GetTransparentMaterials(int count, Material transparentMaterial)
        {
            // 材质被重建后缓存必须失效，否则会继续指向已销毁的材质
            if (_arraySourceMaterial != transparentMaterial)
            {
                _transparentArrays.Clear();
                _arraySourceMaterial = transparentMaterial;
            }

            if (!_transparentArrays.TryGetValue(count, out var materials))
            {
                materials = new Material[count];
                for (int i = 0; i < count; i++)
                    materials[i] = transparentMaterial;
                _transparentArrays[count] = materials;
            }
            return materials;
        }

        private static void DisableShadows(Renderer renderer)
        {
            if (renderer == null) return;
            try
            {
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;
            }
            catch
            {
                // 部分 Renderer 类型不支持阴影设置
            }
        }
    }
}
