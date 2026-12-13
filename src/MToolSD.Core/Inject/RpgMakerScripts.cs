namespace MToolSD.Core.Inject;

/// <summary>注入 RPG Maker MV / MZ（NW.js）頁面的 JS。</summary>
public static class RpgMakerScripts
{
    /// <summary>
    /// 翻譯掛鉤：覆寫 Window_Base 繪字函式，畫字前查表替換；覆寫字型解決 CJK 缺字。
    /// </summary>
    public static string Hook(string fontFamily) => HookJs.Replace("__FONT__", Json.Quote(fontFamily ?? ""));

    /// <summary>重新讀 dict.json（取代整個字典）並刷新畫面，回傳字典條數；掛鉤不存在回 -1</summary>
    public const string Reload = "(function(){var t=window.__MToolsd;if(!t||!window.__MToolsdReload)return -1;window.__MToolsdReload();t.refresh();return t.count();})()";

    /// <summary>寫進遊戲資料夾的 mtoolsd/agent.js：翻譯掛鉤 + 記憶體檢視器 + Node TCP 代理</summary>
    public static string Agent(string agentDir, string fontFamily) =>
        AgentJs.Replace("__DIR__", Json.Quote(agentDir.Replace('\\', '/')))
               .Replace("__HOOK__", Hook(fontFamily))
               .Replace("__MEM__", MemJs);

    public const string Refresh = "(function(){var t=window.__MToolsd;if(!t)return false;return t.refresh();})()";

    public const string Stats = "(function(){var t=window.__MToolsd;if(!t)return null;return {count:t.count(),font:window.__MToolsdFont||'',version:t.version};})()";

    /// <summary>呼叫記憶體代理：op 與 JSON 參數。代理不存在時會先安裝。</summary>
    public static string MemCall(string op, string argsJson) =>
        "(function(){" + MemJs + ";return window.__MToolsdMem.call(" + Json.Quote(op) + "," + argsJson + ");})()";

    private const string HookJs = """
(function () {
  var W = window;
  if (W.__MToolsd) { return 'exists'; }
  var dict = Object.create(null);

  function lookup(s) {
    if (typeof s !== 'string' || !s) return s;
    var v = dict[s];
    if (v !== undefined && v !== null && v !== '') return v;
    var parts = s.split(/(\\[A-Za-z]+\[[^\]]*\]|\\.)/);
    if (parts.length === 1) return s;
    var changed = false;
    for (var i = 0; i < parts.length; i++) {
      var p = parts[i];
      if (!p || p.charCodeAt(0) === 92) continue;
      var t = dict[p];
      if (t !== undefined && t !== null && t !== '') { parts[i] = t; changed = true; }
    }
    return changed ? parts.join('') : s;
  }

  function patch(obj, name, wrap) {
    try {
      if (!obj || typeof obj[name] !== 'function') return false;
      obj[name] = wrap(obj[name]);
      return true;
    } catch (e) { return false; }
  }

  function refreshScene() {
    try {
      if (!W.SceneManager || !W.SceneManager._scene) return false;
      var sc = W.SceneManager._scene;
      var stack = [sc];
      while (stack.length) {
        var c = stack.pop();
        if (!c) continue;
        if (c !== sc && typeof c.refresh === 'function') { try { c.refresh(); } catch (e) {} }
        if (c.children) for (var i = 0; i < c.children.length; i++) stack.push(c.children[i]);
      }
      return true;
    } catch (e) { return false; }
  }

  W.__MToolsdFont = __FONT__;
  W.__MToolsd = {
    dict: dict,
    lookup: lookup,
    count: function () { return Object.keys(dict).length; },
    setDict: function (obj, replace) {
      var n = 0;
      if (replace) { for (var o in dict) delete dict[o]; }
      for (var k in obj) {
        if (!Object.prototype.hasOwnProperty.call(obj, k)) continue;
        if (dict[k] !== obj[k]) { dict[k] = obj[k]; n++; }
      }
      return n;
    },
    refresh: refreshScene,
    version: '2.0.0'
  };

  if (W.Window_Base && W.Window_Base.prototype) {
    var wb = W.Window_Base.prototype;
    patch(wb, 'convertEscapeCharacters', function (orig) {
      return function (text) { return orig.call(this, lookup(text)); };
    });
    patch(wb, 'drawText', function (orig) {
      return function (text, x, y, w, a) { return orig.call(this, lookup(text), x, y, w, a); };
    });
    patch(wb, 'drawTextEx', function (orig) {
      return function (text, x, y, w) { return orig.call(this, lookup(text), x, y, w); };
    });
    patch(wb, 'standardFontFace', function (orig) {
      return function () { return W.__MToolsdFont || orig.call(this); };
    });
  }
  if (W.Game_System && W.Game_System.prototype) {
    patch(W.Game_System.prototype, 'mainFontFace', function (orig) {
      return function () { return W.__MToolsdFont ? W.__MToolsdFont + ', ' + orig.call(this) : orig.call(this); };
    });
  }
  if (W.Window_Help && W.Window_Help.prototype) {
    patch(W.Window_Help.prototype, 'setText', function (orig) {
      return function (text) { return orig.call(this, lookup(text)); };
    });
  }
  if (W.Game_Message && W.Game_Message.prototype) {
    patch(W.Game_Message.prototype, 'setChoices', function (orig) {
      return function (choices) {
        return orig.apply(this, [(choices || []).map(function (c) { return lookup(c); })].concat([].slice.call(arguments, 1)));
      };
    });
    patch(W.Game_Message.prototype, 'setSpeakerName', function (orig) {
      return function (name) { return orig.call(this, lookup(name)); };
    });
  }
  refreshScene();
  return 'installed';
})()
""";

