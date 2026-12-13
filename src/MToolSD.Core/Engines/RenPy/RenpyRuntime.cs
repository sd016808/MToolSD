using System.Text;
using System.Text.Json.Nodes;
using MToolSD.Core.Translate;

namespace MToolSD.Core.Engines.RenPy;

/// <summary>
/// Ren'Py 執行期：在 game/ 放一個 zzz_mtoolsd.rpy（Ren'Py 啟動時會自動編譯），
///  - say/menu 文字查表替換（config.say_menu_text_filter）＋ 每 2 秒熱載入
///  - 沒有譯文的文字寫進 mtoolsd/captured.jsonl
///  - 127.0.0.1 TCP 記憶體代理（協定與 Unity 外掛相同），讀寫 store / persistent
/// 只會新增自己的檔案，移除時刪掉即可。
/// </summary>
public static class RenpyRuntime
{
    public const string ScriptName = "zzz_mtoolsd.rpy";
    public static string DataDir(Project p) => Path.Combine(RenpyExtractor.GameDir(p.GamePath), "mtoolsd");
    public static bool IsInstalled(Project p) => File.Exists(Path.Combine(RenpyExtractor.GameDir(p.GamePath), ScriptName));

    public static void Install(Project project)
    {
        var game = RenpyExtractor.GameDir(project.GamePath);
        Directory.CreateDirectory(DataDir(project));
        File.WriteAllText(Path.Combine(game, ScriptName), Script, new UTF8Encoding(false));
        ApplyTranslations(project);
    }

    public static void Uninstall(Project project)
    {
        var game = RenpyExtractor.GameDir(project.GamePath);
        foreach (var f in new[] { ScriptName, ScriptName + "c", "zzz_mtoolsd.rpyc" }) File.Delete(Path.Combine(game, f));
        if (Directory.Exists(DataDir(project))) Directory.Delete(DataDir(project), true);
    }

    public static int ApplyTranslations(Project project)
    {
        Directory.CreateDirectory(DataDir(project));
        var pairs = project.Entries.Where(e => e.HasTranslation).Select(e => new FlatPair(e.Key, e.Value)).ToList();
        var path = Path.Combine(DataDir(project), "translations.json");
        File.WriteAllText(path + ".tmp", FlatJson.Serialize(pairs), new UTF8Encoding(false));
        File.Move(path + ".tmp", path, true);
        return pairs.Count;
    }

