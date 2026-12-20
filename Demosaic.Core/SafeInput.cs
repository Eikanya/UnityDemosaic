using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using UnityEngine;

namespace DemosaicPlugin
{
    /// <summary>
    /// 安全输入：优先旧版 Input，异常时降级到新版 Input System（反射）。
    /// 反射结果全部缓存，热路径上不再重复 GetValue/Invoke。
    /// </summary>
    internal static class SafeInput
    {
        internal static ManualLogSource Log;

        private static bool _bepInExInputInitialized;
        private static PropertyInfo _bepInExInputCurrentProp;
        private static MethodInfo _bepInExInputGetKeyDown;
        private static object _cachedBepInExInputInstance;
        private static Func<KeyCode, bool> _bepInExGetKeyDownDelegate;
        private static bool _legacyInputAvailable = true;
        private static bool _warned;

        private static bool _newInputInitialized;
        private static PropertyInfo _keyboardCurrentProp;
        private static MethodInfo _keyboardIndexer;
        private static PropertyInfo _keyWasPressedProp;
        private static PropertyInfo _keyIsPressedProp;
        private static Type _keyEnumType;

        private static readonly Dictionary<KeyCode, object> KeyEnumCache = new Dictionary<KeyCode, object>();
        // 只用于 isPressed 回退路径的边沿检测（记录"已经按住"的键）
        private static readonly HashSet<KeyCode> HeldKeys = new HashSet<KeyCode>();
        private static readonly Dictionary<KeyCode, object> KeyControlCache = new Dictionary<KeyCode, object>();
        private static readonly Dictionary<KeyCode, Func<bool>> KeyPressedDelegateCache = new Dictionary<KeyCode, Func<bool>>();
        private static object _cachedKeyboard;
        private static float _nextKeyboardProbeAt;
        private static Func<object> _keyboardCurrentDelegate;

        /// <summary>插件卸载时释放静态缓存与日志引用，防止热重载时残留旧对象。</summary>
        public static void Reset()
        {
            Log = null;
            HeldKeys.Clear();
            KeyControlCache.Clear();
            KeyPressedDelegateCache.Clear();
            KeyEnumCache.Clear();
            _cachedKeyboard = null;
            _nextKeyboardProbeAt = 0f;
            _keyboardCurrentDelegate = null;
            _cachedBepInExInputInstance = null;
            _bepInExGetKeyDownDelegate = null;
        }

        public static bool GetKeyDown(KeyCode key)
        {
            if (key == KeyCode.None) return false;

            if (TryBepInExUnityInputKeyDown(key, out bool bepPressed))
                return bepPressed;

            if (_legacyInputAvailable)
            {
                try
                {
                    return Input.GetKeyDown(key);
                }
                catch (Exception ex)
                {
                    // 任何异常都不再向外抛（旧实现会对"非 Input System"的异常 rethrow，
                    // 那会让宿主每帧吃一个异常）；一律降级到反射路径，并只警告一次。
                    bool looksLikeNewInputSystem =
                        ex is InvalidOperationException ||
                        (ex.Message?.Contains("Input System") ?? false) ||
                        (ex.InnerException?.Message?.Contains("Input System") ?? false);

                    _legacyInputAvailable = false;
                    if (!_warned)
                    {
                        _warned = true;
                        Log?.LogWarning(looksLikeNewInputSystem
                            ? "检测到游戏使用新版 Input System，旧版 Input 已禁用，改用反射读取新输入系统。"
                            : $"旧版 Input 读取失败（{ex.GetType().Name}），已改走反射路径。");
                    }
                }
            }

            return TryNewInputSystemKeyDown(key);
        }

        /// <summary>
        /// 优先通过反射复用新版 BepInEx 6 内置的 BepInEx.UnityInput（兼容不含该类型的早期 6.0.0-be 构建）。
        /// </summary>
        private static bool TryBepInExUnityInputKeyDown(KeyCode key, out bool pressed)
        {
            pressed = false;
            if (!_bepInExInputInitialized)
            {
                _bepInExInputInitialized = true;
                try
                {
                    Type unityInputType = null;
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        var asmName = asm.GetName().Name;
                        if (asmName == null || !asmName.StartsWith("BepInEx.Unity", StringComparison.Ordinal))
                            continue;
                        unityInputType = asm.GetType("BepInEx.UnityInput", false);
                        if (unityInputType != null) break;
                    }

                    if (unityInputType != null)
                    {
                        _bepInExInputCurrentProp = unityInputType.GetProperty("Current", BindingFlags.Public | BindingFlags.Static);
                        var inputInterface = _bepInExInputCurrentProp?.PropertyType;
                        _bepInExInputGetKeyDown = inputInterface?.GetMethod("GetKeyDown", new[] { typeof(KeyCode) });
                    }
                }
                catch (Exception ex)
                {
                    Log?.LogDebug($"解析 BepInEx.UnityInput 失败，将使用内置输入通道: {ex.Message}");
                }
            }

