using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SKAgent.Core;

/// <summary>
/// 生命周期钩子（对标 Claude Code 的 hooks）。
///
/// 配置是「事件 + 主体正则 + 本地命令」三要素。事件分两类：
///   - **可阻断**：<c>preToolUse</c>（执行工具前）、<c>userPromptSubmit</c>（提交用户消息前）、
///     <c>preCompact</c>（压缩上下文前）——**非零退出即中止本次操作**；
///   - **只观察**：<c>postToolUse</c>（工具成功后）、<c>sessionStart</c>、<c>sessionEnd</c>、
///     <c>stop</c>（一轮回复结束）、<c>subagentStop</c>（子代理结束）——输出作为提示打印，不改变结果。
///
/// 主体正则：工具类事件匹配工具名，<c>subagentStop</c> 匹配代理名，其余事件匹配空串（写 <c>.*</c> 即可）。
/// 参数通过环境变量传给钩子进程，避免拼接命令行带来的注入/转义问题：固定带 <c>AGENT_EVENT</c>，
/// 工具类另带 <c>AGENT_TOOL_NAME</c>/<c>AGENT_TOOL_ARGS</c>/<c>AGENT_TOOL_RESULT</c>，
/// 其它事件带 <c>AGENT_PROMPT</c>/<c>AGENT_REPLY</c>/<c>AGENT_AGENT</c>/<c>AGENT_REASON</c>/<c>AGENT_SESSION_ID</c>。
/// 钩子命令由用户配置，工作目录为 WorkingRoot；单次超时默认 30 秒。
/// </summary>
public sealed class ToolHookRunner
{
    public const string PreToolUse = "preToolUse";
    public const string PostToolUse = "postToolUse";
    public const string UserPromptSubmit = "userPromptSubmit";
    public const string SessionStart = "sessionStart";
    public const string SessionEnd = "sessionEnd";
    public const string PreCompact = "preCompact";
    public const string Stop = "stop";
    public const string SubagentStop = "subagentStop";

    /// <summary>全部已知事件（规范名）。</summary>
    public static readonly IReadOnlyList<string> Events =
    [
        PreToolUse, PostToolUse, UserPromptSubmit, SessionStart, SessionEnd, PreCompact, Stop, SubagentStop,
    ];

    /// <summary>事件名归一化（大小写不敏感，兼容 pre/post 简写）；未知返回空串。</summary>
    public static string NormalizeEvent(string? value)
    {
        var name = (value ?? "").Trim();
        if (name.Length == 0) return "";
        if (name.Equals("pre", StringComparison.OrdinalIgnoreCase)) return PreToolUse;
        if (name.Equals("post", StringComparison.OrdinalIgnoreCase)) return PostToolUse;
        foreach (var evt in Events)
            if (evt.Equals(name, StringComparison.OrdinalIgnoreCase))
                return evt;
        return "";
    }

    /// <summary>单次钩子输出回传给模型/终端的最大字符数（防止刷屏）。</summary>
    public const int MaxOutputChars = 4000;

    /// <summary>post 传给钩子的工具结果最大字符数（Windows 环境变量长度有限）。</summary>
    private const int MaxResultForEnv = 6000;

    private readonly List<ResolvedHook> _hooks;
    private readonly string _workingDirectory;

    private sealed record ResolvedHook(string Event, Regex Matcher, string Command, int TimeoutSeconds);

    /// <summary>一条生效钩子的只读快照（/hooks 展示用）。</summary>
    public sealed record HookSummary(string Event, string Matcher, string Command, int TimeoutSeconds);

    /// <summary>钩子执行结果：Allowed=false 表示 pre 钩子阻断（Message 为原因）；Message 为空表示无输出。</summary>
    public sealed record HookOutcome(bool Allowed, string Message);

    public ToolHookRunner(IEnumerable<ToolHookConfig>? hooks, string workingDirectory)
    {
        _workingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Directory.GetCurrentDirectory() : workingDirectory;
        _hooks = new List<ResolvedHook>();
        Reset(hooks);
    }

    /// <summary>
    /// 就地重建钩子清单（`/hooks` 改动后热更新）。必须就地改而不是换实例——
    /// 子代理持有的是同一个 <see cref="ToolHookRunner"/> 引用，换实例会让它的钩子停留在旧配置。
    /// 非法事件/非法正则/空命令的条目静默跳过，不影响其它钩子。
    /// </summary>
    public void Reset(IEnumerable<ToolHookConfig>? hooks)
    {
        _hooks.Clear();
        foreach (var hook in hooks ?? Enumerable.Empty<ToolHookConfig>())
        {
            if (hook is null || string.IsNullOrWhiteSpace(hook.Command)) continue;
            var evt = NormalizeEvent(hook.Event);
            if (evt.Length == 0) continue;

            Regex matcher;
            try
            {
                matcher = new Regex(string.IsNullOrWhiteSpace(hook.Matcher) ? ".*" : hook.Matcher,
                    RegexOptions.IgnoreCase | RegexOptions.Compiled);
            }
            catch (ArgumentException)
            {
                continue; // 非法正则：跳过该条，不影响其它钩子
            }

            _hooks.Add(new ResolvedHook(
                evt,
                matcher,
                hook.Command.Trim(),
                Math.Clamp(hook.TimeoutSeconds <= 0 ? 30 : hook.TimeoutSeconds, 1, 300)));
        }
    }

