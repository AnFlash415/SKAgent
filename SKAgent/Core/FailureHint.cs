using System.Text.RegularExpressions;

namespace SKAgent.Core;

/// <summary>
/// 失败自助诊断：把**常见的错误文案**翻译成「下一步该做什么」，追加到工具结果尾部。
///
/// 为什么需要：<see cref="ToolFailure"/> 只回答「这次是不是失败」，<see cref="ToolFailureGuard"/>
/// 只回答「是不是在原地重试」，模型拿到的仍然只有一段原始报错。实测会话里模型对着
/// <c>py -3 -c "import os; …"</c> 连续失败 20+ 次（引号被 shell 吃掉，Python 只看到
/// <c>"import</c>），每次都在微调同一句命令——它缺的不是「再试一次」，而是
/// 「这条路走不通，改写成脚本文件」这一句。
///
/// 设计约束：
/// <list type="bullet">
///   <item>**纯函数**：无 IO、无状态、永不抛异常（供执行循环与离线 E2E 共用）；</item>
///   <item>**最多给一条**：多条规则同时命中时只回第一条，避免刷屏；</item>
///   <item>**只由调用方在确实失败时调用**：内容里恰好出现这些字样（读日志、grep 命中）
///         不该被当成错误，所以本类不做失败判定，交给 <see cref="ToolFailure.IsFailure"/>。</item>
/// </list>
///
/// 新增规则时：标记要选**足够独特**的片段（宁可少匹配，也不要误报），建议文案必须包含
/// 一个可执行的替代动作（换成什么工具/参数），不要只说「请检查」。
/// </summary>
internal static class FailureHint
{
    /// <summary>错误标记 → 建议（按顺序匹配，命中即返回，因此把更具体的放前面）。</summary>
    private static readonly (string Marker, string Advice)[] Rules =
    [
        // Python 内联代码：cmd 把 -c 后面的引号吃掉，解释器只看到半截字符串。
        // 这是实测里最高频的死循环来源（同一会话 20+ 次），提示必须明确指向「写成脚本文件」。
        ("SyntaxError: unterminated string literal",
            "用 -c/-Command 内联传代码时引号被 shell 吃掉了。把代码写成脚本文件（放临时脚本目录）再执行该文件，不要用 -c 内联。"),
        ("File \"<string>\"",
            "用 -c/-Command 内联传代码时引号被 shell 吃掉了。把代码写成脚本文件（放临时脚本目录）再执行该文件，不要用 -c 内联。"),

        // 命令不存在：优先由 MissingCommand + AdviceForMissing 按实际命令给替代，
        // 这两条仅是取不到命令名时的通用兜底。
        ("不是内部或外部命令",
            "这条命令在本机不存在。先用 `where <命令>` 确认；找不到就用等价的专用工具（读文件 read_file、检索 grep、列目录 list_files），不要原样重试。"),
        ("is not recognized as an internal or external command",
            "这条命令在本机不存在。先用 `where <命令>` 确认；找不到就用等价的专用工具（读文件 read_file、检索 grep、列目录 list_files），不要原样重试。"),

        // findstr 对超长行有限制：把 dir /s /b 的长路径或大文件管道进来必然失败
        ("FINDSTR: 行",
            "findstr 对超长行有限制（常见于把 `dir /s /b` 的长路径或大文件管道进来）。找文件改用 glob，看内容改用 read_file，检索改用 grep 工具。"),
        ("FINDSTR: line",
            "findstr 对超长行有限制（常见于把 `dir /s /b` 的长路径或大文件管道进来）。找文件改用 glob，看内容改用 read_file，检索改用 grep 工具。"),

        // cmd 的路径引号问题（含空格路径没加引号、多行命令被截断等）
        ("文件名、目录名或卷标语法不正确",
            "路径写法有问题：含空格或特殊字符的路径要整体加双引号；多行或引号很多的命令请写成脚本文件再执行。"),

        // 超时：默认 30s 对安装/构建/训练都不够，必须给出两条具体出路
        ("命令执行超时（",
            "默认 30 秒常不够：给 timeoutMs 传更大的值，或用 background=true 启动后用 wait_command 等它结束（会返回退出码与日志尾部）。不要重复重跑同一条命令。"),
        ("工具执行超时（",
            "外部工具默认 30 秒超时：给 timeoutMs 传更大的值；需要长时间运行的程序改用 run_command（background=true）启动再读日志。"),

        // 权限
        ("拒绝访问",
            "权限不足：确认目标路径可写、文件未被其它进程占用；换一个有权限的位置，或向用户说明需要什么权限。"),
        ("Access is denied",
            "权限不足：确认目标路径可写、文件未被其它进程占用；换一个有权限的位置，或向用户说明需要什么权限。"),
        ("Permission denied",
            "权限不足：确认目标路径可写、文件未被其它进程占用；换一个有权限的位置，或向用户说明需要什么权限。"),

        // cd 目标目录不存在：实测同一会话 187 条命令以 `cd /d …` 开头、40 条失败。
        // 根因不是路径拼错，而是 run_command 曾经没有 workdir 参数，模型只能每次手写 cd。
        ("系统找不到指定的路径",
            "路径不存在（常见于 `cd /d X && …` 里 X 写错或目录已移动）。要在别的目录执行，直接给 run_command 传 workdir 参数（相对路径按项目根解析），不要在命令前拼 cd；先用 glob / list_files 确认目录真实存在。"),
        ("The system cannot find the path specified",
            "路径不存在（常见于 `cd /d X && …` 里 X 写错或目录已移动）。要在别的目录执行，直接给 run_command 传 workdir 参数（相对路径按项目根解析），不要在命令前拼 cd；先用 glob / list_files 确认目录真实存在。"),

        // 路径不存在（命令侧；文件工具自己已有更准确的文案）
        ("找不到文件",
            "路径不存在：先用 list_files / glob 确认实际位置，再执行命令。"),
        // PowerShell 的 Select-String / Get-Content 用「找不到路径」而不是「找不到文件」
        ("找不到路径",
            "路径不存在：先用 glob 或 list_files 确认实际路径，再访问；不要照着猜的路径反复重试。"),
        ("No such file or directory",
            "路径不存在：先用 list_files / glob 确认实际位置，再执行命令。"),

        // Python 依赖缺失：多半是解释器不一致（装到 python，跑的是 py -3）
        ("ModuleNotFoundError",
            "缺少 Python 模块：确认运行的解释器与安装依赖时一致（如 `py -3 -m pip install …`），先装依赖再重试。"),

        // 服务未监听
        ("Connection refused",
            "目标服务没有在监听：确认服务已启动、端口正确，再重试。"),
        ("ECONNREFUSED",
            "目标服务没有在监听：确认服务已启动、端口正确，再重试。"),

        // git 目录不对
        ("not a git repository",
            "当前目录不是 git 仓库：切到仓库根目录执行，或用 `git -C <仓库路径> …`。"),
    ];

