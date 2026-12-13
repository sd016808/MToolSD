using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Collections;
using System.Runtime.CompilerServices;
using System.Net.Http;

namespace MToolSD.Tmp
{
    /// <summary>
    /// 補強 Unity IL2CPP 的 TextMeshPro 擷取：
    /// XUnity 對 TMP_Text.SetCharArray / SetText 的 hook 常因 IL2CPP 簽章不符而失敗，
    /// 這裡直接 hook 這些方法，讓 Dialogue System 之類的對話框也能被抓到。
    /// </summary>
    [BepInPlugin("mtoolsd.tmp", "MToolSD TMP Hook", "0.1.0")]
    public class Plugin : BasePlugin
    {
        internal static ManualLogSource Log;
        internal static string Dir;
        internal static string DictPath;
        internal static string CapturePath;
        internal static string AppliedPath;
        internal static string DialogueDbPath;
        internal static string AutoTranslatedPath;
        internal static string DebugPath;
        internal static string StartConversationPath;
        private static object CachedDatabase;
        private static readonly List<string> ConversationTitles = new List<string>();
        private static readonly HashSet<string> DebugSeen = new HashSet<string>(StringComparer.Ordinal);
        private static int DebugLines;

        private static readonly Dictionary<string, string> Dict = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Produced = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Captured = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> Pending = new List<string>();
        private static readonly List<string> Applied = new List<string>();
        private static readonly HashSet<string> AppliedSeen = new HashSet<string>(StringComparer.Ordinal);
        private static readonly Queue<string> RemoteQueue = new Queue<string>();
        private static readonly HashSet<string> RemoteQueued = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> AutoTranslated = new List<string>();
        private static bool DbDumped;
        private static int DbAttempts;
        private static DateTime DbNextTry = DateTime.MinValue;
        private static readonly object Gate = new object();
        private static string ServerUrl;
        private static long DictStamp;
        private static Timer Timer;
        private static Harmony HarmonyInst;
        private static bool DbHookInstalled;
        private static bool UiHooksInstalled;

        public override void Load()
        {
            Log = base.Log;
            Dir = Path.Combine(Paths.PluginPath, "MToolSD.Tmp");
            Directory.CreateDirectory(Dir);
            DictPath = Path.Combine(Dir, "translations.json");
            CapturePath = Path.Combine(Dir, "captured.jsonl");
            AppliedPath = Path.Combine(Dir, "applied.jsonl");
            DialogueDbPath = Path.Combine(Dir, "dialogue_db.jsonl");
            AutoTranslatedPath = Path.Combine(Dir, "auto_translated.jsonl");
            DebugPath = Path.Combine(Dir, "hook_debug.log");
            StartConversationPath = Path.Combine(Dir, "start_conversation.txt");

            LoadCaptured();
            ReloadDict();
            ReadServerUrl();
            var harmony = new Harmony("mtoolsd.tmp");
            var patched = PatchAll(harmony);
            HarmonyInst = harmony;
            TryInstallDbHook();
            Timer = new Timer(_ => Tick(), null, 2000, 2000);
            MToolSD.Agent.AgentServer.Start(Dir, "il2cpp", m => Log.LogInfo(m));
            Log.LogInfo("[MToolSD.Tmp] ready. patched=" + patched + " dict=" + Dict.Count);
        }

        private static Type FindType(string fullName)
        {
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                catch { continue; }
                foreach (var t in types)
                {
                    if (t.FullName == fullName) return t;
                }
            }
            return null;
        }

        private static int PatchAll(Harmony harmony)
        {
            var interop = Path.Combine(Paths.BepInExRootPath, "interop");
            if (Directory.Exists(interop))
            {
                foreach (var dll in Directory.GetFiles(interop, "*.dll"))
                {
                    try { Assembly.LoadFrom(dll); } catch { }
                }
            }

            var prefix = new HarmonyMethod(typeof(Plugin).GetMethod(nameof(ArgsPrefix), BindingFlags.Static | BindingFlags.NonPublic));
            int patched = 0;

            patched += PatchType(harmony, prefix, "TMPro.TMP_Text", new[] { "SetText", "SetCharArray", "set_text" });
            patched += PatchType(harmony, prefix, "TMPro.TextMeshProUGUI", new[] { "SetText", "SetCharArray", "set_text" });
            patched += PatchType(harmony, prefix, "UnityEngine.UI.Text", new[] { "set_text" });
            patched += PatchPostfix(harmony, "UnityEngine.TextAsset", "get_text", nameof(TextAssetPostfix));
            patched += PatchSimplePrefix(harmony, "UnityEngine.Time", "get_deltaTime", nameof(TimeTickPrefix));
            patched += TryPatchUiLayer(harmony, prefix);

            return patched;
        }