            if (_bepInExInputCurrentProp == null || _bepInExInputGetKeyDown == null)
                return false;

            try
            {
                if (_bepInExGetKeyDownDelegate == null)
                {
                    var current = _bepInExInputCurrentProp.GetValue(null);
                    if (current == null) return false;

                    if (!ReferenceEquals(current, _cachedBepInExInputInstance))
                    {
                        _cachedBepInExInputInstance = current;
                        try
                        {
                            _bepInExGetKeyDownDelegate = (Func<KeyCode, bool>)Delegate.CreateDelegate(
                                typeof(Func<KeyCode, bool>), current, _bepInExInputGetKeyDown, false);
                        }
                        catch
                        {
                            _bepInExGetKeyDownDelegate = null;
                        }
                    }

                    if (_bepInExGetKeyDownDelegate == null)
                    {
                        if (_bepInExInputGetKeyDown.Invoke(current, new object[] { key }) is bool fallbackResult)
                        {
                            pressed = fallbackResult;
                            return true;
                        }
                        return false;
                    }
                }

                pressed = _bepInExGetKeyDownDelegate(key);
                return true;
            }
            catch (NullReferenceException)
            {
                // BepInEx 6 内置的 NewInputSystem.GetControl 未对 Keyboard.current 判空，无键盘或未就绪时直接返回 false
                return true;
            }
            catch (TargetInvocationException tie) when (tie.InnerException is NullReferenceException)
            {
                return true;
            }
            catch (Exception ex)
            {
                _bepInExInputCurrentProp = null;
                _bepInExInputGetKeyDown = null;
                _cachedBepInExInputInstance = null;
                _bepInExGetKeyDownDelegate = null;
                Log?.LogDebug($"BepInEx.UnityInput 调用失败（{ex.GetType().Name}），回退到内置输入通道。");
            }

            return false;
        }

        private static bool TryNewInputSystemKeyDown(KeyCode key)
        {
            try
            {
                if (!_newInputInitialized)
                {
                    InitializeNewInputSystem();
                    _newInputInitialized = true;
                }

                if (_keyboardCurrentProp == null || _keyboardIndexer == null)
                    return false;
                if (_keyWasPressedProp == null && _keyIsPressedProp == null)
                    return false;

                var keyControl = GetKeyControl(key);
                if (keyControl == null) return false;

                if (!KeyPressedDelegateCache.TryGetValue(key, out var reader))
                {
                    var getter = (_keyWasPressedProp ?? _keyIsPressedProp)?.GetGetMethod();
                    if (getter != null)
                    {
                        try
                        {
                            reader = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), keyControl, getter, false);
                        }
                        catch
                        {
                            reader = null;
                        }
                    }
                    KeyPressedDelegateCache[key] = reader;
                }

                bool state;
                if (reader != null)
                {
                    state = reader();
                }
                else
                {
                    var prop = _keyWasPressedProp ?? _keyIsPressedProp;
                    if (!(prop.GetValue(keyControl) is bool raw)) return false;
                    state = raw;
                }

                if (_keyWasPressedProp != null)
                    return state;

                // isPressed 是电平信号：按住会一直是 true。这里自己补边沿检测，
                // 否则按住 F10/F11 会每帧触发全量重扫 / 导出。
                if (!state)
                {
                    HeldKeys.Remove(key);
                    return false;
                }
                return HeldKeys.Add(key);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>缓存 KeyControl 实例，避免每帧反射 Invoke；键盘设备变化或未就绪时不缓存失效结果。</summary>
        private static object GetKeyControl(KeyCode key)
        {
            if (_cachedKeyboard == null && Time.unscaledTime < _nextKeyboardProbeAt)
                return null;

            object keyboard = _keyboardCurrentDelegate != null
                ? _keyboardCurrentDelegate()
                : _keyboardCurrentProp?.GetValue(null);

            if (keyboard == null)
            {
                _cachedKeyboard = null;
                _nextKeyboardProbeAt = Time.unscaledTime + 0.5f;
                return null;
            }

            if (!ReferenceEquals(keyboard, _cachedKeyboard))
            {
                _cachedKeyboard = keyboard;
                KeyControlCache.Clear();
                KeyPressedDelegateCache.Clear();
            }

