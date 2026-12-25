using System.Text;
using SKAgent.Llm;
using SKAgent.Plugins;

namespace SKAgent.Core;

public sealed partial class AgentService
{

    /// <summary>系统提示的一个命名分节（顺序即拼接顺序，动态分节统一放在末尾以保持前缀稳定）。</summary>
    public sealed record SystemPromptSection(string Name, string Content);

    /// <summary>
    /// 【执行计划】分节名。模型调用 show_intent 后，计划正文由程序每轮重新注入；压缩后也仍然存在
    /// （摘要里的 <c>&lt;current-plan&gt;</c> 块）。正文首行会区分「用户确认过」与「仅展示过」
    /// （<see cref="DecisionLog.ApprovedPlan.Confirmed"/>）。改名时 E2E 3.245 会失败。
    /// </summary>
    internal const string ConfirmPlanSectionName = "执行计划（程序记录）";

    /// <summary>【工作目录】分节名。改名时 E2E 3.295 会失败。</summary>
    internal const string WorkingDirectorySectionName = "工作目录（程序已知，直接用）";

    /// <summary>【当前时间】分节名。改名时 E2E 3.321 会失败。</summary>
    internal const string CurrentTimeSectionName = "当前时间（程序给定，以它为准）";

    /// <summary>
    /// 【当前时间】分节正文（纯函数，供 E2E 直接断言）。
    ///
    /// 为什么需要：会话 20261128-091837 里用户在 2026-11-28 09:19 提问，模型交付的报告首行却写
    /// 「实测日期：2026-11-27」——它把第 1 步 <c>read_knowledge</c> 返回的那条知识的时间戳
    /// （<c>## 2026-11-27 14:29</c>）当成了「今天」。程序握着真实时间却从没写过，属于
    /// 「程序能算的别让模型猜」。
    ///
    /// 时间在会话启动时取一次、整段会话固定（<see cref="_promptNow"/>），放在静态区
    /// （项目约定之后、动态清单之前）不破坏前缀缓存——每一轮重取时间会让请求前缀每轮失效。
    /// 跨天长时间运行的会话里日期会停在启动日，这是刻意取舍：稳定性换一次重新启动。
    /// </summary>
    internal static string BuildCurrentTimeSection(DateTimeOffset now)
        => $"现在是 {now:yyyy-MM-dd} {WeekdayName(now.DayOfWeek)} {now:HH:mm}（本地时间，{FormatUtcOffset(now.Offset)}）。"
            + "涉及「今天 / 昨天 / 最近 / 今年」或要在交付物里写日期时，一律以这里为准；"
            + "知识库、记忆、会话记录里出现的时间是**当时记录的**，不是现在的时间。";

    /// <summary>时区偏移写成 <c>UTC+8</c> / <c>UTC-5</c> / <c>UTC+5:30</c>（印度、伊朗等非整点时区）。</summary>
    private static string FormatUtcOffset(TimeSpan offset)
    {
        var abs = offset.Duration();
        var sign = offset < TimeSpan.Zero ? "-" : "+";
        return abs.Minutes == 0
            ? $"UTC{sign}{abs.Hours}"
            : $"UTC{sign}{abs.Hours}:{abs.Minutes:00}";
    }

    private static string WeekdayName(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => "星期一",
        DayOfWeek.Tuesday => "星期二",
        DayOfWeek.Wednesday => "星期三",
        DayOfWeek.Thursday => "星期四",
        DayOfWeek.Friday => "星期五",
        DayOfWeek.Saturday => "星期六",
        _ => "星期日",
    };

