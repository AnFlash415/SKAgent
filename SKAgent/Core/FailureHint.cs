using System.Text;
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
    /// <summary>内联执行 Python 时 traceback 里的文件标记（转义了引号，匹配的就是原文 <c>File "&lt;string&gt;"</c>）。</summary>
    internal const string InlineFileMarker = "File \"<string>\"";

    /// <summary>
    /// 比「运行期异常」更具体的 Python 标记：它们同样只出现在 traceback 里，但结论直指根因
    /// （改名 / 装依赖 / 改 API）。命中时由规则表回答，<see cref="PythonRuntimeAdvice"/> 让位。
    /// 顺序无关（只做包含判断），但只有排在 <see cref="InlineFileMarker"/> 之前才有意义。
    /// </summary>
    private static readonly string[] SpecificPythonMarkers =
    [
        "partially initialized module",
        "most likely due to a circular import",
        // 同名撞库的第二种形态（CPython 3.8+ 固定文案）。实测会话 20261201-095607：
        // `.agent-tmp\bisect.py` → `ImportError: cannot import name 'bisect' from 'bisect'
        // (consider renaming … since it has the same name as the standard library module …)`，
        // 报错原文已经说了改名，却被答成「运行期异常，错在代码本身」。
        "same name as the standard library module",
        "ModuleNotFoundError",
        // 文件被占用：Python 的 PermissionError 本质是 OS 权限/占用，不是代码写错。
        // 实测会话 20261201-095607 第 17 步：残留的 wpp.exe 锁着 .pptx，模型收到「错在代码本身」，
        // 直到自己 `tasklist | findstr wpp` + `taskkill` 才解开。
        "PermissionError",
        // 调用返回了 None（COM 的 Open 失败、open/find 没找到）：与「库版本改名」是两回事。
        "'NoneType' object has no attribute",
        "has no attribute",
    ];

    /// <summary>错误标记 → 建议（按顺序匹配，命中即返回，因此把更具体的放前面）。</summary>
    private static readonly (string Marker, string Advice)[] Rules =
    [
        // Python 内联代码：cmd 把 -c 后面的引号吃掉，解释器只看到半截字符串。
        // 这是实测里最高频的死循环来源（同一会话 20+ 次），提示必须明确指向「写成脚本文件」。
        ("SyntaxError: unterminated string literal",
            "用 -c/-Command 内联传代码时引号被 shell 吃掉了。把代码写成脚本文件（放临时脚本目录）再执行该文件，不要用 -c 内联。"),

        // 编码错误必须排在 `InlineFileMarker` 之前：内联执行的 Python 报错栈里**同样**有
        // `File "<string>", line 1`，于是读 GBK 文件失败会被误诊成「引号被 shell 吃掉了」。
        // 实测会话 20261126-135729 第 125 步：`-c` 那段代码语法完全正确，只是用 utf-8 打开了
        // GBK 日志（UnicodeDecodeError: 'utf-8' codec can't decode byte 0xb1），却收到「引号被吃掉」
        // 的建议——照着改只会更乱。这里按错误**类型**先分流：先认准编解码失败，再谈引号。
        ("UnicodeDecodeError",
            "这是**文件编码**不匹配，不是代码写错：目标文件不是 UTF-8（中文 Windows 上多半是 GBK）。"
            + "换文件工具的 read_file（自动识别 BOM / UTF-16 / UTF-8 / GBK），"
            + "或在脚本里显式指定编码（open(path, encoding='gbk', errors='replace')）；不要靠改代码重新试。"),
        ("UnicodeEncodeError",
            "这是**写出时的编码**问题：目标编码表示不了要写的字符（中文 Windows 控制台常见 GBK 写 emoji）。"
            + "写文件时显式指定 utf-8（open(path, 'w', encoding='utf-8')）；写**控制台/子进程输出**时"
            + "设环境变量 `PYTHONIOENCODING=utf-8`（`chcp 65001` 只管代码页、不管 Python 的 stdout 编码），"
            + "或改为写进文件再用 read_file 读回；也可以去掉不支持的字符。"),

        // 脚本文件名与标准库/依赖同名（inspect.py、json.py…）：解释器导入的是你的脚本而不是库，
        // 于是报 partially initialized module / circular import。实测会话 20261130-143547 第 28 步：
        // `.agent-tmp/inspect.py` 里 `import pymupdf`，pymupdf 自己 `import inspect` 就导回了这份脚本。
        // 这条与「引号被吃掉」无关，改名即可。
        ("partially initialized module", CircularImportAdvice),
        ("most likely due to a circular import", CircularImportAdvice),
        // 同一根因的第二种形态：`import bisect` 导回自己的脚本，报 cannot import name …
        // 并在括号里明说「same name as the standard library module」。实测会话 20261201-095607 第 68 步。
        ("same name as the standard library module", CircularImportAdvice),

        // 缺模块必须排在 `File "<string>"` **与** `where` 查不到**之前**：内联 -c 的报错栈里
        // 同样有 `File "<string>"`，而「where tesseract & py -3 -c "import pytesseract"…」这类
        // 探测命令会同时打出 `信息: 用提供的模式无法找到文件`。实测会话 20261130-143547 第 77 步：
        // 三条 ModuleNotFoundError（OCR 库全缺）被答成「引号被 shell 吃掉」，模型又去改命令写法。
        // 缺依赖是**前置事实**，它同时解释了 where 为什么也查不到。
        ("ModuleNotFoundError",
            "缺少 Python 模块：确认运行的解释器与安装依赖时一致（如 `py -3 -m pip install …`），先装依赖再重试。"
            + "不要因为 `where` 查不到就改命令行写法——这不是引号或转义问题。"),

        // OpenCV 在 Windows 上打不开路径含非 ASCII 字符的图片：`imread` 返回 None，
        // 先打一行 `cv::findDecoder … can't open/read file`，紧接着就是
        // `'NoneType' object has no attribute 'shape'`——按 NoneType 规则会答成
        // 「Open 返回了 None，检查路径或匹配条件」，模型据此反复确认路径（路径本来是对的）。
        // 必须排在两条 NoneType/Attribute 规则之前，按根因回答。
        // 实测会话 20261202-134147 第 14:00 步：`党建联学聚合力-产教融合促发展.png`。
        ("cv::findDecoder", OpenCvNonAsciiPathAdvice),
        ("imread_(", OpenCvNonAsciiPathAdvice),

        // 调用返回了 None：与「库改名」完全不同的根因。实测会话 20261201-095607 第 3 步
        // WPS COM `app.Presentations.Open(...)` 返回 None → `'NoneType' object has no attribute 'Slides'`，
        // 收到的却是「库版本 API 名不同」，照着查 API 名称永远查不出来。
        // 必须排在 `has no attribute` 之前（后者的子串也在这一行里）。
        ("'NoneType' object has no attribute", NoneAttributeAdvice),

        // 库没有这个属性/函数：多版本 API 改名（PyMuPDF 2.x 用 pymupdf.open，不再有 load_page）。
        // 内联与脚本文件两种形态的报错栈都带这一行，且都**不**该被答成「引号被吃」。
        // 实测会话 20261130-143547 第 1043 步：`pym.load_page(0)` → AttributeError 却被指向改写命令。
        ("has no attribute", HasNoAttributeAdvice),

        // 语法族（SyntaxError / IndentationError / TabError）走到这里说明引号确实截断了代码，
        // 按原文回答；运行期异常（AttributeError 等）在上面已被按类型分流，只有未知类型才会落到此处。
        (InlineFileMarker,
            "用 -c/-Command 内联传代码时引号被 shell 吃掉了。把代码写成脚本文件（放临时脚本目录）再执行该文件，不要用 -c 内联。"),

        // 命令不存在：优先由 MissingCommand + AdviceForMissing 按实际命令给替代，
        // 这两条仅是取不到命令名时的通用兜底。
        // 兜底里**不再**写「读文件 read_file / 检索 grep / 列目录 list_files」：缺的是一条命令，
        // 与文件操作未必有关（pip、编译器等），那句话会把模型引向毫不相干的工具。
        ("不是内部或外部命令",
            "这条命令在本机不存在。先用 `where <命令>` 确认它装没装：装了是 PATH 问题（用完整路径），"
            + "没装就找它在哪个解释器/包管理器里（Python 用 `py -3 -m 模块`，Node 用 `npx 包名`），不要原样重试。"),
        ("is not recognized as an internal or external command",
            "这条命令在本机不存在。先用 `where <命令>` 确认它装没装：装了是 PATH 问题（用完整路径），"
            + "没装就找它在哪个解释器/包管理器里（Python 用 `py -3 -m 模块`，Node 用 `npx 包名`），不要原样重试。"),

        // `where` 自己查不到：退出码 1，但**没有**「不是内部或外部命令」那种形态，
        // 所有「命令不存在」的规则都命中不了，模型拿到的只有一句信息。实测会话 20261116-122802：
        // `where rea & where rea-agents …` 全空之后，模型先扫 C:\Users\<用户名> 与整盘（113 秒），
        // 再 grep 21 万个文件（343 秒）——而真正的出路（包不一定提供全局命令，直接 npx 试跑一次）
        // 当时没有任何一句提示说出来，模型直到七分钟后才自己想到。
        //
        // 注意与「命令不存在」的先后：`py -3 -V && pip -V` 只会报 `'pip' 不是内部或外部命令`
        // （`where` 根本不会执行），所以包启动器走的是上面的 MissingCommand → AdviceForMissing
        // 分支；这里只覆盖「模型主动 where 探测、结果全空」的形态。实测会话 20261204-151645 第 2 步。
        ("用提供的模式无法找到文件", MissingFromPathAdvice),
        ("Could not find files for the given pattern", MissingFromPathAdvice),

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

        // .NET 构建把输出文件拷不过去：目标 exe/dll 正被另一个进程占用。
        // 实测会话 20261223-132530：上一轮启动的 ControlCenter.exe 还在跑（是后台任务的子进程），
        // MSB3027 报的 PID 不在后台登记表里，模型直接 stop_command 该 PID 收到「未找到」。
        // 必须排在「拒绝访问」之前——MSB3027 正文里常伴有英文的 "could not be opened"/"being used"。
        ("MSB3027", BuildOutputLockedAdvice),
        ("MSB3021", BuildOutputLockedAdvice),

        // 权限
        ("拒绝访问", FileInUseAdvice),
        ("Access is denied", FileInUseAdvice),
        ("Permission denied", FileInUseAdvice),
        // Python 的 PermissionError（[Errno 13]）在 Windows 上十有八九是文件被别的进程占用，
        // 而不是「代码写错」。实测会话 20261201-095607 第 17 步：残留的 wpp.exe 锁着 .pptx，
        // 模型靠 tasklist/taskkill 才解开。排在上面三条之后（中文/英文原文更短更常用）。
        ("PermissionError", FileInUseAdvice),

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

        // Python 依赖缺失：多半是解释器不一致（装到 python，跑的是 py -3）。
        // 这条规则已前移到 `File "<string>"` 之前（见上方注释），此处不再重复。

        // 服务未监听
        ("Connection refused",
            "目标服务没有在监听：确认服务已启动、端口正确，再重试。"),
        ("ECONNREFUSED",
            "目标服务没有在监听：确认服务已启动、端口正确，再重试。"),

        // Windows Runtime 类型：PowerShell 5.1 不预加载 WinRT 程序集，必须显式 `[类型, 程序集, ContentType=WindowsRuntime]`
        // 预加载一次（或 `Add-Type -AssemblyName`）。实测会话 20261130-143547 第 101 步：OCR 脚本
        // `New-Object Windows.Globalization.Language` 报「找不到类型」，模型两步后才自己想到。
        ("找不到类型 [", WinRtTypeAdvice),
        ("not a git repository",
            "当前目录不是 git 仓库：切到仓库根目录执行，或用 `git -C <仓库路径> …`。"),
    ];

    /// <summary>建议在工具结果里的固定前缀（E2E 与文档共用，改文案时同步）。</summary>
    public const string Prefix = "\n\n建议: ";

    /// <summary>
    /// <c>where &lt;名字&gt;</c> 查不到时的建议（Windows cmd / PowerShell 两种文案共用）。
    ///
    /// 为什么不能只说「它不存在」：npm / pip / cargo 的包**本来就不一定是全局命令**。
    /// <c>rea-agents</c> 这种包只在 npx 临时目录里落地、由 <c>npx</c> 现装现跑，PATH 上永远没有
    /// 一个叫 <c>rea</c> 的可执行文件——于是「where 查不到」这件事本身什么都不说明。
    /// 实测会话 20261116-122802 里模型据此判断「没装」，接着扫 <c>C:\Users\&lt;用户名&gt;</c> 与
    /// 整个盘符（113 秒），再 grep 21 万个文件（343 秒）；真正该做的动作（直接
    /// <c>npx -y pkg@latest --help</c> 试跑一次，看它自己报什么错）七分钟后才被想到。
    /// </summary>
    internal const string MissingFromPathAdvice =
        "`where` 查不到不等于「没装」：npm / pip / cargo 的包**本来就不一定提供全局命令**，"
        + "`npx` 的包只在临时目录里现装现跑，PATH 上永远没有那个名字。\n"
        + "**不要**因此去递归遍历磁盘或全盘 grep 找它——那是最慢的一条路。按顺序做：\n"
        + "① 直接试跑一次：`npx -y <包名>@latest --help`（Python 用 `pip show <包名>`，"
        + "Rust 用 `cargo install --list`，全局 npm 包用 `npm ls -g --depth=0`）；"
        + "它自己会报出真正的障碍（引擎版本、网络、权限），那才是下一步的依据。\n"
        + "② 看系统提示【本机工具链】里探到的缓存目录（npx 缓存 / npm 全局前缀 / pip site-packages），"
        + "要确认文件在不在就 glob 到那个具体目录，不要从用户主目录往下扫。\n"
        + "③ 用户说「我装过了」时，装的东西可能是配置（MCP 注册、skills 目录），"
        + "不一定是一个命令——先去那个工具自己的配置位置核对，而不是找可执行文件。";

    /// <summary>
    /// 按失败结果给出**一条**可操作建议；没有匹配返回 null。
    /// 按失败结果给出**一条**可操作建议；没有匹配返回 null。
    /// 调用方应先用 <see cref="ToolFailure.IsFailure"/> 确认这次确实失败，
    /// 否则「读取的日志里恰好有这些字样」也会被当成错误建议。
    /// </summary>
    public static string? For(string? result)
    {
        if (string.IsNullOrEmpty(result)) return null;

        // 「等用户动手」类失败最先回答：它们不是调用写法问题，任何「换参数 / 换工具 / 查路径」的建议
        // 都只会把模型带偏（见 ToolFailure.NeedsUserAction）。实测会话 20261207-143528：
        // get_selection_node 连续「没有选中图层」，模型被护栏劝去换参数，换出了下面第二种错误。
        if (result.Contains("没有选中图层", StringComparison.Ordinal))
            return "这不是调用写法问题，而是 MasterGo 画布上**还没有选中图层**："
                 + "请用户先在画布中选中目标页面/图层（或确认已打开要还原的文件），然后**原样再调一次**；"
                 + "不要改参数、不要换工具，也不要反复重试——没选中时任何参数都读不到内容。"
                 + "如果用户已经选中，请它确认 MCP 插件连的是同一个文件和窗口。";

        if (result.Contains("未解析出合法的节点 ID", StringComparison.Ordinal))
            return "节点 ID 的格式不对：MasterGo 的图层 ID 形如 `28:5535`（冒号分隔的两个数字），"
                 + "也可以直接传画布链接（含 layer_id 的那种）。不要传文档 ID——"
                 + "`get_library_list` 返回的 `local-…` 是**文档** ID，不是图层 ID。"
                 + "不确定时就省略 targetNodeId，直接读取当前选中的图层。";

        // `\$` 转义必须排在「命令不存在」之前：PowerShell 把 `\$_.InterfaceType` 当成命令名，
        // 报的正是「无法将“\$_.InterfaceType”项识别为 cmdlet」——走 MissingCommand 分支会得到
        // 「这个命令在本机不存在」，把模型引向 `where` 而不是「别转义 $」。
        if (LooksLikeEscapedPowerShellVariable(result))
            return EscapedPowerShellVariableAdvice;

        // 「命令不存在」按**实际缺失的命令**给替代：一律说「Python 用 py -3」对 adb/sed
        // 是误导（实测会话里 adb 缺失 16 次、tail/head/sed 8 次）。
        if (MissingCommand(result) is { } missing)
            return AdviceForMissing(missing);

        // 整项目类型检查的噪声：既有 .vue 文件里的历史解析错误会淹没本次改动真正的问题。
        // 先于通用规则判断，否则模型只会看到一堆 TS1003/TS1005 而不知道该换验证方式。
        if (IsProjectTypeCheckNoise(result))
            return ProjectTypeCheckAdvice;

        // Node 引擎不匹配必须**先于超时规则**判断：实测会话 20261116-075936 里
        // `npx -y rea-agents@latest --help` 同时打了 EBADENGINE 和超时（180s），
        // 按表顺序会先命中「命令执行超时（」，模型拿到的建议是「调大 timeoutMs」——
        // 它于是继续等这个永远装不上的包，而真正的结论「Node 版本不够、包根本没落地」
        // 被埋在超时输出里，下一个计划仍然是「先找到它装在哪」。引擎不匹配是**前置事实**：
        // 它同时解释了为什么超时、以及为什么后面 where / 全局目录里都找不到。
        if (FindEngineMismatch(result) is { } engine)
            return EngineMismatchAdvice(engine);

        // cmd 不把 `;` 当命令分隔符：`a.py; b.py` 里的 `;` 会被当成文件名的一部分，
        // 于是报「can't open file '…a.py;'」——形态与「路径不存在」几乎一样，但那句建议会
        // 让模型以为路径写错了，去反复确认实际位置。必须用**文件名以 `;` 结尾**这个特征
        // 精确区分，不能只看「No such file or directory」（那是真的路径错误）。
        // 实测会话 20261125-142447：第 33 步这样失败一次之后，模型从此再也不用组合命令，
        // 后面 37 次 run_command 全是单条，把「改→生成→校验」的 2 步拆成 3 步，14 轮白花约 14 步。
        if (HasSemicolonSuffixedPath(result))
            return CmdSemicolonAdvice;

        // Playwright 的浏览器二进制没下载：报错里只有一句 `Executable doesn't exist at …`，
        // 与「路径写错」长得一模一样，模型往往会去核对路径、或改用别的截图手段。
        // 这是前置事实（包装了、浏览器没装），按它回答：先补浏览器，再考虑回退到系统浏览器。
        if (IsPlaywrightBrowserMissing(result))
            return PlaywrightBrowserAdvice;

        // adb 客户端与服务端版本不一致（本机装了两份 adb，端口 5037 上的 daemon 被旧版本占着）。
        // 报错前半句 `adb server version (41) doesn't match this client (39); killing...`
        // 很容易被当成「设备没连上」，模型于是反复 devices/重新插线，真正要做的是统一到同一份 adb。
        if (result.Contains("doesn't match this client", StringComparison.OrdinalIgnoreCase)
            || result.Contains("does not match this client", StringComparison.OrdinalIgnoreCase))
            return AdbVersionMismatchAdvice;

        // YAML 重复键必须在 Python 运行期异常分流**之前**：ruamel/PyYAML 的异常同样带
        // `Traceback (most recent call last)`，通用文案会把根因（重复键）盖成「代码写错了」。
        if (IsYamlDuplicateKey(result))
            return YamlDuplicateKeyAdvice;

        // 内联/脚本执行 Python 时抛出的**运行期**异常（栈顶是某个 XxxError，而不是语法族）：
        // 这不是命令写法问题。实测会话 20261130-143547 第 1043 步 code 写错 API，却收到
        // 「引号被吃掉」——照着改只会白绕一步。必须在 InlineFileMarker / File "<string>" 之前分流。
        //
        // 规则表里排在 `File "<string>"` **之前**的标记（循环导入、缺模块、no attribute…）结论更具体，
        // 命中时交回规则表——它们同样出现在 traceback 里，通用运行期文案会把它们盖掉
        // （会话第 28 步的 circular import 正是这样被吞成「AttributeError 通用建议」）。
        if (PythonRuntimeError(result) is { } pythonError && !HasMarkerBeforeInlineFile(result))
            return PythonRuntimeAdvice(pythonError);

        foreach (var (marker, advice) in Rules)
            if (result.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return advice;
        return null;
    }

    /// <summary>
    /// 结果里是否已经有比「运行期异常」更具体的 Python 结论（见 <see cref="SpecificPythonMarkers"/>）。
    /// 有就交给规则表——它是根因，「代码写错了」只是现象。
    /// </summary>
    private static bool HasMarkerBeforeInlineFile(string result)
    {
        foreach (var marker in SpecificPythonMarkers)
            if (result.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    /// <summary>
    /// 从 Python traceback 里取出**运行期**异常类型名（如 <c>AttributeError</c>、<c>KeyError</c>），
    /// 语法族与编码族返回 null（它们有各自的规则）。
    ///
    /// 判据：有 <c>Traceback (most recent call last)</c>，且首个 <c>XxxError: / XxxException: </c>
    /// 不在「语法/缩进/制表/编解码」名单里——这几类与「-c 的引号被 shell 截断」确有因果关系，
    /// 必须留给前面的专用规则。
    /// </summary>
    internal static string? PythonRuntimeError(string? result)
    {
        if (string.IsNullOrEmpty(result)) return null;
        if (!result.Contains("Traceback (most recent call last)", StringComparison.Ordinal)) return null;

        foreach (Match m in Regex.Matches(result, @"(?m)^([A-Za-z_][A-Za-z0-9_]*(?:Error|Exception)):"))
        {
            var name = m.Groups[1].Value;
            if (IsSyntaxFamily(name)) continue;
            return name;
        }
        return null;
    }

    /// <summary>
    /// 已有专用规则回答的异常类型：语法族（与「-c 引号被截断」确有因果）、编码族（3.304）、
    /// 缺模块（规则表里排在 InlineFileMarker 之前，文案比这里更具体）。它们的建议更准，交给规则表。
    /// </summary>
    private static bool IsSyntaxFamily(string name) => name is
        "SyntaxError" or "IndentationError" or "TabError"
        or "UnicodeDecodeError" or "UnicodeEncodeError" or "UnicodeError"
        or "ModuleNotFoundError";

    /// <summary>运行期异常的可操作建议：错在代码本身，按报错行修，别改命令写法。</summary>
    internal static string PythonRuntimeAdvice(string errorName)
    {
        // 最常见的两种按类型单独点破：AttributeError → API 名/版本；AttributeError 带 circular import
        // 已在前面分流；KeyError/TypeError 等走通用文案。
        var specific = errorName switch
        {
            "KeyError" or "IndexError" => "（取值的键/下标不存在——检查数据实际有什么，别猜）",
            "TypeError" => "（参数个数或类型不对——看函数签名与当前传了什么）",
            _ => "",
        };
        return $"Python 抛了运行期异常 {errorName}{specific}：命令与引号都没问题，错在**代码本身**，"
             + "不要改命令写法或反复重试同一条命令。按 traceback 最后一行定位，"
             + "先查所用库/函数的正确用法再改代码；代码长或多行时写成脚本文件（放临时脚本目录）再跑，"
             + "一次只改一处，改完再看下一行 traceback。";
    }

    /// <summary>
    /// 报错里的文件名是否**以 <c>;</c> 结尾**——这是「把 <c>;</c> 当命令分隔符」的指纹。
    ///
    /// 为什么不能只看「No such file or directory」：那是真的路径写错，建议是「先确认位置」；
    /// 而 <c>py a.py; py b.py</c> 在 cmd 下会把 <c>;</c> 拼进文件名，报出
    /// <c>can't open file '…\a.py;'</c>。只认「打开文件失败 + 引号里以 <c>;</c> 收尾」这一个形态：
    /// 再放宽（只看「路径里有分号」）会把「读到的日志恰好含分号」也判成这类错误。
    /// 纯函数，供 E2E 直接断言。
    /// </summary>
    internal static bool HasSemicolonSuffixedPath(string? result)
    {
        if (string.IsNullOrEmpty(result)) return false;
        // Python: can't open file 'C:\…\a.py;': [Errno 2] No such file or directory
        // 其他解释器/工具可能写成 No such file or directory: 'C:\…\a.py;'
        return Regex.IsMatch(result, @"(?:can't open file|No such file)[^\r\n]*?['""][^'""\r\n]*;\s*['""]",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// 「<c>;</c> 不是 cmd 的命令分隔符」的可操作建议。
    /// 关键信息是**这条路的替代写法**（<c>&amp;&amp;</c> / <c>&amp;</c> / 分两次调用），
    /// 而不是「去确认路径」——路径本来就是对的，模型照着确认位置只会白跑几轮。
    /// </summary>
    internal const string CmdSemicolonAdvice =
        "cmd 不把 `;` 当命令分隔符，`;` 被当成了文件名的一部分（报错里的文件名以 `;` 结尾就是它）。"
        + "这不代表路径写错，不要去找文件。多条命令改用：`a && b`（前一条成功才跑后一条）"
        + "或 `a & b`（无论成败都跑）；也可以分两次 run_command 调用。";

    /// <summary>
    /// Playwright 报「浏览器可执行文件不存在」：包装了、浏览器二进制还没下载。
    /// 判据同时要求 <c>Executable doesn't exist</c> 与 <c>ms-playwright</c>（或 <c>playwright install</c>
    /// 的官方提示）——只看前半句会误伤普通的路径不存在报错。
    /// </summary>
    internal static bool IsPlaywrightBrowserMissing(string? result)
    {
        if (string.IsNullOrEmpty(result)) return false;
        var saysMissing = result.Contains("Executable doesn't exist", StringComparison.OrdinalIgnoreCase)
            || result.Contains("Executable does not exist", StringComparison.OrdinalIgnoreCase);
        if (!saysMissing) return false;
        return result.Contains("ms-playwright", StringComparison.OrdinalIgnoreCase)
            || result.Contains("playwright install", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Playwright 浏览器缺失的可操作建议（见 <see cref="IsPlaywrightBrowserMissing"/>）。</summary>
    internal const string PlaywrightBrowserAdvice =
        "这不是路径写错：Playwright 的 npm 包装好了，但它要驱动的**浏览器二进制还没下载**"
        + "（`Executable doesn't exist at …ms-playwright…` 就是它）。按顺序做：\n"
        + "① 补一次浏览器：`npx playwright install chromium`（首次会下载约 150MB，给足 timeoutMs）；"
        + "需要系统依赖（Linux）时再加 `--with-deps`。\n"
        + "② 本机已经有 Chrome / Edge 时不必下载：用系统浏览器无头截图——"
        + "`chrome --headless=new --disable-gpu --screenshot=<输出.png> --window-size=1440,900 <url>`"
        + "（Edge 把 `chrome` 换成 `msedge`，Windows 上两者都在 PATH 的常见位置）。\n"
        + "不要再反复核对 `ms-playwright` 目录或改代码里的路径——文件本来就不在，代码写得再对也跑不起来。";

    /// <summary>
    /// YAML 重复键：ruamel.yaml 报 <c>while constructing a mapping … found duplicate key</c>，
    /// 并在下面的片段里给出重复的那一行；js-yaml 报 <c>duplicated mapping key</c>。
    /// 只看「duplicate mapping key」字样，避免把别的 YAML 错误也归到这条。
    /// </summary>
    internal static bool IsYamlDuplicateKey(string? result)
        => result is not null
           && (result.Contains("duplicate key", StringComparison.OrdinalIgnoreCase)
               || result.Contains("duplicated mapping key", StringComparison.OrdinalIgnoreCase))
           && result.Contains("mapping", StringComparison.OrdinalIgnoreCase);

    /// <summary>YAML 重复键的可操作建议（见 <see cref="IsYamlDuplicateKey"/>）。</summary>
    internal const string YamlDuplicateKeyAdvice =
        "YAML 里**同一个映射出现了两个同名键**（同一个缩进层级下的同一 key），解析器到第二个就报错——"
        + "不是文件读不了，也不是编码问题。报错片段里会给出重复的那一行：按它定位、把两份合并成一份"
        + "（同名键的后一份不会覆盖前一份，而是直接失败）。注意只合并**同一层级**的键："
        + "不同缩进层级下的同名键是合法的，不要一起删。";

    /// <summary>adb 客户端/服务端版本不一致（多份 adb 抢 5037 端口）的可操作建议。</summary>
    internal const string AdbVersionMismatchAdvice =
        "本机上有多份 adb（常见：Android SDK 一份、模拟器自带一份、某工具目录里还有一份），"
        + "5037 端口上的 daemon 是其中一个旧版本起的，新客户端连上去就报版本不一致。"
        + "处理顺序：\n"
        + "① 看看到底有几份：`where adb`（PowerShell：`Get-Command adb -All`）；\n"
        + "② **选定一份**（优先 Android SDK 的 platform-tools），本会话所有 adb 调用都用它的完整路径；\n"
        + "③ 用选定的那一份重启服务：`\"<完整路径>\\adb.exe\" kill-server`，再 `\"<完整路径>\\adb.exe\" connect <设备地址>`；\n"
        + "④ 仍然冲突时：关掉模拟器设置里的「使用自己的 ADB」，或停掉另一份 adb 的进程再试。\n"
        + "不要反复 `adb devices` / 重新插线——端口上的 daemon 没换，重试多少次都是同一句报错。";

    /// <summary>
    /// 是否把 PowerShell 的 <c>$</c> 写成了 <c>\$</c>（报错里被识别的「命令名」以 <c>\$</c> 开头）。
    ///
    /// 实测会话 20261128-091837：模型给 run_command 传
    /// <c>… | Where-Object {\$_.InterfaceType -eq 'USB'}</c>，PowerShell 把整个
    /// <c>\$_.InterfaceType</c> 当成命令名，报「无法将“\$_.InterfaceType”项识别为 cmdlet」。
    /// 这条报错与「命令不存在」同形，按缺失命令处理只会建议 <c>where</c>——方向完全错。
    ///
    /// 判据必须**同时**满足「有 <c>\$</c> 片段」与「报错是被识别为 cmdlet 的形态」：
    /// 单看前者会把日志里恰好含 <c>\$</c> 的行（正则、路径）误伤。
    /// 纯函数，供 E2E 直接断言。
    /// </summary>
    internal static bool LooksLikeEscapedPowerShellVariable(string? result)
    {
        if (string.IsNullOrEmpty(result)) return false;
        if (!result.Contains("\\$", StringComparison.Ordinal)) return false;
        return Regex.IsMatch(result,
            @"(?:无法将|The term)\s*[“""']*\\\$",
            RegexOptions.IgnoreCase);
    }

    /// <summary>
    /// 脚本自己与标准库/依赖同名（<c>inspect.py</c>）：解释器按搜索路径先导入了你的脚本，
    /// 依赖再 `import inspect` 就导回了自己，报 <c>partially initialized module</c> / circular import。
    /// 实测会话 20261130-143547 第 28 步：<c>.agent-tmp/inspect.py</c> 改名 <c>scan_pdfs.py</c> 后一次通过。
    /// </summary>
    internal const string CircularImportAdvice =
        "脚本的文件名与标准库/依赖里的模块同名（如 inspect.py、json.py、bisect.py）：解释器先导入了你的脚本，"
        + "依赖再 `import inspect` 时导回的是它自己，于是报「partially initialized module / circular import」，"
        + "或「ImportError: cannot import name … (same name as the standard library module)」。"
        + "把脚本改名（如 scan_pdfs.py）再执行；不要改 import 或加 sys.path 去绕。";

    /// <summary>
    /// Python 的 <c>PermissionError</c> / 系统「拒绝访问」：Windows 上绝大多数是**文件被别的进程
    /// 打开着**（WPS / Word / Excel 开着，或残留的 wpp.exe），不是路径没权限、更不是代码写错。
    /// 实测会话 20261201-095607 第 17 步：残留 wpp.exe 锁着 .pptx，模型先被答成「错在代码本身」，
    /// 最后靠 tasklist/taskkill 解开；而该目录里早就有 `~$…pptx` 这个 Office 锁文件。
    /// </summary>
    internal const string FileInUseAdvice =
        "文件被占用（权限不足）：最常见的原因是这个文件**正被别的程序打开着**——WPS/Word/Excel 没关，"
        + "或之前渲染脚本残留的 wpp.exe / winword.exe / excel.exe 还在后台。按顺序做：\n"
        + "① 同目录下若有 `~$` 开头的文件（如 `~$报告.pptx`），说明 Office 正开着它；\n"
        + "② 列出占用进程再按 PID 结束（Windows：`tasklist | findstr /i \"wpp winword excel et wps\"`，"
        + "确认后 `taskkill /f /pid <PID>`；Unix：`lsof -- <文件>` 后 `kill <PID>`）"
        + "——用户正在编辑时先问一句，避免丢未保存内容；\n"
        + "③ 还锁着就先写到一个新文件名，确认无误后再替换原文件。";

    /// <summary>
    /// <c>MSB3027</c> / <c>MSB3021</c>：构建输出文件被正在运行的另一份程序锁住。
    /// 认这类报错的目的是让模型按登记表结束进程，而不是拿报错里的 PID 直接 <c>stop_command</c>——
    /// 那个 PID 往往是后台任务的**子进程**，登记表只有根 PID。
    /// </summary>
    internal const string BuildOutputLockedAdvice =
        "构建输出文件正被另一个进程占用（多半是之前启动的程序还在跑）。按顺序做：\n"
        + "① 先 `list_commands` 看有没有相关后台任务，有就 `stop_command(pid)`（会结束整棵进程树）；\n"
        + "② 报错里给出的 PID（如「文件被“ControlCenter (55820)”锁定」）常是后台任务的**子进程**，"
        + "直接对那个 PID 调 stop_command 只会得到「未找到」——不要反复试，回到 ① 找根任务；\n"
        + "③ 不是自己启动的（IDE / 杀毒 / 用户正在用的程序）：先问用户，确认后可 `taskkill /f /pid <PID>`"
        + "（Unix：`kill <PID>`），或先构建到别的输出目录。";

    /// <summary>
    /// <c>'NoneType' object has no attribute …</c>：上一步调用返回了 None，属性当然不存在。
    /// 与「库版本改名」是两回事——照 API 文档查名称永远查不出来。
    /// </summary>
    internal const string NoneAttributeAdvice =
        "上一步调用返回了 None，所以这个属性不存在（不是库改名的问题）：先确认那次调用的返回值。"
        + "COM 自动化里 `Open(...)` 失败会返回 None——改用已打开的对象（如 `app.ActivePresentation` / "
        + "`app.ActiveDocument`），或打印 `Open` 的返回值看它为什么是 None；"
        + "普通库则是 open/find 没找到目标，检查路径或匹配条件。";

    /// <summary>Python <c>no attribute</c> 的统一建议（库版本 API 改名）。</summary>
    internal const string HasNoAttributeAdvice =
        "库没有这个属性/函数：多半是**库版本的 API 名不同**（如 PyMuPDF 2.x 用 `pymupdf.open(doc)`，"
        + "不再有 `load_page`）。这与命令行引号无关——查一下这个库当前版本的用法"
        + "（`py -3 -c \"help(模块)\"`、包文档，或 `dir(模块)`/`help(对象)` 看有哪些方法），"
        + "再改代码；不要换一种命令写法重试。";

    /// <summary>
    /// OpenCV <c>imread</c> 打不开非 ASCII 路径（Windows 上中文/日文/emoji 路径都会失败）：
    /// 它内部按 ANSI 解码路径，找不到文件就返回 None，并打一行
    /// <c>[ WARN] … cv::findDecoder imread_('…'): can't open/read file</c>。
    /// 直接照抄 Python 的字节流读法（<c>np.fromfile</c> + <c>cv2.imdecode</c>）即可——
    /// 与「路径写错」「库改名」都无关，不要反复确认路径或改 API 名。
    /// </summary>
    internal const string OpenCvNonAsciiPathAdvice =
        "OpenCV 在 Windows 上打不开路径含中文/非 ASCII 字符的图片：`imread` 按 ANSI 解码路径，找不到目标就返回 None，"
        + "报错通常是 `cv::findDecoder … can't open/read file` 加上 `'NoneType' object has no attribute 'shape'`。"
        + "这不是路径写错，也不是库版本问题。改用按字节读："
        + "`img = cv2.imdecode(np.fromfile(path, dtype=np.uint8), cv2.IMREAD_COLOR)`，"
        + "写出时用 `cv2.imencode('.' + ext, img)[1].tofile(path)`；"
        + "同样的坑也出现在 `cv2.VideoCapture`、`cv2.imwrite` 上。";

    /// <summary>
    /// Windows Runtime 类型在 PowerShell 5.1 里要显式预加载程序集。
    /// 实测会话 20261130-143547 第 101 步：OCR 脚本 <c>New-Object Windows.Globalization.Language</c>
    /// 报「找不到类型」，模型两步后才想到 <c>[类型, 程序集, ContentType=WindowsRuntime]</c> 预加载。
    /// </summary>
    internal const string WinRtTypeAdvice =
        "Windows Runtime 类型（Windows.*.Xxx）在 PowerShell 5.1 里不会自动可用，必须先预加载程序集："
        + "`$null = [Windows.Foundation.Metadata.ApiInformation, Windows.Foundation, ContentType=WindowsRuntime]`"
        + " 的形式各 Load 一次（类型所在程序集见报错里的 Namespace），或先 `Add-Type -AssemblyName System.Runtime.WindowsRuntime`；"
        + "预加载之后再 `New-Object`。注意：这也意味着这里的脚本依赖本机 Windows 运行时，跨平台不可用。";

    /// <summary><c>\$</c> 转义的替代写法：直接写 <c>$_</c>，复杂脚本落成 .ps1 用 -File 执行。</summary>
    internal const string EscapedPowerShellVariableAdvice =
        "PowerShell 里 `$` 不需要反斜杠转义：写成 `\\$_` 会让 PowerShell 把 `\\$_.属性` 整个当成命令名"
        + "（所以报「无法将…项识别为 cmdlet」），这不是命令缺失，不要用 `where` 去找它。\n"
        + "直接写 `$_`（如 `Where-Object { $_.InterfaceType -eq 'USB' }`）；"
        + "run_command 的参数是 JSON 字符串，`$` 原样写即可，只有反斜杠和双引号需要 JSON 转义。"
        + "命令里管道长、引号多时，把整段 PowerShell 写成 .ps1 文件（放临时脚本目录），"
        + "再用 `powershell -NoProfile -ExecutionPolicy Bypass -File <脚本路径>` 执行，最稳。";

    /// <summary>
    /// 整项目类型检查（<c>npx vue-tsc</c> / <c>tsc --noEmit</c>）在**既有 .vue 文件**上
    /// 报出的解析错误，几乎都是历史遗留噪声。实测会话里模型对着
    /// <c>src/views/HR/GoWhere/_Components/*.vue</c>（本次任务根本没碰过的目录）的
    /// TS1003/TS1005/TS1136 折腾了一整步 21 秒，才用 grep 翻出项目真正的构建脚本。
    /// </summary>
    internal const string ProjectTypeCheckAdvice =
        "这是整项目类型检查（vue-tsc / tsc --noEmit）的输出，既有工程里常有大量历史遗留报错。"
        + "先看报错文件是不是你这次改过的：不是你改的目录就当作无关噪声，不要为了修它们去翻文件或扩大检查范围；"
        + "只有你实际改过的文件才需要处理。前端验证请用项目自己的脚本"
        + "（先看 package.json 的 scripts，通常是 `npm run build:prod` 或 `npm run build` = `vite build`），"
        + "不要直接跑 `npx vue-tsc` 做全量检查。";

    /// <summary>TS 语法/解析类错误码（整项目检查噪声的典型形态）。</summary>
    private static readonly string[] TsParseErrorMarkers =
    [
        "error TS1003", "error TS1005", "error TS1109", "error TS1128", "error TS1136",
    ];

    /// <summary>
    /// 判断结果是否为「整项目类型检查的 .vue 噪声」。
    /// 必须**同时**满足「.vue 文件的报错位置」与「TS 解析类错误码」两个条件——
    /// 单看其中任何一个都太宽（普通 tsc 输出、恰好含 TS 字样的日志都会被误判）。
    /// 纯函数，供 E2E 直接断言。
    /// </summary>
    internal static bool IsProjectTypeCheckNoise(string? result)
    {
        if (string.IsNullOrEmpty(result)) return false;
        if (!result.Contains(".vue(", StringComparison.OrdinalIgnoreCase)) return false;

        foreach (var marker in TsParseErrorMarkers)
            if (result.Contains(marker, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// npm 的引擎不匹配（<c>npm warn EBADENGINE</c>）：解析出包名 / 要求版本 / 本机版本。
    ///
    /// 原始形态（npm 10.x，实测输出）：
    /// <code>
    /// npm warn EBADENGINE Unsupported engine {
    /// npm warn EBADENGINE   package: 'rea-agents@6.9.0',
    /// npm warn EBADENGINE   required: { node: '^22.23.4 || ^24.22.1 || >=26.12.1' },
    /// npm warn EBADENGINE   current: { node: 'v22.18.0', npm: '10.9.3' }
    /// npm warn EBADENGINE }
    /// </code>
    /// 兼容 yarn 的 <c>error package@version: The engine "node" is incompatible with this module.
    /// Expected version "&gt;=18". Got "16.0.0"</c>。
    ///
    /// 纯函数，供 E2E 直接断言；识别不到返回 null。
    /// </summary>
    internal static EngineMismatch? FindEngineMismatch(string? result)
    {
        if (string.IsNullOrEmpty(result)) return null;
        if (!result.Contains("EBADENGINE", StringComparison.OrdinalIgnoreCase)
            && !result.Contains("is incompatible with this module", StringComparison.OrdinalIgnoreCase)
            && !result.Contains("Unsupported engine", StringComparison.OrdinalIgnoreCase))
            return null;

        var package = Match(result, @"package:\s*'([^'\r\n]+)'")
            ?? Match(result, @"(?m)^\S*\s*(?:error\s+)?([\w@/.-]+@[\w.-]+):\s*The engine");
        var required = Match(result, @"required:\s*\{\s*node:\s*'([^'\r\n]+)'")
            ?? Match(result, @"Expected version\s*""([^""\r\n]+)""");
        var current = Match(result, @"current:\s*\{\s*node:\s*'([^'\r\n]+)'")
            ?? Match(result, @"Got\s*""([^""\r\n]+)""");

        return new EngineMismatch(package, required, current);
    }

    /// <summary>引擎不匹配的三元组（任一项可能为 null：输出被截断时常见）。</summary>
    internal sealed record EngineMismatch(string? Package, string? Required, string? Current);

    /// <summary>
    /// 引擎不匹配的可操作建议。**核心是那个反直觉的推论**：不论装没装成，这个包在这台机器上
    /// 都跑不起来，所以「去找它装在哪」是白费力气，应改选「升级运行时」或「换版本/替代方案」。
    ///
    /// **不要说「根本没装成」**：这句断言曾经写进建议里，实测会话 20261116-122802 被事实推翻——
    /// 用户的 npx 缓存里躺着两份 <c>rea-agents</c>（6.8.0 / 6.9.0），他也确实跑过
    /// <c>npx rea-agents@latest setup --client claude_code</c>。真实情况是「装了，但每次启动都被
    /// 同一道版本检查挡住」，模型只能自己在正文里更正。结论不依赖装没装成，所以也别断言它：
    /// 说的是**能不能用**，不是**在不在**。
    /// </summary>
    internal static string EngineMismatchAdvice(EngineMismatch m)
    {
        var sb = new StringBuilder();
        sb.Append("Node 引擎不匹配");
        if (m.Package is { Length: > 0 }) sb.Append("：").Append(m.Package);
        sb.Append(" 要求 node ").Append(m.Required ?? "（见原文 required）")
          .Append("，本机是 ").Append(m.Current ?? "（见原文 current）").Append("。\n");
        sb.Append("**结论不依赖它装没装**：即使缓存里已经有这个包（npx 的 `_npx` 目录下常见），")
          .Append("每次启动仍会被同一道版本检查挡住，一样跑不起来。所以不要再 `where`、翻全局目录、")
          .Append("更不要递归遍历磁盘去找它——找到也用不了，只会再失败一次。\n");
        sb.Append("三条出路，选一条并告诉用户：① 升级 Node 到满足要求的版本（nvm/fnm/官方安装包）；")
          .Append("② 用满足要求的版本临时跑一次（nvm use / fnm use，或换一个要求更低的包版本）；")
          .Append("③ 换等价的本机手段完成同一件事。");
        return sb.ToString();
    }

    /// <summary>
    /// 命令所在的路径在别处（<c>'xxx' 不是内部或外部命令</c> 且提示了候选）之外的通用取组辅助。
    /// 取不到返回 null；**不抛异常**（正则是静态字面量，但仍按防御式写）。
    /// </summary>
    private static string? Match(string text, string pattern)
    {
        var m = Regex.Match(text, pattern, RegexOptions.IgnoreCase);
        return m.Success && m.Groups[1].Value.Trim() is { Length: > 0 } v ? v : null;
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

        // 包管理器自带的启动器（pip / pytest / ruff / tsc…）不在 PATH，**不代表这个包没装**：
        // Python 官方安装器默认不勾选「Add to PATH」、pip 常常只在 `<Python>\Scripts\` 里；
        // Node 的全局 CLI 则在 npm 全局目录。正确做法是用解释器/包管理器把自己叫起来，
        // 而不是去找这个 exe、更不是换成 read_file。
        // 实测会话 20261204-151645 第 2 步：`py -3 -V && pip -V` 报「'pip' 不是内部或外部命令」，
        // 旧兜底回的是「用等价的专用工具（读文件 read_file、检索 grep、列目录 list_files）」——
        // 与 pip 毫无关系；模型两步后自己想到 `py -3 -m pip` 才接上。
        if (NameModule(bare) is { } pythonModule)
            return $"`{bare}` 不在 PATH 不代表没装：Windows 官方安装器默认不加 Scripts 目录，"
                 + $"它通常躺在 Python 的 Scripts 子目录里。用解释器模块方式调用：`py -3 -m {pythonModule} …`"
                 + "（先 `py -3 --version` 确认解释器可用）。不要 `where` 全盘找这个 exe，也不要原样重试。";

        if (NodeCliLaunchers.Contains(bare) || bare.StartsWith("create-", StringComparison.OrdinalIgnoreCase))
            return $"`{bare}` 不在 PATH 不代表没装：它多半是项目依赖或 npm 全局包提供的命令行入口。"
                 + $"用包管理器直接跑一次：`npx {bare} …`（本项目已装这个包时会用本地版本）。"
                 + "不要 `where` 找这个 exe，也不要原样重试。";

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

        return $"`{bare}` 在本机不存在：先用 `where {bare}` 确认；确认没装就直接告诉用户缺这个命令"
             + "（或在项目依赖里找它：`.\\node_modules\\.bin\\`、`py -3 -m pip show <包名>`），"
             + "换一个国产/系统自带的等价命令来完成同一件事，不要原样重试，也不要为此写脚本去模拟它。";
    }

    /// <summary>
    /// Python 包提供的控制台入口（装进 Scripts/ 目录，不一定在 PATH）。
    /// 命中时给「解释器 -m 模块」的调用方式，而不是「本机不存在」。
    /// 只收录「模块名 = 命令名（或去掉 / 换成 _）」的常见工具；模块名不同的（pylint→pylint、
    /// black→black 是特例）用 <see cref="PythonModuleOverrides"/> 单独给。
    /// </summary>
    private static readonly HashSet<string> PythonModuleLaunchers = new(StringComparer.OrdinalIgnoreCase)
    {
        // 刻意不收 `py.test`：BaseCommandName 会把 `.test` 当扩展名剥掉、只剩 `py`，
        // 落进 python 分支给出错误结论；它只是 pytest 的旧别名，不值得为它改通用剥扩展逻辑。
        "pip", "pip3", "pytest", "ruff", "black", "mypy", "flake8",
        "pyflakes", "pycodestyle", "pydocstyle", "isort", "autopep8", "yapf",
        "virtualenv", "twine", "mkdocs", "sphinx-build", "jupyter", "ipython",
        "uvicorn", "gunicorn", "httpie", "yt-dlp", "youtube-dl",
        "paddleocr", "rapidocr_onnxruntime", "pyinstaller", "coverage", "tox", "nox",
    };

    /// <summary>命令名 → 模块名不一致的特例（其余命令名把 <c>-</c>/<c>.</c> 换成 <c>_</c> 就是模块名）。</summary>
    private static readonly Dictionary<string, string> PythonModuleOverrides = new(StringComparer.OrdinalIgnoreCase)
    {
        ["pip3"] = "pip",
        ["httpie"] = "httpie",
        ["sphinx-build"] = "sphinx",
    };

    /// <summary>Node 包提供的命令行入口（npm 全局目录 / 项目 node_modules/.bin）。</summary>
    private static readonly HashSet<string> NodeCliLaunchers = new(StringComparer.OrdinalIgnoreCase)
    {
        "tsc", "tsx", "eslint", "prettier", "webpack", "vite", "rollup", "esbuild",
        "nodemon", "pm2", "serve", "http-server", "jest", "vitest", "mocha",
        "playwright", "cypress", "puppeteer", "next", "nuxt", "ng", "vue-cli-service",
        "create-react-app", "create-vite", "typescript", "ngc", "biome",
    };

    /// <summary>取包启动器对应的 Python 模块名；不是 Python 入口时返回 null（不是所有点号名都是模块）。</summary>
    private static string? NameModule(string bare)
    {
        if (PythonModuleOverrides.TryGetValue(bare, out var module))
            return module;
        return PythonModuleLaunchers.Contains(bare) ? bare.Replace('-', '_').Replace('.', '_') : null;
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
