using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;

namespace MToolSD.Bakin
{
    /// <summary>
    /// RPG Developer Bakin（Yukar 引擎）專用 Hook。
    /// 攔截 Yukar.Engine.TextDrawer / SharpKmyGfx.Font 的 DrawString，
    /// 把文字換成 translations.json 的譯文，未命中的原文寫入 captured.jsonl。
    /// </summary>
    [BepInPlugin("mtoolsd.bakin", "MToolSD Bakin Hook", "0.1.0")]
    public class Plugin : BasePlugin
    {
        internal static ManualLogSource Log;
        internal static string Dir;
        internal static string DictPath;
        internal static string CapturePath;

        private static readonly Dictionary<string, string> Dict = new Dictionary<string, string>(StringComparer.Ordinal);
        private static readonly HashSet<string> Captured = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<string> Pending = new List<string>();
        private static readonly object Gate = new object();
        private static long DictStamp;
        private static Timer Timer;
        private static int Patched;

        public override void Load()
        {
            Log = base.Log;
            Dir = Path.Combine(Paths.PluginPath, "MToolSD.Bakin");
            Directory.CreateDirectory(Dir);
            DictPath = Path.Combine(Dir, "translations.json");
            CapturePath = Path.Combine(Dir, "captured.jsonl");

            LoadCaptured();
            ReloadDict();

            var harmony = new Harmony("mtoolsd.bakin");
            Patched = PatchAll(harmony);
            Timer = new Timer(_ => Tick(), null, 2000, 2000);

            Log.LogInfo("[MToolSD] Bakin hook ready. patched=" + Patched + " dict=" + Dict.Count);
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

            int patched = 0;
            var prefix = new HarmonyMethod(typeof(Plugin).GetMethod(nameof(DrawPrefix), BindingFlags.Static | BindingFlags.NonPublic));

            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); }
                catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
                catch { continue; }

                foreach (var type in types)
                {
                    var name = type.FullName;
                    if (name == null) continue;
                    if (!name.StartsWith("Yukar.Engine") && !name.StartsWith("SharpKmyGfx")) continue;

                    foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    {
                        if (method.Name != "DrawString" && method.Name != "DrawText" && method.Name != "DrawTextAuto") continue;
                        if (!method.GetParameters().Any(p => p.ParameterType == typeof(string))) continue;
                        try
                        {
                            harmony.Patch(method, prefix: prefix);
                            patched++;
                            Log.LogInfo("[MToolSD] patched " + name + "." + method.Name);
                        }
                        catch (Exception ex)
                        {
                            Log.LogWarning("[MToolSD] patch " + name + "." + method.Name + " failed: " + ex.Message);
                        }
                    }
                }
            }
            return patched;
        }

        private static void DrawPrefix(object[] __args)
        {
            try
            {
                if (__args == null) return;
                for (int i = 0; i < __args.Length; i++)
                {
                    var text = __args[i] as string;
                    if (!IsCandidate(text)) continue;

                    string translated;
                    bool hit;
                    lock (Gate) hit = Dict.TryGetValue(text, out translated) && !string.IsNullOrEmpty(translated);

                    if (hit) __args[i] = translated;
                    else Capture(text);
                }
            }
            catch
            {
                // 不要讓翻譯影響遊戲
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
                Log.LogWarning("[MToolSD] read captured failed: " + ex.Message);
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
                    foreach (var kv in map)
                    {
                        if (!string.IsNullOrEmpty(kv.Key) && !string.IsNullOrEmpty(kv.Value)) Dict[kv.Key] = kv.Value;
                    }
                }
                Log.LogInfo("[MToolSD] dictionary reloaded: " + Dict.Count);
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD] dict load failed: " + ex.Message);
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
                Log.LogWarning("[MToolSD] write captured failed: " + ex.Message);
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
                Flush();
            }
            catch
            {
                // ignore
            }
        }
    }
}