    /// <summary>
    /// 【工作目录】分节正文。**纯函数**（只拼字符串、不碰磁盘），供 E2E 直接断言。
    ///
    /// 为什么要单独一节（实测会话 20261125-095500）：模型为了知道「项目根在哪」专门调了
    /// <c>get_base_path</c>；全机 6 个会话共 20 次，其中一个会话 10 次。这些值程序在构造时
    /// 就已经握在手里（<see cref="WorkingRoot"/> / <see cref="TempRoot"/>），却从没写进系统提示——
    /// 属于「程序能算的别让模型猜」，而且每多一步就多一次请求与一段上下文。
    ///
    /// **成品放哪也算「程序已知」**（实测会话 20261126-135729）：那次 PDF 在微信接收目录
    /// （<c>D:\Downloads\…</c>）、项目根是 <c>E:\work\2026\demo</c>，用户在指令里
    /// 只给了源文件路径、没给保存路径。程序从没说过成品该放哪，模型就照「输出到 PDF 同目录」执行，
    /// 结果文件落在了聊天记录目录里、项目根一个文件都没有——用户第一反应是「为什么没放到工作目录」。
    /// 所以这里把默认值写明：**成品默认写进项目根**，源文件在旁边也不是理由（源文件常在别的盘）。
    ///
    /// 两个路径在一次会话内固定，所以这一节放在静态区，不影响前缀缓存。
    /// </summary>
    internal static string BuildWorkingDirectorySection(string workingRoot, string? tempRoot = null)
    {
        var sb = new StringBuilder();
        sb.Append("项目根目录（工作目录）: ").AppendLine(workingRoot);
        if (!string.IsNullOrWhiteSpace(tempRoot))
            sb.Append("临时脚本目录: ").AppendLine(tempRoot);
        sb.Append("相对路径一律以项目根目录为基准；run_command / run_build / run_tests / git 系列命令")
            .Append("的工作目录就是项目根目录。");
        sb.Append("路径程序已经给出，需要时直接【用】；")
            .Append("不要为了确认工作目录去调用 get_base_path 或 pwd 之类的工具。");
        // 成品位置：默认值由程序给定，用户没指定时不要自己挑一个（源文件同目录是最常见的错选）
        sb.Append("\n成品（交付物）默认写到项目根目录下，文件名沿用源文件的主名即可；")
            .Append("**不要因为源文件不在项目里就把它放回源文件旁边**——源文件常在聊天记录、下载目录等别处。")
            .Append("用户明确指定了保存路径时按用户指定的写。用户没提保存路径时**直接按上面的默认值写，不要为此专门问一句**——")
            .Append("默认值是程序给定的，问了也只是让用户替程序做一个已经定好的选择；")
            .Append("只有用户说了「放到某个地方」却没说是哪里、无法判断时才用 clarify 问。");
        // 用户点名的目录就是**指定的子目录**，不是「根目录下的随便一个同类名字」。
        // 实测会话 20261211-110721：用户首句写「UI 目录放 PC 端…App 放手机端」，
        // 项目根下当时正好有空的 UI/ 与 App/，模型仍另起 desktop/（后改 pc-web/）与 mobile/，
        // 用户最后的反馈是「我指定文件夹了，没有在我指定的文件夹开发」。
        sb.Append("\n用户点名的目录（如「UI 目录放 PC 端」「App 放手机端」）**就是**落地位置：")
            .Append("写到那个目录里，不要另起一个意思相近的新目录（同类的名字、缩写或英文翻译都不算）。")
            .Append("目录已经存在且为空是正常情况，直接往里写；目录不存在时先建它，而不是换一个现成的目录。")
            .Append("不确定用户说的是哪个目录时，用 list_files / repo_overview 核对（它们会列出空目录），不要凭命名习惯猜。");
        return sb.ToString();
    }

    /// <summary>
    /// 前端验证入口引导（系统提示【工具使用指引】的一行）。
    /// 实测会话 20261106-000139 里模型直接跑 <c>npx vue-tsc --noEmit</c> 做全量类型检查，
    /// 结果 3925 字符的 TS1003/TS1005 全落在它根本没改过的 HR/GoWhere 目录，白烧一步 21 秒，
    /// 之后才 grep package.json 发现项目真正的构建脚本是 <c>npm run build:prod</c>（vite build）。
    /// 与 <see cref="FailureHint.ProjectTypeCheckAdvice"/> 互补：这里事前引导，那里事后补救。
    /// </summary>
    internal const string FrontendVerifyGuidance =
        "前端项目验证前先看 package.json 的 scripts（build / build:prod），用项目自己的命令；"
        + "不要直接 `npx vue-tsc` / `tsc --noEmit` 做全量类型检查——既有工程常有大量历史遗留报错，"
        + "会淹没你这次真正改出来的问题，也会浪费一整步和一大段上下文。";