            if (KeyControlCache.TryGetValue(key, out var cached))
                return cached;

            var keyEnum = GetKeyEnumValue(key);
            if (keyEnum == null) return null;

            var result = _keyboardIndexer.Invoke(keyboard, new[] { keyEnum });
            if (result != null)
                KeyControlCache[key] = result;
            return result;
        }

        private static object GetKeyEnumValue(KeyCode key)
        {
            if (_keyEnumType == null) return null;
            if (!KeyEnumCache.TryGetValue(key, out var keyObj))
            {
                string mappedName = MapKeyCodeName(key);
                try
                {
                    keyObj = Enum.Parse(_keyEnumType, mappedName, true);
                }
                catch
                {
                    keyObj = null;
                }
                KeyEnumCache[key] = keyObj;
            }
            return keyObj;
        }

        private static string MapKeyCodeName(KeyCode key)
        {
            string name = key.ToString();
            if (name.StartsWith("Alpha", StringComparison.Ordinal) && name.Length == 6)
                return "Digit" + name[5];
            if (name.StartsWith("Keypad", StringComparison.Ordinal))
                return "Numpad" + name.Substring(6);

            return key switch
            {
                KeyCode.Return => "Enter",
                KeyCode.BackQuote => "Backquote",
                KeyCode.Backslash => "Backslash",
                KeyCode.LeftBracket => "LeftBracket",
                KeyCode.RightBracket => "RightBracket",
                KeyCode.LeftControl => "LeftCtrl",
                KeyCode.RightControl => "RightCtrl",
                _ => name
            };
        }

        private static void InitializeNewInputSystem()
        {
            try
            {
                Type keyboardType = null;
                _keyEnumType = null;

                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    var asmName = asm.GetName().Name;
                    if (asmName == null) continue;
                    if (!asmName.Contains("InputSystem")) continue;

                    keyboardType = keyboardType ?? asm.GetType("UnityEngine.InputSystem.Keyboard");
                    _keyEnumType = _keyEnumType ?? asm.GetType("UnityEngine.InputSystem.Key");
                }

                if (keyboardType == null)
                    keyboardType = Type.GetType("UnityEngine.InputSystem.Keyboard, Unity.InputSystem");
                if (_keyEnumType == null)
                    _keyEnumType = Type.GetType("UnityEngine.InputSystem.Key, Unity.InputSystem");

                if (keyboardType == null || _keyEnumType == null)
                {
                    Log?.LogWarning("未能找到 InputSystem.Keyboard / Key 类型，快捷键功能不可用。");
                    return;
                }

                _keyboardCurrentProp = keyboardType.GetProperty("current", BindingFlags.Public | BindingFlags.Static);
                var currentGetter = _keyboardCurrentProp?.GetGetMethod();
                if (currentGetter != null)
                {
                    try
                    {
                        _keyboardCurrentDelegate = (Func<object>)Delegate.CreateDelegate(typeof(Func<object>), currentGetter, false);
                    }
                    catch
                    {
                        _keyboardCurrentDelegate = null;
                    }
                }
                _keyboardIndexer = keyboardType.GetProperty("Item", new[] { _keyEnumType })?.GetGetMethod()
                                   ?? keyboardType.GetMethod("get_Item", new[] { _keyEnumType });

                var buttonControlType = FindButtonControlType();
                if (buttonControlType != null)
                {
                    _keyWasPressedProp = buttonControlType.GetProperty("wasPressedThisFrame");
                    _keyIsPressedProp = buttonControlType.GetProperty("isPressed");
                }

                if (_keyboardCurrentProp != null && _keyboardIndexer != null && (_keyWasPressedProp != null || _keyIsPressedProp != null))
                    Log?.LogInfo("新版 Input System 键盘支持初始化成功。");
                else
                    Log?.LogWarning("Input System Keyboard 初始化不完整，快捷键可能不可用。");
            }
            catch (Exception ex)
            {
                Log?.LogWarning($"初始化新版 Input System 失败: {ex.Message}");
            }
        }

        private static Type FindButtonControlType()
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                var asmName = asm.GetName().Name;
                if (asmName == null || !asmName.Contains("InputSystem")) continue;

                var type = asm.GetType("UnityEngine.InputSystem.Controls.ButtonControl")
                           ?? asm.GetType("UnityEngine.InputSystem.Controls.KeyControl");
                if (type != null) return type;
            }

            return Type.GetType("UnityEngine.InputSystem.Controls.ButtonControl, Unity.InputSystem")
                   ?? Type.GetType("UnityEngine.InputSystem.Controls.KeyControl, Unity.InputSystem");
        }
    }
}
