using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 工具调用名容错：模型偶尔把「插件名」写错（实测一处会话里出现
/// <c>CommandPlugin.read_file</c>、<c>CommandPlugin.grep</c>、<c>CommandPlugin.edit_file</c>、
/// <c>FileSystemPlugin.run_command</c>），而函数本身存在、只是挂在别的插件下。
/// 工具表不会自己回退，直接抛
/// «The plugin collection does not contain a plugin and/or function with the specified names.»
/// ——这次调用白丢，模型得再跑一轮重发，白烧一步与一段上下文。
///
/// 这里按「函数名在全部插件里唯一 → 挂到正确插件」回退；**同名函数多于一个时不猜**，
/// 返回歧义说明让模型用「插件名.函数名」指定；一个都没有则返回可读的「工具不存在」。
///
/// 纯函数、无 IO、永不抛异常，供执行循环与离线 E2E 共用。
/// </summary>
internal static class ToolNameResolver
{
    internal enum Kind
    {
        /// <summary>原名可用（含「只给了函数名、全局唯一」的情形）。</summary>
        Unchanged,
        /// <summary>插件名写错了，已按唯一同名函数改挂到正确的插件。</summary>
        Repaired,
        /// <summary>同名函数存在于多个插件，无法确定要哪一个。</summary>
        Ambiguous,
        /// <summary>全部插件里都没有这个函数。</summary>
        Missing,
    }

    /// <param name="Plugin">解析后的插件名；<see cref="Kind.Unchanged"/> 且原本没给插件名时为 null。</param>
    /// <param name="Function">解析后的函数名（清单里的规范写法；解析不出时为原文）。</param>
    /// <param name="Candidates">歧义时的候选（<c>Plugin.Function</c>，已排序）。</param>
    internal readonly record struct Resolution(
        Kind Kind,
        string? Plugin,
        string Function,
        IReadOnlyList<string> Candidates)
    {
        public bool CanInvoke => Kind is Kind.Unchanged or Kind.Repaired;
    }

