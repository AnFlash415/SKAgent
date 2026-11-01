using System.Net;
using System.Runtime.InteropServices;

namespace SKAgent.Core;

/// <summary>
/// 请求头标识处理器：把发往模型网关的 User-Agent 从 SK 连接器默认的
/// "Semantic-Kernel OpenAI/..." 改写为项目标识 "SKAgent/&lt;版本&gt;"，并去掉
/// Semantic-Kernel-Version 头——第三方网关据此识别调用方是 SKAgent，而不是 Semantic Kernel。
/// </summary>
public sealed class ProductInfoHandler : DelegatingHandler
{
    private static readonly string DefaultUserAgent = FormatUserAgent(
        CliOptions.ShortVersion(), $".NET {Environment.Version}; {RuntimeInformation.OSDescription}");

    /// <summary>生成项目标识 User-Agent（纯函数，供 E2E）。</summary>
    internal static string FormatUserAgent(string version, string runtime) => $"SKAgent/{version} ({runtime})";

    /// <summary>把请求头改写为项目标识（纯逻辑，供 E2E）：去掉 SK 版本头、替换 User-Agent。</summary>
    internal static void ApplyProductHeaders(HttpRequestMessage request)
    {
        request.Headers.Remove("Semantic-Kernel-Version");
        request.Headers.UserAgent.Clear();
        request.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
    }

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ApplyProductHeaders(request);
        return base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// 网关限流重试处理器：当 OpenAI 兼容网关返回 429（限流）或 503 时，
/// 按指数退避自动重试，提升在网关配额紧张下的可用性。
/// </summary>
public sealed class RateLimitRetryHandler : DelegatingHandler
{
    private readonly int _maxRetries;
    private readonly int _initialDelayMs;

    public RateLimitRetryHandler(int maxRetries = 6, int initialDelayMs = 3000)
    {
        _maxRetries = maxRetries;
        _initialDelayMs = initialDelayMs;
    }

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var resp = await base.SendAsync(request, cancellationToken);

            // 仅对 429 / 503 重试
            var isRetryable =
                resp.StatusCode == HttpStatusCode.TooManyRequests ||
                resp.StatusCode == HttpStatusCode.ServiceUnavailable;

            if (!isRetryable || attempt >= _maxRetries)
                return resp;

            // 读取服务器建议的重试时间（Retry-After），否则指数退避
            var delay = _initialDelayMs * (int)Math.Pow(2, attempt);
            if (resp.Headers.RetryAfter is { Delta: { } delta })
                delay = Math.Min(delay, (int)delta.TotalMilliseconds); // 保守取较小值

            Console.WriteLine($"[AgentService] 网关限流({(int)resp.StatusCode})，{delay / 1000.0:F1}s 后重试 ...");
            await Task.Delay(delay, cancellationToken);
            resp.Dispose();
        }
    }
}

/// <summary>
/// 网关连接助手：构建带限流重试能力的 HttpClient。
/// </summary>
public static class HttpClients
{
    /// <summary>创建带限流重试与项目标识的 HttpClient（仅用于模型网关调用）。</summary>
    public static HttpClient CreateWithRetry(TimeSpan timeout, int maxRetries = 6, int initialDelayMs = 3000)
        => new(new ProductInfoHandler
        {
            InnerHandler = new RateLimitRetryHandler(maxRetries, initialDelayMs)
            {
                // DelegatingHandler 必须显式指定内层处理器，否则报 "The inner handler has not been assigned"
                InnerHandler = new SocketsHttpHandler(),
            },
        })
        {
            Timeout = timeout,
        };
}