    /// <summary>建议在工具结果里的固定前缀（E2E 与文档共用，改文案时同步）。</summary>
    public const string Prefix = "\n\n建议: ";

    /// <summary>
    /// 按失败结果给出**一条**可操作建议；没有匹配返回 null。
    /// 调用方应先用 <see cref="ToolFailure.IsFailure"/> 确认这次确实失败，
    /// 否则「读取的日志里恰好有这些字样」也会被当成错误建议。
    /// </summary>
    public static string? For(string? result)
    {
        if (string.IsNullOrEmpty(result)) return null;

        // 「命令不存在」按**实际缺失的命令**给替代：一律说「Python 用 py -3」对 adb/sed
        // 是误导（实测会话里 adb 缺失 16 次、tail/head/sed 8 次）。
        if (MissingCommand(result) is { } missing)
            return AdviceForMissing(missing);

        foreach (var (marker, advice) in Rules)
            if (result.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return advice;
        return null;
    }

    /// <summary>
    /// 从「命令不存在」类报错里取出缺失的命令名（cmd 中文 / cmd 英文 / PowerShell 三种文案）；
    /// 取不到返回 null。纯函数，供 E2E 直接断言。
    /// </summary>
    internal static string? MissingCommand(string? result)
    {
        if (string.IsNullOrEmpty(result)) return null;

        // cmd 中文: 'python' 不是内部或外部命令，也不是可运行的程序
        var m = Regex.Match(result,
            @"['""]([^'""\r\n]{1,64})['""]\s*(?:不是内部或外部命令|is not recognized as an internal or external command)",
            RegexOptions.IgnoreCase);
        // PowerShell: 无法将“adb”项识别为 cmdlet
        if (!m.Success)
            m = Regex.Match(result, @"无法将[“""]([^”""\r\n]{1,64})[”""]项识别为");
        // PowerShell 英文: The term 'adb' is not recognized as the name of a cmdlet
        if (!m.Success)
            m = Regex.Match(result, @"The term '([^'\r\n]{1,64})' is not recognized", RegexOptions.IgnoreCase);

        if (!m.Success) return null;
        var name = m.Groups[1].Value.Trim();
        return name.Length == 0 ? null : name;
    }

    /// <summary>Unix 专有命令：Windows cmd 默认没有，必须指向等价工具而不是让它再试一次。</summary>
    private static readonly HashSet<string> UnixOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "sed", "awk", "head", "tail", "wc", "ls", "rm", "cp", "mv", "touch",
        "chmod", "chown", "xargs", "tee", "sort", "uniq", "cut", "which", "cat", "find",
    };

