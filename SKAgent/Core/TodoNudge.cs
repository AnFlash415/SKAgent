namespace SKAgent.Core;

/// <summary>
/// 任务清单提醒：执行类任务已经改了几处文件、却一次 todo_write 都没调用时，
/// 在下一步模型请求前注入一句「先把清单列出来再继续」。
///
/// 为什么需要（与 <see cref="SKAgent.Plugins.TodoPlugin"/> 的空清单提示互补，但不依赖它）：
/// 现有引导全是**被动**的——只有模型自己调 todo_read 时才可能读到「清单为空，超过 3 步请先列计划」。
/// 实测一处真实任务（会话 20261107-010330）改了 5 个文件、5 条业务规则、10 次 edit_file，
/// 而 todo_write / todo_read 的调用数都是 **0**——模型从不主动去读清单，那段提示一次都没机会出现。
/// 用户因此看不到任何进度编排：不知道做到第几步、还剩什么，中途想纠正也只能靠猜。
/// 这里改成**推送式**：只要改到第 3 处文件还没建清单，就主动提醒一次。
///
/// 阈值取 <see cref="WriteThreshold"/>=3 而不是 1：改一处文件常常就是一行小修（改文案、修错别字），
/// 为它列一份清单反而增加噪音；连改三处说明确实是一件多步骤任务，此时摊开清单代价最低。
///
/// 纯函数、无状态：调用方维护本轮三个量（**本批之前**是否已建清单 / 未建清单改了几处 / 是否已提醒），
/// 因此每轮最多注入一次，不会每步刷屏。
///
/// 判据为什么是「本批之前」而不是「本轮」：本轮是否已 todo_write 是一轮单向闩锁，一旦模型在
/// 同一批里补了清单，累加就被短路、之后整轮沉默——而清单比活来得晚恰恰最该提醒（实测会话
/// 20261107-083551 的第一次 todo_write 和第三次写文件在同一条 assistant 消息里，建表时第 1 项
/// 已经是 [x]、第 2 项已经是 [~]，等于把做完的事回填成计划，用户在 77% 的过程里看不到进度）。
/// </summary>
internal static class TodoNudge
{
    /// <summary>未建清单就改到第几处文件时提醒一次。</summary>
    public const int WriteThreshold = 3;

    private const string TodoWriteTool = "todo_write";

    private const string TodoMarkTool = "todo_mark";

    /// <summary>该工具是否为任务清单整表写入（支持 <c>Plugin.fn</c> 写法，取末段、大小写不敏感）。</summary>
    public static bool IsTodoWriteTool(string? toolName) => EndsWith(toolName, TodoWriteTool);

    /// <summary>
    /// 该工具是否**刷新了清单**：整表写入或单项改状态都算。
    /// 两条提醒的判据都是「清单是否跟上实际进度」，<c>todo_mark</c> 改了一项同样是刷新——
    /// 若只认 <c>todo_write</c>，模型改用单项标记后，滞后提醒会把刚更新的清单当成没更新。
    /// </summary>
    public static bool IsTodoUpdateTool(string? toolName)
        => EndsWith(toolName, TodoWriteTool) || EndsWith(toolName, TodoMarkTool);

