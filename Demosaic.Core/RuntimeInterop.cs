using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
#if DEMOSAIC_IL2CPP
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
#endif

namespace DemosaicPlugin
{
    /// <summary>
    /// 隔离 Mono / IL2CPP 的类型差异与程序集/反射基础设施，使业务代码只面对托管数组与统一 API。
    /// </summary>
    internal static class RuntimeInterop
    {
        private static readonly string[] FrameworkAssemblyPrefixes =
        {
            "System", "Microsoft", "Il2Cpp", "BepInEx", "0Harmony", "Harmony", "Mono.",
            "mono", "netstandard", "mscorlib", "Demosaic", "UnityEngine", "Unity."
        };

#if DEMOSAIC_IL2CPP
        private static bool _tryCastMethodResolved;
        private static MethodInfo _tryCastMethod;
        private static readonly Dictionary<Type, ConstructorInfo> PtrCtorCache = new Dictionary<Type, ConstructorInfo>();
#endif

        public static bool IsFrameworkAssembly(string assemblyName)
        {
            if (string.IsNullOrEmpty(assemblyName)) return true;
            for (int i = 0; i < FrameworkAssemblyPrefixes.Length; i++)
            {
                if (assemblyName.StartsWith(FrameworkAssemblyPrefixes[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>收集候选游戏程序集（过滤框架程序集；IL2CPP 下按需尝试显式加载 Assembly-CSharp）。</summary>
        public static List<Assembly> CollectGameAssemblies(bool ensureAssemblyCSharp = false)
        {
            var result = new List<Assembly>();
            var loaded = AppDomain.CurrentDomain.GetAssemblies();
            bool hasGameAssembly = false;

            for (int i = 0; i < loaded.Length; i++)
            {
                var asm = loaded[i];
                if (asm == null || asm.IsDynamic) continue;

                string asmName;
                try { asmName = asm.GetName().Name; }
                catch (Exception) { continue; }
                if (string.IsNullOrEmpty(asmName)) continue;

                if (string.Equals(asmName, "Assembly-CSharp", StringComparison.Ordinal))
                    hasGameAssembly = true;

                if (IsFrameworkAssembly(asmName)) continue;
                result.Add(asm);
            }

            if (ensureAssemblyCSharp && !hasGameAssembly)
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

        /// <summary>
        /// 按全名找类型。<c>Type.GetType</c> 优先（IL2CPP 下可触发按需加载 interop 程序集），
        /// 随后尝试 <c>Assembly-CSharp</c>，最后扫描已加载程序集。
        /// </summary>
        public static Type FindTypeByName(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;

            try
            {
                var type = Type.GetType(fullName, false);
                if (type != null) return type;
            }
            catch (Exception) { }

            try
            {
                var type = Type.GetType(fullName + ", Assembly-CSharp", false);
                if (type != null) return type;
            }
            catch (Exception) { }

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
                catch (Exception) { }
            }
            return null;
        }

        /// <summary>
        /// 把 FindObjectsOfType 等返回的对象还原成具体代理类型（IL2CPP 下缓存 TryCast/IntPtr 构造器）。
        /// </summary>
        public static object AsConcreteType(object raw, Type concreteType)
        {
            if (raw == null || concreteType == null) return null;
            if (concreteType.IsInstanceOfType(raw)) return raw;

#if DEMOSAIC_IL2CPP
            if (raw is Il2CppObjectBase baseObj)
            {
                if (!_tryCastMethodResolved)
                {
                    _tryCastMethodResolved = true;
                    try { _tryCastMethod = typeof(Il2CppObjectBase).GetMethod("TryCast", new[] { typeof(Type) }); }
                    catch (Exception) { _tryCastMethod = null; }
                }

                if (_tryCastMethod != null)
                {
                    try
                    {
                        var casted = _tryCastMethod.Invoke(baseObj, new object[] { concreteType });
                        if (casted != null) return casted;
                    }
                    catch (Exception) { }
                }

                try
                {
                    ConstructorInfo ctor;
                    lock (PtrCtorCache)
                    {
                        if (!PtrCtorCache.TryGetValue(concreteType, out ctor))
                        {
                            ctor = concreteType.GetConstructor(new[] { typeof(IntPtr) });
                            PtrCtorCache[concreteType] = ctor;
                        }
                    }
                    if (ctor != null)
                    {
                        var created = ctor.Invoke(new object[] { baseObj.Pointer });
                        if (created != null) return created;
                    }
                }
                catch (Exception)
                {
                    return null;
                }
            }
#endif
            return null;
        }
        /// <summary>读取 Renderer 的共享材质，统一为托管数组（IL2CPP 会做一次拷贝）。</summary>
        public static Material[] GetSharedMaterials(Renderer renderer)
        {
            if (renderer == null) return null;

#if DEMOSAIC_IL2CPP
            var source = renderer.sharedMaterials;
            if (source == null) return null;
            var result = new Material[source.Length];
            for (int i = 0; i < source.Length; i++)
                result[i] = source[i];
            return result;
#else
            return renderer.sharedMaterials;
#endif
        }

        /// <summary>写回 Renderer 的共享材质。</summary>
        public static void SetSharedMaterials(Renderer renderer, Material[] materials)
        {
            if (renderer == null || materials == null) return;

#if DEMOSAIC_IL2CPP
            var target = new Il2CppReferenceArray<Material>(materials.Length);
            for (int i = 0; i < materials.Length; i++)
                target[i] = materials[i];
            renderer.sharedMaterials = target;
#else
            renderer.sharedMaterials = materials;
#endif
        }

        public static GameObject AsGameObject(UnityEngine.Object obj)
        {
#if DEMOSAIC_IL2CPP
            return obj != null ? obj.TryCast<GameObject>() : null;
#else
            return obj as GameObject;
#endif
        }

        public static Component AsComponent(UnityEngine.Object obj)
        {
#if DEMOSAIC_IL2CPP
            return obj != null ? obj.TryCast<Component>() : null;
#else
            return obj as Component;
#endif
        }

        /// <summary>反射取回的引擎对象转 MonoBehaviour（IL2CPP 下托管 <c>as</c> 不生效）。</summary>
        public static MonoBehaviour AsMonoBehaviour(object obj)
        {
#if DEMOSAIC_IL2CPP
            return obj is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase baseObj ? baseObj.TryCast<MonoBehaviour>() : null;
#else
            return obj as MonoBehaviour;
#endif
        }

        /// <summary>反射取回的对象转 Material。</summary>
        public static Material AsMaterial(object obj)
        {
#if DEMOSAIC_IL2CPP
            return obj is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase baseObj ? baseObj.TryCast<Material>() : null;
#else
            return obj as Material;
#endif
        }

        /// <summary>反射取回的对象转 Renderer。</summary>
        public static Renderer AsRenderer(object obj)
        {
#if DEMOSAIC_IL2CPP
            return obj is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase baseObj ? baseObj.TryCast<Renderer>() : null;
#else
            return obj as Renderer;
#endif
        }

        public static SkinnedMeshRenderer AsSkinnedMeshRenderer(Renderer renderer)
        {
#if DEMOSAIC_IL2CPP
            return renderer != null ? renderer.TryCast<SkinnedMeshRenderer>() : null;
#else
            return renderer as SkinnedMeshRenderer;
#endif
        }

        /// <summary>组件类型名：IL2CPP 必须走 Il2Cpp 类型，托管 GetType() 只会得到代理类型。</summary>
        public static string GetComponentTypeName(Component component)
        {
            if (component == null) return null;
#if DEMOSAIC_IL2CPP
            return component.GetIl2CppType().Name;
#else
            return component.GetType().Name;
#endif
        }

        /// <summary>取 Renderer 使用的网格名（SkinnedMeshRenderer 优先，其次 MeshFilter）。</summary>
        public static string GetMeshName(Renderer renderer)
        {
            if (renderer == null) return null;

            var skinned = AsSkinnedMeshRenderer(renderer);
            if (skinned != null && skinned.sharedMesh != null)
                return skinned.sharedMesh.name;

            var filter = renderer.GetComponent<MeshFilter>();
            return filter != null && filter.sharedMesh != null ? filter.sharedMesh.name : null;
        }

        /// <summary>取 GameObject 上挂载的网格名。</summary>
        public static string GetMeshName(GameObject go)
        {
            if (go == null) return null;

            var skinned = go.GetComponent<SkinnedMeshRenderer>();
            if (skinned != null && skinned.sharedMesh != null)
                return skinned.sharedMesh.name;

            var filter = go.GetComponent<MeshFilter>();
            return filter != null && filter.sharedMesh != null ? filter.sharedMesh.name : null;
        }
    }
}
