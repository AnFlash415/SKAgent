namespace SKAgent.Core;

/// <summary>
/// 时间驱动需求闸门：用户需求里出现「自动 / 定时 / 超期 / 一段时间后」这类语义、却没说清
/// 「由谁在什么时候执行、写进哪里」时，在第一次模型请求前注入一次提醒，要求先确认执行者。
///
/// 为什么需要：提示词（<c>SKAgent.md</c> 行动准则第 5 条与工程方法论第 3 条）早就写了这条规则，
/// 但它只是「约定」——实测会话 20261108-114541 全轮 98 步、77 次 read_file、4 次 edit_file，
/// <c>clarify</c> 与 <c>ask_user</c> 调用数**都是 0**，<c>show_intent</c> 只有 1 次且结果是 41 字符
/// 的空壳。模型读到需求就直接开工，没有人真的问过「这条规则要不要定时任务」。
/// 结果是交付一个页面上看着对、却永远不会自动发生的功能（同类事故见 IntentionPlugin 的 XML doc）。
///
/// 与 <see cref="IntentNudge"/> 的分工：那条要等模型**改到第二处文件**才说话，此时实现方向已经定了；
/// 这条在**动手之前**就拦一次，因为「要不要做定时任务 / 后台服务」属于方案级决定，
/// 一旦按查询条件实现完再回头补执行者，代价是重做。
///
/// 与 <see cref="ClarifyPlugin"/> 的契约同步：工具说明书（模型决定是否调 clarify 时看到的就是它）
/// 已补上同一类触发条件，两道防线一个在工具侧、一个在运行时侧。
///
/// 纯函数、无状态：调用方在**第一次模型请求之前**判定一次并注入一次，
/// 因此一轮最多一行提醒，不会每步刷屏。
/// </summary>
internal static class TimeDrivenNudge
{
    private const string ClarifyTool = "clarify";

    /// <summary>
    /// 强时间信号：出现任一个就认定需求是时间驱动的（与 <c>SKAgent.md</c> 行动准则第 5 条同源）。
    /// </summary>
    private static readonly string[] StrongMarkers =
    [
        "定时", "超时", "超期", "一段时间后", "过期", "到期", "天后",
        "每天", "每周", "每月", "每年", "轮询", "周期性", "cron",
    ];

    /// <summary>
    /// 只有「自动」一词时不算：它可能只是「自动生成 / 自动补全」，必须同时出现时间单位
    /// 才认定为时间驱动（如「超过 30 天就自动入公海」）。
    /// </summary>
    private static readonly string[] TimeUnits =
    [
        "天", "日", "小时", "分钟", "周", "月", "年",
    ];

    /// <summary>
    /// 后果语义词：与「数量 + 时间单位」同时出现，才认定是「N 个月没有…，就…」这类规则。
    /// 刻意不收「就」——它在中文里太常见（「就这样」「先这样」），单靠它会把闲聊也判成时间驱动。
    /// </summary>
    private static readonly string[] ConsequenceMarkers =
    [
        "没有", "未", "掉", "划拨", "回收", "释放", "变更", "过期", "超期", "到期", "自动",
    ];

    /// <summary>能直接跟时间单位构成区间的数量字（「一个月」「两个月」「半个月」「几天」）。</summary>
    private static readonly char[] IntervalNumerals =
    [
        '一', '二', '三', '四', '五', '六', '七', '八', '九', '十', '两', '半', '几',
    ];

    /// <summary>
    /// 是否含「数量 + 时间单位 + 后果词」的区间规则，如「一个月没有跟进就掉公海」
    /// 「保护 2 个月」「1 个月没有跟进记录的」。
    ///
    /// 为什么需要：<see cref="StrongMarkers"/> 与「自动 + 时间单位」都只认显式的时间词，
    /// 而真实需求常写成「N 个月没有 X，就 Y」——既没有「自动」也没有「定时 / 超期」，
    /// 结果是两层提醒（运行时 nudge 与 show_intent 的执行者确认）同时哑火。
    /// 这里要求**后果词与数量+时间单位同时出现**才成立，避免把「自动生成文件名」这类误判成时间驱动。
    /// </summary>
    private static bool HasIntervalRule(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        var hasConsequence = false;
        foreach (var marker in ConsequenceMarkers)
            if (text.Contains(marker, StringComparison.Ordinal))
            {
                hasConsequence = true;
                break;
            }
        if (!hasConsequence) return false;

        foreach (var unit in TimeUnits)
        {
            var idx = text.IndexOf(unit, StringComparison.Ordinal);
            while (idx > 0)
            {
                // 数量字或 ASCII 数字贴在单位前，最多隔两格（「2个月」「两 个 月」）。
                for (var back = 1; back <= 3 && idx - back >= 0; back++)
                {
                    var ch = text[idx - back];
                    if (char.IsAsciiDigit(ch) || Array.IndexOf(IntervalNumerals, ch) >= 0)
                        return true;
                }
                idx = text.IndexOf(unit, idx + 1, StringComparison.Ordinal);
            }
        }

        return false;
    }

