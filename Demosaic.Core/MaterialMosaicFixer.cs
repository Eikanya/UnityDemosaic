using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using BepInEx.Logging;
using UnityEngine;

namespace DemosaicPlugin
{
    /// <summary>
    /// 材质马赛克原地修复器：归零马赛克数值属性、关闭局部/全局 Shader Keyword、
    /// 禁用独立马赛克 Pass 以及 LightID (LIDPatched) 顶点变形分支。
    /// </summary>
    internal sealed class MaterialMosaicFixer
    {
        internal struct ShaderPropEntry
        {
            public string Name;
            public int NameId;
            public UnityEngine.Rendering.ShaderPropertyType Type;
            /// <summary><c>[Toggle(XXX)]</c> 里的关键字名；空表示不是 Toggle 属性。</summary>
            public string ToggleKeyword;
        }

        private sealed class ShaderMosaicPlan
        {
            public ShaderPropEntry[] MosaicProps;
            public string[] MosaicPassNames;
        }

        private struct MaterialFixEntry
        {
            public Renderer Renderer;
            public int RendererId;
        }

        private const int ShaderPropCacheLimit = 1024;
        private const int KeywordGuessCacheLimit = 2048;

        private static readonly string[] ExtraMosaicPassTags = { "", "Always", "SRPDefaultUnlit" };
        private static readonly int LidBakePropId = Shader.PropertyToID("_LID_Bake");
        private static readonly int LidBakedLengthPropId = Shader.PropertyToID("_LID_BakedLength");
        private static readonly int LidLengthPropId = Shader.PropertyToID("_LID_Length");
        private static readonly int LidBlendshapeCountPropId = Shader.PropertyToID("_LID_BlendshapeCount");
        private static readonly int LidEnabledPropId = Shader.PropertyToID("_LID_Enabled");
        private static Texture2D _zeroLidBakeTex;

        private readonly DemosaicSettings _settings;
        private readonly ManualLogSource _log;
        private readonly MosaicDetector _detector;
        private readonly Stopwatch _budgetWatch = new Stopwatch();
        private readonly MaterialPropertyBlock _mpbBuffer = new MaterialPropertyBlock();

        private readonly List<MaterialFixEntry> _targets = new List<MaterialFixEntry>();
        private readonly HashSet<int> _targetIds = new HashSet<int>();
        private readonly HashSet<int> _visitedMats = new HashSet<int>();
        private readonly Dictionary<int, ShaderPropEntry[]> _shaderPropCache = new Dictionary<int, ShaderPropEntry[]>();
        private readonly Dictionary<int, ShaderMosaicPlan> _shaderMosaicPlanCache = new Dictionary<int, ShaderMosaicPlan>();
        private readonly Dictionary<string, string[]> _keywordGuessCache = new Dictionary<string, string[]>();

        public MaterialMosaicFixer(DemosaicSettings settings, ManualLogSource log, MosaicDetector detector)
        {
            _settings = settings;
            _log = log;
            _detector = detector;
        }

        public bool IsTracked(int rendererId) => _targetIds.Contains(rendererId);

        public int TrackedCount => _targets.Count;

        public void AppendDiagnostics(StringBuilder buffer)
        {
            buffer.Append("\n[Demosaic MaterialFix] 已接管的原地材质修复目标：").Append(_targets.Count).Append(" 个\n");
            int printed = 0;
            for (int i = 0; i < _targets.Count && printed < 30; i++)
            {
                var renderer = _targets[i].Renderer;
                if (renderer == null) continue;
                var go = renderer.gameObject;
                buffer.Append("   - GO='").Append(go != null ? go.name : "?")
                      .Append("' renderer='").Append(renderer.name).Append("'\n");
                printed++;
            }
            if (_targets.Count > printed)
                buffer.Append("   - ... 其余 ").Append(_targets.Count - printed).Append(" 个已省略\n");
        }

        public void ResetTargets()
        {
            _targets.Clear();
            _targetIds.Clear();
        }

