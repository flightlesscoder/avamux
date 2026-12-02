using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Avamux.TestSupport;

/// <summary>A small HTTP server on a free port: each request goes to <see cref="Handle"/> (method, path, body) → (status, type, body).</summary>
public sealed class Http : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    public int Port { get; }
    public string Url => $"http://127.0.0.1:{Port}";
    public List<(string Method, string Path, byte[] Body, string? Type)> Seen { get; } = [];
    public Func<string, string, byte[], (int Status, string Type, byte[] Body)> Handle { get; set; } = (_, _, _) => (404, "text/plain", "no"u8.ToArray());

    public Http()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token); } catch { return; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var head = new List<byte>();
        var one = new byte[1];
        while (await stream.ReadAsync(one) == 1) { head.Add(one[0]); if (head.Count >= 4 && head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n') break; }
        var lines = Encoding.ASCII.GetString(head.ToArray()).Split("\r\n");
        var first = lines[0].Split(' ');
        if (first.Length < 2) return;
        var length = lines.Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)).Select(p => int.Parse(p[1].Trim())).FirstOrDefault();
        var type = lines.Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Trim().Equals("Content-Type", StringComparison.OrdinalIgnoreCase)).Select(p => p[1].Trim()).FirstOrDefault();
        var body = new byte[length];
        var read = 0;
        while (read < length) { var n = await stream.ReadAsync(body.AsMemory(read)); if (n == 0) break; read += n; }
        lock (Seen) Seen.Add((first[0], first[1], body, type));
        var (status, ctype, payload) = Handle(first[0], first[1], body);
        var header = $"HTTP/1.1 {status} X\r\nContent-Type: {ctype}\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header));
        await stream.WriteAsync(payload);
    }

    public static (int, string, byte[]) Json(JsonNode node, int status = 200) => (status, "application/json", Encoding.UTF8.GetBytes(node.ToJsonString()));

    public ValueTask DisposeAsync() { _stop.Cancel(); _listener.Stop(); return ValueTask.CompletedTask; }
}

