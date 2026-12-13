using System.Diagnostics;
using MToolSD.Core.Engines;

// 開發用：對真實遊戲跑偵測與擷取，檢查數量與樣本。
// 用法：MToolSD.Cli extract <遊戲資料夾> [來源語言] [樣本數]
Console.OutputEncoding = System.Text.Encoding.UTF8;
if (args.Length >= 2 && args[0] == "pak")
{
    using var pak = MToolSD.Core.Engines.Unreal.UnrealPak.Open(args[1]);
    Console.WriteLine($"v{pak.Version} mount={pak.MountPoint} err={pak.Error} methods={string.Join(",", pak.CompressionMethods)} entries={pak.Entries.Count}");
    var lr = pak.Entries.FirstOrDefault(e => e.Name.EndsWith(".locres"));
    if (lr != null) { var d = pak.Read(lr)!; Console.WriteLine(Convert.ToHexString(d, 0, 48)); var l = MToolSD.Core.Engines.Unreal.UnrealExtractor.ParseLocres(d); Console.WriteLine($"locres strings={l.Count} sample={string.Join(" | ", l.Take(5))}"); }
    foreach (var e in pak.Entries.Take(40)) Console.WriteLine($"  {e.Name} size={e.Size} u={e.UncompressedSize} m={pak.MethodName(e)} enc={e.Encrypted} blocks={e.Blocks.Count}");
    return 0;
}
if (args.Length >= 1 && args[0] == "covers")
{
    var st = new MToolSD.Core.Store(MToolSD.Core.Store.DefaultDataDir());
    foreach (var pr in st.Projects)
    {
        var f = MToolSD.Core.Covers.Cached(st, pr) ?? await MToolSD.Core.Covers.FetchAsync(st, pr, CancellationToken.None);
        Console.WriteLine($"{pr.Name,-40} kw=[{string.Join(" | ", MToolSD.Core.Covers.Keywords(pr))}] -> {(f == null ? "none" : new FileInfo(f).Length + " bytes")}");
    }
    return 0;
}
if (args.Length >= 2 && args[0] == "live")
{
    // 啟動遊戲、注入，然後測試記憶體後端：roots → children → find
    // MT_PROJECT=<id 前綴>：用使用者現有的專案（只讀，不存檔），可看到譯文實際套用
    var pid = Environment.GetEnvironmentVariable("MT_PROJECT");
    var store = new MToolSD.Core.Store(string.IsNullOrEmpty(pid) ? Path.Combine(Path.GetTempPath(), "mtoolsd-cli") : MToolSD.Core.Store.DefaultDataDir());
    var proj = string.IsNullOrEmpty(pid)
        ? MToolSD.Core.ProjectService.Create(store, args[1])
        : store.Projects.First(p => p.Id.StartsWith(pid));
    Console.WriteLine($"project {proj.Engine.Id} entries={proj.Entries.Count}");
    var (sess, lr) = await MToolSD.Core.GameSession.LaunchAsync(proj, store.Settings,
        () => throw new InvalidOperationException("no translator"), MToolSD.Core.LiveMode.Capture, CancellationToken.None);
    Console.WriteLine($"launch injected={lr.Injected} {lr.Message}");
    try
    {
        var mem = sess.Memory!;
        if (args.Length > 3) for (var t = 0; t < int.Parse(args[3]); t++) { await Task.Delay(1000); Console.WriteLine($"  t={t} running={sess.IsRunning}"); }
        var evalCode = Environment.GetEnvironmentVariable("MT_EVAL");
        if (!string.IsNullOrEmpty(evalCode) && sess.JsAgent != null)
        {
            Console.WriteLine("eval → " + (await sess.JsAgent.CallAsync("eval", new System.Text.Json.Nodes.JsonObject { ["code"] = evalCode }, CancellationToken.None))?.ToJsonString());
            await Task.Delay(2500);
        }
        var shot = Environment.GetEnvironmentVariable("MT_SHOT");
        if (!string.IsNullOrEmpty(shot))
        {
            sess.Process.Refresh();
            var psi = new ProcessStartInfo("powershell", $"-NoProfile -ExecutionPolicy Bypass -File \"{Environment.GetEnvironmentVariable("MT_SHOTPS")}\" -out \"{shot}\" -procId {sess.Process.Id}") { UseShellExecute = false };
            Process.Start(psi)!.WaitForExit();
        }
        var roots = await mem.RootsAsync(null, CancellationToken.None);
        foreach (var g in roots) { Console.WriteLine($"# {g.Title} ({g.Items.Count})"); foreach (var n in g.Items.Take(8)) Console.WriteLine($"   {n.Name} [{n.Kind}] {n.ValueText} count={n.Count}"); }
        var first = roots.SelectMany(g => g.Items).FirstOrDefault(n => n.CanExpand);
        if (first != null)
        {
            var kids = await mem.ChildrenAsync(first.Path, CancellationToken.None);
            Console.WriteLine($"children of {first.Name}: {kids.Count}");
            foreach (var k in kids.Take(15)) Console.WriteLine($"   {k.Name} : {k.Type} = {k.ValueText} edit={k.Editable}");
        }
        if (args.Length > 2)
        {
            var hits = await mem.FindAsync(args[2], true, CancellationToken.None);
            Console.WriteLine($"find '{args[2]}': {hits.Count}");
            foreach (var h in hits.Take(10)) Console.WriteLine($"   {MToolSD.Core.Memory.MemoryPath.Display(h.Path)} = {h.Value}");
        }
        // 寫入測試：找第一個可編輯的數值欄位，set → 讀回；再 dump → 改 → apply
        var testPath = Environment.GetEnvironmentVariable("MT_SETPATH");
        if (!string.IsNullOrEmpty(testPath))
        {
            var path = (System.Text.Json.Nodes.JsonArray)System.Text.Json.Nodes.JsonNode.Parse(testPath)!;
            var parent = new System.Text.Json.Nodes.JsonArray(path.Take(path.Count - 1).Select(n => n?.DeepClone()).ToArray());
            var leaf = path[^1]!.ToString();
            string Read(List<MToolSD.Core.Memory.MemoryNode> l) => l.FirstOrDefault(n => n.Name == leaf)?.ValueText ?? "?";
            Console.WriteLine($"before {leaf} = {Read(await mem.ChildrenAsync(parent, CancellationToken.None))}");
            await mem.SetAsync(path, 123456, CancellationToken.None);
            Console.WriteLine($"after set {leaf} = {Read(await mem.ChildrenAsync(parent, CancellationToken.None))}");
            var dump = await mem.DumpAsync(parent, 1, CancellationToken.None);
            Console.WriteLine("dump: " + dump?.ToJsonString()[..Math.Min(300, dump.ToJsonString().Length)]);
            if (dump is System.Text.Json.Nodes.JsonObject o && o.ContainsKey(leaf))
            {
                o[leaf] = 777;
                var r = await mem.ApplyAsync(parent, o, CancellationToken.None);
                Console.WriteLine($"apply changed={r.Changed} errors={string.Join(";", r.Errors)}");
                Console.WriteLine($"after apply {leaf} = {Read(await mem.ChildrenAsync(parent, CancellationToken.None))}");
            }
        }
    }
    catch (Exception ex) { Console.WriteLine("ERR " + ex); }
    finally { sess.Kill(); }
    return 0;
}
if (args.Length < 2 || args[0] != "extract") { Console.WriteLine("usage: extract <gameDir> [lang] [samples]"); return 1; }
var lang = args.Length > 2 ? args[2] : "ja";
var samples = args.Length > 3 ? int.Parse(args[3]) : 12;
var sw = Stopwatch.StartNew();
var engine = Detect.Run(args[1]);
Console.WriteLine($"engine={engine.Id} name={engine.Name} unity={engine.Unity?.Mode} exe={engine.ExePath} ({sw.ElapsedMilliseconds} ms)");
var res = Extraction.Run(engine, lang);
Console.WriteLine($"items={res.Items.Count} files={res.Files} approx={res.Approximate} ({sw.ElapsedMilliseconds} ms)");
foreach (var w in res.Warnings) Console.WriteLine("  ! " + w);
var rnd = new Random(1);
foreach (var it in res.Items.OrderBy(_ => rnd.Next()).Take(samples))
    Console.WriteLine($"  [{it.Where}] {it.Text.Replace("\n", "\\n")[..Math.Min(80, it.Text.Length)]}");
return 0;
