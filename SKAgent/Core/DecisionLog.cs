using System.Text;
using System.Text.Json;

namespace SKAgent.Core;

/// <summary>
/// 用户已确认的决策：clarify / ask_questions 的回答由**程序**记录，而不是指望模型在摘要里自己抄。
///
/// 为什么需要：实测会话 20261112-083427 里，用户通过 <c>ask_questions</c> 明确选了
/// 「仅查询时计算 + 提供『刷新公海』按钮，由人工或前端定时触发」，并交代了起算点与成交判定。
/// 但第 12 步的压缩把这两条答案压进了摘要，摘要里却只留下压缩前的旧结论
/// 「尚未确认是查询时计算还是定时任务，下一步调用 clarify 询问用户」——之后 14 份摘要
/// 全部继承这句、正文 96 步一字未变。模型于是实现了用户明确否掉的
/// <c>CustomerPublicScanWorker</c>（每天 02:00 的 BackgroundService），并在交付说明里
/// 把它写成规则的「真正的执行者」。
///
/// 根因不是模型不听话，而是**答案没有任何确定性载体**：文件清单、构建结论、任务清单都有
/// 程序维护的块（<c>&lt;read-files&gt;</c> / <c>&lt;build-state&gt;</c> / <c>&lt;task-state&gt;</c>），
/// 唯独「用户拍板了什么」只存在于一段会被摘要改写、被结构性折叠原样复制、被
/// <c>SummaryUpdateInstruction</c>「保留已有事实」规则冻结的模型正文里。
///
/// 本类的两道载体：
/// ① 系统提示的【用户已确认的决策】分节——每次模型请求都看得到，不依赖压缩；
/// ② 摘要尾部的 <c>&lt;decisions&gt;</c> 块——压缩后仍然存在，且由程序重新渲染，
///    与 <c>&lt;task-state&gt;</c> 一样不会随多轮压缩叠加或漂移。
///
/// 记录口径：只记「已提交的回答」（取消 / 沟通讨论不记）。非交互（管道 / -p / CI）下
/// Prompt 会直接采用默认项，模型收到的工具结果就是「用户确认了意图：…」，这里同样记录，
/// 保持「块里写的 ⟺ 模型当时看到的」一致。
/// </summary>
public sealed class DecisionLog
{
    /// <summary>一条已确认的决策（问题 + 用户选择）。</summary>
    /// <remarks>
    /// <see cref="Supersedes"/>：这条结论**推翻了**哪些旧问题。默认空。
    /// 存在的理由见 <see cref="Record(string?, string?, IReadOnlyList{string}?)"/>
    /// ——实测会话 20261120-144004 里「不碰契约」与「全量替换响应契约」曾长期并存。
    /// </remarks>
    public sealed record Decision(string Question, string Answer)
    {
        /// <summary>被这条结论取代的旧问题原文（作废条目，不再注入系统提示）。</summary>
        public IReadOnlyList<string> Supersedes { get; init; } = [];
    }

    /// <summary>
    /// 用户确认过的执行计划。只保留**最新一份**：计划按任务走，同一时刻只有一个「已确认、正在执行」的计划。
    ///
    /// <paramref name="Objective"/> 是**本会话的总目标**（第一版 understanding），
    /// <paramref name="Understanding"/> 是这一版计划自己理解的当前范围。两者分开存是为了修一类事故：
    ///
    /// 实测会话 20261116-075936，用户第 3 轮说「先找到 rea」，模型这次 show_intent 的
    /// understanding 写成「先把 rea 在本机的实际安装位置找出来……**只做定位，不做别的**」——
    /// 把「用 rea 逆向根目录的 EXE」这个真实目标整段删掉了。而无论是默认的「展示即记录」还是
    /// 确认框的 0 号选项，都走 <see cref="RecordPlan"/> 落盘：一旦记下，
    /// 被窄化的目标就会以【执行计划（程序记录）】每轮注入、压缩后还从 &lt;current-plan&gt; 还原，
    /// **主任务从此在上下文里没有任何载体**。目标只该被细化，不该被子步骤替换。
    /// </summary>
    public sealed record ApprovedPlan(string Understanding, string Plan)
    {
        /// <summary>本会话总目标（第一版 understanding）；旧数据 / 没有时为空串。</summary>
        public string Objective { get; init; } = "";