    public static ImportResult ImportCaptured(Project project)
    {
        var file = Path.Combine(DataDir(project), "captured.jsonl");
        var known = new HashSet<string>(project.Entries.Select(e => e.Key), StringComparer.Ordinal);
        int total = 0, added = 0;
        if (File.Exists(file))
        {
            string text;
            using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8)) text = sr.ReadToEnd();
            foreach (var line in text.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string? t;
                try { t = JsonNode.Parse(line)?["t"]?.ToString(); } catch { continue; }
                if (string.IsNullOrEmpty(t)) continue;
                total++;
                if (!known.Add(t)) continue;
                project.Entries.Add(new TranslationEntry { Key = t, Where = "Ren'Py 擷取" });
                added++;
            }
        }
        return new ImportResult(total, 0, added, total - added);
    }

    private const string Script = """
# MToolSD runtime (generated). Delete this file and the mtoolsd/ folder to remove.
init 999 python:
    import json, os, io, threading, socket, time, random, types
    try:
        import Queue as _mt_queue
    except ImportError:
        import queue as _mt_queue
    try:
        _mt_str = (str, unicode)
    except NameError:
        _mt_str = (str,)

    _mt_dir = os.path.join(config.gamedir, "mtoolsd")
    _mt_dict = {}
    _mt_mtime = [0]
    _mt_seen = set()

    def _mt_load():
        p = os.path.join(_mt_dir, "translations.json")
        try:
            m = os.path.getmtime(p)
            if m == _mt_mtime[0]:
                return
            with io.open(p, "r", encoding="utf-8") as f:
                d = json.load(f)
            d.pop("MTool_Meta_DO_NOT_REMOVE", None)
            _mt_dict.clear()
            _mt_dict.update(d)
            _mt_mtime[0] = m
        except Exception:
            pass

    def _mt_capture(s):
        if s in _mt_seen:
            return
        _mt_seen.add(s)
        try:
            with io.open(os.path.join(_mt_dir, "captured.jsonl"), "a", encoding="utf-8") as f:
                f.write(json.dumps({"t": s}, ensure_ascii=False) + u"\n")
        except Exception:
            pass

    _mt_prev_filter = config.say_menu_text_filter

    def _mt_filter(s):
        if _mt_prev_filter is not None:
            s = _mt_prev_filter(s)
        v = _mt_dict.get(s)
        if v:
            return v
        if s and s.strip():
            _mt_capture(s)
        return s

    config.say_menu_text_filter = _mt_filter
    _mt_load()

    # ---------------- memory agent (same protocol as the Unity plugin) ----------------
    _mt_jobs = _mt_queue.Queue()
    _mt_last_poll = [0.0]

    def _mt_is_value(v):
        return v is None or isinstance(v, (bool, int, float) + _mt_str) or type(v).__name__ == "long"

    def _mt_kind(v):
        if v is None:
            return "null"
        if _mt_is_value(v):
            return "value"
        if isinstance(v, (types.FunctionType, types.MethodType, types.ModuleType, type)) or callable(v) and not hasattr(v, "__dict__"):
            return "func"
        if isinstance(v, (list, tuple)):
            return "list"
        if isinstance(v, dict):
            return "dict"
        if isinstance(v, (set, frozenset)):
            return "set"
        if hasattr(v, "__dict__"):
            return "object"
        return "func"

    def _mt_members(o):
        out = []
        try:
            for k, v in list(vars(o).items()):
                if k.startswith("__") or _mt_kind(v) == "func":
                    continue
                out.append((k, v))
        except Exception:
            pass
        out.sort(key=lambda kv: kv[0])
        return out

    def _mt_user_vars():
        out = []
        for k in sorted(store.__dict__.keys()):
            if k.startswith("_") or k in ("renpy", "store", "config", "persistent", "style", "ui", "im", "build", "director", "updater", "gui", "iap", "achievement", "layeredimage", "bubble", "preferences"):
                continue
            v = store.__dict__[k]
            if _mt_kind(v) == "func" or isinstance(v, renpy.character.ADVCharacter) or type(v).__module__.startswith("renpy."):
                continue
            out.append((k, v))
        return out

    def _mt_resolve(path):
        first = path[0]
        name = first.get("py") if isinstance(first, dict) else None
        if name == "persistent":
            cur, parent, key = persistent, None, None
        else:
            cur, parent, key = getattr(store, name), store, name
        for seg in path[1:]:
            parent = cur
            if isinstance(seg, dict) and "i" in seg:
                key = seg["i"]
                cur = cur[key]
            elif isinstance(seg, dict) and "k" in seg:
                key = seg["k"]
                if key not in cur:
                    for kk in cur.keys():
                        if repr(kk) == key or str(kk) == key:
                            key = kk
                            break
                cur = cur[key]
            else:
                key = seg
                cur = getattr(cur, key)
        return cur, parent, key

    def _mt_node(name, seg, v):
        k = _mt_kind(v)
        n = {"name": name, "seg": seg, "type": type(v).__name__, "kind": "value" if k == "value" else k, "editable": k in ("value", "null")}
        if k in ("value", "null"):
            n["value"] = v
        elif k in ("list", "dict", "set"):
            n["count"] = len(v)
        elif k == "object":
            n["count"] = len(_mt_members(v))
        return n

    def _mt_children(path):
        v = _mt_resolve(path)[0]
        out = []
        if isinstance(v, (list, tuple)):
            for i, x in enumerate(v[:2000]):
                out.append(_mt_node("[%d]" % i, {"i": i}, x))
        elif isinstance(v, dict):
            for kk, x in list(v.items())[:2000]:
                ks = kk if isinstance(kk, _mt_str) else repr(kk)
                out.append(_mt_node(ks, {"k": ks}, x))
        elif isinstance(v, (set, frozenset)):
            for x in list(v)[:2000]:
                out.append(_mt_node(repr(x), None, x))
        else:
            for kk, x in _mt_members(v):
                out.append(_mt_node(kk, kk, x))
        return out

    def _mt_dump(v, depth, seen):
        k = _mt_kind(v)
        if k in ("value", "null"):
            return v
        if k == "func":
            return None
        if id(v) in seen:
            return {"$ref": type(v).__name__}
        if depth <= 0:
            return {"$more": type(v).__name__}
        seen.add(id(v))
        try:
            if k == "list":
                return [_mt_dump(x, depth - 1, seen) for x in v[:2000]]
            if k == "set":
                return [_mt_dump(x, depth - 1, seen) for x in list(v)[:2000]]
            if k == "dict":
                return dict(((kk if isinstance(kk, _mt_str) else repr(kk)), _mt_dump(x, depth - 1, seen)) for kk, x in list(v.items())[:2000])
            return dict((kk, _mt_dump(x, depth - 1, seen)) for kk, x in _mt_members(v))
        finally:
            seen.discard(id(v))

    def _mt_convert(old, new):
        if isinstance(old, bool):
            return new in (True, "true", "True", 1, "1")
        if isinstance(old, int) and not isinstance(old, bool):
            return int(float(new))
        if isinstance(old, float):
            return float(new)
        if isinstance(old, _mt_str):
            return u"" if new is None else type(old)(new)
        return new

    def _mt_set_slot(obj, key, new, label, rep):
        if isinstance(obj, (list, dict)):
            old = obj[key]
        else:
            old = getattr(obj, key)
        if isinstance(new, (dict, list)):
            if isinstance(new, dict) and ("$ref" in new or "$more" in new):
                return
            _mt_apply(old, new, label, rep)
            return
        if not _mt_is_value(old):
            if new is not None:
                rep["errors"].append(label + u": type mismatch")
            return
        try:
            cv = _mt_convert(old, new)
            if cv != old:
                if isinstance(obj, (list, dict)):
                    obj[key] = cv
                else:
                    setattr(obj, key, cv)
                rep["changed"] += 1
        except Exception as e:
            rep["errors"].append(label + u": " + str(e))

    def _mt_apply(target, data, label, rep):
        if isinstance(data, list):
            if not isinstance(target, list):
                rep["errors"].append(label + u": not a list")
                return
            for i, x in enumerate(data[:len(target)]):
                _mt_set_slot(target, i, x, label + "[%d]" % i, rep)
        elif isinstance(data, dict):
            for kk, x in data.items():
                if kk.startswith("$"):
                    continue
                if isinstance(target, dict):
                    key = kk
                    if key not in target:
                        for tk in target.keys():
                            if repr(tk) == kk:
                                key = tk
                    if key in target:
                        _mt_set_slot(target, key, x, label + "." + kk, rep)
                elif hasattr(target, kk):
                    _mt_set_slot(target, kk, x, label + "." + kk, rep)

    def _mt_roots(f):
        f = (f or "").lower()
        items = []
        for k, v in _mt_user_vars():
            if f and f not in k.lower():
                continue
            node = {"name": k, "path": [{"py": k}], "count": (len(v) if isinstance(v, (list, dict, tuple, set)) else len(_mt_members(v)) if _mt_kind(v) == "object" else None)}
            if _mt_is_value(v):
                node["kind"] = "value"
                node["value"] = v
                node["editable"] = True
            items.append(node)
        return {"groups": [
            {"title": u"store 變數", "items": items},
            {"title": u"persistent", "items": [{"name": "persistent", "path": [{"py": "persistent"}], "count": len(_mt_members(persistent))}]},
        ]}

    def _mt_find(q, mode, depth, mx):
        res = []
        qn = None
        try:
            qn = float(q)
        except Exception:
            pass
        queue = [([{"py": k}], v, 0) for k, v in _mt_user_vars()]
        seen = set()
        t0 = time.time()
        while queue and len(res) < mx and time.time() - t0 < 4:
            path, v, d = queue.pop(0)
            name = path[-1] if isinstance(path[-1], _mt_str) else path[-1].get("py") or path[-1].get("k") or ("[%s]" % path[-1].get("i"))
            k = _mt_kind(v)
            if mode == "value":
                hit = k == "value" and v is not None and ((qn is not None and isinstance(v, (int, float)) and not isinstance(v, bool) and float(v) == qn) or (isinstance(v, _mt_str) and v == q))
            else:
                hit = q.lower() in str(name).lower()
            if hit:
                r = {"path": path, "name": str(name), "type": type(v).__name__, "kind": k}
                if k == "value":
                    r["value"] = v
                res.append(r)
            if k in ("object", "list", "dict") and id(v) not in seen and d < depth:
                seen.add(id(v))
                try:
                    if k == "list":
                        for i, x in enumerate(v[:2000]):
                            queue.append((path + [{"i": i}], x, d + 1))
                    elif k == "dict":
                        for kk, x in list(v.items())[:2000]:
                            queue.append((path + [{"k": kk if isinstance(kk, _mt_str) else repr(kk)}], x, d + 1))
                    else:
                        for kk, x in _mt_members(v):
                            queue.append((path + [kk], x, d + 1))
                except Exception:
                    pass
        return res

    def _mt_exec(req):
        op = req.get("op")
        if op == "roots":
            return _mt_roots(req.get("filter"))
        if op == "children":
            return _mt_children(req["path"])
        if op == "dump":
            return _mt_dump(_mt_resolve(req["path"])[0], req.get("depth") or 6, set())
        if op == "apply":
            rep = {"changed": 0, "errors": []}
            cur, parent, key = _mt_resolve(req["path"])
            if isinstance(req.get("data"), (dict, list)):
                _mt_apply(cur, req["data"], "", rep)
            else:
                _mt_set_slot(parent, key, req.get("data"), str(key), rep)
            return rep
        if op == "set":
            cur, parent, key = _mt_resolve(req["path"])
            _mt_set_slot(parent, key, req.get("value"), str(key), {"changed": 0, "errors": []})
            return True
        if op == "find":
            return _mt_find(req.get("query") or "", req.get("mode") or "name", req.get("depth") or 5, req.get("max") or 300)
        raise Exception("unsupported op: %s" % op)

    def _mt_pump():
        # 主執行緒：處理代理請求、熱載入譯文
        now = time.time()
        if now - _mt_last_poll[0] > 2:
            _mt_last_poll[0] = now
            _mt_load()
        for _ in range(20):
            try:
                req, box, ev = _mt_jobs.get_nowait()
            except Exception:
                break
            try:
                box["result"] = _mt_exec(req)
            except Exception as e:
                box["error"] = u"%s: %s" % (type(e).__name__, e)
            ev.set()

    config.periodic_callbacks.append(_mt_pump)

    def _mt_client(conn, token):
        f = conn.makefile("rb")
        try:
            while True:
                line = f.readline()
                if not line:
                    break
                try:
                    req = json.loads(line.decode("utf-8"))
                except Exception:
                    continue
                rid = req.get("id")
                if req.get("token") != token:
                    out = {"id": rid, "ok": False, "error": "bad token"}
                elif req.get("op") == "ping":
                    out = {"id": rid, "ok": True, "result": "pong"}
                else:
                    box, ev = {}, threading.Event()
                    _mt_jobs.put((req, box, ev))
                    if not ev.wait(20):
                        out = {"id": rid, "ok": False, "error": "game busy"}
                    elif "error" in box:
                        out = {"id": rid, "ok": False, "error": box["error"]}
                    else:
                        out = {"id": rid, "ok": True, "result": box.get("result")}
                try:
                    data = json.dumps(out, ensure_ascii=False, default=repr)
                except Exception as e:
                    data = json.dumps({"id": rid, "ok": False, "error": str(e)})
                if not isinstance(data, bytes):
                    data = data.encode("utf-8")
                conn.sendall(data + b"\n")
        except Exception:
            pass
        finally:
            try:
                conn.close()
            except Exception:
                pass

    def _mt_server():
        try:
            srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            srv.bind(("127.0.0.1", 0))
            srv.listen(4)
            token = "%032x" % random.getrandbits(128)
            if not os.path.isdir(_mt_dir):
                os.makedirs(_mt_dir)
            with io.open(os.path.join(_mt_dir, "agent.json"), "w", encoding="utf-8") as f:
                f.write(json.dumps({"port": srv.getsockname()[1], "pid": os.getpid(), "token": token, "runtime": "renpy", "version": 1}, ensure_ascii=False))
            while True:
                conn, _ = srv.accept()
                t = threading.Thread(target=_mt_client, args=(conn, token))
                t.daemon = True
                t.start()
        except Exception:
            pass

    _mt_thread = threading.Thread(target=_mt_server)
    _mt_thread.daemon = True
    _mt_thread.start()
""";
}