        public void ResetCaches()
        {
            _shaderPropCache.Clear();
            _shaderMosaicPlanCache.Clear();
            _keywordGuessCache.Clear();
        }

        public void TrimCachesIfOversized()
        {
            if (_shaderPropCache.Count > ShaderPropCacheLimit)
                _shaderPropCache.Clear();
            if (_shaderMosaicPlanCache.Count > ShaderPropCacheLimit)
                _shaderMosaicPlanCache.Clear();
            if (_keywordGuessCache.Count > KeywordGuessCacheLimit)
                _keywordGuessCache.Clear();
        }

        public ShaderPropEntry[] GetShaderProps(Shader shader)
        {
            int id = shader.GetInstanceID();
            if (_shaderPropCache.TryGetValue(id, out var cached)) return cached;

            ShaderPropEntry[] entries;
            try
            {
                int count = shader.GetPropertyCount();
                entries = new ShaderPropEntry[count];
                for (int i = 0; i < count; i++)
                {
                    string propertyName = shader.GetPropertyName(i);
                    entries[i] = new ShaderPropEntry
                    {
                        Name = propertyName,
                        NameId = Shader.PropertyToID(propertyName),
                        Type = shader.GetPropertyType(i),
                        ToggleKeyword = GetToggleKeyword(shader, i)
                    };
                }
            }
            catch (Exception)
            {
                entries = Array.Empty<ShaderPropEntry>();
            }

            _shaderPropCache[id] = entries;
            return entries;
        }

        public void TrackTarget(Renderer renderer)
        {
            if (renderer == null) return;

            int id = renderer.GetInstanceID();
            if (_targetIds.Contains(id)) return;

            var materials = RuntimeInterop.GetSharedMaterials(renderer);
            if (materials == null) return;

            for (int i = 0; i < materials.Length; i++)
            {
                var material = materials[i];
                if (material == null) continue;

                var shader = material.shader;
                if (shader == null || !ShaderInScope(shader)) continue;

                var plan = GetShaderMosaicPlan(material, shader);
                if (plan.MosaicProps.Length == 0 && plan.MosaicPassNames.Length == 0 && !material.HasProperty(LidBakePropId))
                    continue;

                if (_targetIds.Add(id))
                    _targets.Add(new MaterialFixEntry { Renderer = renderer, RendererId = id });
                return;
            }
        }

        /// <summary>对单个刚激活的 Renderer 立即执行材质属性与 MPB 归零，供热路径调用。</summary>
        public void FixSingle(Renderer renderer)
        {
            if (!_settings.EnableMaterialMosaicOff.Value || renderer == null) return;

            var materials = RuntimeInterop.GetSharedMaterials(renderer);
            if (materials == null) return;

            for (int m = 0; m < materials.Length; m++)
            {
                var material = materials[m];
                if (material == null) continue;
                if (ZeroMaterialMosaicProperties(material, out _))
                    _detector.InvalidateMaterial(material);
            }

            ZeroRendererPropertyBlock(renderer, materials, out _);
        }

