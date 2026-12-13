using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace MToolSD.Agent
{
    /// <summary>
    /// 桌面端 ⇄ 遊戲內的通道：127.0.0.1 上的 TCP，一行一個 JSON 請求／回應。
    /// 連線埠與存取權杖寫在 agent.json，桌面端讀這個檔案來連線。
    /// 所有反射操作都排進佇列，由 Unity 主執行緒的 Pump() 執行（Unity API 只能在主執行緒呼叫）。
    /// </summary>
    public static class AgentServer
    {
        private sealed class Request
        {
            public OrderedMap Body;
            public string Response;
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
        }

        private static readonly Queue<Request> Queue = new Queue<Request>();
        private static readonly object Gate = new object();
        private static TcpListener _listener;
        private static string _token;
        private static string _runtime;
        private static Action<string> _log;
        private static int _mainThreadId = -1;

        public static void Start(string dir, string runtime, Action<string> log)
        {
            if (_listener != null) return;
            _runtime = runtime;
            _log = log ?? (_ => { });
            try
            {
                _token = Guid.NewGuid().ToString("N");
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                var info = new OrderedMap();
                info["port"] = (long)port;
                info["pid"] = (long)Process.GetCurrentProcess().Id;
                info["token"] = _token;
                info["runtime"] = runtime;
                info["version"] = "1";
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "agent.json"), MiniJson.Write(info), new UTF8Encoding(false));
                var thread = new Thread(AcceptLoop) { IsBackground = true, Name = "MToolSD.Agent" };
                thread.Start();
                _log("[MToolSD] agent listening on 127.0.0.1:" + port);
            }
            catch (Exception ex)
            {
                _log("[MToolSD] agent start failed: " + ex.Message);
            }
        }

        private static void AcceptLoop()
        {
            while (true)
            {
                TcpClient client;
                try { client = _listener.AcceptTcpClient(); }
                catch { return; }
                var t = new Thread(() => Serve(client)) { IsBackground = true, Name = "MToolSD.Agent.Client" };
                t.Start();
            }
        }

        private static void Serve(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream, new UTF8Encoding(false));
                    var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (line.Length == 0) continue;
                        writer.WriteLine(Handle(line));
                    }
                }
                catch { /* 連線中斷 */ }
            }
        }

        private static string Handle(string line)
        {
            OrderedMap body;
            try { body = MiniJson.Parse(line) as OrderedMap; }
            catch (Exception ex) { return Error(null, "JSON 格式錯誤：" + ex.Message); }
            if (body == null) return Error(null, "請求必須是 JSON 物件");
            var id = body["id"];
            if (body.GetString("token") != _token) return Error(id, "權杖錯誤");
            if (body.GetString("op") == "ping") return Ok(id, _runtime);

            var req = new Request { Body = body };
            lock (Gate) Queue.Enqueue(req);
            // 遊戲在讀取畫面／暫停時主執行緒可能很久才輪到，給足時間
            if (!req.Done.WaitOne(TimeSpan.FromSeconds(20))) return Error(id, "遊戲主執行緒沒有回應（遊戲可能在讀取中或已暫停）");
            return req.Response;
        }

        /// <summary>每幀從 Unity 主執行緒呼叫</summary>
        public static void Pump()
        {
            if (_listener == null) return;
            if (_mainThreadId < 0) _mainThreadId = Thread.CurrentThread.ManagedThreadId;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 200)
            {
                Request req;
                lock (Gate)
                {
                    if (Queue.Count == 0) return;
                    req = Queue.Dequeue();
                }
                try { req.Response = Execute(req.Body); }
                catch (Exception ex)
                {
                    while (ex.InnerException != null && ex is System.Reflection.TargetInvocationException) ex = ex.InnerException;
                    req.Response = Error(req.Body["id"], ex.Message);
                }
                req.Done.Set();
            }
        }

        private static string Execute(OrderedMap body)
        {
            var id = body["id"];
            var op = body.GetString("op");
            var path = body["path"] as List<object>;
            switch (op)
            {
                case "roots":
                    return Ok(id, Inspector.Roots(body.GetString("filter")));
                case "children":
                    return Ok(id, Inspector.Children(Inspector.Resolve(path)));
                case "dump":
                    return Ok(id, Inspector.Dump(Inspector.Resolve(path), (int)body.GetLong("depth", 4)));
                case "apply":
                {
                    var report = Inspector.Apply(Inspector.Resolve(path), body["data"]);
                    var r = new OrderedMap();
                    r["changed"] = (long)report.Changed;
                    r["errors"] = report.Errors;
                    return Ok(id, r);
                }
                case "set":
                    return Ok(id, (long)Inspector.SetValue(Inspector.Resolve(path), body["value"]));
                case "find":
                    return Ok(id, Inspector.Find(body.GetString("query") ?? "", body.GetString("mode") ?? "name",
                        (int)body.GetLong("depth", 4), (int)body.GetLong("max", 300)));
                default:
                    return Error(id, "不支援的操作：" + op);
            }
        }

        private static string Ok(object id, object result)
        {
            var sb = new StringBuilder(1024);
            sb.Append("{\"id\":");
            MiniJson.Write(sb, id);
            sb.Append(",\"ok\":true,\"result\":");
            MiniJson.Write(sb, result);
            sb.Append('}');
            return sb.ToString();
        }

        private static string Error(object id, string message)
        {
            var sb = new StringBuilder(128);
            sb.Append("{\"id\":");
            MiniJson.Write(sb, id);
            sb.Append(",\"ok\":false,\"error\":");
            MiniJson.WriteString(sb, message ?? "未知錯誤");
            sb.Append('}');
            return sb.ToString();
        }
    }
}
