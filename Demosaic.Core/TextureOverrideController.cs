using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using UnityEngine;
#if DEMOSAIC_IL2CPP
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
#endif

namespace DemosaicPlugin
{
    /// <summary>
    /// 外部贴图按名热替换控制器（适配贴图烘焙型马赛克，如 INWATCH 的 *_pussy_* 贴图）。
    ///
    /// 设计要点：
    /// 1. 零编译期新依赖：运行时反射解析 UnityEngine.ImageConversion.LoadImage（兼容 Mono 与 IL2CPP）。
    /// 2. 零改包且完全可逆：不覆盖原生 Texture2D，仅替换材质贴图槽并记录快照，热关插件可瞬间恢复原贴图。
    /// 3. 自动对齐色彩空间（sRGB vs Linear）与采样参数，避免法线/遮罩贴图发白或光照错乱。
    /// 4. 目录为空或不存在时直接短路，零运行时开销；支持 F10 热重载磁盘上刚修改过的 PNG/JPG。
    /// </summary>
    internal sealed class TextureOverrideController
    {
        private struct TextureSlotSnapshot
        {
            public WeakReference<Material> MaterialRef;
            public int PropertyId;
            public WeakReference<Texture> OriginalTextureRef;
            public Texture2D AppliedTexture;
        }

        private const int CheckedMaterialCacheLimit = 32768;