        /// <summary>
        /// 用户是否真的确认过这份计划。默认 true（旧数据 / 走确认框的路径）。
        ///
        /// <c>show_intent</c> 改为**默认不阻塞**后，计划在展示的同时就由程序记下来——
        /// 它仍然必须落盘（否则压缩一次计划正文就没了，3.245 修的就是这个），
        /// 但注入时的措辞不能再说「用户已经确认」：那是程序替用户说的话。
        /// 实测会话 20261126-214748：确认框阻塞了 868.9 秒（占整场 43%），用户并没有在看；
        /// 把「展示」与「确认」拆开之后，计划照常保留，措辞照实。
        /// </summary>
        public bool Confirmed { get; init; } = true;
    }

    /// <summary>最多保留多少条（更早的丢弃，防止长会话把摘要撑成第二个上下文）。</summary>
    public const int MaxEntries = 20;

    /// <summary>问题文本上限（摘要块要短到能被直接读）。</summary>
    public const int MaxQuestionLength = 200;

    /// <summary>答案文本上限（用户可能选一段很长的自定义回答）。</summary>
    public const int MaxAnswerLength = 400;

    /// <summary>计划正文上限：计划本来就是多步列表，比单条答案长，但也得能塞进摘要。</summary>
    public const int MaxPlanLength = 1200;

    /// <summary>最多保留多少条已作废结论（更早的丢弃）。它只用来告诉模型「别走回老路」。</summary>
    public const int MaxSuperseded = 8;

    /// <summary>作废条目在摘要块里的前缀（<see cref="FormatBlock"/> 写入、<see cref="ParseBlock"/> 跳过）。</summary>
    internal const string SupersededMarker = "[已作废] ";

    /// <summary>
    /// 计划「已展示但用户没确认」的标记：写进 &lt;current-plan&gt; 的 <c>- 状态：</c> 行，
    /// 也认在 <c>role="plan"</c> 会话行的 <c>status</c> 键上。见 <see cref="ApprovedPlan.Confirmed"/>。
    /// </summary>
    internal const string UnconfirmedMarker = "已展示、用户未确认";

    private readonly object _lock = new();
    private readonly List<Decision> _items = [];
    /// <summary>被新结论推翻的旧结论。不再作为有效约束注入，但保留原文，防止模型照着老结论返工。</summary>
    private readonly List<Decision> _superseded = [];
    private ApprovedPlan? _plan;
    /// <summary>程序持有的会话总目标（见 <see cref="SessionObjective"/>）；空串 = 还没有。</summary>
    private string _objective = "";

    /// <summary>
    /// 新决策落库回调（宿主用来写会话文件并刷新系统提示）。
    /// 只在新条目（或答案改变）时触发；从旧摘要继承、续聊恢复走 <see cref="Load"/>，不触发。
    /// </summary>
    public Action<Decision>? OnRecorded { get; set; }

    /// <summary>当前决策快照（供摘要渲染、系统提示与测试读取）。</summary>
    public IReadOnlyList<Decision> Items
    {
        get { lock (_lock) return _items.ToArray(); }
    }

    /// <summary>被取代作废的旧结论（供系统提示渲染「这些已经不成立」）。</summary>
    public IReadOnlyList<Decision> Superseded
    {
        get { lock (_lock) return _superseded.ToArray(); }
    }

    /// <summary>
    /// 规范化 supersedes：去空白、去重、去掉与本条问题相同的那一项（自我取代没有意义）。
    /// </summary>
    internal static IReadOnlyList<string> NormalizeSupersedes(IReadOnlyList<string>? supersedes, string question)
    {
        if (supersedes is null || supersedes.Count == 0) return [];
        var result = new List<string>();
        foreach (var raw in supersedes)
        {
            var s = Normalize(raw, MaxQuestionLength);
            if (s.Length == 0 || string.Equals(s, question, StringComparison.Ordinal)) continue;
            if (!result.Contains(s, StringComparer.Ordinal)) result.Add(s);
        }
        return result;
    }

