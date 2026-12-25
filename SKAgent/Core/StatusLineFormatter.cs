using System.Globalization;

namespace SKAgent.Core;

/// <summary>
/// 状态栏模板（对标 Claude Code 的 statusLine）：每轮结束后在输入栏上方渲染一行。
///
/// 模板占位符：
///   {model}   当前模型
///   {context} 上下文占用（设了阈值时是百分比，否则是估算单位数）
///   {todos}   任务清单进度（已完成/总数，无清单显示 "-"）
///   {cost}    会话累计费用（未配置单价显示 "-"）
///   {session} 会话标题（首条用户消息压成 ≤30 字；还没有用户消息时回退会话 ID）
///   {dir}     当前工作目录
///
/// <c>/statusline off</c> 关闭；模板留空使用 <see cref="DefaultTemplate"/>。
/// 纯格式化逻辑（无 Console、无实例状态），供 <c>/statusline</c> 与离线 E2E 共用。
/// </summary>
public static class StatusLineFormatter
{
    /// <summary>默认模板：模型 + 上下文占用 + 待办进度。分隔符只用 ASCII ` | `（`·` 是 East-Asian Ambiguous）。</summary>
    public const string DefaultTemplate = "{model} | 上下文 {context} | 待办 {todos}";

    /// <summary>关闭状态栏的取值（<c>/statusline off</c>，大小写不敏感）。</summary>
    public const string OffValue = "off";

    /// <summary>模板渲染所需的数据（已由调用方算好，避免纯函数依赖 AgentService）。</summary>
    /// <param name="Model">当前模型名。</param>
    /// <param name="SessionId">会话显示名（通常是会话标题，无标题时为会话 ID）。</param>
    /// <param name="Dir">当前工作目录。</param>
    /// <param name="Context">已格式化的上下文占用描述（如 <c>23%</c> 或 <c>12,345 单位</c>）。</param>
    /// <param name="TodosDone">已完成任务数。</param>
    /// <param name="TodosTotal">任务总数。</param>
    /// <param name="Cost">会话累计费用（未配置单价时为 null）。</param>
    /// <param name="Tokens">会话累计 token 用量（目前不参与默认模板，预留给自定义模板）。</param>
    public sealed record Data(
        string Model,
        string SessionId,
        string Dir,
        string Context,
        int TodosDone,
        int TodosTotal,
        decimal? Cost,
        TokenUsage Tokens);

    /// <summary>是否为「关闭」取值。</summary>
    public static bool IsOff(string? template)
        => string.Equals(template?.Trim(), OffValue, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 渲染状态栏。模板为空/null 用默认模板；<c>off</c> 返回空串（调用方据此不打印）。
    /// 未知占位符原样保留（拼错时用户能一眼看见），多行模板压成一行（状态栏必须只占一行）。
    /// </summary>
    public static string Format(string? template, Data data)
    {
        ArgumentNullException.ThrowIfNull(data);

        var resolved = string.IsNullOrWhiteSpace(template) ? DefaultTemplate : template.Trim();
        if (IsOff(resolved)) return "";

        var todos = data.TodosTotal > 0
            ? $"{data.TodosDone}/{data.TodosTotal}"
            : "-";
        var cost = data.Cost is { } c ? TokenCost.Format(c) : "-";

        var text = resolved
            .Replace("{model}", data.Model ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("{context}", data.Context ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("{todos}", todos, StringComparison.OrdinalIgnoreCase)
            .Replace("{cost}", cost, StringComparison.OrdinalIgnoreCase)
            .Replace("{session}", data.SessionId ?? "", StringComparison.OrdinalIgnoreCase)
            .Replace("{dir}", data.Dir ?? "", StringComparison.OrdinalIgnoreCase);

        // 模板里手写的换行会把底部栏挤乱：统一压成空格，再收掉首尾空白
        return text.ReplaceLineEndings(" ").Trim();
    }

    /// <summary>
    /// 上下文占用的短描述（<c>{context}</c> 的值）。设了阈值用百分比——那才有「还剩多少」的含义；
    /// 没设阈值时给出带口径后缀的数（校准后是 token，未校准时是原始估算单位）。
    /// </summary>
    public static string FormatContext(AgentService.ContextUsage usage)
        => usage.Limit > 0
            ? usage.Percent.ToString("0", CultureInfo.InvariantCulture) + "%"
            : usage.Used.ToString("N0", CultureInfo.InvariantCulture) + (usage.Calibrated ? " token" : " 单位");

    /// <summary>可用占位符说明（<c>/statusline</c> 无参时展示）。</summary>
    public static string DescribePlaceholders() =>
        "  {model} 当前模型    {context} 上下文占用    {todos} 待办进度（完成/总数）\n"
        + "  {cost} 会话费用     {session} 会话标题      {dir} 当前工作目录";
}
