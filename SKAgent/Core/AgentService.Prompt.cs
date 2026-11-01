using System.Text;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using SKAgent.Plugins;

namespace SKAgent.Core;

public sealed partial class AgentService
{

    /// <summary>系统提示的一个命名分节（顺序即拼接顺序，动态分节统一放在末尾以保持前缀稳定）。</summary>
    public sealed record SystemPromptSection(string Name, string Content);

    /// <summary>
    /// 载入项目约定：WorkingRoot 及其上级目录里的 CLAUDE.md / AGENTS.md。
    /// 结果按文件指纹（路径+修改时间+长度）缓存，文件没变就不重复读盘；内容变化时打印一行提示。
    /// 读取失败/文件不存在都视为「没有约定」，绝不影响会话启动。
    /// </summary>
    private string LoadProjectConventions()
    {
        if (!_settings.LoadProjectConventions)
            return "";

        var (text, summary, stamp) = ReadProjectConventions(
            WorkingRoot, _settings.ProjectConventionsMaxChars,
            userMemoryPath: MemoryStore.UserMemoryPath());

        if (stamp.Length == 0)
        {
            _projectMemoryCache = "";
            _projectMemoryStamp = "";
            ProjectMemorySummary = "";
            return "";
        }
        if (_projectMemoryCache is not null && stamp == _projectMemoryStamp)
            return _projectMemoryCache;

        _projectMemoryCache = text;
        _projectMemoryStamp = stamp;
        ProjectMemorySummary = summary;
        if (text.Length > 0)
            Console.WriteLine($"  [项目约定] 已注入: {summary}（{text.Length} 字符）");
        return text;
    }

    /// <summary>
    /// 扫描并读取记忆/约定文件：本机私有 CLAUDE.local.md、项目级 .claude/CLAUDE.md、
    /// 项目根与上级目录（<paramref name="maxAncestors"/> 层）的 CLAUDE.md / AGENTS.md、
    /// 以及用户级 <paramref name="userMemoryPath"/>（~/.claude/CLAUDE.md）。
    /// 返回：拼接后的正文 / 来源列表 / 文件指纹（无文件时 Stamp 为空串）。
    /// 纯 IO 函数（不读实例状态），供 E2E 直接验证；读取失败的文件静默跳过。
    /// </summary>
    internal static (string Text, string Summary, string Stamp) ReadProjectConventions(
        string workingRoot, int maxChars, int maxAncestors = ProjectConventionsMaxAncestors,
        string? userMemoryPath = null)
    {
        var files = MemoryStore.Enumerate(workingRoot, maxAncestors, userMemoryPath, ProjectConventionFileNames);
        if (files.Count == 0)
            return ("", "", "");

        var stamp = string.Join("|", files.Select(f =>
        {
            var i = new FileInfo(f.Path);
            return $"{f.Path}:{i.LastWriteTimeUtc.Ticks}:{i.Length}";
        }));

        var sb = new StringBuilder();
        var used = new List<string>();
        foreach (var entry in files)
        {
            string text;
            try { text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(entry.Path)).Text.Trim(); }
            catch { continue; } // 无权限/被占用：跳过

            if (text.Length == 0)
                continue;

            var rel = entry.Label;
            if (sb.Length + text.Length > maxChars)
            {
                var room = maxChars - sb.Length;
                if (room < 500)
                {
                    sb.Append($"\n\n## 来源: {rel}（超出总长度上限，未载入）");
                    continue;
                }
                text = text[..room] + "\n\n[... 已截断：项目约定超出长度上限]";
            }

            sb.Append($"\n\n## 来源: {rel}\n{text}");
            used.Add(rel);
        }