    /// <summary>调用方必须持有 <see cref="_lock"/>：把被取代的条目移出有效列表、记进作废列表。</summary>
    private void ApplySupersedes(Decision decision)
    {
        foreach (var old in decision.Supersedes)
        {
            var index = _items.FindIndex(d => string.Equals(d.Question, old, StringComparison.Ordinal));
            if (index < 0) continue;   // 已在更早的取代里作废，或根本没有这一条
            var removed = _items[index];
            _items.RemoveAt(index);
            _superseded.RemoveAll(d => string.Equals(d.Question, removed.Question, StringComparison.Ordinal));
            _superseded.Add(removed);
            while (_superseded.Count > MaxSuperseded) _superseded.RemoveAt(0);
        }
    }

    /// <summary>当前条数（对话循环用它判断「本轮是否新拿到了结论」）。</summary>
    public int Count
    {
        get { lock (_lock) return _items.Count; }
    }

    /// <summary>用户已确认、正在执行的计划（没有则为 null）。</summary>
    public ApprovedPlan? CurrentPlan
    {
        get { lock (_lock) return _plan; }
    }

    /// <summary>
    /// 新计划落库回调（宿主写会话文件并刷新系统提示）。计划变更（含被新计划替换）时触发。
    /// </summary>
    public Action<ApprovedPlan>? OnPlanRecorded { get; set; }

    /// <summary>
    /// 记录执行计划。**这是压缩后唯一能确定性还原「当时打算怎么做」的载体**：
    /// 实测会话 20261114-100017 第 17 步压缩（267k → 67k 单位、102 → 8 条消息）后，
    /// 只剩用户的一句原始指令和 &lt;task-state&gt; 清单，计划正文与
    /// <c>show_intent</c> 的回执全部丢失，模型于是在下一步
    /// 重新就「前端那步还做不做」发问——而这一版计划用户早就看到了。
    /// 与 <see cref="Record"/> 同一口径：只记真正落到展示的计划，取消 / 沟通讨论 / 只读侦察不记。
    /// 内容与上次相同时返回 false（不重复落盘）。
    /// <para>
    /// <paramref name="confirmed"/> 为 false 表示这是 <c>show_intent</c> **展示即记录**的那条路径
    /// （默认不阻塞，用户并没有做选择）。正文照样落盘与注入——计划需要跨压缩存活——
    /// 但注入措辞不能说成「用户已经确认」，见 <see cref="ApprovedPlan.Confirmed"/>。
    /// </para>
    /// </summary>
    public bool RecordPlan(string? understanding, string? plan, string? objective = null, bool confirmed = true)
    {
        var u = Normalize(understanding, MaxQuestionLength);
        var p = Normalize(plan, MaxPlanLength);
        if (p.Length == 0) return false;

        ApprovedPlan next;
        lock (_lock)
        {
            // 总目标只在「第一次拿到」时确定：没有旧的、也没显式传，就用这一版的 understanding。
            // 之后无论模型把 understanding 收窄成什么子步骤，总目标都不跟着变——
            // 这正是本字段存在的意义（见 <see cref="ApprovedPlan"/> 注释里的事故）。
            var o = Normalize(objective, MaxQuestionLength);
            if (o.Length == 0) o = _plan is { Objective.Length: > 0 } ? _plan.Objective : u;
            next = new ApprovedPlan(u, p) { Objective = o, Confirmed = confirmed };
            if (_plan == next) return false;
            _plan = next;
        }
        OnPlanRecorded?.Invoke(next);
        return true;
    }

    /// <summary>用已知计划恢复（续聊 / 从旧摘要继承）。不触发 <see cref="OnPlanRecorded"/>。</summary>
    public void LoadPlan(ApprovedPlan? plan)
    {
        if (plan is null || string.IsNullOrWhiteSpace(plan.Plan)) return;
        // 续聊恢复：会话里落盘的 objective 也要跟着回来，否则重启后总目标没了，只剩最后一版的子步骤。
        RecordObjective(plan.Objective);
        var understanding = Normalize(plan.Understanding, MaxQuestionLength);
        var objective = Normalize(plan.Objective, MaxQuestionLength);
        var restored = new ApprovedPlan(understanding, Normalize(plan.Plan, MaxPlanLength))
        {
            // 旧会话行里没有 objective：退回这一版的 understanding（旧语义下它就是目标）。
            Objective = objective.Length > 0 ? objective : understanding,
            Confirmed = plan.Confirmed,
        };
        lock (_lock) _plan = restored;
    }

