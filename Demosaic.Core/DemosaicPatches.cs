using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DemosaicPlugin
{
    /// <summary>
    /// Harmony 补丁入口。SetActive 用特性声明（由 PatchAll 统一应用），
    /// 其余需要遍历重载的方法在引擎里手动安装。
    /// </summary>
    internal static class DemosaicPatches
    {
        public static void InstantiatePostfix(Object __result)
        {
            var engine = DemosaicEngine.Instance;
            if (engine == null || __result == null || !engine.IsRealtimeObjectHookEnabled) return;

            try
            {
                var go = RuntimeInterop.AsGameObject(__result);
                if (go == null)
                {
                    var component = RuntimeInterop.AsComponent(__result);
                    if (component != null) go = component.gameObject;
                }

                if (go != null) engine.ProcessGameObject(go);
            }
            catch (System.Exception ex)
            {
                DemosaicEngine.Instance?.Log?.LogError($"处理实例化对象错误: {ex}");
            }
        }

        public static void MaterialSetterPostfix(Renderer __instance)
        {
            DemosaicEngine.Instance?.OnMaterialAssigned(__instance);
        }

        /// <summary>条件性 Prefix：插件启用时返回 false 拦截原方法，插件禁用或卸载时放行。</summary>
        public static bool GenericDisablePrefix()
        {
            var engine = DemosaicEngine.Instance;
            return engine == null || !engine.IsPluginEnabled;
        }

        /// <summary>
        /// 静态马赛克系统的整段跳过（如 URP 的每相机回调 OnBeginCamera）。
        /// 仅在插件与静态马赛克关闭开关均启用时拦截，配置热关闭时自动放行。
        /// </summary>
        public static bool StaticSystemSkipPrefix()
        {
            var engine = DemosaicEngine.Instance;
            return engine == null || !engine.IsStaticMosaicOffEnabled;
        }
    }

    [HarmonyPatch(typeof(GameObject), nameof(GameObject.SetActive))]
    internal static class GameObjectSetActivePatch
    {
        public static void Postfix(GameObject __instance, bool value)
        {
            if (!value) return;
            var engine = DemosaicEngine.Instance;
            if (engine == null || !engine.IsRealtimeObjectHookEnabled) return;

            try
            {
                engine.ProcessGameObject(__instance);
            }
            catch (System.Exception ex)
            {
                DemosaicEngine.Instance?.Log?.LogError($"处理 GameObject '{__instance.name}' 时出错: {ex}");
            }
        }
    }
}
