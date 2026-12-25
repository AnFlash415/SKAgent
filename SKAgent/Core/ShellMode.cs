using System.Text;

namespace SKAgent.Core;

/// <summary>
/// 直接 Shell 模式：输入以 <c>!</c> 开头时由用户直接执行本机命令，输出既打印到终端、
/// 也进入对话上下文（模型下一轮能看到）。
///
/// 这里只做**纯逻辑**（识别、格式化、截断），不启动进程、不碰终端；
/// 执行与权限/护栏判定在 <see cref="AgentService.TryRunShellAsync"/>。
/// </summary>
public static class ShellMode
{
    /// <summary>直接执行模式的前缀。</summary>
    public const string Prefix = "!";

    /// <summary>默认输出上限（与 run_command 一致，50KB）。</summary>
    public const int DefaultMaxOutputChars = 50 * 1024;

    /// <summary>输入是否以 <c>!</c> 开头（不论命令是否为空）。</summary>
    public static bool IsShellInput(string? input)
        => !string.IsNullOrEmpty(input) && input[0] == '!';

    /// <summary>
    /// 解析 <c>!命令</c>：去掉前缀与首尾空白。
    /// 不是 shell 输入、或前缀后没有命令文本时返回 false（调用方给用法提示）。
    /// </summary>
    public static bool TryParse(string? input, out string command)
    {
        command = "";
        if (!IsShellInput(input))
            return false;

        var rest = input![1..].Trim();
        if (rest.Length == 0)
            return false;

        command = rest;
        return true;
    }

    /// <summary>裸 <c>!</c> 的用法提示（走 <c>~ </c> 提示槽，与斜杠命令的用法行同一条左边界）。</summary>
    public static string Usage
        => CommandOutput.Hint("用法: 以 ! 开头直接执行本机命令，如 !git status（输出会进入上下文）。");

    /// <summary>执行前的回显行（让用户知道正在跑什么）。</summary>
    public static string FormatEcho(string command) => CommandOutput.Head($"Shell · $ {command}");

    /// <summary>
    /// 输出正文：先标准输出、再带标题的错误输出；两者都空时明确写「无输出」。
    /// 不含退出码，便于同一份正文既用于终端展示、也用于上下文记录。
    /// </summary>
    public static string FormatBody(string? stdout, string? stderr)
    {
        var outText = (stdout ?? "").TrimEnd();
        var errText = (stderr ?? "").TrimEnd();

        var sb = new StringBuilder();
        if (outText.Length > 0)
            sb.AppendLine(outText);
        if (errText.Length > 0)
        {
            // 只有标题走状态槽：命令自己的输出（stdout/stderr）一律原样，不缩进——
            // 编译器诊断、diff、表格都靠列位置对齐，挪两列就看不出来了。
            sb.AppendLine(CommandOutput.Warning("[错误输出]"));
            sb.AppendLine(errText);
        }
        if (sb.Length == 0)
            sb.AppendLine(CommandOutput.Hint("（无输出）"));
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 终端展示文本：正文 + 退出码非 0 时补一行，便于一眼看出失败。
    /// 退出码行由调用方补（<see cref="AgentService.TryRunShellAsync"/> 走 <c>CommandOutput.Hint</c>），
    /// 这里只保留正文，避免同一行在两处各写一份措辞。
    /// </summary>
    public static string FormatOutput(int exitCode, string? stdout, string? stderr)
    {
        var body = FormatBody(stdout, stderr);
        // 状态槽已经是 `~ `，不再重复 `[退出码]` 这个标签（槽位本身就是标签）。
        return exitCode == 0 ? body : body + "\n" + CommandOutput.Hint($"退出码 {exitCode}");
    }

    /// <summary>
    /// 写进对话历史与会话 jsonl 的文本：带上命令与退出码，
    /// 模型下一轮就知道「用户刚在本地执行过什么、结果如何」。
    /// </summary>
    public static string BuildContextEntry(string command, int exitCode, string? output)
    {
        var body = (output ?? "").TrimEnd();
        if (body.Length == 0)
            body = "（无输出）";
        return $"【Shell】!{command}\n退出码: {exitCode}\n{body}";
    }

    /// <summary>
    /// 输出上限：超限时截断并附落盘路径提示（<paramref name="spillPath"/> 为 null 表示落盘失败）。
    /// </summary>
    public static string ClampOutput(string body, int maxChars, string? spillPath)
    {
        ArgumentNullException.ThrowIfNull(body);

        maxChars = Math.Max(1024, maxChars);
        if (body.Length <= maxChars)
            return body;

        var hint = spillPath is null
            ? "（完整输出落盘失败）"
            : $"完整输出已保存到: {spillPath}（可用 read_file + offset/limit 分段读取）";
        return body[..maxChars] +
               $"\n\n[... 输出已截断：共 {body.Length} 字符，仅显示前 {maxChars}。{hint}]";
    }
}