    /// <summary>
    /// 上一版摘要有 &lt;current-plan&gt;、本实例没有时补回来（与 <see cref="MergeFromSummary"/> 同口径：
    /// 活实例优先，摘要只做兜底）。
    /// </summary>
    public void MergePlanFromSummary(string? summary)
    {
        var fromSummary = ParsePlanBlock(summary);
        if (fromSummary is null) return;
        RecordObjective(fromSummary.Objective);
        lock (_lock)
        {
            if (_plan is not null) return;
            _plan = fromSummary;
        }
    }

    /// <summary>
    /// 本会话的**总目标**：程序记下的那个（由 &lt;see cref="RecordObjective"/&gt; 写入），
    /// 没有时退回已确认计划里的目标。
    ///
    /// 存在的意义是把「用户一开始要做什么」从模型的措辞里拿出来，变成程序持有的确定性事实。
    /// 实测会话 20261116-075936 第 3 轮，模型把目标改写成「先找到 rea……只做定位，不做别的」——
    /// 主任务「用 rea 逆向根目录的 EXE」在上下文里就此消失。总目标一旦丢失，后面每一版计划
    /// 都是在给子步骤做优化。供 <c>show_intent</c> 回显、供系统提示核对是否跑偏。
    /// </summary>
    public string SessionObjective
    {
        get
        {
            lock (_lock)
            {
                if (_objective.Length > 0) return _objective;
                if (_plan is { } plan)
                {
                    if (!string.IsNullOrWhiteSpace(plan.Objective)) return plan.Objective;
                    if (!string.IsNullOrWhiteSpace(plan.Understanding)) return plan.Understanding;
                }
                return "";
            }
        }
    }

    /// <summary>
    /// 记下会话总目标。**只记第一次**：用户中途说「先找到 rea」是把大任务拆成子步骤，
    /// 不是换了个目标；若允许覆盖，总目标会跟着模型的措辞一路窄化到消失。
    /// 真正换了任务时用户会明确说，届时由调用方传 <paramref name="replace"/>=true
    /// （<c>/goal create|edit</c> 与 <c>show_intent(replaceGoal: true)</c> 两处）。
    /// 返回是否真的写入了。
    /// </summary>
    public bool RecordObjective(string? objective, bool replace = false)
    {
        var o = Normalize(objective, MaxQuestionLength);
        if (o.Length == 0) return false;
        lock (_lock)
        {
            if (_objective.Length > 0 && !replace) return false;
            if (string.Equals(_objective, o, StringComparison.Ordinal)) return false;
            _objective = o;
            return true;
        }
    }

