using System.ComponentModel;
using System.Text;
using SKAgent.Llm;
using SKAgent.Core;

namespace SKAgent.Plugins;

/// <summary>
/// 意图展示插件：向主 Agent 暴露 show_intent 函数。
///
/// 对标 Claude Code 的核心习惯「动手前先把理解到的意图整理并展示出来」：
/// 模型收到任务后先调用 show_intent，把「理解到的任务目标 / 可复用的现成资源 / 执行计划」
/// 打印到终端，让用户一眼看到 Agent 打算怎么做。默认**不阻塞**执行（展示完继续按计划走），
/// 用户看到理解有偏差可随时输入纠正；唯一例外见下一节。
///
/// 与 ClarifyPlugin.clarify 的分工：
///   - clarify：真歧义 / 高代价破坏性操作前**打断**确认（用户必须作答才继续）；
///   - show_intent：常态任务动作开始前的展示（打印即继续，不等确认）；但 <c>executor</c>
///     声明为 <see cref="ExecutorKind.NewBackground"/>（本项目要新建定时任务 / 后台服务）时转为
///     **阻塞确认**，用户同意后才继续。
///
/// 关于「展示完就继续」为什么是默认（实测会话 20261126-214748）：旧实现在每次展示之后都弹
/// 「这份计划可以吗」，而 <c>SKAgent.md</c> 承诺的是「默认不等待确认」。那一框在真实会话里
/// 阻塞了 868.9 秒——占整场 43% 的墙钟时间，用户并没有在看。三选项（按计划做 / 只读侦察 /
/// 先别动）并没有消失，它们变成了「用户临时改主意」时的语言：用户开口，主循环把他的话
/// 注入当前轮（<see cref="PendingUserInput"/> 只在开口的当口提示模型按新要求走）。
/// 计划**仍然**在展示时落盘（标成「已展示、未确认」），压缩后仍能还原——记录的目的是
/// 跨压缩存活，不是逼用户点头。
///
/// 关于 <c>rules</c>（业务规则与执行者）：这是从真实事故反推出来的必备项——模型曾把一个
/// 「超过 30 天无跟进就自动入公海」的时间驱动规则，当成一次查询条件实现，交付了 7 个页面/接口
/// 却没有任何写入者与触发者，功能永远不生效，而页面文案还写着「自动进入公海」。根因是拆任务时
/// 按**产物**（页面/接口/弹窗）拆，而不是按**规则 → 状态 → 迁移 → 执行者**拆。这一项把
/// 「每条规则由谁在何时写进哪里」变成计划里必须显式说出来的内容；纯查询时计算的规则也要写明
/// 「仅查询时计算、不落库」，否则模型会默认「页面上看着对就等于做完了」。
///
/// 关于 <c>executor</c>（闭集声明）：上面那套「规则 → 状态 → 迁移 → 执行者」的最后一问
/// 「由谁执行」，以前靠程序对 <c>rules</c> / <c>plan</c> 做关键词推断来决定**要不要弹阻塞确认框**。
/// 关键词法两边都不可靠：放宽会误报（实测会话 20261116-230022，rules 写「不涉及业务状态与定时执行者」，
/// 程序却弹「计划里要新建执行者」），收紧会漏报。现在改成让模型用一个**必填闭集**自己声明，
/// 程序只做枚举相等比较——确定性、零 NLP。关键词推断只保留在**不阻塞**的软提醒与请求前 nudge 里。
/// </summary>
public sealed class IntentionPlugin
{
    /// <summary>
    /// 执行者确认里选「沟通讨论」时的回执（与 2 号选项同一处置：停下讨论）。
    /// 注意：执行者框已改为 <c>addDiscuss: false</c>（3 号「先别动，我要讨论」就是它），
    /// 这条常量只留给**会话回放**识别历史会话里的旧回执，不再由本插件产生。
    /// </summary>
    internal const string DiscussExecutorMessage =
        "用户选择「沟通讨论」：说明计划里的执行者安排还有分歧。请停止执行，直接与用户对话澄清「要不要真的新建定时任务 / 后台服务」，不要继续动手，也不要重复提问。";

    /// <summary>
    /// 本会话内用户对「执行者方案」已经做过的决定。一旦有结论，后续 <c>show_intent</c> **不再弹同一个确认框**
    /// ——工具契约里写的是「不会就同一件事再问第二次」，但旧实现没有任何跨调用记忆，
    /// 实测会话 20261112-065900 里同一个问题被问了三次（clarify 一次、执行者确认两次），
    /// 用户的原话反馈就是「一直询问定时任务的事」。
    /// </summary>
    private ExecutorDecision _executorDecision = ExecutorDecision.None;

    /// <summary>
    /// 用户经 clarify / ask_questions 已拍板的结论（与 ClarifyPlugin 共用同一实例）。
    /// 结论里已经说清了执行者（「定时任务在其他项目中」「仅查询时计算」…）时，执行者确认框就是
    /// 同一个问题的第二遍。无参构造（E2E）时为 null，行为与旧版一致。
    /// </summary>
    private readonly DecisionLog? _decisions;

    /// <summary>选「先别动」那一刻最后一条方案级结论；之后出现新结论说明讨论已有结果。</summary>
    private DecisionLog.Decision? _planDecisionAtStop;

    /// <summary>
    /// 本轮叫停信号（与主循环共用同一实例）：用户选「先别动 / 沟通讨论」或取消时置位。
    /// 上面那些「请停止执行」的回执只是给模型看的文字，模型可以无视——实测会话 20261115-175629
    /// 里用户选「先别动，我要讨论」之后模型继续侦察并改了两个文件。无参构造（E2E）时为 null。
    /// </summary>
    private readonly TurnStopSignal? _stop;

    /// <summary>
    /// 工具策略（与主循环、文件插件共用同一实例）：用户在确认框里选「只读侦察」时，
    /// 由这里**在程序侧**置位 <see cref="ToolPolicy.TurnReadOnly"/>;
    /// 只回一句「不要修改任何文件」拦不住模型，下一批工具照样会写。
    /// 策略实例由 <see cref="AgentService"/> 构造时创建（晚于本插件），因此用属性注入；
    /// 无参构造 / 未注入（E2E、子代理）时为 null，行为退回「只回一句提示」。
    /// </summary>
    internal ToolPolicy? Policy { get; set; }

    /// <summary>
    /// 此刻用户是否已经在输入栏里说了话但还没被注入（主循环在下一步才取）。
    ///
    /// 默认不阻塞之后，「用户看着计划就开口了」是常态而不是例外：这行字比计划更新，
    /// 必须按它走。程序只**看**不取——那条消息随后由主循环按正常路径注入历史，
    /// 这里若抢先取走，用户的话就会从对话里消失。
    /// 未注入（E2E / 子代理）时为 null，行为与「没人开口」一致。
    /// </summary>
    internal Func<bool>? PendingUserInput { get; set; }

    /// <summary>
    /// 展示计划后要不要弹「这份计划可以吗」的阻塞确认框（<see cref="AgentSettings.PlanConfirmMode"/>）。
    ///
    /// 默认 <c>false</c> = 展示即继续，与 <c>SKAgent.md</c> 的承诺一致；无参构造（E2E / 子代理）
    /// 也走这条默认路径。设为 <c>true</c> 时回到旧行为：三项候选（按计划做 / 只读侦察 / 先别动）
    /// 照旧，只读侦察仍由程序置位本轮只读——这条能力没被删掉，只是不再默认挡在每份计划前面。
    /// </summary>
    internal bool ConfirmEveryPlan { get; set; }

    public IntentionPlugin() { }

    public IntentionPlugin(DecisionLog decisions) : this(decisions, null) { }

    public IntentionPlugin(DecisionLog decisions, TurnStopSignal? stop)
    {
        _decisions = decisions;
        _stop = stop;
    }

