using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// 「本轮只开放某类工具」的执行侧闸门：请求里下发了哪些函数，模型就只能调哪些。
///
/// 为什么需要：收紧工具集的三条路径（验证密度强制、侦察预算收紧、落盘轮、构建预算用尽）
/// 此前都只改了**请求**里的 <c>tools</c>，执行侧没有任何核对——网关忽略 <c>tool_choice</c>、
/// 或模型照旧按记忆调用时，被「关掉」的工具照样执行，提示里那句「本轮已禁用 X」
/// 与实际行为正好相反。实测会话 20261124-161754：强制轮的工具表只剩一个占位工具
/// （<c>tool_choice:"none"</c>），模型仍发出 <c>run_command</c>，程序照常跑了一条 127 秒的 pip install。
///
/// 与 <see cref="ToolPolicy"/> 的分工：那是**权限**（用户不许用的工具，安全类），
/// 这是**调度**（这一轮为了把注意力收拢到某类动作上，暂时没下发）。两者都在执行前拦，
/// 但拒绝文案与后续动作不同——权限拒绝要改做法，调度拒绝只需要等下一轮。
///
/// 纯函数、无 IO，供执行循环与离线测试共用。
/// </summary>
internal static class ToolOfferGuard
{
    /// <summary>拒绝文案的首行前缀；登记在 <see cref="ToolFailure"/> 的失败前缀里，与终端 ✘ 同一口径。</summary>
    public const string FailurePrefix = "本轮未开放该工具: ";

    /// <summary>
    /// 因「同类失败」被临时禁用的工具（目前只有 edit_file 参数残缺，见 <see cref="ToolFailureGuard.NoEdit"/>）。
    /// 与收紧工具集（收尾轮 / 侦察轮）共用同一个未开放前缀，但**出口不同**：
    /// 收尾轮是「下一轮恢复」，这里是「这一轮改走 write_file」——模型收到收尾轮的口径会干等，
    /// 所以执行侧要按是否 edit_file 选文案。
    /// </summary>
    public const string TemporarilyDisabledTool = "edit_file";

    /// <summary>临时禁用的判定标记（<see cref="ToolFailureGuard.RetryAdvice"/> 据此区分「收尾轮未开放」）。</summary>
    internal const string TemporarilyDisabledMarker = "因编辑参数连续残缺已被暂时停用";

    /// <summary>临时禁用的拒绝文案（同一失败前缀，出口是 write_file 而不是「等下一轮」）。</summary>
    internal const string TemporarilyDisabledMessage = FailurePrefix + TemporarilyDisabledTool
        + "。" + TemporarilyDisabledMarker + "：不要再调 edit_file——改用 write_file（先 read_file 读全文，"
        + "再整篇重写，保留未改部分）；本轮稍后会自动恢复。";

    /// <summary>
    /// 本次请求实际下发的函数名集合。
    /// <c>null</c> 表示**不限制**（<see cref="ToolChoice.Functions"/> 为 null，即整个工具表都下发了）；
    /// 空集合表示一个工具都没开放（纯文本请求 / 全部被策略过滤）。
    /// </summary>
    public static IReadOnlySet<string>? Offered(IReadOnlyList<ToolFunction>? functions)
        => functions is null
            ? null
            : new HashSet<string>(
                functions.Select(f => f.Name).Where(n => !string.IsNullOrWhiteSpace(n)),
                StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 这次调用是否被允许执行。允许返回 null；不允许返回给模型看的拒绝文案（含失败前缀）。
    /// <paramref name="offered"/> 为 null 表示不限制。
    /// </summary>
    public static string? Denial(
        string? functionName, IReadOnlySet<string>? offered, bool editFileTemporarilyDisabled = false)
    {
        if (offered is null) return null;
        // 两种写法都试：正常调用里 FunctionName 是裸函数名（解析时已把线上名 `插件-函数` 拆开），
        // 但历史回放 / 子代理 / 外部宿主也可能带着完整线上名进来。
        var name = ToolFailure.ToolName(functionName);
        if (offered.Contains(name) || offered.Contains((functionName ?? "").Trim())) return null;

        // 同类失败临时禁用：与收尾轮未开放共用前缀（失败分类口径一致），但出口是 write_file——
        // 说成「收尾阶段，下一轮恢复」会让模型干等，不会去换 write_file。
        if (editFileTemporarilyDisabled
            && string.Equals(name, TemporarilyDisabledTool, StringComparison.OrdinalIgnoreCase))
            return TemporarilyDisabledMessage;

        if (offered.Count == 0)
            return FailurePrefix + $"{name}。这一轮已禁用全部工具，"
                 + "请直接用文字给出结论（下一轮会恢复完整工具集）。";

        // 只列前 10 个：收紧轮的工具表本来就只有几个，倒出几十个会把上面那条提示淹掉
        var names = offered.OrderBy(n => n, StringComparer.Ordinal).Take(10).ToList();
        var listed = string.Join(" / ", names);
        var more = offered.Count > names.Count ? $" 等 {offered.Count} 个" : "";
        return FailurePrefix + $"{name}。当前只开放 {listed}{more}，"
             + "请改用其中之一，或直接给出文字结论（下一轮工具集会恢复）。";
    }
}