    /// <summary>
    /// 载入项目约定：WorkingRoot 及其上级目录、项目内部子目录里的 CLAUDE.md / AGENTS.md。
    /// 结果按文件指纹（路径+修改时间+长度）缓存，文件没变就不重复读盘；内容变化时打印一行提示。
    /// 读取失败/文件不存在都视为「没有约定」，绝不影响会话启动。
    /// </summary>
    private string LoadProjectConventions()
    {
        if (!_settings.LoadProjectConventions)
            return "";

        var (text, summary, stamp) = ReadProjectConventions(
            WorkingRoot, _settings.ProjectConventionsMaxChars,
            userMemoryPath: MemoryStore.UserMemoryPath(),
            maxDescendantDepth: ProjectConventionsMaxDescendantDepth,
            claudeAutoMemoryPath: MemoryStore.ClaudeAutoMemoryPath(WorkingRoot));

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
            Console.WriteLine(CommandOutput.Hint($"[项目约定] 已注入: {summary}（{text.Length} 字符）"));
        return text;
    }

    /// <summary>
    /// 扫描并读取记忆/约定文件：本机私有 CLAUDE.local.md、项目级 .claude/CLAUDE.md、
    /// 项目根与上级目录（<paramref name="maxAncestors"/> 层）的 CLAUDE.md / AGENTS.md、
    /// 项目内部子目录（<paramref name="maxDescendantDepth"/> 层）的同类文件、
    /// Claude Code 自动记忆索引 <paramref name="claudeAutoMemoryPath"/>（存在才读），
    /// 以及用户级 <paramref name="userMemoryPath"/>（~/.claude/CLAUDE.md）。
    /// 返回：拼接后的正文 / 来源列表 / 文件指纹（无文件时 Stamp 为空串）。
    /// 纯 IO 函数（不读实例状态），供 E2E 直接验证；读取失败的文件静默跳过。
    /// <paramref name="maxDescendantDepth"/> 默认 0 = 只向上回溯（保持既有调用方行为）；
    /// <paramref name="claudeAutoMemoryPath"/> 默认 null = 不读（实时路径由调用方传入，测试才能确定）。
    /// </summary>
    internal static (string Text, string Summary, string Stamp) ReadProjectConventions(
        string workingRoot, int maxChars, int maxAncestors = ProjectConventionsMaxAncestors,
        string? userMemoryPath = null, int maxDescendantDepth = 0, string? claudeAutoMemoryPath = null)
    {
        var files = MemoryStore.Enumerate(
            workingRoot, maxAncestors, userMemoryPath, ProjectConventionFileNames, maxDescendantDepth,
            claudeAutoMemoryPath);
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

    /// <summary>当前 ToolRegistry 中实际注册的函数名（工具契约只输出真正存在的工具）。</summary>
    private HashSet<string> ActiveToolNames()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var plugin in _tools.Plugins)
            foreach (var meta in plugin)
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

        // 工作目录：程序**本来就知道**项目根在哪、临时目录在哪，直接写进提示。
        // 实测会话 20261125-095500 里模型为了知道工作目录单独调了 get_base_path；
        // 全机 6 个会话共 20 次、其中一个会话 10 次——每一次都白烧一步与一段上下文。
        // 这一节只随会话固定（两个路径就是全部内容），放静态区不会破坏前缀缓存。
        sections.Add(new SystemPromptSection(WorkingDirectorySectionName,
            BuildWorkingDirectorySection(WorkingRoot, TempRoot)));

        // 当前时间：程序握着真实时间，直接写进提示。实测会话 20261128-091837 里用户在 2026-11-28
        // 提问，交付报告首行却写「实测日期：2026-11-27」——模型把知识条目的时间戳当成了今天。
        // 取值在进程内固定（_promptNow），放静态区不会破坏前缀缓存。
        sections.Add(new SystemPromptSection(CurrentTimeSectionName,
            BuildCurrentTimeSection(_promptNow)));

