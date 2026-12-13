using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MToolSD.Unity
{
    /// <summary>
    /// Unity（Mono）執行期翻譯外掛。
    ///
    /// 做法：
    ///  1. Harmony 掛鉤 UGUI Text / TextMeshPro / GUIText 的 text setter
    ///  2. 設定文字前查字典，命中就換成譯文
    ///  3. 沒命中就把原文寫進 captured.jsonl，讓桌面端匯入翻譯
    ///  4. 每 2 秒檢查 translations.json 是否更新，支援熱套用
    ///  5. UGUI Text 若字型缺少中文，換成 Windows 系統字型
    ///  6. 記憶體檢視／修改：見 Shared/AgentServer.cs（本機 TCP）
    /// </summary>
    [BepInPlugin("mtoolsd.unity", "MToolSD Unity Runtime", "0.1.0")]
    public class Plugin : BaseUnityPlugin
    {
        internal static ManualLogSource Log;
        internal static string RootDir;
        internal static string DictPath;
        internal static string CapturePath;

        private static readonly Dictionary<string, string> Dict =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private static readonly HashSet<string> TranslatedValues =
            new HashSet<string>(StringComparer.Ordinal);

        private static readonly HashSet<string> Captured =
            new HashSet<string>(StringComparer.Ordinal);

        private static readonly List<string> Pending = new List<string>();
        private static readonly object Gate = new object();

        private static readonly Dictionary<Type, PropertyInfo> FontProps =
            new Dictionary<Type, PropertyInfo>();

        private static readonly HashSet<char> VerifiedChars = new HashSet<char>();
        private static Font _fallbackFont;
        private static long _dictStamp;
        private static float _nextTick;

        private void Awake()
        {
            Log = Logger;
            try
            {
                RootDir = Path.Combine(Paths.PluginPath, "MToolSD");
                Directory.CreateDirectory(RootDir);
                DictPath = Path.Combine(RootDir, "translations.json");
                CapturePath = Path.Combine(RootDir, "captured.jsonl");

                LoadCaptured();
                LoadDictionary();
                ApplyPatches();
                MToolSD.Agent.AgentServer.Start(RootDir, "mono", m => Log.LogInfo(m));

                Log.LogInfo("[MToolSD] ready. dict=" + Dict.Count + " captured=" + Captured.Count);
            }
            catch (Exception ex)
            {
                Log.LogError("[MToolSD] init failed: " + ex);
            }
        }

        private void Update()
        {
            try
            {
                MToolSD.Agent.AgentServer.Pump();
                if (Time.unscaledTime < _nextTick) return;
                _nextTick = Time.unscaledTime + 2f;
                FlushCapture();
                ReloadIfChanged();
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD] update error: " + ex.Message);
            }
        }

        private void OnApplicationQuit()
        {
            try { FlushCapture(); } catch { }
        }

        // ---------------------------------------------------------------- patches

        private void ApplyPatches()
        {
            var harmony = new Harmony("mtoolsd.unity");
            var patched = new HashSet<MethodInfo>();

            PatchSetter(harmony, patched, "UnityEngine.UI.Text", "text");
            PatchSetter(harmony, patched, "TMPro.TMP_Text", "text");
            PatchSetter(harmony, patched, "TMPro.TextMeshProUGUI", "text");
            PatchSetter(harmony, patched, "TMPro.TextMeshPro", "text");
            PatchSetter(harmony, patched, "UnityEngine.GUIText", "text");
        }

        private static void PatchSetter(Harmony harmony, HashSet<MethodInfo> patched, string typeName, string propertyName)
        {
            try
            {
                var type = AccessTools.TypeByName(typeName);
                if (type == null)
                {
                    Log.LogInfo("[MToolSD] type not loaded: " + typeName);
                    return;
                }
                var setter = AccessTools.PropertySetter(type, propertyName);
                if (setter == null)
                {
                    Log.LogInfo("[MToolSD] setter not found: " + typeName + "." + propertyName);
                    return;
                }
                if (!patched.Add(setter)) return;

                var prefix = new HarmonyMethod(typeof(Plugin).GetMethod(
                    "TextPrefix", BindingFlags.Static | BindingFlags.NonPublic));
                harmony.Patch(setter, prefix: prefix);
                Log.LogInfo("[MToolSD] patched " + typeName + "." + propertyName);
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD] patch failed " + typeName + ": " + ex.Message);
            }
        }

        private static void TextPrefix(object __instance, ref string __0)
        {
            try
            {
                if (__0 == null || __0.Length == 0) return;

                string translated;
                if (TryTranslate(__0, out translated))
                {
                    __0 = translated;
                    ApplyFont(__instance, translated);
                    return;
                }

                Capture(__0);
                ApplyFont(__instance, __0);
            }
            catch
            {
                // 絕對不要讓翻譯外掛把遊戲弄崩
            }
        }

        // ---------------------------------------------------------------- dictionary

        private static bool TryTranslate(string text, out string translated)
        {
            lock (Gate)
            {
                return Dict.TryGetValue(text, out translated) && !string.IsNullOrEmpty(translated);
            }
        }

        private void LoadDictionary()
        {
            if (!File.Exists(DictPath)) return;
            _dictStamp = File.GetLastWriteTimeUtc(DictPath).Ticks;
            ReplaceDictionary(FlatJson.Parse(File.ReadAllText(DictPath, Encoding.UTF8)));
        }

        private void ReloadIfChanged()
        {
            if (!File.Exists(DictPath)) return;
            long stamp = File.GetLastWriteTimeUtc(DictPath).Ticks;
            if (stamp == _dictStamp) return;
            _dictStamp = stamp;
            ReplaceDictionary(FlatJson.Parse(File.ReadAllText(DictPath, Encoding.UTF8)));
            Log.LogInfo("[MToolSD] dictionary reloaded: " + Dict.Count + " entries");
        }

        private static void ReplaceDictionary(Dictionary<string, string> map)
        {
            lock (Gate)
            {
                Dict.Clear();
                TranslatedValues.Clear();
                foreach (var kv in map)
                {
                    if (string.IsNullOrEmpty(kv.Key) || string.IsNullOrEmpty(kv.Value)) continue;
                    Dict[kv.Key] = kv.Value;
                    TranslatedValues.Add(kv.Value);
                }
            }
        }

        // ---------------------------------------------------------------- capture

        private static void Capture(string text)
        {
            if (text.Length < 2 || text.Length > 4000) return;
            if (text.Trim().Length == 0) return;
            if (!HasLetter(text)) return;

            lock (Gate)
            {
                if (TranslatedValues.Contains(text)) return;
                if (!Captured.Add(text)) return;
                Pending.Add(text);
            }
        }

        private void LoadCaptured()
        {
            if (!File.Exists(CapturePath)) return;
            try
            {
                using (var reader = new StreamReader(CapturePath, Encoding.UTF8))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length < 8) continue;
                        var obj = FlatJson.Parse(line);
                        string t;
                        if (obj.TryGetValue("t", out t) && !string.IsNullOrEmpty(t)) Captured.Add(t);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.LogWarning("[MToolSD] read captured failed: " + ex.Message);
            }
        }

        private static void FlushCapture()
        {
            string[] items;
            lock (Gate)
            {
                if (Pending.Count == 0) return;
                items = Pending.ToArray();
                Pending.Clear();
            }

            var sb = new StringBuilder(items.Length * 32);
            foreach (var t in items)
            {
                sb.Append("{\"t\":\"").Append(Escape(t)).Append("\"}\n");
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
            foreach (char c in s)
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

        // ---------------------------------------------------------------- font

        private static void ApplyFont(object instance, string text)
        {
            if (instance == null || string.IsNullOrEmpty(text)) return;
            if (!ContainsCjk(text)) return;

            var type = instance.GetType();
            if (type.FullName != "UnityEngine.UI.Text") return;

            PropertyInfo prop;
            if (!FontProps.TryGetValue(type, out prop))
            {
                prop = type.GetProperty("font", BindingFlags.Public | BindingFlags.Instance);
                FontProps[type] = prop;
            }
            if (prop == null || prop.PropertyType != typeof(Font)) return;

            var current = prop.GetValue(instance, null) as Font;
            if (current != null && FontHasAll(current, text)) return;

            if (_fallbackFont == null)
            {
                try
                {
                    _fallbackFont = Font.CreateDynamicFontFromOSFont(
                        new[] { "Microsoft JhengHei", "Microsoft YaHei", "SimHei", "Noto Sans CJK TC" }, 24);
                    Log.LogInfo("[MToolSD] fallback font: " + (_fallbackFont != null ? _fallbackFont.name : "null"));
                }
                catch (Exception ex)
                {
                    Log.LogWarning("[MToolSD] create font failed: " + ex.Message);
                }
            }

            if (_fallbackFont != null && !ReferenceEquals(current, _fallbackFont))
            {
                prop.SetValue(instance, _fallbackFont, null);
            }
        }

        private static bool FontHasAll(Font font, string text)
        {
            int checkedCount = 0;
            foreach (char c in text)
            {
                if (!IsCjk(c)) continue;
                lock (Gate)
                {
                    if (VerifiedChars.Contains(c)) continue;
                }
                try
                {
                    if (!font.HasCharacter(c)) return false;
                }
                catch
                {
                    return false;
                }
                lock (Gate) { VerifiedChars.Add(c); }
                if (++checkedCount > 64) break;
            }
            return true;
        }

        private static bool ContainsCjk(string text)
        {
            foreach (char c in text)
            {
                if (IsCjk(c)) return true;
            }
            return false;
        }

        private static bool IsCjk(char c)
        {
            return (c >= 0x4E00 && c <= 0x9FFF)
                || (c >= 0x3400 && c <= 0x4DBF)
                || (c >= 0xF900 && c <= 0xFAFF);
        }

        private static bool HasLetter(string text)
        {
            foreach (char c in text)
            {
                if (char.IsLetter(c)) return true;
            }
            return false;
        }
    }
}

