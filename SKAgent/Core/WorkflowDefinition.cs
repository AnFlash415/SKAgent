using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SKAgent.Core;

/// <summary>工作流中的一个节点（DAG 顶点）。</summary>
public sealed record WorkflowNode(
    string Id,
    string Task,
    IReadOnlyList<string> DependsOn,
    string? Agent,
    int MaxSteps,
    string? Phase);

/// <summary>解析并校验通过的工作流定义。</summary>
public sealed record WorkflowDefinition(
    string Name,
    string Description,
    IReadOnlyList<WorkflowNode> Nodes,
    int MaxParallel);

/// <summary>
/// 工作流解析结果：失败时 <see cref="Definition"/> 为 null、<see cref="Errors"/> 列出全部可读原因；
/// 成功时附带稳定的拓扑顺序（<see cref="Order"/>）与分层（<see cref="Levels"/>），供展示与测试。
/// </summary>
public sealed class WorkflowParseResult
{
    public WorkflowDefinition? Definition { get; init; }
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> Order { get; init; } = Array.Empty<string>();
    public IReadOnlyList<IReadOnlyList<string>> Levels { get; init; } = Array.Empty<IReadOnlyList<string>>();

    public bool IsValid => Definition is not null && Errors.Count == 0;
}

/// <summary>
/// 工作流定义的 JSON 解析与校验（纯逻辑、无 IO、可离线测试）。
///
/// 输入格式：
/// <code>
/// {
///   "name": "审查并修复",
///   "description": "可选说明",
///   "maxParallel": 4,
///   "nodes": [
///     { "id": "scan",  "task": "扫描项目结构并列出问题", "phase": "调研" },
///     { "id": "fix",   "task": "根据 {{scan}} 修复问题", "dependsOn": ["scan"], "agent": "reviewer", "maxSteps": 12 }
///   ]
/// }
/// </code>
///
/// 校验规则：
///   - name 必填（≤80 字符）；description ≤500；nodes 1~50 个；
///   - id 必须匹配 <c>^[\p{L}\p{N}_\-]{1,40}$</c> 且全局唯一；
///   - task 必填（≤8000 字符）；dependsOn 必须是已声明节点、不能自依赖、自动去重；
///   - DAG 必须无环（Kahn 稳定拓扑排序，按声明顺序）；
///   - task 里的 <c>{{nodeId}}</c> 若命中已声明节点，则该节点必须是它的直接/间接上游依赖；
///     未命中的占位符原样保留（可能是模板文本，不误报）；
///   - maxParallel 夹取 1~16；节点的 maxSteps 0 = 用插件默认，>0 夹取 1~50。
/// </summary>
public static class WorkflowDefinitionParser
{
    public const int MaxNameChars = 80;
    public const int MaxDescriptionChars = 500;
    public const int MaxNodes = 50;
    public const int MaxNodeIdChars = 40;
    public const int MaxTaskChars = 8000;
    public const int MaxPhaseChars = 40;
    public const int MaxNodeSteps = 50;
    public const int MinParallel = 1;
    public const int MaxParallel = 16;
    public const int DefaultMaxParallel = 4;

    /// <summary>单次输出替换进 task 的最大字符数（避免一个节点的整篇结果撑爆下一个节点的提示）。</summary>
    public const int MaxInlineOutputChars = 8000;

    /// <summary>自动附加「上游结果」的总预算。</summary>
    public const int MaxUpstreamAppendChars = 24000;

