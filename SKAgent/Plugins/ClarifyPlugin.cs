using System.ComponentModel;
using System.Text;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 意图澄清插件：向主 Agent 暴露 clarify 函数。
/// 当用户表达不标准、或即将执行高代价/破坏性操作而对意图不确定时，模型可调用 clarify：
///   - 把模型理解到的用户意图列出来（列表本身即“整理并输出理解”）；
///   - 附带编号选项让用户选择（复用 <see cref="Prompt.AskChoice"/>，末尾自动带「沟通讨论」）；
///   - 非交互（管道/CI）下直接返回默认选项，不挂起。
/// 对标 Claude Code 中“我理解你指的是……，对吗？”的确认式交互。
/// </summary>
public sealed class ClarifyPlugin
{
    /// <summary>
    /// 用户已拍板的决策登记簿（与主 Agent 共用同一实例）。
    /// 答案只出现在工具结果里是不够的：结果会随压缩被摘要改写，实测会话 20261112-083427
    /// 里用户明确否掉的定时任务方案在 14 份摘要中全部丢失，模型最后照着旧结论实现了它。
    /// 详见 <see cref="DecisionLog"/>。
    /// </summary>
    private readonly DecisionLog? _decisions;

    /// <summary>
    /// 本轮叫停信号（与主循环共用同一实例）：用户选「沟通讨论」或取消时置位，
    /// 主工具循环据此在**当前工具批之后**结束整轮，而不是再问一次模型。
    /// 只返回一句「请停下」的回执是不行的——实测会话 20261115-175629 里模型拿到回执后
    /// 继续侦察并改动了两处文件。无参构造（E2E / 子代理）时为 null，行为与旧版一致。
    /// </summary>
    private readonly TurnStopSignal? _stop;

    public ClarifyPlugin() : this(null) { }

    public ClarifyPlugin(DecisionLog? decisions) : this(decisions, null) { }

    public ClarifyPlugin(DecisionLog? decisions, TurnStopSignal? stop)
    {
        _decisions = decisions;
        _stop = stop;
    }

