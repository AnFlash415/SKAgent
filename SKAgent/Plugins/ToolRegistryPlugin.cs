using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.SemanticKernel;

namespace SKAgent.Plugins;

/// <summary>
/// 外部工具注册表插件：把 Tool/ 目录下已登记的可执行工具暴露为 KernelFunction，
/// 供 Agent 自动发现、读取说明并执行。
///
/// 与技能插件（SkillRegistryPlugin）同模式：目录扫描 → 清单 → 注入系统提示。
/// - 可执行文件留在 Tool/（跟随程序安装位置，构建时拷贝）；
///   登记清单 tools.json、服务 PID .pids.json、使用经验 NOTES.md 是**运行时积累的用户数据**，
///   放在 registryRoot（默认 = toolsRoot；生产环境由 AgentService 指向状态目录，
///   否则 dotnet clean / 重装二进制会连登记与踩坑记录一起清掉）。
/// - executable 型：前台执行带超时，工作目录为工具所在目录
/// - service 型：后台启动（保存 PID 到 &lt;registryRoot&gt;/.pids.json），可用 http_get/http_post 访问 endpoint
/// - 启动时扫描未登记的新工具目录，先自动检索（BuildProbeContextAsync）再用 LLM 提炼登记草稿带默认值确认
///   （SetLlmExtractor 注入提取器；LLM 不可用回退逐项 Q&A；非交互跳过，可用 /register-tool 补登）
/// - 使用经验：note_tool_usage 记录到 &lt;registryRoot&gt;/&lt;name&gt;/NOTES.md（去重），read_tool 附带全文
/// </summary>
public sealed class ToolRegistryPlugin
{
    private readonly string _toolsRoot;
    /// <summary>登记数据目录（tools.json / .pids.json / &lt;name&gt;/NOTES.md）；默认与 <see cref="_toolsRoot"/> 相同。</summary>
    private readonly string _registryRoot;
    private readonly string _spillDirectory;
    private readonly int _maxOutputChars;
    private readonly object _lock = new();
    private readonly Dictionary<string, int> _runningServices = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// LLM 登记草稿提取器（由 AgentService 注入，经 _chat 调用模型）。
    /// 入参为工具目录名与探测上下文，返回登记的 JSON 草稿（里 Json 格式，见 BuildDraft）；
    /// 为 null（不可用）时登记回退到原有逐项 Q&amp;A。
    /// </summary>
    private Func<string, string, CancellationToken, Task<string?>>? _llmExtractor;

    /// <summary>manifest 文件名（位于 registryRoot）。</summary>
    public const string ManifestFile = "tools.json";

    /// <summary>后台服务 PID 持久化文件名（位于 registryRoot）。</summary>
    public const string PidsFile = ".pids.json";

    /// <summary>工具使用经验学习文件（位于 registryRoot/&lt;name&gt;/，note_tool_usage 读写、read_tool 携带）。</summary>
    public const string NotesFile = "NOTES.md";

    // ---------------------------------------------------------------
    // 登记清单 POCO（tools.json 结构）
    // ---------------------------------------------------------------
    public sealed class ToolManifest
    {
        public int Version { get; set; } = 1;
        public List<ToolEntry> Tools { get; set; } = [];
    }

    public sealed class ToolEntry
    {
        public string Name { get; set; } = "";
        /// <summary>工具类型：executable（前台执行）| service（后台启动）。</summary>
        public string Type { get; set; } = "executable";
        /// <summary>相对 Tool/&lt;name&gt;/ 的可执行文件（或 service 启动命令/参数）。</summary>
        public string? Entry { get; set; }
        /// <summary>service 型 HTTP 基址。</summary>
        public string? Endpoint { get; set; }
        public string Description { get; set; } = "";
        public List<string> Capabilities { get; set; } = [];
        public string? Usage { get; set; }
        public DateTime AddedAt { get; set; } = DateTime.Now;
    }

    /// <summary>登记漂移问题的类型。</summary>
    public enum ToolHealthKind
    {
        /// <summary>Tool/ 下有该目录，但 tools.json 里没有对应条目（run_tool 会直接拒绝）。</summary>
        Unregistered,
        /// <summary>tools.json 里有条目，但 Tool/&lt;name&gt;/ 目录已不存在。</summary>
        MissingDirectory,
        /// <summary>条目在，但入口无法解析（未配置且探测不到 / 文件不存在 / 越界）。</summary>
        InvalidEntry,
    }

    /// <summary>
    /// 一条登记漂移问题。<see cref="Kind"/> 为 <see cref="ToolHealthKind"/> 的字符串形式（unregistered / missing-dir / invalid-entry），
    /// 便于直接写进 JSON 与日志。
    /// </summary>
    public sealed record ToolHealthIssue(string Name, ToolHealthKind Kind, string Detail)
    {
        public string KindText => Kind switch
        {
            ToolHealthKind.Unregistered => "unregistered",
            ToolHealthKind.MissingDirectory => "missing-dir",
            _ => "invalid-entry",
        };
    }

    /// <param name="toolsRoot">Tool/ 目录（各工具子目录与可执行文件所在位置）。</param>
    /// <param name="tempDirectory">运行输出/完整日志的落盘目录（通常是临时脚本目录，退出自动清空）。</param>
    /// <param name="maxOutputChars">单次返回给模型的字符上限（与 run_command 同一口径）。</param>
    /// <param name="registryRoot">
    /// 登记数据目录（tools.json / .pids.json / &lt;name&gt;/NOTES.md）。留空 = 与 <paramref name="toolsRoot"/> 相同
    /// （保持既有调用方与离线测试的行为）；生产环境由 AgentService 指向用户级状态目录。
    /// </param>
    public ToolRegistryPlugin(string toolsRoot, string? tempDirectory = null, int maxOutputChars = 50 * 1024,
        string? registryRoot = null)
    {
        _toolsRoot = Path.GetFullPath(toolsRoot ?? ".");
        Directory.CreateDirectory(_toolsRoot);
        _registryRoot = Path.GetFullPath(
            string.IsNullOrWhiteSpace(registryRoot) ? _toolsRoot : registryRoot);
        Directory.CreateDirectory(_registryRoot);
        _spillDirectory = string.IsNullOrWhiteSpace(tempDirectory)
            ? Path.GetTempPath()
            : Path.GetFullPath(tempDirectory);
        _maxOutputChars = Math.Max(4 * 1024, maxOutputChars);
    }

    /// <summary>工具根目录（Tool/ 的完整路径）。</summary>
    public string ToolsRoot => _toolsRoot;

    /// <summary>登记数据根目录（tools.json / .pids.json / NOTES.md 的实际存放位置）。</summary>
    public string RegistryRoot => _registryRoot;

    // ---------------------------------------------------------------
    // manifest 读写
    // ---------------------------------------------------------------
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        // 读写统一：文件用 camelCase（version/tools/name...），读取大小写不敏感，
        // 兼容手写小写键（如仓库 Tool/tools.json）与程序写回的 PascalCase 历史文件。
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private string ManifestPath => Path.Combine(_registryRoot, ManifestFile);