    /// <summary>
    /// 通用 JS 物件檢視器，操作與 Unity 遊戲內代理相同（roots/children/dump/apply/set/find），
    /// 路徑第一段是 {"js":"$gameParty"}，之後是屬性名字串或 {"i":n}。
    /// </summary>
    private const string MemJs = """
if (!window.__MToolsdMem) (function () {
  var W = window;
  var MAX_ITEMS = 2000;
  function isValue(v) { var t = typeof v; return v === null || v === undefined || t === 'number' || t === 'string' || t === 'boolean'; }
  function kindOf(v) {
    if (v === null || v === undefined) return 'null';
    if (isValue(v)) return 'value';
    if (typeof v === 'function') return 'func';
    if (Array.isArray(v)) return 'list';
    if (typeof Bitmap !== 'undefined' && v instanceof Bitmap) return 'unityref';
    if (typeof PIXI !== 'undefined' && PIXI.DisplayObject && v instanceof PIXI.DisplayObject) return 'unityref';
    if (typeof HTMLElement !== 'undefined' && v instanceof HTMLElement) return 'unityref';
    return 'object';
  }
  function typeName(v) {
    if (v === null || v === undefined) return 'null';
    if (Array.isArray(v)) return 'Array';
    var t = typeof v;
    if (t !== 'object') return t;
    return (v.constructor && v.constructor.name) || 'Object';
  }
  function keys(o) {
    var out = [];
    try { for (var k in o) { if (Object.prototype.hasOwnProperty.call(o, k)) { var v; try { v = o[k]; } catch (e) { continue; } if (typeof v !== 'function') out.push(k); } } } catch (e) {}
    return out;
  }
  function resolve(path) {
    if (!path || !path.length || !path[0] || !path[0].js) throw new Error('路徑錯誤');
    var name = String(path[0].js);
    if (!/^[A-Za-z_$][\w$]*$/.test(name)) throw new Error('不合法的根：' + name);
    var cur = W[name];
    var parent = W, key = name;
    for (var i = 1; i < path.length; i++) {
      var seg = path[i];
      if (cur === null || cur === undefined) throw new Error('路徑中斷：' + key);
      parent = cur;
      if (seg && typeof seg === 'object') key = ('i' in seg) ? seg.i : seg.k;
      else key = seg;
      cur = cur[key];
    }
    return { value: cur, parent: parent, key: key };
  }
  function node(name, seg, v) {
    var k = kindOf(v);
    var n = { name: name, seg: seg, type: typeName(v), kind: k, editable: k === 'value' || k === 'null' };
    if (k === 'value' || k === 'null') n.value = v === undefined ? null : v;
    if (k === 'list') n.count = v.length;
    if (k === 'object') n.count = keys(v).length;
    return n;
  }
  function children(path) {
    var v = resolve(path).value, out = [];
    if (Array.isArray(v)) {
      for (var i = 0; i < v.length && i < MAX_ITEMS; i++) {
        var item = v[i];
        var label = '[' + i + ']';
        if (item && typeof item === 'object' && typeof item.name === 'string' && item.name) label += ' ' + item.name;
        out.push(node(label, { i: i }, item));
      }
    } else if (v && typeof v === 'object') {
      var ks = keys(v);
      for (var j = 0; j < ks.length && j < MAX_ITEMS; j++) {
        var x; try { x = v[ks[j]]; } catch (e) { continue; }
        out.push(node(ks[j], ks[j], x));
      }
    }
    return out;
  }
  function dump(v, depth, seen) {
    var k = kindOf(v);
    if (k === 'value' || k === 'null') return v === undefined ? null : v;
    if (k === 'func') return undefined;
    if (k === 'unityref') return { $ref: typeName(v) };
    if (seen.indexOf(v) >= 0) return { $ref: typeName(v) };
    if (depth <= 0) return { $more: typeName(v) };
    seen.push(v);
    var out;
    if (Array.isArray(v)) {
      out = [];
      for (var i = 0; i < v.length && i < MAX_ITEMS; i++) out.push(dump(v[i], depth - 1, seen));
    } else {
      out = {};
      var ks = keys(v);
      for (var j = 0; j < ks.length; j++) { var d = dump(v[ks[j]], depth - 1, seen); if (d !== undefined) out[ks[j]] = d; }
    }
    seen.pop();
    return out;
  }
  function convert(old, nv) {
    if (typeof old === 'number') { var n = Number(nv); if (!isFinite(n)) throw new Error('不是數字：' + nv); return n; }
    if (typeof old === 'boolean') return nv === true || nv === 'true' || nv === 1;
    if (typeof old === 'string') return nv === null ? '' : String(nv);
    return nv;
  }
  function apply(target, data, label, rep) {
    if (Array.isArray(data)) {
      if (!Array.isArray(target)) { rep.errors.push(label + '：不是陣列'); return; }
      for (var i = 0; i < data.length && i < target.length; i++) applySlot(target, i, data[i], label + '[' + i + ']', rep);
      return;
    }
    if (data && typeof data === 'object') {
      if (!target || typeof target !== 'object') { rep.errors.push(label + '：不是物件'); return; }
      for (var k in data) {
        if (!Object.prototype.hasOwnProperty.call(data, k) || k.charAt(0) === '$') continue;
        applySlot(target, k, data[k], label + '.' + k, rep);
      }
    }
  }
  function applySlot(obj, key, nv, label, rep) {
    var old = obj[key];
    if (nv && typeof nv === 'object') {
      if (nv.$ref || nv.$more) return;
      apply(old, nv, label, rep);
      return;
    }
    if (!isValue(old)) { if (nv !== null) rep.errors.push(label + '：型別不符'); return; }
    try {
      var cv = convert(old, nv);
      if (cv !== old) { obj[key] = cv; rep.changed++; }
    } catch (e) { rep.errors.push(label + '：' + e.message); }
  }
  function roots(filter) {
    var f = (filter || '').toLowerCase();
    var game = [], data = [], other = [];
    var names = Object.getOwnPropertyNames(W);
    for (var i = 0; i < names.length; i++) {
      var n = names[i];
      if (f && n.toLowerCase().indexOf(f) < 0) continue;
      // 只碰遊戲自己的全域：讀 window 上的宿主物件（nw、chrome、document…）在新版 NW.js 會讓渲染行程崩潰
      if (!/^(\$[A-Za-z]|ConfigManager$|PluginManager$|SceneManager$|BattleManager$|AudioManager$|ImageManager$|TextManager$|SoundManager$|DataManager$|StorageManager$)/.test(n)) continue;
      var v; try { v = W[n]; } catch (e) { continue; }
      if (!v || typeof v !== 'object') continue;
      var entry = { type: n, members: Array.isArray(v) ? v.length : keys(v).length };
      if (n.indexOf('$game') === 0) game.push(entry);
      else if (n.indexOf('$data') === 0) data.push(entry);
      else other.push(entry);
    }
    function by(a, b) { return a.type < b.type ? -1 : 1; }
    return { game: game.sort(by), data: data.sort(by), other: other.sort(by) };
  }
  function find(query, mode, root, depth, max) {
    var results = [], qn = Number(query), isNum = query !== '' && isFinite(qn);
    var starts = root ? [root] : (function () { var r = roots(''), a = []; r.game.forEach(function (e) { a.push([{ js: e.type }]); }); return a; })();
    var queue = [], seen = typeof Set === 'function' ? new Set() : null, seenArr = [], budget = 300000, t0 = Date.now();
    starts.forEach(function (p) { try { queue.push([p, resolve(p).value, 0]); } catch (e) {} });
    while (queue.length && results.length < max && budget-- > 0 && Date.now() - t0 < 4000) {
      var item = queue.shift(), path = item[0], v = item[1], d = item[2];
      if (!v || typeof v !== 'object' || kindOf(v) === 'unityref') continue;
      if (seen) { if (seen.has(v)) continue; seen.add(v); } else { if (seenArr.indexOf(v) >= 0) continue; seenArr.push(v); }
      var isArr = Array.isArray(v), ks = isArr ? null : keys(v), len = isArr ? Math.min(v.length, MAX_ITEMS) : ks.length;
      for (var i = 0; i < len; i++) {
        var key = isArr ? i : ks[i], x; try { x = v[key]; } catch (e) { continue; }
        var seg = isArr ? { i: i } : key, cp = path.concat([seg]), name = isArr ? '[' + i + ']' : key, ck = kindOf(x), hit;
        if (mode === 'value') hit = ck === 'value' && (typeof x === 'number' ? isNum && x === qn : typeof x === 'string' ? query !== '' && x.indexOf(query) >= 0 : String(x) === query);
        else hit = String(name).toLowerCase().indexOf(query.toLowerCase()) >= 0;
        if (hit) {
          var r = { path: cp, name: name, type: typeName(x), kind: ck };
          if (ck === 'value') r.value = x;
          results.push(r);
          if (results.length >= max) break;
        }
        if ((ck === 'object' || ck === 'list') && d + 1 < depth) queue.push([cp, x, d + 1]);
      }
    }
    return results;
  }
  W.__MToolsdMem = {
    call: function (op, a) {
      a = a || {};
      switch (op) {
        case 'roots': return roots(a.filter);
        case 'children': return children(a.path);
        case 'dump': return dump(resolve(a.path).value, a.depth || 6, []);
        case 'apply': {
          var rep = { changed: 0, errors: [] }, r = resolve(a.path);
          if (a.data !== null && typeof a.data === 'object') apply(r.value, a.data, '', rep);
          else applySlot(r.parent, r.key, a.data, String(r.key), rep);
          return rep;
        }
        case 'set': {
          var s = resolve(a.path);
          s.parent[s.key] = isValue(s.value) ? convert(s.value, a.value) : a.value;
          return true;
        }
        case 'find': return find(String(a.query || ''), a.mode || 'name', a.root || null, a.depth || 5, a.max || 300);
        default: throw new Error('不支援的操作：' + op);
      }
    }
  };
})()
""";