    private static bool EndsWith(string? toolName, string expected)
        => string.Equals(ToolFailure.ToolName(toolName), expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 本批之后是否应当注入提醒：**本批之前**还没建清单、未出清单的写操作累计到阈值、
    /// 且本轮没提醒过。纯函数，调用方直接用返回值判断并把 <c>nudged</c> 置位。
    ///
    /// <para>
    /// 第一个参数必须是「本批开始之前是否已建清单」，**不是**「本轮是否已 todo_write」：
    /// 后者会把「同一批里顺手补了个清单」也算作已遵守，于是清单来得比活还晚时提醒永远发不出去。
    /// </para>
    /// </summary>
    public static string? HintFor(bool todoWrittenBeforeBatch, int writesWithoutTodo, bool nudged)
        => !todoWrittenBeforeBatch && !nudged && writesWithoutTodo >= WriteThreshold ? Format() : null;

    /// <summary>终端一行提示（具体文案留给模型）。</summary>
    public static string ConsoleLine(int writes)
        => $"! 已改 {writes} 处文件仍未建立任务清单，已提醒模型先 todo_write";

    /// <summary>
    /// 清单已建立、却过了这么多步工具调用还没更新一次 → 说明面板上的进度已经落后于实际动作。
    ///
    /// 为什么需要：<see cref="HintFor"/> 只管「还没建清单」，一旦清单建好，这条提醒就整轮沉默。
    /// 实测会话 20261115-163855：16:43 建清单（第 1 项「侦察」标进行中），随后 22 次工具调用
    /// （读文件、edit_file、ask_questions），直到 16:49 才第二次 todo_write——这 6 分钟里
    /// 中区一直写着「侦察中」，用户看到的进度和实际进度完全脱节。
    ///
    /// 取 8 步：一次正常的「读两个文件 → 改一处 → 验证」大约 4~6 步，8 步还没更新说明
    /// 至少跨过了一个完整的子任务，此时提醒最有用；再小就会和「每步都催」没有区别。
    /// </summary>
    public const int StaleStepThreshold = 8;

    /// <summary>
    /// 清单滞后提醒：已有清单、还有未完成项、距上次更新跨过
    /// <see cref="StaleStepThreshold"/> 步、且本轮没提醒过。
    ///
    /// <paramref name="hasInProgress"/> 只影响文案（一项都没标进行中本身就是「清单没跟上」的
    /// 典型形态，单独点出来比笼统说「更新一下」更能让模型动手）。
    /// </summary>
    public static string? StaleHintFor(bool hasList, bool hasUnfinished, bool hasInProgress,
        int stepsSinceUpdate, bool nudged)
        => hasList && hasUnfinished && !nudged && stepsSinceUpdate >= StaleStepThreshold
            ? StaleFormat(hasInProgress)
            : null;

    /// <summary>终端一行提示。</summary>
    public static string StaleConsoleLine(int steps)
        => $"! 任务清单已 {steps} 步没更新，与实际进度脱节，已提醒模型重传清单";

    /// <summary>
    /// 滞后提醒文案。首句含固定片段「任务清单上的进度已经落后」供注入识别；
    /// 优先引导单项 <c>todo_mark</c>（状态变化本来就是逐项的，不必重抄整表），
    /// 只有清单结构也要改时才让模型走 <c>todo_write</c>。
    /// </summary>
    public static string StaleFormat(bool hasInProgress)
        => "⚠ 任务清单上的进度已经落后于实际动作：已经推进了多步，但清单从那时起没有更新过，"
         + "用户在中区看到的「当前步骤」是旧的。请立刻把清单补到当前状态："
         + "做完的用 todo_mark 标 completed、当前正在做的那一项标 in_progress、还没开始的标 pending"
         + "（target 传序号或内容片段即可，不必重传整表；要增删条目或调整顺序才用 todo_write）。"
         + (hasInProgress
             ? "如果标着 in_progress 的那项其实已经做完，这次就把它标成 completed，不要让它一直挂着。"
             : "清单里现在没有 in_progress 项——请把你手上正在做的这件事标进去。")
         + "清单的意义是让用户随时看到「做到哪了、还剩什么」，停留在旧状态等于没有这一栏。";

    /// <summary>
    /// 提醒文案：说清楚「传全量」「不许回填已完成的步骤」与「不是额外开销」，
    /// 消解模型省步数的动机。首句含固定片段供注入识别。
    /// </summary>
    public static string Format()
        => "⚠ 本轮已经改了多处文件，但还没有用 todo_write 建立任务清单。"
         + "请立刻把这次任务拆成具体步骤写进 todo_write：整表覆盖、每次传完整清单，"
         + "并把当前正在做的那一项标成 in_progress；之后每完成一项就更新状态。"
         + "清单要回答「接下来还要做什么」——不要把已经做完的步骤回填成 [v] 充数，"
         + "那样只是事后追认，用户依旧看不到后续编排。"
         + "清单不是额外开销——它会显示在终端让用户看到进度，也会随会话落盘、续聊后自动恢复，"
         + "连续压缩上下文时还会带上当前状态。只改动一两行的小修可以跳过这一步。";
}