    /// <summary>
    /// 记录一条决策。同一问题重复回答时以**最后一次**为准（移到末尾，保留最新结论）。
    /// 返回是否真的新增/改变了内容（空文本、答案未变返回 false）。
    /// </summary>
    /// <param name="supersedes">
    /// 被这条结论**推翻**的旧问题原文（可为空）。模型在 clarify / ask_questions 里显式声明。
    ///
    /// 为什么必须有这个入口：旧实现只按「问题原文完全相同」去重，于是同一件事换个问法就是两条独立结论，
    /// 而且两条都以「不可推翻」注入。实测会话 20261120-144004：14:51 用户拍板「只统一，不碰契约」，
    /// 15:29 又拍板「全量替换响应契约（推翻之前『不碰契约』的决定）」——两条并存，
    /// 模型无法判断哪条有效，整个会话调了 9 次 clarify + 3 次 ask_questions，其中 4 次就是
    /// 在反复复述这个矛盾。**显式声明**（而不是按措辞猜相似度）是因为「哪条被推翻」只有模型/用户知道，
    /// 按字符串相似度猜会在「改的是相邻但无关的两件事」时误删有效结论。
    /// </param>
    public bool Record(string? question, string? answer, IReadOnlyList<string>? supersedes = null)
    {
        var q = Normalize(question, MaxQuestionLength);
        var a = Normalize(answer, MaxAnswerLength);
        if (q.Length == 0 || a.Length == 0) return false;

        Decision decision;
        lock (_lock)
        {
            var index = _items.FindIndex(d => string.Equals(d.Question, q, StringComparison.Ordinal));
            if (index >= 0)
            {
                if (string.Equals(_items[index].Answer, a, StringComparison.Ordinal)) return false;
                _items.RemoveAt(index);
            }
            decision = new Decision(q, a) { Supersedes = NormalizeSupersedes(supersedes, q) };
            _items.Add(decision);
            ApplySupersedes(decision);
            while (_items.Count > MaxEntries) _items.RemoveAt(0);
        }

        // 回调放在锁外：宿主会落盘、重建系统提示，不能让它们占着锁。
        OnRecorded?.Invoke(decision);
        return true;
    }

    /// <summary>用已知条目整体替换（续聊恢复 / 从旧摘要继承）。不触发 <see cref="OnRecorded"/>。</summary>
    public void Load(IEnumerable<Decision> items)
    {
        var normalized = new List<Decision>();
        var superseded = new List<Decision>();
        foreach (var item in items ?? [])
        {
            var q = Normalize(item.Question, MaxQuestionLength);
            var a = Normalize(item.Answer, MaxAnswerLength);
            if (q.Length == 0 || a.Length == 0) continue;
            normalized.RemoveAll(d => string.Equals(d.Question, q, StringComparison.Ordinal));
            var decision = new Decision(q, a) { Supersedes = NormalizeSupersedes(item.Supersedes, q) };
            normalized.Add(decision);
            // 回放时同样要把被取代的移出去，否则续聊后两条又并存了。
            foreach (var old in decision.Supersedes)
            {
                var index = normalized.FindIndex(d => string.Equals(d.Question, old, StringComparison.Ordinal));
                if (index < 0) continue;
                var removed = normalized[index];
                normalized.RemoveAt(index);
                superseded.RemoveAll(d => string.Equals(d.Question, removed.Question, StringComparison.Ordinal));
                superseded.Add(removed);
            }
        }
        while (normalized.Count > MaxEntries) normalized.RemoveAt(0);
        while (superseded.Count > MaxSuperseded) superseded.RemoveAt(0);

        lock (_lock)
        {
            _items.Clear();
            _items.AddRange(normalized);
            _superseded.Clear();
            _superseded.AddRange(superseded);
        }
    }

    /// <summary>
    /// 把上一版摘要里的 <c>&lt;decisions&gt;</c> 并回本实例（当前已有的问题优先，不覆盖）。
    /// 纯防御：正常情况下决策都在活实例里，只有「摘要有、实例没有」才需要补
    /// （例如摘要由更早的进程写就、或实例被 /rewind 重建）。
    /// </summary>
    public void MergeFromSummary(string? summary)
    {
        var existing = new HashSet<string>(Items.Select(d => d.Question), StringComparer.Ordinal);
        var added = new List<Decision>();
        foreach (var decision in ParseBlock(summary))
            if (existing.Add(decision.Question))
                added.Add(decision);

        // 摘要里标成「已作废」的条目同样要并回：只并有效条目的话，实例里原有的旧结论
        // 会留在有效列表里，与新结论又并存了。
        var superseded = ParseSupersededBlock(summary);

        if (added.Count == 0 && superseded.Count == 0) return;
        lock (_lock)
        {
            foreach (var decision in added)
            {
                _items.RemoveAll(d => string.Equals(d.Question, decision.Question, StringComparison.Ordinal));
                _items.Add(decision);
                ApplySupersedes(decision);
            }
            foreach (var old in superseded)
            {
                var index = _items.FindIndex(d => string.Equals(d.Question, old.Question, StringComparison.Ordinal));
                if (index < 0) continue;
                _items.RemoveAt(index);
                _superseded.RemoveAll(d => string.Equals(d.Question, old.Question, StringComparison.Ordinal));
                _superseded.Add(old);
            }
            while (_items.Count > MaxEntries) _items.RemoveAt(0);
            while (_superseded.Count > MaxSuperseded) _superseded.RemoveAt(0);
        }
    }

