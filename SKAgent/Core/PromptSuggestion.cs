namespace SKAgent.Core;

/// <summary>
/// 轮末推荐下一步的输入事实（纯数据）：本轮工具轨迹 + 具体改动文件/失败工具 + 轮换序号。
/// 供 <see cref="PromptSuggestion.Build"/> 与离线 E2E 共用，不依赖 AgentService。
/// </summary>
internal sealed record PromptSuggestionContext(
    bool HadToolCalls,
    bool HadFailures,
    bool VerificationFailed,
    bool Verified,
    IReadOnlyList<string> ChangedFiles,
    IReadOnlyList<string> FailedTools,
    int Variation);

/// <summary>
/// 轮末「推荐下一步」：任务做完后往输入框预填一句可直接发送的提示（Claude Code 的做法），
/// 用户按 Enter 直接继续、按 Esc（或 Ctrl+U）一键清掉。
///
/// 为什么需要：一轮结束后用户常常要自己组织下一句（「跑一下测试」「把报错修了」），
/// 而这些下一步其实由本轮的工具轨迹就能确定性地推出来——有没有失败、有没有跑过
/// 构建/测试、改没改文件。预填一句既能省掉打字，也能提示「还有一步验证没做」。
///
/// 设计约束（与 <see cref="FailureHint"/> 同风格）：
/// <list type="bullet">
///   <item>**纯函数**：无 IO、无状态、永不抛异常（供 AgentService 与离线 E2E 共用）；</item>
///   <item>**只根据事实推断**：不看模型说了什么，只看工具名/失败标记/实际改动文件，避免瞎猜；</item>
///   <item>**上下文相关**：提示里点名本轮改过的文件、失败的工具，不再是一句固定文案；</item>
///   <item>**同状态也有变化**：同一类结果准备多套说法，按 <see cref="PromptSuggestionContext.Variation"/>
///     轮换，连续多轮结果相似时输入框里的句子不会一模一样；</item>
///   <item>**最多一条**：按「先修错 → 再验证 → 再评审」的优先级只返回一条；</item>
///   <item>**没有把握就不推荐**：没调用过工具（闲聊/问答）或只读完成一律返回 null，不打扰。</item>
/// </list>
/// </summary>
internal static class PromptSuggestion
{
    /// <summary>验证类工具（构建/测试/静态检查）：跑过它们说明本轮已经在验证。</summary>
    internal static bool IsVerificationTool(string? name)
    {
        var bare = NormalizeName(name);
        return bare is "run_build" or "run_tests" or "run_lint";
    }

    /// <summary>
    /// 按本轮工具轨迹给出推荐提示；不值得推荐返回 null。
    /// </summary>
    internal static string? Build(PromptSuggestionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.HadToolCalls) return null;

        var files = context.ChangedFiles ?? Array.Empty<string>();
        var failed = context.FailedTools ?? Array.Empty<string>();

        // 1) 验证失败最优先：先把红修掉，别在坏状态上继续叠加改动。
        if (context.VerificationFailed)
        {
            var label = VerificationLabel(failed.FirstOrDefault(IsVerificationTool));
            var hint = FileHint(files);
            return Pick(context.Variation,
                $"修复刚才{label}报出的错误，修好后重新运行验证{hint}",
                $"先修掉{(files.Count > 0 ? FileClause(files) : "刚才")}的验证错误，再重新运行构建和测试",
                $"定位刚才{label}失败的原因并修复，然后重新运行验证{hint}");
        }

        // 2) 有失败：同一路径大概率走不通，提示换方法而不是原样重试。
        if (context.HadFailures)
        {
            var tool = ShortTool(failed.FirstOrDefault());
            return Pick(context.Variation,
                $"继续处理刚才失败的 {tool} 操作，换一种可行的方法完成",
                $"换个思路完成刚才失败的 {tool} 调用，不要原样重试",
                $"先解决刚才 {tool} 的失败，再继续推进任务");
        }

        // 3) 改了文件但没验证：补上验证闭环（工程方法论第 4 条）。
        if (files.Count > 0 && !context.Verified)
        {
            var names = FileClause(files);
            return Pick(context.Variation,
                $"运行构建和测试，验证刚才对 {names} 的改动",
                $"编译并跑测试，确认 {names} 的改动没有问题",
                $"用 run_build 和 run_tests 验证 {names} 的改动");
        }

        // 4) 改完也验证过了：提示交付前自检（点出具体文件，避免每次都是一模一样的 /review）。
        if (files.Count > 0)
        {
            var names = FileClause(files);
            return Pick(context.Variation,
                $"/review 检查刚才对 {names} 的改动",
                $"/diff 复核本轮 {files.Count} 个文件的改动（{names}）",
                $"用 /review 做交付前自检：{names} 已改并验证通过");
        }

        return null;
    }

    /// <summary>把验证工具名翻成中文短语；认不出（含没传）时用「构建/测试」。</summary>
    private static string VerificationLabel(string? toolName) => NormalizeName(toolName) switch
    {
        "run_build" => "构建",
        "run_tests" => "测试",
        "run_lint" => "静态检查",
        _ => "构建/测试",
    };

    /// <summary>失败工具展示名：剥插件前缀；空则用「工具」。</summary>
    private static string ShortTool(string? toolName)
    {
        var bare = NormalizeName(toolName);
        return bare.Length > 0 ? bare : "工具";
    }

    /// <summary>
    /// 把改动文件列表压成一句：最多点名两个文件名（只取文件名，避免建议行太长），
    /// 更多时补「等 N 个文件」。没有有效名字时回退「刚才的改动」。
    /// </summary>
    private static string FileClause(IReadOnlyList<string> files)
    {
        var paths = new List<string>();
        foreach (var file in files)
        {
            var path = (file ?? "").Trim();
            if (path.Length == 0) continue;
            if (!paths.Contains(path, StringComparer.OrdinalIgnoreCase))
                paths.Add(path);
        }
        if (paths.Count == 0) return "刚才的改动";

        // 平时只显示文件名（短）；不同目录存在同名文件时退回相对路径，避免「x.cs、x.cs」。
        var names = paths.Select(p => Path.GetFileName(p) ?? p).ToList();
        var duplicateShortNames = names
            .GroupBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Any(g => g.Count() > 1);
        var display = duplicateShortNames ? paths : names;

        const int max = 2;
        var shown = string.Join("、", display.Take(max));
        return display.Count > max ? $"{shown} 等 {display.Count} 个文件" : shown;
    }

    /// <summary>验证失败时的文件提示后缀（没有文件就不加，避免出现空括号）。</summary>
    private static string FileHint(IReadOnlyList<string> files)
        => files.Count > 0 ? $"（涉及 {FileClause(files)}）" : "";

    /// <summary>按轮换序号选一套说法；负数也能安全取模。</summary>
    private static string Pick(int variation, params string[] variants)
    {
        var index = variation % variants.Length;
        if (index < 0) index += variants.Length;
        return variants[index];
    }

    /// <summary>剥掉 <c>Plugin.</c> 前缀并转小写（与 <see cref="ToolNameResolver"/> 口径一致）。</summary>
    private static string NormalizeName(string? toolName)
    {
        var name = (toolName ?? "").Trim();
        var dot = name.LastIndexOf('.');
        if (dot >= 0 && dot < name.Length - 1)
            name = name[(dot + 1)..];
        return name.ToLowerInvariant();
    }
}
