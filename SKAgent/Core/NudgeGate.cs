using System.Text;

namespace SKAgent.Core;

/// <summary>一条提醒的登记信息。</summary>
/// <param name="Id">稳定标识（写进 <c>DisabledNudges</c> 的就是它，不要为了「好看」改）。</param>
/// <param name="Title">给人看的名字（<c>/nudges</c> 列表用）。</param>
/// <param name="Description">它盯的是什么问题。</param>
/// <param name="CanDisable">
/// 能否关闭。<c>false</c> 是安全类护栏——它们拦的是**已经发生的错误**（覆写缩短、危险命令、
/// 同一个失败调用反复重试），关掉不会「少几句唠叨」，而是直接失去保护。
/// </param>
/// <param name="Aliases">接受的写法别名（大小写、连字符/下划线都归一）。</param>
internal sealed record NudgeInfo(
    string Id,
    string Title,
    string Description,
    bool CanDisable = true,
    params string[] Aliases);

/// <summary>
/// 提醒/护栏的总闸门：**能不能触发**（<see cref="Allow"/>）与**触发了几次**（<see cref="Hit"/>）。
///
/// <para>
/// 背景：这个 Agent 有十几种启发式提醒（催计划、催清单、催验证、侦察预算…），每一条都是从
/// 一次真实跑偏反推出来的，但此前既没有开关也没有命中统计——于是**无法判断哪条还有用**。
/// 纯文案提醒被实测无视过很多次（连续 3 次读到空清单仍不建清单、同一个执行者问题问了三次），
/// 究竟是「提醒不够重」还是「这条启发式根本不成立」，只有看了命中率才谈得上取舍。
/// </para>
///
/// <para>
/// 开关只影响**注入**，不影响计数推进：关掉的那条仍然照常累计它自己的状态量。
/// 这样重新打开时行为可预期（不会因为关了一阵子就把计数清零），也不会拖累相邻的提醒
/// （比如 <c>intent</c> 与 <c>todo</c> 共用 <c>batchWrites</c> 的累加）。
/// </para>
///
/// <para>
/// 统计口径是**进程内累计**：<see cref="Hit"/> 自增，宿主每轮结束时取差分写进会话文件
/// （<c>role:"nudge"</c>），<c>/stats</c> 聚合跨会话——统计必须跨会话才有意义，
/// 单个会话里每条提醒最多响一两次，看不出趋势。
/// </para>
/// </summary>
internal static class NudgeGate
{
    /// <summary>全部可登记的提醒。顺序即 <c>/nudges</c> 的展示顺序（按发生时机排列）。</summary>
    internal static readonly IReadOnlyList<NudgeInfo> All =
    [
        new("time_driven", "时间驱动需求闸门",
            "需求里有「自动/定时/超期」却没交代由谁触发 → 第一次请求前就要求说清执行者"),
        new("step_budget", "步数预算预警",
            "跨过 50%/80% 工具步数时告诉模型还剩多少、该收尾了"),
        new("intent", "计划优先（第二处写入）",
            "本轮还没 show_intent 就改到第二处文件 → 要求先补计划再继续；已有程序记录的计划时改为提醒按既有计划继续、无需重新展示"),
        new("intent_plan_exists", "已有计划提醒",
            "已有程序记录的计划（【执行计划（程序记录）】），本轮又对同一任务改到第二处文件 → 提醒按既有计划继续、无需重新 show_intent"),
        new("intent_recon", "侦察期催计划",
            "连续几批只读侦察仍不出计划 → 更早的一次性提醒",
            true, "intent-early"),
        new("intent_repeat", "重复展示计划",
            "本轮已经 show_intent 过又调一次 → 要求改为修订正文",
            true, "intent-repeat"),
        new("intent_long", "长轮次无计划",
            "本轮跑了 20 步工具调用仍没有 show_intent → 要求摊开计划并回查已做的部分",
            true, "intent-long", "intent_steps"),
        new("decision", "已拍板结论未进计划",
            "用户已通过 clarify/ask_questions 定了方案，模型却直接开写 → 把结论原文摆回计划里"),
        new("todo", "任务清单提醒",
            "本轮还没 todo_write 就改到第三处文件 → 要求先列清单"),
        new("todo_stale", "任务清单滞后",
            "清单建好后连续 8 步没更新 → 中区显示的进度已落后于实际动作，要求重传清单",
            true, "todo-stale"),
        new("verify_density", "改完不验证",
            "连续改了几处文件却没跑过构建/测试 → 分级提醒；到硬阈值强制只开放验证工具",
            true, "verify"),
        new("verify_stale", "验证过期",
            "验证成功之后又改了文件 → 那次验证不再代表当前代码，要求重新验证",
            true, "stale"),
        new("recon", "侦察预算",
            "连续多步只读不写 → 分级提醒；到硬阈值强制只开放写类工具",
            true, "recon_budget"),
        new("mindset", "换思路提醒",
            "一轮里换了多个不同调用仍接连失败 → 点明这是思路堵死而不是参数写错，并列出该换的方向",
            true, "distinct_failures"),
        new("read_budget", "重复读取预算",
            "同一个文件本会话被反复整读 → 建议先用 grep 定位或改 offset/limit",
            true, "read"),
        new("knowledge", "收尾沉淀提醒",
            "本轮交付了产物却一次 note_knowledge 都没有 → 提醒记一条经验"),
        new("delivery", "交付真实性闸门",
            "模型声称预算耗尽却把成品代码贴进正文 → 打回一次，要求真的落盘"),
        new("delivery_verify", "交付验证闸门",
            "本轮改过项目文件却没成功跑过构建/测试、验证后又改、修 bug 类任务没跑测试、清单陈旧 → 拦一次收尾，要求先验证",
            true, "verify_delivery", "delivery-verify"),
        new("status_query", "执行中进度询问",
            "清单没做完时用户问「做到哪了」→ 标注为进度询问：答完继续，不要当成任务结束",
            true, "status"),
        new("status_continue", "进度询问后续做",
            "回答了进度询问就收尾、清单仍有未完成项 → 自动续一次，把剩下的做完"),

        // 以下不可关闭：它们拦的是已经发生或即将发生的破坏性动作。
        new("write_guard", "覆写缩短保护",
            "写入内容比原文件短很多 → 拦截，避免整篇文件被一段片段覆盖（安全类，不可关闭）",
            false),
        new("command_guard", "危险命令护栏",
            "rm -rf /、格式化磁盘、改系统配置等命令 → 拦截或要求审批（安全类，不可关闭）",
            false),
        new("tool_repeat", "重复失败拦截",
            "同一个调用连续失败多次 → 直接拦截，不再白烧往返（安全类，不可关闭）",
            false),
        new("failure_escalate", "失败升级提醒",
            "连续/不同签名/多个类别失败到更高阈值 → 再响一次，这次给动作（收紧工具集或停下来问用户）",
            false),
    ];

