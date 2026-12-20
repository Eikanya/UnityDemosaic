using System;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Rendering;

namespace DemosaicPlugin
{
    /// <summary>
    /// 透明材质工厂。
    /// 关键约束：材质全程唯一且永不主动销毁 —— 一旦销毁，已经替换到 Renderer 上的材质槽
    /// 就会指向已销毁对象（表现为紫块/黑块）。仅当运行时检测到被回收时才原地重建。
    /// </summary>
    internal sealed class TransparentMaterialProvider
    {
        private static readonly string[] UrpCandidates =
        {
            "Universal Render Pipeline/Unlit",
            "Universal Render Pipeline/Lit",
            "Sprites/Default",
            "Unlit/Transparent",
            "Standard"
        };

        private static readonly string[] HdrpCandidates =
        {
            "HDRP/Unlit",
            "HD Render Pipeline/Unlit",
            "HDRP/Lit",
            "HD Render Pipeline/Lit",
            "Sprites/Default",
            "Unlit/Transparent"
        };

        private static readonly string[] FallbackCandidates =
        {
            "Universal Render Pipeline/Unlit",
            "Universal Render Pipeline/Lit",
            "HDRP/Unlit",
            "HD Render Pipeline/Unlit",
            "HDRP/Lit",
            "HD Render Pipeline/Lit",
            "Unlit/Transparent",
            "Sprites/Default",
            "Standard",
            "Standard (Specular setup)"
        };

        private readonly ManualLogSource _log;
        private Shader _shader;
        private Material _material;

        public TransparentMaterialProvider(ManualLogSource log)
        {
            _log = log;
        }

        public bool TryCreate()
        {
            if (_shader == null)
            {
                var candidates = SelectCandidatesByPipeline();
                for (int i = 0; i < candidates.Length; i++)
                {
                    _shader = Shader.Find(candidates[i]);
                    if (_shader != null) break;
                }
            }

            if (_shader == null)
            {
                _log?.LogError("找不到任何可用着色器，Transparent / Smart 模式将降级为 Disable。");
                return false;
            }

            _material = Build(_shader);
            _log?.LogInfo($"透明材质创建成功，使用着色器: {_shader.name}");
            return true;
        }

        private static string[] SelectCandidatesByPipeline()
        {
            try
            {
                var rp = GraphicsSettings.currentRenderPipeline;
                if (rp != null)
                {
#if DEMOSAIC_IL2CPP
                    string rpName = rp.GetIl2CppType()?.FullName ?? rp.name ?? string.Empty;
#else
                    string rpName = rp.GetType().FullName ?? rp.name ?? string.Empty;
#endif
                    if (rpName.IndexOf("Universal", StringComparison.OrdinalIgnoreCase) >= 0)
                        return UrpCandidates;
                    if (rpName.IndexOf("HDRenderPipeline", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        rpName.IndexOf("HighDefinition", StringComparison.OrdinalIgnoreCase) >= 0)
                        return HdrpCandidates;
                }
            }
            catch
            {
                // 早期启动阶段 GraphicsSettings 可能不可用，回退到通用候选表
            }
            return FallbackCandidates;
        }

        /// <summary>获取当前材质；若已被 Unity 回收则原地重建。</summary>
        public Material Get()
        {
            if (_material == null && _shader != null)
            {
                _material = Build(_shader);
                _log?.LogWarning("透明材质被回收，已自动重建（已替换的材质槽会重新指向新材质）。");
            }
            return _material;
        }

        private static Material Build(Shader shader)
        {
            var mat = new Material(shader);
            // 防止 Unity GC 回收材质资源
            mat.hideFlags = HideFlags.HideAndDontSave;

            ApplyTransparentSettings(mat, shader);
            return mat;
        }

        /// <summary>按 shader 分支写入透明设置，并关闭阴影/深度写入以避免幽灵轮廓。</summary>
        private static void ApplyTransparentSettings(Material mat, Shader shader)
        {
            string shaderName = shader.name ?? string.Empty;
            bool isUrp = shaderName.IndexOf("Universal Render Pipeline", StringComparison.OrdinalIgnoreCase) >= 0;
            bool isHdrp = shaderName.IndexOf("HDRP", StringComparison.OrdinalIgnoreCase) >= 0 ||
                          shaderName.IndexOf("HD Render Pipeline", StringComparison.OrdinalIgnoreCase) >= 0;

            if (isUrp)
            {
                mat.SetFloat("_Surface", 1f);
                mat.SetFloat("_Blend", 0f);
                mat.SetFloat("_AlphaClip", 0f);
                mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                mat.SetInt("_ZWrite", 0);
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.DisableKeyword("_ALPHATEST_ON");
                mat.EnableKeyword("_SPECULARHIGHLIGHTS_OFF");
                mat.EnableKeyword("_ENVIRONMENTREFLECTIONS_OFF");
                mat.SetOverrideTag("RenderType", "Transparent");
                mat.SetColor("_BaseColor", Color.clear);
                DisableNonColorPasses(mat);
            }
            else if (isHdrp)
            {
                mat.SetFloat("_SurfaceType", 1f);
                mat.SetFloat("_BlendMode", 0f);
                mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                mat.SetInt("_ZWrite", 0);
                mat.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                mat.SetOverrideTag("RenderType", "Transparent");
                mat.SetColor("_BaseColor", Color.clear);
                DisableNonColorPasses(mat);
            }
            else if (shaderName == "Sprites/Default")
            {
                mat.color = Color.clear;
            }
            else if (shaderName.IndexOf("Unlit", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                mat.SetInt("_ZWrite", 0);
                mat.color = Color.clear;
            }
            else
            {
                // Standard / Standard (Specular setup)
                mat.SetFloat("_Mode", 3f);
                mat.SetInt("_SrcBlend", (int)BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)BlendMode.OneMinusSrcAlpha);
                mat.SetInt("_ZWrite", 0);
                mat.DisableKeyword("_ALPHATEST_ON");
                mat.EnableKeyword("_ALPHABLEND_ON");
                mat.DisableKeyword("_ALPHAPREMULTIPLY_ON");
                mat.SetOverrideTag("RenderType", "Transparent");
                mat.color = Color.clear;
                DisableNonColorPasses(mat);
            }

            mat.renderQueue = 3000;
        }

        private static void DisableNonColorPasses(Material mat)
        {
            try
            {
                mat.SetShaderPassEnabled("ShadowCaster", false);
                mat.SetShaderPassEnabled("DepthOnly", false);
                mat.SetShaderPassEnabled("DepthNormals", false);
                mat.SetShaderPassEnabled("DepthNormalsOnly", false);
            }
            catch
            {
                // 某些老版本 Unity 或精简 Shader 不支持 SetShaderPassEnabled
            }
        }
    }
}
