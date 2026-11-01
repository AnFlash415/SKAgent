namespace SKAgent.Plugins;

/// <summary>
/// 把工具自带的 <see cref="ToolContractAttribute"/> 合成系统提示的【工具契约】段。
///
/// 契约写在工具方法上（见 <see cref="ToolContracts"/>），这里只负责按**当前实际注册的工具**
/// 过滤并渲染，因此新增/移除工具时不需要回来改这个文件。顺序按工具名排序，
/// 保证同样的工具集合每次生成同样的文本（利于系统提示前缀缓存）。
/// </summary>
public static class ToolPromptCatalog
{
    /// <summary>
    /// 按当前实际注册的工具名生成【工具契约】段；没有可登记的工具时返回空串。
    /// </summary>
    public static string BuildSection(IEnumerable<string> activeToolNames)
    {
        var active = new HashSet<string>(activeToolNames, StringComparer.OrdinalIgnoreCase);
        var lines = new List<string>();
        foreach (var (name, entry) in ToolContracts.All)
        {
            if (!active.Contains(name))
                continue;
            foreach (var guideline in entry.Guidelines)
                lines.Add($"- {name}（{entry.Snippet}）：{guideline}");
        }

        return lines.Count == 0 ? "" : string.Join("\n", lines);
    }
}
