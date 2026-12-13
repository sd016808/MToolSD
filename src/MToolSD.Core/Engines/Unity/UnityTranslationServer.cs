using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MToolSD.Core.Engines.Unity;

/// <summary>
/// XUnity.AutoTranslator 的 CustomTranslate 端點（GET /translate?text=...）。
/// 只接受 127.0.0.1；請求並行處理（API 併發數與去重由呼叫端控制）。
/// </summary>
public sealed class UnityTranslationServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<string, CancellationToken, Task<string>> _handler;
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}/translate";

    public UnityTranslationServer(Func<string, CancellationToken, Task<string>> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 8192, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync(_cts.Token);
            if (string.IsNullOrEmpty(requestLine)) return;
            string? header;
            do { header = await reader.ReadLineAsync(_cts.Token); } while (!string.IsNullOrEmpty(header));

            var parts = requestLine.Split(' ');
            var target = parts.Length > 1 ? parts[1] : "/";
            var q = target.IndexOf('?');
            var pathOnly = q >= 0 ? target[..q] : target;
            var query = q >= 0 ? target[(q + 1)..] : "";

            if (pathOnly == "/health") { await WriteAsync(stream, 200, "ok"); return; }
            if (pathOnly != "/translate") { await WriteAsync(stream, 404, "not found"); return; }

            var text = "";
            foreach (var kv in query.Split('&'))
            {
                var eq = kv.IndexOf('=');
                if (eq > 0 && kv[..eq] == "text") text = Uri.UnescapeDataString(kv[(eq + 1)..].Replace('+', ' '));
            }
            if (text.Length == 0) { await WriteAsync(stream, 200, ""); return; }

            string result;
            try { result = await _handler(text, _cts.Token); }
            catch { result = text; }
            await WriteAsync(stream, 200, result);
        }
        catch { /* 用戶端斷線 */ }
    }

    private static async Task WriteAsync(NetworkStream stream, int status, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Not Found")}\r\nContent-Type: text/plain; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head));
        await stream.WriteAsync(bytes);
    }

    public ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch { /* ignore */ }
        return ValueTask.CompletedTask;
    }
}
