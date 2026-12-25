namespace SKAgent.Core;

/// <summary>
/// 终端状态行的统一配色与装饰。
///
/// 只负责「把一段文字包上 SGR 序列」，不关心排版；所有状态行（工具调用、思考计时、
/// 提示、并行批次）共用同一套视觉语言，避免每个打印点各自拼 ANSI：
/// <list type="bullet">
///   <item>青色 = 正在进行的动作（⚙ 齿轮、旋转指示器）；</item>
///   <item>绿色 = 完成（✔）；红色 = 失败（✘ / ⛔）；黄色 = 警告（⚠）；</item>
///   <item>灰色/暗淡 = 次要信息（耗时、补充说明）。</item>
/// </list>
///
/// <see cref="Enabled"/> 在管道/CI（stdout 被重定向）或设置了 <c>NO_COLOR</c> 环境变量时为 false，
/// 此时所有方法原样返回文本——日志、stream-json、E2E 断言里不会混入控制码。
/// </summary>
internal static class TerminalStyle
{
    internal const string Reset = "\x1b[0m";
    internal const string Bold = "\x1b[1m";
    internal const string Dim = "\x1b[2m";
    internal const string Gray = "\x1b[90m";
    internal const string Red = "\x1b[91m";
    internal const string Green = "\x1b[92m";
    internal const string Yellow = "\x1b[93m";
    internal const string Cyan = "\x1b[96m";

    /// <summary>是否允许输出 ANSI：交互终端且未显式关闭（NO_COLOR）。</summary>
    internal static bool Enabled =>
        !Console.IsOutputRedirected &&
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"));

    /// <summary>给文本包上 SGR；<paramref name="enabled"/> 可显式覆盖默认判定（供离线测试）。</summary>
    internal static string Paint(string text, string sgr, bool? enabled = null)
        => (enabled ?? Enabled) && text.Length > 0 ? sgr + text + Reset : text;

    /// <summary>用户自己的输入：亮青 + 加粗，与 Agent 的输出（正文 / 工具 / 提示）一眼分开。</summary>
    internal static string UserInput(string text, bool? enabled = null) => Paint(text, "\x1b[1;96m", enabled);

    internal static string Accent(string text, bool? enabled = null) => Paint(text, Cyan, enabled);
    internal static string Success(string text, bool? enabled = null) => Paint(text, Green, enabled);
    internal static string Failure(string text, bool? enabled = null) => Paint(text, Red, enabled);
    internal static string Warning(string text, bool? enabled = null) => Paint(text, Yellow, enabled);
    internal static string Muted(string text, bool? enabled = null) => Paint(text, Gray, enabled);
    internal static string BoldText(string text, bool? enabled = null) => Paint(text, Bold, enabled);

    /// <summary>把整行按提示级别上色（Info 保持原样，Warning 黄、Error 红）。</summary>
    internal static string ForLevel(AgentNoticeLevel level, string text, bool? enabled = null) => level switch
    {
        AgentNoticeLevel.Warning => Warning(text, enabled),
        AgentNoticeLevel.Error => Failure(text, enabled),
        _ => text,
    };
}
