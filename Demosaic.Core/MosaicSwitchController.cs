using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using BepInEx.Logging;
using UnityEngine;
using Object = UnityEngine.Object;

namespace DemosaicPlugin
{
    /// <summary>
    /// 组件字段型马赛克开关控制器（如 LightID / LIDPenetrator）：仅修改组件开关字段并调用同步方法，
    /// 不替换材质槽，避免把器官本体一并隐藏。
    /// </summary>
    internal sealed class MosaicSwitchController
    {
        private struct CachedApplyMethod
        {
            public string Name;
            public MethodInfo Method;
            public bool BoolFalseArg;
        }

        private sealed class SwitchFieldPlan
        {
            public MethodInfo[] GetterAccessors;
            public MethodInfo[] SetterAccessors;
            public PropertyInfo[] Properties;
            public FieldInfo[] Fields;
            public CachedApplyMethod[] ApplyMethods;
            public MethodInfo GetTargetRendererMethod;
        }

        private const int MaxResolveAttempts = 6;
        private const float InstanceRefreshSeconds = 2f;
        private static readonly object[] FalseArgArray = { false };
        private static readonly string[] EnumOffCandidateNames = { "Off", "None", "Disabled", "Disable", "Hidden", "NoMosaic" };

        private readonly DemosaicSettings _settings;
        private readonly ManualLogSource _log;
        private readonly MaterialMosaicFixer _materialFixer;

        private Type[] _switchTypes;
        private bool _resolved;
        private bool _warned;
        private int _resolveAttempts;
        private float _retryAt;
        private bool _dirty;
        private readonly HashSet<int> _loggedIds = new HashSet<int>();
        private readonly Dictionary<Type, object[]> _instanceCache = new Dictionary<Type, object[]>();
        private readonly Dictionary<Type, SwitchFieldPlan> _fieldPlanCache = new Dictionary<Type, SwitchFieldPlan>();
        private float _instancesRefreshedAt = -1f;

        public MosaicSwitchController(DemosaicSettings settings, ManualLogSource log, MaterialMosaicFixer materialFixer)
        {
            _settings = settings;
            _log = log;
            _materialFixer = materialFixer;
        }

        public bool IsDirty => _dirty;

        public void MarkDirty() => _dirty = true;

        public void ClearDirty() => _dirty = false;

        public void OnSceneUnloaded()
        {
            _instanceCache.Clear();
            _instancesRefreshedAt = -1f;
            _loggedIds.Clear();
            _dirty = true;
        }

        public void ResetProcessed()
        {
            _loggedIds.Clear();
            _dirty = true;
        }

        public void OnAssemblyLoaded()
        {
            if (_resolved && (_switchTypes == null || _switchTypes.Length == 0))
            {
                _resolved = false;
                _resolveAttempts = 0;
                _retryAt = 0f;
            }
        }

        public void ResetCache()
        {
            _switchTypes = null;
            _resolved = false;
            _warned = false;
            _resolveAttempts = 0;
            _retryAt = 0f;
            _loggedIds.Clear();
            _instanceCache.Clear();
            _instancesRefreshedAt = -1f;
            _fieldPlanCache.Clear();
        }

        public Type[] GetResolvedTypes() => ResolveTypes() ? _switchTypes : Array.Empty<Type>();

        public bool ResolveTypes()
        {
            if (_resolved)
                return _switchTypes != null && _switchTypes.Length > 0;
            if (Time.unscaledTime < _retryAt)
                return false;

            var keywords = _settings.MosaicSwitchTypeKeywordArray;
            if (keywords == null || keywords.Length == 0)
            {
                _resolved = true;
                if (!_warned)
                {
                    _warned = true;
                    _log.LogDebug("未配置马赛克开关组件类型（MosaicSwitchComponentTypes），组件归零功能跳过。");
                }
                return false;
            }

            var found = new List<Type>(4);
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
                    if (!MosaicDetector.ContainsAny(type.Name, keywords) && !MosaicDetector.ContainsAny(type.FullName, keywords)) continue;
                    if (!found.Contains(type)) found.Add(type);
                }
            }

            if (found.Count == 0)
            {
                _resolveAttempts++;
                if (_resolveAttempts >= MaxResolveAttempts)
                {
                    _resolved = true;
                    _log.LogDebug($"未找到马赛克开关组件类型 [{string.Join(",", keywords)}]，已停止定期重试（新程序集加载时会自动再检）。");
                }
                else
                {
                    _retryAt = Time.unscaledTime + 5f;
                    if (!_warned)
                    {
                        _warned = true;
                        _log.LogDebug($"暂未找到马赛克开关组件类型 [{string.Join(",", keywords)}]，将有限重试。");
                    }
                }
                return false;
            }