    /// <summary>文本里是否含任一标记（大小写不敏感；空白文本一律 false）。</summary>
    private static bool HasMarker(string? text, string[] markers)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var marker in markers)
            if (text.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>「自动」与时间单位同时出现（单看「自动」可能只是「自动生成」）。</summary>
    private static bool HasAutoWithUnit(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (!text.Contains("自动", StringComparison.Ordinal)) return false;
        foreach (var unit in TimeUnits)
            if (text.Contains(unit, StringComparison.Ordinal))
                return true;
        return false;
    }

    /// <summary>
    /// 豁免标记：需求里已经**显式**交代了不自动（仅查询时计算 / 不落库 / 手动触发）。
    /// 出现这些再提醒只会变成噪音。
    /// </summary>
    private static readonly string[] QueryOnlyExemptMarkers =
    [
        "仅查询时计算", "查询时计算", "不落库", "手动触发", "不自动",
    ];

    /// <summary>该工具是否为意图澄清（支持 <c>Plugin.fn</c> 写法，取末段、大小写不敏感）。</summary>
    public static bool IsClarifyTool(string? toolName)
        => string.Equals(ToolFailure.ToolName(toolName), ClarifyTool, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 需求文本是否含「时间驱动语义，但没交代执行者」。纯函数，不读文件、不打印、永不抛异常。
    /// <para>
    /// 豁免分两类：① 用户已经说了「仅查询时计算 / 不落库 / 手动触发」；
    /// ② 用户已经**指定**了执行者（定时任务 / Quartz…）。第二类必须用
    /// <see cref="HasExecutorMarker"/> 判——「**不要**定时任务」这类否定写法意味着执行者仍是个
    /// 悬而未决的问题，绝不能当成「已经交代了执行者」而让整条闸门哑火。
    /// </para>
    /// </summary>
    public static bool LooksTimeDriven(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;

        if (HasMarker(text, QueryOnlyExemptMarkers)) return false;
        if (HasExecutorMarker(text)) return false;   // 已指定执行者（否定写法不算）
        // 执行者在外部（「外部项目的定时任务调用本接口」「定时任务在其他项目中」）：同样是已交代，
        // 本项目只需要被调用的接口。与否定写法不同——「不要定时任务」仍没说清由谁触发。
        if (HasExternalExecutorMarker(text)) return false;
        // 被范围否定覆盖的强标记不算：「不涉及业务状态与定时执行者」是在排除这件事。
        if (HasUnnegatedMarker(text, StrongMarkers)) return true;
        if (HasAutoWithUnit(text)) return true;

        // 关键：不能因为「没有『自动』」就在这里提前 return false——
        // 「一个月没有跟进就掉公海」既没有「自动」也不含强标记，但确实是时间驱动规则。
        return HasIntervalRule(text);
    }

    /// <summary>
    /// 执行者关键词：计划里出现这些，说明要真的新建定时任务 / 后台服务。
    /// 与 <see cref="ExemptMarkers"/> 的口径**相反**——那里把「已经指定执行者」当作无需再提醒，
    /// 这里恰恰因为要往项目里新增一个执行者（方案级决定），才必须先取得用户同意。
    /// </summary>
    private static readonly string[] ExecutorMarkers =
    [
        "定时任务", "后台服务", "BackgroundService", "HostedService", "Hangfire", "Quartz", "IJob",
        "定时器", "Windows 服务", "系统服务", "cron",
        // 「定时执行者」是模型描述执行者时的常用说法（「不涉及业务状态与定时执行者」）。
        // 不收它的话，这类句子连「排除执行者」都认不出来，只能落回 StrongMarkers 的裸匹配。
        "定时执行者",
    ];

    /// <summary>已经明确声明「不自动」的写法：出现它们就不必再问执行者。</summary>
    private static readonly string[] QueryOnlyMarkers =
    [
        "仅查询时计算", "查询时计算", "不落库", "手动触发", "不自动",
    ];

    /// <summary>
    /// 否定前缀：「无定时任务」「不建后台服务」「不需要 cron」是在**排除**执行者，
    /// 不是在计划里新建一个。判定时按最长匹配逐词试，命中即视为否定。
    /// 刻意只收「紧贴关键词」的写法——否定词跨子句不算（「不做前端，后端加定时任务」
    /// 里的「不」属于上一个子句，不能把后半句也否掉）。
    /// </summary>
    private static readonly string[] NegationPrefixes =
    [
        "绝不新建", "绝不使用", "不需要", "不新建", "不新增", "不使用", "不涉及", "不依赖", "不考虑",
        "无需", "无须", "不用", "不要", "不做", "不建", "不加", "不含", "不动", "绝不",
        "没有", "禁用", "取消", "去掉", "删除", "无", "不", "没", "非",
    ];

    /// <summary>
    /// 执行者在**本项目之外**的写法（「外部项目定时任务调用本项目」「定时任务在其他项目中」）。
    /// 这不是要新建执行者——本项目只需要提供被调用的接口，所以与否定写法同样不触发执行者确认。
    /// 实测会话 20261113-103258：用户在 clarify 里已经答了「定时任务在其他项目中」，
    /// 计划照抄成「触发时机=外部项目定时任务调用本项目」，旧逻辑只看到「定时任务」又弹了一次确认框。
    /// </summary>
    private static readonly string[] ExternalWords =
    [
        "外部项目", "外部系统", "外部平台", "外部服务", "外界系统", "外界", "外部",
        "其他项目", "其它项目", "另一个项目", "另一项目", "别的项目",
        "其他平台", "其它平台", "另一个平台", "别的平台",
        "其他系统", "其它系统", "另一个系统", "别的系统", "调用方",
    ];

    /// <summary>执行者词**之后**引出归属的连接词：「定时任务在其他项目中」「定时任务由外部系统负责」。</summary>
    private static readonly string[] ExternalConnectors =
    [
        "放在", "位于", "属于", "交给", "在", "由", "归", "是", "走",
    ];

    /// <summary>
    /// 否定词与执行者词之间允许出现的修饰词：「不新建任何定时任务」「不需要额外的后台服务」。
    /// 刻意只收这几个——放宽到任意字会让上一个子句的否定词串到下一个子句。
    /// </summary>
    private static readonly string[] Fillers =
    [
        "任何", "额外的", "额外", "新的", "单独的", "单独", "专门的", "专门", "的",
    ];

    /// <summary>
    /// 范围否定动词：否定的不是紧邻的那一个词，而是**后面一整串并列名词**——
    /// 「不涉及业务状态与定时执行者」「不含任何后台服务、定时任务」。
    ///
    /// 与 <see cref="NegationPrefixes"/> 的分工：那些只作用于**紧贴着**的词，中间只允许
    /// <see cref="Fillers"/> 里那几个修饰词；这些可以隔着一整段名词短语。
    ///
    /// 实测会话 20261116-230022：一个纯二进制逆向任务，`show_intent` 的 rules 写
    /// 「纯分析任务…不涉及业务状态与定时执行者。」——模型明明在**排除**执行者，
    /// 旧逻辑却在「定时」上命中 <see cref="StrongMarkers"/>，弹出
    /// 「计划里要新建执行者（定时任务 / 后台服务），请确认」。用户原话：「可笑的是
    /// 询问的时候有含创建定时任务」。
    ///
    /// 刻意只收「整类排除」的动词（涉及 / 包含 / 涵盖…）。**不收**「不需要 / 无需」：
    /// 它们更常修饰一个动作而不是一类事物（「无需额外处理直接加定时任务」），
    /// 放宽成可跨名词短语会把真正要新建执行者的计划也豁免掉。
    /// </summary>
    private static readonly string[] ScopeNegationVerbs =
    [
        "不涉及", "不牵涉", "不牵扯", "不关乎", "无关", "不相干", "不相关",
        "不包含", "不包括", "不涵盖", "不含",
    ];

    /// <summary>范围否定动词与标记词之间允许隔开的字数（「业务状态与」= 5 字）。</summary>
    private const int ScopeNegationMaxChars = 20;

    /// <summary>
    /// 转折/递进标记：出现说明否定词的辖域到这儿就结束了，后面的内容不在否定之内
    /// （「不涉及业务状态，**但**要新建定时任务」）。
    /// 小句标点本身由 <see cref="IsScopeBoundary"/> 挡住，这里只补没有标点的写法。
    /// </summary>
    private static readonly string[] ContrastMarkers =
    [
        "但", "却", "然而", "不过", "同时", "另外", "此外", "而且", "并且", "还需", "另需", "然后",
    ];

    /// <summary>
    /// 真正的小句边界：扫描范围否定辖域时停在这里。
    /// 与 <see cref="IsClauseSeparator"/> 的区别是**不把「、」「/」算边界**——它们正是
    /// 范围否定要覆盖的并列项（「不涉及业务状态、定时执行者」）。
    /// </summary>
    private static bool IsScopeBoundary(char ch)
        => ch is '，' or '。' or '；' or '：' or '！' or '？'
            or ',' or '.' or ';' or ':' or '!' or '?' or '\r' or '\n';

    /// <summary>
    /// <paramref name="pos"/> 处是否以 <paramref name="words"/> 中某个词开头；返回该词长度，
    /// 没有返回 null（纯函数，越界返回 null）。
    /// </summary>
    private static int? StartLengthAt(string text, int pos, string[] words)
    {
        foreach (var word in words)
            if (pos + word.Length <= text.Length
                && string.CompareOrdinal(text, pos, word, 0, word.Length) == 0)
                return word.Length;
        return null;
    }

    /// <summary>
    /// <paramref name="pos"/> 处的标记词是否落在**范围否定**的辖域里：
    /// 同一小句内、最多隔 <see cref="ScopeNegationMaxChars"/> 个字，前面有
    /// <see cref="ScopeNegationVerbs"/> 中的一个，且中间没有 <see cref="ContrastMarkers"/>。
    /// 纯函数，越界一律按「不在辖域里」处理。
    /// </summary>
    private static bool IsScopeNegated(string? text, int pos)
    {
        if (string.IsNullOrEmpty(text) || pos <= 0) return false;
        var limit = Math.Max(0, pos - ScopeNegationMaxChars);
        // 从近到远找否定动词的**起点**：按「谁在这里结尾」扫会漏掉「不相关**于**」这类
        // 带介词的写法（动词后面还跟了一个字才接名词）。
        for (var start = pos - 1; start >= limit; start--)
        {
            if (IsScopeBoundary(text[start])) return false;
            if (StartLengthAt(text, start, ScopeNegationVerbs) is not { } len) continue;
            // 辖域内出现转折/递进词说明否定到那儿就结束了。
            var from = start + len;
            if (!HasMarker(text[from..pos], ContrastMarkers)) return true;
        }
        return false;
    }

    /// <summary>
    /// 标记词是否被否定（紧贴否定词或落在范围否定的辖域里）。两者都算：
    /// 「无定时执行者」与「不涉及…定时执行者」都是在排除这件事。供 <see cref="Classify"/> 用。
    /// </summary>
    private static bool IsNegatedAt(string text, int pos)
        => IsNegatedBefore(text, pos) || IsScopeNegated(text, pos);

    /// <summary>
    /// 文本里是否有**没被范围否定覆盖**的强时间标记。与 <see cref="HasMarker"/> 的差别就在这里：
    /// 「不涉及业务状态与定时执行者」里的「定时」是在排除这件事，不该当作时间驱动信号。
    ///
    /// **刻意只认范围否定**，不认紧贴否定：`LooksTimeDriven` 的既有语义是
    /// 「不要定时任务」= 执行者仍悬而未决、闸门照常提醒（见 3.215 ④）；把紧贴否定也放进来，
    /// 这句就会变成「不时间驱动」，闸门反而哑火。
    ///
    /// 反例仍是反例：强标记在别的子句里、或否定辖域被「但 / 同时」截断时，照常算数
    /// （「不涉及业务状态，但要每天生成报表」）。
    /// </summary>
    private static bool HasUnnegatedMarker(string? text, string[] markers)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var marker in markers)
        {
            var idx = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                if (!IsScopeNegated(text, idx)) return true;
                idx = text.IndexOf(marker, idx + marker.Length, StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }

    /// <summary>
    /// 并列短语里的连接符：判定否定时允许跳过它们，让「无定时任务/后台服务」中的否定词
    /// 同时作用于斜杠后面的第二项。
    /// </summary>
    private static bool IsListSeparator(char ch)
        => ch is ' ' or '\t' or '\r' or '\n' or '/' or '／' or '、' or '和' or '或' or '与' or '及' or '&' or '|';

    /// <summary>小句分隔符：跨过去就是另一句话、另一个判断，定语不能连着跑。</summary>
    private static bool IsClauseSeparator(char ch)
        => ch is '，' or '。' or '；' or '：' or '、' or '！' or '？'
            or ',' or '.' or ';' or ':' or '!' or '?' or '\r' or '\n';

    private static bool EndsWithAt(string text, int end, string word)
        => end >= word.Length && string.CompareOrdinal(text, end - word.Length, word, 0, word.Length) == 0;

    /// <summary>
    /// <paramref name="pos"/> 之前是否**紧贴着** <paramref name="prefixes"/> 中的一个词（中间只允许空白、
    /// 并列连接符、修饰词，或同属这个并列短语的其它执行者词）。纯函数，越界一律按「没有」处理。
    /// </summary>
    private static bool IsPrefixedBy(string text, int pos, string[] prefixes)
    {
        var i = pos;
        // 最多回溯 12 段（连接符 / 修饰词 / 并列执行者词交替），够覆盖「绝不新建 A/B/C/D」，也不会走太远
        for (var guard = 0; guard < 12; guard++)
        {
            foreach (var prefix in prefixes)
                if (EndsWithAt(text, i, prefix))
                    return true;

            var moved = false;
            while (i > 0 && IsListSeparator(text[i - 1])) { i--; moved = true; }
            if (moved) continue;

            foreach (var word in Fillers.Concat(ExecutorMarkers))
                if (EndsWithAt(text, i, word))
                {
                    i -= word.Length;
                    moved = true;
                    break;
                }
            if (!moved) return false;
        }
        return false;
    }

    /// <summary><paramref name="pos"/> 之前是否紧贴着否定词（「无定时任务」「非后台服务」）。</summary>
    private static bool IsNegatedBefore(string text, int pos) => IsPrefixedBy(text, pos, NegationPrefixes);

    /// <summary>
    /// 执行者词与外部词之间允许出现的**定语**：「外部系统**已有的**定时任务」「其他项目**里的**定时任务」。
    ///
    /// 为什么要单独放行：模型写归属时天然会补一个定语，实测会话 20261115-084641 的 rules 是
    /// 「执行者=外部系统已有定时任务」——`IsPrefixedBy` 只认 <see cref="Fillers"/> 里那几个词，
    /// 撞上「已有」就判成「本项目要新建执行者」，于是用户已经拍板说过「定时任务在另一个系统」，
    /// show_intent 仍弹了一次执行者确认框（用户原话：「已经在开发了 怎么还询问」）。
    ///
    /// 只放行「外部词 + 最多 6 个非小句间隔的定语 + 执行者词」：定语不能跨小句，
    /// 否则「外部系统负责 A，我们在项目里新建定时任务」这半句也会被吞掉。
    /// </summary>
    private const int ExternalQualifierMaxChars = 6;

    /// <summary>
    /// 执行者词前面是否隔着一段「外部词 + 定语」：「外部系统已有定时任务」「其他项目中的后台服务」。
    /// 从 <paramref name="pos"/> 往回找最长 6 个字符的外部词，中间不许出现小句分隔符。
    /// </summary>
    private static bool IsQualifiedByExternal(string text, int pos)
    {
        var limit = Math.Max(0, pos - ExternalQualifierMaxChars);
        for (var start = pos - 1; start >= limit; start--)
        {
            if (IsClauseSeparator(text[start])) return false;
            foreach (var word in ExternalWords)
                if (start - word.Length + 1 >= 0
                    && string.CompareOrdinal(text, start - word.Length + 1, word, 0, word.Length) == 0)
                    return true;
        }
        return false;
    }

    /// <summary>
    /// 执行者词是否归属外部：前面紧贴外部词（「外部项目定时任务」）、前面隔一小段定语
    /// （「外部系统已有定时任务」），或后面紧跟「在 / 由 … 外部词」（「定时任务在其他项目中」）。
    /// </summary>
    private static bool IsExternal(string text, int pos, int end)
    {
        if (IsPrefixedBy(text, pos, ExternalWords)) return true;
        if (IsQualifiedByExternal(text, pos)) return true;

        var j = end;
        while (j < text.Length && char.IsWhiteSpace(text[j])) j++;
        foreach (var connector in ExternalConnectors)
        {
            if (string.CompareOrdinal(text, j, connector, 0, connector.Length) != 0) continue;
            var k = j + connector.Length;
            while (k < text.Length && char.IsWhiteSpace(text[k])) k++;
            foreach (var word in ExternalWords)
                if (string.CompareOrdinal(text, k, word, 0, word.Length) == 0)
                    return true;
        }
        return false;
    }

    /// <summary>
    /// 文本里是否有**未被否定**的执行者关键词。与 <see cref="HasMarker"/> 的区别就在否定判定：
    /// 实测会话 20261112-065900 的第三条规则把它自己的结论写进了括号——
    /// 「触发时机：手动触发接口 …（无定时任务/后台服务）」——旧逻辑只做子串匹配，
    /// 于是这句**排除**执行者的话反而把执行者确认闸门打开了，用户被同一个问题问了三次。
    /// </summary>
    internal static bool HasExecutorMarker(string? text) => ScanExecutorMarkers(text, MarkerKind.New);

    /// <summary>
    /// 文本里是否有**被排除**的执行者关键词：否定写法（「无定时任务」「不建后台服务」）
    /// 或执行者在外部（「外部项目定时任务调用本项目」）。
    /// 这等于方案级决定已经有结论（本项目不新建执行者），不该再问一遍。
    /// </summary>
    internal static bool HasNegatedExecutorMarker(string? text)
        => ScanExecutorMarkers(text, MarkerKind.Negated) || ScanExecutorMarkers(text, MarkerKind.External);

    /// <summary>文本里是否交代了执行者在本项目之外（「定时任务在其他项目中」）。</summary>
    internal static bool HasExternalExecutorMarker(string? text) => ScanExecutorMarkers(text, MarkerKind.External);

    private enum MarkerKind { New, Negated, External }

    /// <summary>
    /// 一处执行者词的归类：外部优先（「不在本项目、由外部定时任务调用」里的「不」不是在否定执行者）。
    /// 否定有两种辖域：紧贴的否定词（<see cref="IsNegatedBefore"/>），以及整类排除
    /// （<see cref="IsScopeNegated"/>，「不涉及业务状态与定时任务」）——后者不认的话，
    /// 模型明明在排除执行者，确认框照样会弹出来。
    /// </summary>
    private static MarkerKind Classify(string text, int idx, int length)
        => IsExternal(text, idx, idx + length) ? MarkerKind.External
         : IsNegatedAt(text, idx) ? MarkerKind.Negated
         : MarkerKind.New;

    private static bool ScanExecutorMarkers(string? text, MarkerKind want)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var marker in ExecutorMarkers)
        {
            var idx = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            while (idx >= 0)
            {
                if (Classify(text, idx, marker.Length) == want) return true;
                idx = text.IndexOf(marker, idx + marker.Length, StringComparison.OrdinalIgnoreCase);
            }
        }
        return false;
    }

    /// <summary>
    /// 这版 <c>rules</c> / <c>plan</c> 正文**读起来**是否要新建执行者（或含没交代执行者的时间驱动规则）。
    /// 判定顺序：
    /// ① 要新建执行者 → true；
    /// ② 已显式声明不建执行者（「无定时任务 / 不建后台服务」）或只做查询时计算 → false；
    /// ③ 还有未交代执行者的时间驱动语义 → true。
    /// 纯函数，永不抛异常。
    ///
    /// 「要新建执行者」用 <see cref="HasExecutorMarker"/> 判，会跳过「无定时任务」这类否定写法；
    /// ② 里的否定判定同理——模型已经明确排除执行者，属于方案已有结论，再问就是重复。
    ///
    /// <c>planText</c> 也参与判定：<c>rules</c> 常被整段省略（实测会话 20261108-193709
    /// 只传了 understanding + plan），只看 rules 会让判定直接哑火。
    ///
    /// <para>
    /// **不再用于 <c>show_intent</c> 的阻塞确认**：那条判据已经交给模型的闭集声明
    /// （<c>IntentionPlugin.ExecutorKind</c>），程序只做枚举相等比较。关键词推断仍服务两处不阻塞的场景：
    /// 请求前的 <see cref="HintFor"/> 提醒，以及 <c>show_intent</c> 回执里的软提醒
    /// （<c>IntentionPlugin.ExecutorMismatchNote</c>）。
    /// </para>
    /// </summary>
    public static bool NeedsExecutorConfirmation(string? rules, string? planText = null)
    {
        if (string.IsNullOrWhiteSpace(rules) && string.IsNullOrWhiteSpace(planText)) return false;

        if (HasExecutorMarker(rules) || HasExecutorMarker(planText)) return true;
        if (HasNegatedExecutorMarker(rules) || HasNegatedExecutorMarker(planText)) return false;
        if (HasMarker(rules, QueryOnlyMarkers) || HasMarker(planText, QueryOnlyMarkers)) return false;
        // 强标记同样要过范围否定：「不涉及业务状态与定时执行者」是在排除，不是在新建。
        if (HasUnnegatedMarker(rules, StrongMarkers) || HasUnnegatedMarker(planText, StrongMarkers)) return true;
        if (HasAutoWithUnit(rules) || HasAutoWithUnit(planText)) return true;

        return HasIntervalRule(rules) || HasIntervalRule(planText);
    }

    /// <summary>
    /// 这版 <c>rules</c> / <c>plan</c> 是否**已经明确声明只做查询时计算**（不新建执行者）。
    /// 用于记住「用户已经拍板」的结论：计划被用户批准后，后续同一任务再提出新建执行者
    /// 就属于与已定方案冲突，不该再把同一个确认框弹给用户。
    /// </summary>
    internal static bool DeclaresQueryOnly(string? rules, string? planText)
        => (HasMarker(rules, QueryOnlyMarkers) || HasMarker(planText, QueryOnlyMarkers))
        && !HasExecutorMarker(rules) && !HasExecutorMarker(planText);

    /// <summary>
    /// 是否应当注入提醒：需求是时间驱动的、本轮还没确认过执行者、且本轮没提醒过。
    /// 纯函数，调用方在第一次模型请求前用它判定一次。
    /// </summary>
    /// <param name="timeDriven">需求文本是否命中时间驱动语义（见 <see cref="LooksTimeDriven"/>）。</param>
    /// <param name="confirmed">本轮是否已经用 show_intent / clarify 把执行者说清楚。</param>
    /// <param name="nudged">本轮是否已经提醒过。</param>
    public static string? HintFor(bool timeDriven, bool confirmed, bool nudged)
        => timeDriven && !confirmed && !nudged ? Format() : null;

    /// <summary>
    /// 提醒文案：要求先确认「要不要做定时任务 / 后台服务」，再决定怎么实现。
    /// 首句含固定片段「本轮需求里有时间驱动语义」，供 <c>InjectedPromptMarkers</c> 识别；
    /// 改文案时这一句必须保留，否则下一轮压缩会把它当成用户的真实指令写进摘要。
    /// </summary>
    public static string Format()
        => "⚠ 本轮需求里有时间驱动语义（自动 / 定时 / 超时 / 超期 / 一段时间后），"
         + "但还没有确认它由谁执行。动手之前先想清楚四件事：改哪个状态字段、什么时候改"
         + "（用户操作 / 定时任务 / 查询时计算）、由哪个类或方法写入、没有满足条件时用户看到什么。"
         + "如果还判断不了「N 天后自动…」是查询时计算还是真的要定时触发，"
         + "先调用 clarify 把「要不要在本项目创建定时任务 / 后台服务」本身作为一个候选问清楚——"
         + "猜错的代价是交付一个页面上看着对、却永远不会自动发生的功能。"
         + "若已确认只是查询时计算，就在 show_intent 的 rules 里显式写明「仅查询时计算、不落库」，然后按计划继续。";

    /// <summary>终端一行提示（具体文案留给模型）。</summary>
    public static string ConsoleLine()
        => "! 需求含时间驱动语义且未确认执行者，已提醒模型先 show_intent / clarify（含是否要定时任务）";
}