    /// <summary>
    /// 向用户确认意图。调用前先在心里整理好对用户输入的理解，把「最可能的几种理解」作为选项；
    /// 用户选中的那一项会作为结果返回。若用户选择「沟通讨论」，则说明理解有分歧，
    /// 应当停止当前操作、用对话澄清后再继续。
    /// </summary>
    [Tool("clarify")]
    [ToolContract("向用户提问确认（打断）",
        "需求不确定时必须先问再动手，不要靠猜。下列情形都要调用：要读/要改的目标文件或目录不唯一、没指定（**成品的保存路径不在此列**——成品默认写项目根，见系统提示【工作目录】分节，没指定就直接按默认写，不要为此问一句）；关键参数（字段含义、格式、范围、数量）缺失且无法从上下文推断；同一句话存在 2 种以上相互冲突的解读、做法完全不同；即将执行不可逆或高代价操作（删除/覆盖/批量替换/推送/迁移）而目标范围不确定；需求里出现「自动 / 定时 / 超时 / 超期 / 一段时间后 / 过期」这类时间驱动语义，却没说明由谁触发、什么时候写、写进哪里。",
        "候选写成 3~6 个带编号的理解，一次只问一个最关键的问题，不要抛一串开放式问题；能自己判断的琐碎细节不要问。时间驱动的需求要把「要不要做定时任务 / 后台服务」本身作为一个候选问清楚，因为猜错的代价是交付一个永远不生效的功能。**页面结构 / 列表布局 / 文档格式 / 目录组织这类排版类选择，给每个候选填 preview**：用等宽 ASCII 字符画出选了这个会长什么样（多行 \\n 分隔，画框用 +-|，≤16 行、每行 ≤40 列，不要用全角字符和制表符）——用户看框图比读文字快得多；非排版类选择留空。")]
    [Description("需求不确定时向用户确认意图（会打断当前操作）：把你的几种理解列成编号选项让用户选择，并返回用户的选择。要读/要改的目标路径不唯一（成品的保存路径不算，它有默认值）、关键参数缺失、存在多种冲突解读、即将执行不可逆/高代价操作而范围不确定、或需求里出现「自动 / 定时 / 超时 / 超期 / 一段时间后 / 过期」这类时间驱动语义却没说清由谁触发（这直接决定要不要做定时任务/后台服务，猜错会交付一个永远不生效的功能）时，必须先调用它确认，不要靠猜继续执行。")]
    public string Clarify(
        [Description("你对用户意图的理解（一句话，会展示给用户确认）")] string question,
        [Description("候选理解选项（3~6 个，用户从这些里选；第一个为最可能）。每项可写纯字符串，也可写成 {title, description, preview} 对象：title 是标题，description 是补充说明，preview 是排版示意（见工具说明）")] IReadOnlyList<OptionSpec> options,
        [Description("可选：本次结论**推翻**了此前哪几条已拍板结论（写被取代那条问题的原文）。用户明确改主意、说「之前那个决定不算了」「改成……」时填；没推翻任何东西就留空。程序会把旧结论标成已作废，不再作为有效约束注入，避免两条互相矛盾的结论并存。")] IReadOnlyList<string>? supersedes = null)
    {
        var opts = options ?? Array.Empty<OptionSpec>();
        if (opts.Count == 0)
            opts = new[] { new OptionSpec("是的，就是这个意思"), new OptionSpec("不是，我想表达的是别的") };

        // 复用统一选择器：栏模式走 TerminalUi 模态（输入线程路由按键），非交互返回默认项。
        // addCustom：候选都不对时用户可以直接敲一句自己的说法，别逼他只在前几项里挑。
        var result = Prompt.AskChoice(
            $"我理解你是想：\n  {question}\n请确认（可↑↓选择后回车，或直接按数字）：",
            opts,
            defaultIndex: 0,
            multiSelect: false,
            addDiscuss: true,
            addCustom: true);

        switch (LatchAskStop(result, _stop, "向用户提问"))
        {
            case AskStop.Cancel:
                return "用户取消了确认。请停止当前操作，回到对话，询问用户想做什么。";
            case AskStop.Discuss:
                return "用户选择了「沟通讨论」：说明我对意图的理解可能有误。请停止当前操作，直接与用户对话澄清，不要继续执行，不要重复提问。";
        }

        // 真正的选项选中时以选项为准；停在自定义行提交（Selections 为空、SingleIndex 是 -1 哨兵）
        // 时用用户自己敲的那句——若按取消处理，会把辛苦敲的答案整个丢掉（「无法打字」的下一环）。
        var custom = result.CustomText;
        var idx = result.SingleIndex;
        var fromCustom = !(idx >= 0 && idx < opts.Count);
        var answer = fromCustom
            ? (string.IsNullOrWhiteSpace(custom) ? null : custom!.Trim())
            : opts[idx].Title;
        if (answer is null)
            return "用户取消了确认。请停止当前操作，回到对话，询问用户想做什么。";

        // 记录到决策簿：这是「用户拍板了什么」的确定性载体，压缩后仍会重新注入。
        // supersedes 让「改主意」显式生效：旧结论标成作废，不再与这条并存。
        _decisions?.Record(question, answer, supersedes);

        var sb = new StringBuilder();
        if (fromCustom)
        {
            sb.Append("用户没有选候选项，而是自己写明了意图：").Append(answer)
              .Append("。（以此为准，不要按候选里的理解继续）");
            return sb.ToString();
        }
        sb.Append("用户确认了意图：").Append(answer).Append('。');
        if (idx > 0)
        {
            sb.Append("（注意：用户没有选第一个选项，说明理解有偏差，请按用户选择的这个理解继续）");
        }
        return sb.ToString();
    }

