namespace SKAgent.Core;

/// <summary>
/// 轮末推荐下一步的输入事实（纯数据）：本轮工具轨迹 + 清单剩余 + 改动文件 + 轮换序号。
/// 供 <see cref="PromptSuggestion.Build"/> 与离线 E2E 共用，不依赖 AgentService。
/// 用初始化器构造（字段多且位置无语义，写错一个 bool 不会编译报错）。
/// </summary>
internal sealed record PromptSuggestionContext
{
    /// <summary>本轮是否调用过工具（没调过 = 闲聊/纯问答，不推荐）。</summary>
    public bool HadToolCalls { get; init; }

    /// <summary>构建/测试/静态检查仍然红着（失败的验证工具没被自己下一次成功覆盖）。</summary>
    public bool VerificationFailed { get; init; }

    /// <summary>最近一次失败的验证类工具（用于「修复刚才构建报出的错误」这类点名）。</summary>
    public string? FailedVerificationTool { get; init; }

    /// <summary>
    /// 本轮最后一次工具调用是否失败（非验证类），且之后没有成功验证把状态翻绿。
    /// 判据取 <see cref="TurnToolLedger.LastCallFailed"/>——按发生先后比较，而不是「本轮验证过没有」：
    /// 先构建通过、最后一条命令失败同样是卡住，不能因为更早那次绿灯就把它藏起来。
    /// </summary>
    public bool LastCallFailed { get; init; }

    /// <summary>最后失败的那个工具名（<see cref="LastCallFailed"/> 为 true 时用）。</summary>
    public string? LastFailedTool { get; init; }

    /// <summary>本轮是否成功跑通过构建/测试（含 <c>npm run build:prod</c> 这类命令形态）。</summary>
    public bool Verified { get; init; }

    /// <summary>验证通过之后又改了文件（那次验证已过期，需要重新验证）。</summary>
    public bool ChangedAfterVerify { get; init; }

    /// <summary>本轮净改动的文件（相对路径）。</summary>
    public IReadOnlyList<string> ChangedFiles { get; init; } = Array.Empty<string>();

    /// <summary>任务清单上还有几项没做完（0 = 本轮清单已做完或没有清单）。</summary>
    public int UnfinishedTodos { get; init; }

    /// <summary>清单里下一项待办的内容（优先进行中，其次第一条待办）。</summary>
    public string? NextTodo { get; init; }

    /// <summary>模型最后一句是在向用户反问（等人拍板）：这时不该再推荐任何下一步。</summary>
    public bool ReplyAsksUser { get; init; }

    /// <summary>说法轮换序号。</summary>
    public int Variation { get; init; }
}

