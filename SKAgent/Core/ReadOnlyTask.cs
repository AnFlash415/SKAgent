namespace SKAgent.Core;

/// <summary>
/// 「这一轮是不是只读任务」的判定：用户只要求看/查/分析，不要求改任何文件。
///
/// 为什么需要：<see cref="IntentNudge"/> 与 <see cref="ReconBudget"/> 都建立在
/// 「只读侦察是**动手前的准备**，读够了就该写」这个前提上。前提成立时它们是对的；
/// 但用户的请求本身就是「看下这次会话是工具问题还是模型问题」时，前提根本不成立——
/// 侦察就是任务本身，既没有「计划」可出，也没有「改动点」可落地。
///
/// 实测会话 <c>20261116-001706</c> 的代价：第 4 轮全是 grep / glob / read_file，
/// 越过 <see cref="IntentNudge.EarlyReconThreshold"/>（3 批）后注入了「先 show_intent」，
/// 模型据此弹出意图确认，用户点了「先别动」——整轮被一个**不该出现的**计划闸门掐断，
/// 而用户要的只是一份结论。到第 16 / 24 步还会禁用读类工具、再退化为只开放写工具，
/// 那会把一个纯只读任务彻底堵死。
///
/// 判定方式刻意用**程序算**而不是问模型（用词表判意图）：这本来就是程序能确定的事，
/// 再发一次模型请求去确认「你要不要改文件」，等于把同一个不确定性换个地方付钱。
/// 词表判定取「保守默认」——出现任何改动动词就不算只读，宁可少豁免一次，
/// 也不要让真正的改动任务失去「先出计划」的约束。
/// </summary>
internal static class ReadOnlyTask
{
    /// <summary>
    /// 明确的只读声明：出现这些说法就是「只让我看，别动」。命中即直接判为只读，
    /// 优先于下面的改动动词——「不要改，只解释」里虽然有「改」字，但用户的意思恰恰相反。
    /// </summary>
    private static readonly string[] ReadOnlyMarkers =
    [
        "只读", "只看", "只解释", "只分析", "只说明",
        "不要改", "不要修改", "不要动", "别改", "别动", "不用改", "无需修改", "不需要修改",
        "先别动", "别动代码", "不动代码",
    ];

    /// <summary>
    /// 改动意图动词。**出现任何一个就不是只读轮**。
    ///
    /// 覆盖面刻意偏宽（包括「删除 / 重命名 / 部署 / 提交」这类不直接写文件但改变了环境的动作）：
    /// 误判成「要改」的代价只是回到旧的提醒逻辑，误判成「只读」则会让改动任务失去计划约束。
    /// </summary>
    private static readonly string[] WriteIntentMarkers =
    [
        // 中文
        "改", "修", "加", "删", "建", "写", "补", "替换", "重命名", "重构", "优化", "迁移",
        "升级", "实现", "新增", "添加", "去掉", "移除", "接入", "安装", "部署", "提交",
        "打包", "发布", "落地", "生成", "创建", "处理", "搞定", "修复", "调整",
        // 英文（大小写不敏感）
        "fix", "add", "implement", "refactor", "remove", "delete", "update", "change",
        "migrate", "upgrade", "write", "create", "install", "deploy", "commit", "patch",
    ];

    /// <summary>
    /// 用户这一轮是否只要求读/看/分析。空消息、注入消息（后台通知 / goal 续轮）一律返回 false
    /// ——调用方已经用 <c>isInjected</c> 排除，这里再兜一层，避免把系统文案误当成用户意图。
    /// 纯函数，供离线 E2E 覆盖。
    /// </summary>
    public static bool LooksReadOnly(string? request)
    {
        if (string.IsNullOrWhiteSpace(request)) return false;

        foreach (var marker in ReadOnlyMarkers)
            if (request.Contains(marker, StringComparison.Ordinal))
                return true;

        foreach (var marker in WriteIntentMarkers)
            if (request.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return false;

        return true;
    }
}
