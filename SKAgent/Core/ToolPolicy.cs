using System.Text.RegularExpressions;

namespace SKAgent.Core;

/// <summary>
/// 工具执行策略（对标 Claude Code 的权限模式 / allowed-tools / disallowed-tools）。
///
/// 三道闸门，优先级从高到低：
///   1. <see cref="DeniedTools"/>：黑名单，命中即拦截（永远优先）；
///   2. <see cref="ReadOnlyMode"/> / <see cref="PlanMode"/>：只读/计划模式，拦截所有会改文件/改系统状态/起进程的工具；
///   3. <see cref="AllowedTools"/>：白名单，非空时只有清单里的工具可执行。
///
/// 纯逻辑（无 Console 依赖），主 Agent 与子代理共用同一实例，保证子代理不能绕过主代理的限制。
/// E2ETest 直接验证本类。
///
/// **参数级规则**：条目可写成 <c>工具(模式)</c>，对工具的「主体参数」做二次闸门（对标 Claude Code 的
/// <c>Bash(git commit:*)</c>）：<c>run_command</c> 取 <c>command</c>、<c>run_tool</c> 取 <c>name + args</c>、
/// 其余带 <c>path</c> 的工具取 <c>path</c>。模式语法：<c>*</c> 任意、<c>前缀:*</c> 前缀匹配、
/// 其余按 <c>*</c>/<c>?</c> 通配全串匹配（大小写不敏感）。<c>DeniedTools</c> 里的模式规则只拦截命中的命令
/// （不会把整个工具禁掉）；<c>AllowedTools</c> 非空时仍是白名单，模式规则表示「该工具只有命中模式的调用放行」。
/// </summary>
public sealed class ToolPolicy
{
    /// <summary>只读模式下禁止的工具（会写入文件、改系统状态、起进程或访问网络写数据）。</summary>
    public static readonly IReadOnlyList<string> ReadOnlyBlocked = new[]
    {
        // 文件写入（replace_in_files 会批量写盘，dryRun 预览也算，避免只读模式误落盘）
        "write_file", "append_file", "edit_file", "delete_file", "copy_file", "replace_in_files",
        // Jupyter 笔记本写入（notebook_read 只读，不在此列）
        "notebook_edit", "notebook_insert", "notebook_delete",
        // 任意命令 / 外部工具 / 网络写
        "run_command", "run_tool", "stop_tool", "stop_command", "http_post",
        // 构建 / 测试 / 静态检查都会起子进程（run_lint 虽不改文件，也只读模式仍不放行）
        "run_build", "run_tests", "run_lint",
        // 技能与工具登记（都会落盘修改）
        "create_skill", "edit_skill", "delete_skill", "generate_skill_from_project",
        "unregister_tool", "note_tool_usage", "note_knowledge",
        // MCP 增删
        "mcp_add", "mcp_remove",
    };

    private readonly HashSet<string> _allowed;
    private readonly HashSet<string> _denied;
    private readonly HashSet<string> _readOnlyBlocked;

    // 原始条目（含 `工具(模式)` 写法）用于展示；参数规则单独编译成正则。
    private readonly List<string> _allowedEntries = [];
    private readonly List<string> _deniedEntries = [];
    private readonly List<ArgumentRule> _allowedArgs = [];
    private readonly List<ArgumentRule> _deniedArgs = [];

    /// <summary>一条参数级规则：工具名 + 可读原文 + 已编译的匹配器。</summary>
    private sealed record ArgumentRule(string Tool, string Raw, Regex Matcher);

    public bool ReadOnlyMode { get; }

    /// <summary>
    /// 计划模式（`/plan` 切换，会话级）：只允许读、检索、Git 只读查询，
    /// 拦截与 <see cref="ReadOnlyMode"/> 相同的一批写类工具，让模型只产出一份方案等待确认。
    /// 与配置项无关，可在会话内随时开关；主 Agent 与子代理共用同一实例，子代理无法绕过。
    /// </summary>
    public bool PlanMode { get; set; }

