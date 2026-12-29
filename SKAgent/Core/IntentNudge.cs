namespace SKAgent.Core;

/// <summary>
/// 计划优先提醒：执行类任务还没先调用 show_intent 展示计划，就已经动手改文件时，
/// 在下一步模型请求前注入一句「先补计划再继续」。
///
/// 为什么需要：提示词里的「动手前先 show_intent」只是一句约定，模型在任务看起来简单时
/// 经常直接开写。实测一次真实任务（会话 20261106-195203）：用户要求「一个月没有跟进记录的
/// 就掉公海」，模型按产物拆成 7 个待办（页面/接口/弹窗/数据），一处不改地先动手，全程没有
/// 出现「这条时间驱动的规则由谁执行」——最后交付了一个只在查询时算、永远不会自动发生的功能，
/// 页面文案还写着「自动进入公海」。这不是工具缺失，而是**没先出计划就直接改**。
/// 约束计划本身要比约束结果更早生效，所以在这里补一道运行时闸门。
///
/// 阈值取 <see cref="WriteThreshold"/> 而不是 1：单文件的一行小改动（改文案、修错别字）
/// 不值得为一句提醒付一段上下文；连续改到第二处，说明已经在做一件多步任务，此时才提醒。
///
/// 纯函数、无状态：调用方维护本轮三个量（是否见过 show_intent / 未出计划改了几处 / 是否已提醒），
/// 因此每轮最多注入一次，不会每步刷屏。
/// </summary>
internal static class IntentNudge
{
    /// <summary>未出计划就改到第几处文件时提醒一次。</summary>
    public const int WriteThreshold = 2;

    /// <summary>
    /// 本轮 show_intent 调用到第几次时提醒「计划已经展示过，不要再调一次」。
    ///
    /// 取 2 而不是 1：第一次调用永远正确，没有它就没有计划；到第二次才说明是**重复展示**。
    ///
    /// 为什么需要这道闸门：实测会话 20261107-083551 里同一件事调了两次 show_intent——第 40 个事件
    /// 一次（只读了 4 个文件就出计划，reuse/rules 全是猜的），第 117 个事件又一次（此时已侦察 12 步，
    /// 5 条规则各自写明了状态字段 / 写入者 / 触发者，明显是更好的版本）。用户侧看到的是两个几乎
    /// 一样的意图树，还得自己判断哪个作数；而第一次那个错误版本会一直留在上下文里干扰模型。
    /// 根因不是「不该改计划」，而是**该等侦察够了再展示**——所以除了提醒，还在
    /// <c>IntentionPlugin</c> 的契约里写清「先侦察、只调一次、修订写正文」。
    ///
    /// 与其它几条的关系：<see cref="HintFor"/> 管「还没展示」，这条管「展示太多次」，
    /// 两者都用 <see cref="IsIntentTool"/> 识别同一个工具，互不干扰。
    /// </summary>
    public const int RepeatThreshold = 2;

    /// <summary>
    /// 连续只读侦察到第几批就提前提醒出计划（不等满一个 <see cref="ReconBudget.StepThreshold"/> 窗口）。
    ///
    /// 取 3 而不是 1：第一批通常还在确认「用户说的是哪个模块」，此时连目标都还没定，催计划只会
    /// 得到一份空话。连续到第 3 批（约 6 次工具调用）、还全是只读，说明这件事确实要多步推进，
    /// 此刻摊开讲计划代价最低。
    ///
    /// 与 <see cref="ReconHintFor"/> 的关系：后者保留「跨 <see cref="ReconBudget.StepThreshold"/>
    /// 窗口」的节奏（预算类提醒，配合侦察预算），这条是**更早的一次性**计划提醒；调用方先问后者、
    /// 再问本方法，任一条命中即注入并置位 nudged，因此不会重复刷屏。
    /// </summary>
    public const int EarlyReconThreshold = 3;