    /// <summary>
    /// 一次问多道题：逐题作答、每题独立单选/多选，全部答完一次性返回。
    /// 单题场景用上面的 <see cref="Clarify"/> 即可；确实有好几个问题卡住进度时用这个，
    /// 不要连着调用多次单题询问（每次都要用户重新进入选择器，体验很差）。
    /// </summary>
    [Tool("ask_questions")]
    [ToolContract("向用户提问确认（打断，一次多题）",
        "需要用户回答多个问题时用它一次问完，不要连着调用多次 clarify。每道题独立设置是否多选；候选要写成完整可执行的说法，不要用「其它」这类空选项。页面结构 / 列表布局 / 文档格式 / 目录组织这类排版类题目，给每个候选填 preview（等宽 ASCII 框图，多行 \\n 分隔，画框用 +-|，≤16 行、每行 ≤40 列，不要用全角字符）——用户看框图比读文字快；非排版类留空。用户取消或选择「沟通讨论」时必须停下当前操作，先与用户对话。",
        "最多 5 道题、每题 2~6 个候选，一次只问真正卡住进度的问题；能自己判断的琐碎细节不要问，也不要为了凑数把一个问题拆成好几道。")]
    [Description("一次向用户提出多道选择题（逐题作答，每题可独立单选/多选），返回用户对每一题的选择。当同一次确认里有好几个互相独立的点需要用户定夺（例如：目标范围、是否多选、要不要一并处理）时用它，而不是连续多次调用 clarify。有题目被取消或选了「沟通讨论」时会说明是第几题，此时必须停止当前操作、回到对话。")]
    public string AskQuestions(
        [Description("要问的题目列表（1~5 道），按顺序逐个作答")] IReadOnlyList<QuestionSpec> questions)
    {
        var specs = (questions ?? Array.Empty<QuestionSpec>())
            .Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Prompt))
            .Take(MaxQuestions)
            .ToList();

        if (specs.Count == 0)
            return "没有可提问的题目（questions 为空或每条都缺 prompt）。请直接用对话询问用户，不要重复调用本工具。";

        var normalized = specs
            .Select(s => new ChoiceQuestion(
                s.Prompt, s.Options ?? new List<OptionSpec>(), s.MultiSelect, s.DefaultIndex, s.AddDiscuss,
                title: null, addCustom: s.AddCustom).Normalize())
            .ToList();

        // 栏模式走 TerminalUi 多问题模态（唯一输入线程路由按键）；非栏交互终端退化为逐题选择器；
        // 非交互（管道/CI）按每题默认项直接返回，不挂起。
        var answers = Prompt.AskQuestions(normalized);
        // 取消 / 「沟通讨论」都在这里叫停整轮：回执只是文字，模型完全可以无视。
        LatchAskStop(answers, _stop, "向用户提问");

        var sb = new StringBuilder();
        // 已作答的题（问题 + 答案 + 取代声明）：正常走完全部题目时写进决策簿，取消/沟通讨论不写。
        var answered = new List<(string Question, string Answer, IReadOnlyList<string>? Supersedes)>();

        void AppendAnswered(int count)
        {
            for (var i = 0; i < count && i < normalized.Count; i++)
            {
                sb.Append(' ').Append(i + 1).Append(". ").Append(normalized[i].Prompt).Append(" → ");
                var r = answers[i];
                var picked = r.Selections
                    .Where(idx => idx >= 0 && idx < normalized[i].Options.Count)
                    .Select(idx => normalized[i].Options[idx].Title)
                    .ToList();
                if (r.CustomText is { Length: > 0 } custom)
                    picked.Add(custom);
                var answer = r.IsDiscuss
                    ? ChoiceResult.DiscussLabel
                    : picked.Count == 0 ? "（未选择，按默认继续）" : string.Join("、", picked);
                sb.Append(answer);
                sb.Append('\n');
                answered.Add((normalized[i].Prompt, answer, specs[i].Supersedes));
            }
        }

        if (answers.IsCancel)
        {
            var k = Math.Clamp(answers.CancelIndex, 0, normalized.Count - 1);
            LatchAskStop(answers, _stop, "向用户提问");
            sb.Append("用户在第 ").Append(k + 1).Append(" 题取消了作答：").Append(normalized[k].Prompt).Append('\n');
            if (answers.Count > 0)
            {
                sb.Append("此前已作答的问题：\n");
                AppendAnswered(answers.Count);
            }
            sb.Append("请停止当前操作，回到对话，询问用户想做什么。");
            return sb.ToString();
        }

        if (answers.IsDiscuss)
        {
            var k = Math.Clamp(answers.DiscussIndex, 0, normalized.Count - 1);
            sb.Append("用户在第 ").Append(k + 1).Append(" 题选择了「").Append(ChoiceResult.DiscussLabel).Append("」：")
              .Append(normalized[k].Prompt).Append('\n');
            if (answers.Count > 0)
            {
                sb.Append("此前已作答的问题：\n");
                AppendAnswered(answers.Count);
            }
            sb.Append("说明我对需求的理解可能有误。请停止当前操作，直接与用户对话澄清，不要继续执行，不要重复提问。");
            return sb.ToString();
        }

        sb.Append("用户回答了全部 ").Append(answers.Count).Append(" 个问题：\n");
        AppendAnswered(answers.Count);
        sb.Append("请按用户的选择继续执行；某个答案与你的理解不一致时，以用户的选择为准。");

        // 全部答完才记账：取消 / 沟通讨论意味着「用户还没给出结论」，写进决策簿会与事实相反。
        if (_decisions is not null)
            foreach (var (question, answer, supersedes) in answered)
                _decisions.Record(question, answer, supersedes);

        return sb.ToString();
    }

    /// <summary>一次最多问几道题：超过这个数用户就会开始乱选，宁可分两轮问。</summary>
    private const int MaxQuestions = 5;

    /// <summary>提问的结果：用户答完了，还是叫停了本轮（取消 / 「沟通讨论」）。</summary>
    internal enum AskStop
    {
        /// <summary>正常作答（或没有题目），继续按答案走。</summary>
        None,
        /// <summary>用户按 Esc 取消：本轮停止，回到对话。</summary>
        Cancel,
        /// <summary>用户选了「沟通讨论」：理解有偏差，本轮停止，先对话澄清。</summary>
        Discuss,
    }

    /// <summary>
    /// 提问结果 → 是否叫停本轮，顺带置位共享信号（纯逻辑，供两个工具与 E2E 共用）。
    /// 提问是本轮里最典型的「用户要说话」时刻：把回执交给模型后继续跑，就等于替用户回答了
    /// 「先别动，我要讨论」——实测会话 20261115-175629 里 clarify 选了「沟通讨论」，
    /// 模型照样侦察并改了两个文件。
    /// </summary>
    internal static AskStop LatchAskStop(in ChoiceAnswers answers, TurnStopSignal? stop, string where)
    {
        if (answers.IsCancel)
        {
            stop?.Cancel(where);
            return AskStop.Cancel;
        }
        if (answers.IsDiscuss)
        {
            stop?.Discuss(where);
            return AskStop.Discuss;
        }
        return AskStop.None;
    }

    /// <inheritdoc cref="LatchAskStop(in ChoiceAnswers, TurnStopSignal?, string)"/>
    internal static AskStop LatchAskStop(ChoiceResult result, TurnStopSignal? stop, string where)
        => LatchAskStop(ChoiceAnswers.Single(result), stop, where);

    /// <summary>ask_questions 的一道题（模型按 JSON 数组传进来）。</summary>
    public sealed class QuestionSpec
    {
        [Description("题目文本：一句话说清你要用户定夺的是什么（会连同「问题 i/n」一起展示）")]
        public string Prompt { get; set; } = "";

        [Description("候选答案（2~6 个，写成用户能直接看懂并确认的完整说法；不要在选项里写「其它」）。每项可写纯字符串，也可写成 {title, description, preview} 对象；排版类选择（页面结构/列表布局/文档格式/目录组织）给每个候选填 preview：等宽 ASCII 框图，≤16 行、每行 ≤40 列")]
        public List<OptionSpec>? Options { get; set; }

        [Description("该题是否多选：true 时空格勾选多项、回车提交；false 时选一项直接提交")]
        public bool MultiSelect { get; set; }

        [Description("默认高亮第几个候选（0 基，即第一个；留 0 即可）")]
        public int DefaultIndex { get; set; }

        [Description("该题末尾是否追加「沟通讨论」选项：用户选它表示你的理解有误、需要先对话澄清")]
        public bool AddDiscuss { get; set; }

        [Description("该题末尾是否追加「输入自定义回答」选项（用户可直接敲一句自己的答案）；多选题默认开启")]
        public bool AddCustom { get; set; }

        [Description("可选：本题的结论推翻了哪几条此前已拍板结论（写被取代那条问题的原文）。用户改主意时填，没推翻就留空；程序会把旧结论标成已作废，避免两条矛盾结论并存")]
        public List<string>? Supersedes { get; set; }
    }
}