    /// <summary>
    /// 本轮只读（用户在 <c>show_intent</c> 的确认候选里选了「先只做只读侦察」）。
    ///
    /// 为什么必须由程序执行：那个候选此前只给模型回一句「不要修改任何文件」，程序侧什么都不管——
    /// 而 <c>ReadOnlyTask</c> 的只读判定看的是**用户原始消息**，用户选了这一项并不会让本轮变成只读轮，
    /// 于是侦察预算的 16 / 24 步闸门照常生效，会反过来催模型「该落盘了」，把用户刚要求的只读推翻。
    ///
    /// 与 <see cref="ReadOnlyMode"/>（配置里的会话级只读）刻意分开：这一条只管**当轮**，
    /// 轮首由主循环 <see cref="ResetTurnReadOnly"/> 复位，用户下一句说要改就能改。
    /// 与 <see cref="BypassPermissions"/> 的关系是唯一一处例外：/bypass 放行其它所有闸门，
    /// 但本轮只读是**用户在这一次确认里点的**，属于指令本身而不是权限策略——它照样生效。
    /// </summary>
    public bool TurnReadOnly { get; private set; }

    /// <summary>进入「本轮只读」（<c>show_intent</c> 选「只读侦察」时由插件置位）。</summary>
    public void EnterTurnReadOnly() => TurnReadOnly = true;

    /// <summary>轮首复位「本轮只读」：用户下一句可能已经改成「可以改了」。</summary>
    public void ResetTurnReadOnly() => TurnReadOnly = false;

    /// <summary>
    /// 跳过权限检查（`/bypass` 切换，会话级；启动参数 `--dangerously-skip-permissions` 同样是这个开关）。
    /// 开启后工具级与参数级闸门**全部放行**，且白/黑名单、只读模式、计划模式一并失效——
    /// 用配置基线 + `permissions.json` 增量算出来的规则也不例外。
    /// 仍然生效的是另外两道**独立**闸门：命令护栏（CommandGuard）与工具钩子（preToolUse），
    /// 它们不在本策略的管辖范围内。
    /// 项目目录边界（FileSystemPlugin 的 <c>PathAccess</c>）**随本开关放行**——
    /// 由 `/bypass` 与 <see cref="CliOptions.Apply"/> 一起切到 <c>auto</c>，否则改项目外文件仍会弹窗。
    /// </summary>
    public bool BypassPermissions { get; set; }

    public IReadOnlyCollection<string> AllowedTools => _allowedEntries;
    public IReadOnlyCollection<string> DeniedTools => _deniedEntries;

    public ToolPolicy(IEnumerable<string>? allowedTools = null, IEnumerable<string>? deniedTools = null, bool readOnlyMode = false)
    {
        _allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _readOnlyBlocked = ToSet(ReadOnlyBlocked);
        ReadOnlyMode = readOnlyMode;
        ResetRules(allowedTools, deniedTools);
    }

    /// <summary>不限制任何工具（默认）。</summary>
    public static ToolPolicy Unrestricted { get; } = new();

    /// <summary>
    /// 是否还有**生效中**的限制。跳过权限检查时恒为 false，因此
    /// <c>BuildToolChoiceBehavior</c> 会走「默认 Auto（全部工具）」而非逐个过滤。
    /// </summary>
    /// <see cref="TurnReadOnly"/> 在 /bypass 下仍要算「有限制」：否则工具表会照常带上全部写类工具，
    /// 模型照着编出来的调用会逐条被 <see cref="IsAllowed"/> 拦掉，白烧一轮上下文。
    public bool IsRestricted => TurnReadOnly
        || (!BypassPermissions && (ReadOnlyMode || PlanMode || _allowed.Count > 0
            || _denied.Count > 0 || _allowedArgs.Count > 0 || _deniedArgs.Count > 0));