        return (sb.ToString().Trim(), string.Join("、", used), stamp);
    }

    /// <summary>当前 Kernel 中实际注册的函数名（工具契约只输出真正存在的工具）。</summary>
    private HashSet<string> ActiveToolNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in _kernel.Plugins)
            foreach (var meta in plugin.GetFunctionsMetadata())
                names.Add(meta.Name);
        return names;
    }

    /// <summary>附加系统提示的长度上限（超出截断并加提示，避免一次塞爆上下文）。</summary>
    internal const int MaxAppendSystemPromptChars = 8000;

    /// <summary>
    /// 规范化 <c>--append-system-prompt</c> 的文本：空白返回 null，超长截断。
    /// 纯函数，供离线 E2E 覆盖。
    /// </summary>
    internal static string? NormalizeAppendSystemPrompt(string? text, int maxChars = MaxAppendSystemPromptChars)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        var trimmed = text.Trim();
        if (maxChars > 0 && trimmed.Length > maxChars)
            trimmed = trimmed[..maxChars] + "\n[... 附加指令超出长度上限，已截断]";
        return trimmed;
    }

    /// <summary>
    /// 按固定顺序构建系统提示分节。静态指令在前、随会话变化的清单在后（前缀稳定，利于缓存命中）。
    /// </summary>
    private List<SystemPromptSection> BuildSystemPromptSections()
    {
        var sections = new List<SystemPromptSection>
        {
            new("核心提示", _settings.SystemPrompt),
        };

        // --append-system-prompt：不替换核心提示，而是在其后追加一节（保持缓存前缀稳定）
        if (NormalizeAppendSystemPrompt(_settings.AppendSystemPrompt) is { } appended)
            sections.Add(new SystemPromptSection("附加指令（用户追加，优先级高于通用习惯）", appended));

        // 输出风格：只影响「怎么讲」，default 时不注入（保持原行为）
        if (OutputStyleStore.BuildSection(_outputStyle) is { Length: > 0 } styleBody)
            sections.Add(new SystemPromptSection($"输出风格（{_outputStyle.Name}）", styleBody));

        // 项目约定（CLAUDE.md / AGENTS.md）：紧随核心提示，任何任务都先遵守
        var conventions = LoadProjectConventions();
        if (conventions.Length > 0)
        {
            sections.Add(new SystemPromptSection("项目约定（本仓库的规则，优先级高于通用习惯）",
                "以下是当前项目根目录及上级目录中的约定文件内容，执行任何任务都先遵守；与用户当次指令冲突时以用户指令为准。\n" +
                conventions));
        }

        // 额外可访问目录（/add-dir）：让模型知道读写范围已扩展，避免误以为只能操作项目根
        var extraRoots = FilePlugin.ExtraRoots;
        if (extraRoots.Count > 0)
        {
            sections.Add(new SystemPromptSection("额外可访问目录（/add-dir）",
                "用户已把下列目录加入可访问范围，read_file / write_file / edit_file / delete_file / grep / glob 等工具对它们同样可用。"
                + "访问这些目录请用绝对路径（相对路径仍以基础目录为基准）；不要因为不在项目根下就拒绝处理。\n"
                + string.Join("\n", extraRoots.Select(p => $"- {p}"))));
        }

        // 计划模式：必须排在清单类分节之前，确保模型先看到「只读、先给方案」的硬约束
        if (PlanMode)
        {
            sections.Add(new SystemPromptSection("计划模式（只读，必须遵守）",
                "当前处于计划模式：所有会修改文件/系统状态的工具（write_file / append_file / edit_file / delete_file / copy_file / run_command / run_tool / note_knowledge / 技能与 MCP 增删等）都会被拦截，调用只会拿到拒绝原因。\n" +
                "你的任务是：① 先用只读工具（list_files / read_file / grep / glob / git_status / git_log / list_knowledge + read_knowledge 等）把现状调研清楚；\n" +
                "② 在回复里给出一份可执行方案：目标、要改哪些文件的哪些位置、每一步做什么、如何验证、有哪些风险；\n" +
                "③ 方案末尾提示用户「确认后输入 /plan off 关闭计划模式，我再开始执行」。\n" +
                "不要假装已经完成修改，也不要在方案里写「已写入」之类未发生的结果。"));
        }

        // 跨轮目标：存在时注入，让模型每一轮都知道「长期目标是什么、进行到第几轮、自动续行是否启用」。
        // 放在清单类分节之前（与计划模式同级，属于强约束）。
        if (Goals.Current is { } goal)
        {
            var goalBody = new StringBuilder();
            goalBody.AppendLine($"目标：{goal.Objective}");
            goalBody.AppendLine($"状态：{GoalStore.PhaseLabel(goal.Phase)}（{GoalStore.PhaseName(goal.Phase)}）；"
                + $"轮次 {goal.RoundsStarted}/{goal.MaxGoalRounds}；自动续行：{(Goals.Armed ? "已启用" : "未启用")}");
            if (goal.BlockedReason is { } reason)
                goalBody.AppendLine($"阻塞原因：{reason.Code} — {reason.Message}");
            goalBody.Append("用 get_goal 读取最新 revision，用 update_goal 更新（必须带 goalId + revision）。"
                + "自主续行轮次中只允许 complete/block；创建/编辑/暂停/恢复/清除只能由用户操作。"
                + "目标未完成时保持 active，完成后标记 complete，受阻时标记 block 并写清原因。");
            sections.Add(new SystemPromptSection("当前目标（跨轮自动续行）", goalBody.ToString()));
        }

        sections.AddRange(new[]
        {
            new SystemPromptSection("当前项目技能清单", SkillsDescription),
            new SystemPromptSection("当前可用外部工具", ToolsDescription),
            new SystemPromptSection("工具使用指引", "使用外部工具前先 read_tool 查看登记信息与历史使用经验；使用中若发现新用法或踩坑，用 note_tool_usage 记录（会去重）。"),
        });

        // 命名子代理：只在确实定义了 .md 时出现，避免给模型一堆空指引
        var agentList = AgentDefinitionStore.FormatList(_agentDefinitions);
        if (agentList.Length > 0)
        {
            sections.Add(new SystemPromptSection("可用子代理（委派时按名字指定）",
                "调用 invoke_subagent / invoke_subagents 时可用 agent 参数指定下列名字，复用其专用系统提示、工具白名单与模型；" +
                "不指定则使用通用子代理。任务描述仍需自包含（它们看不到主对话）。\n" + agentList));
        }

        var toolContracts = ToolPromptCatalog.BuildSection(ActiveToolNames());
        if (toolContracts.Length > 0)
            sections.Add(new SystemPromptSection("工具契约（用错过会出问题，务必遵守）", toolContracts));

        // 知识库 = 任务中摸索出来的「经验」；用户定的「规矩/偏好」在【项目约定】里，优先级更高。
        // 两者分开存、分开注入：约定每轮全文注入（必须遵守），知识库只给摘要（按需再读全文）。
        sections.Add(new SystemPromptSection("知识库（先看摘要再决定读不读）",
            "知识库存的是**任务中摸索出来的经验**（怎么做、踩过什么坑、常用命令）；用户定的**规矩与偏好**在【项目约定】里，优先级更高，冲突时以项目约定为准。\n" +
            "① 收到任务先看下面的分类摘要，判断哪一类相关 → read_knowledge 读全文，命中直接复用，不要凭分类名猜内容、也不要从头摸索。\n" +
            "② 任务中拿到可复用经验（新命令/技巧/踩坑/常用结论）时用 note_knowledge 记录到合适分类（会去重）。\n" +
            "③ 用户说「记住……」这类**规矩/偏好**时，不要写进知识库，提示用户用 /remember（写入 CLAUDE.md，每轮全文注入），或按【项目约定】已有的规则执行。\n" +
            KnowledgeDescription));

        // 任务清单：多步骤任务的编排。落盘并在续聊时恢复，否则长任务（前两步就可能几百行）
        // 重开后模型只剩「调用过哪些工具」，不知道哪几步做完了、下一步做什么。
        if (Todos is not null && Todos.Items is { Count: > 0 } todoItems)
        {
            var todoBody = new StringBuilder();
            todoBody.Append("这是本次任务已列出的编排清单（进程重启或续聊后由落盘记录恢复），据此判断进度：\n");
            for (var i = 0; i < todoItems.Count; i++)
            {
                var mark = todoItems[i].Status switch
                {
                    "completed" => "[x]",
                    "in_progress" => "[~]",
                    _ => "[ ]",
                };
                todoBody.Append($"- {mark} {i + 1}. {todoItems[i].Content}\n");
            }
            todoBody.Append("不要重复做已标 [x] 的步骤；状态变化时用 todo_write 更新整表。");
            sections.Add(new SystemPromptSection("当前任务清单", todoBody.ToString()));
        }

        sections.Add(new SystemPromptSection("临时脚本规范（重要）",
            $"任务中需要临时脚本/批处理/中间产物（如 .ps1/.bat/.cmd/.sh/.py 及抓帧图片等）时，一律写入临时目录 {TempRoot}（可先 read_file/write_file 操作该目录下的文件；目录不存在会自动创建，写入该目录不会弹确认），绝对禁止写到项目根目录或源代码目录里污染项目。执行命令如需产出文件（如 ffmpeg 输出图片），输出路径也用 {TempRoot} 下的绝对路径。临时文件用完即删（delete_file）；程序退出时会自动清空整个临时目录。若用户明确要求保存到项目某处，才按用户要求放置。"));

        return sections;
    }

    /// <summary>
    /// 比较两次系统提示分节，返回发生变化的节名（新增/内容变化/删除）。
    /// 纯函数：只在内容真正变化时报告，供增量刷新与排查使用。
    /// </summary>
    internal static IReadOnlyList<string> DiffSystemPromptSections(
        IReadOnlyList<SystemPromptSection>? previous,
        IReadOnlyList<SystemPromptSection> current)
    {
        if (previous is null || previous.Count == 0)
            return [];

        var before = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var section in previous)
            before[section.Name] = section.Content;

        var after = new HashSet<string>(StringComparer.Ordinal);
        var changed = new List<string>();
        foreach (var section in current)
        {
            after.Add(section.Name);
            if (!before.TryGetValue(section.Name, out var oldContent) || oldContent != section.Content)
                changed.Add(section.Name);
        }

        foreach (var section in previous)
        {
            if (!after.Contains(section.Name))
                changed.Add(section.Name);
        }

        return changed;
    }

    private ChatMessageContent BuildSystemMessage()
    {
        var sections = BuildSystemPromptSections();

        var changed = DiffSystemPromptSections(_lastPromptSections, sections);
        if (changed.Count > 0)
            Console.WriteLine($"  [系统提示] 分节已更新: {string.Join("、", changed)}");
        _lastPromptSections = sections;

        var sb = new StringBuilder();
        for (var i = 0; i < sections.Count; i++)
        {
            if (sb.Length > 0) sb.Append("\n\n");
            // 第一段是用户配置的核心提示，按原文放最前面；其余用【节名】包裹
            sb.Append(i == 0
                ? sections[i].Content
                : $"【{sections[i].Name}】\n{sections[i].Content}");
        }

        return new ChatMessageContent(AuthorRole.System, sb.ToString());
    }

    /// <summary>
    /// 估算单条消息的 token 数。实现在 <see cref="ContextEstimator"/>（子代理共用同一口径）。
    /// </summary>
    private static long EstimateTokens(ChatMessageContent msg) => ContextEstimator.Message(msg);

    /// <summary>按字符估算单位量：中文（非 ASCII）算 2、ASCII 算 1。</summary>
    private static long EstimateText(string? text) => ContextEstimator.Text(text);

    /// <summary>估算整个历史（含系统提示）的 token 数。</summary>
    private long EstimateHistoryTokens() => ContextEstimator.History(_history);

    /// <summary>上下文用量快照（单位是按字符的粗略估算，非精确 token）。Limit 为 0 表示未设阈值。</summary>
    public readonly record struct ContextUsage(long Used, int Limit, int Messages)
    {
        /// <summary>占阈值的百分比（Limit&lt;=0 时为 0）。</summary>
        public double Percent => Limit > 0 ? Used * 100.0 / Limit : 0;
    }

    /// <summary>当前上下文用量估算（历史消息 + 系统提示，不含本轮尚未发出的内容）。</summary>
    public ContextUsage GetContextUsage()
    {
        EnsureHistoryInitialized();
        return new ContextUsage(EstimateHistoryTokens(), _settings.MaxContextTokens, Math.Max(0, _history.Count - 1));
    }

    /// <summary>
    /// 上下文分类明细（/context）：把估算量拆成「系统提示 / 工具定义 / 历史摘要 / 对话消息 /
    /// 工具调用与结果 / 图片」，用来回答「到底哪一类吃掉了预算」。
    /// 工具定义只统计当前策略下**真正暴露给模型**的函数（被 AllowedTools/DeniedTools 过滤掉的不算）。
    /// </summary>
    public ContextReport.Report BuildContextReport()
    {
        EnsureHistoryInitialized();
        var (toolDefs, toolCount) = EstimateToolDefinitions();
        return SummarizeContext(_history, toolDefs, toolCount, _settings.MaxContextTokens);
    }

    /// <summary>
    /// 把一段历史归类汇总为上下文明细（纯函数，供 <see cref="BuildContextReport"/> 与离线 E2E 共用）。
    /// </summary>
    internal static ContextReport.Report SummarizeContext(
        IReadOnlyList<ChatMessageContent> history, long toolDefinitionUnits, int toolCount, int limit)
    {
        long system = 0, summary = 0, dialog = 0, tools = 0, images = 0;
        for (var i = 0; i < history.Count; i++)
        {
            var msg = history[i];
            var textUnits = msg.Items.OfType<TextContent>().Sum(t => EstimateText(t.Text));

            if (msg.Role == AuthorRole.System)
            {
                // index 0 是常驻系统提示；其余系统消息是压缩摘要等注入内容
                if (i == 0) system += textUnits;
                else summary += textUnits;
                continue;
            }

            dialog += textUnits;
            foreach (var item in msg.Items)
            {
                switch (item)
                {
                    case FunctionCallContent fc:
                        tools += EstimateText(fc.FunctionName);
                        foreach (var kv in fc.Arguments ?? [])
                            tools += ContextEstimator.Value(kv.Value);
                        break;
                    case FunctionResultContent fr:
                        tools += ContextEstimator.Value(fr.Result);
                        break;
                    case ImageContent:
                        images += ContextEstimator.ImageTokenEstimate;
                        break;
                }
            }
        }

        // 顺序按「排查价值」排：系统提示与工具定义是常驻开销，先看它们
        var segments = new List<ContextReport.Segment>
        {
            new("系统提示", system),
            new("工具定义", toolDefinitionUnits, toolCount > 0 ? $"{toolCount} 个函数" : ""),
            new("历史摘要", summary),
            new("对话消息", dialog),
            new("工具调用/结果", tools),
            new("图片", images),
        };

        return new ContextReport.Report(segments, limit, Math.Max(0, history.Count - 1));
    }

    /// <summary>估算当前暴露给模型的工具定义开销（名称 + 描述 + 参数），返回 (单位量, 函数数)。</summary>
    private (long Units, int Count) EstimateToolDefinitions()
    {
        long units = 0;
        var count = 0;
        foreach (var plugin in _kernel.Plugins)
        {
            foreach (var fn in plugin.GetFunctionsMetadata())
            {
                if (!ToolPolicy.IsAllowed(fn.Name, out _)) continue;
                count++;
                units += EstimateText(fn.Name) + EstimateText(fn.Description);
                foreach (var param in fn.Parameters)
                    units += EstimateText(param.Name) + EstimateText(param.Description);
            }
        }
        return (units, count);
    }

    /// <summary>单行上下文用量描述（/status、/compact 与每轮结束后的提示共用）。纯格式化，便于测试。</summary>
    public static string FormatContextUsage(ContextUsage usage)
    {
        var used = usage.Used.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        return usage.Limit > 0
            ? $"上下文约 {used} / {usage.Limit.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} 单位"
              + $"（{usage.Percent.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}%），历史 {usage.Messages} 条"
            : $"上下文约 {used} 单位（未设阈值），历史 {usage.Messages} 条";
    }
}
