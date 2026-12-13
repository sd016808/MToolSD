#if !IL2CPP
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace MToolSD.Agent
{
    /// <summary>Unity Mono：遊戲型別就是真正的 .NET 型別，直接用欄位反射。</summary>
    internal static class Runtime
    {
        public static bool IsInfraType(Type t)
        {
            if (t == typeof(object) || t == typeof(ValueType)) return true;
            var ns = t.Namespace ?? "";
            return ns.StartsWith("UnityEngine") || ns.StartsWith("System") || ns.StartsWith("Unity.");
        }

        public static IEnumerable<Inspector.Member> DeclaredMembers(Type t, BindingFlags flags, bool isStatic)
        {
            foreach (var f in t.GetFields(flags))
            {
                if (f.IsLiteral) continue;
                if (f.Name.IndexOf('<') >= 0 && !f.Name.EndsWith(">k__BackingField")) continue;
                var ft = f.FieldType;
                if (typeof(Delegate).IsAssignableFrom(ft) || ft == typeof(IntPtr) || ft.IsPointer) continue;
                var field = f;
                yield return new Inspector.Member
                {
                    Name = f.Name,
                    Type = ft,
                    Get = o => field.GetValue(o),
                    Set = (o, v) => field.SetValue(o, v),
                };
            }
        }

        public static object Normalize(object o) { return o; }

        public static bool IsUnityObject(Type t) { return typeof(UnityEngine.Object).IsAssignableFrom(t); }

        public static bool IsListLike(Type t) { return false; }
        public static bool IsDictLike(Type t) { return false; }

        public static bool IsPlainEnumerable(Type t)
        {
            var asm = t.Assembly.GetName().Name;
            return asm == "mscorlib" || asm.StartsWith("System") || asm == "netstandard";
        }

        public static int CollectionCount(object v)
        {
            var c = v as ICollection;
            if (c != null) return c.Count;
            var p = v.GetType().GetProperty("Count");
            return p != null ? Convert.ToInt32(p.GetValue(v, null)) : 0;
        }

        public static object ListGet(object list, int i) { throw new NotSupportedException(); }
        public static void ListSet(object list, int i, object value) { throw new NotSupportedException(); }
        public static IEnumerable<KeyValuePair<object, object>> DictEntries(object dict) { yield break; }

        public static void DictSet(object dict, object key, object value) { ((IDictionary)dict)[key] = value; }

        public static IEnumerable<object> EnumerateDuck(object v) { yield break; }

        public static IEnumerable<object> SceneObjects()
        {
            foreach (var o in UnityEngine.Resources.FindObjectsOfTypeAll(typeof(UnityEngine.MonoBehaviour))) yield return o;
            foreach (var o in UnityEngine.Resources.FindObjectsOfTypeAll(typeof(UnityEngine.ScriptableObject))) yield return o;
        }

        public static IEnumerable<object> FindObjects(Type type)
        {
            if (!IsUnityObject(type)) yield break;
            foreach (var o in UnityEngine.Resources.FindObjectsOfTypeAll(type)) yield return o;
        }

        public static long InstanceId(object o)
        {
            var u = o as UnityEngine.Object;
            return u != null ? u.GetInstanceID() : 0;
        }

        public static string ObjectName(object o)
        {
            var u = o as UnityEngine.Object;
            try { return u != null ? u.name : Convert.ToString(o); } catch { return "?"; }
        }

        public static bool SameObject(object a, object b) { return ReferenceEquals(a, b); }
        public static int IdentityHash(object o) { return RuntimeHelpers.GetHashCode(o); }
    }
}
#endif