    private static readonly Regex NodeIdRegex =
        new(@"^[\p{L}\p{N}_\-]{1,40}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PlaceholderRegex =
        new(@"\{\{([^{}]+)\}\}", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>解析并校验工作流定义。任何情况下都不抛异常，失败原因放在 Errors 里。</summary>
    public static WorkflowParseResult Parse(string? json, int defaultMaxParallel = DefaultMaxParallel)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Fail("工作流定义为空（需要 JSON 对象，含 name 与 nodes）");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            return Fail($"JSON 解析失败: {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Fail("工作流定义必须是 JSON 对象");

            var errors = new List<string>();

            var name = GetString(root, "name")?.Trim() ?? "";
            if (name.Length == 0) errors.Add("缺少 name（工作流名称）");
            else if (name.Length > MaxNameChars) errors.Add($"name 过长（{name.Length} > {MaxNameChars} 字符）");

            var description = GetString(root, "description")?.Trim() ?? "";
            if (description.Length > MaxDescriptionChars)
                errors.Add($"description 过长（{description.Length} > {MaxDescriptionChars} 字符）");

            var maxParallel = defaultMaxParallel > 0 ? defaultMaxParallel : DefaultMaxParallel;
            if (root.TryGetProperty("maxParallel", out var mpEl))
            {
                if (mpEl.ValueKind == JsonValueKind.Number && mpEl.TryGetInt32(out var mp))
                    maxParallel = mp > 0 ? mp : maxParallel;
                else
                    errors.Add("maxParallel 必须是正整数");
            }
            maxParallel = Math.Clamp(maxParallel, MinParallel, MaxParallel);

            if (!root.TryGetProperty("nodes", out var nodesEl) || nodesEl.ValueKind != JsonValueKind.Array)
                return Fail("缺少 nodes 数组（工作流至少需要 1 个节点）");

            var nodes = new List<WorkflowNode>();
            var index = 0;
            foreach (var item in nodesEl.EnumerateArray())
            {
                index++;
                if (item.ValueKind != JsonValueKind.Object)
                {
                    errors.Add($"第 {index} 个节点不是 JSON 对象");
                    continue;
                }

                var id = GetString(item, "id")?.Trim() ?? "";
                if (!NodeIdRegex.IsMatch(id))
                    errors.Add($"第 {index} 个节点 id 无效: “{id}”（须为 1~{MaxNodeIdChars} 个字母/数字/下划线/连字符）");

                var task = GetString(item, "task")?.Trim() ?? "";
                if (task.Length == 0) errors.Add($"节点 {DisplayId(id, index)} 缺少 task");
                else if (task.Length > MaxTaskChars)
                    errors.Add($"节点 {DisplayId(id, index)} 的 task 过长（{task.Length} > {MaxTaskChars} 字符）");

                var dependsOn = ReadDependsOn(item, id, index, errors);

                var agent = GetString(item, "agent")?.Trim();
                if (agent is { Length: 0 }) agent = null;

                var phase = GetString(item, "phase")?.Trim();
                if (phase is { Length: 0 }) phase = null;
                if (phase is { Length: > MaxPhaseChars })
                    errors.Add($"节点 {DisplayId(id, index)} 的 phase 过长（{phase.Length} > {MaxPhaseChars} 字符）");

                var maxSteps = 0;
                if (item.TryGetProperty("maxSteps", out var msEl))
                {
                    if (msEl.ValueKind == JsonValueKind.Number && msEl.TryGetInt32(out var ms))
                        maxSteps = ms > 0 ? Math.Clamp(ms, 1, MaxNodeSteps) : 0;
                    else
                        errors.Add($"节点 {DisplayId(id, index)} 的 maxSteps 必须是整数");
                }

                nodes.Add(new WorkflowNode(id, task, dependsOn, agent, maxSteps, phase));
            }

            if (nodes.Count == 0) errors.Add("nodes 不能为空（至少 1 个节点）");
            else if (nodes.Count > MaxNodes) errors.Add($"节点数过多（{nodes.Count} > {MaxNodes}）");

            // id 唯一性
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var n in nodes)
            {
                if (!string.IsNullOrEmpty(n.Id) && !seen.Add(n.Id))
                    errors.Add($"节点 id 重复: {n.Id}");
            }

            // 依赖存在性 / 自依赖
            var ids = new HashSet<string>(nodes.Select(n => n.Id), StringComparer.OrdinalIgnoreCase);
            foreach (var n in nodes)
            {
                foreach (var dep in n.DependsOn)
                {
                    if (string.Equals(dep, n.Id, StringComparison.OrdinalIgnoreCase))
                        errors.Add($"节点 {n.Id} 不能依赖自身");
                    else if (!ids.Contains(dep))
                        errors.Add($"节点 {n.Id} 依赖不存在的节点: {dep}");
                }
            }

            IReadOnlyList<string> order = Array.Empty<string>();
            IReadOnlyList<IReadOnlyList<string>> levels = Array.Empty<IReadOnlyList<string>>();
            if (errors.Count == 0)
            {
                var topo = TopologicalSort(nodes, out var cycleNodes);
                if (topo is null)
                    errors.Add($"工作流存在循环依赖: {string.Join(" → ", cycleNodes)}");
                else
                {
                    order = topo.Value.Order;
                    levels = topo.Value.Levels;
                }
            }

            // 占位符引用：只能引用上游依赖（直接或间接）
            if (errors.Count == 0)
            {
                var nodeMap = nodes.ToDictionary(n => n.Id, n => n, StringComparer.OrdinalIgnoreCase);
                foreach (var n in nodes)
                {
                    var ancestors = Ancestors(n, nodeMap);
                    foreach (Match m in PlaceholderRegex.Matches(n.Task))
                    {
                        var refId = m.Groups[1].Value.Trim();
                        if (refId.Length == 0 || !ids.Contains(refId)) continue;
                        if (string.Equals(refId, n.Id, StringComparison.OrdinalIgnoreCase))
                            errors.Add($"节点 {n.Id} 的 task 不能引用自身: {{{{{refId}}}}}");
                        else if (!ancestors.Contains(refId))
                            errors.Add($"节点 {n.Id} 的 task 引用了非上游节点: {{{{{refId}}}}}（只能引用直接或间接依赖的节点）");
                    }
                }
            }

            if (errors.Count > 0)
                return new WorkflowParseResult { Errors = errors };

            return new WorkflowParseResult
            {
                Definition = new WorkflowDefinition(name, description, nodes, maxParallel),
                Order = order,
                Levels = levels,
            };
        }
    }