        /// <summary>按时间预算批量压回名单上所有材质与 MPB 的马赛克属性（材质按实例去重）。</summary>
        public void ApplyBatch()
        {
            if (!_settings.EnableMaterialMosaicOff.Value) return;
            if (_targets.Count == 0) return;

            double budgetMs = Mathf.Max(0.5f, _settings.ScanTimeBudgetMs.Value);
            _budgetWatch.Restart();
            _visitedMats.Clear();

            int fixedCount = 0;
            int mpbFixedCount = 0;
            int checkedCount = 0;
            string sample = null;

            for (int i = _targets.Count - 1; i >= 0; i--)
            {
                var entry = _targets[i];
                var renderer = entry.Renderer;
                if (renderer == null)
                {
                    _targetIds.Remove(entry.RendererId);
                    _targets.RemoveAt(i);
                    continue;
                }

                var materials = RuntimeInterop.GetSharedMaterials(renderer);
                if (materials != null)
                {
                    for (int m = 0; m < materials.Length; m++)
                    {
                        var material = materials[m];
                        if (material == null) continue;
                        if (!_visitedMats.Add(material.GetInstanceID())) continue;
                        if (!ZeroMaterialMosaicProperties(material, out var detail)) continue;

                        _detector.InvalidateMaterial(material);
                        fixedCount++;
                        if (sample == null)
                        {
                            var go = renderer.gameObject;
                            sample = string.Concat(go != null ? go.name : "?", "/", material.name, " [", detail, "]");
                        }
                    }

                    if (ZeroRendererPropertyBlock(renderer, materials, out var mpbDetail))
                    {
                        mpbFixedCount++;
                        if (sample == null)
                        {
                            var go = renderer.gameObject;
                            sample = string.Concat(go != null ? go.name : "?", "/MPB [", mpbDetail, "]");
                        }
                    }
                }

                checkedCount++;
                if ((checkedCount & 31) == 0 && _budgetWatch.Elapsed.TotalMilliseconds >= budgetMs)
                    break;
            }

            _budgetWatch.Stop();

            if (fixedCount > 0 || mpbFixedCount > 0)
                _log.LogInfo($"已归零马赛克属性: {fixedCount} 个材质, {mpbFixedCount} 个 MPB | 例: {sample}");
        }

        /// <summary>
        /// 压回 Renderer 上 MaterialPropertyBlock 里的马赛克覆盖值（MPB 优先级高于 Material，
        /// 仅改材质无法覆盖每帧写入 MPB 的马赛克参数）。
        /// </summary>
        private bool ZeroRendererPropertyBlock(Renderer renderer, Material[] materials, out string detail)
        {
            detail = null;
            if (renderer == null || materials == null || materials.Length == 0) return false;

            try
            {
                _mpbBuffer.Clear();
                renderer.GetPropertyBlock(_mpbBuffer);
                if (_mpbBuffer.isEmpty) return false;

                float targetAlpha = _settings.MosaicSwitchColorAlpha.Value;
                StringBuilder changed = null;
                bool modified = false;

                for (int m = 0; m < materials.Length; m++)
                {
                    var material = materials[m];
                    if (material == null) continue;
                    var shader = material.shader;
                    if (shader == null || !ShaderInScope(shader)) continue;

                    var plan = GetShaderMosaicPlan(material, shader);
                    var props = plan.MosaicProps;
                    for (int i = 0; i < props.Length; i++)
                    {
                        var entry = props[i];
                        if (entry.Type == UnityEngine.Rendering.ShaderPropertyType.Float ||
                            entry.Type == UnityEngine.Rendering.ShaderPropertyType.Range)
                        {
                            float cur = _mpbBuffer.GetFloat(entry.NameId);
                            if (cur != 0f)
                            {
                                _mpbBuffer.SetFloat(entry.NameId, 0f);
                                modified = true;
                                AppendMaterialChange(ref changed, entry.Name, cur.ToString(), "0");
                            }
                        }
                        else if (entry.Type == UnityEngine.Rendering.ShaderPropertyType.Int)
                        {
                            int cur = _mpbBuffer.GetInt(entry.NameId);
                            if (cur != 0)
                            {
                                _mpbBuffer.SetInt(entry.NameId, 0);
                                modified = true;
                                AppendMaterialChange(ref changed, entry.Name, cur.ToString(), "0");
                            }
                        }
                        else if (entry.Type == UnityEngine.Rendering.ShaderPropertyType.Color)
                        {
                            var color = _mpbBuffer.GetColor(entry.NameId);
                            if (!Mathf.Approximately(color.a, targetAlpha) &&
                                (color.r != 0f || color.g != 0f || color.b != 0f || color.a != 0f))
                            {
                                float before = color.a;
                                color.a = targetAlpha;
                                _mpbBuffer.SetColor(entry.NameId, color);
                                modified = true;
                                AppendMaterialChange(ref changed, entry.Name, string.Concat("a=", before), string.Concat("a=", targetAlpha));
                            }
                        }
                    }

                    // LightID 接触变形通过 MPB 写入 _LID_Enabled / _LID_BakedLength
                    if (material.HasProperty(LidBakePropId))
                    {
                        if (_mpbBuffer.GetFloat(LidEnabledPropId) != 0f)
                        {
                            _mpbBuffer.SetFloat(LidEnabledPropId, 0f);
                            modified = true;
                            AppendMaterialChange(ref changed, "_LID_Enabled", "!=0", "0");
                        }
                        if (_mpbBuffer.GetFloat(LidBakedLengthPropId) != 0f)
                        {
                            _mpbBuffer.SetFloat(LidBakedLengthPropId, 0f);
                            modified = true;
                            AppendMaterialChange(ref changed, "_LID_BakedLength", "!=0", "0");
                        }
                    }
                }

                if (!modified) return false;
                renderer.SetPropertyBlock(_mpbBuffer);
                detail = changed != null ? changed.ToString().TrimEnd() : "MPB";
                return true;
            }
            catch (Exception ex)
            {
                _log.LogDebug($"压回 MPB 马赛克属性失败 ({renderer.name}): {ex.Message}");
                return false;
            }
        }

