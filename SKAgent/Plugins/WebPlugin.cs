using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 远程访问插件：让 Agent 具备发起 HTTP 请求的能力（GET / POST / 网页抓取），
/// 可访问远程接口或网页，避免依赖外部环境。
/// </summary>
public sealed partial class WebPlugin
{
    private static readonly HttpClient _http = CreateHttpClient();

    /// <summary>
    /// 构建共享 HttpClient。**必须带 User-Agent**：.NET 不再自动发送默认 UA，
    /// 而不少站点（实测 www.usr.cn 的 nginx）对缺失 UA 的请求直接返回 500，
    /// 表现为「抓取网页一直失败」，带任意非空 UA 即恢复 200。
    /// 静态单例 + <see cref="SocketsHttpHandler.PooledConnectionLifetime"/>：连接池里的连接定期换新，
    /// 长时间运行的会话才能感知 DNS 变化（否则一直连旧 IP）。
    /// 关闭自动重定向，由 <see cref="SendCheckedAsync"/> 逐跳校验后手动跟随。
    /// </summary>
    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,   // 超时由每次请求的 CancellationToken 控制（可配置）
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ProductInfoHandler.UserAgent);
        return client;
    }

    /// <summary>单次下载的字节上限：超过即停止读取并提示，避免把几 MB 内容塞进上下文或内存。</summary>
    private const int MaxDownloadBytes = 4 * 1024 * 1024;

    /// <summary>
    /// http_get/http_post 单次返回给模型的默认字符数。原先上限是 512KB——实测一次
    /// <c>http_get</c> 就把 148501 字符（≈7 万 token）灌进上下文，占整个会话上下文的 11.8%。
    /// 必须**小于** <see cref="SKAgent.Core.ToolResultBudget.DefaultMaxChars"/>（12000）：工具结果
    /// 进历史前还会头尾保留式截断一次。默认值一旦超过预算，模型看到的是「第 0–20000 字符」的提示，
    /// 但中间约 8000 字符已被省略，按提示用 offset=20000 续读会直接跳过这一段（联调时实测到）。
    /// 10000 加上状态行与续读提示仍在 12000 以内。
    /// </summary>
    internal const int DefaultBodyChars = 10_000;

    /// <summary>
    /// 显式指定 maxChars 时的硬上限（再大也不给，避免把窗口一次撑爆）。
    /// 大于 <see cref="SKAgent.Core.ToolResultBudget.DefaultMaxChars"/> 时结果仍会被上下文预算头尾截断，
    /// 那种情况以结果里的「已省略中间 N 字符」提示为准，按 offset 分段取。
    /// </summary>
    internal const int MaxBodyChars = 50_000;

    static WebPlugin()
    {
        // 网页/接口常见 GBK/GB2312；未注册 provider 时 Encoding.GetEncoding("gbk") 会抛异常。
        // 注册统一收口到 FileSystemPlugin（同一进程只注册一次）。
        FileSystemPlugin.EnsureCodePagesRegistered();
    }

    /// <summary>缓存条目上限（超出时按抓取时间淘汰最旧的）。</summary>
    private const int MaxCacheEntries = 64;

    private sealed record CacheEntry(
        byte[] Bytes, bool Overflow, int Status, string ContentType, string FinalUrl, DateTime At);

    private readonly int _timeoutSeconds;
    private readonly string[] _allowedDomains;
    private readonly string[] _blockedDomains;
    private readonly bool _blockPrivate;
    private readonly int _cacheMinutes;
    private readonly string? _searchEndpoint;
    private readonly string? _searchApiKey;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="timeoutSeconds">单次请求超时（秒），默认 30，夹取 1~300。</param>
    /// <param name="allowedDomains">允许访问的域名（空 = 不限制）；条目可用 example.com（连同子域）或 *。</param>
    /// <param name="blockedDomains">禁止访问的域名（优先于允许列表）。</param>
    /// <param name="blockPrivateAddresses">
    /// 是否拦截本地/私网地址（localhost、*.local、127/8、10/8、172.16/12、192.168/16 等）。
    /// 默认 false——本机常有本地网关/服务接口；面向公网抓取时可设 true 防 SSRF。
    /// </param>
    /// <param name="cacheMinutes">web_fetch 同 URL 结果缓存分钟数（0 = 关闭），默认 15。</param>
    /// <param name="searchEndpoint">web_search 的搜索端点（SearXNG 兼容 JSON）；空 = 未配置。</param>
    /// <param name="searchApiKey">搜索端点需要的 Bearer Token（可选）。</param>
    public WebPlugin(int timeoutSeconds = 30, string[]? allowedDomains = null,
        string[]? blockedDomains = null, bool blockPrivateAddresses = false, int cacheMinutes = 15,
        string? searchEndpoint = null, string? searchApiKey = null)
    {
        _timeoutSeconds = Math.Clamp(timeoutSeconds, 1, 300);
        _allowedDomains = allowedDomains ?? [];
        _blockedDomains = blockedDomains ?? [];
        _blockPrivate = blockPrivateAddresses;
        _cacheMinutes = Math.Clamp(cacheMinutes, 0, 1440);
        _searchEndpoint = string.IsNullOrWhiteSpace(searchEndpoint) ? null : searchEndpoint.Trim();
        _searchApiKey = string.IsNullOrWhiteSpace(searchApiKey) ? null : searchApiKey.Trim();
    }

    /// <summary>
    /// 域名是否允许访问：禁止列表优先（支持子域），允许列表为空表示不限制。
    /// 条目可以是 example.com / *.example.com / https://example.com/x（自动取主机名）。
    /// </summary>
    internal static bool IsDomainAllowed(string host, IEnumerable<string> allowed, IEnumerable<string> blocked)
    {
        var h = NormalizeHost(host);
        if (h.Length == 0)
            return false;
        foreach (var entry in blocked)
        {
            var e = NormalizeHost(entry);
            if (e.Length > 0 && (e == "*" || DomainMatches(h, e)))
                return false;
        }
        var allow = allowed.Select(NormalizeHost).Where(e => e.Length > 0).ToList();
        return allow.Count == 0 || allow.Any(e => e == "*" || DomainMatches(h, e));
    }

    private static bool DomainMatches(string host, string entry)
        => host == entry || host.EndsWith("." + entry, StringComparison.Ordinal);

    private static string NormalizeHost(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";
        var t = value.Trim();
        if (t.Contains("://", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(t, UriKind.Absolute, out var u))
                t = u.Host;
        }
        t = t.ToLowerInvariant();
        if (t.StartsWith("*.", StringComparison.Ordinal)) t = t[2..];
        if (t.StartsWith('.')) t = t[1..];
        var slash = t.IndexOf('/');
        if (slash > 0) t = t[..slash];
        var colon = t.IndexOf(':');
        if (colon > 0) t = t[..colon];
        return t.TrimEnd('.');
    }

    /// <summary>是否本地/私网主机（域名只判明显的 localhost/*.local；IP 字面量判全部私网段）。</summary>
    internal static bool IsPrivateHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return true;
        var h = host.Trim().Trim('[', ']').ToLowerInvariant();
        if (h is "localhost" or "localhost.localdomain"
            || h.EndsWith(".localhost", StringComparison.Ordinal)
            || h.EndsWith(".local", StringComparison.Ordinal))
            return true;
        if (!IPAddress.TryParse(h, out var ip))
            return false;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6Loopback))
            return true;
        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            return b[0] == 0
                || b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }
        return (b[0] & 0xFE) == 0xFC          // fc00::/7 唯一本地地址
            || (b[0] == 0xFE && (b[1] & 0xC0) == 0x80);   // fe80::/10 链路本地
    }

    /// <summary>按域名策略与私网开关校验目标；允许返回 null，否则返回给模型的拒绝说明。</summary>
    private string? CheckUrl(Uri uri)
    {
        if (_blockPrivate && IsPrivateHost(uri.Host))
            return $"访问被拒绝: {uri.Host} 是本地/私网地址（WebBlockPrivateAddresses=true 时禁止访问）。";
        if (!IsDomainAllowed(uri.Host, _allowedDomains, _blockedDomains))
            return $"访问被拒绝: 域名 {uri.Host} 被 WebBlockedDomains 拦截或不在 WebAllowedDomains 允许列表中。";
        return null;
    }

    /// <summary>手动跟随重定向的最大跳数（超过后原样返回最后一个 3xx，与 HttpClient 自动跟随一致）。</summary>
    internal const int MaxRedirects = 5;

    /// <summary>
    /// 发请求并手动跟随重定向，**每一跳都过 <see cref="CheckUrl"/>**。自动重定向只校验首个 URL——
    /// 公网地址 302 到 127.0.0.1 / 内网服务或被禁域名，就能绕过私网开关与域名策略。
    /// 语义对齐 SocketsHttpHandler：303（HEAD 除外）以及 300/301/302 上的 POST 改为无请求体的 GET，
    /// 307/308 保留方法与请求体；无 Location、非 http(s)、https→http 降级时不跟随，原样返回 3xx；
    /// 跟随后的请求不带 Authorization（避免把凭据送给跳转目标）。
    /// 返回 (响应, null)，或某一跳被策略拦截时返回 (null, 拒绝说明)。调用方负责释放响应。
    /// </summary>
    private async Task<(HttpResponseMessage? Response, string? Denied)> SendCheckedAsync(
        HttpMethod method, Uri uri, string? jsonBody, Action<HttpRequestMessage>? configure,
        HttpCompletionOption completion, CancellationToken ct)
    {
        for (var hop = 0; ; hop++)
        {
            var req = new HttpRequestMessage(method, uri);
            try
            {
                if (jsonBody is not null)
                    req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
                configure?.Invoke(req);
            }
            catch
            {
                req.Dispose();
                throw;
            }
            if (hop > 0)
                req.Headers.Remove("Authorization");

            HttpResponseMessage resp;
            try
            {
                resp = await _http.SendAsync(req, completion, ct);
            }
            catch
            {
                req.Dispose();
                throw;
            }

            var status = (int)resp.StatusCode;
            if (hop >= MaxRedirects || status is not (300 or 301 or 302 or 303 or 307 or 308)
                || resp.Headers.Location is not { } location)
                return (resp, null);

            var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
            if (next.Scheme is not ("http" or "https")
                || (uri.Scheme == Uri.UriSchemeHttps && next.Scheme == Uri.UriSchemeHttp))
                return (resp, null);

            resp.Dispose();
            req.Dispose();
            if (CheckUrl(next) is { } denied)
                return (null, $"重定向被拦截（{uri} → {next}）。{denied}");

            if ((status == 303 && method != HttpMethod.Head)
                || (status is 300 or 301 or 302 && method == HttpMethod.Post))
            {
                method = HttpMethod.Get;
                jsonBody = null;
            }
            uri = next;
        }
    }

    private CacheEntry? TryGetCache(string key, out int ageMinutes)
    {
        ageMinutes = 0;
        if (_cacheMinutes <= 0 || !_cache.TryGetValue(key, out var entry))
            return null;
        var age = DateTime.UtcNow - entry.At;
        if (age > TimeSpan.FromMinutes(_cacheMinutes))
        {
            _cache.TryRemove(key, out _);
            return null;
        }
        ageMinutes = (int)age.TotalMinutes;
        return entry;
    }

    private void PutCache(string key, CacheEntry entry)
    {
        if (_cacheMinutes <= 0)
            return;
        if (_cache.Count >= MaxCacheEntries)
        {
            foreach (var stale in _cache.OrderBy(kv => kv.Value.At).Take(_cache.Count - MaxCacheEntries + 1).ToList())
                _cache.TryRemove(stale.Key, out _);
        }
        _cache[key] = entry;
    }

    /// <summary>发起 HTTP GET 请求并返回响应文本。</summary>
    [Tool("http_get")]
    [ToolContract("发起 HTTP GET",
        "响应可能是整页 HTML/JSON，只取需要的内容；读网页正文请用 web_fetch（会转成可读文本）。",
        "响应默认只返回前 10000 字符，超长时按提示用 offset 续读，不要对同一 URL 反复整篇请求。",
        Quiet = true,
        Parallel = true)]
    [Description("发起 HTTP GET 请求，返回响应内容（文本）。适用于访问远程 API、网页等。读网页正文请优先用 web_fetch。响应默认最多返回 10000 字符，超长用 offset 续读。")]
    public async Task<string> HttpGetAsync(
        [Description("完整请求 URL")] string url,
        [Description("可选：响应正文起始偏移（字符），续读超长响应时填上次提示的 offset，默认 0")] int offset = 0,
        [Description("可选：本次最多返回多少字符，默认 10000（1000~50000）")] int maxChars = DefaultBodyChars,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseHttpUri(url, out var uri, out var invalid))
            return invalid;
        if (CheckUrl(uri) is { } denied)
            return denied;

        try
        {
            using var cts = MakeCts(cancellationToken);
            var sent = await SendCheckedAsync(HttpMethod.Get, uri, null, null,
                HttpCompletionOption.ResponseContentRead, cts.Token);
            if (sent.Denied is not null)
                return sent.Denied;
            using var resp = sent.Response!;
            using var req = resp.RequestMessage;   // 释放最后一跳的请求
            return $"HTTP {(int)resp.StatusCode}\n{await ReadResultAsync(resp, cts.Token, offset, maxChars)}";
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested
                ? "请求已中断（用户按了 Ctrl+C），未拿到完整响应。"
                : $"请求失败: 超时（>{_timeoutSeconds}s）";
        }
        catch (Exception ex)
        {
            return $"请求失败: {ex.Message}";
        }
    }

    /// <summary>发起 HTTP POST 请求（JSON 请求体），返回响应文本。</summary>
    [Tool("http_post")]
    [ToolContract("发起 HTTP POST",
        "响应默认只返回前 10000 字符，超长时按提示用 offset 续读，不要对同一接口反复整篇请求。",
        Quiet = true)]
    [Description("发起 HTTP POST 请求，请求体为 JSON，返回响应内容（文本）。适用于调用远程接口。响应默认最多返回 10000 字符，超长用 offset 续读。")]
    public async Task<string> HttpPostAsync(
        [Description("完整请求 URL")] string url,
        [Description("JSON 请求体（字符串）")] string jsonBody,
        [Description("可选：响应正文起始偏移（字符），续读超长响应时填上次提示的 offset，默认 0")] int offset = 0,
        [Description("可选：本次最多返回多少字符，默认 10000（1000~50000）")] int maxChars = DefaultBodyChars,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseHttpUri(url, out var uri, out var invalid))
            return invalid;
        if (CheckUrl(uri) is { } denied)
            return denied;

        try
        {
            using var cts = MakeCts(cancellationToken);
            var sent = await SendCheckedAsync(HttpMethod.Post, uri, jsonBody ?? "{}", null,
                HttpCompletionOption.ResponseContentRead, cts.Token);
            if (sent.Denied is not null)
                return sent.Denied;
            using var resp = sent.Response!;
            using var req = resp.RequestMessage;   // 释放最后一跳的请求（连同 JSON 请求体）
            return $"HTTP {(int)resp.StatusCode}\n{await ReadResultAsync(resp, cts.Token, offset, maxChars)}";
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested
                ? "请求已中断（用户按了 Ctrl+C），未拿到完整响应。"
                : $"请求失败: 超时（>{_timeoutSeconds}s）";
        }
        catch (Exception ex)
        {
            return $"请求失败: {ex.Message}";
        }
    }

    /// <summary>
    /// 抓取网页并转成可读正文。HTML 会去掉脚本/样式/注释、块级标签转换行、解码实体、压缩空行；
    /// JSON/纯文本原样返回。正文过长时可用 offset 分页续读，避免一次吞下整页。
    /// </summary>
    [Tool("web_fetch")]
    [ToolContract("抓取网页并转成可读正文",
        "读文档/接口说明页时用它，不要用 http_get 直接吞整页 HTML（脚本样式会浪费大量上下文）。",
        "正文很长时用 offset 续读，不要反复抓同一页。",
        Quiet = true,
        Parallel = true)]
    [Description("抓取网页/文档并转成可读正文：去掉 script/style 等噪声标签、解码 HTML 实体、压缩空行，返回最终 URL、状态码、内容类型、标题与正文。正文过长时用 offset 续读（每次默认最多 8000 字符）。JSON/纯文本接口原样返回。")]
    public async Task<string> WebFetchAsync(
        [Description("完整 URL（http/https）")] string url,
        [Description("可选：正文起始偏移（字符），续读长文时填上次的「继续请用 offset=N」，默认 0")] int offset = 0,
        [Description("可选：本次最多返回多少字符，默认 8000（1000~50000）")] int maxChars = 8000,
        [Description("可选：true 时不做 HTML 转文本，原样返回响应体（JSON/XML 接口用）")] bool raw = false,
        CancellationToken cancellationToken = default)
    {
        if (!TryParseHttpUri(url, out var uri, out var invalid))
            return invalid;
        if (CheckUrl(uri) is { } denied)
            return denied;

        var cacheKey = uri.AbsoluteUri;
        var cached = TryGetCache(cacheKey, out var cacheAgeMinutes);
        var fromCache = cached is not null;

        CacheEntry entry;
        if (cached is not null)
        {
            entry = cached;
        }
        else
        {
            try
            {
                using var cts = MakeCts(cancellationToken);
                var sent = await SendCheckedAsync(HttpMethod.Get, uri, null, null,
                    HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if (sent.Denied is not null)
                    return sent.Denied;
                using var resp = sent.Response!;
                using var req = resp.RequestMessage;   // 释放最后一跳的请求
                var (bytes, overflow) = await ReadCappedAsync(resp, cts.Token);
                entry = new CacheEntry(bytes, overflow, (int)resp.StatusCode,
                    resp.Content.Headers.ContentType?.ToString() ?? "",
                    resp.RequestMessage?.RequestUri?.ToString() ?? url,
                    DateTime.UtcNow);
                // 只缓存成功响应：错误页（尤其 5xx）缓存十分钟会把一次瞬时故障放大成「一直失败」。
                if (resp.IsSuccessStatusCode)
                    PutCache(cacheKey, entry);
            }
            catch (OperationCanceledException)
            {
                return cancellationToken.IsCancellationRequested
                    ? $"抓取已中断（用户按了 Ctrl+C）: {url}"
                    : $"抓取失败: 超时（>{_timeoutSeconds}s）: {url}";
            }
            catch (Exception ex)
            {
                return $"抓取失败: {ex.Message}";
            }
        }

        var charset = ExtractCharset(entry.ContentType);
        var body = DecodeBody(entry.Bytes, charset);

        var isMarkup = !raw && LooksLikeMarkup(entry.ContentType, body);
        var title = "";
        if (isMarkup)
        {
            title = ExtractTitle(body);
            body = HtmlToText(body);
        }

        var start = Math.Max(offset, 0);
        var take = Math.Clamp(maxChars, 1000, 50000);
        if (start > body.Length)
            return $"偏移超出范围：正文共 {body.Length:N0} 字符，offset={start} 已超过末尾。";

        var slice = body.Substring(start, Math.Min(take, body.Length - start));
        var remaining = body.Length - start - slice.Length;

        var sb = new StringBuilder();
        sb.AppendLine($"网页: {entry.FinalUrl}");
        sb.AppendLine($"状态: {entry.Status}");
        sb.AppendLine($"类型: {(string.IsNullOrWhiteSpace(entry.ContentType) ? "（未知）" : entry.ContentType)}");
        if (title.Length > 0)
            sb.AppendLine($"标题: {title}");
        if (fromCache)
            sb.AppendLine(cacheAgeMinutes > 0
                ? $"缓存: 命中（{cacheAgeMinutes} 分钟前抓取，{_cacheMinutes} 分钟内复用）"
                : $"缓存: 命中（刚刚抓取，{_cacheMinutes} 分钟内复用）");
        if (entry.Overflow)
            sb.AppendLine($"⚠ 响应超过 {MaxDownloadBytes / 1024 / 1024}MB 下载上限，仅解析已下载部分。");
        sb.AppendLine($"正文: 共 {body.Length:N0} 字符，本次显示 {start + 1:N0}-{start + slice.Length:N0}");
        sb.AppendLine("---");
        sb.Append(slice.TrimEnd());
        if (remaining > 0)
            sb.AppendLine().AppendLine("---")
                .Append($"…（还有 {remaining:N0} 字符，继续读取请用 offset={start + slice.Length}）");
        return sb.ToString();
    }

    /// <summary>
    /// 联网搜索：调用配置好的 SearXNG 兼容 JSON 端点，返回「标题 / URL / 摘要」清单，
    /// 让模型先定位候选页面，再用 web_fetch 精读。未配置端点时给出配置指引而不是报错。
    /// </summary>
    [Tool("web_search")]
    [ToolContract("联网搜索网页",
        "需要最新/外部信息（版本、文档、新闻）时先用 web_search 拿候选链接，再用 web_fetch 精读命中的页面。",
        "搜索结果只有标题/URL/摘要，不要把它当正文引用；结论要回到原页面确认。",
        "端点未配置时不要反复重试，直接告知用户需要配置 WebSearchEndpoint。",
        Quiet = true,
        Parallel = true)]
    [Description("联网搜索网页（需要已配置 WebSearchEndpoint，SearXNG 兼容 JSON 端点）。返回若干条「标题 / URL / 摘要」，挑选后再用 web_fetch 精读。")]
    public async Task<string> WebSearchAsync(
        [Description("搜索关键词")] string query,
        [Description("可选：返回条数，默认 5（1~20）")] int maxResults = 5,
        [Description("可选：语言代码，如 zh-CN / en（端点支持时生效）")] string? language = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return "搜索未执行：query 不能为空。";
        if (_searchEndpoint is null)
            return "搜索未配置：请在 appsettings.json（或 .claude/settings.json）里设置 WebSearchEndpoint 为 "
                + "SearXNG 兼容的 JSON 搜索地址（如 https://searx.example.com/search）；"
                + "需要鉴权时把环境变量名填到 WebSearchApiKeyEnv。未配置前请直接用 web_fetch 打开已知网址。";

        var q = query.Trim();
        if (!TryBuildSearchUri(_searchEndpoint, q, language, out var uri, out var buildError))
            return buildError;
        if (CheckUrl(uri) is { } denied)
            return denied;

        try
        {
            using var cts = MakeCts(cancellationToken);
            var sent = await SendCheckedAsync(HttpMethod.Get, uri, null, req =>
            {
                req.Headers.Accept.ParseAdd("application/json");
                if (_searchApiKey is not null)
                    req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {_searchApiKey}");
            }, HttpCompletionOption.ResponseContentRead, cts.Token);
            if (sent.Denied is not null)
                return sent.Denied;
            using var resp = sent.Response!;
            using var req = resp.RequestMessage;   // 释放最后一跳的请求
            if (!resp.IsSuccessStatusCode)
                return $"搜索失败: HTTP {(int)resp.StatusCode}（{uri.Host}）";

            var (body, _) = await ReadDecodedAsync(resp, cts.Token);
            var hits = ParseSearchJson(body);
            if (hits is null)
                return $"搜索失败: 端点返回的不是可解析的搜索结果 JSON（{uri.Host}）。"
                    + "请确认 WebSearchEndpoint 指向 SearXNG 兼容的 ?format=json 接口。";

            var limit = Math.Clamp(maxResults, 1, 20);
            if (hits.Count == 0)
                return $"搜索无结果: {q}";

            var sb = new StringBuilder();
            sb.AppendLine($"搜索: {q}（共 {hits.Count} 条，显示前 {Math.Min(limit, hits.Count)} 条）");
            for (var i = 0; i < hits.Count && i < limit; i++)
            {
                var h = hits[i];
                sb.AppendLine($"{i + 1}. {h.Title}");
                sb.AppendLine($"   {h.Url}");
                if (h.Snippet.Length > 0)
                    sb.AppendLine($"   {h.Snippet}");
            }
            if (hits.Count > limit)
                sb.Append($"（还有 {hits.Count - limit} 条未显示，可调大 maxResults）");
            return sb.ToString().TrimEnd();
        }
        catch (OperationCanceledException)
        {
            return cancellationToken.IsCancellationRequested
                ? "搜索已中断（用户按了 Ctrl+C），未拿到搜索结果。"
                : $"搜索失败: 超时（>{_timeoutSeconds}s）";
        }
        catch (Exception ex)
        {
            return $"搜索失败: {ex.Message}";
        }
    }

    internal sealed record SearchHit(string Title, string Url, string Snippet);

    /// <summary>
    /// 组装搜索地址：端点里写 <c>{query}</c> 就按占位符替换，否则追加
    /// <c>q</c> / <c>format=json</c> / 可选 <c>language</c>。语言参数是 SearXNG 的写法。
    /// </summary>
    internal static bool TryBuildSearchUri(string endpoint, string query, string? language,
        out Uri uri, out string error)
    {
        uri = null!;
        error = "";
        var encoded = Uri.EscapeDataString(query);
        string raw;
        if (endpoint.Contains("{query}", StringComparison.Ordinal))
        {
            raw = endpoint.Replace("{query}", encoded, StringComparison.Ordinal);
            if (!endpoint.Contains("format=", StringComparison.OrdinalIgnoreCase))
                raw += (raw.Contains('?') ? "&" : "?") + "format=json";
        }
        else
        {
            var sb = new StringBuilder(endpoint);
            sb.Append(endpoint.Contains('?') ? '&' : '?');
            sb.Append("q=").Append(encoded).Append("&format=json");
            if (!string.IsNullOrWhiteSpace(language))
                sb.Append("&language=").Append(Uri.EscapeDataString(language.Trim()));
            raw = sb.ToString();
        }

        if (!TryParseHttpUri(raw, out uri, out var invalid))
        {
            error = $"WebSearchEndpoint 无效: {invalid}";
            return false;
        }
        return true;
    }

    /// <summary>
    /// 从搜索结果 JSON 里取条目：兼容 SearXNG <c>results</c> 与 Bing/CSE <c>items</c>，
    /// 字段兼容 title/name、url/link、content/snippet/description/body。
    /// 解析失败返回 null（交给调用方提示配置问题）；解析成功但无条目返回空列表。
    /// </summary>
    internal static List<SearchHit>? ParseSearchJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;

            JsonElement array = default;
            var found = false;
            foreach (var name in new[] { "results", "items", "data" })
            {
                if (doc.RootElement.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Array)
                {
                    array = el;
                    found = true;
                    break;
                }
            }
            if (!found)
                return null;

            var hits = new List<SearchHit>();
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    continue;
                var title = FirstString(item, "title", "name");
                var url = FirstString(item, "url", "link");
                if (url.Length == 0)
                    continue;
                var snippet = FirstString(item, "content", "snippet", "description", "body");
                if (snippet.Length > 300)
                    snippet = snippet[..300] + "…";
                hits.Add(new SearchHit(title.Length > 0 ? title : url, url, snippet));
            }
            return hits;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string FirstString(JsonElement item, params string[] names)
    {
        foreach (var name in names)
        {
            if (item.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String)
                return CollapseWhitespace(el.GetString() ?? "");
        }
        return "";
    }

    /// <summary>读取响应体（按字节上限截断），并按响应头字符集解码后切片。</summary>
    private static async Task<string> ReadResultAsync(
        HttpResponseMessage resp, CancellationToken ct, int offset, int maxChars)
    {
        var (body, overflow) = await ReadDecodedAsync(resp, ct);
        return SliceBody(body, offset, maxChars, overflow);
    }

    /// <summary>读取并解码完整响应体（受 4MB 下载上限约束），不切片——内部解析用（如 web_search）。</summary>
    private static async Task<(string Body, bool Overflow)> ReadDecodedAsync(
        HttpResponseMessage resp, CancellationToken ct)
    {
        var (bytes, overflow) = await ReadCappedAsync(resp, ct);
        var charset = ExtractCharset(resp.Content.Headers.ContentType?.ToString());
        return (DecodeBody(bytes, charset), overflow);
    }

    /// <summary>
    /// 把响应正文切片返回：<paramref name="offset"/> 起、最多 <paramref name="maxChars"/> 字符。
    /// 未截断时原样返回；截断时附一行续读提示（含总长度与下一个 offset），
    /// 避免模型把几十万字符的响应整体塞进上下文（实测一次 http_get 灌进 148501 字符）。
    /// </summary>
    internal static string SliceBody(string body, int offset, int maxChars, bool downloadOverflow = false)
    {
        body ??= "";
        var take = maxChars <= 0 ? DefaultBodyChars : Math.Clamp(maxChars, 1000, MaxBodyChars);
        var total = body.Length;
        var start = Math.Clamp(offset, 0, total);

        var tail = "";
        if (downloadOverflow)
            tail = $"\n…（响应超过 {MaxDownloadBytes / 1024 / 1024}MB 下载上限，仅解析已下载部分）";

        if (total <= take && start == 0)
            return body + tail;

        var slice = body.Substring(start, Math.Min(take, total - start));
        var end = start + slice.Length;

        if (start == 0 && end >= total)
            return slice + tail;

        var hint = start >= total
            ? $"\n…（offset={start} 已超过响应长度 {total}，没有更多内容）"
            : $"\n…（响应共 {total} 字符，本次返回第 {start}–{end} 字符"
              + (end < total ? $"；继续读取剩余部分请用 offset={end}，不要对同一 URL 重复整篇请求" : "；已到末尾")
              + "）";
        return slice + hint + tail;
    }

    /// <summary>按字节上限读取响应体；返回 (字节, 是否因超限截断)。</summary>
    private static async Task<(byte[] Bytes, bool Overflow)> ReadCappedAsync(
        HttpResponseMessage resp, CancellationToken ct)
    {
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        var overflow = false;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read <= 0)
                break;
            if (ms.Length + read > MaxDownloadBytes)
            {
                var keep = (int)(MaxDownloadBytes - ms.Length);
                if (keep > 0)
                    ms.Write(buffer, 0, keep);
                overflow = true;
                break;
            }
            ms.Write(buffer, 0, read);
        }
        return (ms.ToArray(), overflow);
    }

    /// <summary>
    /// 每次请求的超时令牌：链接调用方（用户 Ctrl+C 走的轮次 token）+ 配置的秒数。
    /// 之前这里是独立的 <c>new CancellationTokenSource(timeout)</c>，Ctrl+C 对 web 请求完全无效——
    /// 抓一个卡住的页面要干等到 30 秒（最长 300 秒）。
    /// </summary>
    private CancellationTokenSource MakeCts(CancellationToken cancellationToken = default)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(_timeoutSeconds));
        return cts;
    }

    /// <summary>解析并校验 URL 协议（只允许 http/https）；失败时给出给模型的说明。</summary>
    internal static bool TryParseHttpUri(string? url, out Uri uri, out string error)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
        {
            uri = parsed;
            error = "";
            return true;
        }
        uri = null!;
        error = "URL 无效：需要 http/https 绝对地址。";
        return false;
    }

    /// <summary>从 Content-Type 里取 charset（去掉引号与空白），没有则返回 null。</summary>
    internal static string? ExtractCharset(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
            return null;
        var m = Regex.Match(contentType, @"charset\s*=\s*[""']?([\w\-:.]+)", RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value.Trim() : null;
    }

    /// <summary>
    /// 解码响应字节：显式 charset 优先（gb2312/版本名归一到 GBK），否则读 HTML 里的
    /// &lt;meta charset&gt;，再否则走 UTF-8 BOM → 严格 UTF-8 → GBK 的自动识别。
    /// </summary>
    internal static string DecodeBody(byte[] bytes, string? charset)
    {
        if (bytes.Length == 0)
            return "";

        var enc = ResolveEncoding(charset) ?? ResolveEncoding(SniffMetaCharset(bytes));
        if (enc is not null)
        {
            try { return enc.GetString(StripBom(bytes, enc)); }
            catch { /* 编码不可用：退回自动识别 */ }
        }
        return FileSystemPlugin.DecodeWithEncoding(bytes).Text;
    }

    private static Encoding? ResolveEncoding(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return null;
        var n = name.Trim().Trim('"', '\'').ToLowerInvariant();
        if (n is "" or "none" or "binary")
            return null;
        if (n is "gb2312" or "gbk" or "x-gbk" or "cp936" or "ms936")
            n = "GBK";
        try { return Encoding.GetEncoding(n); }
        catch { return null; }
    }

    /// <summary>从前 4KB 里找 meta charset（网页常把 charset 只写在 HTML 里）。</summary>
    internal static string? SniffMetaCharset(byte[] bytes)
    {
        var probe = Encoding.Latin1.GetString(bytes, 0, Math.Min(bytes.Length, 4096));
        var m = Regex.Match(probe,
            @"<meta[^>]+charset\s*=\s*[""']?\s*([\w\-:.]+)",
            RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static byte[] StripBom(byte[] bytes, Encoding enc)
    {
        var preamble = enc.GetPreamble();
        if (preamble.Length > 0 && bytes.Length >= preamble.Length
            && bytes.AsSpan(0, preamble.Length).SequenceEqual(preamble))
            return bytes[preamble.Length..];
        return bytes;
    }

    /// <summary>
    /// 是否按 HTML/XML 处理：内容类型优先（json/plain 明确不转），
    /// 没有类型时看正文开头是不是标签（&lt; 后跟字母、! 或 ?）。
    /// </summary>
    internal static bool LooksLikeMarkup(string contentType, string body)
    {
        if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("plain", StringComparison.OrdinalIgnoreCase))
            return false;
        if (contentType.Contains("html", StringComparison.OrdinalIgnoreCase)
            || contentType.Contains("xml", StringComparison.OrdinalIgnoreCase))
            return true;
        var head = body.AsSpan(0, Math.Min(body.Length, 512)).TrimStart();
        return head.TrimStart().Length > 1
            && head[0] == '<'
            && (char.IsLetter(head[1]) || head[1] is '!' or '?');
    }

    [GeneratedRegex(@"<!--.*?-->",
        RegexOptions.Singleline)]
    private static partial Regex RxComment { get; }

    [GeneratedRegex(
        @"<(script|style|noscript|template|svg|iframe|object|canvas)\b[^>]*>.*?</\1\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RxNoise { get; }

    [GeneratedRegex(
        @"<title\b[^>]*>(.*?)</title>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex RxTitle { get; }

    [GeneratedRegex(
        @"<\s*li\b[^>]*>",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxListItem { get; }

    [GeneratedRegex(
        @"<\s*/?\s*(p|div|br|tr|h[1-6]|section|article|header|footer|nav|main|aside|table|ul|ol|blockquote|pre|hr|form|figure)\b[^>]*>",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxBlockTag { get; }

    [GeneratedRegex(
        @"<\s*/?\s*(td|th)\b[^>]*>",
        RegexOptions.IgnoreCase)]
    private static partial Regex RxCellTag { get; }

    [GeneratedRegex(@"<[^>]+>",
        RegexOptions.Singleline)]
    private static partial Regex RxAnyTag { get; }

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex RxBlankLines { get; }
    [GeneratedRegex(@"[ \t\u00A0]{2,}")]
    private static partial Regex RxSpaces { get; }

    /// <summary>提取页面标题（解码实体、压缩空白）；没有则返回空串。</summary>
    internal static string ExtractTitle(string html)
    {
        var m = RxTitle.Match(RxComment.Replace(html, " "));
        if (!m.Success)
            return "";
        return CollapseWhitespace(WebUtility.HtmlDecode(m.Groups[1].Value));
    }

    /// <summary>
    /// HTML → 可读正文：去注释与脚本/样式，块级标签转换行、列表项转 “- ”，
    /// 表格单元转空格，解码实体，压缩连续空行。
    /// </summary>
    internal static string HtmlToText(string html)
    {
        var s = RxComment.Replace(html, " ");
        s = RxNoise.Replace(s, " ");
        // 标题等 head 内容不参与正文
        s = Regex.Replace(s, @"<head\b[^>]*>.*?</head\s*>", " ",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        s = RxListItem.Replace(s, "\n- ");
        s = RxCellTag.Replace(s, " ");
        s = RxBlockTag.Replace(s, "\n");
        s = RxAnyTag.Replace(s, " ");
        s = WebUtility.HtmlDecode(s);
        s = RxSpaces.Replace(s, " ");
        s = string.Join('\n', s.Replace("\r\n", "\n").Replace('\r', '\n')
            .Split('\n').Select(line => line.Trim()));
        s = RxBlankLines.Replace(s, "\n\n");
        return s.Trim();
    }

    private static string CollapseWhitespace(string s)
        => RxSpaces.Replace(s.Replace('\r', ' ').Replace('\n', ' '), " ").Trim();
}
