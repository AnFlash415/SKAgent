// 本机假 OpenAI 兼容网关（.NET 10 文件程序）：
//   dotnet run FakeGateway.cs -- <端口> [--record <目录>] [--responses <目录>]
//
// 两个用途：
//  1. 启动耗时基准（startup.ps1）：不带参数时对任意请求立即回一段固定 SSE（正文 "OK" + 末尾 usage），
//     `SKAgent -p` 的耗时只剩「进程启动 + 组装 + 一次往返」，与模型快慢无关。
//  2. 协议对照（移除 Semantic Kernel 前后）：--record 把每个请求体按序号落盘（req-001.json …），
//     --responses 按请求序号回放脚本化响应（001.sse / 001.json，流式请求取 .sse、非流式取 .json；
//     某个序号没有文件时沿用最后一个），新旧两版各跑一遍同一场景，再对比请求体。
// 用 TcpListener 而不是 HttpListener：后者在 Windows 上监听 127.0.0.1 需要 URL ACL。
using System.Net;
using System.Net.Sockets;
using System.Text;

var port = args.Length > 0 && int.TryParse(args[0], out var p) ? p : 18999;
string? recordDir = null, responsesDir = null;
for (var i = 1; i < args.Length - 1; i++)
{
    if (args[i] == "--record") recordDir = args[++i];
    else if (args[i] == "--responses") responsesDir = args[++i];
}
if (recordDir is not null) Directory.CreateDirectory(recordDir);

var listener = new TcpListener(IPAddress.Loopback, port);
listener.Start();
Console.WriteLine($"fake gateway listening on 127.0.0.1:{port}");

const string DefaultSse =
    "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"fake\",\"choices\":[{\"index\":0,\"delta\":{\"role\":\"assistant\",\"content\":\"OK\"},\"finish_reason\":null}]}\n\n" +
    "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"fake\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n" +
    "data: {\"id\":\"c1\",\"object\":\"chat.completion.chunk\",\"created\":0,\"model\":\"fake\",\"choices\":[],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":1,\"total_tokens\":11}}\n\n" +
    "data: [DONE]\n\n";

const string DefaultJson =
    "{\"id\":\"c1\",\"object\":\"chat.completion\",\"created\":0,\"model\":\"fake\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"OK\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":10,\"completion_tokens\":1,\"total_tokens\":11}}";

var counter = 0;
var gate = new object();

while (true)
{
    var client = await listener.AcceptTcpClientAsync();
    _ = Task.Run(async () =>
    {
        using var c = client;
        var stream = c.GetStream();
        var (head, body) = await ReadRequestAsync(stream);
        if (!head.StartsWith("POST", StringComparison.Ordinal)) return;

        int seq;
        lock (gate) seq = ++counter;
        if (recordDir is not null)
            await File.WriteAllTextAsync(Path.Combine(recordDir, $"req-{seq:000}.json"), body);

        var streaming = body.Contains("\"stream\":true", StringComparison.Ordinal);
        var payload = PickResponse(seq, streaming) ?? (streaming ? DefaultSse : DefaultJson);
        var bytes = Encoding.UTF8.GetBytes(payload);
        var header = Encoding.ASCII.GetBytes(
            "HTTP/1.1 200 OK\r\n" +
            $"Content-Type: {(streaming ? "text/event-stream" : "application/json")}\r\n" +
            $"Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(header);
        await stream.WriteAsync(bytes);
    });
}

string? PickResponse(int seq, bool streaming)
{
    if (responsesDir is null) return null;
    var ext = streaming ? ".sse" : ".json";
    for (var i = seq; i >= 1; i--)
    {
        var file = Path.Combine(responsesDir, $"{i:000}{ext}");
        if (File.Exists(file)) return File.ReadAllText(file);
    }
    return null;
}

// 读完请求头 + Content-Length 指定的请求体
static async Task<(string Head, string Body)> ReadRequestAsync(NetworkStream stream)
{
    var buffer = new List<byte>();
    var chunk = new byte[65536];
    int headerEnd = -1, contentLength = 0;
    while (true)
    {
        var n = await stream.ReadAsync(chunk);
        if (n <= 0) break;
        buffer.AddRange(chunk.AsSpan(0, n).ToArray());
        if (headerEnd < 0)
        {
            var text = Encoding.ASCII.GetString(buffer.ToArray());
            headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd < 0) continue;
            foreach (var line in text[..headerEnd].Split("\r\n"))
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    contentLength = int.Parse(line["Content-Length:".Length..].Trim());
        }
        if (buffer.Count >= headerEnd + 4 + contentLength) break;
    }
    if (headerEnd < 0) return ("", "");
    var all = buffer.ToArray();
    var head = Encoding.ASCII.GetString(all, 0, headerEnd);
    var body = Encoding.UTF8.GetString(all, headerEnd + 4, Math.Min(contentLength, all.Length - headerEnd - 4));
    return (head, body);
}
