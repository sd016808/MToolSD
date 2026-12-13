#if IL2CPP
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes;

namespace MToolSD.Agent
{
    /// <summary>
    /// Unity IL2CPP：遊戲物件是 Il2CppInterop 產生的「代理型別」。
    /// 重點：
    ///  - 欄位被包成屬性；只取有 NativeFieldInfoPtr_X 的屬性（= 真正的欄位），
    ///    不呼叫一般屬性的 getter（可能有副作用或在原生端崩潰）
    ///  - 拿到的物件常是基底型別的包裝，要依原生 class 轉成實際型別（Normalize）
    ///  - Il2CppSystem 的 List / Dictionary / 陣列用鴨子型別存取
    /// </summary>
    internal static class Runtime
    {
        private static readonly Dictionary<IntPtr, Type> ClassToType = new Dictionary<IntPtr, Type>();

        public static bool IsInfraType(Type t)
        {
            if (t == typeof(object) || t == typeof(ValueType) || t == typeof(Il2CppObjectBase)) return true;
            var full = t.FullName ?? "";
            return full.StartsWith("Il2CppSystem.") || full.StartsWith("UnityEngine.") || full.StartsWith("Il2CppInterop.")
                   || full.StartsWith("System.") || full.StartsWith("Unity.");
        }

        public static IEnumerable<Inspector.Member> DeclaredMembers(Type t, BindingFlags flags, bool isStatic)
        {
            if (t.IsValueType && !typeof(Il2CppObjectBase).IsAssignableFrom(t))
            {
                // 可直接複製的 struct（Vector3 等）：代理型別就是一般欄位
                foreach (var f in t.GetFields(flags))
                {
                    if (f.IsLiteral || f.Name.StartsWith("NativeFieldInfoPtr_")) continue;
                    var field = f;
                    yield return new Inspector.Member { Name = f.Name, Type = f.FieldType, Get = o => field.GetValue(o), Set = (o, v) => field.SetValue(o, v) };
                }
                yield break;
            }

            var fieldPtrs = new HashSet<string>(
                t.GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.DeclaredOnly)
                    .Where(f => f.Name.StartsWith("NativeFieldInfoPtr_"))
                    .Select(f => f.Name.Substring("NativeFieldInfoPtr_".Length)));

            foreach (var p in t.GetProperties(flags))
            {
                if (!fieldPtrs.Contains(p.Name)) continue;
                if (p.GetIndexParameters().Length > 0 || !p.CanRead) continue;
                var pt = p.PropertyType;
                if (pt == typeof(IntPtr) || typeof(Delegate).IsAssignableFrom(pt) || (pt.FullName ?? "").StartsWith("Il2CppSystem.Action")
                    || (pt.FullName ?? "").StartsWith("Il2CppSystem.Func") || (pt.FullName ?? "").StartsWith("Il2CppSystem.Delegate")) continue;
                var prop = p;
                yield return new Inspector.Member
                {
                    Name = p.Name,
                    Type = pt,
                    Get = o => prop.GetValue(o, null),
                    Set = p.CanWrite ? (Action<object, object>)((o, v) => prop.SetValue(o, v, null)) : null,
                };
            }
        }

        // ------------------------------------------------------------ 轉成實際型別

        public static object Normalize(object o)
        {
            var b = o as Il2CppObjectBase;
            if (b == null) return o;
            IntPtr ptr;
            try { ptr = b.Pointer; } catch { return null; } // 已被回收
            if (ptr == IntPtr.Zero) return null;
            var klass = IL2CPP.il2cpp_object_get_class(ptr);
            var name = ClassFullName(klass);

