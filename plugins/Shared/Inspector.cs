using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text;

namespace MToolSD.Agent
{
    /// <summary>
    /// 遊戲內物件瀏覽／dump／寫回。
    ///
    /// 路徑（path）是 JSON 陣列：
    ///   [{"static":"Game.PlayerData"}, "inventory", {"i":3}, "count"]
    ///   [{"obj":"Game.Player","id":12345}, "hp"]
    ///   字串 = 成員名稱；{"i":n} = 清單索引；{"k":"key"} = 字典鍵
    ///
    /// Mono 與 IL2CPP 共用；差異集中在 Runtime 類別（Il2Cpp 以 IL2CPP 條件編譯）。
    /// </summary>
    public static class Inspector
    {
        public const int MaxCollectionItems = 1000;

        // ------------------------------------------------------------ 型別與成員

        private static readonly string[] ExcludedAssemblyPrefixes =
        {
            "System", "Mono.", "mscorlib", "netstandard", "Microsoft.", "UnityEngine", "Unity.", "BepInEx", "0Harmony", "Harmony",
            "MonoMod", "Il2CppInterop", "Il2Cppmscorlib", "Il2CppSystem", "Il2CppMono", "MToolSD", "XUnity", "Newtonsoft", "DOTween",
            "Cpp2IL", "AsmResolver", "Iced", "SemanticVersioning", "Mono.Cecil", "__Generated", "UniTask", "Rewired", "Sirenix",
            "LibCpp2IL", "Disarm", "Gee.External", "StableNameDotNet", "WasmDisassembler", "UniRx", "ICSharpCode", "I18N",
            "Il2CppUnity", "Il2CppDOTween", "Il2CppNewtonsoft", "Il2CppSirenix", "Il2CppRewired", "Il2CppUniTask", "Il2CppUniRx",
            "Purchasing", "Steamworks", "com.rlabrecque", "Facepunch", "Cinemachine", "Coffee", "Lean", "Spine",
        };

        private static List<Type> _gameTypes;
        private static readonly Dictionary<string, Type> _typeByName = new Dictionary<string, Type>(StringComparer.Ordinal);
        private static readonly Dictionary<Type, List<Member>> _instanceMembers = new Dictionary<Type, List<Member>>();
        private static readonly Dictionary<Type, List<Member>> _staticMembers = new Dictionary<Type, List<Member>>();

        public static bool IsGameAssembly(Assembly asm)
        {
            string name;
            try { name = asm.GetName().Name; } catch { return false; }
            if (asm.IsDynamic) return false;
            foreach (var p in ExcludedAssemblyPrefixes)
                if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        public static IEnumerable<Type> SafeTypes(Assembly asm)
        {
            try { return asm.GetTypes(); }
            catch (ReflectionTypeLoadException e) { return e.Types.Where(t => t != null); }
            catch { return new Type[0]; }
        }

        public static List<Type> GameTypes()
        {
            if (_gameTypes != null) return _gameTypes;
            var list = new List<Type>();
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!IsGameAssembly(asm)) continue;
                foreach (var t in SafeTypes(asm))
                {
                    if (t == null || t.FullName == null) continue;
                    if (t.FullName.IndexOf('<') >= 0 || t.IsInterface || t.ContainsGenericParameters) continue;
                    if (typeof(Delegate).IsAssignableFrom(t)) continue;
                    list.Add(t);
                }
            }
            _gameTypes = list;
            return list;
        }