    /// <summary>
    /// 用户发来新消息（轮首或执行中插话）。「先别动」只管到用户再开口为止：用户开口就是讨论本身，
    /// 讨论后模型再 show_intent 时应当重新确认，而不是拿旧的「先别动」把它挡回去——
    /// 实测会话 20261113-103258：用户已在对话里说清「定时任务在其他项目中」，show_intent 仍两次
    /// 被「用户此前选择了『先别动』」拒绝，模型只能绕开意图展示继续干。
    /// 「同意」「仅查询」两种结论不清：它们是真正的方案结论，整会话有效。
    /// </summary>
    internal void OnUserMessage()
    {
        if (_executorDecision == ExecutorDecision.Stopped)
            _executorDecision = ExecutorDecision.None;
    }

    /// <summary>
    /// 执行者方案在本会话内的结论。「同意」「仅查询」两种结论整会话有效：用户在同一个任务上已经
    /// 拍过一次板，再弹一次只会让人重复回答同一个问题。真的换了新任务、需要改方案时，
    /// 模型应当用**正文**向用户说明理由，而不是再走一遍确认框。「先别动」例外，见 <see cref="OnUserMessage"/>。
    /// </summary>
    private enum ExecutorDecision
    {
        /// <summary>还没问过，或用户取消了确认（取消不构成结论）。</summary>
        None = 0,
        /// <summary>用户同意按计划新建执行者。</summary>
        Confirmed,
        /// <summary>用户要求改为仅查询时计算、不落库。</summary>
        QueryOnly,
        /// <summary>用户选了「先别动，我要讨论」。</summary>
        Stopped,
    }