        // 本机工具链：包会装到哪、npx 是免安装用法。放静态区（项目约定之后、清单之前）——
        // 它只随机器变，不随会话变，位置固定有利于前缀缓存。
        //
        // 为什么要有这一节（实测会话 20261116-075936）：用户说「我跑过 npx … setup」，
        // 模型就去找「装在哪」，因为没有「包管理器落在哪个目录」的常识，只能
        // `Get-ChildItem -Recurse -Depth 6` 从用户目录开始捞，一次 7.5MB、请求估算从 64k 冲到 79k，
        // 而正确答案（npx 是免安装用法、包在 _npx 缓存里）从未出现在上下文里。
        // 这些位置**程序算得出来**，就不该让模型去请求大模型猜、更不该让它去遍历磁盘。
        if (ToolchainFactsText.Length > 0)
            sections.Add(new SystemPromptSection(ToolchainFacts.SectionName, ToolchainFactsText));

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
        // 只写轮次上限、不写「第几轮」：计数每轮都变，写进来等于每轮都让系统提示之后的整段前缀缓存失效；
        // 当前轮次已经在自动续行提示（GoalPrompt 的「轮次: N/M」）里，get_goal 也读得到。
        if (Goals.Current is { } goal)
        {
            var goalBody = new StringBuilder();
            goalBody.AppendLine($"目标：{goal.Objective}");
            goalBody.AppendLine($"状态：{GoalStore.PhaseLabel(goal.Phase)}（{GoalStore.PhaseName(goal.Phase)}）；"
                + $"轮次上限 {goal.MaxGoalRounds}（当前轮次见自动续行提示或 get_goal）；自动续行：{(Goals.Armed ? "已启用" : "未启用")}");
            if (goal.BlockedReason is { } reason)
                goalBody.AppendLine($"阻塞原因：{reason.Code} — {reason.Message}");
            goalBody.Append("用 update_goal 更新即可（省略 goalId / revision 时按当前目标与当前版本执行，系统已知，不必先 get_goal 抄一遍）。"
                + "自主续行轮次中只允许 complete/block；创建/编辑/暂停/恢复/清除只能由用户操作。"
                + "目标未完成时保持 active，完成后标记 complete，受阻时标记 block 并写清原因。");
            sections.Add(new SystemPromptSection("当前目标（跨轮自动续行）", goalBody.ToString()));
        }

