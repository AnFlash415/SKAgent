using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
/// 参数有**两条通道**：环境变量（本程序原有方式）与 **stdin 的 JSON 载荷（Claude Code 兼容）**。
///   - 环境变量：固定带 <c>AGENT_EVENT</c>；工具类另带 <c>AGENT_TOOL_NAME</c>/<c>AGENT_TOOL_ARGS</c>/
///     <c>AGENT_TOOL_RESULT</c>，能解析出目标文件时再带 <c>AGENT_TOOL_FILE_PATH</c>；
///     其它事件带 <c>AGENT_PROMPT</c>/<c>AGENT_REPLY</c>/<c>AGENT_AGENT</c>/<c>AGENT_REASON</c>/<c>AGENT_SESSION_ID</c>。
///   - stdin JSON：<c>{"session_id","cwd","hook_event_name","tool_name","tool_input","tool_response"…}</c>，
///     事件名用 Claude Code 的 PascalCase（<c>PreToolUse</c>），工具参数原样放在 <c>tool_input</c> 里，
///     并补一个 <c>file_path</c>（取自 <c>path</c>/<c>sourcePath</c>/<c>outputPath</c>/<c>destination</c>）。
///     **必须两条都给**：真实项目里的 <c>pre-edit.ps1</c> 只从 stdin 读 <c>tool_input.file_path</c>，
///     只有环境变量时它拿到空输入、报「File path is empty」并 exit 1，把 <c>edit_file</c>/<c>write_file</c> 全挡下来。
///     载荷序列化成**纯 ASCII**（非 ASCII 字符写成 <c>\uXXXX</c>），这样钩子按 UTF-8 还是 GBK 读都不会乱码。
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

    /// <summary>
    /// stdin 载荷上限：超过时只保留 <c>file_path</c>。钩子若不读 stdin，
    /// 写满匿名管道缓冲区（Windows 约 4KB）会把这次调用一直拖到超时。
    /// </summary>
    private const int MaxStdinPayloadChars = 16000;

    /// <summary>写 stdin 载荷的最长等待：读 stdin 的钩子毫秒级完成，不读的不能拖住调用。</summary>
    private static readonly TimeSpan StdinWriteTimeout = TimeSpan.FromSeconds(3);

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
                // 回显「钩子实际收到什么」：脚本多只读 stdin 的 tool_input.file_path，
                // 分不清是「没取到参数」还是「按自己的规则拒绝」时，模型会反复改调用参数。
                // 真实事故：pre-edit.ps1 报「File path is empty」，其实是我们压根没传路径。
                if (BuildPayloadHint(extraEnv) is { Length: > 0 } hint)
                    reason += $"\n{evt} 钩子收到的参数: {hint}";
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

    /// <summary>
    /// 工具类事件的环境变量（工具名 / 参数 / 结果 / 目标文件）。
    /// <c>AGENT_TOOL_FILE_PATH</c> 是给「只认路径」的旧钩子留的兜底——Claude Code 风格的
    /// 钩子从 stdin 的 <c>tool_input.file_path</c> 拿路径，这里再用环境变量给一份。
    /// </summary>
    private Dictionary<string, string> ToolEnv(string toolName, string argsJson, string? resultText)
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
        if (ResolveToolPath(TryGetFilePath(argsJson)) is { Length: > 0 } filePath)
            env["AGENT_TOOL_FILE_PATH"] = filePath;
        return env;
    }

    /// <summary>
    /// 把工具参数里的目标路径解析成**绝对路径**（相对路径按 <see cref="_workingDirectory"/> 展开）。
    ///
    /// 为什么要绝对：Claude Code 给钩子的 <c>tool_input.file_path</c> 恒为绝对路径，而模型传给我们的是
    /// 相对路径（<c>Admin/HuaMing.Core/…</c>）。真实项目的 <c>pre-edit.ps1</c> 用
    /// <c>filePath.StartsWith(项目根)</c> 判断「是否在本项目内」，相对路径必然判 false，
    /// 于是打印 <c>[INFO] File not in project directory, skip backup</c> 后静默 <c>exit 0</c>——
    /// 用户看到的现象就是「钩子没触发」，实际每次都在跑、只是备份从来没做成。
    ///
    /// 解析失败（非法字符/超长）时原样返回，绝不让预处理把一次工具调用炸掉。
    /// </summary>
    internal string ResolveToolPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try
        {
            return Path.IsPathRooted(path)
                ? Path.GetFullPath(path)
                : Path.GetFullPath(Path.Combine(_workingDirectory, path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    /// <summary>工具参数里可能承载目标文件的键（按优先级；Claude Code 习惯叫 <c>file_path</c>）。</summary>
    private static readonly string[] FilePathKeys =
        ["path", "file_path", "sourcePath", "outputPath", "destination"];

    /// <summary>从工具参数 JSON 里取目标文件路径；取不到返回 null（任何情况都不抛异常）。</summary>
    private static string? TryGetFilePath(string? argsJson)
    {
        if (string.IsNullOrWhiteSpace(argsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(argsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var key in FilePathKeys)
            {
                foreach (var property in doc.RootElement.EnumerateObject())
                {
                    if (!property.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) continue;
                    if (property.Value.ValueKind != JsonValueKind.String) continue;
                    var value = property.Value.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) return value;
                }
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// 把工具调用参数序列化成 JSON（主 Agent 与子代理共用）。
    /// **必须保住嵌套结构**：<c>replace_in_files</c> 这类参数是数组/对象，早先的
    /// <c>kv.Value?.ToString()</c> 会把它们压成 <c>"System.Collections.Generic.List`1[System.String]"</c>，
    /// 钩子拿到的参数等于废的。
    /// </summary>
    public static string SerializeArguments(IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        var obj = new JsonObject();
        foreach (var (key, value) in arguments ?? Enumerable.Empty<KeyValuePair<string, object?>>())
            obj[key] = ToJsonNode(value);
        return obj.ToJsonString();
    }

    /// <summary>参数值 → JSON 节点：已是节点/元素的原样保留，其它按 JSON 序列化（规则见 <see cref="AppJson.ToNode"/>）。</summary>
    private static JsonNode? ToJsonNode(object? value) => AppJson.ToNode(value);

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
            // 与 CommandPlugin / ProcessRunner 同一口径：走 ArgumentList 时 .NET 会把命令内部的双引号
            // 转义成 \"，cmd 不认——钩子命令里带引号的路径（`"C:\My Path\x.ps1"`）会直接报「不是内部或外部命令」。
            // 改用一整行：/d 关闭 AutoRun，/s 只剥最外层一对引号、其余原样交给内部命令。
            psi.FileName = "cmd.exe";
            psi.Arguments = $"/d /s /c \"{hook.Command}\"";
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

        // 钩子是自动化脚本：任何交互提问都无人应答，关掉 stdin 让它快速失败。
        ProcessRunner.UseNonInteractiveInput(psi);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        DebugLog.Write(DebugLog.Category.Hook,
            $"执行 {evt} matcher={hook.Matcher} command={DebugLog.Clamp(hook.Command, 120)}");
        try
        {
            using var process = Process.Start(psi);
            if (process is null) return (-1, "钩子进程启动失败。");
            await WriteHookPayloadAsync(process, evt, extraEnv).ConfigureAwait(false);
            ProcessRunner.CloseInput(process);

            // 按字节读再自动识别编码（UTF-8 严格解码失败回退 GBK）：
            // Windows 下 cmd 的中文输出常是当前代码页（GBK）字节，直接按 UTF-8 读会变成乱码。
            var stdoutPump = new ProcessRunner.BytePump(process.StandardOutput.BaseStream);
            var stderrPump = new ProcessRunner.BytePump(process.StandardError.BaseStream);
            var pumps = Task.WhenAll(stdoutPump.Task, stderrPump.Task);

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

            // 钩子进程退出后，输出泵可能还被它拉起的子进程握着管道（钩子里 start /b、nohup …）：
            // 无限等会挂死整轮对话。与 CommandPlugin 同一口径，最多再等 2 秒，按已收到的字节返回。
            var pumpsDone = await Plugins.CommandPlugin.WaitPumpsAsync(pumps);
            var pipesHeld = !pumpsDone;
            var stdout = stdoutPump.SnapshotText();
            var stderr = stderrPump.SnapshotText();
            var combined = (stdout + (stderr.Length > 0 ? "\n" + stderr : "")).Trim();
            if (pipesHeld)
                combined = (combined + "\n" + Plugins.CommandPlugin.PipeHeldNote).Trim();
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

    /// <summary>
    /// 把 Claude Code 风格的 JSON 载荷写进钩子的 stdin（必须在 <see cref="ProcessRunner.CloseInput"/> 之前）。
    ///
    /// 真实项目的钩子只从 stdin 取参数（<c>pre-edit.ps1</c> 读 <c>tool_input.file_path</c>），
    /// 拿不到就报「File path is empty」并 exit 1，把写类工具全挡下来——所以环境变量与 stdin 两条都得给。
    /// 事件名用 PascalCase（<c>PreToolUse</c>），工具参数原样展开进 <c>tool_input</c> 并补一个 <c>file_path</c>。
    ///
    /// **绝不抛异常**：调用方的 catch 会把任何异常变成非零退出，让一个只观察的钩子变成阻断。
    /// 钩子可能根本不读 stdin，写满匿名管道缓冲区（Windows 约 4KB）会一直阻塞到本次调用超时，
    /// 因此超过 <see cref="StdinWriteTimeout"/> 就放弃（随后 <c>CloseInput</c> 关掉管道）。
    /// </summary>
    private async Task WriteHookPayloadAsync(
        Process process, string evt, IReadOnlyDictionary<string, string>? extraEnv)
    {
        string Get(string key)
            => extraEnv is not null && extraEnv.TryGetValue(key, out var value) ? value : "";

        try
        {
            // file_path 必须是绝对路径（Claude Code 契约）：真实项目的钩子拿它跟项目根做 StartsWith，
            // 相对路径会被判成「不在项目内」而静默跳过备份。
            var filePath = ResolveToolPath(TryGetFilePath(Get("AGENT_TOOL_ARGS")));
            var toolName = Get("AGENT_TOOL_NAME");

            var payload = new JsonObject
            {
                ["session_id"] = Get("AGENT_SESSION_ID"),   // 工具类事件没有这项，留空即可
                ["cwd"] = _workingDirectory,
                ["hook_event_name"] = PascalEvent(evt),
            };

            if (toolName.Length > 0)
            {
                payload["tool_name"] = toolName;
                payload["tool_input"] = BuildToolInput(Get("AGENT_TOOL_ARGS"), filePath);
                var result = Get("AGENT_TOOL_RESULT");
                if (result.Length > 0) payload["tool_response"] = result;
            }
            else
            {
                // 非工具事件（userPromptSubmit / stop / preCompact …）：按 Claude Code 的字段名对齐
                foreach (var (env, field) in NamedPayloadFields)
                {
                    var value = Get(env);
                    if (value.Length > 0) payload[field] = value;
                }
            }

            var json = payload.ToJsonString();   // 默认转义非 ASCII 为 \uXXXX，钩子按 UTF-8/GBK 读都不会乱码
            if (json.Length > MaxStdinPayloadChars)
                json = MinimalPayload(evt, filePath);

            var write = process.StandardInput.WriteAsync(json);
            if (await Task.WhenAny(write, Task.Delay(StdinWriteTimeout)).ConfigureAwait(false) != write)
            {
                // 钩子没在读 stdin：不再等（CloseInput 会关管道，挂起的写随后失败）
                _ = write.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                DebugLog.Write(DebugLog.Category.Hook, $"钩子未读 stdin，{StdinWriteTimeout.TotalSeconds:0}s 后放弃写入（{evt}）");
                return;
            }
            await write.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DebugLog.Write(DebugLog.Category.Hook,
                $"写入 stdin 载荷失败（{evt}）：{DebugLog.Clamp(ex.Message, 160)}");
        }
    }

    /// <summary>非工具事件的环境变量 → stdin 字段名。</summary>
    private static readonly (string Env, string Field)[] NamedPayloadFields =
    [
        ("AGENT_PROMPT", "prompt"),
        ("AGENT_REPLY", "reply"),
        ("AGENT_AGENT", "agent"),
        ("AGENT_REASON", "reason"),
    ];

    /// <summary>规范事件名 → Claude Code 的 PascalCase（<c>preToolUse</c> → <c>PreToolUse</c>）。</summary>
    internal static string PascalEvent(string evt)
        => string.IsNullOrEmpty(evt) ? "" : char.ToUpperInvariant(evt[0]) + evt[1..];

    /// <summary>
    /// 钩子阻断时回显「它实际收到了什么参数」，紧跟在报错后面给模型看。
    /// 真实事故：<c>pre-edit.ps1</c> 报「File path is empty」，模型以为是参数写错，
    /// 连着换了十几种写法——其实是钩子根本拿不到路径。把收到的东西摆在报错旁边，
    /// 一眼就能分清是「没收到」还是「收到了但按自己的规则拒绝」。
    /// 非工具事件（没有 <c>AGENT_TOOL_ARGS</c>）返回空串，调用方据此不追加任何内容。
    /// </summary>
    internal static string BuildPayloadHint(IReadOnlyDictionary<string, string>? extraEnv)
    {
        if (extraEnv is null
            || !extraEnv.TryGetValue("AGENT_TOOL_ARGS", out var args)
            || string.IsNullOrWhiteSpace(args))
            return "";

        var parts = new List<string>(3);
        if (extraEnv.TryGetValue("AGENT_TOOL_NAME", out var toolName) && !string.IsNullOrWhiteSpace(toolName))
            parts.Add($"tool={DebugLog.Clamp(toolName, 60)}");
        // 优先用 ToolEnv 里已解析好的绝对路径（与真正写进 stdin 的一致），
        // 否则回显的路径和钩子看到的不是同一个，排查时会被带偏。
        var filePath = extraEnv.TryGetValue("AGENT_TOOL_FILE_PATH", out var resolved) && !string.IsNullOrWhiteSpace(resolved)
            ? resolved
            : TryGetFilePath(args);
        parts.Add(!string.IsNullOrWhiteSpace(filePath)
            ? $"file_path={DebugLog.Clamp(filePath, 200)}"
            : "file_path=（未取到）");
        parts.Add($"args={DebugLog.Clamp(args, 200)}");
        return string.Join("；", parts);
    }

    /// <summary>
    /// 工具参数 → <c>tool_input</c>：能解析成 JSON 对象就原样用，再补一个 <c>file_path</c>
    /// （Claude Code 的钩子只认这个键，我们的参数可能叫 <c>path</c>）。
    /// </summary>
    internal static JsonObject BuildToolInput(string? argsJson, string? filePath)
    {
        JsonObject input;
        try
        {
            input = string.IsNullOrWhiteSpace(argsJson)
                ? new JsonObject()
                : JsonNode.Parse(argsJson) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            input = new JsonObject();
        }
        if (!string.IsNullOrWhiteSpace(filePath))
            input["file_path"] = filePath;
        return input;
    }

    /// <summary>
    /// 载荷超限时的最小载荷：只留钩子判断「该不该拦」真正需要的东西。
    /// 参数正文（如 <c>replace_in_files</c> 上万字符的 find/replace）不塞进来。
    /// </summary>
    private string MinimalPayload(string evt, string? filePath)
    {
        var minimal = new JsonObject
        {
            ["cwd"] = _workingDirectory,
            ["hook_event_name"] = PascalEvent(evt),
        };
        if (!string.IsNullOrWhiteSpace(filePath))
            minimal["tool_input"] = new JsonObject { ["file_path"] = filePath };
        return minimal.ToJsonString();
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