    /// <summary>
    /// 解析 <see cref="AgentSettings.PlanConfirmMode"/>（纯函数，供 E2E 直接断言）：
    /// 只有明确写成 <c>ask</c> 才阻塞；其它任何值（含空、拼错、大小写混写外的怪值）都按默认
    /// <c>auto</c> 处理——「没配就是别挡路」，与 <c>SKAgent.md</c> 的承诺一致。
    /// </summary>
    internal static bool PlanConfirmModeIsAsk(string? mode)
        => string.Equals(mode?.Trim(), "ask", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 这一版计划是否要弹「计划里要新建执行者」的确认框。
    ///
    /// 判据只有一条：模型在 <c>show_intent</c> 里把 <c>executor</c> 声明成了
    /// <see cref="ExecutorKind.NewBackground"/>。这是**枚举相等比较**——确定性、零关键词推断。
    /// 旧实现靠对 rules / plan 做关键词推断（<see cref="TimeDrivenNudge"/>），两边都不可靠：
    /// 放宽会误报（实测会话 20261116-230022：「不涉及业务状态与定时执行者」被问「要建定时任务吗」），
    /// 收紧会漏报。单独包一层是为了让 E2E 能按「用户实际会不会看到确认框」断言，
    /// 不必在测试里拼 <c>Prompt.AskChoice</c>。纯函数。
    /// </summary>
    internal static bool NeedsExecutorPrompt(ExecutorKind executor)
        => executor == ExecutorKind.NewBackground;

    /// <summary>
    /// 执行者的闭集声明。**必填**：模型必须为每条计划选一个，程序据此决定要不要阻塞确认。
    ///
    /// 为什么不用关键词推断：判定「这一版计划要不要新建定时任务」需要读懂「不涉及业务状态与
    /// 定时执行者」这类排除句，关键词法要么误报要么漏报。把这个判断交给**已经读懂需求**的模型，
    /// 程序只做枚举相等比较，既确定又不会随词表的增删而漂移。
    ///
    /// 取值顺序即 Schema 里的 enum 顺序（= 值顺序）：从「什么都不涉及」到「要新建执行者」。
    /// </summary>
    public enum ExecutorKind
    {
        /// <summary>本条计划不涉及业务状态变化与时间驱动规则（纯分析 / 纯文档 / 纯前端展示）。</summary>
        None = 0,
        /// <summary>只在查询时计算、不落库（页面上看着是「自动」，其实每次查询现算）。</summary>
        QueryTime = 1,
        /// <summary>由用户操作写入（保存 / 提交）或由手动触发接口写入。</summary>
        UserAction = 2,
        /// <summary>执行者在别的项目 / 系统 / 平台，本项目只提供被调用的接口。</summary>
        External = 3,
        /// <summary>本项目要新建定时任务 / 后台服务 / cron 来做这件事——方案级决定，必须先经用户同意。</summary>
        NewBackground = 4,
    }

    /// <summary>执行者的显示文案（意图树与软提醒共用一串，纯函数）。</summary>
    internal static string ExecutorLabel(ExecutorKind executor) => executor switch
    {
        ExecutorKind.QueryTime => "仅查询时计算、不落库",
        ExecutorKind.UserAction => "用户操作 / 手动触发接口写入",
        ExecutorKind.External => "外部项目 / 外部系统负责调度",
        ExecutorKind.NewBackground => "本项目新建定时任务 / 后台服务",
        _ => "不涉及（没有业务状态变化与时间驱动规则）",
    };

    /// <summary>
    /// <c>executor</c> 声明与 rules / 计划正文矛盾时的**软提醒**（只写进回执文本，不阻塞）。
    ///
    /// 闭集声明把「要不要弹框」变成了确定性判断，但模型可能声明错了：声明 <c>None</c> 却写着
    /// 「每天凌晨跑一次」。这时**不能**再退回关键词推断去阻塞——那正是被替换掉的老毛病
    /// （实测会话 20261116-230022 的误报就出在这里）。所以只把矛盾摆给模型自己核对。
    ///
    /// 判据只有一条：程序按关键词仍认为这版计划要新建执行者 / 含没交代执行者的时间驱动规则
    /// （<see cref="TimeDrivenNudge.NeedsExecutorConfirmation"/>），而模型声明的是「不需要」。
    /// 两种可能都由模型自己判断：要么声明错了（改成 NewBackground），要么正文写毛了（改正文）。
    /// 纯函数，无矛盾返回 null。
    /// </summary>
    internal static string? ExecutorMismatchNote(ExecutorKind executor, string? rules, string? plan)
    {
        if (NeedsExecutorPrompt(executor)) return null;
        if (!TimeDrivenNudge.NeedsExecutorConfirmation(rules, plan)) return null;

        return "注意：你把执行者声明为「" + ExecutorLabel(executor) + "」，但 rules / 计划正文读起来仍像要新建"
            + "定时任务 / 后台服务，或含没有交代执行者的时间驱动规则。二选一改掉：① 确实要在本项目新建执行者 → "
            + "把 executor 改成 NewBackground 重新展示一次（程序会向用户确认）；② 执行者已经定了 → 把正文里"
            + "对应的表述改成与声明一致（写清由谁在何时写入），不要只改这个字段。";
    }

    /// <summary>
    /// 已经有了执行者结论时，把结论写回给模型而不是再问一次（纯函数，供 E2E 直接断言）。
    /// </summary>
    internal static string ExecutorRepeatedMessage(int decision) => decision switch
    {
        1 => "用户已经同意过新建执行者，这件事不需要再确认。按计划继续；如果这次要建的不是同一个执行者，用正文说明即可，不要再走一遍确认。",
        2 => "用户此前已明确选择「仅查询时计算、不落库」，执行者方案已经拍板。不要再弹确认框，也不要在计划里新建定时任务 / 后台服务；"
           + "若确实需要改变方案，在正文里说明理由并等用户明确同意——用户同意后直接按新方案执行即可，不必再调用 show_intent 确认。",
        _ => "用户此前选择了「先别动」，执行者方案还在讨论中。不要再弹确认框——若你已与用户讨论出结论，把结论写进正文后直接执行；"
           + "否则先用正文提问，不要重复展示意图。",
    };

    /// <summary>「计划里要新建执行者」确认框的选项（不追加「沟通讨论」，3 号已经是它）。</summary>
    internal static readonly IReadOnlyList<string> ExecutorOptions =
    [
        "按这个计划做（含新建定时任务 / 后台服务）",
        "改为仅查询时计算、不落库（我改完 rules 重新展示一次）",
        "先别动，我要讨论",
    ];

    /// <summary>
    /// 计划展示后**由本次调用内的一次选择**决定怎么走，选项**只列真正不同的三种做法**：
    /// <list type="number">
    ///   <item>按计划做：记下这份计划（<see cref="RecordConfirmedPlan"/>），继续执行；</item>
    ///   <item>只读侦察：程序置位 <see cref="ToolPolicy.TurnReadOnly"/>，本轮写类工具真的用不了；</item>
    ///   <item>先别动：叫停本轮，交回对话——第 3 项本身就是「讨论」，
    ///         所以这个框用 <c>addDiscuss: false</c> 调用，不再追加「沟通讨论」。</item>
    /// </list>
    /// 旧版是五项：按计划做 / 只读侦察 / 计划要改 / 先别动 / 沟通讨论。后三项的处置**逐字相同**
    /// （同一个 Discuss 叫停、同一句终端提示、同一段 SkipResult），用户看到的唯一区别是括号里的
    /// 几个字；而叫停后本轮**不再发模型请求**，那几句不同的回执根本没人读。
    /// <para>
    /// **默认路径不再弹这个框**（见 <see cref="ShowIntent"/>）：它只在
    /// <c>executor == NewBackground</c>（方案级决定）或调用方显式要求确认时才出。
    /// 实测会话 20261126-214748 里这一框阻塞了 868.9 秒（占整场 43%），而
    /// <c>SKAgent.md</c> 承诺的恰恰是「默认不等待确认、展示后继续执行」。
    /// </para>
    /// </summary>
    internal static readonly IReadOnlyList<string> PlanOptions =
    [
        "按这个计划做",
        "先只做只读侦察（先看代码/数据，不改文件）",
        "先别动，我们讨论一下",
    ];

    /// <summary>计划选择里「只读侦察」的下标（<see cref="PlanOptions"/>）。</summary>
    internal const int ReadOnlyChoiceIndex = 1;

    /// <summary>计划选择里「先别动」的下标（<see cref="PlanOptions"/>）。</summary>
    internal const int StopChoiceIndex = 2;

    /// <summary>
    /// 执行者确认选项的判定（纯函数，供 E2E 直接断言）：0 = 按计划做（返回 null，继续执行），
    /// 1 = 改为仅查询时计算，2 = 先别动要讨论。**每个非零下标都必须有分支**——漏掉一个就会落到
    /// 「继续执行」，用户的「先别动」被当成「同意」（实测会话 20261111-100856）。
    /// </summary>
    internal static string? ExecutorChoiceOutcome(int index) => index switch
    {
        1 => "用户要求改为仅查询时计算、不落库。请把 rules 改成明确写「仅查询时计算、不落库」的版本，再重新调用一次 show_intent 展示；不要直接按旧计划动手。",
        2 => "用户选择先别动：说明对执行者方案还有分歧。请停止执行，直接与用户讨论「要不要真的新建定时任务 / 后台服务」，不要继续动手，也不要重复提问。",
        _ => null,
    };

    /// <summary>
    /// 把用户在某次选择里的结果落成程序状态，并返回给模型的回执。
    ///
    /// 单独拆出来是因为「用户选了哪一项」这件事必须能离线断言：此前它埋在
    /// <c>Prompt.AskChoice</c> 之后，只能靠非交互时默认返回 0 号来间接测「批准」这一条路径，
    /// 其余候选（只读侦察 / 先别动 / 取消 / 沟通讨论）一条都测不到。
    ///
    /// 三种结果的落点各不相同，这正是合并候选的理由：
    /// <list type="bullet">
    ///   <item>0 按计划做 → <see cref="RecordConfirmedPlan"/>（唯一有持久载体的一项）；</item>
    ///   <item>1 只读侦察 → <see cref="ToolPolicy.EnterTurnReadOnly"/>（本轮写类工具被程序拦截）；</item>
    ///   <item>2 先别动 / 沟通讨论 → <see cref="TurnStopSignal.Discuss"/>（本轮停下交回对话）；</item>
    ///   <item>Esc → <see cref="TurnStopSignal.Cancel"/>。</item>
    /// </list>
    /// </summary>
    internal string ApplyPlanChoice(ChoiceResult decision, string understanding, string plan,
        string? rules, string? executorDecidedNote, string? mismatchNote)
    {
        if (decision.IsCancel)
        {
            _stop?.Cancel("确认执行计划");
            return "用户取消了确认。请停止当前操作，回到对话，询问用户希望怎么处理。";
        }
        // 这个框已经不再追加「沟通讨论」（3 号就是讨论），所以 IsDiscuss 只会在直接构造
        // ChoiceResult 的调用点（E2E / 未来接入别的入口）出现；处置与 3 号必须保持同一套。
        if (decision.IsDiscuss)
        {
            _stop?.Discuss("确认执行计划");
            return "用户选择「沟通讨论」：说明计划还有分歧。请停止执行，直接与用户对话澄清，不要继续动手，也不要重复提问。";
        }
        // 「先别动」= 叫停：用户要说话，而原实现只让模型「停下听意见」，
        // 模型却常常把它当成「按修订后的计划继续」直接动手。
        if (decision.SingleIndex == StopChoiceIndex) _stop?.Discuss("讨论计划");

        // 0 号「按这个计划做」= 用户**批准了这一版计划**：由程序记为确定性事实，
        // 压缩后仍会以 <current-plan> 与系统提示【执行计划】重新注入。
        // 没有这道载体时（实测会话 20261114-100017 第 17 步压缩，102 → 8 条消息），
        // 计划正文与「用户确认按此计划执行」的回执一起被压掉，模型下一步只能靠猜，
        // 于是把已经批过的「前端那步还做不做」又问了一遍。
        if (decision.SingleIndex == 0) RecordConfirmedPlan(understanding, plan);

        // 只读侦察：**程序侧**置位，本轮写类工具真的调不到（见 ToolPolicy.TurnReadOnly）。
        // 旧实现只回一句「不要修改任何文件」，程序却仍按「要改文件」调度侦察预算，
        // 读满 16 / 24 步后会催「该落盘了」，把用户刚要求的事推翻。
        if (decision.SingleIndex == ReadOnlyChoiceIndex) Policy?.EnterTurnReadOnly();

        var planOutcome = decision.SingleIndex switch
        {
            ReadOnlyChoiceIndex => "用户要求先只做只读侦察：本轮已进入程序侧只读（写入/编辑/删除/批量替换/命令/构建都会被拦截），"
                + "请只读文件、查接口、看数据，侦察完把结论写进正文。",
            StopChoiceIndex => "用户选择先别动：请停止执行，与用户讨论清楚再开始。",
            _ => ConfirmedPlanNote(rules),
        };
        var baseNote = executorDecidedNote is null ? planOutcome : planOutcome + "\n" + executorDecidedNote;
        if (mismatchNote is not null) baseNote += "\n\n" + mismatchNote;
        // 用户已经选了怎么走：回执只讲「接下来做什么」。跑偏提示在展示时已经给过
        // （且写进了本轮正文），在这里再追加一句「请重新表述」只会让模型返工。
        return baseNote;
    }

    /// <summary>
    /// 计划**确实经用户确认**之后的那段回执（纯函数，确认框路径与执行者框路径共用一份措辞）。
    /// rules 为空时不硬说教：分析类、纯前端/纯文档任务确实没有业务规则。
    /// 但只要没填，就给出「什么情况下必须先补」的判据，让模型自己核对一遍。
    /// </summary>
    internal static string ConfirmedPlanNote(string? rules)
        => string.IsNullOrWhiteSpace(rules)
            ? "用户确认按此计划执行。若本次任务涉及业务规则或状态变化（尤其是「N 天后自动…」「到期…」「超期…」这类时间驱动规则），先把每条规则由谁在何时写入、写进哪里补进计划，再动手；纯查询时计算的规则要明确说明它不会自动发生。"
            : "用户确认按此计划执行。按计划继续；执行途中发现理解有偏差，按新信息调整。";

    /// <summary>
    /// 记下用户刚批准的计划（无决策簿的裸构造/E2E 时是空操作）。
    /// 只记**批准**这一条路径：只读侦察、要改、先别动、取消、沟通讨论都不是「已定稿的计划」。
    /// </summary>
    private void RecordConfirmedPlan(string? understanding, string? plan)
        => _decisions?.RecordPlan(understanding, plan, _decisions.SessionObjective);

    /// <summary>
    /// 计划**展示即记录**（默认不阻塞的那条路径）：正文与总目标照样落盘，但标成「用户未确认」。
    ///
    /// 为什么展示时就要记：计划的持久载体不是给「用户拍板」留的，而是给**压缩**留的——
    /// 实测会话 20261114-100017 第 17 步压缩后，计划正文整段消失，模型只能重新问一遍。
    /// 默认不阻塞之后，仍然有大量任务需要「跨压缩还记得在做什么」，所以记录照旧；
    /// 只是注入措辞改成「已展示、未确认」，不替用户拍板（见 <see cref="DecisionLog.ApprovedPlan.Confirmed"/>）。
    /// 已经确认过的计划**不被降级**：用户点过头就是点过头了。
    /// </summary>
    private void RecordShownPlan(string? understanding, string? plan)
    {
        if (_decisions is null) return;
        if (_decisions.CurrentPlan is { Confirmed: true }) return;
        _decisions.RecordPlan(understanding, plan, _decisions.SessionObjective, confirmed: false);
    }

    /// <summary>
    /// 展示后**不阻塞**时给出的回执（纯函数，供 E2E 断言）。
    ///
    /// 它必须同时说清三件事，否则「不弹框」就退化成「用户没有说话的机会」：
    /// ① 计划已经展示出来、正在按它执行；② 用户随时可以打断（改要求 / 叫停），
    /// 程序会把他的话注入当前轮；③ 侦察一步都没做就被叫停也不算失败——按用户说的来。
    /// </summary>
    internal static string ShownPlanNote(string understanding, string? rules, string? executorDecidedNote,
        string? mismatchNote)
    {
        var sb = new StringBuilder();
        sb.Append("已向用户展示你的意图与计划（用户没有逐条确认，默认按它继续执行）。")
          .Append("执行途中用户随时可能打断或改要求——收到就按新要求调整，不要拿这份计划去驳用户。");
        // 与确认路径同一套「业务规则先补全」的判据：不弹框不等于可以跳过执行者。
        if (string.IsNullOrWhiteSpace(rules))
            sb.Append("若本次任务涉及业务规则或状态变化（尤其是「N 天后自动…」「到期…」「超期…」这类时间驱动规则），")
              .Append("先把每条规则由谁在何时写入、写进哪里补进计划，再动手；纯查询时计算的规则要明确说明它不会自动发生。");
        sb.Append("按计划继续执行；执行途中发现理解有偏差，按新信息调整。");
        if (executorDecidedNote is not null) sb.Append('\n').Append(executorDecidedNote);
        if (mismatchNote is not null) sb.Append("\n\n").Append(mismatchNote);
        return sb.ToString();
    }

    /// <summary>
    /// 计划里的目标显然被收窄成了子步骤时的**提示**（纯函数，供 E2E 直接断言）。
    ///
    /// 它是一条**提示**，不是回执附言：调用方必须把它在用户做选择**之前**摆出来
    /// （终端提示行 + 工具结果的正文），而不是在用户已经选了「按这个计划做」之后再追加
    /// 一句「请重新表述」。
    ///
    /// 为什么改时机（实测会话 20261120-144004）：旧实现在批准路径末尾无条件追加这句，
    /// 15 次 show_intent 里有 12 次带它，模型每次都得先返工重述计划再干活——其中一次用户
    /// 花了 2418 秒做决定，换回来的第一句是「明白，校正表述：」。而它声称的后果
    /// （「计划获批后主任务就此从上下文里消失」）早已不成立：总目标由程序持有，
    /// <see cref="DecisionLog.RecordPlan"/> 单独存 <c>Objective</c>，系统提示每轮以
    /// 【执行计划（程序记录）】分开注入「总目标 / 当前步骤」。放错了时机的提醒只会训练模型
    /// 把总目标原文一字不差地抄进 understanding。
    ///
    /// 触发条件刻意保守：只丢一个词不算（改措辞是常态），阈值见 <see cref="ObjectiveKeywords.IsDrifted"/>。
    /// 实测要拦的是：总目标「使用 rea-agents 对项目根目录的 EXE 做逆向分析」→
    /// 本次 understanding「先把 rea 在本机的实际安装位置找出来，只做定位，不做别的」。
    /// </summary>
    internal static string? ObjectiveDriftNote(string? objective, string? understanding)
    {
        if (string.IsNullOrWhiteSpace(objective) || string.IsNullOrWhiteSpace(understanding))
            return null;
        // 本次已经把总目标整段抄进来了：没有跑偏，不打扰。
        if (understanding.Contains(objective.Trim(), StringComparison.Ordinal)) return null;
        // 阈值判定见 ObjectiveKeywords：只丢一个词不算（改措辞是常态）。
        if (!ObjectiveKeywords.IsDrifted(objective, understanding)) return null;

        return "本次展示的目标里没有提到总目标中的 "
            + ObjectiveKeywords.Describe(ObjectiveKeywords.Missing(objective, understanding))
            + "。总目标由程序记录，**不需要**一字不差地抄进 understanding（每轮都会单独注入）；"
            + "但如果这一步做完后还有后续，请在计划里保留回到总目标的那一步，别让这版计划看起来就是全部。";
    }

    /// <summary>
    /// 执行者已由 clarify 结论拍板时，附在 show_intent 回执末尾的一句（纯函数，供 E2E）。
    /// 把结论原文摆回给模型：不弹确认框不等于不管，计划仍须与结论一致。
    /// </summary>
    internal static string ExecutorDecidedNote(IReadOnlyList<DecisionLog.Decision> decisions)
    {
        var sb = new StringBuilder("执行者方案已由用户在 clarify 中拍板，本次不再单独确认；计划必须与这些结论一致：");
        foreach (var d in decisions)
            sb.Append("\n- ").Append(d.Question).Append(" → ").Append(d.Answer);
        sb.Append("\n与结论冲突的执行者（例如结论说在其他项目里调度，计划却在本项目新建定时任务 / 后台服务）不要做。");
        return sb.ToString();
    }

    /// <summary>
    /// 取出能回答「执行者是谁」的已拍板结论：说到执行者（含否定式）、仅查询时计算或时间驱动的都算
    /// （与 <see cref="DecisionNudge.PickPlanLevel"/> 同一口径）。
    /// </summary>
    private List<DecisionLog.Decision> ExecutorDecisionsFromLog()
        => _decisions is null ? [] : DecisionNudge.PickPlanLevel(_decisions.Items);

    /// <summary>
    /// 「先别动」之后用户又经 clarify 拍了新的方案级结论：讨论已有结果，清掉「先别动」。
    /// 只比较最后一条方案级结论——clarify 是模型发起的提问，不经过 <see cref="OnUserMessage"/>。
    /// </summary>
    private void RefreshStoppedFromDecisions()
    {
        if (_executorDecision != ExecutorDecision.Stopped) return;
        var latest = ExecutorDecisionsFromLog().LastOrDefault();
        if (latest is not null && latest != _planDecisionAtStop)
            _executorDecision = ExecutorDecision.None;
    }

    private void MarkStopped()
    {
        _executorDecision = ExecutorDecision.Stopped;
        _planDecisionAtStop = ExecutorDecisionsFromLog().LastOrDefault();
    }

    /// <summary>
    /// 动手执行前调用：把你的意图整理展示给用户（理解到的任务目标 / 可复用的现成资源 / 业务规则 /
    /// 执行者 / 执行计划）。默认展示后**不等待确认**，按计划继续执行；执行途中用户纠正则停下调整。
    /// 例外：<c>executor</c> 声明为 <see cref="ExecutorKind.NewBackground"/>（本项目要新建定时任务 /
    /// 后台服务）时，会**阻塞确认**，用户同意后才继续。
    /// </summary>
    [Tool("show_intent")]
    [ToolContract("动手前展示意图与计划",
        "每个任务只调用一次，且要先侦察够（读过相关源码/接口/现有实现）再调用，否则计划里的复用与规则都是猜的；任务涉及业务规则或状态变化时，还必须用 rules 写明每条规则由谁在何时写入、写进哪里（纯查询时计算的写「仅查询时计算、不落库」）。executor 是必填的闭集声明：先按「规则 → 状态 → 迁移 → 执行者」想清楚这一版计划由谁执行，再选一个值——None（不涉及业务状态变化与时间驱动规则）/ QueryTime（只查询时现算、不落库）/ UserAction（用户保存或手动触发接口写入）/ External（执行者在别的项目或系统，本项目只提供接口）/ NewBackground（本项目要新建定时任务或后台服务）。**只有 NewBackground 会阻塞确认**，其余展示完就直接按计划继续，用户随时可以用一句话改方向。计划由程序记录并跨压缩保留（标成「已展示、未确认」），不要因为用户没点头就当成「没出过计划」。之后计划若有修订，直接写在正文里，不要再调一次。**唯一的例外：用户明确换了任务**（重新定义了目标、要求推倒重来）时再次调用并传 replaceGoal=true，程序会把会话总目标换成这次的 understanding，否则「总目标」会停在旧任务上、之后的计划都被判跑偏。")]
    [Description("动手执行前调用一次：把你的意图整理展示给用户（理解到的任务目标 / 可复用的现成资源 / 业务规则 / 执行者 / 执行计划），展示完**立即继续执行**，不等用户确认。executor 必填：按「规则 → 状态 → 迁移 → 执行者」判断这一版由谁执行，选 None / QueryTime / UserAction / External / NewBackground（含义见参数说明）；**只有 NewBackground 会弹出阻塞确认**，其余展示完直接继续。别为了躲开确认而乱填：填 None 但计划里写着「每天自动…」会被回执点出来，填 NewBackground 又不需要新建执行者则是无谓打断用户。同一任务不要重复调用——已经展示过就不要为同一件事再展示一次，计划需要修订时把修订写在正文里。只有用户明确换了任务（重新定义了目标、要求推倒重来）时才再次调用并传 replaceGoal=true，程序会把会话总目标换成这次的 understanding；把大任务拆成子步骤、细化计划不算换目标，不要传。")]
    public string ShowIntent(
        [Description("你理解到的用户请求（一句话任务目标）")] string understanding,
        [Description("你的执行计划（做什么、大致几步）")] string plan,
        [Description("必填的执行者闭集声明。None=不涉及业务状态变化与时间驱动规则（纯分析/纯文档/纯前端展示）；QueryTime=只在查询时计算、不落库；UserAction=用户保存或手动触发接口写入；External=执行者在别的项目/系统，本项目只提供被调用的接口；NewBackground=本项目要新建定时任务/后台服务/定时器（会阻塞确认，用户同意后才继续）。")] ExecutorKind executor,
        [Description("可复用的现成资源（源文件已有模板/结构/接口返回值、已有工具/技能/知识库方法；没有则填空）")] string reuse = "",
        [Description("本次任务涉及的业务规则与状态变化，每条写明：改哪个状态字段 / 什么时候改（用户操作·定时任务·查询时计算）/ 由哪个类或方法写入。纯查询时计算的规则必须显式写「仅查询时计算、不落库」。不涉及业务逻辑则填空。")] string rules = "",
        [Description("是否用这次的 understanding 替换会话总目标（默认 false）。只有用户明确换了任务（重新定义了目标、要求推倒重来），旧总目标已经作废时才传 true；把大任务拆成子步骤、推进下一版计划都不算换目标，不要传。")] bool replaceGoal = false)
    {
        // 打印意图树到终端（stdout；非交互/交互终端都经统一输出通道）。
        // 意图树是独立的一段：与上面的正文/工具行空一行（OutputRhythm 按块类型判断，同类不重复空）。
        // 总目标：第一次展示时把它记下来（程序持有），之后每版计划都拿它对一遍。
        // 只有模型显式声明 replaceGoal=true（用户换了任务）才覆盖——否则子步骤会把总目标一路窄化到消失。
        // 这也是「已确认计划」落盘时带上总目标的来源（见 DecisionLog.ApprovedPlan.Objective）。
        if (replaceGoal) _decisions?.RecordObjective(understanding, replace: true);
        else _decisions?.RecordObjective(understanding);
        var objective = _decisions?.SessionObjective ?? "";

        OutputRhythm.Begin(BlockKind.Intent);
        Console.Write(RenderIntent(understanding, reuse, rules, plan, TerminalUi.SafeWindowWidth(), objective, executor));
        // 盒子的下边框已经带换行：全屏模式下这一行空行由 OutputRhythm 在下一个块前统一补
        // （这里再补一次会变成两行空白）；非全屏（管道/`-p`）保持原有的「盒子后空一行」输出不变。
        if (!TerminalUi.IsFullscreenActive) Console.WriteLine();

        // 目标被收窄成子步骤：**在计划开始执行之前**提示一次。提醒的目的是让用户知道
        // 这版计划只覆盖了总目标的一部分；他若不认可，一句话就能改方向（默认路径不阻塞，
        // 见下面的 PendingUserInput）。旧实现把这句话放在「批准之后」，变成让模型返工重述。
        var driftNote = ObjectiveDriftNote(objective, understanding);
        if (driftNote is not null) Console.WriteLine(CommandOutput.Hint(driftNote));

        var executorConfirmed = false;
        // 执行者已由 clarify 结论拍板时附在回执末尾的说明（null 表示没走这条路）。
        string? executorDecidedNote = null;
        RefreshStoppedFromDecisions();

        // 是否阻塞确认，只看模型的**闭集声明**：executor == NewBackground。
        // 这一版计划要往项目里**新增一个执行者**（方案级决定），必须先取得用户同意再动手。
        // 这是从真实事故反推的：模型曾按「查询条件」实现了「超过 30 天无跟进自动入公海」，
        // 交付 7 个页面/接口却没有任何写入者与触发者，功能永远不生效，页面文案还写着「自动进入公海」。
        // 判定是枚举相等比较（零关键词推断，见 NeedsExecutorPrompt）；非交互环境底层的
        // Prompt.AskChoice 直接返回默认项、不会挂起，因此与 clarify 同一套口径、不会卡死管道。
        if (NeedsExecutorPrompt(executor))
        {
            // 同一件事整会话只问一次：用户已经对执行者方案拍过板，就不再弹同一个确认框，
            // 直接把结论写回给模型。工具契约里承诺的「不会就同一件事再问第二次」就落在这里——
            // 旧实现没有任何跨调用记忆，实测会话 20261112-065900 里同一个问题被问了三次。
            if (_executorDecision == ExecutorDecision.Confirmed)
            {
                // 用户同意过新建执行者，这次仍是同一类方案，直接放行（不再问，也不改结论）
                executorConfirmed = true;
            }
            else if (_executorDecision != ExecutorDecision.None)
            {
                return ExecutorRepeatedMessage((int)_executorDecision);
            }
            else if (ExecutorDecisionsFromLog() is { Count: > 0 } decided)
            {
                // 用户已经在 clarify 里回答过执行者问题：不再弹执行者框（同一问题的第二遍），
                // 也不再为这件事单独阻塞——结论原文附回给模型对齐，计划照常展示即继续。
                executorDecidedNote = ExecutorDecidedNote(decided);
            }
            else
            {
                // 这一框不再追加「沟通讨论」：3 号「先别动，我要讨论」已经是同一件事
                // （同样置位叫停、同样结束本轮），两个标签并列只会让用户以为有区别。
                var choice = Prompt.AskChoice(
                    "计划里要新建执行者（定时任务 / 后台服务），请确认：",
                    ExecutorOptions,
                    defaultIndex: 0,
                    multiSelect: false,
                    addDiscuss: false);

                // 这一框没有「沟通讨论」项（addDiscuss: false），IsDiscuss 永远为 false；
                // 讨论走 3 号「先别动，我要讨论」，由下面的 ExecutorChoiceOutcome 处置。
                if (choice.IsDiscuss)
                {
                    MarkStopped();
                    _stop?.Discuss("确认执行者方案");
                    return DiscussExecutorMessage;
                }
                // 取消不构成结论：保持 None，用户下次仍可被问一次
                if (choice.IsCancel)
                {
                    _stop?.Cancel("确认执行者方案");
                    return "用户取消了确认。请停止当前操作，回到对话，询问用户希望怎么处理这个执行者相关的需求。";
                }
                // 每个非零选项都必须显式处理：这里曾经只判了 == 1，选「先别动，我要讨论」（下标 2）
                // 会直接落到下面的 executorConfirmed = true，把用户的「先别动」当成「同意按计划做」。
                // 实测会话 20261111-100856：用户选了「先别动，我要讨论」，show_intent 却返回
                // 「按计划继续执行」，模型随即继续读文件并追问，用户看到的就是「选了没用」。
                if (ExecutorChoiceOutcome(choice.SingleIndex) is { } executorStop)
                {
                    if (choice.SingleIndex == 1) _executorDecision = ExecutorDecision.QueryOnly;
                    else
                    {
                        MarkStopped();
                        _stop?.Discuss("确认执行者方案");
                    }
                    return executorStop;
                }

                // 能走到这里的就是 0 号「按这个计划做（含新建执行者）」：同样是计划获批。
                _executorDecision = ExecutorDecision.Confirmed;
                executorConfirmed = true;
                RecordConfirmedPlan(understanding, plan);
            }
        }
        else if (_executorDecision is ExecutorDecision.None or ExecutorDecision.Stopped
                 && (executor == ExecutorKind.QueryTime || TimeDrivenNudge.DeclaresQueryOnly(rules, plan)))
        {
            // 模型（经与用户讨论后）自己把方案收敛成「仅查询时计算」：这就是结论，记下来，
            // 后续同一任务不再问执行者。已确认要新建执行者的不覆盖——那是另一个方案。
            // 判据既认闭集声明（executor=QueryTime），也保留正文写法，兼容没走 executor 的旧调用。
            _executorDecision = ExecutorDecision.QueryOnly;
        }

        // 声明与正文矛盾时只软提醒，不阻塞：阻塞判据已经交给闭集声明，
        // 这里若再退回关键词推断，等于把旧误报（会话 20261116-230022）重新引入。
        var mismatchNote = ExecutorMismatchNote(executor, rules, plan);

        if (!executorConfirmed)
        {
            // 配置要求「每份计划都先点头」：回到旧行为——弹三选项，只读侦察仍由程序置位本轮只读。
            // 默认不走这里：SKAgent.md 承诺的是「默认不等待确认、展示后继续执行」，
            // 而实测会话 20261126-214748 里这一框阻塞了 868.9 秒（占整场 43%），用户并没有在看。
            if (ConfirmEveryPlan)
            {
                // 与执行者框同理：3 号「先别动，我们讨论一下」已经是讨论本身，
                // 再追加一个「沟通讨论」等于同一件事两个标签（处置都是 Discuss + 结束本轮）。
                var decision = Prompt.AskChoice(
                    "这份计划可以吗？（↑↓ 选择后回车，或直接按数字）",
                    PlanOptions,
                    defaultIndex: 0,
                    multiSelect: false,
                    addDiscuss: false);

                return ApplyPlanChoice(decision, understanding, plan, rules, executorDecidedNote, mismatchNote);
            }

            // 默认路径：展示即继续。计划由程序记下（标成「已展示、未确认」），供压缩后还原——
            // 记录的目的是跨压缩存活，不是逼用户点头。
            RecordShownPlan(understanding, plan);

            // 用户已经开口（话还没被主循环注入）：按他的话走，别替他把计划往下推。
            // 只提示模型，不消耗那条消息——它随后会在正常的注入点进入历史。
            if (PendingUserInput?.Invoke() == true)
                return "用户在计划展示出来之后已经开口了——他的话比这份计划更新，**按用户说的走**"
                    + "（他的原话将在下一次模型请求前进入上下文）。若他的话与计划冲突，以他的话为准；"
                    + "若他只是提问，先回答再继续。不要拿这份计划去驳用户。";

            return ShownPlanNote(understanding, rules, executorDecidedNote, mismatchNote);
        }

        // 走到这里只有一个来源：执行者框刚被用户确认（计划已经记进决策簿）。
        // 这里只给「接下来做什么」——**不要**再走 ApplyPlanChoice 的 0 号分支，
        // 那会把「刚记过的计划」当成「用户又选了一次」重记一遍。
        var confirmedNote = ConfirmedPlanNote(rules);
        if (executorDecidedNote is not null) confirmedNote += "\n" + executorDecidedNote;
        if (mismatchNote is not null) confirmedNote += "\n\n" + mismatchNote;
        return confirmedNote;
    }

    /// <summary>意图树的标题（走 <c>* </c> 区块标题槽）。</summary>
    internal const string IntentTitle = "我理解的任务";

    /// <summary>
    /// 渲染「我理解的任务」意图树（纯函数，无 IO，E2E 可直接断言）。
    ///
    /// 形如：
    /// <code>
    /// * 我理解的任务
    ///   - 目标
    ///     在 /Sale/Customer/Index 增加「客户跟进」功能…
    ///
    ///   - 规则
    ///     R1 「一个月没有跟进记录的，就掉公海」
    ///         改 Sale_Customer 的公海/归属标记…
    ///   - 执行者
    ///     本项目新建定时任务 / 后台服务
    ///   - 计划
    ///     1) 补全只读侦察：…
    ///        与划拨逻辑
    /// </code>
    ///
    /// 旧版是画边框的盒子（<c>┌─ … ┐</c> / <c>│</c> / <c>└─ … ┘</c>），问题有三：
    /// ① 右边框每行吃掉 6 列（<c>"  │ "</c> + <c>" │"</c>），窄终端还要按 <c>MinBoxWidth</c>
    /// 硬留白；② 规则/计划被当普通文本重折，R1/R2/R3 的标题与介绍糊成一段，得逐字找编号；
    /// ③ <c>│ ─ ┌</c> 都是 East-Asian Ambiguous，中文终端可能按双列渲染，反而更乱。
    /// 现在改成纯缩进树：不用框线、全 ASCII（<c>-</c>），规则与计划按模型自己的编号拆行。
    ///
    /// 「执行者」行放在规则之后、计划之前：它是「规则 → 状态 → 迁移 → 执行者」里最后一问的答案，
    /// 也是这一版会不会弹阻塞确认的唯一依据，必须让用户在动手前一眼看见。
    /// 传 null 时不渲染这一行（旧调用点 / 纯渲染测试用）。
    /// </summary>
    internal static string RenderIntent(
        string understanding, string reuse, string rules, string plan, int windowWidth,
        string? objective = null, ExecutorKind? executor = null)
    {
        var width = Math.Max(24, windowWidth - 1);
        var sb = new StringBuilder();
        sb.Append(CommandOutput.Head(IntentTitle)).Append('\n');

        // 字段之间空一行：目标/复用/规则/执行者/计划是五段不同性质的信息，挤在一起要一行行找边界。
        // 「总目标」只在它与本次目标确实不同的时候才单独列出：否则同一句话打两遍，用户会以为
        // 有两个任务。这正是模型把任务收窄成子步骤时最该被看见的一行（见 ObjectiveDriftNote）。
        var wrote = false;
        if (!string.IsNullOrWhiteSpace(objective)
            && !string.Equals(objective.Trim(), understanding?.Trim(), StringComparison.Ordinal))
            wrote |= AppendField(sb, "总目标", objective, width, wrote);
        wrote |= AppendField(sb, "目标", understanding, width, wrote);
        wrote |= AppendField(sb, "复用", reuse, width, wrote);
        wrote |= AppendField(sb, "规则", rules, width, wrote);
        if (executor is { } kind)
            wrote |= AppendField(sb, "执行者", ExecutorLabel(kind), width, wrote);
        AppendField(sb, "计划", plan, width, wrote);
        return sb.ToString();
    }

    /// <summary>
    /// 追加一个字段：<c>  - 标签</c> 一行，正文缩进 4 列；「规则」按 <c>R1/R2…</c> 拆成
    /// 「标题一行 + 介绍缩进 8 列」，「计划」按 <c>1) 2)…</c> 拆成每步一行。值为空时整段跳过。
    /// </summary>
    private static bool AppendField(StringBuilder sb, string label, string? value, int width, bool afterPrevious)
    {
        var text = Normalize(value);
        if (text.Length == 0) return false;
        if (afterPrevious) sb.Append('\n');

        sb.Append("  - ").Append(label).Append('\n');

        if (label == "规则" && SplitRules(text) is { Count: > 0 } rules)
        {
            foreach (var (title, body) in rules)
            {
                AppendWrapped(sb, title, width, indent: 4);
                if (body.Length > 0) AppendWrapped(sb, body, width, indent: 8);
            }
            return true;
        }

        if (label == "计划" && SplitPlan(text) is { Count: > 0 } steps)
        {
            foreach (var (marker, body) in steps)
                AppendWrapped(sb, marker + " " + body, width, indent: 4, hangExtra: marker.Length + 1);
            return true;
        }

        AppendWrapped(sb, text, width, indent: 4);
        return true;
    }

    /// <summary>
    /// 按缩进追加一段正文：首行从 <paramref name="indent"/> 列开始，折行后对齐到
    /// <paramref name="indent"/> + <paramref name="hangExtra"/> 列（悬挂缩进，有序列表续行
    /// 对齐到编号之后）；源文本里的换行同样照此续排。每行都不超过终端宽度。
    /// </summary>
    private static void AppendWrapped(StringBuilder sb, string text, int width, int indent, int hangExtra = 0)
    {
        var firstPad = new string(' ', indent);
        var hangPad = new string(' ', indent + hangExtra);
        var budget = Math.Max(8, width - indent - hangExtra);
        var first = true;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            foreach (var piece in WrapToWidth(line, budget))
            {
                sb.Append(first ? firstPad : hangPad).Append(piece).Append('\n');
                first = false;
            }
        }
    }

