using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace DemosaicPlugin
{
    /// <summary>
    /// 静态马赛克系统控制器（如 URP 全屏 RenderGraph Pass 型：RosyutsuH.GenitalMosaic、InWatch.Rendering.GenitalMosaic）。
    /// 支持配置显式类型名与「静态类 + URP 回调签名」通用自动发现。
    /// </summary>
    internal sealed class StaticMosaicController
    {
        private sealed class StaticSystemState
        {
            public Type Type;
            public PropertyInfo[] SwitchProperties;
            public FieldInfo[] SwitchFields;
            public MethodInfo[] BlockedMethods;
            public bool AutoDiscovered;
            public MethodInfo[] AutoBlockedMethods;
            public bool HooksTried;
            public bool SwitchLogged;
            public bool FlipLogged;
        }

        private readonly DemosaicSettings _settings;
        private readonly ManualLogSource _log;

        private readonly List<StaticSystemState> _states = new List<StaticSystemState>();
        private readonly HashSet<MethodInfo> _patchedMethods = new HashSet<MethodInfo>();
        private Harmony _harmony;
        private bool _resolved;
        private int _attempts;
        private bool _warned;
        private float _retryAt;

        public StaticMosaicController(DemosaicSettings settings, ManualLogSource log)
        {
            _settings = settings;
            _log = log;
        }

        public void AttachHarmony(Harmony harmony)
        {
            _harmony = harmony;
        }

        public void OnAssemblyLoaded()
        {
            if (_resolved && _states.Count == 0)
            {
                _resolved = false;
                _attempts = 0;
                _retryAt = 0f;
            }
        }

        public void Dispose()
        {
            _harmony = null;
            ResetCache();
        }

        public void ResetCache()
        {
            if (_harmony != null && _patchedMethods.Count > 0)
            {
                foreach (var method in _patchedMethods)
                {
                    try { _harmony.Unpatch(method, HarmonyPatchType.Prefix, _harmony.Id); }
                    catch (Exception) { }
                }
            }
            _patchedMethods.Clear();
            _states.Clear();
            _resolved = false;
            _attempts = 0;
            _warned = false;
            _retryAt = 0f;
        }

        public bool NeedsRecheck()
        {
            if (!_resolved) return true;
            for (int i = 0; i < _states.Count; i++)
            {
                var state = _states[i];
                if (!state.HooksTried) return true;
                if (state.SwitchProperties.Length > 0 || state.SwitchFields.Length > 0) return true;
            }
            return false;
        }

        public bool ResolveTypes()
        {
            if (_resolved) return _states.Count > 0;
            if (Time.unscaledTime < _retryAt) return false;

            var typeNames = _settings.StaticMosaicTypeNameArray;
            var memberNames = _settings.StaticMosaicSwitchMemberArray;
            bool autoDiscover = _settings.EnableStaticMosaicAutoDiscover.Value &&
                                _settings.StaticMosaicAutoTypePatternArray.Length > 0;
            bool hasExplicit = typeNames != null && typeNames.Length > 0;
            if (!hasExplicit && !autoDiscover)
            {
                _retryAt = Time.unscaledTime + 5f;
                return false;
            }

            _states.Clear();
            var seenFullNames = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < typeNames.Length; i++)
            {
                var type = RuntimeInterop.FindTypeByName(typeNames[i]);
                if (type == null)
                {
                    _log.LogDebug($"暂未找到静态马赛克系统类型 {typeNames[i]}，稍后重试。");
                    continue;
                }
                if (type.FullName == null || !seenFullNames.Add(type.FullName)) continue;

                var state = new StaticSystemState { Type = type };
                state.SwitchProperties = CollectStaticBoolProperties(type, memberNames);
                state.SwitchFields = CollectStaticBoolFields(type, memberNames);
                _states.Add(state);
            }

            if (_settings.EnableStaticMosaicAutoDiscover.Value)
                DiscoverStaticSystems(memberNames, seenFullNames);

            if (_states.Count == 0)
            {
                _attempts++;
                if (_attempts >= 6)
                {
                    _resolved = true;
                    if (!_warned)
                    {
                        _warned = true;
                        _log.LogDebug($"未找到静态马赛克系统类型 [{string.Join(",", typeNames)}]，已停止定期重试（新程序集加载时会自动再检）。");
                    }
                }
                else
                {
                    _retryAt = Time.unscaledTime + 5f;
                }
                return false;
            }

            _resolved = true;
            return true;
        }

        public void Process()
        {
            if (!_settings.EnableStaticMosaicOff.Value) return;
            if (!ResolveTypes()) return;

            for (int i = 0; i < _states.Count; i++)
            {
                var state = _states[i];
                try
                {
                    if (!state.HooksTried) HookStaticMethods(state);
                    ApplyStaticSwitches(state);
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"静态马赛克系统处理跳过 ({state.Type?.Name}): {ex.Message}");
                }
            }
        }

        private void DiscoverStaticSystems(string[] switchMemberNames, HashSet<string> seenFullNames)
        {
            var patterns = _settings.StaticMosaicAutoTypePatternArray;
            if (patterns == null || patterns.Length == 0) return;

            var assemblies = RuntimeInterop.CollectGameAssemblies(ensureAssemblyCSharp: true);
            for (int a = 0; a < assemblies.Count; a++)
            {
                Type[] types;
                try { types = assemblies[a].GetTypes(); }
                catch (ReflectionTypeLoadException ex) { types = ex.Types; }
                catch (Exception) { continue; }
                if (types == null) continue;

                for (int t = 0; t < types.Length; t++)
                {
                    var type = types[t];
                    if (type == null || !IsStaticClass(type)) continue;
                    if (type.FullName == null || seenFullNames.Contains(type.FullName)) continue;
                    if (!MosaicDetector.ContainsAny(type.Name, patterns)) continue;

                    var callbacks = CollectRenderCallbacks(type);
                    if (callbacks.Length == 0) continue;

                    var state = new StaticSystemState
                    {
                        Type = type,
                        AutoDiscovered = true,
                        AutoBlockedMethods = callbacks,
                        SwitchProperties = CollectStaticBoolProperties(type, switchMemberNames),
                        SwitchFields = CollectStaticBoolFields(type, switchMemberNames)
                    };
                    _states.Add(state);
                    seenFullNames.Add(type.FullName);
                    _log.LogDebug($"自动发现静态马赛克系统: {type.FullName}（按签名识别回调 {callbacks.Length} 个）");
                }
            }
        }

        private static bool IsStaticClass(Type type)
        {
            if (!type.IsClass || !type.IsAbstract || !type.IsSealed || type.IsEnum)
                return false;

            var baseType = type.BaseType;
            if (baseType == typeof(object)) return true;
#if DEMOSAIC_IL2CPP
            // IL2CPP interop 生成的静态代理类基类为 Il2CppSystem.Object 而非 System.Object
            if (baseType == typeof(Il2CppSystem.Object)) return true;
#endif
            return baseType != null && string.Equals(baseType.FullName, "Il2CppSystem.Object", StringComparison.Ordinal);
        }

        private static MethodInfo[] CollectRenderCallbacks(Type type)
        {
            MethodInfo[] methods;
            try { methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static); }
            catch (Exception) { return Array.Empty<MethodInfo>(); }

            var result = new List<MethodInfo>(4);
            for (int i = 0; i < methods.Length; i++)
            {
                var method = methods[i];
                if (method.IsAbstract || method.IsGenericMethodDefinition || method.ContainsGenericParameters) continue;
                ParameterInfo[] parameters;
                try { parameters = method.GetParameters(); }
                catch (Exception) { continue; }
                if (parameters.Length != 2) continue;

                if (!string.Equals(parameters[0].ParameterType.FullName,
                        "UnityEngine.Rendering.ScriptableRenderContext", StringComparison.Ordinal))
                    continue;

                var second = parameters[1].ParameterType;
                bool isCameraList = second.IsGenericType &&
                                    second.GetGenericArguments().Length == 1 &&
                                    second.GetGenericArguments()[0] == typeof(Camera) &&
                                    (second.GetGenericTypeDefinition() == typeof(List<>) ||
                                     string.Equals(second.GetGenericTypeDefinition().FullName,
                                         "Il2CppSystem.Collections.Generic.List`1", StringComparison.Ordinal));
                if (second != typeof(Camera) && !isCameraList) continue;
                result.Add(method);
            }
            return result.ToArray();
        }

        private static PropertyInfo[] CollectStaticBoolProperties(Type type, string[] memberNames)
        {
            var result = new List<PropertyInfo>(4);
            PropertyInfo[] properties;
            try { properties = type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static); }
            catch (Exception) { return result.ToArray(); }

            for (int i = 0; i < properties.Length; i++)
            {
                var property = properties[i];
                if (!property.CanRead || !property.CanWrite) continue;
                if (property.PropertyType != typeof(bool)) continue;
                if (property.GetIndexParameters().Length != 0) continue;
                if (!MosaicDetector.ContainsAny(property.Name, memberNames)) continue;
                result.Add(property);
            }
            return result.ToArray();
        }

        private static FieldInfo[] CollectStaticBoolFields(Type type, string[] memberNames)
        {
            var result = new List<FieldInfo>(4);
            FieldInfo[] fields;
            try { fields = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static); }
            catch (Exception) { return result.ToArray(); }

            for (int i = 0; i < fields.Length; i++)
            {
                var field = fields[i];
                if (field.IsLiteral || field.IsInitOnly) continue;
                if (field.FieldType != typeof(bool)) continue;
                if (!MosaicDetector.ContainsAny(field.Name, memberNames)) continue;
                result.Add(field);
            }
            return result.ToArray();
        }

        private void HookStaticMethods(StaticSystemState state)
        {
            if (_harmony == null) return;

            var names = _settings.StaticMosaicBlockMethodArray;
            var autoMethods = state.AutoBlockedMethods;
            bool hasNames = names != null && names.Length > 0;
            bool hasAuto = autoMethods != null && autoMethods.Length > 0;
            if (!hasNames && !hasAuto)
            {
                state.HooksTried = true;
                return;
            }

            state.HooksTried = true;

            var prefix = new HarmonyMethod(typeof(DemosaicPatches), nameof(DemosaicPatches.StaticSystemSkipPrefix));
            var blocked = new List<MethodInfo>(4);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            MethodInfo[] methods = null;
            if (hasNames)
            {
                try { methods = state.Type.GetMethods(flags); }
                catch (Exception ex) { _log.LogDebug($"读取 {state.Type.Name} 静态方法失败: {ex.Message}"); }
            }
            if (methods != null)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    for (int m = 0; m < methods.Length; m++)
                    {
                        var method = methods[m];
                        if (!string.Equals(method.Name, names[i], StringComparison.Ordinal)) continue;
                        TryBlockStaticMethod(method, prefix, blocked);
                    }
                }
            }

            if (hasAuto)
            {
                for (int i = 0; i < autoMethods.Length; i++)
                    TryBlockStaticMethod(autoMethods[i], prefix, blocked);
            }

            state.BlockedMethods = blocked.ToArray();
        }

        private void TryBlockStaticMethod(MethodInfo method, HarmonyMethod prefix, List<MethodInfo> blocked)
        {
            if (method == null) return;
            if (method.IsAbstract || method.IsGenericMethodDefinition || method.ContainsGenericParameters) return;
            if (blocked.Contains(method)) return;
            try
            {
                if (_patchedMethods.Add(method))
                    _harmony.Patch(method, prefix: prefix);
                blocked.Add(method);
            }
            catch (Exception ex)
            {
                _log.LogWarning($"拦截 {method.DeclaringType?.FullName}.{method.Name} 失败: {ex.Message}");
            }
        }

        private void ApplyStaticSwitches(StaticSystemState state)
        {
            bool flippedByGame = false;

            for (int i = 0; i < state.SwitchProperties.Length; i++)
            {
                var property = state.SwitchProperties[i];
                try
                {
                    if (!(property.GetValue(null) is bool on) || !on) continue;
                    flippedByGame = true;
                    property.SetValue(null, false);
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"静态开关写入失败 {state.Type.Name}.{property.Name}: {ex.Message}");
                }
            }

            for (int i = 0; i < state.SwitchFields.Length; i++)
            {
                var field = state.SwitchFields[i];
                try
                {
                    if (!(field.GetValue(null) is bool on) || !on) continue;
                    flippedByGame = true;
                    field.SetValue(null, false);
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"静态开关写入失败 {state.Type.Name}.{field.Name}: {ex.Message}");
                }
            }

            if (!state.SwitchLogged)
            {
                state.SwitchLogged = true;
                LogStaticState(state);
                return;
            }

            if (flippedByGame && !state.FlipLogged)
            {
                state.FlipLogged = true;
                _log.LogInfo($"游戏重新开启了静态马赛克开关，已再次关闭: {state.Type.FullName}");
            }
        }

        private void LogStaticState(StaticSystemState state)
        {
            var names = new List<string>(state.SwitchProperties.Length + state.SwitchFields.Length);
            for (int i = 0; i < state.SwitchProperties.Length; i++) names.Add(state.SwitchProperties[i].Name);
            for (int i = 0; i < state.SwitchFields.Length; i++) names.Add(state.SwitchFields[i].Name);

            var blocked = new List<string>(state.BlockedMethods != null ? state.BlockedMethods.Length : 0);
            if (state.BlockedMethods != null)
                for (int i = 0; i < state.BlockedMethods.Length; i++) blocked.Add(state.BlockedMethods[i].Name);

            _log.LogInfo($"已关闭静态马赛克系统{(state.AutoDiscovered ? "（自动发现）" : "")}: {state.Type.FullName}" +
                         $" | 开关置 false: {(names.Count > 0 ? string.Join(",", names) : "无")}" +
                         $" | 已拦截: {(blocked.Count > 0 ? string.Join(",", blocked) : "无")}");
        }

        /// <summary>向诊断报告输出静态马赛克系统的发现、开关值与拦截详情。</summary>
        public void AppendDiagnostics(StringBuilder buffer)
        {
            buffer.Append("\n[Demosaic Static] 静态马赛克系统：");
            if (!_settings.EnableStaticMosaicOff.Value)
            {
                buffer.Append("已在配置中禁用\n");
                return;
            }

            if (!_resolved)
                ResolveTypes();

            if (_states.Count == 0)
            {
                buffer.Append("未发现匹配类型\n");
                return;
            }

            buffer.Append(_states.Count).Append(" 个\n");
            for (int i = 0; i < _states.Count; i++)
            {
                var state = _states[i];
                buffer.Append("   - ").Append(state.Type.FullName)
                      .Append(state.AutoDiscovered ? " (自动发现)" : " (配置指定)");

                if (state.SwitchProperties.Length > 0 || state.SwitchFields.Length > 0)
                {
                    buffer.Append(" | 开关:");
                    for (int p = 0; p < state.SwitchProperties.Length; p++)
                    {
                        var prop = state.SwitchProperties[p];
                        object val;
                        try { val = prop.GetValue(null); } catch { val = "?"; }
                        buffer.Append(' ').Append(prop.Name).Append('=').Append(val);
                    }
                    for (int f = 0; f < state.SwitchFields.Length; f++)
                    {
                        var field = state.SwitchFields[f];
                        object val;
                        try { val = field.GetValue(null); } catch { val = "?"; }
                        buffer.Append(' ').Append(field.Name).Append('=').Append(val);
                    }
                }

                buffer.Append(" | 已拦截方法: ");
                if (state.BlockedMethods != null && state.BlockedMethods.Length > 0)
                {
                    for (int m = 0; m < state.BlockedMethods.Length; m++)
                    {
                        if (m > 0) buffer.Append(", ");
                        buffer.Append(state.BlockedMethods[m].Name);
                    }
                }
                else
                {
                    buffer.Append("无");
                }
                buffer.Append('\n');
            }
        }
    }
}
