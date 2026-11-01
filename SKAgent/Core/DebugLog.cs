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

    /// <summary>
    /// 启动时配置一次。<paramref name="categories"/> 为 <see cref="Category.None"/> 且
    /// <paramref name="verbose"/> 为 true 时，按「--verbose 单独使用」的语义打开全部类别。
    /// </summary>
    public static void Configure(Category categories, bool verbose)
    {
        Verbose = verbose;
        Enabled = categories == Category.None && verbose ? Category.All : categories;
    }

    /// <summary>当前类别是否启用。</summary>
    public static bool IsEnabled(Category category) => (Enabled & category) != 0;

    /// <summary>写一条诊断（未启用该类别时直接返回）。</summary>
    public static void Write(Category category, string message)
    {
        if (!IsEnabled(category)) return;
        Console.Error.WriteLine(
            $"[{DateTime.Now:HH:mm:ss.fff}] [debug:{Name(category)}] {Flatten(message)}");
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