    /// <summary>快速修改面板用的快照（金錢、角色、變數、開關、道具）。</summary>
    public const string CheatSnapshot = """
(function(){
  if (typeof $gameParty === 'undefined' || !$gameParty || typeof $gameVariables === 'undefined' || !$dataSystem) {
    return {ready:false};
  }
  var S=$dataSystem,V=$gameVariables,W=$gameSwitches,P=$gameParty,A=$gameActors;
  function list(data){
    if (!data) return [];
    return Object.keys(data).filter(function(k){return data[k]&&data[k].name;}).map(function(k){
      return {id:Number(k),name:data[k].name,count:P.numItems(data[k])};
    });
  }
  return {
    ready: true,
    gold: P.gold(),
    variables: (S.variables||[]).map(function(n,i){return {id:i,name:n||'',value:V.value(i)};}).filter(function(x){return x.id>0}),
    switches: (S.switches||[]).map(function(n,i){return {id:i,name:n||'',value:!!W.value(i)};}).filter(function(x){return x.id>0}),
    actors: (A._data||[]).filter(function(a){return a&&a.actorId&&a.actorId()}).map(function(a){
      return {id:a.actorId(),name:a.name(),level:a.level,hp:a.hp,mp:a.mp,mhp:a.mhp,mmp:a.mmp};
    }),
    items: list($dataItems),
    weapons: list($dataWeapons),
    armors: list($dataArmors)
  };
})()
""";

