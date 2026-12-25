using System.Text;

namespace SKAgent.Core;

/// <summary>
/// /model 命令的纯逻辑：把用户参数解析成实际模型名、生成可读的模型列表。
/// 抽成静态类便于离线 E2E 直接测（不依赖 ToolRegistry / 网关）。
/// </summary>
internal static class ModelSelector
{
    /// <summary>切回配置默认模型的别名。</summary>
    public const string DefaultAlias = "default";

    /// <summary>
    /// 解析 /model 的参数：
    ///   空 / "default" → 配置里的默认模型；其它 → 原样作为模型名。
    /// </summary>
    public static string Resolve(string? argument, string defaultModel)
    {
        var arg = (argument ?? "").Trim();
        return arg.Length == 0 || arg.Equals(DefaultAlias, StringComparison.OrdinalIgnoreCase)
            ? defaultModel
            : arg;
    }

    /// <summary>
    /// 生成 /model 的列表文本：当前模型、配置默认模型、Models 里预置的可选模型（去重保序）。
    /// </summary>
    public static string FormatList(string current, string defaultModel, IEnumerable<string>? configured)
    {
        var names = new List<string>();
        if (!string.IsNullOrWhiteSpace(defaultModel)) names.Add(defaultModel.Trim());
        foreach (var name in configured ?? [])
        {
            var trimmed = name?.Trim() ?? "";
            if (trimmed.Length == 0) continue;
            if (!names.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                names.Add(trimmed);
        }

        var isDefault = string.Equals(current, defaultModel?.Trim(), StringComparison.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Head($"当前模型: {current}" + (isDefault
            ? "（配置默认）"
            : $"（配置默认 {defaultModel}，用 /model default 切回）")));

        if (names.Count > 0)
        {
            sb.AppendLine(CommandOutput.Head("可用模型："));
            foreach (var name in names)
            {
                // 当前模型占 `* ` 槽、其余落 `  - ` 条目——与任务清单/交付物清单同一套缩进树
                var isCurrent = string.Equals(name, current, StringComparison.OrdinalIgnoreCase);
                var note = string.Equals(name, defaultModel?.Trim(), StringComparison.OrdinalIgnoreCase) ? "  (默认)" : "";
                sb.AppendLine(isCurrent
                    ? CommandOutput.Head($"{name}{note}")
                    : CommandOutput.Detail($"- {name}{note}"));
            }
        }

        sb.Append(CommandOutput.Hint("用法: /model <模型名> 切换；/model default 切回配置默认（仅影响之后的请求）。"));
        return sb.ToString();
    }
}