    private ToolManifest LoadManifest()
    {
        lock (_lock)
        {
            if (!File.Exists(ManifestPath))
                return new ToolManifest();
            try
            {
                return JsonSerializer.Deserialize<ToolManifest>(File.ReadAllText(ManifestPath), JsonOpts) ?? new ToolManifest();
            }
            catch
            {
                return new ToolManifest();
            }
        }
    }

    private void SaveManifest(ToolManifest manifest)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_registryRoot);
            File.WriteAllText(ManifestPath, JsonSerializer.Serialize(manifest, JsonOpts));
        }
    }

    /// <summary>isValidName：与技能插件一致的小写标识符规则。</summary>
    private static bool IsValidName(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name ?? string.Empty, "^[a-z0-9][a-z0-9_\\-]{0,63}$");

    private static string Quote(string s) => $"“{s}”";

    // ---------------------------------------------------------------
    // 工具发现
    // ---------------------------------------------------------------
    private IEnumerable<ToolEntry> ListToolInfos()
    {
        var manifest = LoadManifest();
        return manifest.Tools.OrderBy(t => t.Name, StringComparer.Ordinal);
    }

    /// <summary>已登记工具数量（`/doctor` 展示用，不触发目录探测）。</summary>
    public int ToolCount => ListToolInfos().Count();

    /// <summary>已登记工具名（按名字排序；`/pm list` 展示组件清单用，不触发目录探测）。</summary>
    public IReadOnlyList<string> ToolNames => ListToolInfos().Select(t => t.Name).ToList();

    /// <summary>
    /// 列出当前所有已登记的外部工具（名字/类型/简介/能力）。
    /// 入口/目录已损坏的工具额外带一个 <c>health</c> 字段（healthy 时省略，不占上下文），
    /// 让模型不必对着一个跑不起来的工具白白浪费步数。
    /// </summary>
    [KernelFunction("list_tools")]
    [ToolContract("列出外部工具",
        "需要外部能力时先看清单，别急着写临时脚本。",
        Quiet = true,
        Parallel = true)]
    [Description("列出所有已登记的外部工具（工具名 + 类型 + 简介 + 能力）。外部工具是 Tool/ 目录下登记的第三方可执行程序，如 ffmpeg（视频处理）、qdrant（向量库服务）。")]
    public string ListTools()
    {
        var items = ListToolInfos()
            .Select(t => new ToolInfoDto
            {
                Name = t.Name,
                Type = t.Type,
                Description = t.Description,
                Capabilities = t.Capabilities,
                Health = QuickHealth(t),
            })
            .ToList();
        return JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = false });
    }

    /// <summary>list_tools 的单条输出（键名固定小写，健康时省略 health）。</summary>
    private sealed class ToolInfoDto
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("type")] public string Type { get; set; } = "";
        [JsonPropertyName("description")] public string Description { get; set; } = "";
        [JsonPropertyName("capabilities")] public List<string> Capabilities { get; set; } = [];

        [JsonPropertyName("health")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Health { get; set; }
    }

    /// <summary>
    /// 廉价体检（供每轮都调用的 list_tools）：只看目录是否存在、已写死的入口能否解析。
    /// 不做 DetectExecutable 递归扫描——Entry 为空时留给 run_tool 现场探测，避免每轮走一遍目录树。
    /// </summary>
    private string? QuickHealth(ToolEntry tool)
    {
        if (!Directory.Exists(Path.Combine(_toolsRoot, tool.Name)))
            return "missing-dir";
        if (!string.IsNullOrWhiteSpace(tool.Entry) && ResolveEntry(tool, deriveEntry: false).FullPath is null)
            return "invalid-entry";
        return null;
    }

    /// <summary>读取某工具的完整登记信息，并附上历史使用经验（Tool/&lt;name&gt;/NOTES.md，若有）。</summary>
    [KernelFunction("read_tool")]
    [ToolContract("读取工具说明与历史经验",
        "执行外部工具前先 read_tool，能看到之前记录在 NOTES.md 里的踩坑。",
        Quiet = true,
        Parallel = true)]
    [Description("读取某外部工具的完整登记信息（工具名、类型、可执行入口、service 端点、用途、能力、使用示例），若存在 NOTES.md 会一并附上历史使用经验。")]
    public string ReadTool(
        [Description("已登记的工具名，如 ffmpeg / qdrant")] string name)
    {
        var tool = FindTool(name);
        if (tool is null)
            return $"工具未登记: {name}（可先放入 Tool/{name}/，再对话要求登记）";
        var text = JsonSerializer.Serialize(tool, JsonOpts);

        // entry 未登记时不写回清单，而是现场探测后只在这里展示（派生事实不落盘，避免漂移）
        if (string.IsNullOrWhiteSpace(tool.Entry))
        {
            var detected = DetectExecutable(tool.Name);
            text += detected is null
                ? "\n\n【入口】未登记，且目录内未探测到可执行文件（*.exe/*.cmd/*.bat/*.sh/*.ps1），run_tool 将失败。"
                : $"\n\n【入口（现场探测，未登记）】{detected}";
        }

        // 附带使用经验：NOTES.md 存在则追加全文，模型执行工具前能看到历史踩坑/新用法
        var notesPath = NotesPath(name);
        if (File.Exists(notesPath))
        {
            var notes = File.ReadAllText(notesPath, System.Text.Encoding.UTF8).Trim();
            if (!string.IsNullOrWhiteSpace(notes))
                text += "\n\n【使用经验】\n" + notes;
        }
        return text;
    }

    private ToolEntry? FindTool(string name)
    {
        if (!IsValidName(name))
            return null;
        return ListToolInfos().FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    // ---------------------------------------------------------------
    // 使用经验记录（note_tool_usage）
    // ---------------------------------------------------------------

    /// <summary>
    /// 记录一次使用某外部工具的经验/新用法/踩坑到 Tool/&lt;name&gt;/NOTES.md。
    /// 若类似内容已存在则不重复记录（去重：精确匹配 / 包含关系 / token 交集占比）。
    /// </summary>
    [KernelFunction("note_tool_usage")]
    [ToolContract("记录工具使用经验",
        "用出新用法或踩坑后记一条，下次 read_tool 能看到；自动去重。",
        Quiet = true)]
    [Description("记录一次使用某外部工具的经验/新用法/踩坑到 Tool/<name>/NOTES.md。若类似内容已存在则不重复记录。")]
    public string NoteToolUsage(
        [Description("已登记的工具名，如 ffmpeg / qdrant")] string name,
        [Description("本次经验内容（简练一句话或短段，如：转多段视频请用 -f concat 而非逐个拼接）")] string note)
    {
        if (string.IsNullOrWhiteSpace(note))
            return "经验内容为空，未记录。";
        if (!IsValidName(name))
            return $"工具名不合法: {name}";
        if (FindTool(name) is null)
            return $"工具未登记: {name}（可先放入 Tool/{name}/，再要求登记）";

        var notesPath = NotesPath(name);
        var existing = File.Exists(notesPath) ? File.ReadAllText(notesPath, System.Text.Encoding.UTF8) : "";
        var noteTrimmed = note.Trim();

        // 去重：已存在的经验不追加
        if (IsDuplicateNote(existing, noteTrimmed))
            return $"该经验已存在，未重复记录。";

        // 首次写入时带标题
        if (string.IsNullOrWhiteSpace(existing))
        {
            existing = $"# {name} 使用经验\n";
        }
        else if (!existing.EndsWith('\n'))
        {
            existing += "\n";
        }

        var line = $"- [{DateTime.Now:yyyy-MM-dd HH:mm}] {noteTrimmed}";
        // 登记数据目录可能独立于 Tool/（状态目录），首次记录时这一层还不存在
        Directory.CreateDirectory(Path.GetDirectoryName(notesPath)!);
        File.WriteAllText(notesPath, existing + line + "\n", System.Text.Encoding.UTF8);
        return $"已记录工具 {name} 的使用经验（写入 {name}/{NotesFile}）。";
    }

    /// <summary>NOTES.md 的完整路径（位于 &lt;registryRoot&gt;/&lt;name&gt;/NOTES.md）。name 须为合法工具名，与目录一致。</summary>
    private string NotesPath(string name)
    {
        // 先校验名称，杜绝路径穿越（Path.Combine(_registryRoot, "..\\x") 之类）；与 ResolveEntry 的目录解析保持一致
        if (!IsValidName(name))
            throw new ArgumentException($"工具名不合法: {name}", nameof(name));
        return Path.Combine(_registryRoot, name, NotesFile);
    }

    /// <summary>
    /// 判断一条新经验是否与既有 NOTES 内容重复。
    /// 实现已抽到 <see cref="NoteDedup"/>（与知识库去重共用同一套逻辑），这里保留转发入口。
    /// </summary>
    public static bool IsDuplicateNote(string existingContent, string newNote)
        => NoteDedup.IsDuplicateNote(existingContent, newNote);

    // ---------------------------------------------------------------
    // 执行工具
    // ---------------------------------------------------------------

    /// <summary>
    /// 执行已登记的外部工具。
    /// executable 型：前台运行带超时，返回退出码 + stdout/stderr（工作目录 = 工具所在目录）。
    /// service 型：后台启动，保存 PID，返回 endpoint 供 http_get/http_post 访问；已在运行则返回当前 PID。
    /// </summary>
    [KernelFunction("run_tool")]
    [ToolContract("运行外部工具",
        "工作目录是工具自身目录，路径参数要按工具目录或绝对路径理解；服务型工具会后台启动。",
        "arguments 会原样拼进命令行；参数含多层引号或很长时改用脚本文件/配置文件传参，不要反复试转义。",
        Quiet = true)]
    [Description("执行一个已登记的外部工具。executable 型返回运行输出；service 型在后台启动服务并返回 PID 与 endpoint（随后用 http_get/http_post 访问其 API）。")]
    public async Task<string> RunToolAsync(
        [Description("已登记的工具名，如 ffmpeg")] string name,
        [Description("传给工具的启动/运行参数（命令参数/命令行，可为空）")] string? arguments = null,
        [Description("executable 型执行超时毫秒数，默认 30000")] int timeoutMs = 30000,
        CancellationToken cancellationToken = default)
    {
        var tool = FindTool(name);
        if (tool is null)
            return $"工具未登记: {name}（可先放入 Tool/{name}/，再要求登记）";

        if (!IsValidName(name))
            return $"工具名不合法: {name}";

        return tool.Type switch
        {
            "service" => StartService(tool),
            _ => await RunExecutableAsync(tool, arguments, timeoutMs, cancellationToken),
        };
    }

    /// <summary>从 tools.json 注销一个已登记的外部工具（只移除登记条目，不删除 Tool/&lt;name&gt;/ 目录文件）。</summary>
    [KernelFunction("unregister_tool")]
    [ToolContract("注销外部工具", Quiet = true)]
    [Description("注销一个已登记的外部工具：从 tools.json 移除其登记条目（不删除 Tool/<name>/ 目录）。若该工具是运行中的 service，会先停止。")]
    public string UnregisterTool(
        [Description("要注销的工具名，如 ffmpeg / qdrant")] string name)
    {
        if (!IsValidName(name))
            return $"工具名不合法: {name}";

        var tool = FindTool(name);
        if (tool is null)
            return $"工具未登记: {name}";

        // service 型：先停止运行中的后台服务（内存 + 持久化 PID）
        if (string.Equals(tool.Type, "service", StringComparison.OrdinalIgnoreCase))
            StopTool(name);

        var manifest = LoadManifest();
        var removed = manifest.Tools.RemoveAll(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
        if (removed == 0)
            return $"工具未登记: {name}";
        SaveManifest(manifest);
        return $"已注销工具: {name}（tools.json 条目已移除，目录 Tool/{name}/ 保留）。";
    }

    /// <summary>停止一个已登记的 service 型后台工具（杀掉进程树并移除 PID 记录）。</summary>
    [KernelFunction("stop_tool")]
    [ToolContract("停止服务型外部工具", Quiet = true)]
    [Description("停止一个已登记的后台服务型（service）工具：杀掉对应后台进程并移除记录。")]
    public string StopTool(
        [Description("已登记的 service 型工具名，如 qdrant")] string name)
    {
        var tool = FindTool(name);
        if (tool is null)
            return $"工具未登记: {name}";
        if (!string.Equals(tool.Type, "service", StringComparison.OrdinalIgnoreCase))
            return $"工具 {name} 不是 service 型（type={tool.Type}），无需后台停止";

        var removed = false;

        // 内存记录
        if (_runningServices.TryGetValue(name, out var pid))
        {
            KillProcess(pid);
            _runningServices.Remove(name);
            removed = true;
        }

        // 持久化记录（跨启动/跨进程）
        var pids = LoadPids();
        if (pids.TryGetValue(name, out var savedEntry))
        {
            KillProcess(savedEntry.Pid);
            pids.Remove(name);
            SavePids(pids);
            removed = true;
        }

        return removed
            ? $"已停止服务 {name}（PID 已清理）。"
            : $"服务 {name} 当前未在运行（无 PID 记录）。";
    }

    // ---------------------------------------------------------------
    // executable 型：前台执行带超时（工作目录 = 工具所在目录）
    // ---------------------------------------------------------------
    private async Task<string> RunExecutableAsync(ToolEntry tool, string? arguments, int timeoutMs,
        CancellationToken cancellationToken)
    {
        var (entryPath, err) = ResolveEntry(tool);
        if (entryPath is null)
            return err ?? $"工具可执行入口无效: {tool.Entry}";

        var workDir = Path.GetDirectoryName(entryPath) ?? _toolsRoot;
        var isWindows = OperatingSystem.IsWindows();

        // 组装命令：<executable> [args]（可执行路径带引号以支持含空格的路径，参数留引号外）
        var inner = "\"" + entryPath + "\"";
        if (!string.IsNullOrWhiteSpace(arguments))
            inner += " " + arguments.Trim();

        var psi = new ProcessStartInfo
        {
            FileName = isWindows ? "cmd.exe" : "/bin/bash",
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            // 不设 StandardOutputEncoding / StandardErrorEncoding：与 run_command 同一口径——
            // 按原始字节读取，读回时用 DecodeWithEncoding 自动识别 UTF-8/GBK。
            // 中文 Windows 的工具（ffmpeg / qdrant 等）输出 GBK，硬按 UTF-8 解码会变成 \uFFFD。
        };
        if (isWindows)
        {
            // cmd 的引号规则与 CreateProcess 不同：ArgumentList 会把内部引号转义成 \"，cmd 不认。
            // /d 关闭 AutoRun，/s 只剥最外层一对引号，其余原样交给内部命令。
            psi.Arguments = $"/d /s /c \"{inner}\"";
        }
        else
        {
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(inner);
        }

        var stamp = $"{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid().ToString("N")[..6]}";
        var outPath = Path.Combine(_spillDirectory, $"tool-run-{stamp}.out");
        var errPath = Path.Combine(_spillDirectory, $"tool-run-{stamp}.err");

        using var outCapture = new CommandPlugin.OutputCapture(outPath);
        using var errCapture = new CommandPlugin.OutputCapture(errPath);

        using var proc = new Process { StartInfo = psi };
        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            return $"工具启动失败: {ex.Message}";
        }

        // 输出被重定向（管道 / CI / 无界面模式）时没有动态计时行，改用静态心跳证明「还在跑」
        CommandPlugin.ProgressHeartbeat? heartbeat = null;
        if (Console.IsOutputRedirected)
        {
            heartbeat = new CommandPlugin.ProgressHeartbeat($"{tool.Name} {arguments}".Trim());
            heartbeat.Start();
        }

        try
        {
            // 原始字节泵：边读边落盘（长任务期间可被外部 tail），同时把最新一行喂给进度通道
            var outPump = CommandPlugin.PumpAsync(proc.StandardOutput.BaseStream, outCapture);
            var errPump = CommandPlugin.PumpAsync(proc.StandardError.BaseStream, errCapture);

            // 超时与用户 Ctrl+C 同一条中断路径（此前 run_tool 只能等到 timeoutMs）
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linked.CancelAfter(Math.Max(1, timeoutMs));
            try
            {
                await proc.WaitForExitAsync(linked.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                try { await Task.WhenAny(Task.WhenAll(outPump, errPump), Task.Delay(1000)); } catch { }
                return BuildInterruptedResult(tool, inner, timeoutMs,
                    cancelled: cancellationToken.IsCancellationRequested,
                    outCapture, errCapture, outCapture.Path);
            }

            await Task.WhenAll(outPump, errPump);

            var stdout = outCapture.ReadText();
            var stderr = errCapture.ReadText();

            var result = new StringBuilder();
            result.AppendLine($"工具: {tool.Name}");
            result.AppendLine($"退出码: {proc.ExitCode}");
            if (stdout.Length > 0)
                result.AppendLine($"标准输出:\n{stdout}");
            if (stderr.Length > 0)
                result.AppendLine($"错误输出:\n{stderr}");
            if (stdout.Length == 0 && stderr.Length == 0)
                result.AppendLine("（无输出）");

            var limited = CommandPlugin.LimitOutput(tool.Name, result.ToString(), _spillDirectory, _maxOutputChars);
            outCapture.DeleteFile();
            errCapture.DeleteFile();
            return limited;
        }
        catch (Exception ex)
        {
            return $"工具执行失败: {ex.Message}";
        }
        finally
        {
            heartbeat?.Dispose();
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
    }

    /// <summary>中断结果（超时 / 用户取消）：把中断前已有的输出尾部还给模型，而不是一片空白。</summary>
    private static string BuildInterruptedResult(ToolEntry tool, string command, int timeoutMs, bool cancelled,
        CommandPlugin.OutputCapture stdout, CommandPlugin.OutputCapture stderr, string? logPath)
    {
        var sb = new StringBuilder();
        sb.AppendLine(cancelled
            ? "错误: 工具执行已被用户中断（Ctrl+C），已终止进程树"
            : $"错误: 工具执行超时（{timeoutMs}ms），已终止进程树");
        sb.AppendLine($"工具: {tool.Name}");
        sb.AppendLine($"命令: {command}");
        if (!string.IsNullOrWhiteSpace(logPath))
            sb.AppendLine($"输出日志: {logPath}");

        var tail = CommandPlugin.TailOf(stdout.ReadText() + stderr.ReadText(), 20);
        var label = cancelled ? "中断前" : "超时前";
        sb.AppendLine(tail.Length > 0 ? $"最近输出（{label}）:\n{tail}" : $"（{label}无输出）");
        return sb.ToString();
    }

    // ---------------------------------------------------------------
    // service 型：后台启动（保存 PID，可停止）
    // ---------------------------------------------------------------

    /// <summary>
    /// 解析 entry 为可执行文件路径（防路径穿越）。
    /// entry 相对 Tool/ 根（如 "demo/demo.cmd"），也兼容相对 Tool/&lt;name&gt;/ 的短路径（如 "demo.cmd"）。
    /// <paramref name="deriveEntry"/> 为 true 且条目没写 entry 时，现场探测目录内的可执行文件——
    /// **只在执行/读取时探测，不写回 tools.json**（派生事实一旦持久化就会与目录实际内容漂移）。
    /// </summary>
    private (string? FullPath, string? Error) ResolveEntry(ToolEntry tool, bool deriveEntry = true)
    {
        var entry = deriveEntry ? DeriveEntry(tool) : tool.Entry;
        if (string.IsNullOrWhiteSpace(entry))
            return (null, $"工具 {tool.Name} 未配置 Entry，且目录内未探测到可执行文件（*.exe/*.cmd/*.bat/*.sh/*.ps1）");

        // entry 可能含参数（如 "qdrant/qdrant.exe --uri 0.0.0.0:6333"），分开取首段做路径
        var entryFirst = entry.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0];
        var toolDir = Path.Combine(_toolsRoot, tool.Name);
        var baseFull = toolDir.EndsWith(Path.DirectorySeparatorChar)
            ? toolDir
            : toolDir + Path.DirectorySeparatorChar;

        string full;
        if (Path.IsPathRooted(entryFirst))
        {
            full = Path.GetFullPath(entryFirst);
        }
        else
        {
            // 相对 Tool/ 根（推荐，如 "demo/demo.cmd"）优先；
            // 找不到再尝试相对 Tool/<name>/（如 "demo.cmd"）。
            var cand1 = Path.GetFullPath(Path.Combine(_toolsRoot, entryFirst));
            full = File.Exists(cand1) ? cand1 : Path.GetFullPath(Path.Combine(toolDir, entryFirst));
        }

        // 安全校验：解析后的路径必须位于 Tool/<name>/ 内（防穿越到外部）
        if (!full.StartsWith(baseFull, StringComparison.OrdinalIgnoreCase))
            return (null, $"禁止访问工具目录之外的路径: {full}");

        if (!File.Exists(full))
            return (null, $"可执行文件不存在: {entry}");

        return (full, null);
    }

    /// <summary>
    /// 取工具的可执行入口：登记里写了就用登记值；没写则现场探测（不持久化）。
    /// 返回的是「相对 Tool/&lt;name&gt;/ 的路径」或登记原文（后者可能含启动参数）。
    /// </summary>
    private string? DeriveEntry(ToolEntry tool)
        => !string.IsNullOrWhiteSpace(tool.Entry) ? tool.Entry!.Trim() : DetectExecutable(tool.Name);

    private string StartService(ToolEntry tool)
    {
        // 已在运行（内存或持久化 PID 有效）则返回现状
        if (_runningServices.TryGetValue(tool.Name, out var pid) && IsProcessAlive(pid))
            return $"服务 {tool.Name} 已在运行，PID={pid}，endpoint={tool.Endpoint ?? "(未配置)"}。可用 http_get/http_post 访问。";

        var pids = LoadPids();
        if (pids.TryGetValue(tool.Name, out var savedEntry) && IsProcessAlive(savedEntry.Pid))
        {
            _runningServices[tool.Name] = savedEntry.Pid;
            return $"服务 {tool.Name} 已在运行，PID={savedEntry.Pid}，endpoint={tool.Endpoint ?? "(未配置)"}。可用 http_get/http_post 访问。";
        }

        var (entryPath, err) = ResolveEntry(tool);
        if (entryPath is null)
            return err ?? $"服务入口无效: {tool.Entry}";

        var workDir = Path.GetDirectoryName(entryPath) ?? _toolsRoot;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = entryPath,
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,   // 避免服务输出刷屏；不接则进程输出会阻塞
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            // entry 首段之后的部分为启动参数
            var entryFirst = tool.Entry!.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            var argPart = entryFirst.Length > 1 ? entryFirst[1].Trim() : "";
            if (argPart.Length > 0)
            {
                foreach (var a in SplitArgs(argPart))
                    psi.ArgumentList.Add(a);
            }

            var proc = new Process { StartInfo = psi };
            if (!proc.Start())
                return $"服务 {tool.Name} 启动失败（Start 返回 false）";

            // 弃读输出线程，避免子进程写满管道阻塞（Qdrant 等会持续打日志）
            _ = Task.Run(async () => { try { await proc.StandardOutput.ReadToEndAsync(); } catch { } });
            _ = Task.Run(async () => { try { await proc.StandardError.ReadToEndAsync(); } catch { } });

            var startedPid = proc.Id;
            _runningServices[tool.Name] = startedPid;
            pids[tool.Name] = new PidEntry { Pid = startedPid, StartedAt = DateTime.Now, Name = tool.Name, Endpoint = tool.Endpoint };
            SavePids(pids);

            return $"已启动服务 {tool.Name}，PID={startedPid}，endpoint={tool.Endpoint ?? "(尚未配置 endpoint)"}。可用 http_get/http_post 访问其 API。停止用 stop_tool。";
        }
        catch (Exception ex)
        {
            return $"服务启动失败: {ex.Message}";
        }
    }

    /// <summary>按空白与引号拆分命令参数（覆盖带空格路径的常见引号）。</summary>
    private static IEnumerable<string> SplitArgs(string s)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuote = false;
        foreach (var ch in s)
        {
            if (ch == '"')
            {
                inQuote = !inQuote;
            }
            else if (char.IsWhiteSpace(ch) && !inQuote)
            {
                if (current.Length > 0) { tokens.Add(current.ToString()); current.Clear(); }
            }
            else
            {
                current.Append(ch);
            }
        }
        if (current.Length > 0) tokens.Add(current.ToString());
        return tokens;
    }

    private static bool IsProcessAlive(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static void KillProcess(int pid)
    {
        if (pid <= 0) return;
        try
        {
            using var p = Process.GetProcessById(pid);
            if (!p.HasExited)
                p.Kill(entireProcessTree: true);
        }
        catch
        {
            // 进程不存在或已退出
        }
    }

    // ---------------------------------------------------------------
    // PID 持久化（<Tool>/.pids.json，跨启动/跨进程可停止）
    // ---------------------------------------------------------------
    private sealed class PidEntry
    {
        public string Name { get; set; } = "";
        public int Pid { get; set; }
        public string? Endpoint { get; set; }
        public DateTime StartedAt { get; set; } = DateTime.Now;
    }

    private string PidsPath => Path.Combine(_registryRoot, PidsFile);

    private Dictionary<string, PidEntry> LoadPids()
    {
        lock (_lock)
        {
            if (!File.Exists(PidsPath))
                return new Dictionary<string, PidEntry>(StringComparer.OrdinalIgnoreCase);
            try
            {
                return JsonSerializer.Deserialize<Dictionary<string, PidEntry>>(File.ReadAllText(PidsPath))
                       ?? new Dictionary<string, PidEntry>(StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                return new Dictionary<string, PidEntry>(StringComparer.OrdinalIgnoreCase);
            }
        }
    }

    private void SavePids(Dictionary<string, PidEntry> pids)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(_registryRoot);
            File.WriteAllText(PidsPath, JsonSerializer.Serialize(pids, JsonOpts));
        }
    }

    // ---------------------------------------------------------------
    // LLM 自动学习登记（AgentService 注入提取器，探测目录 → 提炼草稿 → 带默认值确认）
    // ---------------------------------------------------------------

    /// <summary>
    /// 注入 LLM 登记草稿提取器。AgentService 在构造时把它接到主对话模型（_chat）。
    /// 提取器入参：工具目录名 + 探测上下文（文档片段/文件名/--help 输出）；返回登记 JSON 草稿，失败返回 null。
    /// </summary>
    public void SetLlmExtractor(Func<string, string, CancellationToken, Task<string?>> extractor)
        => _llmExtractor = extractor;

    /// <summary>
    /// 扫描工具目录生成探测上下文：默认文档片段（README/md/txt/json/cfg/ini 各取前 ~6KB）+ 全部文件名；
    /// 若探测到可执行文件且疑似 CLI，前台跑一次 --help（短超时 ~5s、输出上限 ~3KB、失败忽略）。
    /// 纯文本拼装，供 LLM 提炼登记草稿使用。
    /// </summary>
    public async Task<string> BuildProbeContextAsync(string dirName, string? detectedExe, CancellationToken ct = default)
    {
        var dir = Path.Combine(_toolsRoot, dirName);
        if (!Directory.Exists(dir))
            return $"(目录不存在: {dirName})";

        var sb = new StringBuilder();
        sb.AppendLine($"[目录] Tool/{dirName}");

        // 顶层条目（文件 + 子目录名），帮助模型理解结构（不递归列出全部文件，避免大目录刷屏）
        var topEntries = Directory.EnumerateFileSystemEntries(dir, "*", SearchOption.TopDirectoryOnly)
            .Where(e => !Path.GetFileName(e).StartsWith('.'))
            .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var topFiles = topEntries.Where(e => !Directory.Exists(e)).Select(Path.GetFileName).Where(n => n is not null).Select(n => n!);
        var topDirs = topEntries.Where(e => Directory.Exists(e)).Select(Path.GetFileName).Where(n => n is not null).Select(n => n!);
        var filesList = topFiles.ToList();
        var dirsList = topDirs.ToList();
        if (filesList.Count > 0)
            sb.AppendLine($"[文件列表] {string.Join(", ", filesList)}");
        if (dirsList.Count > 0)
            sb.AppendLine($"[子目录] {string.Join(", ", dirsList)}");

        // 文档/配置片段（各取前 ~6KB，递归收集、相对路径标注），让 LLM 有事实依据而不凭空猜测。
        // 顶层可能没有文档（如 bin/ 与 doc/ 都在子目录里），故用 AllDirectories 递归；
        // 用 MaxDocFiles 与 MaxProbeBytes 双重上限防止大目录（如 ffmpeg/doc）撑爆。
        const int MaxDocBytes = 6 * 1024;
        var docPatterns = new[] { "README*", "*.md", "*.txt", "*.json", "*.cfg", "*.ini" };
        const int MaxProbeBytes = 48 * 1024;
        const int MaxDocFiles = 200;
        var scannedDocs = 0;
        foreach (var pattern in docPatterns)
        {
            IEnumerable<string> matches;
            try
            {
                matches = Directory.EnumerateFiles(dir, pattern, SearchOption.AllDirectories);
            }
            catch
            {
                continue; // 无权限子目录 → 跳过该模式
            }
            foreach (var file in matches.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                if (scannedDocs >= MaxDocFiles || sb.Length > MaxProbeBytes)
                    break;
                var rel = Path.GetRelativePath(dir, file);
                try
                {
                    var content = await File.ReadAllTextAsync(file, System.Text.Encoding.UTF8, ct);
                    if (content.Length > MaxDocBytes)
                        content = content[..MaxDocBytes] + "…(截断)";
                    sb.AppendLine($"[文件 {rel}]\n{content.Trim()}");
                    scannedDocs++;
                }
                catch
                {
                    // 二进制/不可读文件忽略
                }
            }
            if (scannedDocs >= MaxDocFiles || sb.Length > MaxProbeBytes)
                break;
        }

        // 疑似 CLI → 跑一次 --help（短超时、输出上限、失败忽略）
        if (!string.IsNullOrWhiteSpace(detectedExe) &&
            (detectedExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
             || detectedExe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
             || detectedExe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)
             || detectedExe.EndsWith(".sh", StringComparison.OrdinalIgnoreCase)))
        {
            var help = await TryRunHelpAsync(dirName, detectedExe, ct);
            if (!string.IsNullOrWhiteSpace(help))
                sb.AppendLine($"[--help 输出]\n{help}");
        }

        return sb.ToString();
    }

    /// <summary>前台跑一次 <see cref="detectedExe"/> --help，短超时 ~5s、输出上限 ~3KB，失败/超时返回空。</summary>
    private async Task<string?> TryRunHelpAsync(string dirName, string detectedExe, CancellationToken ct)
    {
        var dir = Path.Combine(_toolsRoot, dirName);
        var exePath = Path.Combine(dir, detectedExe);
        if (!File.Exists(exePath)) return null;

        try
        {
            var isWindows = OperatingSystem.IsWindows();
            var quote = isWindows ? "\"" : "'";
            var psi = new ProcessStartInfo
            {
                FileName = isWindows ? "cmd.exe" : "/bin/bash",
                WorkingDirectory = dir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
                Arguments = isWindows ? $"/c {quote}{exePath}{quote} --help" : $"-c {quote}{exePath}{quote} --help",
            };
            using var proc = new Process { StartInfo = psi };
            proc.Start();
            var stdout = proc.StandardOutput.ReadToEndAsync();
            var stderr = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(5000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            var text = (await stdout).Trim();
            if (text.Length == 0) text = (await stderr).Trim();
            return text.Length > 3 * 1024 ? text[..(3 * 1024)] + "…(截断)" : text;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 由探测信息 + LLM 提炼的 JSON 草稿构造 ToolEntry（纯函数，供确认阶段做默认值展示与离线测试）。
    /// detectedExe：探测到的可执行文件名（无则为 null）；llmJson：提取器返回的 JSON（可为 null/非法）。
    /// </summary>
    public static ToolEntry BuildDraft(string dirName, string? detectedExe, string? llmJson)
    {
        var draft = new ToolEntry { Name = dirName };

        // 类型约束：探测到可执行文件 → 默认 executable；否则默认 service（可由 LLM 覆盖为其它判定）
        var fallbackType = detectedExe is not null ? executable : serviceConst;

        // 尝试解析 LLM 提炼的 JSON 草稿
        string? llmType = null;
        string? llmDesc = null;
        List<string>? llmCaps = null;
        string? llmUsage = null;
        string? llmEndpoint = null;
        if (!string.IsNullOrWhiteSpace(llmJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(llmJson);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    llmType = GetProp(root, "type")?.ToLowerInvariant();
                    llmDesc = GetProp(root, "description");
                    llmCaps = root.TryGetProperty("capabilities", out var c) && c.ValueKind == JsonValueKind.Array
                        ? c.EnumerateArray().Select(x => x.GetString() ?? "").Where(s => !string.IsNullOrEmpty(s)).ToList()
                        : null;
                    llmUsage = GetProp(root, "usage");
                    llmEndpoint = GetProp(root, "endpoint");
                }
            }
            catch
            {
                // JSON 解析失败 → 全用 fallback（回退逐项 Q&A 会兜底）
            }
        }

        if (llmType is "executable" or "service")
            draft.Type = llmType;
        else
            draft.Type = fallbackType;

        // Entry：探测到可执行则固定 <dir>/<exe>（service 若有额外命令，确认阶段可手填覆盖）
        draft.Entry = detectedExe is not null ? $"{dirName}/{detectedExe}" : null;

        draft.Description = llmDesc ?? "";
        draft.Capabilities = llmCaps ?? [];
        draft.Usage = llmUsage;
        if (!string.IsNullOrWhiteSpace(llmEndpoint))
            draft.Endpoint = llmEndpoint;
        return draft;
    }

    private static string GetProp(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    // 避免魔法字符串反复写
    private const string executable = "executable";
    private const string serviceConst = "service";

    // ---------------------------------------------------------------
    // 新工具扫描与交互登记（启动流程调用，非 KernelFunction）
    // ---------------------------------------------------------------

    /// <summary>
    /// 登记漂移体检（`/doctor` 用）：两个方向都查——
    ///   ① Tool/ 下有目录但 tools.json 没登记（run_tool 会直接拒绝，非交互启动时也不会有人来补登）；
    ///   ② tools.json 有登记但目录/入口已不存在（list_tools 仍在推荐一个跑不起来的工具）。
    /// 只读、只遍历文件系统，任何异常都不抛（体检本身不能把会话搞崩）。
    /// </summary>
    public List<ToolHealthIssue> CheckHealth()
    {
        var issues = new List<ToolHealthIssue>();

        foreach (var tool in ListToolInfos())
        {
            if (!IsValidName(tool.Name))
            {
                issues.Add(new(tool.Name, ToolHealthKind.InvalidEntry, $"工具名不合法: {tool.Name}（应为小写字母/数字/-/_，长度 ≤64）"));
                continue;
            }

            var dir = Path.Combine(_toolsRoot, tool.Name);
            if (!Directory.Exists(dir))
            {
                issues.Add(new(tool.Name, ToolHealthKind.MissingDirectory,
                    $"已登记但目录不存在: {dir}（恢复目录，或用 unregister_tool 删除该条目）"));
                continue;
            }

            var (full, err) = ResolveEntry(tool);
            if (full is null)
                issues.Add(new(tool.Name, ToolHealthKind.InvalidEntry, err ?? "入口无效"));
        }

        foreach (var name in FindUnregisteredToolDirs())
            issues.Add(new(name, ToolHealthKind.Unregistered,
                $"目录存在但未登记: {Path.Combine(_toolsRoot, name)}（运行 /register-tool 补登）"));

        return issues;
    }

    /// <summary>把体检结果渲染成一行摘要（无问题时返回空串）；最多列 <paramref name="maxItems"/> 条。</summary>
    public static string FormatHealth(IReadOnlyList<ToolHealthIssue> issues, int maxItems = 5)
    {
        if (issues.Count == 0)
            return "";

        var shown = issues.Take(Math.Max(1, maxItems)).Select(i => $"{i.Name}（{i.KindText}）");
        var text = string.Join("、", shown);
        return issues.Count > maxItems ? $"{text} 等 {issues.Count} 个" : text;
    }

    /// <summary>扫描 Tool/ 子目录，返回 tools.json 中未登记的目录名（用于启动时提示登记）。</summary>
    public List<string> FindUnregisteredToolDirs()
    {
        if (!Directory.Exists(_toolsRoot))
            return [];

        var registered = new HashSet<string>(
            ListToolInfos().Select(t => t.Name),
            StringComparer.OrdinalIgnoreCase);

        var unregistered = new List<string>();
        foreach (var dir in Directory.EnumerateDirectories(_toolsRoot)
                     .OrderBy(d => d, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(dir);
            if (registered.Contains(name))
                continue;
            // 忽略隐藏/点目录（.pids.json 是文件不是目录；.config 之类跳过）
            if (name.StartsWith('.'))
                continue;
            unregistered.Add(name);
        }
        return unregistered;
    }

    /// <summary>
    /// 递归探测工具目录内第一个可执行文件（*.exe/*.cmd/*.bat/*.sh/*.ps1）。
    /// 返回相对工具根的路径（如 "bin/ffmpeg.exe" / "xyz/tool/bin/tool.exe"），供 entry 拼装。
    /// </summary>
    internal string? DetectExecutable(string dirName)
    {
        var dir = Path.Combine(_toolsRoot, dirName);
        if (!Directory.Exists(dir))
            return null;
        foreach (var ext in new[] { "*.exe", "*.cmd", "*.bat", "*.sh", "*.ps1" })
        {
            IEnumerable<string> matches;
            try
            {
                matches = Directory.EnumerateFiles(dir, ext, SearchOption.AllDirectories);
            }
            catch
            {
                // 个别子目录无权限 → 跳过该扩展名继续尝试
                continue;
            }
            var found = matches
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (found is not null)
                return Path.GetRelativePath(dir, found);
        }
        return null;
    }

    /// <summary>
    /// 自动学习 + 交互登记未登记的新工具目录，写回 tools.json。
    /// 返回登记结果文本（供启动横幅打印）。非交互环境跳过登记并提示可用 /register-tool。
    ///
    /// 登记流程（LLM 可用时）：
    ///   1. 探测目录（BuildProbeContextAsync：文档片段 + 文件名 + 可选 --help）；
    ///   2. LLM 提炼登记草稿（BuildDraft），得到默认值；
    ///   3. 带默认值逐项确认（回车即用草稿，懂的人可改），只有 LLM 探测不到的字段才空手问。
    /// LLM 提取器为 null / 提炼失败 → 回退到原有逐项 Q&amp;A（RegisterToolLegacyAsync）。
    /// </summary>
    public async Task<string> RegisterNewToolsAsync(CancellationToken ct = default)
    {
        var unregistered = FindUnregisteredToolDirs();
        if (unregistered.Count == 0)
            return "";

        if (!Prompt.IsInteractive)
        {
            var list = string.Join("、", unregistered.Select(Quote));
            return $"检测到未登记的工具目录: {list}（非交互跳过登记，可用 /register-tool 交互登记）。";
        }

        var added = new List<string>();
        foreach (var dirName in unregistered)
        {
            Console.WriteLine($"\n发现未登记的工具目录: {dirName}");
            // 竖直选项选择：↑/↓ 移动 + 回车确认，或直接按数字（默认 1=登记）；末尾附「沟通讨论」
            var registerSel = Prompt.AskChoice($"  是否登记为工具 {Quote(dirName)}？", ["登记", "跳过"], defaultIndex: 0, addDiscuss: true);
            if (registerSel.IsDiscuss)
            {
                Console.WriteLine($"  （选择沟通讨论——跳过登记 {dirName}，交由用户沟通）。");
                continue;
            }
            if (registerSel.IsCancel || registerSel.SingleIndex != 0)
            {
                Console.WriteLine($"  跳过 {dirName}。");
                continue;
            }

            var detect = DetectExecutable(dirName);

            // LLM 自动学习：探测上下文 → 提炼草稿
            ToolEntry? draft = null;
            var llmJson = (string?)null;
            if (_llmExtractor is not null)
            {
                Console.WriteLine($"> 正在自动检索并分析 {dirName} 目录...");
                try
                {
                    var probe = await BuildProbeContextAsync(dirName, detect, ct);
                    if (probe.Length > 0)
                    {
                        // 预览探测上下文（便于了解模型看到了什么）
                        Console.WriteLine($"  （探测上下文，前 300 字）\n  {probe[..Math.Min(300, probe.Length)].ReplaceLineEndings("\n  ")}");
                    }
                    llmJson = await _llmExtractor(dirName, probe, ct);
                    if (!string.IsNullOrWhiteSpace(llmJson))
                        draft = BuildDraft(dirName, detect, llmJson);
                }
                catch
                {
                    // 网关不可用等情况 → 回退 Q&A
                    draft = null;
                }
            }

            // 无法提炼草稿（无 LLM 或失败）→ 回退原有逐项 Q&A
            if (draft is null || _llmExtractor is null)
            {
                var legacyEntry = await RegisterToolLegacyAsync(dirName, detect, ct);
                if (legacyEntry is null)
                {
                    Console.WriteLine($"~ 跳过 {dirName}。");
                    continue;
                }
                SaveToolEntry(legacyEntry);
                added.Add(legacyEntry.Name);
                Console.WriteLine($"+ 已登记工具: {legacyEntry.Name}（type={legacyEntry.Type}）");
                continue;
            }

            // 类型：竖直选项选择（↑/↓ + 回车，或直接按数字）；默认 LLM 提炼的类型
            var typeDefault = draft.Type == "service" ? 1 : 0;
            var typeSel = Prompt.AskChoice("  类型（前台执行或后台服务）：", ["executable（前台执行）", "service（后台服务）"], typeDefault, addDiscuss: true);
            if (typeSel.IsCancel || typeSel.IsDiscuss)
            {
                Console.WriteLine($"  跳过 {dirName}。");
                continue;
            }
            var type = typeSel.SingleIndex == 1 ? "service" : "executable";

            var name = Prompt.AskLine($"  工具名（小写字母/数字/连字符，默认 {dirName}）: ", dirName)?.Trim() ?? dirName;
            if (!IsValidName(name))
            {
                var sanitized = new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).Take(20).ToArray());
                if (sanitized.Length == 0) sanitized = "tool";
                name = sanitized;
                Console.WriteLine($"  名称非法，已规范化为: {name}");
            }

            var desc = Prompt.AskLine($"  用途描述（一句话，模型据此判断何时使用）[默认 {draft.Description}] ",
                string.IsNullOrWhiteSpace(draft.Description) ? "" : draft.Description)?.Trim() ?? draft.Description;

            var capsDefault = draft.Capabilities.Any() ? string.Join(",", draft.Capabilities) : "";
            var capsRaw = Prompt.AskLine($"  能力（逗号分隔，如 视频转码,音频提取）[默认 {capsDefault}] ", capsDefault)?.Trim() ?? capsDefault;
            var capabilities = capsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

            var usageDefault = draft.Usage ?? "";
            var usage = Prompt.AskLine($"  使用示例（可执行工具的命令示例）[默认 {usageDefault}] ", usageDefault)?.Trim() ?? usageDefault;

            string? endpoint = null;
            if (type == "service")
            {
                var endpointDefault = draft.Endpoint ?? "";
                var endpointLine = Prompt.AskLine($"  服务端点（HTTP 基址，如 http://127.0.0.1:6333）[默认 {endpointDefault}] ", endpointDefault)?.Trim();
                if (!string.IsNullOrWhiteSpace(endpointLine))
                    endpoint = endpointLine;
            }

            var entry = detect is not null ? $"{dirName}/{detect}" : null;
            if (type == "service" && entry is null)
            {
                // 无探测到可执行文件时，可手动填写启动命令
                var manualEntry = Prompt.AskLine("  启动命令（可执行文件路径或含参数命令）: ", "")?.Trim();
                if (!string.IsNullOrWhiteSpace(manualEntry))
                    entry = manualEntry.StartsWith(dirName + "/", StringComparison.OrdinalIgnoreCase)
                        ? manualEntry
                        : $"{dirName}/{manualEntry}";
            }

            SaveToolEntry(new ToolEntry
            {
                Name = name,
                Type = type,
                Entry = entry,
                Endpoint = endpoint,
                Description = desc,
                Capabilities = capabilities,
                Usage = usage,
                AddedAt = DateTime.Now,
            });
            added.Add(name);
            Console.WriteLine($"+ 已登记工具: {name}（type={type}）");
        }

        if (added.Count == 0)
            return "（未登记任何工具）";
        return "已登记工具: " + string.Join("、", added.Select(Quote));
    }

    /// <summary>把登记条目写回 tools.json（相同名称先移除再追加）。</summary>
    private void SaveToolEntry(ToolEntry entry)
    {
        var manifest = LoadManifest();
        manifest.Tools.RemoveAll(t => string.Equals(t.Name, entry.Name, StringComparison.OrdinalIgnoreCase));
        manifest.Tools.Add(entry);
        SaveManifest(manifest);
    }

    /// <summary>
    /// 原有逐项 Q&amp;A 登记流程（LLM 不可用时兜底）。返回登记条目；用户选择跳过返回 null。
    /// </summary>
    private async Task<ToolEntry?> RegisterToolLegacyAsync(string dirName, string? detect, CancellationToken ct)
    {
        var type = string.Empty;
        if (detect is not null)
        {
            var sel = Prompt.AskChoice("  类型（前台执行或后台服务）：", ["executable（前台执行）", "service（后台服务）"], defaultIndex: 0, addDiscuss: true);
            if (sel.IsCancel || sel.IsDiscuss) return null;
            type = sel.SingleIndex == 1 ? "service" : "executable";
        }
        else
        {
            var sel = Prompt.AskChoice("  类型（未探测到可执行文件，默认后台服务）：", ["executable（前台执行）", "service（后台服务）"], defaultIndex: 1, addDiscuss: true);
            if (sel.IsCancel || sel.IsDiscuss) return null;
            type = sel.SingleIndex == 1 ? "service" : "executable";
        }

        var name = Prompt.AskLine($"  工具名（小写字母/数字/连字符，默认 {dirName}）: ", dirName)?.Trim() ?? dirName;
        if (!IsValidName(name))
        {
            var sanitized = new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).Take(20).ToArray());
            if (sanitized.Length == 0) sanitized = "tool";
            name = sanitized;
            Console.WriteLine($"  名称非法，已规范化为: {name}");
        }

        var desc = Prompt.AskLine("  用途描述（一句话，模型据此判断何时使用）: ", "")?.Trim() ?? "";
        var capsRaw = Prompt.AskLine("  能力（逗号分隔，如 视频转码,音频提取）: ", "")?.Trim() ?? "";
        var capabilities = capsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
        var usage = Prompt.AskLine("  使用示例（可执行工具的命令示例）: ", "")?.Trim() ?? "";

        string? endpoint = null;
        if (type == "service")
        {
            var endpointDefault = Prompt.AskLine("  服务端点（HTTP 基址，如 http://127.0.0.1:6333）: ", "")?.Trim();
            if (!string.IsNullOrWhiteSpace(endpointDefault))
                endpoint = endpointDefault;
        }

        var entry = detect is not null ? $"{dirName}/{detect}" : null;
        if (type == "service" && entry is null)
        {
            var manualEntry = Prompt.AskLine("  启动命令（可执行文件路径或含参数命令）: ", "")?.Trim();
            if (!string.IsNullOrWhiteSpace(manualEntry))
                entry = manualEntry.StartsWith(dirName + "/", StringComparison.OrdinalIgnoreCase)
                    ? manualEntry
                    : $"{dirName}/{manualEntry}";
        }

        return new ToolEntry
        {
            Name = name,
            Type = type,
            Entry = entry,
            Endpoint = endpoint,
            Description = desc,
            Capabilities = capabilities,
            Usage = usage,
            AddedAt = DateTime.Now,
        };
    }
}