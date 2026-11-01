using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.SemanticKernel;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace SKAgent.Plugins;

/// <summary>
/// MCP 的 resources / prompts 访问（对标 MCP 规范里工具之外的两类能力）。
///
/// MCP 服务器通常同时暴露三类东西：tools（已被包装成 KernelFunction）、
/// resources（服务器端可读数据，如文件/表/日志）与 prompts（服务器预置的提示模板）。
/// 后两者不参与工具自动选择，必须显式查询，因此单独做成插件：
/// 先 <c>mcp_list_resources</c> / <c>mcp_list_prompts</c> 看有什么，
/// 再 <c>mcp_read_resource</c> / <c>mcp_get_prompt</c> 取内容。
/// </summary>
public sealed class McpResourcesPlugin
{
    /// <summary>单次返回的资源/prompt 条数上限。</summary>
    private const int MaxItems = 200;

    /// <summary>资源内容单次返回的字符上限（超出截断，避免撑爆上下文）。</summary>
    private const int MaxContentChars = 60_000;

    // ------------------------------------------------------------------
    // resources
    // ------------------------------------------------------------------

    [KernelFunction("mcp_list_resources")]
    [ToolContract("列出 MCP 资源", Quiet = true, Parallel = true)]
    [Description("列出 MCP 服务器暴露的资源（resources）与资源模板。server 留空则列出所有已连接服务器。返回名称、URI、MIME 类型；读取内容用 mcp_read_resource。")]
    public async Task<string> ListResourcesAsync(
        [Description("MCP 服务器名（留空 = 所有已连接服务器）")] string server = "",
        CancellationToken ct = default)
    {
        var targets = ResolveTargets(server);
        if (targets.Count == 0) return NoServerMessage(server);

        var sb = new StringBuilder();
        foreach (var (name, client) in targets)
        {
            sb.AppendLine($"[MCP 资源] {name}");
            try
            {
                var resources = await client.ListResourcesAsync(options: null, cancellationToken: ct);
                if (resources.Count == 0)
                {
                    sb.AppendLine("  （未暴露资源）");
                }
                else
                {
                    foreach (var r in resources.Take(MaxItems))
                    {
                        var desc = string.IsNullOrWhiteSpace(r.Description) ? "" : $" — {r.Description}";
                        var mime = string.IsNullOrWhiteSpace(r.MimeType) ? "" : $" [{r.MimeType}]";
                        sb.AppendLine($"  - {r.Name}: {r.Uri}{mime}{desc}");
                    }
                }

                // 资源模板：URI 里带 {占位符}，需自行替换后再读取
                var templates = await client.ListResourceTemplatesAsync(options: null, cancellationToken: ct);
                if (templates.Count > 0)
                {
                    sb.AppendLine("  模板（读取前把 {占位符} 换掉）：");
                    foreach (var t in templates.Take(MaxItems))
                        sb.AppendLine($"  - {t.Name}: {t.UriTemplate}");
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  [读取失败] {ex.Message}");
            }
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    [KernelFunction("mcp_read_resource")]
    [ToolContract("读取 MCP 资源", Quiet = true, Parallel = true)]
    [Description("读取 MCP 服务器资源内容。uri 来自 mcp_list_resources（资源模板需先替换占位符）。返回文本内容；二进制资源返回说明。")]
    public async Task<string> ReadResourceAsync(
        [Description("MCP 服务器名")] string server,
        [Description("资源 URI，如 file:///docs/a.md")] string uri,
        CancellationToken ct = default)
    {
        if (!McpPlugin.TryGetClient((server ?? "").Trim(), out var client))
            return $"未找到已连接的 MCP 服务器: {server}（用 mcp_list_resources 查看可用服务器）";
        if (string.IsNullOrWhiteSpace(uri))
            return "uri 不能为空。";

        try
        {
            var result = await client.ReadResourceAsync(uri.Trim(), options: null, cancellationToken: ct);
            var sb = new StringBuilder();
            foreach (var item in result.Contents)
            {
                switch (item)
                {
                    case TextResourceContents text:
                        sb.AppendLine($"[{text.Uri}]");
                        sb.AppendLine(text.Text);
                        break;
                    case BlobResourceContents blob:
                        sb.AppendLine($"[{blob.Uri}] 二进制资源（{blob.MimeType ?? "未知类型"}，"
                            + $"{blob.Blob.Length} base64 字符），请用对应工具处理，不在此展开。");
                        break;
                    default:
                        sb.AppendLine($"[{item.Uri}] 不支持的内容类型: {item.GetType().Name}");
                        break;
                }
            }
            return Truncate(sb.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            return $"读取资源 {uri} 失败: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------
    // prompts
    // ------------------------------------------------------------------

    [KernelFunction("mcp_list_prompts")]
    [ToolContract("列出 MCP 提示模板", Quiet = true, Parallel = true)]
    [Description("列出 MCP 服务器预置的提示模板（prompts）及其参数。server 留空则列出所有已连接服务器。用 mcp_get_prompt 取模板内容。")]
    public async Task<string> ListPromptsAsync(
        [Description("MCP 服务器名（留空 = 所有已连接服务器）")] string server = "",
        CancellationToken ct = default)
    {
        var targets = ResolveTargets(server);
        if (targets.Count == 0) return NoServerMessage(server);

        var sb = new StringBuilder();
        foreach (var (name, client) in targets)
        {
            sb.AppendLine($"[MCP 提示模板] {name}");
            try
            {
                var prompts = await client.ListPromptsAsync(options: null, cancellationToken: ct);
                if (prompts.Count == 0)
                {
                    sb.AppendLine("  （未暴露提示模板）");
                }
                else
                {
                    foreach (var p in prompts.Take(MaxItems))
                    {
                        var desc = string.IsNullOrWhiteSpace(p.Description) ? "" : $" — {p.Description}";
                        sb.AppendLine($"  - {p.Name}{desc}");
                        var args = p.ProtocolPrompt.Arguments;
                        if (args is { Count: > 0 })
                        {
                            var list = string.Join(", ", args.Select(a =>
                                a.Required == true ? a.Name : $"{a.Name}（可选）"));
                            sb.AppendLine($"      参数: {list}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  [读取失败] {ex.Message}");
            }
            sb.AppendLine();
        }
        return sb.ToString().TrimEnd();
    }

    [KernelFunction("mcp_get_prompt")]
    [ToolContract("取用 MCP 提示模板",
        "模板可能带参数，先 mcp_list_prompts 看需要哪些参数再调用。",
        Quiet = true,
        Parallel = true)]
    [Description("获取 MCP 服务器提示模板展开后的消息内容。name 来自 mcp_list_prompts；argumentsJson 是参数对象（JSON 字符串，如 {\"path\":\"a.md\"}），无参数留空。")]
    public async Task<string> GetPromptAsync(
        [Description("MCP 服务器名")] string server,
        [Description("提示模板名")] string name,
        [Description("参数 JSON 对象字符串（可留空）")] string argumentsJson = "",
        CancellationToken ct = default)
    {
        if (!McpPlugin.TryGetClient((server ?? "").Trim(), out var client))
            return $"未找到已连接的 MCP 服务器: {server}（用 mcp_list_prompts 查看可用服务器）";
        if (string.IsNullOrWhiteSpace(name))
            return "name 不能为空。";

        Dictionary<string, object?> args = [];
        if (!string.IsNullOrWhiteSpace(argumentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(argumentsJson);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    return "argumentsJson 必须是 JSON 对象，如 {\"path\":\"a.md\"}。";
                foreach (var prop in doc.RootElement.EnumerateObject())
                    args[prop.Name] = prop.Value.ValueKind switch
                    {
                        JsonValueKind.String => prop.Value.GetString(),
                        JsonValueKind.Number => prop.Value.TryGetInt64(out var l) ? l : prop.Value.GetDouble(),
                        JsonValueKind.True => true,
                        JsonValueKind.False => false,
                        JsonValueKind.Null => null,
                        _ => prop.Value.GetRawText(),
                    };
            }
            catch (JsonException ex)
            {
                return $"argumentsJson 解析失败: {ex.Message}";
            }
        }

        try
        {
            var result = await client.GetPromptAsync(name.Trim(), args, options: null, cancellationToken: ct);
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(result.Description))
                sb.AppendLine(result.Description);
            foreach (var msg in result.Messages)
            {
                var role = msg.Role.ToString();
                var text = msg.Content switch
                {
                    TextContentBlock t => t.Text,
                    _ => $"[{msg.Content?.GetType().Name ?? "空"} 内容]",
                };
                sb.AppendLine($"[{role}] {text}");
            }
            return Truncate(sb.ToString().TrimEnd());
        }
        catch (Exception ex)
        {
            return $"获取提示模板 {name} 失败: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------
    // 辅助
    // ------------------------------------------------------------------

    private static List<(string Name, McpClient Client)> ResolveTargets(string server)
    {
        var wanted = (server ?? "").Trim();
        var result = new List<(string, McpClient)>();
        if (wanted.Length > 0)
        {
            if (McpPlugin.TryGetClient(wanted, out var one))
                result.Add((wanted, one));
            return result;
        }

        foreach (var name in McpPlugin.ConnectedServers)
            if (McpPlugin.TryGetClient(name, out var c))
                result.Add((name, c));
        return result;
    }

    private static string NoServerMessage(string server)
        => string.IsNullOrWhiteSpace(server)
            ? "当前没有已连接的 MCP 服务器（可用 mcp_list 查看配置）。"
            : $"未找到已连接的 MCP 服务器: {server}（可用 mcp_list 查看配置）。";

    private static string Truncate(string text)
        => text.Length <= MaxContentChars
            ? text
            : text[..MaxContentChars] + $"\n[... 已截断：共 {text.Length} 字符，仅显示前 {MaxContentChars}]";
}