    /// <summary>
    /// 把决策列表渲染成摘要尾部的 &lt;decisions&gt; 块；没有记录返回空串。
    /// <paramref name="superseded"/> 非空时追加一小节「已作废的旧结论」——不写回有效列表，
    /// 但要让模型知道「这条已经不算数了」，否则它可能照着旧结论返工。
    /// </summary>
    public static string FormatBlock(IReadOnlyList<Decision>? items, IReadOnlyList<Decision>? superseded = null)
    {
        if ((items is null || items.Count == 0) && (superseded is null || superseded.Count == 0)) return "";

        var sb = new StringBuilder();
        sb.Append("\n\n<decisions>\n");
        if (items is { Count: > 0 })
        {
            sb.Append("（用户已经明确拍板的问题与答案，由程序记录。这些是**结论**，")
              .Append("不要再当成待确认事项、也不要再问一遍；计划与清单若与它们冲突，以这里为准）\n");
            foreach (var item in items)
                sb.Append("- ").Append(item.Question).Append(" → ").Append(item.Answer).Append('\n');
        }
        if (superseded is { Count: > 0 })
        {
            // 前缀「- [已作废]」也是 ParseBlock 的跳过标记：回放时不还原成有效结论。
            sb.Append("（以下结论已被用户后来的决定取代，**不再有效**。不要据此继续，也不要再问一遍）\n");
            foreach (var old in superseded)
                sb.Append("- [已作废] ").Append(old.Question).Append(" → ").Append(old.Answer).Append('\n');
        }
        sb.Append("</decisions>");
        return sb.ToString();
    }

    /// <summary>
    /// 把已确认的计划渲染成摘要尾部的 &lt;current-plan&gt; 块；没有计划返回空串。
    /// 单行（计划里的换行折成「；」）——块要短到能被直接读，又不是给模型抄正文用的，
    /// 它只是「这件事用户已经批过、别再问一遍」的确定性凭据。
    /// </summary>
    public static string FormatPlanBlock(ApprovedPlan? plan)
    {
        if (plan is null || string.IsNullOrWhiteSpace(plan.Plan)) return "";
        var sb = new StringBuilder();
        sb.Append("\n\n<current-plan>\n");
        if (plan.Confirmed)
        {
            sb.Append("（用户已确认、正在执行的计划，由程序记录。执行途中不要就计划本身再发问；")
              .Append("只有出现与计划冲突的新信息时才停下确认）\n");
        }
        else
        {
            // 展示即记录：计划是真的（要继续做），但「用户点头」不是真的。
            sb.Append("（**已展示给用户、用户尚未逐条确认**的计划，由程序记录。按它继续执行即可；")
              .Append("用户随时可以用一句话改方向——收到新要求时以新要求为准，不要拿这份计划去驳用户）\n");
        }
        if (!string.IsNullOrWhiteSpace(plan.Objective))
            sb.Append("- 总目标：").Append(plan.Objective).Append('\n');
        if (!string.IsNullOrWhiteSpace(plan.Understanding))
            sb.Append("- 当前步骤：").Append(plan.Understanding).Append('\n');
        // 未确认的计划只写一行标记：正文一样要留（压缩后靠它继续），但不能冒充用户拍过板。
        if (!plan.Confirmed) sb.Append("- 状态：").Append(UnconfirmedMarker).Append('\n');
        sb.Append("- 计划：").Append(plan.Plan).Append('\n');
        sb.Append("</current-plan>");
        return sb.ToString();
    }