    private static string Normalize(string? value)
        => (value ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Replace("\t", "    ").Trim();

    /// <summary>
    /// 拆分「规则」字段（纯函数）：行首 <c>R\d+</c> 是一条新规则的起点，标题取到第一个冒号为止，
    /// 其余是介绍；后续不以 <c>R\d</c> 开头的行并入上一条的介绍。没有任何规则行时返回空列表，
    /// 调用方按普通正文渲染（不猜）。
    /// </summary>
    internal static List<(string Title, string Body)> SplitRules(string? text)
    {
        var result = new List<(string Title, string Body)>();
        var body = new StringBuilder();

        void Flush()
        {
            if (result.Count == 0) return;
            result[^1] = (result[^1].Title, body.ToString().Trim());
            body.Clear();
        }

        foreach (var raw in Normalize(text).Split('\n'))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0) continue;
            var trimmed = line.TrimStart();

            if (IsRuleHeading(trimmed))
            {
                Flush();
                var colon = trimmed.IndexOfAny(['：', ':']);
                var title = colon > 0 ? trimmed[..colon].Trim() : trimmed.Trim();
                var rest = colon > 0 ? trimmed[(colon + 1)..].Trim() : "";
                result.Add((NormalizeRuleTitle(title), ""));
                if (rest.Length > 0) body.Append(rest).Append('\n');
                continue;
            }

            // 第一条规则之前的内容说明这段不是「R1/R2…」结构：整段交给普通折行，不硬拆。
            if (result.Count == 0) return [];
            body.Append(line).Append('\n');
        }