    /// <summary>
    /// 写类工具这一轮根本跑不起来：用户选了本轮只读侦察、配置了只读模式、或处于 /plan。
    ///
    /// 「该落盘了」「先验证再改」这些闸门全都以「读是为了写」为前提，前提不成立时它们只会
    /// 把模型逼进死路：侦察硬阈值要开一轮**只写**、验证硬阈值要开一轮**只验证**，
    /// 而这两类工具恰好都被拦着——拼出来的是一张空表，白烧一次请求，计数还不清零。
    /// 此前只认 <see cref="TurnReadOnly"/>，配置级只读与 /plan 漏在外面，属于同一类缺陷。
    /// （允许清单把这类工具排干净的情形另由调用方按「收紧后还剩几个工具」判定。）
    /// </summary>
    public bool WritesBlocked => TurnReadOnly
        || (!BypassPermissions && (ReadOnlyMode || PlanMode));

    /// <summary>
    /// 判断工具是否允许执行；不允许时 <paramref name="denial"/> 给出原因（会作为工具结果回给模型，让它调整方案）。
    /// 名字大小写不敏感；插件前缀（<c>Plugin.fn</c>）会被去掉后匹配。
    /// </summary>
    public bool IsAllowed(string? functionName, out string denial)
    {
        // 本轮只读（show_intent 的「只读侦察」）：/bypass 也拦。用户点的是这一轮的做法，
        // 不是权限策略的一个例外——放行等于让那一项重新变成一句空话。
        if (TurnReadOnly && _readOnlyBlocked.Contains(Normalize(functionName)))
        {
            denial = $"本轮已按你的选择进入只读侦察，禁止调用会修改文件/系统状态的工具 {functionName}，已拦截。"
                + "请只用只读工具（read_file / grep / glob / git_status 等）把结论写出来；确实需要动文件时，"
                + "先说明要改什么，等用户下一句确认后再改。";
            return false;
        }

        // 跳过权限检查（/bypass）：其余工具级闸门直接放行
        if (BypassPermissions)
        {
            denial = "";
            return true;
        }

        var name = Normalize(functionName);
        if (name.Length == 0)
        {
            denial = "工具名为空，已拦截。";
            return false;
        }

        if (_denied.Contains(name))
        {
            denial = $"工具 {name} 在禁用清单（DeniedTools）内，已拦截。请改用其它允许的方式完成任务。";
            return false;
        }

        if (PlanMode && _readOnlyBlocked.Contains(name))
        {
            denial = $"当前为计划模式（/plan），只允许读操作，禁止调用会修改文件/系统状态的工具 {name}，已拦截。"
                + "请只使用只读工具（read_file / grep / glob / git_status 等）完成调研，把方案写进回复里，等用户关闭计划模式后再执行。";
            return false;
        }

        if (ReadOnlyMode && _readOnlyBlocked.Contains(name))
        {
            denial = $"当前为只读模式（ReadOnlyMode），禁止调用会修改文件/系统状态的工具 {name}，已拦截。请只使用只读工具（read_file / grep / glob / git_status 等）。";
            return false;
        }

        if (_allowed.Count > 0 && !_allowed.Contains(name))
        {
            denial = $"工具 {name} 不在允许清单（AllowedTools）内，已拦截。当前允许的工具：{string.Join(", ", _allowed)}。";
            return false;
        }

        denial = "";
        return true;
    }