    /// <summary>从摘要里读出 &lt;current-plan&gt; 块（缺块/残缺返回 null）。</summary>
    public static ApprovedPlan? ParsePlanBlock(string? summary)
    {
        if (string.IsNullOrEmpty(summary)) return null;
        var body = ExtractTagBlock(summary, "current-plan");
        if (body is null) return null;

        string? understanding = null;
        var objective = "";
        var plan = "";
        var confirmed = true;   // 旧块没有「- 状态：」行：那时只有确认框路径，按已确认读
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim();
            // 旧版摘要写的是「- 目标：」，语义上就是当前这一版的 understanding（那时还没有总目标字段）；
            // 新版两者分开写。两个键都要认，否则续聊后旧块会被整段丢掉。
            if (line.StartsWith("- 总目标：", StringComparison.Ordinal))
                objective = Normalize(line["- 总目标：".Length..], MaxQuestionLength);
            else if (line.StartsWith("- 当前步骤：", StringComparison.Ordinal))
                understanding = Normalize(line["- 当前步骤：".Length..], MaxQuestionLength);
            else if (line.StartsWith("- 目标：", StringComparison.Ordinal) && understanding is null)
                understanding = Normalize(line["- 目标：".Length..], MaxQuestionLength);
            else if (line.StartsWith("- 状态：", StringComparison.Ordinal))
                confirmed = !line["- 状态：".Length..].Contains(UnconfirmedMarker, StringComparison.Ordinal);
            else if (line.StartsWith("- 计划：", StringComparison.Ordinal))
                plan = Normalize(line["- 计划：".Length..], MaxPlanLength);
        }
        if (string.IsNullOrWhiteSpace(plan)) return null;
        return new ApprovedPlan(understanding ?? "", plan)
        {
            Objective = objective.Length > 0 ? objective : (understanding ?? ""),
            Confirmed = confirmed,
        };
    }

    /// <summary>从会话行回放已确认的计划（续聊 / /rewind 用）：取最后一条 <c>role="plan"</c>。</summary>
    public static ApprovedPlan? ParsePlanFromLines(IReadOnlyList<string>? lines)
    {
        ApprovedPlan? last = null;
        if (lines is null) return null;
        foreach (var line in lines)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!root.TryGetProperty("role", out var role) || role.GetString() != "plan") continue;
                var u = root.TryGetProperty("understanding", out var uv) ? uv.GetString() : null;
                var o = root.TryGetProperty("objective", out var ov) ? ov.GetString() : null;
                var p = root.TryGetProperty("plan", out var pv) ? pv.GetString() : null;
                var s = root.TryGetProperty("status", out var sv) ? sv.GetString() : null;
                p = Normalize(p, MaxPlanLength);          // 空计划行视为作废（用户改道了）
                if (p.Length == 0) { last = null; continue; }
                var understanding = Normalize(u, MaxQuestionLength);
                last = new ApprovedPlan(understanding, p)
                {
                    // 旧会话行没有 objective：那时 understanding 就是目标。
                    Objective = Normalize(o, MaxQuestionLength) is { Length: > 0 } obj ? obj : understanding,
                    // 旧会话行没有 status 键：那时只有确认框路径，按已确认读。
                    Confirmed = s is null || !s.Contains(UnconfirmedMarker, StringComparison.Ordinal),
                };
            }
            catch
            {
                // 单行损坏时跳过，不影响其它记录
            }
        }
        return last;
    }

    /// <summary>取 &lt;tag&gt;…&lt;/tag&gt; 之间的正文（缺块/残缺返回 null）。</summary>
    private static string? ExtractTagBlock(string summary, string tag)
    {
        var open = "<" + tag + ">";
        var close = "</" + tag + ">";
        var start = summary.IndexOf(open, StringComparison.Ordinal);
        if (start < 0) return null;
        start += open.Length;
        var end = summary.IndexOf(close, start, StringComparison.Ordinal);
        return end < 0 ? null : summary[start..end];
    }

    /// <summary>从摘要里读出 &lt;decisions&gt; 块（缺块/残缺返回空列表）。</summary>
    /// <remarks>
    /// 带 <c>- [已作废] </c> 前缀的行**跳过**：那是 <see cref="FormatBlock"/> 渲染出来告诉模型
    /// 「这条不算数了」的，还原成有效结论就与本意相反了。
    /// </remarks>
    public static IReadOnlyList<Decision> ParseBlock(string? summary) => ParseDecisionBlock(summary, superseded: false);

    /// <summary>
    /// 从摘要里读出被标成 <c>- [已作废] </c> 的旧结论。
    /// <para>
    /// 单独提供是因为 <see cref="MergeFromSummary"/> 要把「谁作废了谁」一并并回：只并有效条目的话，
    /// 实例里原有的旧结论会留在有效列表里，两条矛盾结论又并存了。
    /// </para>
    /// </summary>
    public static IReadOnlyList<Decision> ParseSupersededBlock(string? summary) => ParseDecisionBlock(summary, superseded: true);

    private static IReadOnlyList<Decision> ParseDecisionBlock(string? summary, bool superseded)
    {
        var result = new List<Decision>();
        if (string.IsNullOrEmpty(summary)) return result;

        var open = "<decisions>";
        var close = "</decisions>";
        var start = summary.IndexOf(open, StringComparison.Ordinal);
        if (start < 0) return result;
        start += open.Length;
        var end = summary.IndexOf(close, start, StringComparison.Ordinal);
        if (end < 0) return result;

        foreach (var raw in summary[start..end].Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("- ", StringComparison.Ordinal)) continue;   // 跳过说明行
            var body = line[2..];
            var isSuperseded = body.StartsWith(SupersededMarker, StringComparison.Ordinal);
            if (isSuperseded != superseded) continue;
            if (isSuperseded) body = body[SupersededMarker.Length..];
            var arrow = body.IndexOf(" → ", StringComparison.Ordinal);
            if (arrow <= 0) continue;
            var q = Normalize(body[..arrow], MaxQuestionLength);
            var a = Normalize(body[(arrow + 3)..], MaxAnswerLength);
            if (q.Length == 0 || a.Length == 0) continue;
            result.Add(new Decision(q, a));
        }
        return result;
    }

    /// <summary>
    /// 从会话行里回放决策记录（续聊 / /rewind 用）。只认 <c>role="decision"</c> 行，
    /// 同一问题后出现的覆盖先出现的（与 <see cref="Record"/> 口径一致）。坏行跳过。
    /// </summary>
    public static IReadOnlyList<Decision> ParseFromLines(IReadOnlyList<string>? lines)
    {
        var result = new List<Decision>();
        if (lines is null) return result;

        foreach (var line in lines)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!root.TryGetProperty("role", out var role) || role.GetString() != "decision") continue;
                var q = root.TryGetProperty("question", out var qv) ? qv.GetString() : null;
                var a = root.TryGetProperty("answer", out var av) ? av.GetString() : null;
                q = Normalize(q, MaxQuestionLength);
                a = Normalize(a, MaxAnswerLength);
                if (q is not { Length: > 0 } || a is not { Length: > 0 }) continue;
                // 取代声明同样要回放：续聊后旧结论若又回到有效列表，等于没取代过。
                var supersedes = new List<string>();
                if (root.TryGetProperty("supersedes", out var sv) && sv.ValueKind == JsonValueKind.Array)
                    foreach (var item in sv.EnumerateArray())
                        if (item.GetString() is { Length: > 0 } s) supersedes.Add(s);
                result.RemoveAll(d => string.Equals(d.Question, q, StringComparison.Ordinal));
                var record = new Decision(q, a) { Supersedes = NormalizeSupersedes(supersedes, q) };
                result.Add(record);
                foreach (var old in record.Supersedes)
                    result.RemoveAll(d => string.Equals(d.Question, old, StringComparison.Ordinal));
            }
            catch
            {
                // 单行损坏时跳过，不影响其它记录
            }
        }

        while (result.Count > MaxEntries) result.RemoveAt(0);
        return result;
    }

    /// <summary>压成一行并截断（问题与答案都要能塞进一行摘要）。</summary>
    internal static string Normalize(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var oneLine = text.ReplaceLineEndings(" ").Trim();
        if (maxLength > 0 && oneLine.Length > maxLength)
            oneLine = oneLine[..Math.Max(0, maxLength - 1)].TrimEnd() + "…";
        return oneLine;
    }
}
