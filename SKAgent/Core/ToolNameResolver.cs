using Microsoft.SemanticKernel;

namespace SKAgent.Core;

/// <summary>
/// 工具调用名容错：模型偶尔把「插件名」写错（实测一处会话里出现
/// <c>CommandPlugin.read_file</c>、<c>CommandPlugin.grep</c>、<c>CommandPlugin.edit_file</c>、
/// <c>FileSystemPlugin.run_command</c>），而函数本身存在、只是挂在别的插件下。
/// SK 不会自己回退，直接抛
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
    /// （生产环境来自 <c>Kernel.Plugins</c>）。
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
            // 没给插件名时 SK 本就能按函数名全局解析，不必改写插件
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

        return new(Kind.Missing, plugin, function, []);
    }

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
    /// 从 Kernel 的插件集合取「插件/函数」清单。**每轮重建**——MCP 服务器可在会话中热增删，
    /// 缓存一份会让新注册的工具被误判为「不存在」。
    /// </summary>
    public static IReadOnlyList<(string Plugin, string Function)> Catalog(Kernel kernel)
    {
        var list = new List<(string, string)>();
        foreach (var plugin in kernel.Plugins)
            foreach (var meta in plugin.GetFunctionsMetadata())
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

        return new FunctionCallContent(function, plugin, call.Id, call.Arguments);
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