    private const string AgentJs = """
// MToolSD runtime agent（由 MToolSD 產生；移除執行期即可還原）
(function () {
  var W = window;
  var DIR = __DIR__;
  var nodeReq = typeof require === 'function' ? require : null;
  function log(m, e) { try { console.log('[MToolSD] ' + m, e || ''); } catch (x) {} }
  function installHook() { return __HOOK__; }
  __MEM__
  function loadDict() {
    if (!nodeReq || !W.__MToolsd) return 0;
    try {
      var fs = nodeReq('fs'), p = DIR + '/dict.json';
      if (fs.existsSync(p)) W.__MToolsd.setDict(JSON.parse(fs.readFileSync(p, 'utf8').replace(/^\uFEFF/, '')), true);
    } catch (e) { log('dict.json', e); }
    return W.__MToolsd.count();
  }
  W.__MToolsdReload = loadDict;
  var tries = 0;
  (function waitClasses() {
    if (W.Window_Base && W.Game_Message && W.Scene_Base && W.SceneManager) {
      try { installHook(); loadDict(); W.__MToolsd.refresh(); } catch (e) { log('hook', e); }
      return;
    }
    if (++tries < 2400) setTimeout(waitClasses, 25);
  })();

  if (!nodeReq) { log('沒有 Node（require），代理不啟動'); return; }
  var net = nodeReq('net'), fs = nodeReq('fs'), crypto = nodeReq('crypto');
  var G = typeof global !== 'undefined' ? global : W;
  if (G.__mtoolsdServer) { try { G.__mtoolsdServer.close(); } catch (e) {} }
  var token = crypto.randomBytes(16).toString('hex');

  function send(sock, obj) {
    var line;
    try { line = JSON.stringify(obj); }
    catch (e) { line = JSON.stringify({ id: obj.id, ok: false, error: '結果無法序列化：' + e.message }); }
    try { sock.write(line + '\n'); } catch (e) {}
  }
  function fail(sock, id, e) { send(sock, { id: id, ok: false, error: String((e && (e.stack || e.message)) || e) }); }
  function handle(sock, line) {
    var req;
    try { req = JSON.parse(line); } catch (e) { return; }
    var id = req.id;
    if (req.token !== token) return fail(sock, id, 'bad token');
    try {
      if (req.op === 'ping') return send(sock, { id: id, ok: true, result: 'pong' });
      if (req.op !== 'eval') return fail(sock, id, 'unknown op ' + req.op);
      var v = (0, eval)(String(req.code));
      if (v && typeof v.then === 'function')
        v.then(function (r) { send(sock, { id: id, ok: true, result: r === undefined ? null : r }); }, function (e) { fail(sock, id, e); });
      else send(sock, { id: id, ok: true, result: v === undefined ? null : v });
    } catch (e) { fail(sock, id, e); }
  }
  var srv = net.createServer(function (sock) {
    sock.setEncoding('utf8');
    sock.setNoDelay(true);
    var buf = '';
    sock.on('data', function (d) {
      buf += d;
      var i;
      while ((i = buf.indexOf('\n')) >= 0) {
        var line = buf.slice(0, i);
        buf = buf.slice(i + 1);
        if (line.trim()) handle(sock, line);
      }
    });
    sock.on('error', function () {});
  });
  srv.on('error', function (e) { log('agent', e); });
  srv.listen(0, '127.0.0.1', function () {
    try {
      fs.writeFileSync(DIR + '/agent.json', JSON.stringify({ port: srv.address().port, pid: process.pid, token: token, engine: 'rpgmaker' }));
      log('ready on ' + srv.address().port);
    } catch (e) { log('agent.json', e); }
  });
  G.__mtoolsdServer = srv;
  W.addEventListener('unload', function () { try { srv.close(); } catch (e) {} });
})();
""";
}