    /// <summary>
    /// PowerShell 内置 cmdlet：只在 PowerShell 里存在，cmd 里没有。
    /// 出现「'Select-Object' 不是内部或外部命令」几乎总是同一类问题——模型把带 `|` 的
    /// PowerShell 管道直接交给 run_command（cmd /c），cmd 把 `|` 当自己的管道符，
    /// 后半段被拆成一条独立命令执行（实测会话里就是这么失败的）。
    /// 正确做法是整段写成 .ps1 再 `powershell -File` 执行，不要用 `-Command` 内联管道。
    /// </summary>
    private static readonly HashSet<string> PowerShellCmdlets = new(StringComparer.OrdinalIgnoreCase)
    {
        "Select-Object", "Where-Object", "ForEach-Object", "Sort-Object", "Group-Object",
        "Measure-Object", "Format-Table", "Format-List", "Format-Wide", "Out-File",
        "Out-String", "Out-Null", "Write-Output", "Write-Host", "Get-Content", "Set-Content",
        "Add-Content", "Get-ChildItem", "Get-Item", "Get-ItemProperty", "Set-ItemProperty",
        "Get-Process", "Stop-Process", "Start-Process", "Get-Service", "Get-Command",
        "Get-Member", "Get-Location", "Set-Location", "Test-Path", "New-Item", "Remove-Item",
        "Copy-Item", "Move-Item", "Rename-Item", "Join-Path", "Split-Path", "Resolve-Path",
        "Select-String", "ConvertTo-Json", "ConvertFrom-Json", "Invoke-WebRequest",
        "Invoke-RestMethod", "Invoke-Expression", "Get-PSDrive",
    };

