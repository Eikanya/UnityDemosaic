using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace DemosaicPlugin
{
    /// <summary>
    /// 引擎 partial：静态马赛克系统关闭。
    ///
    /// 有些游戏不把马赛克做成物件 / 材质槽 / 组件字段，而是一个**整局共用的静态类**：
    /// 运行时收集器官胶囊体，在 URP RenderGraph 的全屏 Pass 里做掩膜、横纵降采样、合成像素块。
    /// 这类系统的对象名、材质名、Shader 名里一个马赛克关键词都没有（材质是私有静态字段
    /// <c>s_mosaicMaterial</c>，根本不挂在任何 Renderer 上），前四条检测路径全部落空；
    /// 连"同材质 Pass 手术"也无从下手 —— 马赛克不在被渲染的材质里，而在相机回调里。
    ///
    /// 唯一的关闭点只有两处，缺一不可：
    ///   1. 静态总开关（本作：<c>RosyutsuH.GenitalMosaic.Enabled</c>）—— 让系统自己不再建帧 / 不再抓屏；
    ///   2. 每相机回调（本作：<c>OnBeginCamera</c>）—— 就算开关被游戏写回 true，Pass 也永远不入队。
    /// 只关开关时，若游戏在切场景 / 改设置时重新打开，会闪回一帧马赛克；只拦回调时，系统仍在
    /// 每帧抓屏 + 降采样，白烧 GPU。所以两处都关，并按 StaticMosaicRecheckInterval 反复压回去。
    ///
    /// 与 <see cref="ProcessMosaicSwitches"/> 的区别：那条路径只认 MonoBehaviour（组件字段），
    /// 而这里的开关挂在静态类上，FindObjectsOfType 永远拿不到实例。
    /// </summary>
    internal sealed partial class DemosaicEngine
    {
        /// <summary>单个静态马赛克系统的解析结果；成员计划只算一次（静态类不会新增成员）。</summary>
        private sealed class StaticSystemState
        {
            public Type Type;
            public PropertyInfo[] SwitchProperties;   // 要强制 false 的静态 bool 属性
            public FieldInfo[] SwitchFields;          // 同上，字段形式
            public MethodInfo[] BlockedMethods;       // 已整段跳过的静态方法
            public bool AutoDiscovered;               // 由自动发现命中（短名模式 + URP 回调签名），非配置显式指定
            public MethodInfo[] AutoBlockedMethods;   // 自动发现时按回调签名收集的方法（不依赖方法名）
            public bool HooksTried;                   // 方法拦截只尝试一次，失败不每轮回撞
            public bool SwitchLogged;                 // 首次压开关的日志
            public bool FlipLogged;                   // 「游戏又把开关打开了」的日志
        }

        private readonly List<StaticSystemState> _staticStates = new List<StaticSystemState>();
        private readonly HashSet<MethodInfo> _patchedStaticMethods = new HashSet<MethodInfo>();
        private bool _staticResolved;
        private int _staticAttempts;
        private bool _staticWarned;
        private float _staticRetryAt;
        private float _staticTimer;
        private Harmony _harmony;

        /// <summary>配置变动后重新解析（成员白名单可能整个换了），并卸载旧的静态方法补丁避免残留或叠加。</summary>
        private void ResetStaticSystemCache()
        {
            if (_harmony != null && _patchedStaticMethods.Count > 0)
            {
                foreach (var method in _patchedStaticMethods)
                {
                    try { _harmony.Unpatch(method, HarmonyPatchType.Prefix, _harmony.Id); }
                    catch (Exception) { }
                }
            }
            _patchedStaticMethods.Clear();
            _staticStates.Clear();
            _staticResolved = false;
            _staticAttempts = 0;
            _staticWarned = false;
            _staticRetryAt = 0f;
            _staticTimer = 0f;
        }

        /// <summary>
        /// 解析配置里列出的静态马赛克系统类型。
        /// 游戏程序集在插件加载期可能还没被 il2cpp interop 加载出来，所以找不到时不报错、5 秒后重试。
        /// </summary>
        private bool ResolveStaticTypes()
        {
            if (_staticResolved) return _staticStates.Count > 0;
            if (Time.time < _staticRetryAt) return false;

            var typeNames = _settings.StaticMosaicTypeNameArray;
            var memberNames = _settings.StaticMosaicSwitchMemberArray;
            bool autoDiscover = _settings.EnableStaticMosaicAutoDiscover.Value &&
                                _settings.StaticMosaicAutoTypePatternArray.Length > 0;
            bool hasExplicit = typeNames != null && typeNames.Length > 0;
            if (!hasExplicit && !autoDiscover)
            {
                _staticRetryAt = Time.time + 5f;
                return false;
            }

            _staticStates.Clear();
            var seenFullNames = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < typeNames.Length; i++)
            {
                var type = FindTypeByName(typeNames[i]);
                if (type == null)
                {
                    _log.LogDebug($"暂未找到静态马赛克系统类型 {typeNames[i]}，稍后重试。");
                    continue;
                }
                if (type.FullName == null || !seenFullNames.Add(type.FullName)) continue;

                var state = new StaticSystemState { Type = type };
                state.SwitchProperties = CollectStaticBoolProperties(type, memberNames);
                state.SwitchFields = CollectStaticBoolFields(type, memberNames);
                _staticStates.Add(state);
            }

            // 通用自动发现：不填任何游戏命名空间前缀，也能按短名 + URP 回调签名命中同类实现。
            if (_settings.EnableStaticMosaicAutoDiscover.Value)
                DiscoverStaticSystems(memberNames, seenFullNames);

            if (_staticStates.Count == 0)
            {
                _staticAttempts++;
                if (_staticAttempts >= 6)
                {
                    // 有限次重试后停止 5 秒轮询，避免在非目标游戏中整局反复扫描 AppDomain；
                    // 若后续动态加载新程序集，OnAssemblyLoaded 会重新放开检测。
                    _staticResolved = true;
                    if (!_staticWarned)
                    {
                        _staticWarned = true;
                        _log.LogDebug($"未找到静态马赛克系统类型 [{string.Join(",", typeNames)}]，已停止定期重试（新程序集加载时会自动再检）。");
                    }
                }
                else
                {
                    _staticRetryAt = Time.time + 5f;
                }
                return false;
            }

            _staticResolved = true;
            return true;
        }

        /// <summary>
        /// 通用自动发现：不依赖游戏命名空间前缀。
        /// 命中条件：静态类（Abstract + Sealed，基类 System.Object）+ 短名命中 StaticMosaicAutoTypePatterns
        /// （默认 GenitalMosaic）+ 至少有一个静态回调签名为 (ScriptableRenderContext, Camera) 或
        /// (ScriptableRenderContext, List&lt;Camera&gt;) —— 即 URP 每相机/每帧渲染回调。
        /// 回调按签名而不是方法名收集：RosyutsuH 叫 OnBeginCamera，INWATCH 叫 OnBeginCameraRendering /
        /// OnBeginContextRendering，同一套规则全部命中；其它游戏只要沿用这套实现也能直接生效。
        /// 不修改任何 Renderer / 材质，只 patch 回调入口。
        /// </summary>
        private void DiscoverStaticSystems(string[] switchMemberNames, HashSet<string> seenFullNames)
        {
            var patterns = _settings.StaticMosaicAutoTypePatternArray;
            if (patterns == null || patterns.Length == 0) return;

            var assemblies = CollectCandidateAssemblies();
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
                    if (type == null) continue;
                    if (!IsStaticClass(type)) continue;
                    if (type.FullName == null || seenFullNames.Contains(type.FullName)) continue;
                    if (!MosaicDetector.ContainsAny(type.Name, patterns)) continue;

                    var callbacks = CollectRenderCallbacks(type);
                    if (callbacks.Length == 0) continue;

                    var state = new StaticSystemState
                    {
                        Type = type,
                        AutoDiscovered = true,
                        AutoBlockedMethods = callbacks,
                    };
                    state.SwitchProperties = CollectStaticBoolProperties(type, switchMemberNames);
                    state.SwitchFields = CollectStaticBoolFields(type, switchMemberNames);
                    _staticStates.Add(state);
                    seenFullNames.Add(type.FullName);
                    _log.LogDebug($"自动发现静态马赛克系统: {type.FullName}（按签名识别回调 {callbacks.Length} 个）");
                }
            }
        }

        private static bool IsStaticClass(Type type)
        {
            return type.IsClass && type.IsAbstract && type.IsSealed && type.BaseType == typeof(object) && !type.IsEnum;
        }

        private static List<Assembly> CollectCandidateAssemblies()
        {
            var result = new List<Assembly>();
            var loaded = AppDomain.CurrentDomain.GetAssemblies();
            bool hasGameAssembly = false;
            for (int i = 0; i < loaded.Length; i++)
            {
                var asm = loaded[i];
                if (asm == null || asm.IsDynamic) continue;
                result.Add(asm);
                try
                {
                    if (string.Equals(asm.GetName().Name, "Assembly-CSharp", StringComparison.Ordinal))
                        hasGameAssembly = true;
                }
                catch (Exception)
                {
                }
            }
            // IL2CPP 下游戏类型在按需加载的 interop 程序集里，AppDomain 可能还没列出它；
            // 按名字显式加载一次（Mono 下 Assembly-CSharp 一定已加载，不会走这里）。
            if (!hasGameAssembly)
            {
                try
                {
                    var asm = Assembly.Load("Assembly-CSharp");
                    if (asm != null) result.Add(asm);
                }
                catch (Exception)
                {
                }
            }
            return result;
        }

        /// <summary>按 URP 回调签名收集静态方法（不按名字），只匹配两参且第二参为 Camera 或 List&lt;Camera&gt;。</summary>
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

                // 不直接引用 UnityEngine.Rendering.ScriptableRenderContext 程序集，比较类型全名即可。
                if (!string.Equals(parameters[0].ParameterType.FullName,
                        "UnityEngine.Rendering.ScriptableRenderContext", StringComparison.Ordinal))
                    continue;

                var second = parameters[1].ParameterType;
                bool isCameraList = second.IsGenericType &&
                                    second.GetGenericTypeDefinition() == typeof(List<>) &&
                                    second.GetGenericArguments()[0] == typeof(Camera);
                if (second != typeof(Camera) && !isCameraList) continue;
                result.Add(method);
            }
            return result.ToArray();
        }

        /// <summary>
        /// 按全名找类型。<c>Type.GetType</c> 优先：IL2CPP 下 game 类型在 Cpp2IL 生成的 interop
        /// 程序集里，必须带上程序集名才会触发按需加载；直接扫 AppDomain 反而常常还扫不到。
        /// </summary>
        private static Type FindTypeByName(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;

            try
            {
                var type = Type.GetType(fullName, false);
                if (type != null) return type;
            }
            catch (Exception)
            {
                // 名字里带特殊字符时会抛，交给下面的扫描
            }

            try
            {
                var type = Type.GetType(fullName + ", Assembly-CSharp", false);
                if (type != null) return type;
            }
            catch (Exception)
            {
            }

            var assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                var assembly = assemblies[i];
                if (assembly.IsDynamic) continue;
                try
                {
                    var type = assembly.GetType(fullName, false);
                    if (type != null) return type;
                }
                catch (Exception)
                {
                }
            }
            return null;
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

        /// <summary>
        /// 把静态总开关压成 false，并确保每相机回调已被拦掉。
        /// 由 <see cref="Update"/> 按 StaticMosaicRecheckInterval 调用（首轮也会走这里）。
        /// </summary>
        internal void ProcessStaticMosaicSystems()
        {
            if (!_settings.EnableStaticMosaicOff.Value) return;
            if (!ResolveStaticTypes()) return;

            for (int i = 0; i < _staticStates.Count; i++)
            {
                var state = _staticStates[i];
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

        /// <summary>
        /// 拦掉列出的静态方法（典型：URP 每相机回调）。只尝试一次 ——
        /// Harmony 在 IL2CPP 下 patch 失败通常是硬失败，每轮重试只会刷日志。
        /// </summary>
        private void HookStaticMethods(StaticSystemState state)
        {
            // 补丁还没装（插件加载早期），下一轮再来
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
            var blocked = new List<MethodInfo>(hasNames || hasAuto ? 4 : 0);
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            // ① 配置白名单（按名字，所有静态系统通用）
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

            // ② 自动发现收集到的 URP 回调（按签名，不依赖方法名和命名空间）
            if (hasAuto)
            {
                for (int i = 0; i < autoMethods.Length; i++)
                    TryBlockStaticMethod(autoMethods[i], prefix, blocked);
            }

            state.BlockedMethods = blocked.ToArray();
        }

        /// <summary>给单个静态方法挂 Prefix（返回 false 即整段跳过原方法）；同一个方法只 patch 一次。</summary>
        private void TryBlockStaticMethod(MethodInfo method, HarmonyMethod prefix, List<MethodInfo> blocked)
        {
            if (method == null) return;
            if (method.IsAbstract || method.IsGenericMethodDefinition || method.ContainsGenericParameters) return;
            if (blocked.Contains(method)) return;
            try
            {
                if (_patchedStaticMethods.Add(method))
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
                    if (!(property.GetValue(null) is bool on)) continue;
                    if (!on) continue;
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
                    if (!(field.GetValue(null) is bool on)) continue;
                    if (!on) continue;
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
                // 首次：把「压了哪些开关、拦了哪些方法」一次说清楚（此时拦截已完成）
                state.SwitchLogged = true;
                LogStaticState(state);
                return;
            }

            // 游戏把开关写回 true（切场景 / 改设置 / ResetStatics）时才报一次，避免每秒刷屏
            if (flippedByGame)
            {
                if (!state.FlipLogged)
                {
                    state.FlipLogged = true;
                    _log.LogInfo($"游戏重新开启了静态马赛克开关，已再次关闭: {state.Type.FullName}");
                }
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
    }
}