        Flush();
        return result;
    }

    /// <summary>行首是否 <c>R\d+</c>（R 后面至少一位数字，且数字后不是字母/数字）。</summary>
    private static bool IsRuleHeading(string line)
    {
        if (line.Length < 2 || (line[0] != 'R' && line[0] != 'r')) return false;
        var i = 1;
        while (i < line.Length && char.IsAsciiDigit(line[i])) i++;
        return i > 1 && (i == line.Length || !char.IsLetterOrDigit(line[i]));
    }

    /// <summary>标题里的编号与正文之间补一个空格：模型常写 <c>R1「…」</c>，显示成 <c>R1 「…」</c>。</summary>
    private static string NormalizeRuleTitle(string title)
    {
        var i = 1;
        while (i < title.Length && char.IsAsciiDigit(title[i])) i++;
        if (i > 1 && i < title.Length && title[i] != ' ')
            return title[..i] + " " + title[i..];
        return title;
    }

    /// <summary>
    /// 拆分「计划」字段（纯函数）：<c>1)</c> / <c>2、</c> 这类编号出现在行首、或紧跟
    /// <c>；</c> / <c>。</c> 之后就是一个新步骤。**必须从编号开头**才拆（避免把正文里的
    /// 「1)」误当步骤）；只识别出 0~1 步时返回空列表，调用方按普通折行处理。
    /// </summary>
    internal static List<(string Marker, string Body)> SplitPlan(string? text)
    {
        var normalized = Normalize(text);
        var items = new List<(string Marker, string Body)>();
        var current = new StringBuilder();
        var marker = "";

        void Flush()
        {
            var body = current.ToString().Trim().TrimEnd('；', ';', '。', '，', ',').Trim();
            items.Add((marker, body));
            current.Clear();
        }

        if (!TryReadMarker(normalized, 0, out marker, out var index))
            return [];

        for (; index < normalized.Length; index++)
        {
            var ch = normalized[index];
            if (ch is '\n' or '；' or ';' or '。')
            {
                if (TryReadMarker(normalized, index + 1, out var next, out var after))
                {
                    Flush();
                    marker = next;
                    index = after - 1;
                    continue;
                }
                // 不是新步骤：分号/换行当空格（句子本身仍是一段），句号原样保留。
                current.Append(ch == '。' ? '。' : ' ');
                continue;
            }
            current.Append(ch);
        }
        Flush();

        return items.Count >= 2 ? items : [];
    }

    /// <summary>
    /// 在 <paramref name="start"/> 处读一个步骤编号（跳过空白）。编号归一成 <c>N)</c>：
    /// 全角 <c>）</c>、<c>、</c>、<c>.</c> 都当作分隔符；后面紧跟数字（<c>1.5</c>）不算编号。
    /// </summary>
    private static bool TryReadMarker(string text, int start, out string marker, out int end)
    {
        marker = "";
        end = start;
        var i = start;
        while (i < text.Length && text[i] is ' ' or '\t' or '\n') i++;
        var digits = i;
        while (i < text.Length && char.IsAsciiDigit(text[i])) i++;
        if (i == digits || i - digits > 2) return false;
        if (i >= text.Length || text[i] is not (')' or '）' or '、' or '.')) return false;
        if (i + 1 < text.Length && char.IsAsciiDigit(text[i + 1])) return false;
        marker = text[digits..i] + ")";
        end = i + 1;
        return true;
    }

    /// <summary>
    /// 按显示宽度折行（纯函数）。不切开代理对，宽字符（CJK/全角）按 2 列计。空串返回空列表。
    /// <para>
    /// 断点按「尽量靠后」挑（<see cref="PickBreak"/>）：空格（保住英文单词）、<c>=</c> 之后
    /// （<c>A=定时</c> 别劈成 <c>A</c> / <c>=定时</c>）、中文句读标点之后（<c>，。；：、！？</c>）
    /// 三者取最靠后的一个，都没有才按字符硬断。早先是严格优先级，中文长句里只要有个空格就
    /// 回退到那里，一行空掉大半。
    /// </para>
    /// <para>
    /// 断点再做**中文禁则**（避头尾）微调：不许留在行尾的开启标点（<c>（「【《</c>）与不许
    /// 出现在行首的闭合标点（<c>）、，。；：」】》</c>）把断点左移，数字与量词之间的空格
    /// （<c>1 个月</c>）也不当断点。只在还挪得动时生效（<c>end &gt; start</c>），实在挤不开
    /// 就照原样断——禁则是排版优化，不是正确性约束。
    /// </para>
    /// </summary>
    internal static List<string> WrapToWidth(string text, int width)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text))
            return lines;
        if (width <= 0 || TerminalUi.DisplayWidth(text) <= width)
        {
            lines.Add(text.TrimEnd());
            return lines;
        }

        var start = 0;          // 当前行起点
        var lastSpace = -1;     // 当前行内最后一个可断空格
        var lastAssign = -1;    // 当前行内最后一个 `=` 之后的位置（`A=定时` 别劈成 `A` / `=定时`）
        var used = 0;           // 当前行已占显示宽度
        var i = 0;

        while (i < text.Length)
        {
            var ch = text[i];
            var step = char.IsHighSurrogate(ch) && i + 1 < text.Length ? 2 : 1;
            var w = 0;
            for (var k = 0; k < step; k++)
                w += TerminalUi.IsWide(text[i + k]) ? 2 : 1;

            // 放不下 → 在空格 / `=` 之后 / 句读标点之后挑一个尽量靠后的断点，都没有才硬断
            if (used + w > width && i > start)
            {
                var end = PickBreak(text, start, i, lastSpace, lastAssign);
                end = AdjustBreak(text, start, end);
                lines.Add(text[start..end].TrimEnd());
                start = end;
                while (start < text.Length && text[start] == ' ')
                    start++;
                i = start;
                used = 0;
                lastSpace = -1;
                lastAssign = -1;
                continue;
            }

            // 数字与量词之间那个空格不当断点：「1 个月」不该拆成行尾 `1` + 行首 `个月`。
            if (ch == ' ' && !IsDigitUnitGap(text, i))
                lastSpace = i;
            else if (ch == '=')
                lastAssign = i + 1;

            used += w;
            i += step;
        }

        if (start < text.Length)
            lines.Add(text[start..].TrimEnd());
        return lines.Count == 0 ? [text] : lines;
    }

    /// <summary>
    /// <paramref name="space"/> 处的空格是否是「数字 + 空格 + 中文量词」的间隙（<c>1 个月</c>）：
    /// 这种空格当断点会把数字与量词劈到两行，中文排版里读起来像两个概念。
    /// </summary>
    private static bool IsDigitUnitGap(string text, int space)
    {
        if (space <= 0 || space + 1 >= text.Length) return false;
        if (!char.IsAsciiDigit(text[space - 1])) return false;
        return text[space + 1] is >= '一' and <= '鿿';   // 后面紧跟汉字才算量词
    }

    /// <summary>
    /// 挑断点（纯函数）：在空格、<c>=</c> 之后、句读标点之后三个候选里取**最靠后**的一个，
    /// 都没有才硬断在 <paramref name="limit"/>。
    /// <para>
    /// 早先是严格的优先级（空格 → <c>=</c> → 硬断），结果中文长句里只要有个空格就回退到那里：
    /// 「在 /Sale/Customer/Index 增加「客户跟进」功能和「客户公海」选项卡（参考 /Sale/CustomerAcquisition/Index」
    /// 会被切成「…选项卡（参考」+「/Sale/…」，一行空掉大半。现在改成比位置——谁靠后听谁的，
    /// 标点断句与空格断词各有各的道理，没必要让空格永远优先。
    /// </para>
    /// <para>标点断点还要求至少填满半行，否则宁可硬断，避免为了「断在句读处」留一大片空白。</para>
    /// </summary>
    private static int PickBreak(string text, int start, int limit, int lastSpace, int lastAssign)
    {
        // 候选都是「行尾下标」（不含空格本身，行尾空白会被 TrimEnd 掉），取最靠后的一个。
        var best = -1;
        if (lastSpace > start) best = lastSpace;
        if (lastAssign > start && lastAssign > best) best = lastAssign;

        for (var i = limit - 1; i > start; i--)
        {
            if (!IsBreakAfter(text[i])) continue;
            if (i + 1 - start < (limit - start) / 2) break;   // 退得太远不值当
            if (i + 1 > best) best = i + 1;
            break;
        }

        return best > start ? best : limit;
    }

    /// <summary>
    /// 这些标点之后可以断行（句读处）。**只认中文标点**：英文的 <c>.</c> / <c>:</c>
    /// 会出现在文件名与路径里（<c>Index.vue</c>），断在那里比硬断更糟。
    /// </summary>
    private static bool IsBreakAfter(char ch)
        => ch is '，' or '。' or '；' or '：' or '、' or '！' or '？';

    /// <summary>行尾禁则：这些标点不能留在行尾（开启标点，后面还得跟内容）。</summary>
    private static bool IsNoLineEnd(char ch)
        => ch is '（' or '「' or '『' or '【' or '《' or '〈' or '“' or '‘'
            or '(' or '[' or '{';

    /// <summary>行首禁则：这些标点不能出现在行首（闭合标点，得跟着前面的内容）。</summary>
    private static bool IsNoLineStart(char ch)
        => ch is '）' or '」' or '』' or '】' or '》' or '〉' or '”' or '’'
            or '，' or '。' or '、' or '；' or '：' or '！' or '？' or '…'
            or '·' or '%' or '‰' or '°'
            or ')' or ']' or '}' or ',' or '.' or ';' or ':' or '!' or '?';

    /// <summary>
    /// 硬断点微调（中文禁则）：把不许留在行尾的开启标点挪到下一行，把不许出现在行首的闭合标点
    /// 带回上一行。只挪得动才挪（至少给本行留一个字符），挪不动就照原样断。
    /// </summary>
    private static int AdjustBreak(string text, int start, int end)
    {
        while (end > start + 1)
        {
            if (end < text.Length && IsNoLineStart(text[end]))
            {
                end--;
                continue;
            }
            // 断在「数字 + 空格 + 量词」的空格上 → 左移一格，让数字跟着量词走。
            if (end < text.Length && text[end] == ' ' && IsDigitUnitGap(text, end))
            {
                end--;
                continue;
            }
            if (IsNoLineEnd(text[end - 1]))
            {
                end--;
                continue;
            }
            break;
        }
        return end;
    }

    /// <summary>按显示宽度硬截断（兜底用：正常路径下 WrapToWidth 已保证不超宽）。不切开代理对。</summary>
    private static string TruncateToWidth(string text, int maxWidth)
    {
        var sb = new StringBuilder();
        var used = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var step = char.IsHighSurrogate(text[i]) && i + 1 < text.Length ? 2 : 1;
            var w = 0;
            for (var k = 0; k < step; k++)
                w += TerminalUi.IsWide(text[i + k]) ? 2 : 1;
            if (used + w > maxWidth)
                break;
            sb.Append(text, i, step);
            used += w;
            i += step - 1;
        }
        return sb.ToString();
    }
}