        private ShaderMosaicPlan GetShaderMosaicPlan(Material material, Shader shader)
        {
            int shaderId = shader.GetInstanceID();
            if (_shaderMosaicPlanCache.TryGetValue(shaderId, out var cached))
                return cached;

            var keywords = _settings.MosaicMaterialPropertyArray;
            ShaderPropEntry[] mosaicProps = Array.Empty<ShaderPropEntry>();
            string[] mosaicPasses = Array.Empty<string>();

            if (keywords != null && keywords.Length > 0)
            {
                var allProps = GetShaderProps(shader);
                List<ShaderPropEntry> matchedProps = null;
                for (int i = 0; i < allProps.Length; i++)
                {
                    if (!MosaicDetector.ContainsAny(allProps[i].Name, keywords)) continue;
                    matchedProps = matchedProps ?? new List<ShaderPropEntry>(4);
                    matchedProps.Add(allProps[i]);
                }
                if (matchedProps != null)
                    mosaicProps = matchedProps.ToArray();

                try
                {
                    int passCount = material.passCount;
                    if (passCount > 1)
                    {
                        List<string> matchedPasses = null;
                        for (int p = 0; p < passCount; p++)
                        {
                            string passName = material.GetPassName(p);
                            if (!string.IsNullOrEmpty(passName) && MosaicDetector.ContainsAny(passName, keywords))
                            {
                                matchedPasses = matchedPasses ?? new List<string>(2);
                                if (!matchedPasses.Contains(passName))
                                    matchedPasses.Add(passName);
                            }
                        }
                        if (matchedPasses != null)
                            mosaicPasses = matchedPasses.ToArray();
                    }
                }
                catch (Exception) { }
            }

            var plan = new ShaderMosaicPlan
            {
                MosaicProps = mosaicProps,
                MosaicPassNames = mosaicPasses
            };
            _shaderMosaicPlanCache[shaderId] = plan;
            return plan;
        }

        private bool ShaderInScope(Shader shader)
        {
            var keywords = _settings.MosaicMaterialShaderArray;
            if (keywords == null || keywords.Length == 0) return true;
            return MosaicDetector.ContainsAny(shader.name, keywords);
        }

        private static string GetToggleKeyword(Shader shader, int index)
        {
            try
            {
                var attributes = shader.GetPropertyAttributes(index);
                if (attributes == null) return null;

                for (int i = 0; i < attributes.Length; i++)
                {
                    string text = attributes[i];
                    if (string.IsNullOrEmpty(text)) continue;
                    if (text.IndexOf("Toggle", StringComparison.OrdinalIgnoreCase) != 0) continue;

                    int open = text.IndexOf('(');
                    int close = text.IndexOf(')', open + 1);
                    if (open < 0 || close <= open + 1) continue;
                    return text.Substring(open + 1, close - open - 1).Trim();
                }
            }
            catch (Exception) { }
            return null;
        }