/// <summary>
/// 轮末「推荐下一步」：任务做完后往输入框预填一句可直接发送的提示（Claude Code 的做法），
/// 用户按 Enter 直接继续、按 Esc（或 Ctrl+U）一键清掉。
///
/// 为什么需要：一轮结束后用户常常要自己组织下一句（「把清单剩下的做完」「重新跑一次构建」），
/// 而这些下一步其实由本轮的工具轨迹与清单状态就能确定性地推出来。
///
/// **宁可不说，也不说废话**：推荐只在「确实有一件该做的事」时出现，按优先级最多一条——
/// <list type="number">
///   <item>模型最后一句在反问用户（等人拍板） → 不推荐；</item>
///   <item>验证还红着 → 先修错再重跑；</item>
///   <item>清单还有未完成项 → 接着做下一项（点名内容）；</item>
///   <item>本轮最后一个工具调用就失败了 → 换方法完成它；</item>
///   <item>改了文件但没验证 / 验证后又改了 → 跑构建和测试；</item>
///   <item>以上都不成立 → **返回 null，什么都不预填**。</item>
/// </list>
///
/// 第 5 条是本类的核心约束。此前「有失败」分支只看「本轮还有哪个工具最后是失败的」，
/// 于是实测会话 20261117-100908（本轮两次构建全绿、6 项清单全部完成、8 个交付物已声明）
/// 仍然预填了「先解决刚才 run_command 的失败，再继续推进任务」——那条失败是模型早先
/// 用过的一次 <c>grep</c>（Windows 上没装）与一次已确认无关的 typecheck，之后它换了方法
/// 且全部验证通过。这种指向已被绕过的问题的推荐，比不推荐更糟：用户要么照着输入、要么先删掉。
///
/// 设计约束（与 <see cref="FailureHint"/> 同风格）：
/// <list type="bullet">
///   <item>**纯函数**：无 IO、无状态、永不抛异常（供 AgentService 与离线 E2E 共用）；</item>
///   <item>**只根据事实推断**：不看模型说了什么，只看工具结果/清单/实际改动文件；</item>
///   <item>**上下文相关**：提示里点名未完成的清单项、改过的文件、失败的工具；</item>
///   <item>**同状态也有变化**：同一类结果准备多套说法，按 <see cref="PromptSuggestionContext.Variation"/>
///     轮换，连续多轮结果相似时输入框里的句子不会一模一样。</item>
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
    /// 按本轮工具轨迹给出推荐提示；**没有确实值得推荐的事就返回 null**。
    /// </summary>
    internal static string? Build(PromptSuggestionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (!context.HadToolCalls) return null;
        // 模型最后一句在反问用户（「用 A 还是 B？」）：它在等人拍板，推荐什么都是抢先。
        if (context.ReplyAsksUser) return null;

        var files = context.ChangedFiles ?? Array.Empty<string>();

        // 1) 验证还红着：先把红修掉，别在坏状态上继续叠加改动。
        if (context.VerificationFailed)
        {
            var label = VerificationLabel(context.FailedVerificationTool);
            var hint = FileHint(files);
            return Pick(context.Variation,
                $"修复刚才{label}报出的错误，修好后重新运行验证{hint}",
                $"先修掉{(files.Count > 0 ? FileClause(files) : "刚才")}的验证错误，再重新运行构建和测试",
                $"定位刚才{label}失败的原因并修复，然后重新运行验证{hint}");
        }

        // 2) 清单还有没做完的：这是最具体、最可执行的下一步——点名下一项。
        if (context.UnfinishedTodos > 0)
        {
            var next = TodoClause(context.NextTodo);
            return Pick(context.Variation,
                $"继续完成清单上剩下的 {context.UnfinishedTodos} 项，下一项：{next}",
                $"接着推进任务清单，还剩 {context.UnfinishedTodos} 项（下一项：{next}）",
                $"按清单继续：{next}（还剩 {context.UnfinishedTodos} 项）");
        }

        // 3) 本轮最后一个工具调用就失败了：模型没再继续，这一步确实卡着，提示换方法。
        if (context.LastCallFailed)
        {
            var tool = ShortTool(context.LastFailedTool);
            return Pick(context.Variation,
                $"刚才 {tool} 调用失败，换一种可行的方法完成它，不要原样重试",
                $"换个思路完成刚才失败的 {tool} 调用",
                $"先解决 {tool} 的失败再往下走：换方法而不是重试");
        }

        // 4) 改了文件但验证不成立：没验证过，或验证通过后又改了（那次验证已过期）。
        if (files.Count > 0 && !context.Verified)
        {
            var names = FileClause(files);
            return Pick(context.Variation,
                $"运行构建和测试，验证刚才对 {names} 的改动",
                $"编译并跑测试，确认 {names} 的改动没有问题",
                $"用 run_build 和 run_tests 验证 {names} 的改动");
        }
        if (files.Count > 0 && context.ChangedAfterVerify)
        {
            var names = FileClause(files);
            return Pick(context.Variation,
                $"验证通过后又改了 {names}，重新跑一次构建和测试确认",
                $"上一次验证之后 {names} 还有改动，再验证一次再收尾",
                $"重新运行构建和测试：{names} 在上次验证后又被改过");
        }

        // 5) 没有值得推荐的事：什么都不预填。用户自己决定下一步。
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

    /// <summary>清单下一项的展示片段：只取首行、限长，避免把整条 200 字待办塞进输入框。</summary>
    private static string TodoClause(string? content)
    {
        var text = (content ?? "").Trim();
        if (text.Length == 0) return "清单上的下一项";
        var end = text.IndexOfAny(['\r', '\n']);
        if (end >= 0) text = text[..end].Trim();
        const int max = 30;
        return text.Length <= max ? text : text[..(max - 1)] + "…";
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
        => ToolFailure.ToolName(toolName).ToLowerInvariant();
}
