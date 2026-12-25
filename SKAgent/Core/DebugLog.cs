namespace SKAgent.Core;

/// <summary>
/// <c>--debug</c> 诊断日志：按类别过滤、单行写 stderr。
///
/// 设计要点：
///   - **一律写 stderr**：<c>-p</c> 模式下 stdout 只允许结果 JSON，诊断不能混进去；
///   - 按类别开关（tool / gateway / context / hook / mcp / settings / session），
///     <c>--debug</c> 不带值 = 全开，<c>--debug=tool,gateway</c> 只开指定类别；
///   - <c>--verbose</c> 额外输出明细（完整参数与结果预览）；
///   - 每条带毫秒时间戳，便于对照耗时；内容压成一行（换行/制表符转空格），
///     避免一条日志把终端刷出好几行；
///   - 可选**同时落盘**（<c>--log-file &lt;路径&gt;</c>）：终端在滚动、会话在关闭、进程已经退出之后，
///     日志文件仍然在。无人值守（<c>-p</c>）排查「上次为什么失败」靠的就是它——stderr 早被 CI 吞掉了；
///   - 解析与格式化都是纯函数，离线 E2E 可直接覆盖。
/// </summary>
public static class DebugLog
{
    /// <summary>诊断类别（位标志）。</summary>
    [Flags]
    public enum Category
    {
        None = 0,
        /// <summary>工具调用的开始/结束/耗时/结果长度。</summary>
        Tool = 1,
        /// <summary>模型请求（模型名、消息数、耗时、token）。</summary>
        Gateway = 2,
        /// <summary>上下文压缩（触发原因、裁剪点、保留条数）。</summary>
        Context = 4,
        /// <summary>生命周期钩子（事件、主体、退出码、耗时）。</summary>
        Hook = 8,
        /// <summary>MCP 服务器增删与重连。</summary>
        Mcp = 16,
        /// <summary>分层设置加载（每层路径、覆盖/忽略字段）。</summary>
        Settings = 32,
        /// <summary>会话新建/续聊/回退/摘要落盘。</summary>
        Session = 64,
        All = Tool | Gateway | Context | Hook | Mcp | Settings | Session,
    }

    /// <summary>已启用的类别（<see cref="Configure"/> 设置，默认全关）。</summary>
    public static Category Enabled { get; private set; } = Category.None;

    /// <summary>是否输出明细（<c>--verbose</c>）。</summary>
    public static bool Verbose { get; private set; }

    /// <summary>日志文件完整路径（<c>--log-file</c> 生效时为非空；否则 null）。</summary>
    public static string? LogFilePath { get; private set; }

    /// <summary>
    /// 日志文件打开失败的原因（目录不可写等）。调用方应打印提示但**继续运行**——
    /// 诊断日志落不了盘不是启动失败的理由。
    /// </summary>
    public static string? LogFileError { get; private set; }

    /// <summary>文件写入的互斥锁（并行工具调用会并发写日志）。</summary>
    private static readonly object FileLock = new();

    /// <summary>
    /// 启动时配置一次。<paramref name="categories"/> 为 <see cref="Category.None"/> 且
    /// <paramref name="verbose"/> 为 true 时，按「--verbose 单独使用」的语义打开全部类别。
    /// <paramref name="logFilePath"/> 非空时同时把每条诊断追加到该文件（相对路径以进程当前目录为基准），
    /// 且未显式给出类别时默认打开全部类别（否则文件里只有一行文件头）。
    /// </summary>
    public static void Configure(Category categories, bool verbose, string? logFilePath = null)
    {
        Verbose = verbose;
        Enabled = categories == Category.None && verbose ? Category.All : categories;

        // 只要指定了日志文件就默认打开全部类别：否则用户拿到一个只有文件头的空文件，
        // 还得再猜一次「是不是必须同时给 --debug」。
        if (!string.IsNullOrWhiteSpace(logFilePath) && Enabled == Category.None)
            Enabled = Category.All;

        LogFilePath = OpenLogFile(logFilePath);
    }