        private bool TryDisableKeyword(Material material, string keyword)
        {
            if (string.IsNullOrEmpty(keyword)) return false;

            bool disabled = false;
            try
            {
                if (material.IsKeywordEnabled(keyword))
                {
                    material.DisableKeyword(keyword);
                    disabled = true;
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"关闭材质关键字 {keyword} 失败: {ex.Message}");
            }

            try
            {
                if (Shader.IsKeywordEnabled(keyword))
                {
                    Shader.DisableKeyword(keyword);
                    disabled = true;
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"关闭全局关键字 {keyword} 失败: {ex.Message}");
            }

            return disabled;
        }

        private static void AppendMaterialChange(ref StringBuilder changed, string name, string before, string after)
        {
            changed = changed ?? new StringBuilder(64);
            changed.Append(name).Append(' ').Append(before).Append('→').Append(after).Append(' ');
        }

        private bool ZeroMaterialMosaicProperties(Material material, out string detail)
        {
            detail = null;

            var shader = material.shader;
            if (shader == null || !ShaderInScope(shader)) return false;

            var plan = GetShaderMosaicPlan(material, shader);
            float targetAlpha = _settings.MosaicSwitchColorAlpha.Value;
            var props = plan.MosaicProps;
            StringBuilder changed = null;

            for (int i = 0; i < props.Length; i++)
            {
                var entry = props[i];
                try
                {
                    if (entry.Type == UnityEngine.Rendering.ShaderPropertyType.Float ||
                        entry.Type == UnityEngine.Rendering.ShaderPropertyType.Range)
                    {
                        float current = material.GetFloat(entry.NameId);
                        if (current != 0f)
                        {
                            material.SetFloat(entry.NameId, 0f);
                            AppendMaterialChange(ref changed, entry.Name, current.ToString(), "0");
                        }
                    }
                    else if (entry.Type == UnityEngine.Rendering.ShaderPropertyType.Int)
                    {
                        int current = material.GetInt(entry.NameId);
                        if (current != 0)
                        {
                            material.SetInt(entry.NameId, 0);
                            AppendMaterialChange(ref changed, entry.Name, current.ToString(), "0");
                        }
                    }
                    else if (entry.Type == UnityEngine.Rendering.ShaderPropertyType.Color)
                    {
                        var color = material.GetColor(entry.NameId);
                        if (!Mathf.Approximately(color.a, targetAlpha))
                        {
                            float before = color.a;
                            color.a = targetAlpha;
                            material.SetColor(entry.NameId, color);
                            AppendMaterialChange(ref changed, entry.Name, string.Concat("a=", before), string.Concat("a=", targetAlpha));
                        }
                    }

                    if (_settings.EnableMosaicKeywordOff.Value)
                    {
                        if (entry.ToggleKeyword != null)
                        {
                            if (TryDisableKeyword(material, entry.ToggleKeyword))
                                AppendMaterialChange(ref changed, entry.ToggleKeyword, "关键字=开", "关");
                        }
                        else
                        {
                            var guessed = GuessKeywords(entry.Name);
                            for (int g = 0; g < guessed.Length; g++)
                            {
                                if (!TryDisableKeyword(material, guessed[g])) continue;
                                AppendMaterialChange(ref changed, guessed[g], "关键字=开", "关");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"材质属性归零失败 {material.name}.{entry.Name}: {ex.Message}");
                }
            }

            if (TryDisableMosaicShaderPasses(material, plan.MosaicPassNames, out var passDetail))
            {
                changed = changed ?? new StringBuilder(64);
                changed.Append(passDetail).Append(' ');
            }

            if (changed == null) return false;
            detail = changed.ToString().TrimEnd();
            return true;
        }

        public static void ReleaseStaticResources()
        {
            if (_zeroLidBakeTex != null)
            {
                try { UnityEngine.Object.Destroy(_zeroLidBakeTex); }
                catch (Exception) { }
                _zeroLidBakeTex = null;
            }
        }

        private static Texture2D GetOrCreateZeroBakeTex()
        {
            if (_zeroLidBakeTex != null) return _zeroLidBakeTex;

            var tex = new Texture2D(4, 4, TextureFormat.RGBA32, false, true);
            tex.name = "CleanTex_ZeroLIDBake";
            tex.hideFlags = HideFlags.HideAndDontSave;
            tex.filterMode = FilterMode.Point;
            var colors = new Color32[16];
            tex.SetPixels32(colors);
            tex.Apply(false, true);
            _zeroLidBakeTex = tex;
            return tex;
        }

        private bool TryDisableMosaicShaderPasses(Material material, string[] mosaicPassNames, out string info)
        {
            info = null;
            if (material == null) return false;

            try
            {
                bool hasNamedMosaicPass = mosaicPassNames != null && mosaicPassNames.Length > 0;
                bool isLidMaterial = material.HasProperty(LidBakePropId);
                if (!hasNamedMosaicPass && !isLidMaterial) return false;

                List<string> disabledPasses = null;

                if (hasNamedMosaicPass)
                {
                    for (int p = 0; p < mosaicPassNames.Length; p++)
                    {
                        string passName = mosaicPassNames[p];
                        if (material.GetShaderPassEnabled(passName))
                        {
                            material.SetShaderPassEnabled(passName, false);
                            disabledPasses = disabledPasses ?? new List<string>(8);
                            disabledPasses.Add(passName);
                        }
                    }
                }

                for (int i = 0; i < ExtraMosaicPassTags.Length; i++)
                {
                    string tag = ExtraMosaicPassTags[i];
                    if (material.GetShaderPassEnabled(tag))
                    {
                        material.SetShaderPassEnabled(tag, false);
                        disabledPasses = disabledPasses ?? new List<string>(8);
                        disabledPasses.Add(tag.Length == 0 ? "\"\"" : tag);
                    }
                }

                if (isLidMaterial)
                {
                    var zeroTex = GetOrCreateZeroBakeTex();
                    var curTex = material.GetTexture(LidBakePropId);
                    float bakedLen = material.HasProperty(LidBakedLengthPropId) ? material.GetFloat(LidBakedLengthPropId) : 0f;
                    if (curTex != zeroTex || bakedLen != 0f)
                    {
                        material.SetTexture(LidBakePropId, zeroTex);
                        if (material.HasProperty(LidBakedLengthPropId))
                            material.SetFloat(LidBakedLengthPropId, 0f);
                        if (material.HasProperty(LidLengthPropId))
                            material.SetFloat(LidLengthPropId, 0f);
                        if (material.HasProperty(LidBlendshapeCountPropId))
                            material.SetFloat(LidBlendshapeCountPropId, 0f);
                        if (material.HasProperty(LidEnabledPropId))
                            material.SetFloat(LidEnabledPropId, 0f);
                        disabledPasses = disabledPasses ?? new List<string>(8);
                        disabledPasses.Add("_LID_BakedLength→0,_LID_Bake→Zero");
                    }
                }

                if (disabledPasses == null || disabledPasses.Count == 0) return false;
                info = "PassOff:" + string.Join(",", disabledPasses);
                return true;
            }
            catch (Exception ex)
            {
                _log.LogDebug($"关闭材质马赛克 Pass 失败 {material.name}: {ex.Message}");
                return false;
            }
        }

        private string[] GuessKeywords(string propertyName)
        {
            if (string.IsNullOrEmpty(propertyName)) return Array.Empty<string>();
            if (_keywordGuessCache.TryGetValue(propertyName, out var cached)) return cached;

            string trimmed = propertyName.StartsWith("_", StringComparison.Ordinal)
                ? propertyName.Substring(1)
                : propertyName;
            string upper = trimmed.ToUpperInvariant();

            var result = new[]
            {
                "_" + upper + "_ON",
                upper + "_ON",
                "LID_MOSAIC",
                "_LID_MOSAIC",
                "_LID_MOSAIC_ON",
                "LID_MOSAIC_ON",
                "_LID_MOSAICENABLED_ON",
                "LID_MOSAICENABLED_ON",
                "_MOSAIC_ON",
                "MOSAIC_ON"
            };

            _keywordGuessCache[propertyName] = result;
            return result;
        }
    }
}