    /// <summary>按缺失的命令名给出可执行的替代方案（取不到具体命令时用通用建议）。</summary>
    internal static string AdviceForMissing(string command)
    {
        var name = command.Trim();
        // 允许误把整段命令塞进来时只取首词
        var space = name.IndexOfAny([' ', '\t']);
        if (space > 0) name = name[..space];

        // 环境变量写法（%ADB% / $ADB / ${ADB} / $env:ADB）：cmd 在**解析整行时**一次性展开 %VAR%，
        // `set ADB=… & %ADB% devices` 里的展开发生在 set 之前，拿到的是空值/字面量，必然报「不是内部或外部命令」。
        // 这不是「命令不存在」，给 where 建议只会让它继续原样重试（实测会话里出现过）。
        if (LooksLikeEnvironmentVariable(name, out var variable))
            return $"`{name}` 是环境变量写法，不能这样当命令执行：cmd 在解析**整行**时就展开了 %VAR%，"
                 + "`set VAR=值 & %VAR% …` 里的展开发生在 set 之前，拿到的是空值或字面量。"
                 + "改成两条命令分别执行（先 set，下一次调用再用 %VAR%），"
                 + "或直接写完整路径（如 `C:\\…\\adb.exe`）；需要在同一条命令里展开时用 `call %VAR%`。"
                 + $"现在直接用完整路径或 `where {variable}` 找到可执行文件，不要原样重试。";

        // 盘符/路径片段被当成命令（'C:'、'C:\\Program'）：多半是含空格的路径没加引号，被 cmd 拆成了多段。
        // 这类同样不该给「where C:」这种误导建议。
        if (LooksLikePathFragment(name))
            return $"`{name}` 是路径/盘符片段，不是可执行命令：多半是含空格的路径没加引号，被 cmd 拆成了多段。"
                 + "把完整路径整体加双引号再执行（如 \"C:\\Program Files\\App\\app.exe\"）；"
                 + "切换盘符/目录请用 `cd /d \"路径\"`（或给 run_command 传 workdir），不要写 `C: && …`。";

        var bare = BaseCommandName(name);

        if (bare.Equals("python", StringComparison.OrdinalIgnoreCase)
            || bare.Equals("python3", StringComparison.OrdinalIgnoreCase))
            return "`python` 不在 PATH：Windows 上改用 `py -3`（先 `py -3 --version` 确认），本会话都不要再用 `python`。";

        if (bare.Equals("adb", StringComparison.OrdinalIgnoreCase))
            return "`adb` 不在 PATH：它在 Android SDK 的 platform-tools 里，先 `where adb`；"
                 + "没有就试 `dir /s /b %LOCALAPPDATA%\\Android\\Sdk\\platform-tools\\adb.exe`，"
                 + "找到后用**完整路径**调用，本会话都沿用它，不要每次重试裸 `adb`。";

        // 必须放在 UnixOnlyTools 之前判断：PowerShell 的 Sort-Object/Get-Content 与 Unix 的
        // sort/cat 是两回事，误报成「Unix 工具」会让模型继续在 cmd 里拼管道。
        if (PowerShellCmdlets.Contains(bare))
            return $"`{bare}` 是 PowerShell 内置 cmdlet，cmd 里没有——这通常是把带 `|` 的 PowerShell 管道"
                 + "直接交给了 run_command，cmd 在 `|` 处把它拆成了两条命令（后半段被当成独立命令执行）。"
                 + "把整段 PowerShell 写成 .ps1 脚本文件（放临时脚本目录），再用 "
                 + "`powershell -NoProfile -ExecutionPolicy Bypass -File <脚本路径>` 执行；"
                 + "不要用 `powershell -Command \"… | …\"` 内联传管道，也不要原样重试。";

        if (UnixOnlyTools.Contains(bare))
            return $"`{bare}` 是 Unix 工具，Windows cmd 没有：读文件用 read_file（offset/limit 分段）、"
                 + "检索用 grep 工具、列目录用 list_files、看文件末尾用 "
                 + "`powershell -NoProfile -Command \"Get-Content -Tail 50 <文件>\"`。不要再拼 Unix 管道。";

        return $"`{bare}` 在本机不存在：先用 `where {bare}` 确认；找不到就用等价的专用工具"
             + "（读文件 read_file、检索 grep、列目录 list_files），不要原样重试。";
    }

    /// <summary>
    /// 从命令名里取基名（剥引号、路径目录与扩展名）。
    /// 不用 <see cref="Path.GetFileNameWithoutExtension"/>：对 <c>C:</c> 之类会返回空串/异常形态，
    /// 最终文案出现空命令名反而更误导。
    /// </summary>
    private static string BaseCommandName(string name)
    {
        var trimmed = name.Trim().Trim('"', '\'');
        var sep = trimmed.LastIndexOfAny(['\\', '/']);
        if (sep >= 0 && sep < trimmed.Length - 1)
            trimmed = trimmed[(sep + 1)..];
        var dot = trimmed.LastIndexOf('.');
        if (dot > 0) trimmed = trimmed[..dot];
        return trimmed.Length == 0 ? name.Trim() : trimmed;
    }

    /// <summary><c>%VAR%</c> / <c>$VAR</c> / <c>${VAR}</c> / <c>$env:VAR</c> 形态的环境变量引用。</summary>
    private static bool LooksLikeEnvironmentVariable(string name, out string variable)
    {
        var t = name.Trim();
        if (t.Length >= 3 && t[0] == '%' && t[^1] == '%')
        {
            variable = t[1..^1].Trim();
            return variable.Length > 0;
        }
        if (t.Length >= 2 && t[0] == '$')
        {
            var rest = t[1..].Trim();
            if (rest.StartsWith("env:", StringComparison.OrdinalIgnoreCase))
                rest = rest[4..];
            rest = rest.Trim('{', '}');
            variable = rest;
            return rest.Length > 0 && (char.IsLetter(rest[0]) || rest[0] == '_');
        }
        variable = "";
        return false;
    }

    /// <summary>盘符或盘符路径片段（<c>C:</c> / <c>C:\Program</c> / <c>C:/x</c>）。</summary>
    private static bool LooksLikePathFragment(string name)
    {
        var t = name.Trim().Trim('"', '\'');
        return t.Length >= 2 && char.IsLetter(t[0]) && t[1] == ':';
    }

    /// <summary>渲染成可直接追加到工具结果尾部的文本（含前缀；无建议返回 null）。</summary>
    public static string? Suffix(string? result) =>
        For(result) is { } advice ? Prefix + advice : null;
}