        /** Dialogue System 的 UI 層：在打字機／TextAnimator 之前就把字換掉，避免顯示到一半變空白。 */
        private static int TryPatchUiLayer(Harmony harmony, HarmonyMethod prefix)
        {
            int n = 0;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                catch { continue; }

                foreach (var type in types)
                {
                    var full = type.FullName;
                    if (full == null || !full.StartsWith("PixelCrushers.DialogueSystem.")) continue;

                    System.Reflection.MethodInfo[] methods;
                    try { methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly); }
                    catch { continue; }

                    foreach (var m in methods)
                    {
                        bool wanted;
                        if (m.Name == "SetFormattedText") wanted = true;
                        else if (m.Name == "set_text" && (type.Name == "UITextField" || type.Name == "StandardUIResponseButton")) wanted = true;
                        else if (m.Name == "SetText" && type.Name == "UITextField") wanted = true;
                        else continue;
                        if (!m.GetParameters().Any(p => p.ParameterType == typeof(string))) continue;

                        try
                        {
                            harmony.Patch(m, prefix: prefix);
                            n++;
                            Log.LogInfo("[MToolSD.Tmp] patched UI " + full + "." + m.Name);
                        }
                        catch { }
                    }
                }
            }
            if (n > 0) UiHooksInstalled = true;
            return n;
        }

        private static int PatchSimplePrefix(Harmony harmony, string typeName, string methodName, string prefixName)
        {
            var type = FindType(typeName);
            if (type == null) return 0;
            var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static, null, Type.EmptyTypes, null);
            if (method == null) return 0;
            try
            {
                harmony.Patch(method, prefix: new HarmonyMethod(typeof(Plugin).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic)));
                Log.LogInfo("[MToolSD.Tmp] patched (tick) " + typeName + "." + methodName);
                return 1;
            }
            catch
            {
                return 0;
            }
        }

        private static int TimeFrames;

        /// <summary>所有 Unity 遊戲都能用的主執行緒節拍（Time.deltaTime 每幀被呼叫）。</summary>
        private static void TimeTickPrefix()
        {
            TimeFrames++;
            try { MToolSD.Agent.AgentServer.Pump(); } catch { }
        }

        private static int PatchPostfix(Harmony harmony, string typeName, string methodName, string postfixName)        {
            var type = FindType(typeName);
            if (type == null)
            {
                Log.LogInfo("[MToolSD.Tmp] type not found: " + typeName);
                return 0;
            }
            var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
            if (method == null)
            {
                Log.LogInfo("[MToolSD.Tmp] method not found: " + typeName + "." + methodName);
                return 0;
            }
            var postfix = new HarmonyMethod(typeof(Plugin).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic));
            try
            {
                harmony.Patch(method, postfix: postfix);
                Log.LogInfo("[MToolSD.Tmp] patched (postfix) " + typeName + "." + methodName);
                return 1;
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD.Tmp] patch postfix failed: " + ex.Message);
                return 0;
            }
        }

        /// <summary>
        /// TextAsset 是 Unity 放「整份文字」的地方（Localization 表、CSV、JSON、腳本）。
        /// 遊戲一載入就順手收集，不用等台詞顯示。
        /// </summary>
        private static void TextAssetPostfix(string __result)
        {
            try
            {
                if (string.IsNullOrEmpty(__result) || __result.Length > 8 * 1024 * 1024) return;
                int count = 0;
                foreach (var raw in __result.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (count > 40000) break;
                    var line = raw.Trim();
                    if (line.Length < 2) continue;

                    if (IsCandidate(line))
                    {
                        Capture(line);
                        EnqueueRemote(line);
                        count++;
                        continue;
                    }
                    // CSV / TSV：逐格嘗試
                    if (line.IndexOf(',') >= 0 || line.IndexOf('\t') >= 0)
                    {
                        foreach (var cellRaw in line.Split(new[] { ',', '\t' }))
                        {
                            var cell = cellRaw.Trim().Trim('"');
                            if (cell.Length < 2 || !IsCandidate(cell)) continue;
                            Capture(cell);
                            EnqueueRemote(cell);
                            count++;
                        }
                    }
                }
            }
            catch
            {
                // 不要影響遊戲
            }
        }

        private static int PatchType(Harmony harmony, HarmonyMethod prefix, string typeName, string[] methods)        {
            var type = FindType(typeName);
            if (type == null)
            {
                Log.LogInfo("[MToolSD.Tmp] type not found: " + typeName);
                return 0;
            }

            int n = 0;
            foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                if (!methods.Contains(m.Name)) continue;
                var ps = m.GetParameters();
                if (!ps.Any(p => p.ParameterType == typeof(string) || p.ParameterType.Name.Contains("Il2CppArray"))) continue;
                try
                {
                    harmony.Patch(m, prefix: prefix);
                    n++;
                    Log.LogInfo("[MToolSD.Tmp] patched " + typeName + "." + m.Name + "(" + string.Join(",", ps.Select(p => p.ParameterType.Name)) + ")");
                }
                catch (Exception ex)
                {
                    Log.LogWarning("[MToolSD.Tmp] patch " + typeName + "." + m.Name + " failed: " + ex.Message);
                }
            }
            return n;
        }

        private static void ArgsPrefix(object[] __args, MethodBase __originalMethod)
        {
            try
            {
                if (__args == null) return;
                DebugCall(__originalMethod, __args);
                for (int i = 0; i < __args.Length; i++)
                {
                    var arg = __args[i];

                    var text = arg as string;
                    if (text != null)
                    {
                        if (IsProduced(text)) continue;
                        if (!IsCandidate(text)) continue;
                        string translated;
                        if (TryGet(text, out translated))
                        {
                            __args[i] = translated;
                            MarkProduced(translated);
                            RecordApplied(text, translated);
                        }
                        else
                        {
                            // 不在字典：排進背景佇列翻譯，先顯示原文（不卡住遊戲執行緒）
                            EnqueueRemote(text);
                            Capture(text);
                        }
                        continue;
                    }

                    var arr = arg as Il2CppArrayBase<char>;
                    if (arr == null) continue;

                    int len = arr.Length;
                    if (len <= 0 || len > 4000) continue;
                    var chars = new char[len];
                    for (int j = 0; j < len; j++) chars[j] = arr[j];
                    var s = new string(chars);
                    if (IsProduced(s)) continue;
                    if (!IsCandidate(s)) continue;

                    string tr;
                    if (TryGet(s, out tr))
                    {
                        MarkProduced(tr);
                        RecordApplied(s, tr);
                        try
                        {
                            var newArr = Activator.CreateInstance(arr.GetType(), new object[] { (long)tr.Length }) as Il2CppArrayBase<char>;
                            if (newArr != null)
                            {
                                for (int j = 0; j < tr.Length; j++) newArr[j] = tr[j];
                                __args[i] = newArr;
                                if (__originalMethod != null && __originalMethod.Name == "SetCharArray" && i == 0 && __args.Length >= 3)
                                {
                                    __args[1] = 0;
                                    __args[2] = tr.Length;
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            Log.LogWarning("[MToolSD.Tmp] char array replace failed: " + ex.Message);
                        }
                    }
                    else
                    {
                        EnqueueRemote(s);
                        Capture(s);
                    }
                }
            }
            catch
            {
                // 不要影響遊戲
            }
        }

        private static bool TryGet(string text, out string translated)
        {
            lock (Gate) return Dict.TryGetValue(text, out translated) && !string.IsNullOrEmpty(translated);
        }

        private static bool IsProduced(string text)
        {
            lock (Gate) return Produced.Contains(text);
        }

        private static void MarkProduced(string text)
        {
            lock (Gate)
            {
                if (!string.IsNullOrEmpty(text)) Produced.Add(text);
            }
        }

        /** 只記錄每種 method 的第一次呼叫，方便確認 Dialogue System 走哪條路徑。 */
        private static void DebugCall(MethodBase method, object[] args)
        {
            if (method == null) return;
            var key = (method.DeclaringType?.Name ?? "?") + "." + method.Name;
            lock (Gate)
            {
                if (DebugLines > 200 || !DebugSeen.Add(key)) return;
                DebugLines++;
            }

            var sb = new StringBuilder();
            sb.Append(key).Append(' ');
            if (args.Length > 0)
            {
                var a0 = args[0];
                var s0 = a0 as string;
                if (s0 != null) sb.Append("str[").Append(s0.Length).Append("]=").Append(s0.Length > 40 ? s0.Substring(0, 40) : s0);
                else
                {
                    var arr = a0 as Il2CppArrayBase<char>;
                    if (arr != null)
                    {
                        int len = arr.Length;
                        sb.Append("char[").Append(len).Append("]=");
                        for (int i = 0; i < Math.Min(len, 24); i++) sb.Append(arr[i]);
                    }
                    else sb.Append(a0 == null ? "null" : a0.GetType().Name);
                }
            }
            if (method.Name == "SetFormattedText" && args.Length > 1)
            {
                var s1 = args[1] as string;
                if (s1 != null) sb.Append(" | text=").Append(s1.Length > 60 ? s1.Substring(0, 60) : s1);
            }
            sb.Append('\n');
            try { File.AppendAllText(DebugPath, sb.ToString(), new UTF8Encoding(false)); } catch { }
        }

        private static void ReadServerUrl()
        {
            try
            {
                var file = Path.Combine(Dir, "server.txt");
                if (File.Exists(file)) ServerUrl = File.ReadAllText(file, Encoding.UTF8).Trim();
            }
            catch
            {
                // ignore
            }
        }

        private static void EnqueueRemote(string text)
        {
            if (string.IsNullOrEmpty(ServerUrl)) return;
            lock (Gate)
            {
                if (Dict.ContainsKey(text) || !RemoteQueued.Add(text)) return;
                if (RemoteQueue.Count > 4000) return;
                RemoteQueue.Enqueue(text);
            }
        }

        /** 背景執行緒：一次處理幾句，成功就寫進字典與 auto_translated.jsonl。 */
        private static void ProcessRemoteQueue()
        {
            if (string.IsNullOrEmpty(ServerUrl)) return;
            for (int n = 0; n < 8; n++)
            {
                string text;
                lock (Gate)
                {
                    if (RemoteQueue.Count == 0) break;
                    text = RemoteQueue.Dequeue();
                }

                string result = null;
                try
                {
                    var url = ServerUrl + "?from=ja&to=zh-TW&text=" + Uri.EscapeDataString(text);
                    using (var client = new HttpClient())
                    {
                        client.Timeout = TimeSpan.FromSeconds(20);
                        result = client.GetStringAsync(url).GetAwaiter().GetResult();
                    }
                }
                catch (Exception ex)
                {
                    Log.LogWarning("[MToolSD.Tmp] remote translate failed: " + ex.Message);
                }

                if (string.IsNullOrEmpty(result) || result == text)
                {
                    lock (Gate) RemoteQueued.Remove(text);
                    continue;
                }

                lock (Gate)
                {
                    Dict[text] = result;
                    Produced.Add(result);
                    AutoTranslated.Add("{\"s\":\"" + Escape(text) + "\",\"t\":\"" + Escape(result) + "\"}");
                }
            }
        }

        private static void FlushAutoTranslated()
        {
            string[] items;
            lock (Gate)
            {
                if (AutoTranslated.Count == 0) return;
                items = AutoTranslated.ToArray();
                AutoTranslated.Clear();
            }
            try
            {
                File.AppendAllText(AutoTranslatedPath, string.Join("\n", items) + "\n", new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD.Tmp] write auto translated failed: " + ex.Message);
            }
        }

        private static bool IsCandidate(string s)
        {
            if (string.IsNullOrWhiteSpace(s) || s.Length < 2 || s.Length > 2000) return false;
            if (s.IndexOf('/') >= 0 || s.IndexOf('\\') >= 0) return false;
            if (s.EndsWith(".ttf") || s.EndsWith(".otf") || s.EndsWith(".png")) return false;

            bool hasLetter = false;
            bool hasCjk = false;
            foreach (var c in s)
            {
                if (char.IsLetter(c)) hasLetter = true;
                if ((c >= 0x3040 && c <= 0x30ff) || (c >= 0x4e00 && c <= 0x9fff) || (c >= 0xac00 && c <= 0xd7af)) hasCjk = true;
            }
            if (!hasLetter) return false;
            if (!hasCjk && s.Length < 8) return false;
            return true;
        }

        private static void Capture(string text)
        {
            lock (Gate)
            {
                if (!Captured.Add(text)) return;
                Pending.Add(text);
            }
        }

        private static void RecordApplied(string src, string dst)
        {
            lock (Gate)
            {
                if (Applied.Count >= 5000) return;
                if (!AppliedSeen.Add(src)) return;
                Applied.Add("{\"s\":\"" + Escape(src) + "\",\"t\":\"" + Escape(dst) + "\"}");
            }
        }

        private static void FlushApplied()
        {
            string[] items;
            lock (Gate)
            {
                if (Applied.Count == 0) return;
                items = Applied.ToArray();
                Applied.Clear();
            }
            try
            {
                File.AppendAllText(AppliedPath, string.Join("\n", items) + "\n", new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD.Tmp] write applied failed: " + ex.Message);
            }
        }

        private static void LoadCaptured()
        {
            if (!File.Exists(CapturePath)) return;
            try
            {
                foreach (var line in File.ReadLines(CapturePath, Encoding.UTF8))
                {
                    if (line.Length < 8) continue;
                    var map = FlatJson.Parse(line);
                    string t;
                    if (map.TryGetValue("t", out t) && !string.IsNullOrEmpty(t)) Captured.Add(t);
                }
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD.Tmp] read captured failed: " + ex.Message);
            }
        }

        private static void ReloadDict()
        {
            if (!File.Exists(DictPath)) return;
            var stamp = File.GetLastWriteTimeUtc(DictPath).Ticks;
            if (stamp == DictStamp) return;
            DictStamp = stamp;
            try
            {
                var map = FlatJson.Parse(File.ReadAllText(DictPath, Encoding.UTF8));
                lock (Gate)
                {
                    Dict.Clear();
                    Produced.Clear();
                    foreach (var kv in map)
                    {
                        if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                        {
                            Dict[kv.Key] = kv.Value;
                            Produced.Add(kv.Value);
                        }
                    }
                }
                Log.LogInfo("[MToolSD.Tmp] dictionary reloaded: " + Dict.Count);
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD.Tmp] dict load failed: " + ex.Message);
            }
        }

        private static void Flush()
        {
            string[] items;
            lock (Gate)
            {
                if (Pending.Count == 0) return;
                items = Pending.ToArray();
                Pending.Clear();
            }
            var sb = new StringBuilder();
            foreach (var text in items)
            {
                sb.Append("{\"t\":\"").Append(Escape(text)).Append("\"}\n");
            }
            try
            {
                File.AppendAllText(CapturePath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD.Tmp] write captured failed: " + ex.Message);
            }
        }

        private static string Escape(string s)
        {
            var sb = new StringBuilder(s.Length + 8);
            foreach (var c in s)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4"));
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static void Tick()
        {
            try
            {
                ReloadDict();
                ReadServerUrl();
                if (!DbHookInstalled) TryInstallDbHook();
                if (!UiHooksInstalled && HarmonyInst != null)
                {
                    try { TryPatchUiLayer(HarmonyInst, new HarmonyMethod(typeof(Plugin).GetMethod(nameof(ArgsPrefix), BindingFlags.Static | BindingFlags.NonPublic))); } catch { }
                }
                ProcessRemoteQueue();
                Flush();
                FlushApplied();
                FlushAutoTranslated();
            }
            catch
            {
                // ignore
            }
        }

        /** Dialogue System 的型別可能比外掛晚載入，所以每隔幾秒重試掛 Update。 */
        private static void TryInstallDbHook()
        {
            if (DbHookInstalled || HarmonyInst == null) return;

            var prefix = new HarmonyMethod(typeof(DbTick).GetMethod(nameof(DbTick.Prefix), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public));
            foreach (var typeName in new[]
                     {
                         "PixelCrushers.DialogueSystem.DialogueSystemController",
                         "PixelCrushers.DialogueSystem.DialogueManager",
                         "PixelCrushers.DialogueSystem.ConversationView"
                     })
            {
                var type = FindType(typeName);
                if (type == null) continue;

                System.Reflection.MethodInfo update = null;
                try
                {
                    update = type.GetMethod("Update", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, Type.EmptyTypes, null);
                }
                catch { }
                if (update == null) continue;

                try
                {
                    HarmonyInst.Patch(update, prefix: prefix);
                    DbHookInstalled = true;
                    Log.LogInfo("[MToolSD.Tmp] dialogue db hook installed on " + typeName + ".Update");
                    return;
                }
                catch (Exception ex)
                {
                    Log.LogWarning("[MToolSD.Tmp] dialogue db hook failed: " + ex.Message);
                }
            }
        }

        // ---------- Dialogue System：資料層整包匯出（在主執行緒跑） ----------

        /** 由 DbDumper 每約 1 秒呼叫；直到成功匯出一次為止。 */
        internal static void TryDumpFromMainThread()
        {
            if (DbDumped) return;
            if (++DbAttempts > 120) { DbDumped = true; return; }

            var managerType = FindType("PixelCrushers.DialogueSystem.DialogueManager");
            if (managerType == null) return;

            object database = null;
            try
            {
                var prop = managerType.GetProperty("masterDatabase", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                if (prop != null && prop.CanRead) database = prop.GetValue(null);
            }
            catch { }
            if (database == null)
            {
                try
                {
                    var field = managerType.GetField("masterDatabase", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                    if (field != null) database = field.GetValue(null);
                }
                catch { }
            }
            if (database == null) return;
            CachedDatabase = database;

            var strings = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var visited = new HashSet<IntPtr>();
            var budget = new[] { 500000 };
            ConversationTitles.Clear();
            try
            {
                Walk(database, 0, strings, seen, visited, budget);
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD.Tmp] dialogue db walk failed: " + ex.Message);
            }

            if (strings.Count == 0)
            {
                Log.LogWarning("[MToolSD.Tmp] dialogue db found but no text (budget=" + budget[0] + ")");
                return;
            }

            var sb = new StringBuilder();
            foreach (var s in strings)
            {
                sb.Append("{\"t\":\"").Append(Escape(s)).Append("\"}\n");
            }
            try
            {
                File.WriteAllText(DialogueDbPath, sb.ToString(), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD.Tmp] write dialogue db failed: " + ex.Message);
                return;
            }

            DbDumped = true;
            Log.LogInfo("[MToolSD.Tmp] dialogue database dumped: " + strings.Count + " strings");
        }

        private static void Walk(object obj, int depth, List<string> outList, HashSet<string> seen, HashSet<IntPtr> visited, int[] budget)
        {
            if (obj == null || depth > 7 || budget[0] <= 0) return;

            var text = obj as string;
            if (text != null)
            {
                if (text.Length >= 2 && text.Length <= 4000 && LooksLikeText(text) && seen.Add(text)) outList.Add(text);
                return;
            }

            var type = obj.GetType();
            if (type.IsPrimitive || type.IsEnum) return;

            if (type.Name == "Conversation")
            {
                try
                {
                    var title = GetMember(obj, "Title") as string;
                    if (string.IsNullOrEmpty(title)) title = GetMember(obj, "title") as string;
                    if (!string.IsNullOrEmpty(title)) ConversationTitles.Add(title);
                }
                catch { }
            }

            var il2 = obj as Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase;
            if (il2 != null)
            {
                var ptr = il2.Pointer;
                if (ptr != IntPtr.Zero && !visited.Add(ptr)) return;
            }
            budget[0]--;

            var enumerable = obj as IEnumerable;
            if (enumerable != null)
            {
                try
                {
                    foreach (var item in enumerable)
                    {
                        if (budget[0] <= 0) return;
                        Walk(item, depth + 1, outList, seen, visited, budget);
                    }
                }
                catch { }
                return;
            }

            var ns = type.Namespace ?? string.Empty;
            if (ns.StartsWith("UnityEngine") || ns.StartsWith("Unity.") || ns.StartsWith("System") || ns.StartsWith("TMPro")) return;

            foreach (var f in type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                object value;
                try { value = f.GetValue(obj); } catch { continue; }
                Walk(value, depth + 1, outList, seen, visited, budget);
            }

            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (!p.CanRead) continue;
                if (p.GetIndexParameters().Length > 0) continue;
                var name = p.Name;
                if (name == "Pointer" || name == "ObjectClass" || name == "ObjectPointer" || name == "ClassPointer" || name == "IsNull" || name == "WasCollected") continue;
                object value;
                try { value = p.GetValue(obj); } catch { continue; }
                Walk(value, depth + 1, outList, seen, visited, budget);
            }
        }

        /** 測試用：寫 start_conversation.txt（標題或 AUTO）就強制播一段對話，驗證字幕／選項翻譯。 */
        internal static void TryDebugStartConversation()
        {
            if (CachedDatabase == null || !File.Exists(StartConversationPath)) return;

            string cmd;
            try { cmd = File.ReadAllText(StartConversationPath, Encoding.UTF8).Trim(); }
            catch { return; }
            try { File.Delete(StartConversationPath); } catch { }
            if (cmd.Length == 0) return;

            var convs = GetMember(CachedDatabase, "conversations") as IEnumerable;
            if (convs == null) convs = GetMember(CachedDatabase, "Conversations") as IEnumerable;
            if (convs == null)
            {
                // 有些 IL2CPP 代理只暴露 get_conversations()，直接找方法
                try
                {
                    var m = CachedDatabase.GetType().GetMethod("get_conversations", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (m != null) convs = m.Invoke(CachedDatabase, null) as IEnumerable;
                }
                catch { }
            }
            if (convs == null && ConversationTitles.Count > 0)
            {
                convs = ConversationTitles;
            }
            var titles = new List<string>();
            try
            {
                if (convs != null)
                {
                    foreach (var c in convs)
                    {
                        var t = GetMember(c, "Title") as string;
                        if (string.IsNullOrEmpty(t)) t = GetMember(c, "title") as string;
                        if (string.IsNullOrEmpty(t)) t = c as string;
                        if (!string.IsNullOrEmpty(t)) titles.Add(t);
                    }
                }
            }
            catch { }

            // 代理型別列舉失敗時，改抓 conversationTitleCache 的 Keys
            if (titles.Count == 0)
            {
                try
                {
                    var cache = GetMember(CachedDatabase, "conversationTitleCache");
                    if (cache != null)
                    {
                        object keys = GetMember(cache, "Keys");
                        if (keys == null)
                        {
                            var km = cache.GetType().GetMethod("get_Keys", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                            if (km != null) keys = km.Invoke(cache, null);
                        }
                        var en = keys as IEnumerable;
                        if (en != null)
                        {
                            foreach (var k in en)
                            {
                                var s = k as string;
                                if (!string.IsNullOrEmpty(s)) titles.Add(s);
                            }
                        }
                    }
                }
                catch { }
            }

            if (cmd == "list")
            {
                var dbg = new StringBuilder();
                dbg.Append("conversations=").Append(convs == null ? "null" : convs.GetType().Name).Append(" count=").Append(titles.Count).Append('\n');
                var t = CachedDatabase.GetType();
                foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    if (p.GetIndexParameters().Length > 0) continue;
                    dbg.Append("P ").Append(p.Name).Append(" : ").Append(p.PropertyType.Name).Append('\n');
                }
                foreach (var f in t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
                {
                    dbg.Append("F ").Append(f.Name).Append(" : ").Append(f.FieldType.Name).Append('\n');
                }
                dbg.Append("--- titles ---\n").Append(string.Join("\n", titles));
                try
                {
                    File.WriteAllText(Path.Combine(Dir, "conversations.txt"), dbg.ToString(), new UTF8Encoding(false));
                }
                catch { }
                Log.LogInfo("[MToolSD.Tmp] conversations listed: " + titles.Count);
                return;
            }

            string title = cmd;
            if (cmd.StartsWith("AUTO"))
            {
                int idx = 0;
                int.TryParse(cmd.Length > 4 ? cmd.Substring(4) : "0", out idx);
                if (titles.Count == 0) return;
                if (idx < 0 || idx >= titles.Count) idx = 0;
                title = titles[idx];
            }

            var managerType = FindType("PixelCrushers.DialogueSystem.DialogueManager");
            if (managerType == null) return;

            System.Reflection.MethodInfo target = null;
            object managerInstance = null;
            foreach (var m in managerType.GetMethods(BindingFlags.Public | BindingFlags.Static))
            {
                if (m.Name != "StartConversation") continue;
                var ps = m.GetParameters();
                if (ps.Length < 1 || ps[0].ParameterType != typeof(string)) continue;
                target = m;
                break;
            }
            if (target == null)
            {
                managerInstance = GetMember(managerType, "instance");
                if (managerInstance == null)
                {
                    try
                    {
                        var ip = managerType.GetProperty("instance", BindingFlags.Public | BindingFlags.Static | BindingFlags.NonPublic);
                        if (ip != null) managerInstance = ip.GetValue(null);
                    }
                    catch { }
                }
                if (managerInstance != null)
                {
                    foreach (var m in managerInstance.GetType().GetMethods(BindingFlags.Public | BindingFlags.Instance))
                    {
                        if (m.Name != "StartConversation") continue;
                        var ps = m.GetParameters();
                        if (ps.Length < 1 || ps[0].ParameterType != typeof(string)) continue;
                        target = m;
                        break;
                    }
                }
            }
            if (target == null)
            {
                Log.LogWarning("[MToolSD.Tmp] debug StartConversation: no usable method");
                return;
            }

            try
            {
                var ps = target.GetParameters();
                var args = new object[ps.Length];
                args[0] = title;
                for (int i = 1; i < ps.Length; i++)
                {
                    args[i] = ps[i].ParameterType.IsValueType ? Activator.CreateInstance(ps[i].ParameterType) : null;
                }
                target.Invoke(managerInstance, args);
                Log.LogInfo("[MToolSD.Tmp] debug StartConversation: " + title);
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD.Tmp] debug StartConversation failed: " + ex.Message);
            }
        }

        private static object GetMember(object obj, string name)
        {
            if (obj == null) return null;
            var t = obj.GetType();
            try
            {
                var p = t.GetProperty(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (p != null && p.CanRead && p.GetIndexParameters().Length == 0) return p.GetValue(obj);
            }
            catch { }
            try
            {
                var f = t.GetField(name, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (f != null) return f.GetValue(obj);
            }
            catch { }
            return null;
        }

        private static bool LooksLikeText(string s)        {
            if (string.IsNullOrWhiteSpace(s)) return false;
            if (s.IndexOf('/') >= 0 || s.IndexOf('\\') >= 0) return false;

            bool hasLetter = false;
            bool hasCjk = false;
            bool asciiIdent = true;
            foreach (var c in s)
            {
                if (char.IsLetter(c)) hasLetter = true;
                if ((c >= 0x3040 && c <= 0x30ff) || (c >= 0x4e00 && c <= 0x9fff) || (c >= 0xac00 && c <= 0xd7af)) hasCjk = true;
                if (!(char.IsLetterOrDigit(c) || c == '_')) asciiIdent = false;
            }
            if (!hasLetter) return false;
            // 欄位名稱／布林值這種識別字不是台詞
            if (!hasCjk && (asciiIdent || s.EndsWith("()"))) return false;
            if (!hasCjk && s.Length < 4) return false;
            return true;
        }
    }

    /// <summary>由 Dialogue System 的 Update 每約 2 秒觸發一次資料庫匯出（確保在 Unity 主執行緒）。</summary>
    internal static class DbTick
    {
        private static int frames;

        internal static void Prefix()
        {
            frames++;
            if (frames % 120 != 0) return;
            try { Plugin.TryDumpFromMainThread(); } catch { }
            try { Plugin.TryDebugStartConversation(); } catch { }
            try { MToolSD.Agent.AgentServer.Pump(); } catch { }
        }
    }
}