    /// <summary>
    /// 解析日志文件路径：空白返回 null；相对路径以 <paramref name="currentDirectory"/> 为基准。
    /// 非法路径返回 null（不抛异常）。纯函数，供 E2E 直接验证。
    /// </summary>
    internal static string? ResolveLogPath(string? path, string currentDirectory)
    {
        var text = (path ?? "").Trim();
        if (text.Length == 0) return null;
        try
        {
            return Path.GetFullPath(Path.IsPathRooted(text)
                ? text
                : Path.Combine(currentDirectory, text));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                      or PathTooLongException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>建好父目录并写一行文件头；失败只记原因、返回 null（绝不抛出）。</summary>
    private static string? OpenLogFile(string? path)
    {
        LogFileError = null;
        if (string.IsNullOrWhiteSpace(path)) return null;

        var full = ResolveLogPath(path, Environment.CurrentDirectory);
        if (full is null)
        {
            LogFileError = $"日志文件路径无效: {path}";
            return null;
        }

        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.AppendAllText(full,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [debug:session] 诊断日志开始"
                + $"（PID {Environment.ProcessId}，类别 {Describe(Enabled)}）{Environment.NewLine}");
            return full;
        }
        catch (Exception ex)
        {
            LogFileError = $"无法写入日志文件 {full}: {ex.Message}";
            return null;
        }
    }

    /// <summary>当前类别是否启用。</summary>
    public static bool IsEnabled(Category category) => (Enabled & category) != 0;

    /// <summary>写一条诊断（未启用该类别时直接返回）。</summary>
    public static void Write(Category category, string message)
    {
        if (!IsEnabled(category)) return;
        Console.Error.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] [debug:{Name(category)}] {Flatten(message)}");
        AppendToFile(category, message);
    }

    /// <summary>
    /// 追加一行到日志文件（未启用文件日志时直接返回）。
    /// 文件里带**完整日期**（终端只显示时分秒，但日志文件可能横跨多天）；写失败一律吞掉。
    /// </summary>
    private static void AppendToFile(Category category, string message)
    {
        var path = LogFilePath;
        if (path is null) return;
        try
        {
            lock (FileLock)
                File.AppendAllText(path,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [debug:{Name(category)}] "
                    + $"{Flatten(message)}{Environment.NewLine}");
        }
        catch (Exception)
        {
            // 诊断日志是旁路：写不进去也不能影响主流程，更不能递归报错
        }
    }

    /// <summary>写一条明细（除类别外还要求 <c>--verbose</c>）。</summary>
    public static void VerboseWrite(Category category, string message)
    {
        if (!Verbose) return;
        Write(category, message);
    }

    /// <summary>
    /// 解析 <c>--debug</c> 的取值：逗号/分号/空白分隔、大小写不敏感；
    /// 空值表示全部类别（与不带值一致）；未知词返回错误描述。
    /// </summary>
    public static bool TryParseCategories(string? text, out Category categories, out string? error)
    {
        categories = Category.None;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            categories = Category.All;
            return true;
        }

        foreach (var raw in text.Split([',', ';', ' ', '\t', '\r', '\n'],
                     StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "all":
                    categories |= Category.All;
                    break;
                case "tool":
                case "tools":
                    categories |= Category.Tool;
                    break;
                case "gateway":
                case "api":
                case "model":
                    categories |= Category.Gateway;
                    break;
                case "context":
                case "compact":
                    categories |= Category.Context;
                    break;
                case "hook":
                case "hooks":
                    categories |= Category.Hook;
                    break;
                case "mcp":
                    categories |= Category.Mcp;
                    break;
                case "settings":
                case "config":
                    categories |= Category.Settings;
                    break;
                case "session":
                case "sessions":
                    categories |= Category.Session;
                    break;
                default:
                    // 失败时清空，避免调用方误用「半解析」的结果
                    categories = Category.None;
                    error = $"--debug 只支持 all/tool/gateway/context/hook/mcp/settings/session（收到: {raw}）";
                    return false;
            }
        }
        return true;
    }

    /// <summary>类别集合的可读名字：<c>all</c> / <c>tool,gateway</c> / <c>（无）</c>。</summary>
    public static string Describe(Category categories)
    {
        if (categories == Category.None) return "（无）";
        if ((categories & Category.All) == Category.All) return "all";

        var names = new List<string>();
        foreach (var category in AllCategories)
            if ((categories & category) != 0)
                names.Add(Name(category));
        return string.Join(",", names);
    }

    /// <summary>单个类别名；同时含多个位时退回 <see cref="Describe"/>。</summary>
    public static string Name(Category category) => category switch
    {
        Category.Tool => "tool",
        Category.Gateway => "gateway",
        Category.Context => "context",
        Category.Hook => "hook",
        Category.Mcp => "mcp",
        Category.Settings => "settings",
        Category.Session => "session",
        Category.All => "all",
        Category.None => "none",
        _ => Describe(category),
    };

    /// <summary>把多行内容压成一行（日志一条只占一行）。</summary>
    public static string Flatten(string? message)
        => (message ?? "")
            .Replace("\r\n", " ")
            .Replace('\n', ' ')
            .Replace('\r', ' ')
            .Replace('\t', ' ');

    /// <summary>按上限截断字符串（<c>--verbose</c> 时用更长的上限）。</summary>
    public static string Clamp(string? text, int maxChars)
    {
        var value = text ?? "";
        if (maxChars <= 0 || value.Length <= maxChars) return value;
        return value[..maxChars] + $"…（共 {value.Length} 字符）";
    }

    private static readonly Category[] AllCategories =
    [
        Category.Tool, Category.Gateway, Category.Context, Category.Hook,
        Category.Mcp, Category.Settings, Category.Session,
    ];
}