    private static readonly object _gate = new();
    private static readonly Dictionary<string, NudgeInfo> _byId = BuildIndex();
    private static readonly Dictionary<string, int> _hits = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> _skips = new(StringComparer.Ordinal);
    private static HashSet<string> _disabled = new(StringComparer.Ordinal);

    private static Dictionary<string, NudgeInfo> BuildIndex()
    {
        var index = new Dictionary<string, NudgeInfo>(StringComparer.Ordinal);
        foreach (var info in All)
        {
            index[Normalize(info.Id)] = info;
            foreach (var alias in info.Aliases)
                index.TryAdd(Normalize(alias), info);
        }
        return index;
    }

    /// <summary>归一化写法：小写、连字符/空格转下划线。</summary>
    private static string Normalize(string? value)
        => (value ?? "").Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');

    /// <summary>
    /// 按设置装配开关。<paramref name="unknown"/> 带回不认识的名字（拼错的开关不该静默无效——
    /// 用户以为关掉了，实际还在响）。安全类里被点名关闭的也一并带回，它们**不会被关掉**。
    /// </summary>
    internal static void Configure(
        IEnumerable<string>? disabled,
        out IReadOnlyList<string> unknown,
        out IReadOnlyList<string> protectedNames)
    {
        var unknownNames = new List<string>();
        var protectedHits = new List<string>();
        var next = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in disabled ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var key = Normalize(raw);
            if (!_byId.TryGetValue(key, out var info))
            {
                unknownNames.Add(raw.Trim());
                continue;
            }
            if (!info.CanDisable)
            {
                protectedHits.Add(info.Id);
                continue;
            }
            next.Add(info.Id);
        }

