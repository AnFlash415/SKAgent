using System.Diagnostics;

namespace SKAgent.Core;

/// <summary>自检结果级别。</summary>
public enum DoctorStatus
{
    /// <summary>通过。</summary>
    Ok,
    /// <summary>能工作但有隐患（未配置可选项目、目录缺失等）。</summary>
    Warn,
    /// <summary>会导致功能不可用，需要修复。</summary>
    Fail,
    /// <summary>不适用（例如没有项目约定文件）。</summary>
    Skip,
}

/// <summary>单条自检结果。</summary>
public sealed record DoctorCheck(string Name, DoctorStatus Status, string Detail);

/// <summary>自检所需的会话事实（由 <see cref="AgentService"/> 组装，避免 Doctor 反向依赖 AgentService）。</summary>
public sealed record DoctorContext(
    string WorkingRoot,
    string TempRoot,
    string SessionsDir,
    string SkillsDir,
    string ToolsDir,
    string KnowledgeRoot,
    string CommandsDir,
    string AgentsDir,
    string Model,
    string BaseUrl,
    string ApiKey,
    int MaxContextTokens);

/// <summary>
/// 环境自检（`/doctor`）：把「能不能正常干活」拆成可判定的检查项，逐项给出 正常 / 警告 / 失败。
///
/// 分两类：
///   - <see cref="RunLocal"/>：目录可写性、配置完整性、项目约定，纯本地、确定性强（E2E 直接验证）；
///   - <see cref="CheckGatewayAsync"/> / <see cref="CheckDependency"/>：网关与外部命令，失败只降级为 WARN/FAIL，
///     **永不抛异常**（自检本身不能把会话搞崩）。
/// </summary>
public static class EnvironmentDoctor
{
    public static string Label(DoctorStatus status) => status switch
    {
        DoctorStatus.Ok => "正常",
        DoctorStatus.Warn => "警告",
        DoctorStatus.Fail => "失败",
        _ => "跳过",
    };

    public static bool HasFailure(IEnumerable<DoctorCheck> checks)
        => checks.Any(c => c.Status == DoctorStatus.Fail);

    /// <summary>汇总一行：项数与各级别计数；有失败项时追加提示。</summary>
    public static string Summarize(IEnumerable<DoctorCheck> checks)
    {
        var list = checks as IReadOnlyCollection<DoctorCheck> ?? checks.ToList();
        int Count(DoctorStatus s) => list.Count(c => c.Status == s);
        var summary = $"共 {list.Count} 项：{Label(DoctorStatus.Ok)} {Count(DoctorStatus.Ok)} / "
            + $"{Label(DoctorStatus.Warn)} {Count(DoctorStatus.Warn)} / "
            + $"{Label(DoctorStatus.Fail)} {Count(DoctorStatus.Fail)} / "
            + $"{Label(DoctorStatus.Skip)} {Count(DoctorStatus.Skip)}";
        return HasFailure(list) ? summary + " — 有失败项，请先修复" : summary;
    }

