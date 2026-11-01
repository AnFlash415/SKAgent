using System.Net.Http;

namespace SKAgent.Core;

/// <summary>一个来源的检索结果（成功/失败/跳过）。</summary>
public sealed record CatalogSourceStatus(string Name, bool Ok, string Detail);

/// <summary>
/// 合并后的包目录：本地 <c>pm.json</c> 在前，各远程索引在后。
/// <para>
/// 同名包**不合并**——不同来源可能提供同名但内容不同的包，这里全部保留，
/// 由上层（<c>/pm search</c> / <c>/pm info</c>）并列展示让用户按 <c>名字@来源</c> 区分，
/// 绝不替用户猜。这是「遮蔽」这类事故的防线。
/// </para>
/// </summary>
public sealed record Catalog(
    IReadOnlyList<PackageEntry> Packages,
    IReadOnlyList<PackageSource> Sources,
    IReadOnlyList<string> Errors,
    IReadOnlyList<CatalogSourceStatus> Status)
{
    public static Catalog Empty { get; } = new([], [], [], []);
}

/// <summary>
/// 包目录加载与网络抓取。
/// <para>
/// 关键约束：**单个来源失败不能拖垮整体**（失效地址是常态），每个来源的失败只记一条
/// <see cref="CatalogSourceStatus"/> 并继续；离线模式（<c>--offline</c>）完全不发请求，
/// 避免 CI 因为一个死链挂满超时。
/// </para>
/// </summary>
public static class PackageRegistry
{
    /// <summary>单次来源检索的默认超时（秒）。</summary>
    public const int DefaultTimeoutSeconds = 10;

    /// <summary>索引文件大小上限（8MB，远超正常清单体量）。</summary>
    public const int MaxIndexBytes = 8 * 1024 * 1024;

    /// <summary>下载包的大小上限（128MB）。</summary>
    public const int MaxPackageBytes = 128 * 1024 * 1024;

    /// <summary>共享 HttpClient：超时由每次调用的 CTS 控制，避免与流式读取打架。</summary>
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>
    /// 加载目录：本地 <paramref name="localPath"/>（不存在不算错）+ 它声明的每个远程 <c>sources[].url</c>。
    /// 远程索引不允许再嵌套 <c>sources</c>（<see cref="PackageManifest.TryParse"/> 会硬拒绝），避免无限递归。
    /// </summary>
    public static async Task<Catalog> LoadAsync(
        string localPath,
        bool offline,
        int timeoutSeconds = DefaultTimeoutSeconds,
        CancellationToken ct = default)
    {
        var packages = new List<PackageEntry>();
        var sources = new List<PackageSource>();
        var errors = new List<string>();
        var status = new List<CatalogSourceStatus>();

        var exists = PackageManifest.TryLoadFile(
            localPath, "本地", allowSources: true,
            out var localPackages, out var localSources, out var localErrors);

        packages.AddRange(localPackages);
        sources.AddRange(localSources);
        foreach (var e in localErrors) errors.Add($"本地清单: {e}");

        status.Add(exists
            ? new CatalogSourceStatus("本地", true, $"{localPackages.Count} 个包")
            : new CatalogSourceStatus("本地", false, $"未找到 {localPath}（只使用远程来源）"));

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in localSources)
        {
            if (!seen.Add(source.Name))
            {
                errors.Add($"来源重名已跳过: {source.Name}（同一份 pm.json 里 sources[].name 必须唯一）");
                continue;
            }

            if (offline)
            {
                status.Add(new CatalogSourceStatus(source.Name, true, "离线模式，未检索"));
                continue;
            }

            if (!IsSupportedUrl(source.Url))
            {
                status.Add(new CatalogSourceStatus(source.Name, false, $"地址不受支持: {source.Url}（只支持 http/https/file）"));
                continue;
            }

            try
            {
                var text = await FetchTextAsync(source.Url, timeoutSeconds, MaxIndexBytes, ct).ConfigureAwait(false);
                if (!PackageManifest.TryParse(
                        text, source.Name, allowSources: false,
                        out var remotePackages, out _, out var remoteErrors))
                {
                    status.Add(new CatalogSourceStatus(source.Name, false,
                        remoteErrors.Count == 0 ? "索引内容不是有效的 JSON" : string.Join("；", remoteErrors.Take(3))));
                    continue;
                }

                packages.AddRange(remotePackages);
                foreach (var e in remoteErrors) errors.Add($"{source.Name}: {e}");
                status.Add(new CatalogSourceStatus(source.Name, true, $"{remotePackages.Count} 个包"));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                status.Add(new CatalogSourceStatus(source.Name, false, $"超时（>{timeoutSeconds}s），已跳过"));
            }
            catch (Exception ex)
            {
                status.Add(new CatalogSourceStatus(source.Name, false, $"检索失败: {ex.Message}"));
            }
        }

        return new Catalog(packages, sources, errors, status);
    }

    /// <summary>是否是可抓取的地址（http / https / file）。</summary>
    public static bool IsSupportedUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        return Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)
               && (uri.Scheme == Uri.UriSchemeHttp
                   || uri.Scheme == Uri.UriSchemeHttps
                   || uri.Scheme == Uri.UriSchemeFile);
    }

    /// <summary>抓取文本（索引 / 清单），限制字节数与时间。</summary>
    public static async Task<string> FetchTextAsync(
        string url, int timeoutSeconds, int maxBytes, CancellationToken ct)
    {
        var bytes = await FetchBytesAsync(url, timeoutSeconds, maxBytes, ct).ConfigureAwait(false);
        return SKAgent.Plugins.FileSystemPlugin.DecodeWithEncoding(bytes).Text;
    }

    /// <summary>抓取原始字节（安装包），限制字节数与时间。<c>file://</c> 直接读本地文件。</summary>
    public static async Task<byte[]> FetchBytesAsync(
        string url, int timeoutSeconds, int maxBytes, CancellationToken ct)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var uri))
            throw new InvalidOperationException($"地址无效: {url}");

        if (uri.Scheme == Uri.UriSchemeFile)
        {
            var path = uri.LocalPath;
            if (!File.Exists(path)) throw new FileNotFoundException($"文件不存在: {path}");
            var info = new FileInfo(path);
            if (info.Length > maxBytes) throw new InvalidOperationException($"文件过大: {info.Length} 字节（上限 {maxBytes}）");
            return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 300)));

        using var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cts.Token)
            .ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");

        if (response.Content.Headers.ContentLength is { } length && length > maxBytes)
            throw new InvalidOperationException($"响应过大: {length} 字节（上限 {maxBytes}）");

        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cts.Token).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new InvalidOperationException($"响应超过上限 {maxBytes} 字节，已中止下载");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