        lock (_gate) _disabled = next;
        unknown = unknownNames;
        protectedNames = protectedHits;
    }

    /// <summary>这条提醒现在是否启用。未登记的名字按「启用」处理（新提醒忘了登记也不会静默失效）。</summary>
    internal static bool Allow(string id)
    {
        var key = Normalize(id);
        if (!_byId.TryGetValue(key, out var info)) return true;
        lock (_gate) return !_disabled.Contains(info.Id);
    }

    /// <summary>记一次命中（只有真的注入了才调用，被开关挡掉的记 <see cref="Skip"/>）。</summary>
    internal static void Hit(string id)
    {
        var key = Normalize(id);
        if (!_byId.TryGetValue(key, out var info)) info = new NudgeInfo(key, key, "");
        lock (_gate)
        {
            _hits.TryGetValue(info.Id, out var n);
            _hits[info.Id] = n + 1;
        }
        AgentTelemetry.RecordNudge(info.Id, fired: true);
    }

    /// <summary>被开关挡掉的次数（用来区分「提醒没触发」和「触发了但被关掉」）。</summary>
    internal static void Skip(string id)
    {
        var key = Normalize(id);
        if (!_byId.TryGetValue(key, out var info)) info = new NudgeInfo(key, key, "");
        lock (_gate)
        {
            _skips.TryGetValue(info.Id, out var n);
            _skips[info.Id] = n + 1;
        }
        AgentTelemetry.RecordNudge(info.Id, fired: false);
    }

    /// <summary>
    /// 一次调用判定：<paramref name="shouldFire"/> 为真时看开关——开着就 +1 并返回 true；
    /// 关着就记一次 skip 并返回 false。把「算条件」与「过闸门」合成一处，
    /// 调用点就不会出现「忘了记 stats」或「关掉了还在注入」。
    /// </summary>
    internal static bool Fire(string id, bool shouldFire)
    {
        if (!shouldFire) return false;
        if (!Allow(id)) { Skip(id); return false; }
        Hit(id);
        return true;
    }

    /// <summary>当前命中计数快照（宿主每轮结束取差分落盘）。</summary>
    internal static IReadOnlyDictionary<string, int> Snapshot()
    {
        lock (_gate) return new Dictionary<string, int>(_hits, StringComparer.Ordinal);
    }

    /// <summary>按 id 取当前启用状态与计数（<c>/nudges</c> 用）。</summary>
    internal static (bool Enabled, int Hits, int Skips) Status(string id)
    {
        var key = Normalize(id);
        if (!_byId.TryGetValue(key, out var info)) info = new NudgeInfo(key, key, "");
        lock (_gate)
        {
            _hits.TryGetValue(info.Id, out var hits);
            _skips.TryGetValue(info.Id, out var skips);
            return (!_disabled.Contains(info.Id), hits, skips);
        }
    }

    /// <summary>清空计数与开关（E2E 每个用例之间调用，避免互相污染）。</summary>
    internal static void Reset()
    {
        lock (_gate)
        {
            _hits.Clear();
            _skips.Clear();
            _disabled = new HashSet<string>(StringComparer.Ordinal);
        }
    }

    /// <summary>把 <c>DisabledNudges</c> 里的名字归一化成 id（未知/不可关闭的原样返回，由调用方提示）。</summary>
    internal static IReadOnlyList<string> ResolveNames(IEnumerable<string>? names, out IReadOnlyList<string> rejected)
    {
        var ok = new List<string>();
        var bad = new List<string>();
        foreach (var raw in names ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (!_byId.TryGetValue(Normalize(raw), out var info) || !info.CanDisable)
            {
                bad.Add(raw.Trim());
                continue;
            }
            ok.Add(info.Id);
        }
        rejected = bad;
        return ok;
    }

    /// <summary>终端展示用的开关与命中报表（纯文本，无 ANSI）。</summary>
    internal static string Format()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CommandOutput.Head($"提醒与护栏（{All.Count} 条）"));
        // 按显示宽度补齐 id：状态列错开的话，一眼扫不出哪条响得多，等于没有统计。
        var width = All.Max(n => ContextReport.DisplayWidth(n.Id));
        foreach (var info in All)
        {
            var (enabled, hits, skips) = Status(info.Id);
            var state = info.CanDisable ? (enabled ? "开" : "关") : "常开";
            var extra = skips > 0 ? $"（被关闭挡掉 {skips} 次）" : "";
            sb.AppendLine(CommandOutput.Detail(
                $"- {ContextReport.PadRightDisplay(info.Id, width)}  [{state}]  命中 {hits} 次{extra}"));
            sb.AppendLine(CommandOutput.Detail($"    {info.Title}：{info.Description}"));
        }
        return sb.ToString().TrimEnd();
    }
}