    /// <summary>当前生效钩子的快照（已过滤掉非法条目）。</summary>
    public IReadOnlyList<HookSummary> Snapshot()
        => _hooks.Select(h => new HookSummary(h.Event, h.Matcher.ToString(), h.Command, h.TimeoutSeconds)).ToList();

    public bool HasHooks => _hooks.Count > 0;

    public int PreCount => _hooks.Count(h => h.Event == PreToolUse);
    public int PostCount => _hooks.Count(h => h.Event == PostToolUse);

    /// <summary>某事件是否存在配置的钩子（避免无关事件白跑一次进程枚举）。</summary>
    public bool HasEvent(string evt) => _hooks.Any(h => h.Event == evt);

    /// <summary>各事件生效条数（/hooks 展示用，键为规范事件名）。</summary>
    public IReadOnlyDictionary<string, int> EventCounts()
        => Events.ToDictionary(e => e, e => _hooks.Count(h => h.Event == e));

    /// <summary>生效条数的紧凑文本（只列非零事件，顺序按 <see cref="Events"/>）。</summary>
    public string DescribeCounts()
    {
        var parts = Events.Select(e => (Event: e, Count: _hooks.Count(h => h.Event == e)))
            .Where(x => x.Count > 0)
            .Select(x => $"{x.Event} {x.Count} 条")
            .ToList();
        return parts.Count == 0 ? "未配置" : string.Join(" / ", parts);
    }

    /// <summary>某事件下是否有钩子会命中该主体（/hooks test 用）。</summary>
    public bool Matches(string evt, string subject) => Matching(evt, subject).Any();

    /// <summary>执行匹配的 preToolUse 钩子；任一非零退出即阻断（返回 Allowed=false）。</summary>
    public Task<HookOutcome> RunPreAsync(string toolName, string argsJson, CancellationToken ct)
        => RunBlockingAsync(PreToolUse, toolName, ToolEnv(toolName, argsJson, null), ct);

    /// <summary>执行匹配的 postToolUse 钩子；返回拼接后的输出（可能为空）。</summary>
    public Task<string> RunPostAsync(string toolName, string argsJson, string? resultText, CancellationToken ct)
        => RunObservingAsync(PostToolUse, toolName, ToolEnv(toolName, argsJson, resultText), ct);

    /// <summary>
    /// 执行匹配的**可阻断**事件钩子（preToolUse / userPromptSubmit / preCompact）。
    /// 任一非零退出即中止本次操作：Allowed=false，Message 是原因（附上该钩子之前的提示）。
    /// 全部通过时 Allowed=true，Message 是各钩子输出的拼接（可能为空）。
    /// </summary>
    /// <param name="evt">规范事件名。</param>
    /// <param name="subject">匹配主体（工具名 / 空串），同时作为 Matcher 输入。</param>
    /// <param name="extraEnv">额外环境变量（除固定注入的 <c>AGENT_EVENT</c>）。</param>
    public async Task<HookOutcome> RunBlockingAsync(
        string evt, string subject, IReadOnlyDictionary<string, string>? extraEnv, CancellationToken ct)
    {
        var messages = new StringBuilder();
        foreach (var hook in Matching(evt, subject))
        {
            var (exitCode, output) = await ExecuteAsync(hook, evt, extraEnv, ct);
            if (exitCode != 0)
            {
                var reason = string.IsNullOrWhiteSpace(output)
                    ? $"{evt} 钩子以退出码 {exitCode} 阻止了本次操作。"
                    : $"{evt} 钩子阻止了本次操作（退出码 {exitCode}）：{output}";
                if (messages.Length > 0) messages.Append('\n');
                messages.Append(reason);
                return new HookOutcome(false, messages.ToString());
            }
            if (!string.IsNullOrWhiteSpace(output))
                messages.Append(messages.Length > 0 ? "\n" : "").Append(output);
        }
        return new HookOutcome(true, messages.ToString());
    }

    /// <summary>
    /// 执行匹配的**只观察**事件钩子（postToolUse / sessionStart / sessionEnd / stop / subagentStop）。
    /// 非零退出不改变结果，只在输出后追加退出码提示；返回拼接后的文本（可能为空）。
    /// </summary>
    public async Task<string> RunObservingAsync(
        string evt, string subject, IReadOnlyDictionary<string, string>? extraEnv, CancellationToken ct)
    {
        var messages = new StringBuilder();
        foreach (var hook in Matching(evt, subject))
        {
            var (exitCode, output) = await ExecuteAsync(hook, evt, extraEnv, ct);
            if (string.IsNullOrWhiteSpace(output)) continue;
            messages.Append(messages.Length > 0 ? "\n" : "").Append(output);
            if (exitCode != 0) messages.Append($"（{evt} 退出码 {exitCode}）");
        }
        return messages.ToString();
    }