        public static Type FindType(string fullName)
        {
            if (string.IsNullOrEmpty(fullName)) return null;
            Type t;
            if (_typeByName.TryGetValue(fullName, out t)) return t;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try { t = asm.GetType(fullName, false); } catch { t = null; }
                if (t != null) break;
            }
            if (t == null)
            {
                // IL2CPP 的代理型別：系統命名空間會加上 Il2Cpp 前綴
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    try { t = asm.GetType("Il2Cpp" + fullName, false); } catch { t = null; }
                    if (t != null) break;
                }
            }
            _typeByName[fullName] = t;
            return t;
        }

        public sealed class Member
        {
            public string Name;
            public Type Type;
            public Func<object, object> Get;
            public Action<object, object> Set;
        }

        private static readonly string[] SingletonNames = { "Instance", "instance", "_instance", "I", "Singleton", "singleton", "Current", "current", "Inst", "inst", "Main", "main", "S" };

        public static List<Member> Members(Type type, bool isStatic)
        {
            var cache = isStatic ? _staticMembers : _instanceMembers;
            List<Member> list;
            if (cache.TryGetValue(type, out list)) return list;
            list = new List<Member>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly | (isStatic ? BindingFlags.Static : BindingFlags.Instance);

            // 由子類別往上走到引擎／系統基底類別為止
            for (var t = type; t != null && ((t == type && type.IsValueType) || !Runtime.IsInfraType(t)); t = isStatic ? null : t.BaseType)
            {
                foreach (var m in Runtime.DeclaredMembers(t, flags, isStatic))
                {
                    if (!seen.Add(m.Name)) continue;
                    list.Add(m);
                }
                foreach (var p in t.GetProperties(flags))
                {
                    // 靜態的單例屬性（GameManager.Instance）是最重要的入口
                    if (!isStatic || Array.IndexOf(SingletonNames, p.Name) < 0) continue;
                    if (p.GetIndexParameters().Length > 0 || !p.CanRead || seen.Contains(p.Name)) continue;
                    var prop = p;
                    seen.Add(p.Name);
                    list.Add(new Member { Name = p.Name, Type = p.PropertyType, Get = o => prop.GetValue(o, null), Set = null });
                }
            }
            cache[type] = list;
            return list;
        }

        public static string CleanName(string name)
        {
            // <Gold>k__BackingField（Mono）/ _Gold_k__BackingField（IL2CPP）→ Gold
            if (name.StartsWith("<") && name.EndsWith(">k__BackingField")) return name.Substring(1, name.Length - 17);
            if (name.StartsWith("_") && name.EndsWith("_k__BackingField")) return name.Substring(1, name.Length - 17);
            return name;
        }

        public static bool IsSimple(Type t)
        {
            if (t == null) return false;
            if (t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal)) return true;
            var u = Nullable.GetUnderlyingType(t);
            return u != null && IsSimple(u);
        }

        // ------------------------------------------------------------ 集合判斷（同時支援 .NET 與 Il2CppSystem 的集合）

        public enum Kind { Null, Value, Object, List, Dict, Set, UnityRef }

        public static Kind KindOf(object v)
        {
            if (v == null) return Kind.Null;
            var t = v.GetType();
            if (IsSimple(t)) return Kind.Value;
            if (v is IDictionary || Runtime.IsDictLike(t)) return Kind.Dict;
            if (v is IList || Runtime.IsListLike(t)) return Kind.List;
            if (Runtime.IsUnityObject(t) && !IsGameAssembly(t.Assembly)) return Kind.UnityRef;
            if (v is IEnumerable && !(v is string) && Runtime.IsPlainEnumerable(t)) return Kind.Set;
            return Kind.Object;
        }

        public static int Count(object v)
        {
            var l = v as ICollection;
            if (l != null) return l.Count;
            return Runtime.CollectionCount(v);
        }

        public static object ListGet(object list, int i)
        {
            var l = list as IList;
            if (l != null) return l[i];
            return Runtime.ListGet(list, i);
        }

        public static void ListSet(object list, int i, object value)
        {
            var l = list as IList;
            if (l != null) { l[i] = value; return; }
            Runtime.ListSet(list, i, value);
        }

        public static Type ElementType(object list)
        {
            var t = list.GetType();
            if (t.IsArray) return t.GetElementType();
            foreach (var arg in GenericArgs(t)) return arg;
            return typeof(object);
        }

        private static IEnumerable<Type> GenericArgs(Type t)
        {
            for (var x = t; x != null; x = x.BaseType)
                if (x.IsGenericType) return x.GetGenericArguments();
            return new Type[0];
        }

        public static IEnumerable<KeyValuePair<object, object>> DictEntries(object dict)
        {
            var d = dict as IDictionary;
            if (d != null)
            {
                foreach (DictionaryEntry e in d) yield return new KeyValuePair<object, object>(e.Key, e.Value);
                yield break;
            }
            foreach (var kv in Runtime.DictEntries(dict)) yield return kv;
        }

        public static IEnumerable<object> Enumerate(object v)
        {
            var e = v as IEnumerable;
            if (e != null) { foreach (var x in e) yield return x; yield break; }
            foreach (var x in Runtime.EnumerateDuck(v)) yield return x;
        }

        // ------------------------------------------------------------ 根節點

        public sealed class StaticHolder
        {
            public Type Type;
            public StaticHolder(Type t) { Type = t; }
        }

        public static object Roots(string filter)
        {
            var statics = new List<object>();
            var singletons = new List<object>();
            foreach (var t in GameTypes())
            {
                if (t.IsEnum || t.IsGenericTypeDefinition) continue;
                if (!string.IsNullOrEmpty(filter) && t.FullName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                List<Member> members;
                try { members = Members(t, true); } catch { continue; }
                if (members.Count == 0) continue;
                var isSingleton = members.Any(m => Array.IndexOf(SingletonNames, m.Name) >= 0 || CleanName(m.Name) == "Instance");
                var entry = new OrderedMap();
                entry["type"] = t.FullName;
                entry["members"] = members.Count;
                if (isSingleton) singletons.Add(entry); else statics.Add(entry);
            }

            var scene = new List<object>();
            foreach (var group in Runtime.SceneObjects().GroupBy(o => o.GetType()))
            {
                var t = group.Key;
                if (!IsGameAssembly(t.Assembly)) continue;
                if (!string.IsNullOrEmpty(filter) && t.FullName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0) continue;
                var entry = new OrderedMap();
                entry["type"] = t.FullName;
                var ids = new List<object>();
                foreach (var o in group.Take(200))
                {
                    var item = new OrderedMap();
                    item["id"] = Runtime.InstanceId(o);
                    item["name"] = Runtime.ObjectName(o);
                    ids.Add(item);
                }
                entry["instances"] = ids;
                scene.Add(entry);
            }

            var result = new OrderedMap();
            result["singletons"] = singletons;
            result["scene"] = scene;
            result["statics"] = statics;
            return result;
        }

        // ------------------------------------------------------------ 路徑解析

        /// <summary>可讀可寫的位置。值型別（struct）寫回時要一路寫回父層。</summary>
        public sealed class Slot
        {
            public string Name;
            public Type DeclaredType;
            public Func<object> Get;
            public Action<object> Set;
        }

        public static Slot Resolve(List<object> path)
        {
            if (path == null || path.Count == 0) throw new ArgumentException("路徑是空的");
            var root = path[0] as OrderedMap;
            if (root == null) throw new ArgumentException("路徑第一段必須是 {\"static\":…} 或 {\"obj\":…}");
            Slot slot;
            var staticName = root.GetString("static");
            if (staticName != null)
            {
                var type = FindType(staticName);
                if (type == null) throw new InvalidOperationException("找不到型別 " + staticName);
                var holder = new StaticHolder(type);
                slot = new Slot { Name = type.Name, DeclaredType = typeof(StaticHolder), Get = () => holder };
            }
            else
            {
                var typeName = root.GetString("obj");
                var id = root.GetLong("id", 0);
                var type = FindType(typeName);
                if (type == null) throw new InvalidOperationException("找不到型別 " + typeName);
                slot = new Slot
                {
                    Name = type.Name,
                    DeclaredType = type,
                    Get = () =>
                    {
                        foreach (var o in Runtime.FindObjects(type))
                            if (Runtime.InstanceId(o) == id) return o;
                        throw new InvalidOperationException("物件已不存在（場景可能切換了），請重新整理");
                    },
                };
            }
            for (int i = 1; i < path.Count; i++) slot = Child(slot, path[i]);
            return slot;
        }

        public static Slot Child(Slot parent, object seg)
        {
            var map = seg as OrderedMap;
            if (map != null && map.ContainsKey("i"))
            {
                var index = (int)map.GetLong("i", 0);
                return new Slot
                {
                    Name = "[" + index + "]",
                    DeclaredType = ElementType(parent.Get()),
                    Get = () => ListGet(parent.Get(), index),
                    Set = v => ListSet(parent.Get(), index, v),
                };
            }
            if (map != null && map.ContainsKey("k"))
            {
                var key = map.GetString("k");
                return new Slot
                {
                    Name = key,
                    DeclaredType = typeof(object),
                    Get = () =>
                    {
                        foreach (var kv in DictEntries(parent.Get()))
                            if (KeyText(kv.Key) == key) return kv.Value;
                        throw new KeyNotFoundException("字典沒有鍵 " + key);
                    },
                    Set = v =>
                    {
                        var dict = parent.Get();
                        foreach (var kv in DictEntries(dict))
                            if (KeyText(kv.Key) == key) { Runtime.DictSet(dict, kv.Key, v); return; }
                    },
                };
            }

            var name = seg as string;
            if (name == null) throw new ArgumentException("無法辨識的路徑段");
            var owner = parent.Get();
            if (owner == null) throw new InvalidOperationException(parent.Name + " 是 null");
            var holder = owner as StaticHolder;
            var members = holder != null ? Members(holder.Type, true) : Members(owner.GetType(), false);
            var member = members.FirstOrDefault(m => m.Name == name) ?? members.FirstOrDefault(m => CleanName(m.Name) == name);
            if (member == null) throw new MissingMemberException(owner.GetType().Name, name);
            return new Slot
            {
                Name = CleanName(member.Name),
                DeclaredType = member.Type,
                Get = () =>
                {
                    var o = parent.Get();
                    return Runtime.Normalize(member.Get(o is StaticHolder ? null : o));
                },
                Set = member.Set == null ? (Action<object>)null : v =>
                {
                    var o = parent.Get();
                    member.Set(o is StaticHolder ? null : o, v);
                    // struct 是複本：改完要寫回父層
                    if (o != null && !(o is StaticHolder) && o.GetType().IsValueType && parent.Set != null) parent.Set(o);
                },
            };
        }

        public static string KeyText(object key)
        {
            if (key == null) return "null";
            return Convert.ToString(key, CultureInfo.InvariantCulture);
        }

        // ------------------------------------------------------------ 子節點（樹狀瀏覽）

        public static List<object> Children(Slot slot)
        {
            var value = slot.Get();
            var list = new List<object>();
            switch (KindOf(value))
            {
                case Kind.List:
                {
                    var n = Math.Min(Count(value), MaxCollectionItems);
                    for (int i = 0; i < n; i++)
                    {
                        object item;
                        try { item = Runtime.Normalize(ListGet(value, i)); } catch (Exception ex) { item = "<" + ex.Message + ">"; }
                        var seg = new OrderedMap();
                        seg["i"] = (long)i;
                        list.Add(Node("[" + i + "]", seg, ElementType(value), item, true));
                    }
                    break;
                }
                case Kind.Dict:
                {
                    int n = 0;
                    foreach (var kv in DictEntries(value))
                    {
                        if (n++ >= MaxCollectionItems) break;
                        var seg = new OrderedMap();
                        seg["k"] = KeyText(kv.Key);
                        list.Add(Node(KeyText(kv.Key), seg, typeof(object), Runtime.Normalize(kv.Value), true));
                    }
                    break;
                }
                case Kind.Set:
                {
                    int n = 0;
                    foreach (var item in Enumerate(value))
                    {
                        if (n >= MaxCollectionItems) break;
                        list.Add(Node("[" + n + "]", null, typeof(object), Runtime.Normalize(item), false));
                        n++;
                    }
                    break;
                }
                case Kind.Object:
                {
                    var holder = value as StaticHolder;
                    var members = holder != null ? Members(holder.Type, true) : Members(value.GetType(), false);
                    foreach (var m in members)
                    {
                        object v;
                        try { v = Runtime.Normalize(m.Get(holder != null ? null : value)); }
                        catch (Exception ex) { v = "<讀取失敗：" + Inner(ex).Message + ">"; }
                        list.Add(Node(CleanName(m.Name), m.Name, m.Type, v, m.Set != null));
                    }
                    break;
                }
            }
            return list;
        }

        private static OrderedMap Node(string name, object seg, Type declared, object value, bool writable)
        {
            var node = new OrderedMap();
            node["name"] = name;
            if (seg != null) node["seg"] = seg;
            var kind = KindOf(value);
            node["type"] = TypeName(value != null ? value.GetType() : declared);
            node["kind"] = kind.ToString().ToLowerInvariant();
            if (kind == Kind.Value)
            {
                node["value"] = ToJsonValue(value);
                if (value.GetType().IsEnum) node["enum"] = Enum.GetNames(value.GetType());
                node["editable"] = writable;
            }
            else if (kind == Kind.List || kind == Kind.Dict || kind == Kind.Set)
            {
                try { node["count"] = (long)Count(value); } catch { }
            }
            else if (kind == Kind.UnityRef)
            {
                node["value"] = Runtime.ObjectName(value);
            }
            return node;
        }

        public static string TypeName(Type t)
        {
            if (t == null) return "?";
            if (!t.IsGenericType) return t.Name;
            var name = t.Name;
            var tick = name.IndexOf('`');
            if (tick > 0) name = name.Substring(0, tick);
            return name + "<" + string.Join(",", t.GetGenericArguments().Select(TypeName).ToArray()) + ">";
        }

        private static Exception Inner(Exception ex)
        {
            while (ex is TargetInvocationException && ex.InnerException != null) ex = ex.InnerException;
            return ex;
        }

        // ------------------------------------------------------------ Dump（物件 → JSON）

        public static object Dump(Slot slot, int depth)
        {
            var visited = new HashSet<object>(ReferenceComparer.Instance);
            return DumpValue(slot.Get(), depth, visited);
        }

        private static object ToJsonValue(object v)
        {
            if (v == null) return null;
            var t = v.GetType();
            if (t.IsEnum) return v.ToString();
            if (v is char) return v.ToString();
            if (v is float) return (double)(float)v;
            return v;
        }

        private static object DumpValue(object value, int depth, HashSet<object> visited)
        {
            value = Runtime.Normalize(value);
            var kind = KindOf(value);
            if (kind == Kind.Null) return null;
            if (kind == Kind.Value) return ToJsonValue(value);
            if (kind == Kind.UnityRef) return "<" + TypeName(value.GetType()) + " " + Runtime.ObjectName(value) + ">";
            if (depth <= 0) return More(value);
            if (!value.GetType().IsValueType && !visited.Add(value)) return Ref(value);

            switch (kind)
            {
                case Kind.List:
                case Kind.Set:
                {
                    var list = new List<object>();
                    int n = 0;
                    foreach (var item in kind == Kind.List ? ListItems(value) : Enumerate(value))
                    {
                        if (n++ >= MaxCollectionItems) { list.Add("<還有更多項目>"); break; }
                        list.Add(DumpValue(item, depth - 1, visited));
                    }
                    return list;
                }
                case Kind.Dict:
                {
                    var map = new OrderedMap();
                    int n = 0;
                    foreach (var kv in DictEntries(value))
                    {
                        if (n++ >= MaxCollectionItems) break;
                        map[KeyText(kv.Key)] = DumpValue(kv.Value, depth - 1, visited);
                    }
                    return map;
                }
                default:
                {
                    var map = new OrderedMap();
                    var holder = value as StaticHolder;
                    var members = holder != null ? Members(holder.Type, true) : Members(value.GetType(), false);
                    foreach (var m in members)
                    {
                        object v;
                        try { v = m.Get(holder != null ? null : value); }
                        catch { continue; }
                        if (v is Delegate) continue;
                        map[CleanName(m.Name)] = DumpValue(v, depth - 1, visited);
                    }
                    return map;
                }
            }
        }

        private static IEnumerable<object> ListItems(object list)
        {
            var n = Count(list);
            for (int i = 0; i < n; i++)
            {
                object v;
                try { v = ListGet(list, i); } catch { v = null; }
                yield return v;
            }
        }

        private static OrderedMap More(object value)
        {
            var m = new OrderedMap();
            m["$more"] = TypeName(value.GetType());
            return m;
        }

        private static OrderedMap Ref(object value)
        {
            var m = new OrderedMap();
            m["$ref"] = TypeName(value.GetType());
            return m;
        }

        // ------------------------------------------------------------ Apply（JSON → 物件，只寫有變的欄位）

        public sealed class ApplyReport
        {
            public int Changed;
            public List<string> Errors = new List<string>();
        }

        public static ApplyReport Apply(Slot slot, object json)
        {
            var report = new ApplyReport();
            ApplyValue(slot, json, report, slot.Name, 0);
            return report;
        }

        private static void ApplyValue(Slot slot, object json, ApplyReport report, string where, int depth)
        {
            if (depth > 64) return;
            var jmap = json as OrderedMap;
            if (jmap != null && (jmap.ContainsKey("$more") || jmap.ContainsKey("$ref"))) return; // dump 時被截斷的節點

            object current;
            try { current = slot.Get(); }
            catch (Exception ex) { report.Errors.Add(where + "：" + Inner(ex).Message); return; }

            var targetType = current != null ? current.GetType() : slot.DeclaredType;
            if (IsSimple(targetType) || (current == null && (json == null || json is string || json is bool || json is long || json is double)))
            {
                if (json is OrderedMap || json is List<object>) return;
                if (slot.Set == null) { if (!SameValue(current, json)) report.Errors.Add(where + "：唯讀"); return; }
                if (SameValue(current, json)) return;
                try
                {
                    slot.Set(ConvertTo(json, targetType));
                    report.Changed++;
                }
                catch (Exception ex) { report.Errors.Add(where + "：" + Inner(ex).Message); }
                return;
            }

            var kind = KindOf(current);
            if (kind == Kind.Null || kind == Kind.UnityRef || kind == Kind.Set) return;

            var jlist = json as List<object>;
            if (kind == Kind.List && jlist != null)
            {
                var n = Math.Min(Count(current), jlist.Count);
                for (int i = 0; i < n; i++)
                {
                    var seg = new OrderedMap();
                    seg["i"] = (long)i;
                    ApplyValue(Child(FixedSlot(slot, current), seg), jlist[i], report, where + "[" + i + "]", depth + 1);
                }
                if (jlist.Count != Count(current)) report.Errors.Add(where + "：只能修改既有項目，不能增減數量");
                return;
            }
            if (jmap == null) return;

            if (kind == Kind.Dict)
            {
                foreach (var kv in jmap)
                {
                    var seg = new OrderedMap();
                    seg["k"] = kv.Key;
                    ApplyValue(Child(FixedSlot(slot, current), seg), kv.Value, report, where + "." + kv.Key, depth + 1);
                }
                return;
            }

            // 一般物件：值型別要整個讀出來、改完再寫回，所以子層用 slot 本身（會觸發寫回）
            var parent = current.GetType().IsValueType ? StructSlot(slot, current) : FixedSlot(slot, current);
            foreach (var kv in jmap)
            {
                if (kv.Key.StartsWith("$")) continue;
                Slot child;
                try { child = Child(parent, kv.Key); }
                catch (Exception ex) { report.Errors.Add(where + "." + kv.Key + "：" + Inner(ex).Message); continue; }
                ApplyValue(child, kv.Value, report, where + "." + kv.Key, depth + 1);
            }
            if (current.GetType().IsValueType && slot.Set != null) slot.Set(parent.Get());
        }

        /// <summary>參考型別：已經拿到物件就固定住，避免每個子欄位都重走一次路徑</summary>
        private static Slot FixedSlot(Slot slot, object current)
        {
            return new Slot { Name = slot.Name, DeclaredType = slot.DeclaredType, Get = () => current, Set = slot.Set };
        }

        /// <summary>struct：用同一個 box 累積修改，最後一次寫回</summary>
        private static Slot StructSlot(Slot slot, object boxed)
        {
            return new Slot { Name = slot.Name, DeclaredType = slot.DeclaredType, Get = () => boxed, Set = v => { } };
        }

        private static bool SameValue(object current, object json)
        {
            if (current == null) return json == null;
            if (json == null) return false;
            var t = current.GetType();
            if (t.IsEnum) return current.ToString() == Convert.ToString(json, CultureInfo.InvariantCulture)
                                  || (IsNumber(json) && Convert.ToInt64(current, CultureInfo.InvariantCulture) == Convert.ToInt64(json, CultureInfo.InvariantCulture));
            if (current is bool && json is bool) return (bool)current == (bool)json;
            if (IsNumber(current) && IsNumber(json))
            {
                var a = Convert.ToDouble(current, CultureInfo.InvariantCulture);
                var b = Convert.ToDouble(json, CultureInfo.InvariantCulture);
                return current is float ? Math.Abs(a - b) < 1e-6 * Math.Max(1, Math.Abs(a)) : a == b;
            }
            return Convert.ToString(current, CultureInfo.InvariantCulture) == Convert.ToString(json, CultureInfo.InvariantCulture);
        }

        private static bool IsNumber(object v)
        {
            return v is sbyte || v is byte || v is short || v is ushort || v is int || v is uint || v is long || v is ulong
                   || v is float || v is double || v is decimal;
        }

        public static object ConvertTo(object json, Type type)
        {
            if (json == null) return null;
            var u = Nullable.GetUnderlyingType(type);
            if (u != null) type = u;
            if (type == typeof(string) || type == typeof(object)) return Convert.ToString(json, CultureInfo.InvariantCulture);
            if (type.IsEnum)
            {
                if (IsNumber(json)) return Enum.ToObject(type, Convert.ToInt64(json, CultureInfo.InvariantCulture));
                return Enum.Parse(type, Convert.ToString(json, CultureInfo.InvariantCulture), true);
            }
            if (type == typeof(bool))
            {
                if (json is bool) return json;
                var s = Convert.ToString(json, CultureInfo.InvariantCulture);
                return s == "1" || s.Equals("true", StringComparison.OrdinalIgnoreCase);
            }
            if (type == typeof(char)) return Convert.ToString(json, CultureInfo.InvariantCulture)[0];
            return Convert.ChangeType(json, type, CultureInfo.InvariantCulture);
        }

        public static int SetValue(Slot slot, object json)
        {
            if (slot.Set == null) throw new InvalidOperationException(slot.Name + " 是唯讀");
            var current = slot.Get();
            var type = current != null ? current.GetType() : slot.DeclaredType;
            slot.Set(ConvertTo(json, type));
            return 1;
        }

        // ------------------------------------------------------------ 搜尋（依名稱或數值）

        public static List<object> Find(string query, string mode, int maxDepth, int maxResults)
        {
            var results = new List<object>();
            var visited = new HashSet<object>(ReferenceComparer.Instance);
            var sw = Stopwatch.StartNew();
            var queue = new Queue<KeyValuePair<List<object>, object>>();
            double qNum;
            var isNum = double.TryParse(query, NumberStyles.Float, CultureInfo.InvariantCulture, out qNum);

            foreach (var t in GameTypes())
            {
                List<Member> ms;
                try { ms = Members(t, true); } catch { continue; }
                if (ms.Count == 0) continue;
                var root = new OrderedMap();
                root["static"] = t.FullName;
                queue.Enqueue(new KeyValuePair<List<object>, object>(new List<object> { root }, new StaticHolder(t)));
            }
            foreach (var o in Runtime.SceneObjects())
            {
                if (!IsGameAssembly(o.GetType().Assembly)) continue;
                var root = new OrderedMap();
                root["obj"] = o.GetType().FullName;
                root["id"] = Runtime.InstanceId(o);
                queue.Enqueue(new KeyValuePair<List<object>, object>(new List<object> { root }, o));
            }

            int nodes = 0;
            while (queue.Count > 0 && results.Count < maxResults && sw.ElapsedMilliseconds < 4000 && nodes < 300000)
            {
                var item = queue.Dequeue();
                var path = item.Key;
                var value = item.Value;
                if (path.Count > maxDepth + 1) continue;
                if (!(value is StaticHolder) && !value.GetType().IsValueType && !visited.Add(value)) continue;
                var holder = value as StaticHolder;
                var kind = holder != null ? Kind.Object : KindOf(value);

                IEnumerable<KeyValuePair<object, object>> children;
                if (kind == Kind.Object)
                {
                    var members = holder != null ? Members(holder.Type, true) : Members(value.GetType(), false);
                    children = members.Select(m =>
                    {
                        object v;
                        try { v = Runtime.Normalize(m.Get(holder != null ? null : value)); } catch { v = null; }
                        return new KeyValuePair<object, object>(m.Name, v);
                    }).ToList();
                }
                else if (kind == Kind.List)
                {
                    var n = Math.Min(Count(value), 2000);
                    var tmp = new List<KeyValuePair<object, object>>();
                    for (int i = 0; i < n; i++)
                    {
                        var seg = new OrderedMap();
                        seg["i"] = (long)i;
                        object v;
                        try { v = Runtime.Normalize(ListGet(value, i)); } catch { v = null; }
                        tmp.Add(new KeyValuePair<object, object>(seg, v));
                    }
                    children = tmp;
                }
                else if (kind == Kind.Dict)
                {
                    children = DictEntries(value).Take(2000).Select(kv =>
                    {
                        var seg = new OrderedMap();
                        seg["k"] = KeyText(kv.Key);
                        return new KeyValuePair<object, object>(seg, Runtime.Normalize(kv.Value));
                    }).ToList();
                }
                else continue;

                foreach (var child in children)
                {
                    nodes++;
                    var name = child.Key as string;
                    var display = name != null ? CleanName(name) : child.Key is OrderedMap && ((OrderedMap)child.Key).ContainsKey("i") ? "[" + ((OrderedMap)child.Key).GetLong("i", 0) + "]" : ((OrderedMap)child.Key).GetString("k");
                    var childPath = new List<object>(path) { name != null ? (object)display : child.Key };
                    var v = child.Value;
                    var ck = KindOf(v);
                    bool hit;
                    if (mode == "value")
                        hit = ck == Kind.Value && (isNum && IsNumber(v) ? Convert.ToDouble(v, CultureInfo.InvariantCulture) == qNum
                                                                        : Convert.ToString(ToJsonValue(v), CultureInfo.InvariantCulture) == query);
                    else
                        hit = display != null && display.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (hit)
                    {
                        var r = new OrderedMap();
                        r["path"] = childPath;
                        r["name"] = display;
                        r["type"] = TypeName(v != null ? v.GetType() : null);
                        r["kind"] = ck.ToString().ToLowerInvariant();
                        if (ck == Kind.Value) r["value"] = ToJsonValue(v);
                        results.Add(r);
                        if (results.Count >= maxResults) break;
                    }
                    if (ck == Kind.Object || ck == Kind.List || ck == Kind.Dict)
                        queue.Enqueue(new KeyValuePair<List<object>, object>(childPath, v));
                }
            }
            return results;
        }

        public sealed class ReferenceComparer : IEqualityComparer<object>
        {
            public static readonly ReferenceComparer Instance = new ReferenceComparer();
            public new bool Equals(object a, object b) { return Runtime.SameObject(a, b); }
            public int GetHashCode(object o) { return Runtime.IdentityHash(o); }
        }
    }
}