        private readonly struct CacheKey : IEquatable<CacheKey>
        {
            public readonly string FilePath;
            public readonly bool IsLinear;

            public CacheKey(string filePath, bool isLinear)
            {
                FilePath = filePath;
                IsLinear = isLinear;
            }

            public bool Equals(CacheKey other)
            {
                return IsLinear == other.IsLinear &&
                       string.Equals(FilePath, other.FilePath, StringComparison.OrdinalIgnoreCase);
            }

            public override bool Equals(object obj) => obj is CacheKey other && Equals(other);

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = FilePath != null ? StringComparer.OrdinalIgnoreCase.GetHashCode(FilePath) : 0;
                    return (h * 397) ^ (IsLinear ? 1 : 0);
                }
            }
        }

        private static readonly string[] LinearHints =
        {
            "normal", "bump", "mask", "rough", "metal", "smooth", "occlusion", "height", "_ao", "gloss", "specular", "seam", "blush"
        };

        private readonly DemosaicSettings _settings;
        private readonly ManualLogSource _log;

        // 贴图名（不含扩展名，大小写不敏感）-> 磁盘路径
        private readonly Dictionary<string, string> _fileIndex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        // (文件路径, isLinear) -> 已解码的替换 Texture2D
        private readonly Dictionary<CacheKey, Texture2D> _loadedTextures = new Dictionary<CacheKey, Texture2D>();
        // 原贴图 InstanceID -> GPU 自动柔化生成的 Texture2D
        private readonly Dictionary<int, Texture2D> _smoothedTextures = new Dictionary<int, Texture2D>();
        // 已检查过（且无待替换项）的 Material InstanceID，避免重复遍历所有贴图槽
        private readonly HashSet<int> _checkedMaterialIds = new HashSet<int>();
        // 原始贴图槽快照：支持一键恢复与热重载
        private readonly Dictionary<long, TextureSlotSnapshot> _snapshots = new Dictionary<long, TextureSlotSnapshot>();

        private bool _indexLoaded;
        private bool _imageConversionResolved;
        private MethodInfo _loadImageMethod;
        private bool _loadImageHasMarkNonReadable;
        private string _resolvedDirectory;

        public TextureOverrideController(DemosaicSettings settings, ManualLogSource log)
        {
            _settings = settings;
            _log = log;
        }

        public bool HasOverrides
        {
            get
            {
                bool hasFiles = false;
                if (_settings.EnableTextureOverride.Value)
                {
                    EnsureIndexLoaded();
                    hasFiles = _fileIndex.Count > 0;
                }
                bool hasSmooth = _settings.EnableBakedTextureSmooth.Value &&
                                 _settings.BakedTextureSmoothKeywordArray.Length > 0;
                return hasFiles || hasSmooth;
            }
        }

        /// <summary>在插件加载期预扫一次贴图目录，便于在启动日志中立刻确认外部贴图是否就位。</summary>
        public void WarmupIndex()
        {
            if (!_settings.EnableTextureOverride.Value) return;
            EnsureIndexLoaded();
        }

        /// <summary>重新扫描磁盘目录并释放已缓存的外部贴图（供 F10 手动重扫或配置热改调用）。</summary>
        public void ReloadFromDisk()
        {
            // 先恢复现有槽位指向原图，再销毁旧替换 Texture2D，确保新图能重新应用且无显存泄漏
            RestoreAll();
            DestroyCachedTextures();
            _fileIndex.Clear();
            _checkedMaterialIds.Clear();
            _indexLoaded = false;
            EnsureIndexLoaded();
        }

        public void ResetCheckedMaterials()
        {
            _checkedMaterialIds.Clear();
        }

        public void TrimCachesIfOversized()
        {
            if (_checkedMaterialIds.Count > CheckedMaterialCacheLimit)
                _checkedMaterialIds.Clear();
        }

        public void OnSceneUnloaded()
        {
            _checkedMaterialIds.Clear();
            // 1. 清理已失效的弱引用快照，绝不阻止 Unity Resources.UnloadUnusedAssets 回收旧场景资产
            var deadKeys = new List<long>();
            var activeApplied = new HashSet<Texture2D>();
            foreach (var kvp in _snapshots)
            {
                if (!kvp.Value.MaterialRef.TryGetTarget(out var mat) || mat == null)
                {
                    deadKeys.Add(kvp.Key);
                }
                else if (kvp.Value.AppliedTexture != null)
                {
                    activeApplied.Add(kvp.Value.AppliedTexture);
                }
            }
            for (int i = 0; i < deadKeys.Count; i++)
                _snapshots.Remove(deadKeys[i]);

            // 2. 释放不再被任何存活材质槽引用的 GPU 柔化纹理（HideAndDontSave 必须手动 Destroy 才会释放显存）
            if (_smoothedTextures.Count > 0)
            {
                List<int> deadTexIds = null;
                foreach (var kvp in _smoothedTextures)
                {
                    var tex = kvp.Value;
                    if (tex == null || !activeApplied.Contains(tex))
                    {
                        if (tex != null)
                        {
                            try { UnityEngine.Object.Destroy(tex); }
                            catch (Exception) { }
                        }
                        deadTexIds = deadTexIds ?? new List<int>(8);
                        deadTexIds.Add(kvp.Key);
                    }
                }
                if (deadTexIds != null)
                {
                    for (int i = 0; i < deadTexIds.Count; i++)
                        _smoothedTextures.Remove(deadTexIds[i]);
                }
            }
        }

        public void Dispose()
        {
            RestoreAll();
            DestroyCachedTextures();
            _fileIndex.Clear();
            _checkedMaterialIds.Clear();
            _indexLoaded = false;
        }

        public int RestoreAll()
        {
            int restored = 0;
            foreach (var kvp in _snapshots)
            {
                var snap = kvp.Value;
                if (!snap.MaterialRef.TryGetTarget(out var mat) || mat == null) continue;
                if (!snap.OriginalTextureRef.TryGetTarget(out var origTex) || origTex == null) continue;
                try
                {
                    mat.SetTexture(snap.PropertyId, origTex);
                    restored++;
                }
                catch (Exception) { }
            }
            _snapshots.Clear();
            _checkedMaterialIds.Clear();
            return restored;
        }

        /// <summary>仅对当前场景中活跃的 Renderer 执行外部贴图替换/GPU柔化，不再调用 Resources.FindObjectsOfTypeAll 触碰未加载资产。</summary>
        public void ApplyToSceneRenderers(List<Renderer> renderers)
        {
            if (renderers == null || renderers.Count == 0 || !HasOverrides) return;

            int replacedSlots = 0;
            string sample = null;

            for (int i = 0; i < renderers.Count; i++)
            {
                var r = renderers[i];
                if (r == null) continue;
                var materials = RuntimeInterop.GetSharedMaterials(r);
                if (materials == null) continue;

                for (int m = 0; m < materials.Length; m++)
                {
                    var mat = materials[m];
                    if (mat == null) continue;
                    replacedSlots += ApplyToMaterial(mat, ref sample);
                }
            }

            if (replacedSlots > 0)
                _log.LogInfo($"已替换/柔化烘焙贴图: {replacedSlots} 个材质槽 | 例: {sample}");
        }

        /// <summary>对单个 Renderer 引用的材质立即执行外部贴图热替换或 GPU 去块柔化。</summary>
        public void ApplyToRenderer(Renderer renderer)
        {
            if (renderer == null || !HasOverrides) return;

            var materials = RuntimeInterop.GetSharedMaterials(renderer);
            if (materials == null) return;

            string sample = null;
            int replaced = 0;
            for (int i = 0; i < materials.Length; i++)
            {
                var mat = materials[i];
                if (mat == null) continue;
                replaced += ApplyToMaterial(mat, ref sample);
            }

            if (replaced > 0 && _settings.LogProcessedObjects.Value)
                _log.LogInfo($"已替换/柔化对象贴图: {renderer.name} ({replaced} 个槽 | {sample})");
        }

        private int ApplyToMaterial(Material material, ref string sample)
        {
            if (material == null) return 0;

            int matId = material.GetInstanceID();
            if (!_checkedMaterialIds.Add(matId)) return 0;

            int[] propIds;
            try { propIds = material.GetTexturePropertyNameIDs(); }
            catch (Exception) { return 0; }
            if (propIds == null || propIds.Length == 0) return 0;

            int replaced = 0;
            var shader = material.shader;
            bool allowExternal = _settings.EnableTextureOverride.Value && _fileIndex.Count > 0;
            bool allowSmooth = _settings.EnableBakedTextureSmooth.Value && _settings.BakedTextureSmoothKeywordArray.Length > 0;

            for (int i = 0; i < propIds.Length; i++)
            {
                int propId = propIds[i];
                Texture currentTex;
                try { currentTex = material.GetTexture(propId); }
                catch (Exception) { continue; }
                if (currentTex == null) continue;

                string texName = currentTex.name;
                if (string.IsNullOrEmpty(texName)) continue;
                if (texName.StartsWith("CleanTexOverride_", StringComparison.Ordinal) ||
                    texName.StartsWith("CleanTexSmooth_", StringComparison.Ordinal))
                    continue;

                Texture2D replacement = null;
                string tag = null;

                // ① 优先匹配外部 PNG/JPG 替换贴图
                if (allowExternal && TryResolveOverrideFile(texName, out string filePath, out bool? forcedLinear))
                {
                    if (TryResolveImageConversion())
                    {
                        bool isLinear = forcedLinear ?? InferLinearSpace(shader, propId, texName);
                        replacement = GetOrLoadTexture(filePath, isLinear, currentTex);
                        if (replacement != null)
                            tag = $"{Path.GetFileName(filePath)}, {(isLinear ? "Linear" : "sRGB")}";
                    }
                }
                // ② 兜底：命中烘焙贴图关键词的颜色贴图，执行 GPU 自动降采样+多级双线性去块柔化
                else if (allowSmooth && MosaicDetector.ContainsAny(texName, _settings.BakedTextureSmoothKeywordArray))
                {
                    if (!InferLinearSpace(shader, propId, texName))
                    {
                        int gridSize = Mathf.Clamp(_settings.BakedTextureSmoothGridSize.Value, 8, 256);
                        replacement = GetOrCreateSmoothedTexture(currentTex, gridSize);
                        if (replacement != null)
                            tag = $"GPU柔化({gridSize}→{replacement.width})";
                    }
                }

                if (replacement == null || ReferenceEquals(currentTex, replacement))
                    continue;

                long snapKey = MakeSnapshotKey(matId, propId);
                if (!_snapshots.ContainsKey(snapKey))
                {
                    _snapshots[snapKey] = new TextureSlotSnapshot
                    {
                        MaterialRef = new WeakReference<Material>(material),
                        PropertyId = propId,
                        OriginalTextureRef = new WeakReference<Texture>(currentTex),
                        AppliedTexture = replacement
                    };
                }

                try
                {
                    material.SetTexture(propId, replacement);
                    replaced++;
                    if (sample == null)
                        sample = $"{material.name} ({texName} → {tag})";
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"材质贴图槽替换失败 {material.name}.{texName}: {ex.Message}");
                }
            }

            return replaced;
        }

        /// <summary>
        /// 在 GPU 上对不可读的块状烘焙贴图执行「降采样到 gridSize 提取块中心色 → 多级双线性平滑放大」，
        /// 消除生硬像素方格边缘，同时保留整体肤色过渡。
        /// </summary>
        private Texture2D GetOrCreateSmoothedTexture(Texture original, int gridSize)
        {
            if (original == null) return null;
            int origId = original.GetInstanceID();
            if (_smoothedTextures.TryGetValue(origId, out var cached) && cached != null)
                return cached;

            int srcW = original.width;
            int srcH = original.height;
            if (srcW <= gridSize && srcH <= gridSize) return null;

            int targetMax = Math.Min(512, Math.Max(srcW, srcH));
            RenderTexture prevActive = RenderTexture.active;
            RenderTexture currentRt = null;

            try
            {
                // 第一步：降采样到 gridSize x gridSize，每方块取代表色，去掉硬直角台阶
                int stepW = Math.Min(gridSize, srcW);
                int stepH = Math.Min(gridSize, srcH);
                currentRt = RenderTexture.GetTemporary(stepW, stepH, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                currentRt.filterMode = FilterMode.Bilinear;
                currentRt.wrapMode = original.wrapMode;
                Graphics.Blit(original, currentRt);

                // 第二步：逐级 2x 双线性平滑放大，比一次直接放大过渡更圆润无棋盘感
                while (stepW < targetMax || stepH < targetMax)
                {
                    int nextW = Math.Min(targetMax, stepW * 2);
                    int nextH = Math.Min(targetMax, stepH * 2);
                    var nextRt = RenderTexture.GetTemporary(nextW, nextH, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                    nextRt.filterMode = FilterMode.Bilinear;
                    nextRt.wrapMode = original.wrapMode;
                    Graphics.Blit(currentRt, nextRt);
                    RenderTexture.ReleaseTemporary(currentRt);
                    currentRt = nextRt;
                    stepW = nextW;
                    stepH = nextH;
                }

                // 第三步：回读到 Texture2D 并生成 Mipmap，释放临时 RenderTexture 与 CPU 副本
                RenderTexture.active = currentRt;
                var result = new Texture2D(stepW, stepH, TextureFormat.RGBA32, true, false);
                result.name = "CleanTexSmooth_" + original.name;
                result.hideFlags = HideFlags.HideAndDontSave;
                result.ReadPixels(new Rect(0, 0, stepW, stepH), 0, 0, false);
                result.wrapMode = original.wrapMode;
                result.filterMode = FilterMode.Bilinear;
                result.anisoLevel = original.anisoLevel;
                result.mipMapBias = original.mipMapBias;
                result.Apply(true, true);

                _smoothedTextures[origId] = result;
                return result;
            }
            catch (Exception ex)
            {
                _log.LogDebug($"GPU 贴图柔化失败 ({original.name}): {ex.Message}");
                return null;
            }
            finally
            {
                RenderTexture.active = prevActive;
                if (currentRt != null)
                    RenderTexture.ReleaseTemporary(currentRt);
            }
        }

        private void EnsureIndexLoaded()
        {
            if (_indexLoaded) return;
            _indexLoaded = true;

            _resolvedDirectory = ResolveOverrideDirectory();
            if (string.IsNullOrEmpty(_resolvedDirectory) || !Directory.Exists(_resolvedDirectory))
                return;

            try
            {
                foreach (var file in Directory.EnumerateFiles(_resolvedDirectory, "*.*", SearchOption.AllDirectories))
                {
                    string ext = Path.GetExtension(file);
                    if (!string.Equals(ext, ".png", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ext, ".jpg", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(ext, ".jpeg", StringComparison.OrdinalIgnoreCase))
                        continue;

                    string stem = Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrEmpty(stem)) continue;

                    // 支持 <name>.linear.png / <name>.srgb.png 后缀，索引键去掉色彩空间标记
                    string key = StripColorSpaceSuffix(stem);
                    if (key.Length == 0) continue;

                    if (!_fileIndex.ContainsKey(key))
                        _fileIndex[key] = file;
                }

                if (_fileIndex.Count > 0)
                    _log.LogInfo($"已索引 {_fileIndex.Count} 张外部替换贴图（目录: {_resolvedDirectory}）。");
            }
            catch (Exception ex)
            {
                _log.LogWarning($"扫描外部贴图目录失败 ({_resolvedDirectory}): {ex.Message}");
            }
        }

        private string ResolveOverrideDirectory()
        {
            string configured = _settings.TextureOverrideDir.Value?.Trim();
            if (!string.IsNullOrEmpty(configured))
            {
                if (Path.IsPathRooted(configured)) return configured;
                string pluginBase = GetDefaultBaseDirectory();
                return Path.Combine(pluginBase, configured);
            }

            return Path.Combine(GetDefaultBaseDirectory(), "Demosaic", "Textures");
        }

        private static string GetDefaultBaseDirectory()
        {
            try
            {
                string dllDir = Path.GetDirectoryName(typeof(TextureOverrideController).Assembly.Location);
                if (!string.IsNullOrEmpty(dllDir)) return dllDir;
            }
            catch (Exception) { }
            return AppDomain.CurrentDomain.BaseDirectory ?? ".";
        }

        private bool TryResolveOverrideFile(string textureName, out string filePath, out bool? forcedLinear)
        {
            forcedLinear = null;
            if (!_fileIndex.TryGetValue(textureName, out filePath))
                return false;

            string stem = Path.GetFileNameWithoutExtension(filePath);
            if (stem.EndsWith(".linear", StringComparison.OrdinalIgnoreCase))
                forcedLinear = true;
            else if (stem.EndsWith(".srgb", StringComparison.OrdinalIgnoreCase))
                forcedLinear = false;

            return true;
        }

        private static string StripColorSpaceSuffix(string stem)
        {
            if (stem.EndsWith(".linear", StringComparison.OrdinalIgnoreCase))
                return stem.Substring(0, stem.Length - 7);
            if (stem.EndsWith(".srgb", StringComparison.OrdinalIgnoreCase))
                return stem.Substring(0, stem.Length - 5);
            return stem;
        }

        private static bool InferLinearSpace(Shader shader, int propId, string texName)
        {
            if (MosaicDetector.ContainsAny(texName, LinearHints))
                return true;

            if (shader != null)
            {
                try
                {
                    int idx = shader.FindPropertyIndex(texName);
                    if (idx < 0)
                    {
                        int count = shader.GetPropertyCount();
                        for (int i = 0; i < count; i++)
                        {
                            if (shader.GetPropertyNameId(i) == propId)
                            {
                                string propName = shader.GetPropertyName(i);
                                if (MosaicDetector.ContainsAny(propName, LinearHints))
                                    return true;
                                break;
                            }
                        }
                    }
                }
                catch (Exception) { }
            }

            return false;
        }

        private Texture2D GetOrLoadTexture(string filePath, bool isLinear, Texture template)
        {
            var cacheKey = new CacheKey(filePath, isLinear);
            if (_loadedTextures.TryGetValue(cacheKey, out var cached) && cached != null)
                return cached;

            try
            {
                byte[] bytes = File.ReadAllBytes(filePath);
                if (bytes == null || bytes.Length == 0) return null;

                var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, isLinear);
                tex.name = "CleanTexOverride_" + Path.GetFileNameWithoutExtension(filePath);
                tex.hideFlags = HideFlags.HideAndDontSave;

                if (!InvokeLoadImage(tex, bytes))
                {
                    UnityEngine.Object.Destroy(tex);
                    _log.LogWarning($"外部贴图解码失败: {filePath}");
                    return null;
                }

                // 继承原贴图采样设置，避免接缝或过滤模式不一致
                if (template != null)
                {
                    try
                    {
                        tex.wrapMode = template.wrapMode;
                        tex.filterMode = template.filterMode;
                        tex.anisoLevel = template.anisoLevel;
                        tex.mipMapBias = template.mipMapBias;
                    }
                    catch (Exception) { }
                }

                _loadedTextures[cacheKey] = tex;
                return tex;
            }
            catch (Exception ex)
            {
                _log.LogWarning($"加载外部贴图失败 ({filePath}): {ex.Message}");
                return null;
            }
        }

        private bool TryResolveImageConversion()
        {
            if (_imageConversionResolved)
                return _loadImageMethod != null;

            _imageConversionResolved = true;
            try
            {
                var convType =
                    Type.GetType("UnityEngine.ImageConversion, UnityEngine.ImageConversionModule")
                    ?? Type.GetType("UnityEngine.ImageConversion, UnityEngine");

                if (convType == null)
                {
                    _log.LogWarning("未找到 UnityEngine.ImageConversion 类型，外部贴图热替换不可用。");
                    return false;
                }

#if DEMOSAIC_IL2CPP
                var byteArrType = typeof(Il2CppStructArray<byte>);
#else
                var byteArrType = typeof(byte[]);
#endif
                _loadImageMethod = convType.GetMethod("LoadImage", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(Texture2D), byteArrType, typeof(bool) }, null);
                if (_loadImageMethod != null)
                {
                    _loadImageHasMarkNonReadable = true;
                    return true;
                }

                _loadImageMethod = convType.GetMethod("LoadImage", BindingFlags.Public | BindingFlags.Static,
                    null, new[] { typeof(Texture2D), byteArrType }, null);
                _loadImageHasMarkNonReadable = false;
                return _loadImageMethod != null;
            }
            catch (Exception ex)
            {
                _log.LogWarning($"解析 ImageConversion.LoadImage 失败: {ex.Message}");
                return false;
            }
        }

        private bool InvokeLoadImage(Texture2D tex, byte[] bytes)
        {
            if (_loadImageMethod == null) return false;
#if DEMOSAIC_IL2CPP
            object dataArg = new Il2CppStructArray<byte>(bytes);
#else
            object dataArg = bytes;
#endif
            object[] args = _loadImageHasMarkNonReadable
                ? new object[] { tex, dataArg, true }
                : new object[] { tex, dataArg };

            var ret = _loadImageMethod.Invoke(null, args);
            return ret is bool ok && ok;
        }

        private void DestroyCachedTextures()
        {
            foreach (var kvp in _loadedTextures)
            {
                if (kvp.Value != null)
                {
                    try { UnityEngine.Object.Destroy(kvp.Value); }
                    catch (Exception) { }
                }
            }
            _loadedTextures.Clear();

            foreach (var kvp in _smoothedTextures)
            {
                if (kvp.Value != null)
                {
                    try { UnityEngine.Object.Destroy(kvp.Value); }
                    catch (Exception) { }
                }
            }
            _smoothedTextures.Clear();
        }

        private static long MakeSnapshotKey(int matId, int propId)
        {
            return ((long)matId << 32) | (uint)propId;
        }

        /// <summary>向诊断报告输出外部贴图热替换与 GPU 自动柔化的当前状态。</summary>
        public void AppendDiagnostics(StringBuilder buffer)
        {
            buffer.Append("\n[Demosaic Texture] 外部贴图热替换与 GPU 柔化状态：\n");
            buffer.Append("   - 外部替换目录: ").Append(_resolvedDirectory ?? "(未初始化)")
                  .Append(" | 磁盘贴图数: ").Append(_fileIndex.Count)
                  .Append(" | 已解码缓存: ").Append(_loadedTextures.Count).Append('\n');
            buffer.Append("   - GPU 柔化: ").Append(_settings.EnableBakedTextureSmooth.Value ? "启用" : "禁用")
                  .Append(" | 网格: ").Append(_settings.BakedTextureSmoothGridSize.Value)
                  .Append(" | 关键词: [").Append(string.Join(", ", _settings.BakedTextureSmoothKeywordArray)).Append(']')
                  .Append(" | 已生成柔化贴图: ").Append(_smoothedTextures.Count).Append('\n');

            int activeSlots = 0;
            int printed = 0;
            foreach (var kvp in _snapshots)
            {
                var snap = kvp.Value;
                if (!snap.MaterialRef.TryGetTarget(out var mat) || mat == null) continue;
                activeSlots++;
                if (printed >= 30) continue;

                snap.OriginalTextureRef.TryGetTarget(out var orig);
                string origName = orig != null ? orig.name : "<已释放>";
                string appliedName = snap.AppliedTexture != null ? snap.AppliedTexture.name : "<已释放>";
                buffer.Append("   - mat='").Append(mat.name)
                      .Append("' orig='").Append(origName)
                      .Append("' -> '").Append(appliedName).Append("'\n");
                printed++;
            }

            if (activeSlots > printed)
                buffer.Append("   - ... 其余 ").Append(activeSlots - printed).Append(" 个贴图槽已省略\n");
            else if (activeSlots == 0)
                buffer.Append("   - 当前场景尚未发生贴图替换或柔化\n");
        }
    }
}