    /// <summary>
    /// 解析一次工具调用。<paramref name="catalog"/> 是「当前可调用的 插件/函数」清单
    /// （生产环境来自 <c>ToolRegistry.Plugins</c>）。
    /// </summary>
    public static Resolution Resolve(
        string? pluginName,
        string? functionName,
        IEnumerable<(string Plugin, string Function)> catalog)
    {
        var list = catalog as IReadOnlyList<(string Plugin, string Function)> ?? catalog.ToList();

        var plugin = pluginName?.Trim();
        var function = functionName?.Trim();

        // ① 模型偶尔把「插件.函数」整个塞进函数名（PluginName 为空或另有其值）
        if (!string.IsNullOrEmpty(function))
        {
            var dot = function.LastIndexOf('.');
            if (dot > 0 && dot < function.Length - 1)
            {
                if (string.IsNullOrEmpty(plugin)) plugin = function[..dot];
                function = function[(dot + 1)..];
            }
        }

        if (string.IsNullOrEmpty(function))
            return new(Kind.Missing, plugin, "", []);

        // ② 原名命中（大小写不敏感）→ 用清单里的规范写法，避免大小写差异再踩一次
        if (!string.IsNullOrEmpty(plugin))
        {
            foreach (var (p, f) in list)
                if (p.Equals(plugin, StringComparison.OrdinalIgnoreCase) &&
                    f.Equals(function, StringComparison.OrdinalIgnoreCase))
                    return new(Kind.Unchanged, p, f, []);
        }

        // ③ 按函数名跨插件找
        var hits = list
            .Where(x => x.Function.Equals(function, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (hits.Count == 1)
        {
            var (p, f) = hits[0];
            // 没给插件名时工具表本就能按函数名全局解析，不必改写插件
            return string.IsNullOrEmpty(plugin)
                ? new(Kind.Unchanged, null, f, [])
                : new(Kind.Repaired, p, f, []);
        }

        if (hits.Count > 1)
            return new(
                Kind.Ambiguous, plugin, function,
                hits.Select(h => $"{h.Plugin}.{h.Function}")
                    .OrderBy(s => s, StringComparer.Ordinal)
                    .ToList());

        // ④ 别名：本机工具表里没有这个名字，但它是另一个 Agent 产品的常见工具名
        // （实测模型偶尔直接发 Task / Bash / Read / Write / Edit）。只在**原名完全找不到**时生效，
        // 且只映射到当前工具表里真实存在的函数；映射成功按 Repaired 处理，终端会打印一次纠正提示。
        var alias = Aliases.FirstOrDefault(a => a.Alias.Equals(function, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrEmpty(alias.Alias))
        {
            var aliasHits = list
                .Where(x => x.Function.Equals(alias.Target, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (aliasHits.Count == 1)
            {
                var (p, f) = aliasHits[0];
                return new(Kind.Repaired, p, f, []);
            }
            if (aliasHits.Count > 1)
                return new(
                    Kind.Ambiguous, plugin, function,
                    aliasHits.Select(h => $"{h.Plugin}.{h.Function}")
                        .OrderBy(s => s, StringComparer.Ordinal)
                        .ToList());
        }

        return new(Kind.Missing, plugin, function, []);
    }

    /// <summary>
    /// 跨产品工具名别名表（大小写不敏感，只按函数名比对）：模型偶尔沿用别的 Agent 产品的工具名，
    /// 本机没有同名工具时映射到等价函数。**只在原名查找落空后才会查这张表**，
    /// 且目标必须真实存在于当前清单（未注册的工具——如 MCP 没配时——仍然报「工具不存在」）。
    /// </summary>
    internal static readonly (string Alias, string Target)[] Aliases =
    [
        ("Task", "invoke_subagent"),
        ("Bash", "run_command"),
        ("Read", "read_file"),
        ("Write", "write_file"),
        ("Edit", "edit_file"),
    ];

    /// <summary>
    /// 把「解析不了」的结果变成一句给模型看的话。可执行、不含糊：
    /// 歧义给出候选，不存在给出可用工具清单，并提示「插件名记不清时直接写函数名」。
    /// </summary>
    /// <param name="resolution">非 <see cref="Kind.Unchanged"/>/<see cref="Kind.Repaired"/> 的结果。</param>
    /// <param name="availableFunctions">当前可用函数名（去重后排序），用于「工具不存在」时的提示。</param>
    public static string Describe(
        Resolution resolution,
        IEnumerable<string>? availableFunctions = null)
    {
        var full = string.IsNullOrEmpty(resolution.Plugin)
            ? resolution.Function
            : $"{resolution.Plugin}.{resolution.Function}";

        if (resolution.Kind == Kind.Ambiguous)
            return $"工具名有歧义: {resolution.Function} 同时存在于 {string.Join("、", resolution.Candidates)}；"
                 + "请写成「插件名.函数名」指定其中一个。";

        // 「工具不存在」时**不能**把全部函数名倒出来——系统里几十个工具，
        // 每错一次就灌一屏进上下文，比这次失败本身更贵。只给相近的几个。
        var names = (availableFunctions ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

        var related = names
            .Where(n => n.Contains(resolution.Function, StringComparison.OrdinalIgnoreCase) ||
                        resolution.Function.Contains(n, StringComparison.OrdinalIgnoreCase))
            .Take(8)
            .ToList();

        var listed = related.Count > 0
            ? $"相近的工具: {string.Join("、", related)}。"
            : names.Count > 0
                ? $"本轮共有 {names.Count} 个可用工具，请只调用工具清单里列出的那些。"
                : "";

        return $"工具不存在: {full}。{listed}（插件名记不清时直接写函数名即可）";
    }

    /// <summary>
    /// 从 ToolRegistry 的插件集合取「插件/函数」清单。**每轮重建**——MCP 服务器可在会话中热增删，
    /// 缓存一份会让新注册的工具被误判为「不存在」。
    /// </summary>
    public static IReadOnlyList<(string Plugin, string Function)> Catalog(ToolRegistry kernel)
    {
        var list = new List<(string, string)>();
        foreach (var plugin in kernel.Plugins)
            foreach (var meta in plugin)
                list.Add((plugin.Name, meta.Name));
        return list;
    }

    /// <summary>清单里的函数名（去重、排序），用于「工具不存在」时给模型一份可用清单。</summary>
    public static IReadOnlyList<string> FunctionNames(
        IEnumerable<(string Plugin, string Function)> catalog)
        => catalog
            .Select(x => x.Function)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// 取「写进会话文件」用的插件名。会话里的工具账本是续聊、导出、统计与
    /// <c>RebuildChatHistory</c> 的依据，只留一个裸函数名就还原不出它属于哪个插件
    /// （实测续聊后模型看到 <c>- 调用 read_file</c>，不知道是文件工具还是别家的同名函数）。
    ///
    /// 优先用调用上**已解析**的插件名；模型只给了函数名（工具表本就能按函数名全局解析，
    /// 所以 <see cref="Resolution.Plugin"/> 为 null）时按清单反查唯一归属；仍查不到返回空串。
    /// </summary>
    public static string PersistedPluginName(
        string? pluginName,
        string? functionName,
        IEnumerable<(string Plugin, string Function)> catalog)
    {
        var plugin = pluginName?.Trim();
        if (!string.IsNullOrEmpty(plugin)) return plugin;

        var function = functionName?.Trim();
        if (string.IsNullOrEmpty(function)) return "";

        // 未经 Resolve 的调用，函数名里可能仍带着「插件.函数」
        var dot = function.LastIndexOf('.');
        if (dot > 0 && dot < function.Length - 1)
            return function[..dot];

        var hits = new List<string>();
        foreach (var (p, f) in catalog)
            if (f.Equals(function, StringComparison.OrdinalIgnoreCase) &&
                !hits.Contains(p, StringComparer.OrdinalIgnoreCase))
                hits.Add(p);

        // 同名函数挂在多个插件时无从判断，宁可留空也不写一个可能错的
        return hits.Count == 1 ? hits[0] : "";
    }

    /// <summary>
    /// 会话文件里一次工具调用的身份：<c>tool_call</c> 与配对的 <c>tool_result</c> 两行**必须一致**。
    ///
    /// 此前两条路径各算各的——<c>tool_call</c> 走 <see cref="PersistedPluginName"/>（能按清单反查），
    /// <c>tool_result</c> 直接写 <c>call.PluginName ?? ""</c>。而 <see cref="Apply"/> 在「模型只给
    /// 函数名、全局唯一」时**故意**把 <c>PluginName</c> 留成 null，于是同一调用的两行一个
    /// 有插件名、一个是空串（实测会话 20261125-095500 第 755/767 行，全机 3 个会话共 92 处）。
    /// 下游都有降级（导出/统计只看函数名），所以不影响正确性，但账本字段自相矛盾。
    ///
    /// 统一在这里算一次，两边共用：插件名按清单反查，函数名取调用上的规范写法。
    /// </summary>
    public static (string Plugin, string Function) PersistedIdentity(
        FunctionCallContent call,
        IEnumerable<(string Plugin, string Function)> catalog)
        => (PersistedPluginName(call.PluginName, call.FunctionName, catalog), call.FunctionName ?? "");

    /// <summary>
    /// 把解析结果落回调用对象。<see cref="FunctionCallContent.PluginName"/> /
    /// <see cref="FunctionCallContent.FunctionName"/> 是只读属性，改挂插件只能新建一个
    /// ——必须带上 <paramref name="call"/> 的 <see cref="FunctionCallContent.Id"/> 与
    /// <see cref="FunctionCallContent.Arguments"/>，否则工具结果无法按 CallId 配对。
    /// <see cref="Kind.Ambiguous"/> / <see cref="Kind.Missing"/> 原样返回（由调用方给错误文案）。
    /// </summary>
    public static FunctionCallContent Apply(FunctionCallContent call, Resolution resolution)
    {
        if (!resolution.CanInvoke) return call;

        var plugin = resolution.Plugin ?? call.PluginName;
        var function = string.IsNullOrEmpty(resolution.Function) ? call.FunctionName : resolution.Function;

        if (string.Equals(plugin, call.PluginName, StringComparison.Ordinal) &&
            string.Equals(function, call.FunctionName, StringComparison.Ordinal))
            return call;

        // 只换了名字，参数逐字未动：原文一并带过去，回放仍然走「原样发回」。
        return new FunctionCallContent(function, plugin, call.Id, call.Arguments, call.RawArguments);
    }

    /// <summary>
    /// 把消息里 <paramref name="oldCall"/> 这一项就地换成 <paramref name="newCall"/>，
    /// 让历史里的「assistant 工具调用」与随后的「工具结果」用同一个名字（网关按 id 配对，
    /// 但模型与回放读的是名字，不一致会让它以为调用了两个不同工具）。
    /// </summary>
    public static void ReplaceInMessage(
        ChatMessageContent message, FunctionCallContent oldCall, FunctionCallContent newCall)
    {
        for (var i = 0; i < message.Items.Count; i++)
            if (ReferenceEquals(message.Items[i], oldCall))
                message.Items[i] = newCall;
    }

    /// <summary>把 <see cref="Kind.Repaired"/> 渲染成一行提示（终端展示用）；其它情况返回 null。</summary>
    public static string? RepairNotice(string? oldPlugin, string? oldFunction, Resolution resolution)
    {
        if (resolution.Kind != Kind.Repaired) return null;
        var from = string.IsNullOrEmpty(oldPlugin) ? oldFunction : $"{oldPlugin}.{oldFunction}";
        return $"工具名纠正: {from} → {resolution.Plugin}.{resolution.Function}";
    }
}
