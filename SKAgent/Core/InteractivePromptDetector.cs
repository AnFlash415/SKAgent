namespace SKAgent.Core;

/// <summary>
/// 识别子进程输出里「正在等用户在终端输入」的提示。
///
/// 真实事故：一次 <c>npx vite build</c> 首次运行会问 <c>Ok to proceed? (y)</c>，
/// 子进程继承控制台 stdin，于是后台命令干挂了 420 秒才超时，模型与用户都不知道
/// 它其实卡在一个可以一句话回答的问题上。现在所有起子进程的地方都关闭了 stdin
/// （见 <see cref="ProcessRunner.UseNonInteractiveInput"/>），但仍有工具在 EOF 后
/// 继续等待或反复重试；<c>wait_command</c> 到达超时时用本类看一眼日志尾部，
/// 命中就提前判死并给出「改用非交互参数」的具体建议，不再白等满整个超时。
///
/// 标记刻意写得足够独特：正常构建输出里的疑问句（`? 12 modules transformed`）
/// 不该被误判成交互提示。
/// </summary>
internal static class InteractivePromptDetector
{
    private static readonly string[] Markers =
    [
        "Ok to proceed?",
        "(y/n)", "(y/N)", "[y/N]", "[Y/n]", "(yes/no)", "(Y/n)",
        "Password:", "Password：", "密码：", "Enter passphrase", "Enter password",
        "Press any key", "Press Enter to continue",
        "Are you sure", "Do you want to", "Would you like to",
        "Continue?", "Proceed?", "Overwrite?",
        "Username for", "Select an option",
        // 刻意不收 `Need to install the following packages` / `This will install` 这类**信息横幅**：
        // 它们只是告知，不是提问；收了会让「装完依赖继续正常构建」的日志被误判成在等输入，
        // 而真正的提问行（`Ok to proceed? (y)`）本身就在下一行。
    ];

    /// <summary>命中返回触发它的那一行（已去空白），否则 null。</summary>
    public static string? Detect(string? output)
    {
        if (string.IsNullOrEmpty(output)) return null;

        foreach (var raw in output.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (line.Length == 0) continue;

            foreach (var marker in Markers)
                if (line.Contains(marker, StringComparison.OrdinalIgnoreCase))
                    return line.Length > 200 ? line[..200] + "…" : line;
        }
        return null;
    }

    /// <summary>命中后给模型看的处置建议（换成非交互参数重试，而不是再等一轮）。</summary>
    /// <param name="command">原命令，回显给模型。</param>
    /// <param name="background">后台命令才需要先 stop_command；前台命令已经被超时路径杀掉了。</param>
    public static string Advice(string command, bool background = true) =>
        "子进程的 stdin 已关闭，它无法收到回答；" +
        (background ? "请先 stop_command 掉它，再换非交互写法重试：" : "请换非交互写法重试：") + "\n" +
        "  - npm / npx：加 --yes（npx --yes …），或先 `npm install` 装好依赖再构建\n" +
        "  - git：设置 GIT_TERMINAL_PROMPT=0，或改用只读的 git_* 查询工具\n" +
        "  - 其它工具：查它的 --yes / --non-interactive / --batch 选项\n" +
        $"命令: {command}";
}