    /// <summary>
    /// 一轮推进到第几步工具调用仍未 show_intent 时，按**步数**再提醒一次（一次性）。
    ///
    /// **为什么前面几条都兜不住**：<see cref="HintFor"/> 数的是「改了项目里的几处文件」、
    /// <see cref="ReconHintFor"/> / <see cref="EarlyReconHintFor"/> 数的是「连续几批只读」，
    /// 而实测会话 20261204-151645（压力表说明书整理）77 步 / 83 次调用里，43 次 run_command 加
    /// 25 次 write_file **全落在 .agent-tmp 的临时脚本上**：写脚本会清零侦察计数（`batchAnyWrites`），
    /// 又不算项目写入（`batchWrites`），于是三条闸门一次都没响——全场 0 次 show_intent、
    /// 0 次 todo_write，模型走到哪写到哪，最后手工拼表。
    /// 这条只看**步数**这个程序自己维护的量，不管这一步是读、是跑命令还是写临时脚本。
    ///
    /// 取 20 而不是更小：十几步内的任务往往还在落实用户已经说清的做法，计划只会是废话；
    /// 到 20 步（默认预算 150 的约 13%）还没摊开过计划，说明这件事确实需要先讲清楚。
    /// 只提醒一次；纯只读轮由调用方整条豁免（用户要的就是看完再答，见 ReadOnlyTask）。
    /// </summary>
    public const int LongTurnThreshold = 20;

    private const string IntentTool = "show_intent";