    /// <summary>
    /// 在工具级闸门之后追加**参数级**闸门（`DeniedTools` 的模式规则最高优先）。
    /// 参数无法判定（subject 为空）时只按工具级规则放行。
    /// </summary>
    public bool IsAllowed(string? functionName, string? subject, out string denial)
    {
        if (BypassPermissions)
        {
            denial = "";
            return true;
        }

        if (!IsAllowed(functionName, out denial)) return false;
        var name = Normalize(functionName);
        if (string.IsNullOrWhiteSpace(subject)) return true;

        var denied = _deniedArgs.FirstOrDefault(r =>
            r.Tool.Equals(name, StringComparison.OrdinalIgnoreCase) && r.Matcher.IsMatch(subject));
        if (denied is not null)
        {
            denial = $"调用参数命中禁用规则 {denied.Raw}，已拦截：{Truncate(subject)}";
            return false;
        }

        var allows = _allowedArgs.Where(r => r.Tool.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (allows.Count > 0 && !allows.Any(r => r.Matcher.IsMatch(subject)))
        {
            denial = $"工具 {name} 只允许匹配 [{string.Join("、", allows.Select(r => r.Raw))}] 的调用，本次已拦截：{Truncate(subject)}";
            return false;
        }

        denial = "";
        return true;
    }

    /// <summary>按工具调用参数做参数级判定（主 Agent 与子代理共用）。</summary>
    public bool IsAllowed(string? functionName, IEnumerable<KeyValuePair<string, object?>>? arguments, out string denial)
        => IsAllowed(functionName, ExtractSubject(functionName, arguments), out denial);

    /// <summary>
    /// 取工具的「主体参数」用于参数级规则匹配：<c>run_command</c> → <c>command</c>；
    /// <c>run_tool</c> → <c>name + args</c>；<c>copy_file</c> → <c>destination</c>；
    /// 其它工具 → <c>path</c>；都没有时退化为唯一的字符串参数。
    /// 纯函数，供测试。
    /// </summary>
    public static string ExtractSubject(string? functionName, IEnumerable<KeyValuePair<string, object?>>? arguments)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in arguments ?? [])
            if (!string.IsNullOrWhiteSpace(key))
                dict[key] = value?.ToString() ?? "";

        var name = Normalize(functionName);
        string Get(string key) => dict.TryGetValue(key, out var v) ? v.Trim() : "";

        if (name.Equals("run_command", StringComparison.OrdinalIgnoreCase))
            return Get("command");
        if (name.Equals("run_tool", StringComparison.OrdinalIgnoreCase))
            return $"{Get("name")} {Get("args")}".Trim();
        // copy_file 的写入目标是 destination（source 只是读取来源），参数级规则应匹配目标
        if (name.Equals("copy_file", StringComparison.OrdinalIgnoreCase))
            return Get("destination");
        if (dict.ContainsKey("path"))
            return Get("path");