            _switchTypes = found.ToArray();
            _resolved = true;

            var names = new string[_switchTypes.Length];
            for (int i = 0; i < _switchTypes.Length; i++) names[i] = _switchTypes[i].FullName;
            _log.LogInfo($"马赛克开关组件已就绪: {string.Join(", ", names)}");
            return true;
        }

        public void ProcessSwitches()
        {
            if (!_settings.EnableMosaicSwitchOff.Value) return;
            if (!ResolveTypes()) return;

            if (_dirty ||
                _instancesRefreshedAt < 0f ||
                Time.unscaledTime - _instancesRefreshedAt >= InstanceRefreshSeconds)
            {
                _instanceCache.Clear();
                _instancesRefreshedAt = Time.unscaledTime;
                _dirty = false;
            }

            for (int t = 0; t < _switchTypes.Length; t++)
            {
                var type = _switchTypes[t];
                try
                {
                    var instances = GetSwitchInstances(type);
                    if (instances == null) continue;

                    var plan = GetFieldPlan(type);
                    for (int i = 0; i < instances.Length; i++)
                    {
                        if (instances[i] == null || (instances[i] is Object uo && uo == null))
                            continue;

                        var target = RuntimeInterop.AsConcreteType(instances[i], type);
                        if (target == null)
                        {
                            _log.LogDebug($"{type.Name} 实例无法还原成具体代理类型（raw: {instances[i]?.GetType().Name}），跳过。");
                            continue;
                        }

                        var targetRenderer = TryGetTargetRenderer(target, plan);
                        if (targetRenderer != null) _materialFixer.TrackTarget(targetRenderer);

                        DisableSwitchOn(target, type, plan);
                    }
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"马赛克开关组件扫描跳过 ({type.Name}): {ex.Message}");
                }
            }
        }

        public static Renderer TryGetTargetRenderer(object target, Type type)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var getter = type.GetMethod("GetTargetRenderer", flags, null, Type.EmptyTypes, null);
                var renderer = getter != null ? RuntimeInterop.AsRenderer(getter.Invoke(target, null)) : null;
                if (renderer != null) return renderer;

                var behaviour = RuntimeInterop.AsMonoBehaviour(target);
                return behaviour != null ? behaviour.GetComponent<Renderer>() : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static Renderer TryGetTargetRenderer(object target, SwitchFieldPlan plan)
        {
            try
            {
                var getter = plan?.GetTargetRendererMethod;
                var renderer = getter != null ? RuntimeInterop.AsRenderer(getter.Invoke(target, null)) : null;
                if (renderer != null) return renderer;

                var behaviour = RuntimeInterop.AsMonoBehaviour(target);
                return behaviour != null ? behaviour.GetComponent<Renderer>() : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private object[] GetSwitchInstances(Type type)
        {
            if (_instanceCache.TryGetValue(type, out var cached))
                return cached;

            object[] result = null;
            try
            {
                var instances = SceneObjectFinder.FindObjectsOfType(type, true);
                if (instances != null && instances.Length > 0)
                {
                    result = new object[instances.Length];
                    for (int i = 0; i < instances.Length; i++)
                        result[i] = instances[i];
                }
            }
            catch (Exception ex)
            {
                _log.LogDebug($"枚举 {type.Name} 实例失败: {ex.Message}");
            }

            _instanceCache[type] = result;
            return result;
        }

        private SwitchFieldPlan GetFieldPlan(Type type)
        {
            if (_fieldPlanCache.TryGetValue(type, out var cached)) return cached;

            var keywords = _settings.MosaicSwitchFieldKeywordArray;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            var seenMembers = new HashSet<string>(StringComparer.Ordinal);
            var getters = new List<MethodInfo>();
            var setters = new List<MethodInfo>();
            MethodInfo[] methods = null;
            try { methods = type.GetMethods(flags); }
            catch (Exception ex) { _log.LogDebug($"读取 {type.Name} 方法失败: {ex.Message}"); }

            if (methods != null)
            {
                for (int i = 0; i < methods.Length; i++)
                {
                    var getter = methods[i];
                    if (!getter.Name.StartsWith("get_", StringComparison.Ordinal)) continue;
                    if (getter.GetParameters().Length != 0) continue;
                    if (getter.ReturnType == typeof(void)) continue;

                    string member = getter.Name.Substring(4);
                    if (!MosaicDetector.ContainsAny(member, keywords)) continue;

                    MethodInfo setter = null;
                    try { setter = type.GetMethod("set_" + member, flags, null, new[] { getter.ReturnType }, null); }
                    catch (Exception) { }
                    if (setter == null) continue;

                    if (seenMembers.Add(member))
                    {
                        getters.Add(getter);
                        setters.Add(setter);
                    }
                }
            }

            var properties = new List<PropertyInfo>();
            PropertyInfo[] rawProperties = null;
            try { rawProperties = type.GetProperties(flags); }
            catch (Exception ex) { _log.LogDebug($"读取 {type.Name} 属性失败: {ex.Message}"); }

            if (rawProperties != null)
            {
                for (int i = 0; i < rawProperties.Length; i++)
                {
                    var property = rawProperties[i];
                    if (!property.CanRead || !property.CanWrite) continue;
                    if (property.GetIndexParameters().Length != 0) continue;
                    if (!MosaicDetector.ContainsAny(property.Name, keywords)) continue;
                    if (seenMembers.Add(property.Name))
                        properties.Add(property);
                }
            }

            var fields = new List<FieldInfo>();
            FieldInfo[] rawFields = null;
            try { rawFields = type.GetFields(flags); }
            catch (Exception ex) { _log.LogDebug($"读取 {type.Name} 字段失败: {ex.Message}"); }

            if (rawFields != null)
            {
                for (int i = 0; i < rawFields.Length; i++)
                {
                    var field = rawFields[i];
                    if (field.IsInitOnly || field.IsLiteral || field.IsStatic) continue;
                    if (!MosaicDetector.ContainsAny(field.Name, keywords)) continue;
                    fields.Add(field);
                }
            }

            var applyNames = _settings.MosaicSwitchMethodArray;
            var applyList = new List<CachedApplyMethod>(applyNames != null ? applyNames.Length : 0);
            if (applyNames != null)
            {
                for (int i = 0; i < applyNames.Length; i++)
                {
                    try
                    {
                        var method = type.GetMethod(applyNames[i], flags, null, Type.EmptyTypes, null);
                        if (method != null)
                        {
                            applyList.Add(new CachedApplyMethod { Name = applyNames[i], Method = method, BoolFalseArg = false });
                            continue;
                        }
                        method = type.GetMethod(applyNames[i], flags, null, new[] { typeof(bool) }, null);
                        if (method != null)
                            applyList.Add(new CachedApplyMethod { Name = applyNames[i], Method = method, BoolFalseArg = true });
                    }
                    catch (Exception) { }
                }
            }

            MethodInfo getTargetRenderer = null;
            try { getTargetRenderer = type.GetMethod("GetTargetRenderer", flags, null, Type.EmptyTypes, null); }
            catch (Exception) { }

            var plan = new SwitchFieldPlan
            {
                GetterAccessors = getters.ToArray(),
                SetterAccessors = setters.ToArray(),
                Properties = properties.ToArray(),
                Fields = fields.ToArray(),
                ApplyMethods = applyList.ToArray(),
                GetTargetRendererMethod = getTargetRenderer
            };
            _fieldPlanCache[type] = plan;
            return plan;
        }

        private bool DisableSwitchOn(object target, Type type, SwitchFieldPlan plan)
        {
            var keywords = _settings.MosaicSwitchFieldKeywordArray;
            if (keywords == null || keywords.Length == 0) return false;

            float targetAlpha = _settings.MosaicSwitchColorAlpha.Value;
            bool changed = false;
            List<string> changedFields = null;

            for (int i = 0; i < plan.GetterAccessors.Length; i++)
            {
                var getter = plan.GetterAccessors[i];
                var setter = plan.SetterAccessors[i];
                string member = getter.Name.Substring(4);

                try
                {
                    object current = getter.Invoke(target, null);
                    if (!TryComputeSwitchValue(getter.ReturnType, current, targetAlpha, out var replacement))
                        continue;

                    setter.Invoke(target, new[] { replacement });
                    changed = true;
                    AddChange(ref changedFields, member, current, replacement);
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"马赛克开关写入失败 {type.Name}.{member}: {ex.Message}");
                }
            }

            for (int i = 0; i < plan.Properties.Length; i++)
            {
                var property = plan.Properties[i];
                try
                {
                    object current = property.GetValue(target);
                    if (!TryComputeSwitchValue(property.PropertyType, current, targetAlpha, out var replacement))
                        continue;

                    property.SetValue(target, replacement);
                    changed = true;
                    AddChange(ref changedFields, property.Name, current, replacement);
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"马赛克开关写入失败 {type.Name}.{property.Name}: {ex.Message}");
                }
            }

            for (int i = 0; i < plan.Fields.Length; i++)
            {
                var field = plan.Fields[i];
                try
                {
                    object current = field.GetValue(target);
                    if (!TryComputeSwitchValue(field.FieldType, current, targetAlpha, out var replacement))
                        continue;

                    field.SetValue(target, replacement);
                    changed = true;
                    AddChange(ref changedFields, field.Name, current, replacement);
                }
                catch (Exception ex)
                {
                    _log.LogDebug($"马赛克开关写入失败 {type.Name}.{field.Name}: {ex.Message}");
                }
            }
            if (!changed) return false;

            string applyResult = InvokeApplyMethods(target, plan);
            var behaviour = RuntimeInterop.AsMonoBehaviour(target);

            if (_settings.MosaicForceRepatch.Value && behaviour != null)
            {
                try
                {
                    behaviour.enabled = false;
                    behaviour.enabled = true;
                    applyResult += " | 已强制重 patch";
                }
                catch (Exception ex)
                {
                    applyResult += $" | 强制重 patch 失败: {ex.Message}";
                }
            }

            int id = behaviour != null ? behaviour.GetInstanceID() : 0;
            if (_loggedIds.Add(id))
            {
                string goName = behaviour != null && behaviour.gameObject != null ? behaviour.gameObject.name : "?";
                _log.LogInfo($"已关闭组件马赛克开关: {type.Name} on '{goName}' [{string.Join(", ", changedFields)}]" +
                             $" | 同步: {applyResult}");
            }
            return true;
        }

        private static string InvokeApplyMethods(object target, SwitchFieldPlan plan)
        {
            var applyMethods = plan.ApplyMethods;
            if (applyMethods == null || applyMethods.Length == 0) return "未配置或无匹配同步方法";

            var result = new StringBuilder(96);
            for (int i = 0; i < applyMethods.Length; i++)
            {
                var entry = applyMethods[i];
                try
                {
                    var returned = entry.Method.Invoke(target, entry.BoolFalseArg ? FalseArgArray : null);
                    result.Append(entry.Name).Append(entry.BoolFalseArg ? "(false)=OK" : "()=OK");
                    if (returned != null) result.Append('(').Append(returned).Append(')');
                    result.Append(' ');
                }
                catch (Exception ex)
                {
                    result.Append(entry.Name).Append("()=失败:").Append(ex.InnerException != null ? ex.InnerException.Message : ex.Message).Append(' ');
                }
            }

            return result.ToString().TrimEnd();
        }

        private static void AddChange(ref List<string> list, string name, object before, object after)
        {
            list = list ?? new List<string>(4);
            list.Add(string.Concat(name, " ", FormatSwitchValue(before), "→", FormatSwitchValue(after)));
        }

        private static string FormatSwitchValue(object value)
        {
            if (value == null) return "null";
            if (value is Color color) return string.Concat("a=", color.a);
            return value.ToString();
        }

        private static bool TryComputeSwitchValue(Type valueType, object current, float targetAlpha, out object replacement)
        {
            replacement = null;

            if (valueType == typeof(bool))
            {
                if (!(current is bool on) || !on) return false;
                replacement = false;
                return true;
            }

            if (valueType == typeof(float))
            {
                if (!(current is float number) || number == 0f) return false;
                replacement = 0f;
                return true;
            }

            if (valueType == typeof(int))
            {
                if (!(current is int number) || number == 0) return false;
                replacement = 0;
                return true;
            }

            if (valueType == typeof(Color))
            {
                if (!(current is Color color) || Mathf.Approximately(color.a, targetAlpha)) return false;
                color.a = targetAlpha;
                replacement = color;
                return true;
            }

            if (valueType.IsEnum)
            {
                object offValue = ResolveEnumOffValue(valueType);
                if (offValue == null || Equals(current, offValue)) return false;
                replacement = offValue;
                return true;
            }

            return false;
        }

        private static object ResolveEnumOffValue(Type enumType)
        {
            try
            {
                var names = Enum.GetNames(enumType);
                for (int c = 0; c < EnumOffCandidateNames.Length; c++)
                {
                    for (int i = 0; i < names.Length; i++)
                    {
                        if (string.Equals(names[i], EnumOffCandidateNames[c], StringComparison.OrdinalIgnoreCase))
                            return Enum.Parse(enumType, names[i]);
                    }
                }
                return Enum.ToObject(enumType, 0);
            }
            catch
            {
                return null;
            }
        }
    }
}