    /// <summary>该工具是否为意图/计划展示（支持 <c>Plugin.fn</c> 写法，取末段、大小写不敏感）。</summary>
    public static bool IsIntentTool(string? toolName)
        => string.Equals(ToolFailure.ToolName(toolName), IntentTool, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 本批之后是否应当注入提醒：本轮还没见过 show_intent、未出计划的写操作累计到阈值、
    /// 且本轮没提醒过。纯函数，调用方直接用返回值判断并把 <c>nudged</c> 置位。
    ///
    /// <paramref name="hasExistingPlan"/> 为真表示程序已经记录了这份计划（<c>Decisions.CurrentPlan</c>，
    /// 每轮由【执行计划（程序记录）】注入系统提示，压缩/续聊都不丢）——此时不再催「补一次 show_intent」，
    /// 而是换 <see cref="ExistingPlanFormat"/> 提醒按既有计划继续。实测会话 20261224-114818 turn 6：
    /// 提醒之后模型又调一次 show_intent，把同一份计划以「已完成/进行中」再展示一遍，用户看到两份几乎一样的意图树。
    /// </summary>
    public static string? HintFor(bool plannedThisTurn, int writesWithoutPlan, bool nudged, bool hasExistingPlan = false)
        => !plannedThisTurn && !nudged && writesWithoutPlan >= WriteThreshold
            ? (hasExistingPlan ? ExistingPlanFormat() : Format())
            : null;

    /// <summary>
    /// 侦察阶段的计划提醒：还没 show_intent 就已经连续只读侦察，跨过一个
    /// <see cref="ReconBudget.StepThreshold"/> 窗口时提醒先出计划。
    ///
    /// **为什么只按 writesWithoutPlan 不够**：那要等到改文件才触发，可实际跑偏往往发生在侦察阶段——
    /// 实测会话 20261106-223346 共 40 步，前 25 步全是 grep/glob/read_file，show_intent 直到第 26 步
    /// 才出现，此时侦察结论已经定型，计划只是事后追认，起不到「先想清楚再做」的约束作用。
    /// 侦察超过一个窗口（默认 8 步）还没有计划，就说明这件事需要先摊开讲清楚。
    /// </summary>
    public static string? ReconHintFor(bool plannedThisTurn, bool nudged, int reconSteps, int previousSteps)
    {
        if (plannedThisTurn || nudged) return null;
        if (reconSteps / ReconBudget.StepThreshold <= previousSteps / ReconBudget.StepThreshold) return null;
        return Format();
    }

    /// <summary>
    /// 更早的一次性计划提醒：连续只读侦察到 <see cref="EarlyReconThreshold"/> 批仍未 show_intent 时触发。
    ///
    /// **为什么需要更早的一道**：只靠跨 8 批窗口那条，实测会话 20261106-223346 的 show_intent
    /// 直到第 26 步才出现——前 25 步全是 grep/glob/read_file，此时侦察结论已经成型，计划只是
    /// 事后追认，起不到「先想清楚再做」的约束作用。
    /// </summary>
    public static string? EarlyReconHintFor(bool plannedThisTurn, bool nudged, int reconSteps)
        => !plannedThisTurn && !nudged && reconSteps >= EarlyReconThreshold ? Format() : null;

    /// <summary>
    /// 重复展示闸门：本轮 show_intent 已经调过、又调了一次时，在下一步模型请求前注入一句
    /// 「计划已经展示过，修订写正文即可」。
    ///
    /// **与上面几条的分工**：<see cref="HintFor"/> / <see cref="ReconHintFor"/> /
    /// <see cref="EarlyReconHintFor"/> 全部以 <c>plannedThisTurn</c> 为前置条件，只在「还没展示」
    /// 时说话；一旦第一次 show_intent 出现，它们整轮都沉默。因此**没有任何一条能发现第二次调用**——
    /// 那条路此前完全无人看守。
    ///
    /// 提醒只在第 <see cref="RepeatThreshold"/> 次命中，之后不再重复：第二次已经说明是重复展示，
    /// 再往上加多的也只是同一件事，反复说只会变成背景音（与 <see cref="ReconBudget"/> 的教训一致）。
    /// </summary>
    public static string? RepeatHintFor(int intentShownCount, bool nudged)
        => !nudged && intentShownCount >= RepeatThreshold ? RepeatFormat() : null;

    /// <summary>
    /// 长轮次提醒：本轮已经推进到 <see cref="LongTurnThreshold"/> 步工具调用、仍没见过 show_intent
    /// → 注入一次「这条路线已经跑了很多步，先把计划摊开」（见 <see cref="LongTurnThreshold"/> 里记的实况）。
    ///
    /// 与前面几条的分工：它们全都按「本批做了什么」触发（改了几处项目文件 / 连续几批只读），
    /// 而这条按**整轮的累计步数**——正是为了让「读几页 → 写个临时脚本 → 再读几页」这种
    /// 一步一个样、哪种计数都攒不起来的推进方式也有一次被叫停的机会。
    ///
    /// 用简单的「达到阈值且本轮没提醒过」而不是跨窗口：这条本来就靠调用方的闩锁保证一次性，
    /// 不需要再按窗口防重放；而且只问当前步数，才对「前 20 多步是用户指定的只读侦察、之后才允许
    /// 动手」这种中途翻真的轮次成立（先跳过豁免、后面照样会提醒一次）。
    /// </summary>
    public static string? LongTurnHintFor(bool plannedThisTurn, bool nudged, int toolSteps)
        => !plannedThisTurn && !nudged && toolSteps >= LongTurnThreshold
            ? LongTurnFormat(toolSteps)
            : null;

    /// <summary>侦察阶段提醒的终端一行（与写入阶段的提示区分开，便于回看时判断是哪条先触发）。</summary>
    public static string ReconConsoleLine()
        => "! 连续侦察多步仍未展示计划，已提醒模型先 show_intent 再继续";

    /// <summary>提前计划提醒的终端一行（与跨窗口那条区分，便于判断是哪道闸门先触发）。</summary>
    public static string EarlyReconConsoleLine()
        => "! 已连续侦察 3 批仍未展示计划，已提醒模型先 show_intent 再继续";

    /// <summary>提醒文案：说明该补什么、以及业务规则类的计划为什么不能省。首句含固定片段供注入识别。</summary>
    public static string Format()
        // 首句不能说「已经动手改文件了」：侦察阶段那道闸门会在一次写操作都没发生时触发，
        // 那样描述与事实不符，模型会以为自己已经改过文件。改成中性的「已经在推进任务」。
        => "⚠ 本轮你还没有用 show_intent 展示计划，就已经在推进任务了。先停下补一次 show_intent，"
         + "把目标 / 复用 / 计划步骤说清楚；如果这次改动涉及业务规则或状态变化，还要逐条写明："
         + "改哪个状态字段、由谁在什么时候写入、写进哪里。纯查询时计算的规则必须显式写「仅查询时计算、不落库」；"
         + "时间驱动的规则（N 天后自动…、到期…、超期…）必须指出真正的执行者（定时任务 / 后台服务 / 手动触发接口），"
         + "不能只在前端文案或查询条件里体现。补完计划再继续后面的改动。";

    /// <summary>终端一行提示（具体文案留给模型）。</summary>
    public static string ConsoleLine()
        => "! 没先展示计划就改文件，已提醒模型补计划（含规则与执行者）";

    /// <summary>
    /// 已有程序记录的计划的提醒文案（<see cref="HintFor"/> 的 <c>hasExistingPlan</c> 分支）。
    ///
    /// 与 <see cref="Format"/> 的区别：计划不是「还没展示」，而是早已展示并由程序记在
    /// 【执行计划（程序记录）】里——此时再催「补一次 show_intent」只会换来一份重复的意图树
    /// （实测会话 20261224-114818 turn 6 正是如此）。首句固定片段「本任务的计划已经展示过」
    /// 供 <c>InjectedPromptMarkers</c> 识别，改文案时必须保留，且不要与 <see cref="Format"/> /
    /// <see cref="RepeatFormat"/> / <see cref="LongTurnFormat"/> 的首句撞车。
    /// </summary>
    public static string ExistingPlanFormat()
        => "⚠ 本任务的计划已经展示过，并由程序记录在系统提示的【执行计划（程序记录）】里（上下文压缩、续聊都不会丢），"
         + "不要再调用 show_intent 把同一份计划重新展示一遍。按那份计划继续执行当前步骤即可；"
         + "如果侦察后发现计划需要修订，直接把修订后的目标 / 复用 / 规则 / 步骤写在正文里告诉用户。"
         + "（唯一例外：用户明确换了任务、重新定义了目标——那才需要再调一次并传 replaceGoal=true 换掉旧总目标。）";

    /// <summary>已有程序记录的计划的终端一行（与 <see cref="ConsoleLine"/> 区分，便于判断是哪道闸门先触发）。</summary>
    public static string ExistingPlanConsoleLine()
        => "! 已有程序记录的计划，已提醒模型按既有计划继续、无需重新 show_intent";

    /// <summary>
    /// 重复展示提醒文案：本轮已经展示过计划、又调了一次 show_intent 时注入。
    ///
    /// 首句含固定片段「本轮你已经用 show_intent 展示过计划」，供 <c>InjectedPromptMarkers</c> 识别；
    /// 改文案时这一句必须保留，否则下一轮压缩会把这条系统提示当成用户的真实指令写进摘要。
    ///
    /// **为什么说「不要再调」而不是「先侦察够」**：这条提醒在第 <see cref="RepeatThreshold"/> 次调用
    /// 之后才发出，此时计划早已展示、侦察也进行了一段，再说「先侦察」只会让模型犹豫；真正要纠正的是
    /// **重复展示**这个动作本身——用户已经看过一次，第二份意图树只会让人分不清哪个作数，而第一次那个
    /// 过早的版本还会一直留在上下文里干扰后续判断（实测会话 20261107-083551 正是如此）。
    /// </summary>
    public static string RepeatFormat()
        => "⚠ 本轮你已经用 show_intent 展示过计划了，不要为同一件事再调一次。"
         + "如果侦察后发现计划需要修订，直接把修订后的目标 / 复用 / 规则 / 步骤写在正文里告诉用户即可，"
         + "不要再调用 show_intent 再展示一次意图；用户侧看到两份几乎一样的意图树只会分不清哪个作数。"
         + "（唯一例外：用户明确换了任务、重新定义了目标——那才需要再调一次并传 replaceGoal=true 换掉旧总目标。）"
         + "现在继续按最新理解执行。";

    /// <summary>重复展示提醒的终端一行（与前面几条区分，便于回看时判断是哪道闸门先触发）。</summary>
    public static string RepeatConsoleLine()
        => "! 同一任务重复展示计划，已提醒模型修订写正文、不要再调 show_intent";

    /// <summary>
    /// 长轮次提醒文案：本轮已经跑了很多步、一直没有计划。
    ///
    /// 首句刻意用「本轮已经跑了 N 步工具调用」——与 <see cref="Format"/> 的「已经在推进任务了」、
    /// <see cref="RepeatFormat"/> 的「已经展示过计划」都不同源，既避免模型以为收到的是同一句重复提醒，
    /// 也让这条能单独登记进 <c>InjectedPromptMarkers</c>（改文案时必须保留这一句）。
    ///
    /// 要求里除了「补计划」还加了「回头检查已经做完的部分」：二十步没有计划往往意味着路线是边试边定的，
    /// 前几步的产物可能有临时脚本留下的半成品（删掉 / 覆盖 / 换个命名），不点明的话模型补完计划就接着往前跑。
    /// </summary>
    public static string LongTurnFormat(int steps)
        => $"⚠ 本轮已经跑了 {steps} 步工具调用，还没有用 show_intent 展示过计划。"
         + "先停下补一次 show_intent：把现在的目标、已完成的步骤、剩余步骤和判定标准说清楚，"
         + "让用户能在下一步之前看到这条路线对不对；"
         + "同时回头检查一下前面已经产出的东西——临时脚本、中间文件、被覆盖或半截的成品先收拾，"
         + "需要保留的在计划里写成一步。补完计划再继续。";

    /// <summary>长轮次提醒的终端一行（与前面几条区分，便于回看时判断是哪道闸门先触发）。</summary>
    public static string LongTurnConsoleLine(int steps)
        => $"! 本轮已跑 {steps} 步仍未展示计划，已提醒模型先 show_intent 并回查已做的部分";
}