    /// <summary>目录可写探测：建目录 → 写一个唯一临时文件 → 删除；任何一步失败都算不可写。</summary>
    public static bool IsWritable(string dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        try
        {
            Directory.CreateDirectory(dir);
            var probe = Path.Combine(dir, $".doctor-{Guid.NewGuid():N}.tmp");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>本地检查（无网络、无子进程）：目录、配置、项目约定。</summary>
    public static List<DoctorCheck> RunLocal(DoctorContext ctx)
    {
        var checks = new List<DoctorCheck>();

        // 1. 可操作目录：不存在或不可写，文件类工具全部不可用
        if (!Directory.Exists(ctx.WorkingRoot))
            checks.Add(new("可操作目录", DoctorStatus.Fail, $"{ctx.WorkingRoot} 不存在"));
        else
            checks.Add(IsWritable(ctx.WorkingRoot)
                ? new("可操作目录", DoctorStatus.Ok, $"{ctx.WorkingRoot} 可读写")
                : new("可操作目录", DoctorStatus.Fail, $"{ctx.WorkingRoot} 不可写（权限或只读盘）"));

        // 2. 临时脚本目录：缺失会自动创建，不可写则临时脚本/后台命令日志都会失败
        checks.Add(IsWritable(ctx.TempRoot)
            ? new("临时脚本目录", DoctorStatus.Ok, $"{ctx.TempRoot} 可读写")
            : new("临时脚本目录", DoctorStatus.Fail, $"{ctx.TempRoot} 不可创建或不可写"));

        // 3. 会话目录：不可写会导致对话不落盘（/resume 无记录）
        checks.Add(IsWritable(ctx.SessionsDir)
            ? new("会话目录", DoctorStatus.Ok, $"{ctx.SessionsDir} 可读写")
            : new("会话目录", DoctorStatus.Fail, $"{ctx.SessionsDir} 不可写，会话不会保存"));

        // 4. 资源目录：缺目录不致命（功能降级），提示即可
        var dirs = new (string Name, string Path)[]
        {
            ("技能", ctx.SkillsDir),
            ("外部工具", ctx.ToolsDir),
            ("知识库", ctx.KnowledgeRoot),
            ("自定义命令", ctx.CommandsDir),
            ("命名子代理", ctx.AgentsDir),
        };
        var missing = dirs.Where(d => !Directory.Exists(d.Path)).Select(d => d.Name).ToArray();
        checks.Add(missing.Length == 0
            ? new("资源目录", DoctorStatus.Ok, $"{dirs.Length} 个目录均存在")
            : new("资源目录", DoctorStatus.Warn, $"缺失: {string.Join("、", missing)}（对应功能不可用）"));

        // 5. 模型与上下文配置
        checks.Add(string.IsNullOrWhiteSpace(ctx.Model)
            ? new("模型配置", DoctorStatus.Fail, "Model 为空，无法发起对话")
            : new("模型配置", DoctorStatus.Ok, ctx.Model.Trim()));

        var urlOk = Uri.TryCreate(ctx.BaseUrl, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        checks.Add(urlOk
            ? new("网关地址", DoctorStatus.Ok, ctx.BaseUrl.Trim())
            : new("网关地址", DoctorStatus.Fail, $"BaseUrl 不是合法的 http(s) 地址: {ctx.BaseUrl}"));

        checks.Add(string.IsNullOrWhiteSpace(ctx.ApiKey)
            ? new("API Key", DoctorStatus.Warn, "ApiKey 为空（部分网关允许匿名访问）")
            : new("API Key", DoctorStatus.Ok, $"已配置（{ctx.ApiKey.Length} 字符）"));

        checks.Add(ctx.MaxContextTokens >= 1000
            ? new("上下文阈值", DoctorStatus.Ok, $"MaxContextTokens = {ctx.MaxContextTokens}")
            : new("上下文阈值", DoctorStatus.Warn, $"MaxContextTokens = {ctx.MaxContextTokens} 过小，会频繁压缩"));

        // 6. 项目约定：没有也能用，标注 SKIP
        var conventions = new[] { "CLAUDE.md", "AGENTS.md" }
            .Select(f => Path.Combine(ctx.WorkingRoot, f))
            .FirstOrDefault(File.Exists);
        checks.Add(conventions is null
            ? new("项目约定", DoctorStatus.Skip, "未找到 CLAUDE.md / AGENTS.md（可用 /init 生成）")
            : new("项目约定", DoctorStatus.Ok, conventions));

        return checks;
    }

    /// <summary>控制台编码：非 UTF-8 时中文可能乱码（仅 WARN，不影响核心功能）。</summary>
    public static DoctorCheck CheckConsoleEncoding()
    {
        try
        {
            var enc = Console.OutputEncoding;
            var isUtf8 = enc.CodePage == 65001;
            return isUtf8
                ? new("控制台编码", DoctorStatus.Ok, "UTF-8")
                : new("控制台编码", DoctorStatus.Warn, $"{enc.WebName}（代码页 {enc.CodePage}），中文可能乱码");
        }
        catch (Exception ex)
        {
            return new("控制台编码", DoctorStatus.Warn, $"无法读取: {ex.Message}");
        }
    }

    /// <summary>外部命令是否可用（dotnet/git…）：未安装或超时记 WARN，不抛异常。</summary>
    public static DoctorCheck CheckDependency(string fileName, string versionArgument, int timeoutMs = 3000)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // 自检不该被交互提问卡住（例如某些包管理器首次运行会问是否继续）。
            ProcessRunner.UseNonInteractiveInput(psi);
            psi.ArgumentList.Add(versionArgument);
            using var process = Process.Start(psi);
            if (process is null)
                return new($"依赖 {fileName}", DoctorStatus.Warn, "进程启动失败");
            ProcessRunner.CloseInput(process);

            var output = process.StandardOutput.ReadLine();
            if (!process.WaitForExit(timeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { /* 已退出 */ }
                return new($"依赖 {fileName}", DoctorStatus.Warn, "响应超时");
            }
            return process.ExitCode == 0
                ? new($"依赖 {fileName}", DoctorStatus.Ok, string.IsNullOrWhiteSpace(output) ? "可用" : output.Trim())
                : new($"依赖 {fileName}", DoctorStatus.Warn, $"退出码 {process.ExitCode}");
        }
        catch (Exception ex)
        {
            return new($"依赖 {fileName}", DoctorStatus.Warn, $"不可用: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// 共享 HttpClient：自检是低频调用，但每次 new 一个都会各带一套连接池与后台清理定时器，
    /// 反复 /doctor 会积累闲置连接。单次超时改由调用内的 linked CTS 控制。
    /// </summary>
    private static readonly HttpClient GatewayHttpClient = CreateGatewayHttpClient();

    private static HttpClient CreateGatewayHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            // 与 ChatClient/RateLimitRetryHandler 同一口径：定期换连接，DNS 变化能跟上
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        };
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>
    /// 网关联通：GET <c>{BaseUrl}/models</c>。能连上但非 2xx 记 WARN（很多网关不实现 /models），
    /// 连接失败记 FAIL。取消由调用方 token 决定；其余异常一律转成 FAIL，不抛出。
    /// </summary>
    public static async Task<DoctorCheck> CheckGatewayAsync(
        string baseUrl, string apiKey, int timeoutSeconds = 5, CancellationToken ct = default)
    {
        if (!Uri.TryCreate((baseUrl ?? "").Trim(), UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return new("网关联通", DoctorStatus.Fail, $"地址无效: {baseUrl}");

        var url = uri.ToString().TrimEnd('/') + "/models";
        var effectiveTimeoutSeconds = Math.Clamp(timeoutSeconds, 1, 30);
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(effectiveTimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(apiKey))
                request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + apiKey.Trim());

            using var response = await GatewayHttpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);
            var status = (int)response.StatusCode;
            return response.IsSuccessStatusCode
                ? new("网关联通", DoctorStatus.Ok, $"{url} → HTTP {status}")
                : new("网关联通", DoctorStatus.Warn, $"{url} → HTTP {status}（在线但 /models 不可用，属常见情况）");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new("网关联通", DoctorStatus.Fail, $"{url} 连接失败: 超时（>{effectiveTimeoutSeconds} 秒）");
        }
        catch (Exception ex)
        {
            return new("网关联通", DoctorStatus.Fail, $"{url} 连接失败: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