        var strings = dict.Values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().ToList();
        return strings.Count == 1 ? strings[0].Trim() : "";
    }

    /// <summary>只保留前 120 字符，避免把长命令整条写进拒绝原因。</summary>
    private static string Truncate(string text)
        => text.Length <= 120 ? text : text[..120] + "…";

    /// <summary>
    /// 就地替换允许/禁用清单（`/permissions` 改动后重算：配置基线 + 持久化增量）。
    /// 必须就地改而不是换实例——子代理持有的是同一个 <see cref="ToolPolicy"/> 引用。
    /// 只读模式与计划模式不受影响。
    /// </summary>
    public void ResetRules(IEnumerable<string>? allowedTools, IEnumerable<string>? deniedTools)
    {
        _allowed.Clear();
        _denied.Clear();
        _allowedEntries.Clear();
        _deniedEntries.Clear();
        _allowedArgs.Clear();
        _deniedArgs.Clear();

        LoadEntries(allowedTools, isDeny: false);
        LoadEntries(deniedTools, isDeny: true);
    }

    /// <summary>
    /// 解析一组条目：普通工具名进名单；<c>工具(模式)</c> 额外生成参数规则。
    /// **禁用**的模式规则不进 `_denied`——否则会把整个工具禁掉，而它本意只拦命中的命令。
    /// </summary>
    private void LoadEntries(IEnumerable<string>? items, bool isDeny)
    {
        foreach (var raw in items ?? [])
        {
            var entry = NormalizeRule(raw);
            if (entry.Length == 0) continue;

            var tool = RuleTool(entry);
            if (tool.Length == 0) continue;

            var entries = isDeny ? _deniedEntries : _allowedEntries;
            if (!entries.Any(e => e.Equals(entry, StringComparison.OrdinalIgnoreCase)))
                entries.Add(entry);

            var pattern = RulePattern(entry);
            if (isDeny && pattern is not null)
            {
                _deniedArgs.Add(new ArgumentRule(tool, entry, CompilePattern(pattern)));
                continue;
            }

            if (isDeny) _denied.Add(tool);
            else _allowed.Add(tool);

            if (pattern is not null && !isDeny)
                _allowedArgs.Add(new ArgumentRule(tool, entry, CompilePattern(pattern)));
        }
    }

    /// <summary>策略摘要（/status 展示用）；无限制时返回「不限制」。</summary>
    public string Describe()
    {
        if (BypassPermissions)
            return TurnReadOnly
                ? "跳过权限检查（/bypass on）+ 本轮只读侦察：除写类工具外的闸门全部放行；命令护栏与工具钩子仍然生效"
                : "跳过权限检查（/bypass on）：白/黑名单、只读、计划模式、项目外目录授权全部放行；命令护栏与工具钩子仍然生效";
        if (!IsRestricted) return "不限制（全部工具可用）";
        var parts = new List<string>();
        if (TurnReadOnly) parts.Add("本轮只读（用户选了只读侦察）");
        if (PlanMode) parts.Add("计划模式（只读）");
        if (ReadOnlyMode) parts.Add("只读模式");
        if (_allowedEntries.Count > 0) parts.Add($"允许清单 [{string.Join(", ", _allowedEntries.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}]");
        if (_deniedEntries.Count > 0) parts.Add($"禁用清单 [{string.Join(", ", _deniedEntries.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))}]");
        return string.Join("；", parts);
    }

    /// <summary>工具名归一化：去空白、去插件前缀（`Plugin.fn` → `fn`）。internal 供权限存储共用。</summary>
    internal static string Normalize(string? functionName)
    {
        var name = (functionName ?? "").Trim();
        var dot = name.LastIndexOf('.');
        return dot >= 0 ? name[(dot + 1)..] : name;
    }

    /// <summary>
    /// 规则条目归一化：只去掉**第一个 `(` 之前**的插件前缀，保留 <c>(模式)</c> 原文。
    /// 不能用 <see cref="Normalize"/>——模式里可能含点（如 <c>write_file(**/*.env)</c>），
    /// 按最后一个点截断会把规则截成 `env)`。
    /// </summary>
    internal static string NormalizeRule(string? entry)
    {
        var text = (entry ?? "").Trim();
        if (text.Length == 0) return "";

        var open = text.IndexOf('(');
        var head = open < 0 ? text : text[..open];
        var tail = open < 0 ? "" : text[open..];
        var dot = head.LastIndexOf('.');
        if (dot >= 0) head = head[(dot + 1)..];
        head = head.Trim();
        return head.Length == 0 ? "" : head + tail;
    }

    /// <summary>规则条目里的工具名（`run_command(git commit:*)` → `run_command`）。</summary>
    internal static string RuleTool(string? entry)
    {
        var rule = NormalizeRule(entry);
        if (rule.Length == 0) return "";
        var open = rule.IndexOf('(');
        return open < 0 ? rule : rule[..open].Trim();
    }

    /// <summary>规则条目里的参数模式；普通工具名返回 null。</summary>
    internal static string? RulePattern(string? entry)
    {
        var rule = NormalizeRule(entry);
        if (rule.Length == 0 || !rule.EndsWith(')')) return null;
        var open = rule.IndexOf('(');
        if (open <= 0) return null;
        var inner = rule[(open + 1)..^1].Trim();
        return inner.Length == 0 ? "*" : inner;
    }

    /// <summary>
    /// 把参数模式编译成正则：<c>*</c> → 全部；<c>前缀:*</c>（Claude Code 写法）→ 前缀匹配；
    /// 其余按 <c>*</c>/<c>?</c> 通配全串匹配；大小写不敏感，2 秒匹配超时。
    /// </summary>
    internal static Regex CompilePattern(string pattern)
    {
        var body = pattern.Trim();
        if (body is "" or "*")
            return new Regex("^.*$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));

        if (body.EndsWith(":*", StringComparison.Ordinal))
        {
            var prefix = body[..^2].TrimEnd();
            return new Regex("^" + Regex.Escape(prefix), RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
        }

        var escaped = Regex.Escape(body).Replace("\\*", ".*").Replace("\\?", ".");
        return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(2));
    }

    private static HashSet<string> ToSet(IEnumerable<string>? items)
        => new((items ?? Enumerable.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim()),
            StringComparer.OrdinalIgnoreCase);
}