    /// <summary>
    /// 展开节点任务：把 <c>{{id}}</c> 替换为上游节点的输出（截断），
    /// 并把**未被显式引用**的直接依赖输出追加为「【上游结果: id】」段。
    /// 未在上游输出里的占位符原样保留。
    /// </summary>
    public static string ExpandTask(
        WorkflowDefinition definition,
        WorkflowNode node,
        IReadOnlyDictionary<string, string> upstreamOutputs)
    {
        var referenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = PlaceholderRegex.Replace(node.Task, m =>
        {
            var id = m.Groups[1].Value.Trim();
            if (!upstreamOutputs.TryGetValue(id, out var output)) return m.Value;
            referenced.Add(id);
            return TruncateOutput(output, MaxInlineOutputChars);
        });

        var sb = new StringBuilder(text);
        var budget = MaxUpstreamAppendChars;
        foreach (var dep in node.DependsOn)
        {
            if (referenced.Contains(dep)) continue;
            if (!upstreamOutputs.TryGetValue(dep, out var output) || string.IsNullOrWhiteSpace(output)) continue;
            if (budget <= 0)
            {
                sb.Append("\n\n【上游结果】总长度已达上限，剩余上游输出未附加。");
                break;
            }
            var body = TruncateOutput(output, Math.Min(MaxInlineOutputChars, budget));
            sb.Append("\n\n【上游结果: ").Append(dep).Append("】\n").Append(body);
            budget -= body.Length;
        }
        return sb.ToString();
    }

    /// <summary>按长度截断输出，附可读的截断标记。</summary>
    public static string TruncateOutput(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (maxChars <= 0) return "";
        if (text.Length <= maxChars) return text;
        var marker = $"…（已截断，共 {text.Length} 字符）";
        var keep = Math.Max(0, maxChars - marker.Length);
        return text[..keep] + marker;
    }

    /// <summary>Kahn 稳定拓扑排序（每层按声明顺序）。有环返回 null 并给出剩余节点。</summary>
    private static (List<string> Order, List<IReadOnlyList<string>> Levels)? TopologicalSort(
        List<WorkflowNode> nodes, out List<string> cycleNodes)
    {
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < nodes.Count; i++) index[nodes[i].Id] = i;

        var indegree = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var children = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var n in nodes)
        {
            indegree[n.Id] = 0;
            children[n.Id] = new List<string>();
        }
        foreach (var n in nodes)
        {
            foreach (var dep in n.DependsOn)
            {
                indegree[n.Id]++;
                children[dep].Add(n.Id);
            }
        }

        var order = new List<string>();
        var levels = new List<IReadOnlyList<string>>();
        var remaining = new HashSet<string>(indegree.Keys, StringComparer.OrdinalIgnoreCase);
        while (remaining.Count > 0)
        {
            var layer = remaining
                .Where(id => indegree[id] == 0)
                .OrderBy(id => index[id])
                .ToList();
            if (layer.Count == 0)
            {
                cycleNodes = remaining.OrderBy(id => index[id]).ToList();
                return null;
            }
            levels.Add(layer);
            foreach (var id in layer)
            {
                remaining.Remove(id);
                order.Add(id);
                foreach (var child in children[id]) indegree[child]--;
            }
        }

        cycleNodes = new List<string>();
        return (order, levels);
    }

    /// <summary>收集节点的全部直接/间接上游依赖。</summary>
    private static HashSet<string> Ancestors(
        WorkflowNode node, IReadOnlyDictionary<string, WorkflowNode> nodeMap)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>(node.DependsOn);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!result.Add(id)) continue;
            if (nodeMap.TryGetValue(id, out var dep))
            {
                foreach (var d in dep.DependsOn) stack.Push(d);
            }
        }
        return result;
    }

    private static List<string> ReadDependsOn(JsonElement item, string id, int index, List<string> errors)
    {
        var result = new List<string>();
        if (!item.TryGetProperty("dependsOn", out var depEl)) return result;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void AddOne(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            var trimmed = value.Trim();
            if (seen.Add(trimmed)) result.Add(trimmed);
        }

        if (depEl.ValueKind == JsonValueKind.String)
        {
            AddOne(depEl.GetString());
        }
        else if (depEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in depEl.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String) AddOne(entry.GetString());
                else errors.Add($"节点 {DisplayId(id, index)} 的 dependsOn 只能包含字符串");
            }
        }
        else
        {
            errors.Add($"节点 {DisplayId(id, index)} 的 dependsOn 必须是字符串或字符串数组");
        }
        return result;
    }

    private static string DisplayId(string id, int index)
        => string.IsNullOrWhiteSpace(id) ? $"#{index}" : id;

    private static string? GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    private static WorkflowParseResult Fail(string error)
        => new() { Errors = new[] { error } };
}