        sections.AddRange(new[]
        {
            new SystemPromptSection("当前项目技能清单", SkillsDescription),
            new SystemPromptSection("当前可用外部工具", ToolsDescription),
            new SystemPromptSection("工具使用指引",
                "使用外部工具前先 read_tool 查看登记信息与历史使用经验；使用中若发现新用法或踩坑，用 note_tool_usage 记录（会去重）。\n"
                + "读代码先定位再读：按符号/字符串名找位置用 grep，只想看文件结构用 file_outline，"
                + "拿到行号后再用 read_file 的 offset+limit 只读需要的那一段。整篇读取大文件会占掉大量上下文，"
                + "而且缓存被压缩作废后往往要再读一遍——两次就把窗口撑满。\n"
                + FrontendVerifyGuidance),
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

        // 跨项目索引：本机**别的**项目做过什么。知识库只覆盖当前项目，这里是项目之外的那一圈——
        // 实测会话 20261117-140403 里模型试了 8 种解包手段全部失败，而同一台机器上另一个项目
        // 早就解过同一个文件（SHA256 相同）。状态目录按项目隔离是对的，但隔离到「不知道本机有什么」
        // 就变成了重复劳动。这一节只给坐标（路径 / 分类名 / 产出指纹），正文仍要模型自己去读。
        if (ProjectIndexDescription.Length > 0)
        {
            sections.Add(new SystemPromptSection("本机其他项目（跨项目索引）",
                "这是**程序维护**的跨项目索引，不是推理结论；只记坐标不记正文，可能过期。\n"
                + ProjectIndexDescription));
        }

        // 用户已确认的决策：这与提示条数无关，必须每轮都看得到。
        // 实测会话 20261112-083427：用户用 ask_questions 明确否掉了定时任务，答案随第 12 步的压缩
        // 消失，此后模型照着压缩前的旧结论实现了用户否掉的 BackgroundService 并当作规则的执行者交付。
        // 决策簿由程序记录（ClarifyPlugin → DecisionLog），不依赖摘要转述，因此放在任务清单之前
        // ——「做什么」要先服从「用户已经拍板什么」。
        var decisions = Decisions.Items;
        var supersededDecisions = Decisions.Superseded;
        if (decisions.Count > 0 || supersededDecisions.Count > 0)
        {
            var decisionBody = new StringBuilder();
            if (decisions.Count > 0)
            {
                decisionBody.Append("以下是用户已经明确回答过的问题（由程序记录，不会随上下文压缩丢失）。")
                    .Append("这些是**结论**，不要再当成待确认事项、不要再问一遍；")
                    .Append("计划、待办与实现方向若与它们冲突，一律以这里为准。\n");
                foreach (var decision in decisions)
                    decisionBody.Append("- ").Append(decision.Question).Append(" → ").Append(decision.Answer).Append('\n');
                decisionBody.Append("若发现某条结论与当前需求确实矛盾，先用 clarify 向用户确认是否变更，不要自行推翻。")
                    .Append("确认变更时，在新结论的 supersedes 里写上被推翻的那条问题原文——")
                    .Append("程序会把它标成已作废，避免两条结论并存。\n");
            }
            if (supersededDecisions.Count > 0)
            {
                decisionBody.Append("以下结论**已被用户后来的决定取代**，不再有效；不要据此继续，也不要再问一遍：\n");
                foreach (var old in supersededDecisions)
                    decisionBody.Append("- ").Append(old.Question).Append(" → ").Append(old.Answer).Append('\n');
            }
            decisionBody.Append(VolatileSectionNote("clarify / ask_questions 的回答"));
            sections.Add(new SystemPromptSection("用户已确认的决策（不可推翻）", decisionBody.ToString()));
        }

        // 执行计划：每轮都看得到，不依赖压缩。放在决策之后、清单之前——
        // 「计划是什么」先于「当前排到哪一步」。没有这一节时，压缩一次计划正文就没了，
        // 模型只能拿「用户最近一句指令」+ 清单重新推断范围，于是把走过的步骤又问一遍。
        if (Decisions.CurrentPlan is { } plan)
        {
            var planBody = new StringBuilder();
            // 措辞跟着**来源**走，不跟着「有没有记录」走：show_intent 默认不阻塞后，计划在展示时就记下了，
            // 但用户并没有做选择。把「已展示」说成「已确认」，等于替用户拍板——
            // 实测会话 20261126-214748 的确认框阻塞了 868.9 秒（占整场 43%），用户根本不在场。
            planBody.Append(plan.Confirmed
                ? "用户在 show_intent 里已经确认了这份计划（由程序记录，不会随上下文压缩丢失）：\n"
                : "用户在 show_intent 里已经看到了这份计划，**尚未逐条确认**（由程序记录，不会随上下文压缩丢失）：\n");
            // 总目标与当前步骤分开列：用户中途说「先找到 X」是**子步骤**，不是换了目标。
            // 只写 understanding 时，模型的措辞一旦窄化，主任务就会从上下文里整段消失
            // （实测会话 20261116-075936：目标从「用 rea 逆向 EXE」变成「只做定位，不做别的」）。
            if (!string.IsNullOrWhiteSpace(plan.Objective))
                planBody.Append("- 总目标：").Append(plan.Objective).Append('\n');
            if (!string.IsNullOrWhiteSpace(plan.Understanding))
                planBody.Append("- 当前步骤：").Append(plan.Understanding).Append('\n');
            planBody.Append("- 计划：").Append(plan.Plan).Append('\n');
            planBody.Append("**按这份计划继续执行，不要再就计划本身发问**（例如「这几步还要不要做」）。")
                .Append("只有出现与计划冲突的新信息（用户改了范围、侦察发现计划前提不成立）时才停下确认，")
                .Append("并说明是哪一条新信息推翻了计划的哪一步。\n");
            if (!plan.Confirmed)
                planBody.Append("这份计划**还没得到用户点头**：用户随时可能用一句话改方向。")
                    .Append("收到用户的新要求时以新要求为准，不要拿这份计划去驳用户；")
                    .Append("需要用户拍板的事（不可逆操作、范围不明确）照常用 clarify 问，别把「我已经展示过」当成「用户同意了」。\n");
            if (!string.IsNullOrWhiteSpace(plan.Objective)
                && !string.Equals(plan.Objective, plan.Understanding, StringComparison.Ordinal))
                planBody.Append("「当前步骤」只是总目标的一步：这一步做完要回到总目标继续，")
                    .Append("不要在交付、汇报或后续计划里把任务描述成只有这一步。\n");
            planBody.Append(VolatileSectionNote("用户确认过的执行计划"));
            sections.Add(new SystemPromptSection(ConfirmPlanSectionName, planBody.ToString()));
        }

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
                    "completed" => "[v]",
                    "in_progress" => "[>]",
                    _ => "[ ]",
                };
                todoBody.Append($"- {mark} {i + 1}. {todoItems[i].Content}\n");
            }
            todoBody.Append("不要重复做已标 [v] 的步骤；单项状态变化用 todo_mark（target 传序号或内容片段），"
                + "只有增删条目或调整顺序才用 todo_write 重传整表。\n");
            todoBody.Append(VolatileSectionNote("最近一次 todo_write / todo_mark 的结果"));
            sections.Add(new SystemPromptSection("当前任务清单", todoBody.ToString()));
        }

        sections.Add(new SystemPromptSection(TempScriptSectionName,
            BuildTempScriptSection(TempRoot)));

        return sections;
    }

    /// <summary>【临时脚本规范】分节名。改名时 E2E 3.295 会失败。</summary>
    internal const string TempScriptSectionName = "临时脚本规范（重要）";

    /// <summary>
    /// 【临时脚本规范】分节正文。**纯函数**，供 E2E 直接断言。
    ///
    /// 必须点明「成品不在此列」：这一节原本只说「绝对禁止写到项目根目录」，与【工作目录】分节
    /// 新增的「成品默认写项目根」直接打架。两条都在同一份系统提示里，模型只好自己挑一条——
    /// 挑错就把交付物塞进临时目录，而临时目录程序退出即清空（会话 20261126-135729 的 docx
    /// 之所以没落在项目根，正是「成品放哪」从未被程序定义过）。
    /// </summary>
    internal static string BuildTempScriptSection(string tempRoot) =>
        $"任务中需要临时脚本/批处理/中间产物（如 .ps1/.bat/.cmd/.sh/.py 及抓帧图片等）时，一律写入临时目录 {tempRoot}"
        + "（可先 read_file/write_file 操作该目录下的文件；目录不存在会自动创建，写入该目录不会弹确认），"
        + "绝对禁止写到项目根目录或源代码目录里污染项目"
        + $"（**成品/交付物不在此列**——成品默认写项目根，中间脚手架留在临时目录即可，见【{WorkingDirectorySectionName}】分节）。"
        + $"执行命令如需产出文件（如 ffmpeg 输出图片），输出路径也用 {tempRoot} 下的绝对路径。"
        + "批处理（.bat/.cmd）一律用 write_file / edit_file 写（落盘会自动转 CRLF），不要用 shell 的 echo/重定向拼；"
        + "cmd 按系统 GBK 解码，脚本里有中文注释或路径时可能在开头加一行 `chcp 65001 >nul` 或直接用英文注释。"
        + "临时文件用完即删（delete_file）；程序退出时会自动清空整个临时目录。"
        + "若用户明确要求保存到项目某处，才按用户要求放置。";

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

    /// <summary>
    /// 易变分节（任务清单 / 已确认决策）末尾的固定说明：告诉模型轮内以工具结果为准。
    /// 文案不随内容变化，放进分节不影响缓存。
    /// </summary>
    internal static string VolatileSectionNote(string source)
        => $"本节在每轮结束时刷新；轮内若有更新，以{source}为准。";

    /// <summary>轮内易变分节的延迟刷新标记（见 <see cref="RefreshVolatileSystemPrompt"/>）。</summary>
    private readonly SystemPromptRefresh _promptRefresh = new();

    /// <summary>
    /// 任务清单 / 已确认决策变化后刷新系统提示：空闲时立即重建，**轮内只记一笔、轮末统一重建**。
    ///
    /// 为什么不在轮内立即重建：系统提示是请求的第一条消息，它一变，其后整段历史的前缀缓存全部失效。
    /// 实测有 todo 更新的轮次缓存命中率 74.1%，没有的 82.3%——一轮里每次 todo_write 都在让
    /// 几万 token 的历史重新计费。轮内模型看得到 todo_write 的参数与 clarify 的回答（就在工具调用里），
    /// 分节末尾的 <see cref="VolatileSectionNote"/> 也写明了轮内以工具结果为准，不会被旧分节误导。
    /// 中途压缩（整段历史本来就要换掉）与轮末各冲刷一次，见 <see cref="FlushDeferredSystemPrompt"/>。
    /// </summary>
    private void RefreshVolatileSystemPrompt()
    {
        if (_promptRefresh.Request(Volatile.Read(ref _inTurn) == 1))
            RebuildSystemPrompt();
    }

    /// <summary>有延迟中的刷新就立即重建系统提示（轮末、压缩前调用）。</summary>
    private void FlushDeferredSystemPrompt()
    {
        if (_promptRefresh.TakePending())
            RebuildSystemPrompt();
    }

    private ChatMessageContent BuildSystemMessage()
    {
        // 任何一次完整重建都已带上最新状态，延迟中的刷新随之作废。
        _promptRefresh.Clear();
        var sections = BuildSystemPromptSections();

        var changed = DiffSystemPromptSections(_lastPromptSections, sections);
        if (changed.Count > 0)
        {
            var line = $"[系统提示] 分节已更新: {string.Join("、", changed)}";
            // 轮内重建（todo_write / 决策 / clarify 的 OnChanged 回调）发生在一次工具调用的
            // 开始行与完成行**之间**，直接打到终端会把这条工具记录劈成两半
            // （实测截图：todo 清单 → 「[系统提示] 分节已更新」→ 「v 更新任务清单」）。
            // 这类变化是给排查用的，轮内只记 --debug settings；终端提示留给用户命令
            // （/add-dir、/output-style、/mcp …）触发的重建。
            if (Volatile.Read(ref _inTurn) == 1)
                DebugLog.Write(DebugLog.Category.Settings, line);
            else
                Console.WriteLine(CommandOutput.Hint(line));
        }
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

    /// <summary>估算整个历史（含系统提示）的原始单位量（按字符，未校准）。会话请求头记的是这个口径。</summary>
    private long EstimateHistoryTokens() => ContextEstimator.History(_history);

    /// <summary>
    /// 「估算单位 → 真实 token」校准（见 <see cref="ContextCalibration"/>）：每次主对话请求后由
    /// <c>AgentService.Conversation.cs</c> 用网关返回的 prompt_tokens 更新。
    /// </summary>
    private readonly ContextCalibration _contextCalibration = new();

    /// <summary>
    /// 会话级摘要熔断（见 <see cref="CompactionBreaker"/>）：摘要请求连续失败后一段时间内
    /// 压缩只做结构性折叠，不再每轮赔一次几十秒的网关超时。
    /// </summary>
    private readonly CompactionBreaker _compactionBreaker = new();

    /// <summary>上一次提示过的熔断期（见 <see cref="CompactionBreaker.OpenUntil"/>）：每段熔断只提示一次。</summary>
    private DateTime _breakerNotifiedAt;

    /// <summary>
    /// 校准后的上下文用量（≈ 真实 token）。压缩触发、中途压缩预检、/status 与状态栏都用这个口径；
    /// 还没有真实用量或刚换了模型时等于原始估算。
    /// </summary>
    private long EstimateContextTokens() => _contextCalibration.ToTokens(EstimateHistoryTokens(), CurrentModel);

    /// <summary>
    /// 上下文用量快照。<paramref name="Calibrated"/> 为真表示 <paramref name="Used"/> 已按网关真实
    /// <c>prompt_tokens</c> 折算成 token（与 <paramref name="Limit"/> 同口径）；为假时是按字符的原始估算单位。
    /// 两个口径能差一倍以上，显示时必须区分，否则「80% 了要不要压」会被读成另一回事。
    /// </summary>
    public readonly record struct ContextUsage(long Used, int Limit, int Messages, bool Calibrated = false)
    {
        /// <summary>占阈值的百分比（Limit&lt;=0 时为 0）。只在 <see cref="Calibrated"/> 为真时可直接与阈值比较。</summary>
        public double Percent => Limit > 0 ? Used * 100.0 / Limit : 0;
    }

    /// <summary>当前上下文用量估算（历史消息 + 系统提示，不含本轮尚未发出的内容）。</summary>
    public ContextUsage GetContextUsage()
    {
        EnsureHistoryInitialized();
        return new ContextUsage(EstimateContextTokens(), _settings.MaxContextTokens,
            Math.Max(0, _history.Count - 1), _contextCalibration.RatioFor(CurrentModel) is not null);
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
        return ApplyCalibration(
            SummarizeContext(_history, toolDefs, toolCount, _settings.MaxContextTokens),
            _contextCalibration, CurrentModel);
    }

    /// <summary>
    /// 把分类明细换算成与 <see cref="AgentSettings.MaxContextTokens"/> 同一口径（校准后 token）。
    /// </summary>
    /// <remarks>
    /// 为什么必须有这一步：压缩阈值比的是**校准后**的数，而 <see cref="SummarizeContext"/> 给的是
    /// 按字符累加的原始单位，两者能差一倍以上。实测会话 20261125-142447 末步 153,886 单位 /
    /// 120,000 阈值——/context 会显示 128%「已超限」，读者据此会以为压缩没起作用；
    /// 校准后其实约 86K = 72%，不压是对的。分类明细的用途恰恰是「要不要压缩、该压哪一类」，
    /// 合计与阈值口径不一致，这个判断就永远算错。
    /// 还没有真实用量样本时（首轮、刚换模型）原样返回——那是估算值，不能冒充校准值。
    /// </remarks>
    internal static ContextReport.Report ApplyCalibration(
        ContextReport.Report report, ContextCalibration calibration, string? model)
    {
        if (calibration.RatioFor(model) is null) return report;
        var segments = report.Segments
            .Select(s => s with { Units = calibration.ToTokens(s.Units, model) })
            .ToList();
        return new ContextReport.Report(segments, report.Limit, report.Messages, Calibrated: true);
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
        foreach (var plugin in _tools.Plugins)
        {
            foreach (var fn in plugin)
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

    /// <summary>
    /// 单行上下文用量描述（/status、/compact 与每轮结束后的提示共用）。纯格式化，便于测试。
    /// 单位名随口径变：校准后的数是 token（与阈值同口径，百分比才有「离压缩还有多远」的含义），
    /// 未校准时是原始估算单位——两者混着写，读者会把「128%」当成真的超限。
    /// </summary>
    public static string FormatContextUsage(ContextUsage usage)
    {
        var used = usage.Used.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        var unit = usage.Calibrated ? "token" : "单位";
        return usage.Limit > 0
            ? $"上下文约 {used} / {usage.Limit.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} {unit}"
              + $"（{usage.Percent.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)}%），历史 {usage.Messages} 条"
            : $"上下文约 {used} {unit}（未设阈值），历史 {usage.Messages} 条";
    }
}

/// <summary>
/// 系统提示的延迟刷新标记：轮内的刷新请求只置位，由轮末 / 压缩前统一取走。
/// 纯逻辑、线程安全（todo_write 等回调可能在并行工具批次的线程上触发），主 Agent 与 E2E 共用。
/// </summary>
internal sealed class SystemPromptRefresh
{
    private int _pending;

    /// <summary>登记一次刷新请求。返回 true 表示应立即重建（不在轮内）；轮内只置位并返回 false。</summary>
    public bool Request(bool inTurn)
    {
        if (!inTurn) return true;
        Interlocked.Exchange(ref _pending, 1);
        return false;
    }

    /// <summary>是否有延迟中的刷新（只读，不取走）。</summary>
    public bool IsPending => Volatile.Read(ref _pending) == 1;

    /// <summary>取走延迟中的刷新：有则返回 true 并清除标记。</summary>
    public bool TakePending() => Interlocked.Exchange(ref _pending, 0) == 1;

    /// <summary>已经完整重建过，丢弃延迟中的刷新。</summary>
    public void Clear() => Interlocked.Exchange(ref _pending, 0);
}