    /// <summary>工具类事件的环境变量（工具名 / 参数 / 结果，结果按上限截断）。</summary>
    private static Dictionary<string, string> ToolEnv(string toolName, string argsJson, string? resultText)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AGENT_TOOL_NAME"] = toolName ?? "",
            ["AGENT_TOOL_ARGS"] = argsJson ?? "",
        };
        if (resultText is not null)
            env["AGENT_TOOL_RESULT"] = resultText.Length <= MaxResultForEnv
                ? resultText
                : resultText[..MaxResultForEnv];
        return env;
    }

    /// <summary>把工具调用参数序列化成 JSON（主 Agent 与子代理共用）。</summary>
    public static string SerializeArguments(IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        var dict = (arguments ?? Enumerable.Empty<KeyValuePair<string, object?>>())
            .ToDictionary(kv => kv.Key, kv => kv.Value?.ToString());
        return JsonSerializer.Serialize(dict);
    }

    /// <summary>工具名是否命中某条钩子（纯函数，供测试）。</summary>
    public bool PreMatches(string toolName) => Matching(PreToolUse, toolName).Any();

    public bool PostMatches(string toolName) => Matching(PostToolUse, toolName).Any();

    private IEnumerable<ResolvedHook> Matching(string evt, string toolName)
        => _hooks.Where(h => h.Event == evt && h.Matcher.IsMatch(toolName ?? ""));

    private async Task<(int ExitCode, string Output)> ExecuteAsync(
        ResolvedHook hook, string evt, IReadOnlyDictionary<string, string>? extraEnv, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            WorkingDirectory = _workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows())
        {
            psi.FileName = "cmd.exe";
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add(hook.Command);
        }
        else
        {
            psi.FileName = "/bin/sh";
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(hook.Command);
        }

        psi.Environment["AGENT_EVENT"] = evt;
        if (extraEnv is not null)
            foreach (var (key, value) in extraEnv)
                psi.Environment[key] = value ?? "";

        var sw = System.Diagnostics.Stopwatch.StartNew();
        DebugLog.Write(DebugLog.Category.Hook,
            $"执行 {evt} matcher={hook.Matcher} command={DebugLog.Clamp(hook.Command, 120)}");
        try
        {
            using var process = Process.Start(psi);
            if (process is null) return (-1, "钩子进程启动失败。");

            // 按字节读再自动识别编码（UTF-8 严格解码失败回退 GBK）：
            // Windows 下 cmd 的中文输出常是当前代码页（GBK）字节，直接按 UTF-8 读会变成乱码。
            var stdoutTask = ReadStreamAsTextAsync(process.StandardOutput.BaseStream, ct);
            var stderrTask = ReadStreamAsTextAsync(process.StandardError.BaseStream, ct);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(hook.TimeoutSeconds));
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* 进程可能已退出 */ }
                if (ct.IsCancellationRequested) throw;
                return (-1, $"钩子执行超时（>{hook.TimeoutSeconds}s），已终止。");
            }

            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            var combined = (stdout + (stderr.Length > 0 ? "\n" + stderr : "")).Trim();
            DebugLog.Write(DebugLog.Category.Hook,
                $"完成 {evt} exit={process.ExitCode} 用时={sw.ElapsedMilliseconds}ms 输出={combined.Length} 字符");
            return (process.ExitCode, Truncate(combined));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (-1, $"钩子执行失败：{ex.Message}");
        }
    }

    private static async Task<string> ReadStreamAsTextAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        return Plugins.FileSystemPlugin.DecodeWithEncoding(ms.ToArray()).Text;
    }

    private static string Truncate(string text)
        => text.Length <= MaxOutputChars ? text : text[..MaxOutputChars] + "\n[... 钩子输出已截断]";
}

/// <summary>单条工具钩子配置（appsettings.json 的 AgentSettings.Hooks）。</summary>
public sealed class ToolHookConfig
{
    /// <summary>
    /// 事件：preToolUse / postToolUse / userPromptSubmit / sessionStart / sessionEnd /
    /// preCompact / stop / subagentStop（见 <see cref="ToolHookRunner.Events"/>）。
    /// </summary>
    public string Event { get; set; } = ToolHookRunner.PreToolUse;

    /// <summary>匹配主体正则（大小写不敏感，默认 .* 匹配全部）：工具事件匹配工具名，子代理结束匹配代理名，其余匹配空串。</summary>
    public string Matcher { get; set; } = ".*";

    /// <summary>要执行的本地命令（Windows 用 cmd /c，其它平台用 /bin/sh -c）。</summary>
    public string Command { get; set; } = "";

    /// <summary>单次执行超时秒数（1~300，默认 30）。</summary>
    public int TimeoutSeconds { get; set; } = 30;
}