            // object 欄位裡的字串與裝箱數值
            switch (name)
            {
                case "System.String": return IL2CPP.Il2CppStringToManaged(ptr);
                case "System.Int32": return Unbox<int>(ptr);
                case "System.Int64": return Unbox<long>(ptr);
                case "System.Single": return Unbox<float>(ptr);
                case "System.Double": return Unbox<double>(ptr);
                case "System.Boolean": return Unbox<bool>(ptr);
                case "System.Int16": return Unbox<short>(ptr);
                case "System.Byte": return Unbox<byte>(ptr);
                case "System.UInt32": return Unbox<uint>(ptr);
            }

            var actual = ManagedType(klass, name);
            if (actual == null || actual == o.GetType() || !o.GetType().IsAssignableFrom(actual)) return o;
            try { return Activator.CreateInstance(actual, ptr); }
            catch { return o; }
        }

        private static unsafe T Unbox<T>(IntPtr obj) where T : unmanaged
        {
            return *(T*)IL2CPP.il2cpp_object_unbox(obj);
        }

        private static string ClassFullName(IntPtr klass)
        {
            var name = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_name(klass)) ?? "";
            var declaring = IL2CPP.il2cpp_class_get_declaring_type(klass);
            if (declaring != IntPtr.Zero) return ClassFullName(declaring) + "+" + name;
            var ns = Marshal.PtrToStringAnsi(IL2CPP.il2cpp_class_get_namespace(klass)) ?? "";
            return ns.Length > 0 ? ns + "." + name : name;
        }

        private static Type ManagedType(IntPtr klass, string name)
        {
            Type t;
            if (ClassToType.TryGetValue(klass, out t)) return t;
            t = Inspector.FindType(name);
            ClassToType[klass] = t;
            return t;
        }

        // ------------------------------------------------------------ 集合（鴨子型別）

        public static bool IsUnityObject(Type t)
        {
            for (var x = t; x != null; x = x.BaseType)
                if (x.FullName == "UnityEngine.Object") return true;
            return false;
        }

        private static readonly Dictionary<Type, int> ListLike = new Dictionary<Type, int>();

        public static bool IsListLike(Type t)
        {
            int r;
            if (ListLike.TryGetValue(t, out r)) return r == 1;
            var get = t.GetMethod("get_Item", new[] { typeof(int) });
            var ok = get != null && (t.GetProperty("Count") != null || t.GetProperty("Length") != null) && t.GetMethod("ContainsKey") == null;
            ListLike[t] = ok ? 1 : 0;
            return ok;
        }

        public static bool IsDictLike(Type t)
        {
            return t.GetMethod("ContainsKey") != null && t.GetProperty("Keys") != null;
        }

        public static bool IsPlainEnumerable(Type t)
        {
            var full = t.FullName ?? "";
            if (full.StartsWith("Il2CppSystem.Collections")) return t.GetMethod("GetEnumerator", Type.EmptyTypes) != null;
            var asm = t.Assembly.GetName().Name;
            return asm == "System.Private.CoreLib" || asm.StartsWith("System");
        }

        public static int CollectionCount(object v)
        {
            var t = v.GetType();
            var p = t.GetProperty("Count") ?? t.GetProperty("Length");
            return p != null ? Convert.ToInt32(p.GetValue(v, null)) : 0;
        }

        public static object ListGet(object list, int i)
        {
            return list.GetType().GetMethod("get_Item", new[] { typeof(int) }).Invoke(list, new object[] { i });
        }

        public static void ListSet(object list, int i, object value)
        {
            var t = list.GetType();
            var set = t.GetMethods().FirstOrDefault(m => m.Name == "set_Item" && m.GetParameters().Length == 2 && m.GetParameters()[0].ParameterType == typeof(int));
            if (set == null) throw new InvalidOperationException("清單是唯讀");
            set.Invoke(list, new[] { (object)i, Inspector.ConvertTo(value, set.GetParameters()[1].ParameterType) ?? value });
        }

        public static IEnumerable<KeyValuePair<object, object>> DictEntries(object dict)
        {
            var t = dict.GetType();
            var keys = t.GetProperty("Keys").GetValue(dict, null);
            var getItem = t.GetMethods().FirstOrDefault(m => m.Name == "get_Item" && m.GetParameters().Length == 1);
            foreach (var k in EnumerateDuck(keys))
            {
                object v;
                try { v = getItem.Invoke(dict, new[] { k }); } catch { v = null; }
                yield return new KeyValuePair<object, object>(k, v);
            }
        }

        public static void DictSet(object dict, object key, object value)
        {
            var set = dict.GetType().GetMethods().FirstOrDefault(m => m.Name == "set_Item" && m.GetParameters().Length == 2);
            if (set == null) throw new InvalidOperationException("字典是唯讀");
            set.Invoke(dict, new[] { key, Inspector.ConvertTo(value, set.GetParameters()[1].ParameterType) ?? value });
        }

        public static IEnumerable<object> EnumerateDuck(object v)
        {
            var e = v as IEnumerable;
            if (e != null) { foreach (var x in e) yield return x; yield break; }
            var getEnum = v.GetType().GetMethod("GetEnumerator", Type.EmptyTypes);
            if (getEnum == null) yield break;
            var it = getEnum.Invoke(v, null);
            var moveNext = it.GetType().GetMethod("MoveNext", Type.EmptyTypes);
            var current = it.GetType().GetProperty("Current");
            int guard = 0;
            while ((bool)moveNext.Invoke(it, null) && guard++ < 100000) yield return current.GetValue(it, null);
        }

        // ------------------------------------------------------------ Unity 物件

        private static MethodInfo _findAll;

        public static IEnumerable<object> FindObjects(Type type)
        {
            if (!IsUnityObject(type)) return new object[0];
            if (_findAll == null)
            {
                var resources = Inspector.FindType("UnityEngine.Resources");
                _findAll = resources == null ? null : resources.GetMethods(BindingFlags.Public | BindingFlags.Static)
                    .FirstOrDefault(m => m.Name == "FindObjectsOfTypeAll" && m.GetParameters().Length == 1 && !m.IsGenericMethod);
            }
            if (_findAll == null) return new object[0];
            // Il2CppType.From 回傳 Il2CppSystem.Type（遊戲產生的組件），用反射呼叫避免編譯期相依
            var from = typeof(Il2CppType).GetMethod("From", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Type) }, null);
            var il2Type = from.Invoke(null, new object[] { type });
            var arr = _findAll.Invoke(null, new object[] { il2Type });
            return EnumerateDuck(arr).Select(Normalize).Where(o => o != null && type.IsAssignableFrom(o.GetType())).ToList();
        }

        public static IEnumerable<object> SceneObjects()
        {
            var mb = Inspector.FindType("UnityEngine.MonoBehaviour");
            var so = Inspector.FindType("UnityEngine.ScriptableObject");
            var list = new List<object>();
            if (mb != null) list.AddRange(FindObjects(mb));
            if (so != null) list.AddRange(FindObjects(so));
            return list;
        }

        public static long InstanceId(object o)
        {
            try { return Convert.ToInt64(o.GetType().GetMethod("GetInstanceID", Type.EmptyTypes).Invoke(o, null)); }
            catch { return 0; }
        }

        public static string ObjectName(object o)
        {
            try
            {
                var p = o.GetType().GetProperty("name");
                return p != null ? Convert.ToString(p.GetValue(o, null)) : Convert.ToString(o);
            }
            catch { return "?"; }
        }

        public static bool SameObject(object a, object b)
        {
            if (ReferenceEquals(a, b)) return true;
            var x = a as Il2CppObjectBase;
            var y = b as Il2CppObjectBase;
            if (x == null || y == null) return false;
            try { return x.Pointer == y.Pointer; } catch { return false; }
        }

        public static int IdentityHash(object o)
        {
            var b = o as Il2CppObjectBase;
            if (b != null) { try { return b.Pointer.GetHashCode(); } catch { } }
            return RuntimeHelpers.GetHashCode(o);
        }
    }
}
#endif
