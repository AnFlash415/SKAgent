using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Channels;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 底部常驻输入栏（类 Claude Code）：
///   - 交互终端启动时进入全屏备用屏（alternate screen）：没有原生回滚、滚动条隐藏，
///     鼠标滚轮不会把视口滚离底部，输入栏始终钉在**屏幕最下面**（类 Claude Code 全屏渲染）；
///   - 用 ANSI 滚动区域（DECSTBM）把 Agent 输出限制在栏体上方，栏体（上下边框 + “│ &gt; 输入”）钉在屏幕底部不动；
///   - 拦截全部 Agent 输出（Console.SetOut → <see cref="BarTextWriter"/>），保证输出进入滚动区域而非覆盖栏体；
///   - 唯一输入线程（ReadLoopAsync）读取按键：普通输入回车排队（Channel）、
///     括号粘贴（bracketed paste）把内容整体放入输入缓冲（回车转为换行，不触发发送）、
///     文件确认等选项交互（AskChoice）由该线程路由到模态；
///   - 输入内容可含换行（粘贴或 Shift/Alt+Enter），栏体自动按行数展开；
///   - 渲染只用 ANSI（单帧写出，坐标一律用屏幕 1 基行），真实系统光标放到输入插入符处；
///   - 管道/CI（stdin 或 stdout 被重定向）自动退化为普通模式：不启用栏体，逐行读取不挂起。
/// </summary>
internal static class TerminalUi
{
    private static readonly object _lock = new();
    private static bool _active;

    // 全屏备用屏（alternate screen）：交互终端启动时进入，退出时恢复。
    // 普通屏缓冲区有原生回滚，鼠标可以一直往上滚、视口漂移后按「视口相对行」绘制的栏体会错位
    // （表现为上下边框被拉开、输入框离开底部）；备用屏没有回滚，输入栏才能真正钉在屏幕最下面。
    private static bool _fullscreen;
    private static bool _exitHookRegistered;
    // 鼠标上报（?1000/?1002/?1006）当前是否开启：开启时应用接管滚轮/右键/左键拖选；
    // ?1002（按钮事件跟踪）是拖选的关键——只在按住左键移动时上报，鼠标悬停不会刷事件。
    // /mouse off 可关闭它恢复终端原生拖选复制（滚轮不再翻页，PgUp/PgDn 照常）。
    private static bool _mouseReporting;

    // 应用内回滚：备用屏没有原生回滚，所有经 BarTextWriter 的 Agent 输出同时累积到
    // ScrollbackBuffer；PageUp/PageDown/鼠标滚轮翻阅历史，Esc 回到最新。
    // _scrollTop 是当前视窗首行的绝对行号（-1 = 实时视图）；_scrollHasNew 表示翻阅期间又有新输出。
    private static readonly ScrollbackBuffer _scrollback = new();
    private static int _scrollTop = -1;
    private static bool _scrollHasNew;
    private const int WheelRows = 3;

    // 鼠标拖选复制（全屏模式）：左键按下开始、拖动扩展、松开写入剪贴板。
    // 位置一律记「可视行绝对行号 + 0 基显示列」，视窗滚动/新输出增长都不会让已选内容漂移；
    // 按下时把视窗冻结成固定 _scrollTop（即使内容不足一屏也置 0），保证拖选期间画面稳定。
    private static bool _selecting;        // 左键正按着（拖动中）
    private static bool _hasSelection;     // 有选区（松开后仍高亮显示，便于确认复制了什么）
    private static int _selAnchorRow = -1; // 按下点：绝对可视行号
    private static int _selAnchorCol;      // 按下点：0 基显示列
    private static int _selEndRow = -1;    // 当前终点：绝对可视行号
    private static int _selEndCol;         // 当前终点：0 基显示列
    private static string? _selStatus;     // 松开后的下边框状态（「已复制 N 字符到剪贴板」等）
    private static bool _selFromLive;      // 按下前是否实时视图（单击/取消后要恢复，避免误停在翻页态）

    // 栏体输入插入符的屏幕坐标（1 基，0=未定位）：翻阅历史时只重绘下边框提示/滚动区后，
    // 需要把系统光标放回这里，避免光标停在历史页末或边框上。
    private static int _caretRow;
    private static int _caretCol;

    // 输出拦截器（单实例）：EnterFullscreen 就装上，让启动横幅/续聊记录也能进入回滚缓冲；
    // Init 复用同一实例，不能再包一层（否则每次输出会被转发两遍、缓冲重复）。
    private static BarTextWriter? _writer;

    // 输入缓冲状态机（纯逻辑，无 Console 依赖）：维护输入文本/光标/粘贴缓冲与按键判定。
    // 生产代码与 E2E 测试共用同一实现（见 Core/InputBuffer.cs）。
    private static readonly InputBuffer _buffer = new();

    // vim 输入模式（/vim 开关；纯逻辑，见 Core/VimInputMode.cs）：普通模式先于 InputBuffer 消化按键。
    private static readonly VimInputMode _vim = new();

    // 窗口布局（每次渲染时按当前窗口大小重算，兼容 resize）
    private static int _regionBottom = 1;   // 滚动区域最后一行（1 基）
    private static int _barTop;             // 栏体上边框行（1 基）
    private static int _barBottom;          // 栏体下边框行（1 基）
    private static int _infoRow;            // 信息行（输入框下方、窗口最后一行，1 基）

    // 输入框下方信息行：本轮 token / 步数 / 缓存命中 / 会话累计 + 右对齐操作提示。
    // 纯展示数据（Program 通过 SetInfoBar 更新），只写终端、不进对话历史，零 token 成本。
    // InfoRowCount = 1：信息行紧贴输入框下边框、占窗口最后一行，不额外留空白；
    // InfoSideMargin 给左右留白。
    private const int InfoRowCount = 1;
    private const int MaxInfoRows = 3;
    private const int InfoSideMargin = 2;
    private static InfoBarFormatter.Data? _infoData;
    private static readonly InfoBarFormatter.Data EmptyInfo =
        new(TokenUsage.Zero, TokenUsage.Zero, 0, 0);

    private static TextWriter? _stdout;      // 原始 stdout（BarTextWriter 的转发目标）
    private static Channel<string>? _submit; // 排队通道（Program 主循环消费）

    // 终端窗口标题：进入全屏时记下原标题，退出时恢复；运行期由 Program 按当前任务主题更新。
    // 用 OSC 0 序列直写原始 stdout（绕过 BarTextWriter），标题不会进入回滚缓冲。
    private static string? _originalTitle;
    internal const int TitleMaxWidth = 40; // 显示列数（中文按 2 列）——标题要简短

    // AskChoice 模态：栏模式下由输入线程路由按键（避免双线程读 stdin）
    private static string _choicePrompt = "";
    private static int _choiceHighlight;
    private static IReadOnlyList<string>? _choiceOptions;
    private static bool _choiceMulti;
    private static bool _choiceDiscuss; // 末尾是否附加「沟通讨论」选项
    private static readonly HashSet<int> _choiceSelected = new();
    private static TaskCompletionSource<ChoiceResult>? _choiceTcs;

    // 被拆成多次到达的 ESC 序列（终端/进程卡顿时 ESC[ D 可能分两次 ReadKey 返回）：
    // 未读到最终字节时暂存前缀，由下一个按键续接，避免尾巴上的字母被当文本插入。
    private static readonly StringBuilder _pendingEsc = new();
    private static long _pendingEscAt;
    private const int PendingEscMaxAgeMs = 400;

    // 原始控制台模式（Init 时记录，Shutdown 时恢复）。VT 输入是控制台级状态，不恢复会残留到
    // 后续进程：下一次运行若栏体未启用，旧式 Prompt.AskChoice 就会收到 ESC 序列而不是方向键。
    private static uint _originalOutMode;
    private static uint _originalInMode;
    private static bool _hasOutMode;
    private static bool _hasInMode;

    // 命令建议：输入首字符为 '/' 时弹出的候选命令列表（栏模式下由输入线程路由）
    private static IReadOnlyList<CommandSuggestion>? _suggestions;
    private static int _suggestionHighlight;
    private static int _suggestionTop; // 候选列表首行（1 基，0=未绘制），用于关闭时清空覆盖行

    // 输入历史：↑/↓ 在「命令建议未激活」时回看历史；提交时记录并持久化。
    private static InputHistory? _history;
    private static string? _historyPath;

    // 反向搜索（Ctrl+R）：纯逻辑在 Core/HistorySearch.cs；覆盖行画在栏体上边框正上方。
    private static readonly HistorySearch _search = new();
    private static int _searchTop; // 搜索提示所在行（1 基，0=未绘制）

    // 剪贴板粘贴（Ctrl+V / Alt+V）：Ctrl+V 优先粘文本（没有文本再取截图），Alt+V 只取截图；
    // 截图存到临时目录，路径插进输入框，Enter 时由 ImageInput 读成附件。
    private static string? _clipboardDir;

    // 忙碌标记（一轮任务执行中）：输入照常可编辑、可回车提交（进 Channel 排队）。
    // 执行中提交的消息先以灰色小字排在输入栏内部的顶部（Claude Code 的排队消息样式），
    // 被模型取走（见 MidTurnInput/QueuedDelivered）或本轮结束时才回显到滚动区；
    // 下边框只保留一句「Ctrl+C 中断」。
    private static bool _busy;

    // 排队消息（执行中提交、尚未被取走）：显示在输入栏内部顶部（灰色小字，最多 3 条）。
    // 栏体只按**实际条数**预留行数——空闲或队列为空时不留空白行（否则上下边框之间会空出一大段）。
    // 队列行位于滚动区域之外，Agent 输出滚动不会覆盖；增删时由 ScrollRegionUpLocked/ClearLinesLocked 腾挪。
    private static readonly List<string> _queued = new();

    // 推荐文本幽灵提示（轮末由 Program 调 PrefillInput 设置）：只显示、不写入输入缓冲——
    // 一开始打字就消失，删光输入后重新出现（首字符反显）；Tab/Enter/右方向键接受为真实输入，
    // 接受后只能逐字编辑；Esc 或 Ctrl+U 直接丢弃整段提示。
    private static bool _prefillActive;
    private static string _prefillText = "";

    public static bool IsActive => _active;
    private static bool IsInteractive => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    /// <summary>是否处于全屏备用屏（应用内滚动历史只在全屏下累积）。</summary>
    public static bool IsFullscreenActive
    {
        get { lock (_lock) return _fullscreen; }
    }

    /// <summary>应用内滚动历史的逻辑行数（/copy 展示用）。</summary>
    public static int ScrollbackLineCount
    {
        get { lock (_lock) return _scrollback.TotalLineCount; }
    }

    /// <summary>取最近 <paramref name="maxLines"/> 行滚动历史的纯文本（ANSI 已剥离；&lt;=0 表示全部）。</summary>
    public static string GetScrollbackText(int maxLines = 0)
    {
        lock (_lock) { return _scrollback.GetRecentText(maxLines); }
    }

    /// <summary>鼠标上报是否开启（开启时应用接管滚轮/右键/左键拖选，终端原生拖选被屏蔽）。</summary>
    public static bool IsMouseReporting
    {
        get { lock (_lock) return _mouseReporting; }
    }

    /// <summary>
    /// 开/关终端鼠标上报（?1000/?1002/?1006），返回切换后的状态。开启时左键拖选即复制（应用内），
    /// 滚轮翻历史、右键粘贴（**有选区时右键只取消选区、不粘贴**，防止刚复制的内容被灌进输入框）；
    /// 关闭后终端原生拖选复制恢复，滚轮不再翻阅应用内历史（PgUp/PgDn 仍可翻页）。
    /// 仅全屏模式下有实际效果。
    /// </summary>
    public static bool SetMouseReporting(bool enabled)
    {
        lock (_lock)
        {
            _mouseReporting = enabled;
            if (_fullscreen)
            {
                try
                {
                    var stdout = _stdout ?? Console.Out;
                    stdout.Write(enabled ? MouseEnableSequence : MouseDisableSequence);
                    stdout.Flush();
                }
                catch { }
            }
            return _mouseReporting;
        }
    }

    // ------------------------------------------------------------------
    // 生命周期
    // ------------------------------------------------------------------

    /// <summary>
    /// 进入全屏备用屏（alternate screen）：输入栏固定在屏幕最下面，终端自身的滚动条/回滚被隐藏，
    /// 鼠标滚轮不再能把视口滚离底部。仅交互终端启用；窗口过小或异常时返回 false（按普通模式继续）。
    /// 进程异常退出时由注册的 ProcessExit 兜底恢复原屏，避免终端卡在备用屏里。
    /// </summary>
    public static bool EnterFullscreen()
    {
        lock (_lock)
        {
            if (_fullscreen) return true;
            if (!IsInteractive) return false;
            try
            {
                EnableVtOutput(); // 写 1049 等序列必须先开启 VT 处理
                var h = Console.WindowHeight;
                var w = Console.WindowWidth;
                if (h < 8 || w < 24) return false;
                _stdout ??= Console.Out;
                // 启动横幅、续聊历史都发生在 Init 之前；提前装拦截器，让它们也进入回滚缓冲
                //（此前这些内容没有原生回滚、用户完全看不到）。
                if (_writer is null)
                {
                    _writer = new BarTextWriter(_stdout);
                    Console.SetOut(_writer);
                }
                _scrollback.Clear();
                ClearSelectionLocked();
                _scrollTop = -1;
                _scrollHasNew = false;
                _caretRow = 0;
                _caretCol = 0;
                _stdout.Write(FullscreenEnterSequence);
                _fullscreen = true;
                RegisterExitHook();
                return true;
            }
            catch
            {
                _fullscreen = false;
                return false;
            }
        }
    }

    /// <summary>退出全屏备用屏，恢复进入前的原屏幕内容（幂等；进程退出时也会被兜底调用）。</summary>
    public static void ExitFullscreen()
    {
        lock (_lock)
        {
            if (!_fullscreen)
            {
                RestoreTitle(); // 非全屏（窗口过小等）也可能改过标题，退出时一并还原
                return;
            }
            _fullscreen = false;
            _mouseReporting = false;
            ClearSelectionLocked();
            try
            {
                (_stdout ?? Console.Out).Write(FullscreenExitSequence);
            }
            catch { }
            RestoreTitle();
        }
    }

    // ------------------------------------------------------------------
    // 终端窗口标题
    // ------------------------------------------------------------------

    /// <summary>
    /// 设置终端窗口标题（OSC 0）。非交互/重定向时跳过；空标题回落到 SKAgent。
    /// 直写原始 stdout，不经过 BarTextWriter——标题不属于对话内容，不能进回滚缓冲。
    /// </summary>
    public static void SetTitle(string? title)
    {
        if (!IsInteractive) return;
        var text = NormalizeTitle(title);
        lock (_lock)
        {
            try
            {
                if (_originalTitle is null)
                {
                    // Console.Title 只在 Windows 上有实现；其它平台不记录原标题（退出时用空标题恢复）。
                    if (OperatingSystem.IsWindows())
                    {
                        try { _originalTitle = Console.Title; } catch { _originalTitle = ""; }
                    }
                    else
                    {
                        _originalTitle = "";
                    }
                }
                var writer = _stdout ?? Console.Out;
                writer.Write("\x1b]0;" + text + "\x07");
                writer.Flush();
            }
            catch { }
        }
    }

    /// <summary>恢复进入全屏前的终端标题（幂等；没有记录过就什么也不做）。</summary>
    private static void RestoreTitle()
    {
        if (_originalTitle is null) return;
        var title = _originalTitle;
        _originalTitle = null;
        try
        {
            var writer = _stdout ?? Console.Out;
            if (!string.IsNullOrEmpty(title)) writer.Write("\x1b]0;" + title + "\x07");
            else writer.Write("\x1b]0;\x07");
            writer.Flush();
        }
        catch { }
    }

    /// <summary>
    /// 标题规范化（纯函数，供 E2E）：折叠空白、剥掉控制字符（防 OSC 注入）、按显示宽度截断。
    /// 空白判断在控制字符过滤之前——换行先变空格，否则前后单词会粘连。
    /// </summary>
    internal static string NormalizeTitle(string? title, int maxWidth = TitleMaxWidth)
    {
        if (string.IsNullOrWhiteSpace(title)) return "SKAgent";
        var sb = new StringBuilder(title.Length);
        var lastSpace = false;
        foreach (var ch in title)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastSpace && sb.Length > 0) sb.Append(' ');
                lastSpace = true;
                continue;
            }
            if (char.IsControl(ch)) continue; // ESC / BEL / C0 / C1 一律丢弃
            sb.Append(ch);
            lastSpace = false;
        }
        var text = sb.ToString().TrimEnd();
        if (text.Length == 0) return "SKAgent";

        if (maxWidth <= 0) maxWidth = TitleMaxWidth;
        var total = 0;
        foreach (var ch in text) total += IsWide(ch) ? 2 : 1;
        if (total <= maxWidth) return text;

        var width = 0;
        var cut = 0;
        for (; cut < text.Length; cut++)
        {
            var w = IsWide(text[cut]) ? 2 : 1;
            if (width + w > maxWidth - 1) break; // 预留 1 列给省略号
            width += w;
        }
        return text[..cut].TrimEnd() + "…";
    }

    // 进入/退出备用屏的 ANSI 序列（纯常量，供 E2E 锁定行为）：
    //  - ?1049h / ?1049l：进入/退出备用屏（无原生回滚，终端滚动条隐藏）；
    //  - ?1007l / ?1007h：备用屏里关闭/恢复「滚轮转方向键」，避免滚轮变成输入框的上下键；
    //    滚轮改由应用内回滚处理（SGR 鼠标上报，见 MouseEnableSequence）；
    //  - ?1000h / ?1002h / ?1006h：按键上报 + **按钮事件跟踪（拖选的关键，按住左键移动才上报）**
    //    + SGR 扩展坐标；退出时三者一并关闭（进程异常退出也由本序列兜底）；
    //  - H + 2J：进入后清屏、光标归位；0;0r：清掉可能残留的滚动区域。
    internal const string FullscreenEnterSequence = "\x1b[?1049h\x1b[0;0r\x1b[?1007l\x1b[H\x1b[2J";
    internal const string FullscreenExitSequence = "\x1b[?2004l\x1b[?1002l\x1b[?1000l\x1b[?1006l\x1b[0;0r\x1b[?1007h\x1b[?1049l";
    internal const string MouseEnableSequence = "\x1b[?1000h\x1b[?1002h\x1b[?1006h";
    internal const string MouseDisableSequence = "\x1b[?1002l\x1b[?1000l\x1b[?1006l";
    // DECAWM（自动换行）开关：画满最后一行的边框时临时关闭。中文终端常把 · / … 等
    // East-Asian Ambiguous 字符按双列渲染，DisplayWidth 只按 1 列算 → 多出的字符在末列
    // 折行会把整屏向上顶一行，滚轮连续滚动就会留下多份「PgUp/PgDn」提示。
    internal const string WrapOff = "\x1b[?7l";
    internal const string WrapOn = "\x1b[?7h";

    /// <summary>注册进程退出兜底：异常路径没走到 Shutdown 时也要离开备用屏，否则终端会卡在全屏里。</summary>
    private static void RegisterExitHook()
    {
        if (_exitHookRegistered) return;
        _exitHookRegistered = true;
        try { AppDomain.CurrentDomain.ProcessExit += (_, _) => ExitFullscreen(); } catch { }
    }

    /// <summary>
    /// 启用底部输入栏（仅交互终端）。失败（小窗口/不可用）返回 false 并退化为普通模式。
    /// 进入过全屏备用屏时，初始化失败会退出备用屏，保证退化模式仍在普通屏幕上工作。
    /// historyPath 非空时加载/保存输入历史（↑/↓ 回看），文件不存在按空历史处理。
    /// clipboardDir 非空时启用剪贴板截图粘贴（截图存到该目录，默认临时脚本目录）；
    /// Ctrl+V 的文本粘贴不依赖该目录，始终可用。
    /// </summary>
    public static bool Init(Channel<string> submit, string? historyPath = null, string? clipboardDir = null)
    {
        lock (_lock)
        {
            _submit = submit;
            _historyPath = historyPath;
            _clipboardDir = clipboardDir;
            _history = InputHistory.Load(historyPath);
            if (!IsInteractive)
            {
                _active = false;
                return false;
            }
            try
            {
                // 输出 VT 始终启用（ANSI 渲染依赖它）；输入 VT 只在栏体真正启用后才开——
                // 栏体不可用时退回旧式 Prompt.AskChoice，方向键应由 ReadKey 原生返回；
                // 若此时仍开 VT 输入，按键会变成 ESC 序列而旧解析器不完整（表现为「上下键失效」）。
                EnableVtOutput();
                var h = Console.WindowHeight;
                var w = Console.WindowWidth;
                if (h < 8 || w < 24)
                {
                    ExitFullscreen(); // 窗口太小：退回普通屏，别把用户留在没有回滚的备用屏里
                    _active = false;
                    return false;
                }
                EnableVtInput();
                // EnterFullscreen 已装好拦截器（让启动横幅也进回滚缓冲）；这里只复用同一实例，
                // 绝不能再包一层——否则每次输出会被转发两遍，回滚缓冲里内容重复。
                _stdout ??= Console.Out;
                if (_writer is null) _writer = new BarTextWriter(_stdout);
                Console.SetOut(_writer);
                // 开启括号粘贴：粘贴内容以 ESC[200~ ... ESC[201~ 包裹，便于识别成多行输入
                try { _stdout.Write("\x1b[?2004h"); } catch { }
                // 全屏备用屏里开启鼠标按键 + SGR 上报：滚轮事件送进输入线程（应用内回滚），
                // 而不是被终端翻译成上下键（FullscreenEnterSequence 里已关闭 ?1007）。
                if (_fullscreen)
                {
                    try
                    {
                        _stdout.Write(MouseEnableSequence);
                        _mouseReporting = true;
                    }
                    catch { }
                }
                // 不隐藏系统光标：栏体把真实光标放到输入插入符处（见 RenderBarLocked 末尾），
                // 用户能看到正常的块光标随输入移动；自绘反显块光标易错位且不闪烁，弃用。
                _active = true;
                RenderBarLocked();
                return true;
            }
            catch
            {
                ExitFullscreen();
                _active = false;
                return false;
            }
        }
    }

    /// <summary>
    /// 设置/切换 vim 输入模式（<c>/vim</c>）。<paramref name="enable"/> 为 null 时切换开关；
    /// 返回生效后的开关状态。切换后立即重绘栏体，让 N/I 提示立刻可见。
    /// </summary>
    public static bool SetVimMode(bool? enable)
    {
        lock (_lock)
        {
            var on = enable is { } value ? _vim.SetEnabled(value) : _vim.Toggle();
            if (_active) RenderBarLocked();
            return on;
        }
    }

    /// <summary>当前是否启用 vim 输入模式。</summary>
    public static bool IsVimEnabled
    {
        get { lock (_lock) return _vim.Enabled; }
    }

    /// <summary>当前是否处于 vim 普通模式（未启用 vim 时恒 false）。</summary>
    public static bool IsVimNormalMode
    {
        get { lock (_lock) return _vim.Enabled && _vim.Current == VimInputMode.Mode.Normal; }
    }

    /// <summary>
    /// 设置「一轮任务执行中」标记（Program 在每轮开始/结束时调用）。
    /// 忙碌时提交的输入进入队列并显示在输入栏内部顶部（灰色）；真正被模型取走（QueuedDelivered）
    /// 或本轮结束时（FlushQueuedLocked）才回显到对话流。下边框只显示「Ctrl+C 中断」。
    /// Agent 工具循环会在下一步模型调用前把普通消息注入当前轮（斜杠命令与 ! Shell 除外）。
    /// </summary>
    public static void SetBusy(bool busy)
    {
        lock (_lock)
        {
            if (!_active || _busy == busy) return;
            _busy = busy;
            if (!busy) FlushQueuedLocked();
            RenderBarLocked();
        }
    }

    /// <summary>
    /// 更新输入框下方信息行（本轮 token / 步数 / 缓存命中 / 会话累计）。
    /// 数据相同则跳过重绘（事件密集时避免闪烁）；未启用栏体时只记数据。
    /// </summary>
    public static void SetInfoBar(InfoBarFormatter.Data? data)
    {
        lock (_lock)
        {
            if (Equals(_infoData, data)) return;
            _infoData = data;
            if (_active) RenderInfoRowLocked();
        }
    }

    /// <summary>
    /// 一条排队消息已被模型取走（执行中注入当前轮）：从输入栏内部顶部移除并回显到对话流——
    /// 出现位置就是模型看到它的时机（Claude Code 同款）。非栏模式或未找到时安全忽略。
    /// </summary>
    public static void QueuedDelivered(string? text)
    {
        lock (_lock)
        {
            if (!_active || string.IsNullOrWhiteSpace(text)) return;
            var idx = _queued.FindIndex(q => string.Equals(q, text.Trim(), StringComparison.Ordinal));
            if (idx < 0) return;
            _queued.RemoveAt(idx);
            Console.Write("\n" + FormatEcho(text));
            RenderBarLocked();
        }
    }

    /// <summary>一条排队消息被丢弃（例如被 userPromptSubmit 钩子阻断）：从排队区移除、不回显。</summary>
    public static void QueuedDropped(string? text)
    {
        lock (_lock)
        {
            if (!_active || string.IsNullOrWhiteSpace(text)) return;
            var idx = _queued.FindIndex(q => string.Equals(q, text.Trim(), StringComparison.Ordinal));
            if (idx < 0) return;
            _queued.RemoveAt(idx);
            RenderBarLocked();
        }
    }

    /// <summary>本轮结束：仍留在队列里的消息（斜杠命令 / ! Shell / 竞态）在此时补回显，随后交给主循环处理。</summary>
    private static void FlushQueuedLocked()
    {
        foreach (var text in _queued)
            Console.Write("\n" + FormatEcho(text));
        _queued.Clear();
    }

    /// <summary>
    /// 设置轮末推荐文本（Claude Code 的「下一步建议」幽灵提示）。只记成显示层文本，
    /// **不写入输入缓冲**：用户一开始打字它就消失，删光输入后重新出现；
    /// Tab/Enter/右方向键接受为真实输入（之后就是普通文本，只能逐字编辑）。
    /// 仅在栏体启用、输入框为空时生效，返回是否设置成功。
    /// </summary>
    public static bool PrefillInput(string? text)
    {
        var normalized = NormalizePrefillText(text);
        if (normalized.Length == 0) return false;
        lock (_lock)
        {
            if (!_active || _buffer.Input.Length > 0) return false;
            _prefillActive = true;
            _prefillText = normalized;
            _vim.EnterInsert();
            RenderInputWithSuggestions();
            return true;
        }
    }

    /// <summary>归一化推荐文本（纯函数，供 E2E）：换行统一为 \n、去掉尾部空白；空白返回空串。</summary>
    internal static string NormalizePrefillText(string? text)
        => string.IsNullOrWhiteSpace(text) ? "" : InputBuffer.NormalizePaste(text!).TrimEnd();

    /// <summary>
    /// 是否显示推荐文本幽灵提示（纯函数，供 E2E）：处于推荐态、输入框为空、且文本非空。
    /// 用户开始打字（输入非空）时自动隐藏，删光后重新显示——Claude Code 同款行为。
    /// </summary>
    internal static bool ShouldShowPrefill(bool prefillActive, string? input, string? prefillText)
        => prefillActive && string.IsNullOrEmpty(input) && !string.IsNullOrEmpty(prefillText);

    /// <summary>
    /// 把推荐文本渲染为幽灵提示 ANSI 串（纯函数，供 E2E）：首字符反显（模拟选中状态），
    /// 其余灰色，按显示宽度截断；调用方负责补背景与右下竖线。
    /// </summary>
    internal static string FormatPrefillGhost(string? text, int maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 0) return "";
        var shown = TruncateToWidth(text!, maxWidth);
        if (shown.Length == 0) return "";
        var firstLen = char.IsHighSurrogate(shown[0]) && shown.Length > 1 ? 2 : 1;
        var rest = shown.Length > firstLen ? shown[firstLen..] : "";
        return $"\x1b[7m{shown[..firstLen]}\x1b[27m\x1b[90m{rest}\x1b[0m";
    }

    /// <summary>
    /// 把推荐文本接受为真实输入（Tab / Enter / 右方向键）：退出推荐态并写入输入缓冲，
    /// 之后它就是普通文本，只能逐字编辑。调用方须持有 <see cref="_lock"/>。
    /// </summary>
    private static bool AcceptPrefillLocked()
    {
        if (!_prefillActive) return false;
        var text = _prefillText;
        _prefillActive = false;
        _prefillText = "";
        if (text.Length > 0)
            _buffer.ReplaceInput(text);
        _vim.EnterInsert();
        return true;
    }

    /// <summary>退出：关闭括号粘贴、恢复滚动区域、清空栏体、退出全屏备用屏、还原 stdout 与颜色。</summary>
    public static void Shutdown()
    {
        lock (_lock)
        {
            if (!_active)
            {
                ExitFullscreen();
                if (_stdout is not null && !ReferenceEquals(Console.Out, _stdout))
                {
                    try { Console.SetOut(_stdout); } catch { }
                }
                RestoreConsoleModes();
                return;
            }
            try
            {
                var w = Console.WindowWidth;
                var h = Console.WindowHeight;
                ClearSuggestionOverlay(); // 清掉可能残留的命令候选覆盖行
                ClearSearchOverlayLocked(); // 反向搜索提示行
                _queued.Clear();
                var clearTo = Math.Min(h, Math.Max(_barBottom + InfoRowCount, _infoRow));
                for (var r = _barTop; r <= clearTo; r++)
                {
                    Console.SetCursorPosition(0, RowToBuffer(r));
                    _stdout?.Write(new string(' ', Math.Max(0, w - 1)));
                }
                _infoRow = 0;
                try { _stdout?.Write("\x1b[?2004l"); } catch { } // 关闭括号粘贴
                try { _stdout?.Write(MouseDisableSequence); } catch { } // 关闭鼠标上报（滚轮恢复终端默认）
                _mouseReporting = false;
                ClearSelectionLocked();
                _scrollTop = -1;
                _scrollHasNew = false;
                Console.Write("\x1b[0;0r"); // 恢复全窗口滚动
                // 还在备用屏时不要移动光标：退出备用屏后原屏光标位置由终端恢复，移动它会把 shell 提示顶乱。
                if (!_fullscreen)
                    Console.SetCursorPosition(0, RowToBuffer(Math.Max(1, _regionBottom)));
                Console.ResetColor();
            }
            catch { }
            ExitFullscreen(); // 回到进入前的原屏幕（普通屏）
            try { Console.SetOut(_stdout!); } catch { }
            _active = false;
            RestoreConsoleModes();
        }
    }

    /// <summary>记录并启用输出句柄的 VT 处理（使 ESC[ 序列生效）。</summary>
    private static void EnableVtOutput()
    {
        if (!OperatingSystem.IsWindows()) return;
        var hOut = GetStdHandle(-11);
        uint mode = 0;
        if (GetConsoleMode(hOut, ref mode))
        {
            if (!_hasOutMode) { _originalOutMode = mode; _hasOutMode = true; }
            SetConsoleMode(hOut, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
        }
    }

    /// <summary>
    /// 记录并启用输入句柄的 VT 输入（使括号粘贴 ESC[200~…ESC[201~ 与方向键序列能送入输入流）。
    /// 缺少这一步时 conhost 会把粘贴包装剥掉、“\r” 以普通回车键送达 → 多行粘贴直接触发发送。
    /// </summary>
    private static void EnableVtInput()
    {
        if (!OperatingSystem.IsWindows()) return;
        var hIn = GetStdHandle(-10);
        uint mode = 0;
        if (GetConsoleMode(hIn, ref mode))
        {
            if (!_hasInMode) { _originalInMode = mode; _hasInMode = true; }
            SetConsoleMode(hIn, mode | ENABLE_VIRTUAL_TERMINAL_INPUT);
        }
    }

    /// <summary>恢复 Init 前的控制台模式（VT 输入是控制台级状态，不恢复会残留到后续进程）。</summary>
    private static void RestoreConsoleModes()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (_hasInMode)
        {
            var hIn = GetStdHandle(-10);
            if (hIn != IntPtr.Zero) SetConsoleMode(hIn, _originalInMode);
            _hasInMode = false;
        }
        if (_hasOutMode)
        {
            var hOut = GetStdHandle(-11);
            if (hOut != IntPtr.Zero) SetConsoleMode(hOut, _originalOutMode);
            _hasOutMode = false;
        }
    }

    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004u;
    private const uint ENABLE_VIRTUAL_TERMINAL_INPUT = 0x0200u;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, ref uint lpMode);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    // ------------------------------------------------------------------
    // 渲染
    // ------------------------------------------------------------------

    /// <summary>重绘栏体（公开入口，供主循环在每轮结束后调用）。</summary>
    public static void RenderBar()
    {
        lock (_lock)
        {
            if (!_active) return;
            RenderBarLocked();
        }
    }

    /// <summary>
    /// 提交回显文本（纯函数，供 E2E 断言）：把用户提交的内容排成「  &gt; 第一行 / 续行缩进四格」，
    /// 让滚动区能看出这句话是用户刚发的——此前提交后原文只进模型上下文，终端上完全看不到，
    /// 用户会怀疑「是不是没发出去」。多行输入逐行保留。
    /// </summary>
    internal static string FormatEcho(string text)
    {
        var normalized = (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n").TrimEnd('\n');
        var sb = new StringBuilder();
        var first = true;
        foreach (var line in normalized.Split('\n'))
        {
            sb.Append(first ? "  > " : "    ").Append(line).Append('\n');
            first = false;
        }
        return sb.ToString();
    }

    /// <summary>
    /// 提交处理（调用方须持有 _lock）：空闲时立即回显到滚动区；执行中提交则先进入排队区，
    /// 由 <see cref="QueuedDelivered"/> 或本轮结束时再回显（Claude Code 的排队消息语义）。
    /// </summary>
    private static void EchoSubmittedLocked(string text)
    {
        if (!_active || string.IsNullOrWhiteSpace(text)) return;
        if (_busy)
        {
            _queued.Add(text.Trim());
            return;
        }
        Console.Write("\n" + FormatEcho(text));
    }

    /// <summary>
    /// 排队区文本（纯函数，供 E2E）：最多取最近 3 条，每条一行「  &gt; 内容」，
    /// 换行压平、按显示宽度裁剪；无消息返回空串。
    /// </summary>
    internal static string FormatQueueOverlay(IReadOnlyList<string> messages, int maxWidth)
    {
        if (messages.Count == 0 || maxWidth <= 0) return "";
        var shown = Math.Min(messages.Count, 3);
        var lines = new List<string>(shown);
        for (var i = messages.Count - shown; i < messages.Count; i++)
        {
            var flat = (messages[i] ?? "").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Trim();
            lines.Add(TruncateToWidth("  > " + flat, maxWidth));
        }
        return string.Join("\n", lines);
    }

    /// <summary>清空输入框并退出「推荐文本」状态（Ctrl+U / 预填后按 Esc）。调用方须持有 _lock。</summary>
    private static void ClearInputLocked()
    {
        _buffer.Clear();
        _prefillActive = false;
        _prefillText = "";
    }

    private static void RenderBarLocked()
    {
        try
        {
            var h = Console.WindowHeight;
            var w = Console.WindowWidth;
            if (h < 8 || w < 24) return;

            // 不要移动视口（早先的实现会把 WindowTop 设为 BufferHeight-WindowHeight）。
            // 本程序全部用 ANSI CUP 按「视口相对行号」定位（已实测：CUP(1,1) 落点 = WindowTop），
            // 栏体天然画在当前可见窗口的最底部；而经典 conhost 的缓冲默认有 9001 行，绝大多数是空白，
            // 强行钉底会把视口推进空白区：ConPTY/Windows Terminal 下不会像 conhost 那样在下次写入时
            // 自动滚回光标所在行，屏幕直接变成空白（表现为「输入框消失、整屏全黑」，回车重绘后才恢复）。

            // 输入缓冲按行拆开；栏体高度随行数展开（上限留出窗口余量 + 信息行）
            var lines = _buffer.Input.Split('\n');
            var contentRows = Math.Min(lines.Length, Math.Max(1, h - 3 - InfoRowCount));
            var startLine = lines.Length - contentRows; // 显示靠后的行（光标通常在末尾）

            // 排队消息显示在栏体内部顶部（灰色，最多 3 行）。只按**实际排队条数**预留行数：
            // 固定预留 3 行会在没有排队消息时把上下边框之间空出一大段（用户反馈的「框很高」）。
            // 队列行位于滚动区域之外；增删导致布局变化时，ScrollRegionUpLocked/ClearLinesLocked 负责腾挪。
            var (regionBottom, _, queueRows, barTop, barBottom) =
                ComputeLayoutWithQueue(h, contentRows, _busy ? _queued.Count : 0, InfoRowCount);
            if (regionBottom < 1) return;

            // 排队区从滚动区域底部借行：布局收缩前先把旧滚动区域的内容上滚，避免最底部几行输出被盖住。
            // 窗口变矮时旧栏体行号已超出新窗口（oldBarTop > h），此时不能按旧坐标滚动/清理，直接按新布局重画。
            // 翻阅历史时不能滚动区域：那会把正在看的历史页整页推走（由下面的重绘按新尺寸接管）。
            var shrink = _regionBottom - regionBottom;
            var oldBarTop = _barTop;
            var oldRegionBottom = _regionBottom;
            var oldLayoutValid = oldBarTop > 0 && oldBarTop <= h;
            if (shrink > 0 && oldLayoutValid && _scrollTop < 0) ScrollRegionUpLocked(_regionBottom, shrink);

            _regionBottom = regionBottom;
            _barTop = barTop;
            _barBottom = barBottom;
            _infoRow = ComputeInfoRow(h, InfoRowCount);
            SetScrollRegion(1, _regionBottom);

            // 栏体高度变化时，旧栏体让出的行重新回到滚动区，先抹掉残留的边框/排队文字。
            if (oldLayoutValid && barTop > oldBarTop)
                ClearLinesLocked(oldBarTop, barTop - oldBarTop, w);

            // 一次拼 ANSI 帧：同一帧内完成所有定位+着色+写出，避免逐行 SetCursorPosition/切换颜色
            // 造成的删除键/输入闪烁。
            // 坐标系统一用「屏幕 1 基行」（与 DECSTBM 滚动区域一致，ANSI CUP 也是屏幕相对）。
            // 旧 bug：CUP 行号却用 RowToBuffer(屏幕行)+1（缓冲绝对）→ 把 WindowTop 偏移叠了两遍，
            // 滚动后栏体画错行、与输出重叠。改后不再叠加缓冲偏移。
            // 关自动换行：边框是逐字符写满整行的，一旦某字符被终端按双列渲染（如 GBK 下 U+00B7），
            // 在最后一行折行会触发整屏滚动 —— 表现为每滚一次轮就多留一行「PgUp/PgDn」提示。
            var sb = new StringBuilder(WrapOff);
            // 方角边框、左侧不画竖线；输入为空时首行显示灰字占位提示，不进入输入缓冲。
            var topBorder = "┌" + new string('─', Math.Max(0, w - 2)) + "┐";
            // 下边框只画纯边框：操作提示统一放到下方信息行右侧（见 BuildInfoLineLocked），
            // 这样提示不会随输入框行数变化而跳动，窄窗口下也优先保留。
            var bottomBorder = BuildBottomBorder(w, null);
            const string placeholder = "输入消息…（/ 命令 · @ 文件 · Shift+Enter 换行）";

            // 上边框（滚动区域已由 SetScrollRegion 设置）
            sb.Append($"\x1b[{barTop};1H\x1b[90m{topBorder}\x1b[0m");

            // 排队消息行（栏体内顶部，灰色小字；贴输入行底部对齐，空位补白）
            var queueText = _busy && _queued.Count > 0 && _suggestions is null && !_search.Active
                ? FormatQueueOverlay(_queued, Math.Max(0, w - 2))
                : "";
            var queueLines = queueText.Length > 0 ? queueText.Split('\n') : Array.Empty<string>();
            for (var i = 0; i < queueRows; i++)
            {
                var idx = queueLines.Length - queueRows + i; // 底部对齐
                var rowText = idx >= 0 && idx < queueLines.Length ? queueLines[idx] : "";
                var padded = rowText.Length == 0
                    ? new string(' ', Math.Max(0, w - 2))
                    : FitOverlayLine(rowText, Math.Max(0, w - 2));
                sb.Append($"\x1b[{barTop + 1 + i};1H\x1b[90m{padded}\x1b[0m");
                sb.Append($"\x1b[{barTop + 1 + i};{w}H\x1b[90m│\x1b[0m");
            }

            // 内容行（从 barTop+queueRows+1 行开始；旧 bug：row=barTop+i 会画到上边框行）
            var (caretLine, caretCol) = LocateCaret(_buffer.Cursor);
            var caretScreenRow = -1;
            var caretScreenCol = -1;
            // vim 模式在首行前缀里显示当前态（黄色 N / 绿色 I）；续行补齐同宽，保证光标列计算一致。
            var vimMode = _vim.Enabled;
            for (var i = 0; i < contentRows; i++)
            {
                var li = startLine + i;
                var lineText = li < lines.Length ? lines[li] : "";
                var isCaret = li == caretLine;
                string prefix;
                int prefixWidth;
                if (vimMode && i == 0)
                {
                    // 左侧不画竖线：首列留空，其余对齐与原来一致。
                    prefix = _vim.Current == VimInputMode.Mode.Normal
                        ? "\x1b[33m  N\x1b[0m\x1b[36m > \x1b[0m"
                        : "\x1b[32m  I\x1b[0m\x1b[36m > \x1b[0m";
                    prefixWidth = 6;
                }
                else if (vimMode)
                {
                    prefix = "\x1b[36m      \x1b[0m";
                    prefixWidth = 6;
                }
                else
                {
                    prefix = i == 0 ? "\x1b[36m  > \x1b[0m" : "\x1b[36m    \x1b[0m";
                    prefixWidth = 4;
                }
                // 可用显示列：右侧留一列给插入符/竖线。超宽行必须裁剪——整行写入会在窗口底行折行，
                // 把视口一路推入缓冲空白区（输入框消失、整屏变黑），回车清空输入后才恢复。
                var avail = Math.Max(1, w - 2 - prefixWidth);
                // 空输入首行：优先显示推荐文本幽灵提示（首字符反显），否则显示占位提示。
                // 两者都只显示、不写入缓冲，光标仍在插入符位置。
                var isEmptyPrompt = _buffer.Input.Length == 0 && i == 0;
                var caretDisplayCol = 0;
                string shownText;
                string content;
                if (isEmptyPrompt && ShouldShowPrefill(_prefillActive, _buffer.Input, _prefillText))
                {
                    shownText = TruncateToWidth(_prefillText, avail);
                    content = FormatPrefillGhost(shownText, avail);
                }
                else if (isEmptyPrompt)
                {
                    shownText = TruncateToWidth(placeholder, avail);
                    content = $"\x1b[90m{shownText}\x1b[0m";
                }
                else
                {
                    shownText = ClipInputLine(lineText, isCaret ? caretCol : -1, isCaret, avail, out caretDisplayCol);
                    content = $"\x1b[37m{shownText}\x1b[0m";
                }
                var used = prefixWidth + DisplayWidth(shownText);
                var pad = w - 1 - used;
                if (pad < 0) pad = 0;
                // 右侧竖线用绝对列定位：中文/省略号等在部分终端按双列渲染，按 DisplayWidth 补空格会把 │ 挤出末列。
                sb.Append($"\x1b[{barTop + queueRows + 1 + i};1H{prefix}{content}{new string(' ', pad)}");
                sb.Append($"\x1b[{barTop + queueRows + 1 + i};{w}H\x1b[90m│\x1b[0m");
                if (isCaret)
                {
                    caretScreenRow = barTop + queueRows + 1 + i;
                    caretScreenCol = prefixWidth + caretDisplayCol;
                }
            }

            // 下边框
            sb.Append($"\x1b[{barBottom};1H\x1b[90m{bottomBorder}\x1b[0m");

            // 信息行（输入框下方、窗口最后一行）：紧贴输入框下边框，不额外留空白；左右留白
            var infoTop = h - Math.Clamp(InfoRowCount, 0, MaxInfoRows) + 1;
            for (var r = infoTop; r <= h; r++)
                sb.Append($"\x1b[{r};1H\x1b[2K");
            sb.Append($"\x1b[{_infoRow};1H{BuildInfoLineLocked(w)}");

            if (caretScreenRow >= 0)
            {
                // 显示系统光标并放到输入插入符处：真实光标随输入闪烁，位置即打字处。
                sb.Append($"\x1b[?25h");
                sb.Append($"\x1b[{caretScreenRow};{caretScreenCol + 1}H");
                // 记录插入符屏幕坐标：翻阅历史时重绘滚动区/下边框后要把光标放回这里
                _caretRow = caretScreenRow;
                _caretCol = caretScreenCol + 1;
            }

            sb.Append(WrapOn);
            _stdout?.Write(sb.ToString());

            // 翻阅历史时布局变化（输入行变多/排队区增删）：按新尺寸重绘历史页，
            // 否则新长出来的区域行会残留旧栏体内容。
            if (_scrollTop >= 0 && oldRegionBottom != _regionBottom)
                RenderScrollViewLocked();
        }
        catch { /* 控制台不可用时忽略 */ }
    }

    /// <summary>
    /// 栏体布局纯函数（无 Console 依赖，供 E2E 锁定不变量）：
    ///  - windowHeight 为窗口可见行数；contentRows 为输入内容行数；
    ///  - 栏体（含上下边框）总高 = contentRows+2，**下边框固定在窗口最后一行**（1 基行 = windowHeight）；
    ///  - 滚动区域 = 1..regionBottom，紧贴栏体上边框上方（regionBottom = barTop - 1，无空隙）。
    /// 返回 (RegionBottom, BarTop, BarBottom)，均为 1 基行号。
    /// </summary>
    internal static (int RegionBottom, int BarTop, int BarBottom) ComputeLayout(int windowHeight, int contentRows)
    {
        var h = windowHeight;
        var maxContent = Math.Max(1, h - 3);
        var c = Math.Min(contentRows, maxContent);
        var barHeight = c + 2;                 // 上下边框 + 内容行
        var regionBottom = h - barHeight;      // 滚动区域末行（紧贴栏体上边框上方）
        var barTop = h - barHeight + 1;        // 上边框（1 基）
        var barBottom = h;                     // 下边框 = 窗口最后一行
        return (regionBottom, barTop, barBottom);
    }

    /// <summary>
    /// 含排队区的栏体布局纯函数（供 E2E 锁定不变量）：排队消息画在栏体内部顶部，
    /// 栏体因此向上多占 queueRows 行（下边框仍贴窗口底、输入行位置不变），
    /// 滚动区域相应收缩，确保队列行**位于滚动区域之外**（Agent 输出滚动不会覆盖它们）。
    /// queueRows 夹取 0~3，且至少给滚动区域保留 1 行。
    /// <paramref name="infoRows"/> 为输入框下方的信息行数（夹取 0~3，默认 0 保持旧布局不变）：
    /// 信息区占窗口最后几行（上下留白 + 信息行），栏体下边框与整个滚动区域相应上移。
    /// 返回 (RegionBottom, QueueTop, QueueRows, BarTop, BarBottom)。
    /// </summary>
    internal static (int RegionBottom, int QueueTop, int QueueRows, int BarTop, int BarBottom) ComputeLayoutWithQueue(
        int windowHeight, int contentRows, int queueRows, int infoRows = 0)
    {
        var h = windowHeight;
        var info = Math.Clamp(infoRows, 0, MaxInfoRows);
        var maxContent = Math.Max(1, h - 3 - info);
        var c = Math.Min(contentRows, maxContent);
        var q = Math.Clamp(queueRows, 0, 3);
        q = Math.Min(q, Math.Max(0, h - (c + 2) - info - 1)); // 滚动区域至少留 1 行
        var barHeight = c + q + 2;             // 上下边框 + 排队行 + 输入内容行
        var regionBottom = h - info - barHeight;
        var barTop = regionBottom + 1;
        var queueTop = q > 0 ? barTop + 1 : barTop; // q=0 时无排队区
        return (regionBottom, queueTop, q, barTop, h - info);
    }

    /// <summary>
    /// 信息行在窗口中的行号（1 基）：信息区上下留白相等，使信息行在输入框下边框与终端底部之间
    /// 视觉居中（终端行高不可分割，只能按整行对齐）。infoRows 夹取 0~3，0 表示无信息行。
    /// </summary>
    internal static int ComputeInfoRow(int windowHeight, int infoRows)
    {
        var info = Math.Clamp(infoRows, 0, MaxInfoRows);
        return info <= 0 ? 0 : windowHeight - info + 1 + (info - 1) / 2;
    }

    /// <summary>
    /// 下边框渲染纯函数（无 Console 依赖，供 E2E 锁定不变量）：
    ///  - 总显示宽度严格等于 <paramref name="width"/>（CJK 提示按 2 列计）；
    ///  - hint 为空、或提示放不下时回退纯边框 <c>└──┘</c>；
    ///  - hint 居中，两侧横线尽量等长（差 1 时右侧多 1）。
    /// </summary>
    internal static string BuildBottomBorder(int width, string? hint)
    {
        if (width < 2) return "";
        var inner = width - 2;
        if (string.IsNullOrEmpty(hint))
            return "└" + new string('─', inner) + "┘";

        var label = " " + hint.Trim() + " ";
        var labelWidth = DisplayWidth(label);
        if (labelWidth >= inner)
            return "└" + new string('─', inner) + "┘";

        var remaining = inner - labelWidth;
        var left = remaining / 2;
        var right = remaining - left;
        return "└" + new string('─', left) + label + new string('─', right) + "┘";
    }

    /// <summary>把输入缓冲的字符下标换算成（行号, 行内列号）。</summary>
    private static (int Line, int Col) LocateCaret(int cursorIndex)
    {
        var line = 0;
        var offset = 0;
        var input = _buffer.Input;
        var idx = Math.Clamp(cursorIndex, 0, input.Length);
        for (var i = 0; i < idx; i++)
        {
            if (input[i] == '\n')
            {
                line++;
                offset = i + 1;
            }
        }
        return (line, idx - offset);
    }

    /// <summary>当前视口滚屏偏移（缓冲行 - 屏幕行）。</summary>
    private static int WindowTopOffset
    {
        get { try { return Math.Max(0, Console.WindowTop); } catch { return 0; } }
    }

    /// <summary>屏幕 1 基行 → 缓冲 0 基行（SetCursorPosition 用）。</summary>
    private static int RowToBuffer(int screenRow1) => screenRow1 - 1 + WindowTopOffset;

    /// <summary>
    /// 按显示宽度裁剪一行输入（CJK 按 2 列）。插入符超出可视宽度时从左侧滚动，保证插入符可见——
    /// 长输入若整行写入会在窗口底行折行、把视口推入空白缓冲（输入框消失、整屏变黑）。
    /// 返回实际显示的文本；caretDisplayCol：插入符在裁剪窗口内的显示列数（供 CUP 定位，非光标行返回 0）。
    /// </summary>
    internal static string ClipInputLine(string text, int caretCol, bool isCaret, int maxWidth, out int caretDisplayCol)
    {
        caretDisplayCol = 0;
        if (maxWidth <= 0) return "";
        var col = caretCol >= 0 ? Math.Clamp(caretCol, 0, text.Length) : -1;
        var caretFullCol = isCaret && col >= 0 ? DisplayWidth(text[..col]) : 0;
        var start = 0;
        var skipped = 0;
        if (isCaret && caretFullCol >= maxWidth)
        {
            // 插入符在右端之外：从左侧裁掉一部分，使插入符落在最后一列附近（按整字符滚动，不切开双宽字符）。
            var need = caretFullCol - maxWidth + 1;
            while (start < text.Length && skipped < need)
            {
                skipped += IsWide(text[start]) ? 2 : 1;
                start++;
            }
        }
        if (isCaret)
            caretDisplayCol = Math.Clamp(caretFullCol - skipped, 0, maxWidth);
        return TruncateToWidth(text[start..], maxWidth);
    }

    private static void SetScrollRegion(int top, int bottom)
    {
        try { _stdout?.Write($"\x1b[{top};{bottom}r"); } catch { }
    }

    /// <summary>文本终端显示宽度估算（CJK 全角按 2 列）。</summary>
    internal static int DisplayWidth(string? s)
    {
        if (string.IsNullOrEmpty(s)) return 0;
        var w = 0;
        foreach (var ch in s!)
            w += IsWide(ch) ? 2 : 1;
        return w;
    }

    /// <summary>单个字符是否占两列（CJK / 全角）。供动态进度行按显示宽度截断。</summary>
    internal static bool IsWide(char ch)
        => (ch >= 0x1100 && ch <= 0x115F)
        || (ch >= 0x2E80 && ch <= 0xA4CF)
        || (ch >= 0xAC00 && ch <= 0xD7A3)
        || (ch >= 0xF900 && ch <= 0xFAFF)
        || (ch >= 0xFE30 && ch <= 0xFE4F)
        || (ch >= 0xFF00 && ch <= 0xFF60)
        || (ch >= 0xFFE0 && ch <= 0xFFE6);

    // ------------------------------------------------------------------
    // Agent 输出拦截
    // ------------------------------------------------------------------

    /// <summary>把 Agent 输出转发到滚动区域（光标若在栏体则先挪回区域底行）。</summary>
    private sealed class BarTextWriter : TextWriter
    {
        private readonly TextWriter _inner;
        public BarTextWriter(TextWriter inner) { _inner = inner; }
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => Forward(value.ToString());
        public override void Write(char[]? buffer, int index, int count) => Forward(new string(buffer!, index, count));
        public override void Write(string? value) => Forward(value ?? "");
        public override void WriteLine(string? value) => Forward((value ?? "") + "\n");
        public override void WriteLine() => Forward("\n");

        private void Forward(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            lock (_lock)
            {
                // 全屏备用屏没有原生回滚：所有输出（含 Init 前的启动横幅/续聊历史）都进应用内缓冲。
                if (_fullscreen) _scrollback.Append(s);
                if (!_active || _stdout is null)
                {
                    _inner.Write(s);
                    return;
                }
                // 正在翻阅历史：只入缓冲、不回写屏幕（否则正看的历史页会跳动），
                // 下边框提示「有新输出」，回到实时视图时一次性补齐。
                if (_scrollTop >= 0)
                {
                    if (!_scrollHasNew)
                    {
                        _scrollHasNew = true;
                        RenderScrollHintLocked();
                    }
                    return;
                }
                // 这里只把光标拉回滚动区域内，不动视口（WindowTop）：滚动区域已把输出限制在栏体上方，
                // 视口跟随终端自身滚动即可；强行钉底会与终端滚动交错 → 闪屏/黑屏。
                // 排队消息画在栏体内部（滚动区域之外），输出滚动不会碰到它们，无需逐行补画。
                // 列号按当前逻辑行的显示宽度还原：进度行动画在行中间时若归零，下一段输出会覆盖前半行。
                var col = ScrollCursorColumn(_scrollback.CurrentDisplayWidth, SafeWindowWidth());
                EnsureCursorInRegion(col);
                _inner.Write(s);
            }
        }

        private static void EnsureCursorInRegion(int column)
        {
            try
            {
                var top = Console.CursorTop;               // 0 基缓冲行（绝对）
                var regionTop = RowToBuffer(1);            // 区域首行（绝对）
                var bottom = RowToBuffer(_regionBottom);   // 区域末行（绝对）
                // 光标在栏体里（> bottom）→ 拉回区域底行；
                // 光标跑到区域**上方**（< regionTop，例如终端被滚动/清屏/窗口缩小后）也必须拉回：
                // 只判断 > bottom 时，光标会停在顶部，后续输出全部写在顶部并不断整体滚动，
                // 视觉上就是「偶尔整屏划到顶部」。
                if (top < 0 || top > bottom || top < regionTop)
                    Console.SetCursorPosition(Math.Max(0, column), Math.Clamp(bottom, 0, Math.Max(0, Console.BufferHeight - 1)));
            }
            catch { /* 控制台不可用时忽略 */ }
        }
    }

    /// <summary>取窗口宽度（控制台不可用时回落到 80）：输出拦截器、回滚重绘与 Markdown 表格共用。</summary>
    internal static int SafeWindowWidth()
    {
        try { return Math.Max(1, Console.WindowWidth); }
        catch { return 80; }
    }

    // ------------------------------------------------------------------
    // 输入线程
    // ------------------------------------------------------------------

    /// <summary>
    /// 唯一输入线程：
    ///  - 非交互（管道/CI）→ 逐行读取，遇 EOF 结束（每行一条消息）；
    ///  - 交互（栏模式）→ 逐键读取：编辑输入 / 回车排队 / 括号粘贴识别 / AskChoice 模态路由。
    ///  EOF（Channel 关闭）时 “再见” 的触发由主循环处理。
    /// </summary>
    public static async Task ReadLoopAsync(CancellationToken ct)
    {
        // 栏体未启用（管道/CI，或窗口过小导致 Init 返回 false）→ 一律走逐行读取。
        // 否则交互分支会不停 ReadKey 又因 !_active 全部丢弃，程序看起来完全没反应。
        if (!IsInteractive || !_active)
        {
            // 管道/CI：按「字节」切行再解码，不直接用 Console.ReadLine。
            // 重定向时 Console.In 用控制台代码页（中文 Windows 为 936/GBK），而管道里常是 UTF-8：
            // ① 中文按 GBK 解码成乱码；② 中文行字节数为奇数时，最后一个字节会与行尾 0x0A 组成
            // GBK 双字节字符，换行被吞掉 → 多行输入被合并成一行（命令也就无法逐条执行）。
            // 0x0A 不会出现在 UTF-8 续字节或 GBK 尾字节中，按字节切行对两种编码都安全。
            using var stdin = Console.OpenStandardInput();
            var pending = new List<byte>(256);
            var buffer = new byte[8192];
            while (!ct.IsCancellationRequested)
            {
                int n;
                try { n = stdin.Read(buffer, 0, buffer.Length); }
                catch { break; }
                if (n <= 0)
                {
                    EmitDecodedLine(pending);   // EOF：提交最后一行（可能没有换行结尾）
                    _submit?.Writer.TryComplete();
                    break;
                }
                for (var i = 0; i < n; i++)
                {
                    if (buffer[i] == (byte)'\n')
                    {
                        EmitDecodedLine(pending);
                        pending.Clear();
                    }
                    else
                    {
                        pending.Add(buffer[i]);
                    }
                }
            }
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            ConsoleKeyInfo key;
            try
            {
                while (!Console.KeyAvailable)
                {
                    ct.ThrowIfCancellationRequested();
                    Thread.Sleep(15);
                }
                key = Console.ReadKey(intercept: true);
            }
            catch
            {
                // 控制台关闭/EOF → 结束输入
                _submit?.Writer.TryComplete();
                break;
            }

            // 续接上一次没读完的 ESC 序列：终端/进程卡顿时 ESC[ D 可能被拆成两次 ReadKey 送达，
            // 残留的 'D' 若当普通字符处理就会插进输入框（表现为「按左右键却出现字母」）。
            if (TryResumePendingEscape(key, out var resumedSeq))
            {
                if (resumedSeq is not null)
                {
                    lock (_lock)
                    {
                        if (_active) HandleEscapeSequenceLocked(resumedSeq);
                    }
                }
                continue;
            }

            // Escape：尝试解析 CSI/SS3 序列，识别括号粘贴开始/结束与方向键。
            // 注意：ENABLE_VIRTUAL_TERMINAL_INPUT 下方向键以 ESC[ D（CSI）或 ESC O D（SS3）送达
            // （ReadKey 先返回 Escape，后随 [A/[B/[C/[D/[H/[F），需先映射回方向键，再决定是否取消。
            // 判定必须同时接受 KeyChar=='\x1b'：部分终端/ConPTY 下 ESC 以 NoName+KeyChar 送达，
            // 只判 ConsoleKey.Escape 会让整条方向键序列落空（选项里 ↑/↓ 失效的直接原因）。
            if (IsEscapeKey(key))
            {
                var seq = TryReadEscapeSequence();
                if (seq is null) continue; // 只读到前缀：已暂存等下一个按键续接，本轮不做任何处理
                lock (_lock)
                {
                    if (!_active) continue;
                    HandleEscapeSequenceLocked(seq);
                }
                continue;
            }

            lock (_lock)
            {
                if (!_active) continue;
                // 选项模态优先于粘贴状态：粘贴状态若因终端丢失 [201~ 而卡住，原先会吞掉
                // Enter/数字键，整个选择器看起来完全没反应。模态里本来也没有「粘贴文本」语义。
                if (_choiceOptions is not null)
                {
                    RouteChoiceKey(key);
                    continue;
                }
                // 翻阅历史：PageUp/PageDown 翻页；其它任何键先回到实时视图，再按原语义处理。
                if (HandleScrollKeyLocked(key))
                    continue;
                if (_buffer.Pasting)
                {
                    // 粘贴中：收进缓冲，不渲染、不发送
                    var _ = _buffer.FeedKey(key, nextKeyQueued: false);
                    continue;
                }
                // Ctrl+U：一键清空输入框（Claude Code 同款）。推荐文本预填时也可用它整段删掉，
                // 不用逐字退格；清除后重绘栏体让下边框的提示同步消失。
                if (key.Key == ConsoleKey.U && key.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    ClearInputLocked();
                    RenderInputWithSuggestions();
                    continue;
                }
                // Ctrl+V / Alt+V：Ctrl+V 先粘剪贴板文本（纯文本直接插到光标处），没有文本再取截图；
                // Alt+V 只取截图。截图路径带引号插入，Enter 时由既有 ImageInput 读成多模态附件。
                // 注意：开启 VT 输入后终端不再自己处理 Ctrl+V 的文本粘贴，必须由这里补回来。
                if (IsClipboardPasteKey(key)
                    && TryPasteClipboardLocked(imagesOnly: key.Modifiers.HasFlag(ConsoleModifiers.Alt)))
                {
                    _prefillActive = false; // 插入了剪贴板内容，输入框已不再是推荐文本
                    _prefillText = "";
                    RenderInputWithSuggestions();
                    continue;
                }
                // Ctrl+R 反向搜索历史：优先于命令候选/历史浏览/vim（搜索中接管字符与编辑键）
                if (TryHistorySearchKeyLocked(key))
                    continue;
                if (RouteSuggestionSpecialKey(key))
                {
                    // Tab/Enter/Esc 已在 Accept/Dismiss 内重绘；仅 Up/Down 需要这里补绘制
                    if (_suggestions is not null && (key.Key is ConsoleKey.UpArrow or ConsoleKey.DownArrow))
                        RenderSuggestionsLocked();
                    continue;
                }
                // 历史回看先于编辑：↑/↓ 只在没有命令候选/选项模态时生效（那些场景方向键另有语义）
                if (TryHistoryKeyLocked(key.Key))
                {
                    _prefillActive = false;
                    _prefillText = "";
                    RenderBarLocked();
                    continue;
                }
                // 推荐文本幽灵提示：Tab / 右方向键接受为真实输入（不发送）；
                // Enter 也接受，但继续走下面的提交路径（Claude Code：Enter 直接发送建议）。
                if (ShouldShowPrefill(_prefillActive, _buffer.Input, _prefillText))
                {
                    if (key.Key is ConsoleKey.Tab or ConsoleKey.RightArrow)
                    {
                        AcceptPrefillLocked();
                        RenderInputWithSuggestions();
                        continue;
                    }
                    if (key.Key == ConsoleKey.Enter
                        && !key.Modifiers.HasFlag(ConsoleModifiers.Shift)
                        && !key.Modifiers.HasFlag(ConsoleModifiers.Alt))
                        AcceptPrefillLocked();
                }
                // 一旦开始正常编辑，退出历史浏览态（否则后续输入会顶替历史条目而不是用户自己写的内容）
                if (key.Key is not (ConsoleKey.UpArrow or ConsoleKey.DownArrow))
                    _history?.Reset();

                // 注意：开始编辑**不**清除推荐态——输入非空时幽灵提示自动隐藏，
                // 删光所有输入后它要重新显示（Claude Code 同款）；只有接受/显式丢弃才退出推荐态。
                // vim 普通模式先消化按键（未接管时 handled=false，继续走原输入逻辑）
                var submitted = _vim.HandleKey(_buffer, key, NextKeyIsQueued(), out var vimHandled);
                if (!vimHandled)
                    submitted = _buffer.FeedKey(key, NextKeyIsQueued());
                if (submitted is not null)
                {
                    // 先关候选覆盖行再回显：DismissSuggestions 会清空栏体上方的覆盖行，
                    // 若放在回显之后，会把刚打印出来的内容抹掉。
                    DismissSuggestions();
                    EchoSubmittedLocked(submitted);
                    _submit?.Writer.TryWrite(submitted);
                    RecordHistory(submitted);
                    _prefillActive = false;
                    _prefillText = "";
                }
                RenderInputWithSuggestions();
            }
        }
    }

    /// <summary>
    /// 是否是 ESC 起始键。部分终端 / ConPTY 在 VT 输入下把 ESC 作为
    /// <c>ConsoleKey.NoName + KeyChar='\x1b'</c> 送达，而不是 <see cref="ConsoleKey.Escape"/>；
    /// 只判 Key 会漏掉整条方向键序列（表现为「选项里上下键失效」）。
    /// </summary>
    internal static bool IsEscapeKey(ConsoleKeyInfo key)
        => key.Key == ConsoleKey.Escape || key.KeyChar == '\x1b';

    /// <summary>
    /// 处理一条完整的 ESC 序列：括号粘贴标记 / 方向键 / 孤立 ESC（取消或关闭浮层）。
    /// 两个入口共用：ESC 后一次读完的序列，以及被拆包后由下一个按键续接的序列。
    /// 调用方必须持有 <see cref="_lock"/> 且已确认 <see cref="_active"/>。
    /// </summary>
    private static void HandleEscapeSequenceLocked(string seq)
    {
        // SGR 鼠标（ESC[<b;x;yM）：滚轮翻历史、右键按下粘贴（有选区时只取消选区）；左键拖选复制；
        // 其它鼠标事件（移动/释放）一律吞掉，绝不当文本插入。选项模态中忽略，避免把弹窗盖住。
        if (seq.StartsWith("[<", StringComparison.Ordinal))
        {
            if (_choiceOptions is null) HandleMouseEventLocked(seq);
            return;
        }
        // 翻页键：无论当前是否在翻阅历史都生效（实时视图里按 PageUp 从最新开始往前翻）。
        var scrollKey = MapEscapeSeqToKey(seq);
        if (_fullscreen && scrollKey is (ConsoleKey.PageUp or ConsoleKey.PageDown))
        {
            ScrollByRowsLocked(scrollKey == ConsoleKey.PageUp ? -PageRowsLocked() : PageRowsLocked());
            return;
        }
        // 有鼠标选区时：非翻页按键先取消选区（保留当前视图）；Esc 到此为止，不连带退出历史视图。
        var hadSelection = _selecting || _hasSelection;
        if (hadSelection)
        {
            ClearSelectionLocked();
            RefreshAfterSelectionClearedLocked();
            if (seq == "\x1b") return;
        }
        // 翻阅历史时：其它按键先回到实时视图，再按原语义处理（Esc 只负责回到最新）。
        if (_scrollTop >= 0)
        {
            if (!hadSelection) ExitScrollToLiveLocked();
            if (seq == "\x1b") return;
        }
        // 搜索中开始粘贴：结束搜索（保留当前命中），粘贴内容按原语义整体插入
        if (_search.Active && seq == "[200~")
            EndHistorySearchLocked();
        if (_buffer.HandlePasteMarker(seq))
        {
            // 括号粘贴开始/结束已由状态机处理（[200~ 缓冲内容、[201~ 归一化插入）
            _prefillActive = false; // 粘贴后输入框已不是原推荐文本
            _prefillText = "";
            RenderBarLocked();
            return;
        }
        if (_choiceOptions is not null)
        {
            var mapped = MapEscapeSeqToKey(seq);
            if (mapped is not null)
            {
                // 方向键：路由到选项模态（高亮移动），不是取消
                ApplyMappedKeyLocked(mapped.Value);
            }
            else if (seq == "\x1b") // 孤立 ESC → 取消选项
            {
                RouteChoiceKey(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false));
            }
            /* 其它 CSI/SS3 序列在选项中忽略 */
            return;
        }

        // 反向搜索中：孤立 ESC 取消并恢复草稿；方向键在 ApplyMappedKeyLocked 里先结束搜索再编辑。
        if (_search.Active && seq == "\x1b")
        {
            CancelHistorySearchLocked();
            return;
        }
        // 推荐文本幽灵提示显示中：孤立 ESC 丢弃整段提示（Claude Code 同款）。
        if (seq == "\x1b" && ShouldShowPrefill(_prefillActive, _buffer.Input, _prefillText))
        {
            _prefillActive = false;
            _prefillText = "";
            RenderInputWithSuggestions();
            return;
        }
        // 命令建议激活时：方向键导航候选、Tab 补全、孤立 ESC 关闭建议；
        // 命令名输入阶段方向键留给「导航候选」，不移动编辑光标。
        if (_suggestions is not null && seq == "\x1b")
        {
            DismissSuggestions(); // 孤立 ESC → 关闭命令建议（保留输入）
            return;
        }
        var key = MapEscapeSeqToKey(seq);
        if (key is not null)
        {
            ApplyMappedKeyLocked(key.Value);
        }
        else if (seq == "\x1b")
        {
            // 孤立 ESC：vim 插入态退回普通态（与普通模式的 ESC 同义）
            _vim.HandleEscape(_buffer);
            RenderBarLocked();
        }
    }

    /// <summary>
    /// Ctrl+V / Alt+V 是否用于「粘贴剪贴板内容」。
    /// Alt+V 是截图兜底：部分终端（Windows Terminal 等）会把 Ctrl+V 直接吃掉做文本粘贴，
    /// 剪贴板里只有图片时按键就到不了这里，Alt+V 通常能穿透。
    /// </summary>
    internal static bool IsClipboardPasteKey(ConsoleKeyInfo key)
    {
        if (key.Key != ConsoleKey.V)
            return false;
        var mods = key.Modifiers;
        var ctrlOnly = mods.HasFlag(ConsoleModifiers.Control) && !mods.HasFlag(ConsoleModifiers.Shift);
        var altOnly = mods.HasFlag(ConsoleModifiers.Alt) && !mods.HasFlag(ConsoleModifiers.Control);
        return ctrlOnly || altOnly;
    }

    /// <summary>
    /// 粘贴剪贴板内容：Ctrl+V 先取纯文本直接插到光标处，没有文本再回落读取截图；
    /// Alt+V（imagesOnly）只取截图，保持原有语义。调用方必须持有 <see cref="_lock"/>。
    /// 返回 true 表示这次按键已被消费（成功插入或有明确失败提示）。
    /// </summary>
    private static bool TryPasteClipboardLocked(bool imagesOnly = false)
    {
        // 文本优先：开启 VT 输入后终端不再自己处理 Ctrl+V，必须由程序读剪贴板补回来。
        // 剪贴板里是截图时 TryRead 会返回失败，再走下面的图片路径。
        var textResult = imagesOnly ? null : ClipboardText.TryRead();
        if (textResult is { Success: true, Text: not null })
        {
            _vim.EnterInsert(); // vim 普通模式下也能粘贴（插入点落到末尾）
            _buffer.InsertAtCursor(textResult.Text);
            Console.WriteLine($"  [剪贴板] {textResult.Message}");
            return true;
        }

        if (string.IsNullOrWhiteSpace(_clipboardDir))
        {
            // 没有图片目录（非交互/未配置）：Ctrl+V 至少要把文本读取的失败原因告诉用户，
            // 否则按键被静默吞掉，看起来就是「粘贴没反应」。
            if (textResult is not null)
            {
                Console.WriteLine($"  [剪贴板] {textResult.Message}");
                return true;
            }
            return false;
        }

        // 提示先打出来：外部工具启动可能耗时，避免用户以为按键没反应
        Console.WriteLine("  [图片] 正在读取剪贴板…");
        var image = ClipboardImage.TrySaveAsync(_clipboardDir!).GetAwaiter().GetResult();
        if (image.Success && image.Path is not null)
        {
            _vim.EnterInsert();
            _buffer.InsertAtCursor($"\"{image.Path}\"");
            Console.WriteLine($"  [图片] {image.Message}");
            return true;
        }

        // 文本和图片都没有：合并成一条提示，不把两个失败原因都刷出来
        Console.WriteLine(textResult is not null
            ? "  [剪贴板] 没有可粘贴的文本或图片。"
            : $"  [图片] {image.Message}");
        return true;
    }

    /// <summary>
    /// 管道模式下把一行原始字节解码成字符串并排队（自动识别 UTF-8/GBK，尾部 \r 去掉）。
    /// </summary>
    private static void EmitDecodedLine(List<byte> bytes)
    {
        if (bytes.Count == 0) return;
        if (bytes[^1] == (byte)'\r') bytes.RemoveAt(bytes.Count - 1);
        if (bytes.Count == 0) return;
        var line = FileSystemPlugin.DecodeWithEncoding(bytes.ToArray()).Text;
        if (!string.IsNullOrWhiteSpace(line))
            _submit?.Writer.TryWrite(line);
    }

    /// <summary>
    /// 把方向键/Home/End 等「序列映射键」按当前上下文路由：选项模态 → 命令建议 → 常规编辑。
    /// 调用方必须持有 <see cref="_lock"/>。抽出来供两个入口共用：ESC 序列一次读完、以及被拆包后的续接。
    /// </summary>
    private static void ApplyMappedKeyLocked(ConsoleKey mapped)
    {
        var keyInfo = new ConsoleKeyInfo('\0', mapped, false, false, false);

        if (_choiceOptions is not null)
        {
            RouteChoiceKey(keyInfo);
            RenderChoiceLocked();
            return;
        }

        // 反向搜索中：编辑键先结束搜索（保留命中文本），按键照常编辑
        if (_search.Active)
            EndHistorySearchLocked();

        // 命令建议里 ↑↓ 由建议消费；←/→、Home/End 交给编辑（移动光标），建议保留并重算
        if (_suggestions is not null && RouteSuggestionSpecialKey(keyInfo))
        {
            RenderSuggestionsLocked();
            return;
        }

        // 推荐文本幽灵提示：右方向键接受为真实输入（Claude Code 同款；接受后只能逐字编辑）
        if (mapped == ConsoleKey.RightArrow && ShouldShowPrefill(_prefillActive, _buffer.Input, _prefillText))
        {
            AcceptPrefillLocked();
            RenderInputWithSuggestions();
            return;
        }

        if (TryHistoryKeyLocked(mapped))
        {
            _prefillActive = false;
            _prefillText = "";
            RenderBarLocked();
            return;
        }
        if (mapped is not (ConsoleKey.UpArrow or ConsoleKey.DownArrow))
            _history?.Reset();

        // 注意：开始编辑**不**清除推荐态——输入非空时幽灵提示自动隐藏，
        // 删光所有输入后它要重新显示；只有接受/显式丢弃/提交才退出推荐态。
        var edited = _buffer.FeedKey(keyInfo, NextKeyIsQueued());
        if (edited is not null)
        {
            DismissSuggestions();
            EchoSubmittedLocked(edited);
            _submit?.Writer.TryWrite(edited);
            RecordHistory(edited);
            _prefillActive = false;
            _prefillText = "";
            return;
        }

        if (_suggestions is not null)
            RenderInputWithSuggestions();
        else
            RenderBarLocked();
    }

    /// <summary>
    /// 续接被拆成多次到达的 ESC 序列。返回 true 表示本按键已被该状态机消费（调用方不要再当普通字符处理）；
    /// <paramref name="sequence"/> 非空表示已读完整条序列，交由 <see cref="HandleEscapeSequenceLocked"/>
    /// 统一处理（括号粘贴标记、方向键、孤立 ESC 都要走同一套逻辑，不能只映射方向键）。
    /// </summary>
    private static bool TryResumePendingEscape(ConsoleKeyInfo key, out string? sequence)
    {
        sequence = null;
        if (_pendingEsc.Length == 0) return false;

        if (Environment.TickCount64 - _pendingEscAt > PendingEscMaxAgeMs)
        {
            _pendingEsc.Clear(); // 过期：放弃这段残序列，按键按普通输入继续
            return false;
        }

        _pendingEsc.Append(key.KeyChar);
        _pendingEscAt = Environment.TickCount64;
        if (!InputBuffer.IsEscapeFinalByte(_pendingEsc.Length, key.KeyChar))
            return true; // 还没到最终字节：继续吞掉，绝不能落进输入框

        sequence = _pendingEsc.ToString();
        _pendingEsc.Clear();
        return true;
    }

    /// <summary>
    /// Escape 后的 CSI/SS3 序列读取（如 [200~ / [201~ / 方向键等）。
    /// 读到“最终字节”（0x40-0x7E，且 '[', 'O' 作为首字节只是前导）即返回序列；
    /// 超时仍未读完：
    ///   - 一个字节都没读到 → 返回 "\x1b"（真正的孤立 ESC）；
    ///   - 只读到前缀（如 "["、"O"、"["+数字）→ 暂存到 <see cref="_pendingEsc"/> 并返回 null，
    ///     由下一个按键续接。不能把残字节交回主循环——否则尾巴上的字母会被当成文本插入。
    /// </summary>
    private static string? TryReadEscapeSequence()
    {
        var sb = new StringBuilder();
        var deadline = DateTime.UtcNow.AddMilliseconds(PendingEscMaxAgeMs);
        while (DateTime.UtcNow < deadline)
        {
            if (!Console.KeyAvailable)
            {
                Thread.Sleep(5);
                continue;
            }
            var k = Console.ReadKey(intercept: true);
            sb.Append(k.KeyChar);
            // 最终字节判定与生产状态机一致（首字节 '['/'O' 是前导，不是最终字节）。
            if (InputBuffer.IsEscapeFinalByte(sb.Length, k.KeyChar))
                return sb.ToString();
            // 每收到一个字节就续期：序列分多次到达时不会过早放弃
            deadline = DateTime.UtcNow.AddMilliseconds(PendingEscMaxAgeMs);
        }

        if (sb.Length == 0)
            return "\x1b"; // 孤立 ESC

        _pendingEsc.Clear();
        _pendingEsc.Append(sb);
        _pendingEscAt = Environment.TickCount64;
        return null; // 已暂存，等续接
    }

    /// <summary>
    /// 把 ESC 后的序列映射回方向键（ENABLE_VIRTUAL_TERMINAL_INPUT 下 ReadKey 会先返回 Escape，
    /// 需自行还原）。同时支持两种前导：
    ///   - CSI <c>ESC [ ... 最终字节</c>（xterm 默认、Windows Terminal 常用）；
    ///   - SS3 <c>ESC O 最终字节</c>（application cursor keys 模式，mintty/PuTTY 等会发这种）。
    /// CSI 的参数段（如 <c>ESC [ 1 ; 5 D</c> 的 <c>1;5</c>）不参与判定——只按最终字节识别，
    /// 否则带修饰键的方向键会被整体丢弃。
    /// 返回 null 表示不是可识别的编辑键（调用方应静默吞掉，不能当文本插入）。
    /// </summary>
    internal static ConsoleKey? MapEscapeSeqToKey(string? seq)
    {
        if (string.IsNullOrEmpty(seq) || seq.Length < 2) return null;

        var isCsi = seq[0] == '[';
        var isSs3 = seq[0] == 'O';
        if (!isCsi && !isSs3) return null;

        var body = seq[1..];
        // 少数终端/输入法会发小写最终字节（ESC[a 等），统一按大写识别，避免整条序列被丢弃。
        var final = char.ToUpperInvariant(body[^1]);

        return final switch
        {
            'A' => ConsoleKey.UpArrow,
            'B' => ConsoleKey.DownArrow,
            'C' => ConsoleKey.RightArrow,
            'D' => ConsoleKey.LeftArrow,
            'H' => ConsoleKey.Home,
            'F' => ConsoleKey.End,
            '~' => MapTildeSequence(body),
            _ => null,
        };
    }

    /// <summary>解析 <c>ESC [ n ~</c> 形式的编辑键（数字前缀决定具体按键）。</summary>
    private static ConsoleKey? MapTildeSequence(string body)
    {
        var digits = body[..^1];
        if (digits.Length == 0 || !int.TryParse(digits, out var n)) return null;
        return n switch
        {
            1 or 7 => ConsoleKey.Home,
            4 or 8 => ConsoleKey.End,
            2 => ConsoleKey.Insert,   // Insert 键（通常无编辑语义，但不应被当孤立 ESC 吞掉）
            3 => ConsoleKey.Delete,   // Delete 键；缺此映射会被当孤立 ESC 吞掉（“能输入不能删除”根因）
            5 => ConsoleKey.PageUp,
            6 => ConsoleKey.PageDown,
            _ => null,
        };
    }

    /// <summary>把粘贴内容换行统一为 \n（\r\n / \r → \n）。纯函数，供测试；生产判定在 <see cref="InputBuffer"/>。</summary>
    internal static string NormalizePaste(string raw) => InputBuffer.NormalizePaste(raw);

    /// <summary>是否有立即排队的按键（用于把连发的 \r 判定为粘贴换行，而不是逐条发送）。</summary>
    private static bool NextKeyIsQueued()
    {
        try { return Console.KeyAvailable; }
        catch { return false; }
    }

    // ------------------------------------------------------------------
    // AskChoice 模态（栏模式下由输入线程路由，避免双读 stdin）
    // ------------------------------------------------------------------

    /// <summary>
    /// 栏模式下的竖直选项选择器。阻塞直到输入线程路由出结果。
    /// multiSelect=true 时多选（Space 勾选）；addDiscuss=true 时末尾追加「沟通讨论」选项。
    /// </summary>
    public static ChoiceResult AskChoice(string prompt, IReadOnlyList<string> options, int defaultIndex, bool multiSelect = false, bool addDiscuss = false)
    {
        TaskCompletionSource<ChoiceResult> tcs;
        lock (_lock)
        {
            if (!_active || options is null || options.Count == 0)
                return multiSelect
                    ? ChoiceResult.Ok(new[] { defaultIndex })
                    : ChoiceResult.Ok(new[] { defaultIndex });
            tcs = new TaskCompletionSource<ChoiceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            _choicePrompt = prompt;
            _choiceOptions = options;
            _choiceMulti = multiSelect;
            _choiceDiscuss = addDiscuss;
            _choiceSelected.Clear();
            _choiceHighlight = Math.Clamp(defaultIndex, 0, options.Count - 1);
            _choiceTcs = tcs;
            RenderChoiceLocked();
        }
        var result = tcs.Task.GetAwaiter().GetResult();
        lock (_lock)
        {
            _choiceOptions = null;
            _choiceTcs = null;
            _choiceSelected.Clear();
            RenderBarLocked();
        }
        return result;
    }

    private static void RenderChoiceLocked()
    {
        try
        {
            // 翻阅历史时弹出选项：先回到实时视图，否则弹窗会被历史页/栏体挤住看不全。
            if (_scrollTop >= 0) ExitScrollToLiveLocked();
            var w = Console.WindowWidth;
            var count = (_choiceOptions?.Count ?? 0) + (_choiceDiscuss ? 1 : 0);
            if (count == 0 || _barTop <= 1) return; // 栏体尚未布局/窗口过小：不画（否则会画到第 1 行）

            // 提示行 + 选项放在栏体上方；行号必须落在滚动区域内（>=1）且不越过 _regionBottom，
            // 否则会画进栏体或跑到屏幕顶部（窗口变小/多行输入时就会出现「划到顶部」的错觉）。
            // 选项从 start+1 开始——旧代码把第 1 个选项画在提示行同一行，提示文字被直接覆盖。
            // 选项多于可视行数时只画跟随高亮的窗口：否则高亮移出屏幕，用户看到的就是「上下键没反应」。
            var (first, shown) = ComputeChoiceWindow(count, _choiceHighlight, Math.Max(1, _regionBottom - 1));
            var start = Math.Max(1, _regionBottom - shown);

            // 单帧 ANSI：一次性写出提示 + 选项列表（含清空栏体），避免逐行定位/切色闪动。
            // 坐标统一用屏幕 1 基行（CUP 屏幕相对，不叠加 WindowTop 缓冲偏移）。
            // 提示与选项都必须按显示宽度截断到 w-1 再补齐：超宽行会在窗口里折行，
            // 把视口推进缓冲空白区（与输入行同一类事故：输入框消失、整屏变黑）。
            var sb = new StringBuilder();
            var prompt = count > shown ? $"{_choicePrompt}（{_choiceHighlight + 1}/{count}）" : _choicePrompt;
            sb.Append($"\x1b[{start};1H\x1b[33m{FitOverlayLine(prompt, Math.Max(0, w - 1))}\x1b[0m");
            for (var i = 0; i < shown; i++)
            {
                var idx = first + i;
                var isDiscuss = _choiceDiscuss && idx == _choiceOptions!.Count;
                var isHighlight = idx == _choiceHighlight;
                var marker = isDiscuss ? "  " : (_choiceMulti ? (_choiceSelected.Contains(idx) ? "✓" : " ") : " ");
                var arrow = isHighlight ? "▶" : " ";
                var line = $"{arrow}{marker} {idx + 1}) {(isDiscuss ? ChoiceResult.DiscussLabel : _choiceOptions![idx])}";
                var color = isHighlight ? "\x1b[32m" : "\x1b[90m";
                sb.Append($"\x1b[{start + 1 + i};1H{color}{FitOverlayLine(line, Math.Max(0, w - 1))}\x1b[0m");
            }
            _stdout?.Write(sb.ToString());
        }
        catch { }
    }

    /// <summary>
    /// 计算选项列表的可见窗口（纯函数，供 E2E 直接断言）：选项多于可视行数时窗口跟随高亮滚动。
    /// 返回 <c>(First, Shown)</c>：First 是窗口内第一个选项的下标，Shown 是窗口内选项数。
    /// </summary>
    internal static (int First, int Shown) ComputeChoiceWindow(int count, int highlight, int maxRows)
    {
        if (count <= 0) return (0, 0);
        var shown = Math.Clamp(maxRows, 1, count);
        if (highlight < 0) highlight = 0;
        if (highlight >= count) highlight = count - 1;
        var first = highlight >= shown ? highlight - shown + 1 : 0;
        var maxFirst = count - shown;
        if (first > maxFirst) first = maxFirst;
        return (first, shown);
    }

    private static void RouteChoiceKey(ConsoleKeyInfo key)
    {
        if (_choiceOptions is null) return;
        var count = _choiceOptions.Count + (_choiceDiscuss ? 1 : 0);

        switch (key.Key)
        {
            case ConsoleKey.Enter:
                // 多选：确认；单选：直接返回所选/沟通讨论
                if (_choiceMulti)
                {
                    _choiceTcs?.TrySetResult(_choiceHighlight >= _choiceOptions.Count
                        ? ChoiceResult.Discuss()
                        : ChoiceResult.Ok(_choiceSelected));
                }
                else
                {
                    _choiceTcs?.TrySetResult(_choiceHighlight >= _choiceOptions.Count
                        ? ChoiceResult.Discuss()
                        : ChoiceResult.Ok(new[] { _choiceHighlight }));
                }
                break;
            case ConsoleKey.Escape:
                _choiceTcs?.TrySetResult(ChoiceResult.Cancel());
                break;
            case ConsoleKey.Spacebar:
                if (_choiceMulti && _choiceHighlight < _choiceOptions.Count)
                {
                    if (!_choiceSelected.Add(_choiceHighlight))
                        _choiceSelected.Remove(_choiceHighlight);
                    RenderChoiceLocked();
                }
                break;
            case ConsoleKey.UpArrow:
                if (count > 0)
                {
                    _choiceHighlight = (_choiceHighlight - 1 + count) % count;
                    RenderChoiceLocked();
                }
                break;
            case ConsoleKey.DownArrow:
                if (count > 0)
                {
                    _choiceHighlight = (_choiceHighlight + 1) % count;
                    RenderChoiceLocked();
                }
                break;
            case ConsoleKey.Home:
                _choiceHighlight = 0;
                RenderChoiceLocked();
                break;
            case ConsoleKey.End:
                _choiceHighlight = count - 1;
                RenderChoiceLocked();
                break;
            default:
                if (key.KeyChar is >= '1' and <= '9')
                {
                    var idx = key.KeyChar - '1';
                    if (idx < count)
                    {
                        if (_choiceMulti && idx < _choiceOptions.Count)
                        {
                            if (!_choiceSelected.Add(idx))
                                _choiceSelected.Remove(idx);
                            RenderChoiceLocked();
                        }
                        else
                        {
                            _choiceTcs?.TrySetResult(idx >= _choiceOptions.Count
                                ? ChoiceResult.Discuss()
                                : ChoiceResult.Ok(new[] { idx }));
                        }
                    }
                }
                break;
        }
    }

    // ------------------------------------------------------------------
    // 命令建议（输入首字符为 '/' 时弹出候选列表）
    // ------------------------------------------------------------------

    /// <summary>
    /// 命令建议的按键路由。返回 true 表示按键已被建议消费（无需继续编辑/提交）。
    /// 只在“不满足纯命令行条件却仍残留空列表”等边缘下返回 false，让常规编辑路径接管。
    /// </summary>
    private static bool RouteSuggestionSpecialKey(ConsoleKeyInfo key)
    {
        if (_suggestions is null || _suggestions.Count == 0)
            return false;

        switch (key.Key)
        {
            case ConsoleKey.UpArrow:
                _suggestionHighlight = (_suggestionHighlight - 1 + _suggestions.Count) % _suggestions.Count;
                return true; // 高亮移动后的重绘由各调用方负责（转义路径/普通键路径）
            case ConsoleKey.DownArrow:
                _suggestionHighlight = (_suggestionHighlight + 1) % _suggestions.Count;
                return true;
            case ConsoleKey.Tab:
                AcceptSuggestion(submitNow: false); // 只回填命令名，继续编辑
                return true;
            case ConsoleKey.Enter:
                AcceptSuggestion(submitNow: true);  // 回填并提交
                return true;
            default:
                return false;
        }
    }

    /// <summary>用当前输入决定最终命令文本（用户已带参数则原样；否则取高亮命令名）。</summary>
    private static string ConfirmCommand()
    {
        var pick = _suggestions![_suggestionHighlight];
        var input = _buffer.Input;
        return input == pick.Command || input.StartsWith(pick.Command + " ", StringComparison.OrdinalIgnoreCase)
            ? input
            : pick.Command;
    }

    /// <summary>
    /// 接受当前高亮命令。行为：
    ///  - 用户已在命令后手动输入参数（如 /learn 网络知识 内容）→ 保留原输入；
    ///  - 否则把输入栏替换为命令名（/skills、/help 等无参命令直接选中；有参命令如 /resume
    ///    仅填命令名，不预设占位参数，避免把 `&lt;会话ID&gt;` 当作真实输入提交）；
    ///  - submitNow=true（Enter）整条排队提交；false（Tab）只回填输入栏供继续编辑。
    /// </summary>
    private static void AcceptSuggestion(bool submitNow)
    {
        if (_suggestions is null || _suggestions.Count == 0) return;
        var text = ConfirmCommand();
        // 提交路径直接清空输入缓冲（等同行发送），栏体恢复空输入待打字；
        // Tab 路径保留补全结果供继续编辑。
        _buffer.ReplaceInput(submitNow ? "" : text);
        DismissSuggestions();
        if (submitNow && text.Length > 0)
        {
            EchoSubmittedLocked(text); // 与普通回车提交一致：回显到滚动区
            _submit?.Writer.TryWrite(text);
            RecordHistory(text); // 与普通回车提交一致：用候选提交的命令也进历史
            _prefillActive = false;
            _prefillText = "";
        }
        else if (!submitNow)
        {
            // Tab 只回填命令名供继续编辑：输入框已不是原推荐文本
            _prefillActive = false;
            _prefillText = "";
        }
    }

    /// <summary>
    /// ↑/↓ 历史回看（调用方须持有 <see cref="_lock"/>）。命令候选/选项模态激活时不接管。
    /// 返回 true 表示按键已被历史消费。到顶/未在浏览时也返回 true——方向上键在输入栏里
    /// 本来没有编辑语义，消费掉可避免落到其它分支。
    /// </summary>
    private static bool TryHistoryKeyLocked(ConsoleKey key)
    {
        if (_history is null || _history.Entries.Count == 0) return false;
        if (_suggestions is not null || _choiceOptions is not null) return false;

        if (key == ConsoleKey.UpArrow)
        {
            var text = _history.Previous(_buffer.Input);
            if (text is not null) _buffer.ReplaceInput(text);
            return true;
        }
        if (key == ConsoleKey.DownArrow)
        {
            var text = _history.Next();
            if (text is not null) _buffer.ReplaceInput(text);
            return true;
        }
        return false;
    }

    /// <summary>提交成功后记录历史并落盘（相邻重复/空白不入库）。</summary>
    private static void RecordHistory(string text)
    {
        if (_history is null) return;
        if (_history.Add(text)) _history.Save(_historyPath);
    }

    // ------------------------------------------------------------------
    // 反向搜索（Ctrl+R）
    // ------------------------------------------------------------------

    /// <summary>
    /// Ctrl+R 反向搜索的按键路由（调用方须持有 <see cref="_lock"/>）。返回 true 表示按键已被搜索消费。
    ///  - 未激活时按 Ctrl+R：从最新历史开始搜；已激活时再按：跳到更旧的命中；
    ///  - 搜索中：字符进查询串、Backspace 回退、Enter 接受（保留在输入框供继续编辑）、Esc 取消恢复草稿；
    ///  - 其它控制键（方向键等）：结束搜索（保留命中）后交回常规路径。
    /// </summary>
    private static bool TryHistorySearchKeyLocked(ConsoleKeyInfo key)
    {
        var isCtrlR = key.Key == ConsoleKey.R && key.Modifiers.HasFlag(ConsoleModifiers.Control);
        if (isCtrlR)
        {
            if (!_search.Active)
            {
                if (_history is null || _history.Entries.Count == 0) return true; // 无历史：吞掉
                DismissSuggestions(); // 搜索与命令候选互斥
                _prefillActive = false; // 开始检索历史即视为编辑，不再提供「Esc 清空推荐」
                _prefillText = "";
                _history.Reset();
                _search.Open(_history.Entries, _buffer.Input);
            }
            else
            {
                _search.Next();
            }
            ApplySearchMatchLocked();
            RenderBarLocked();
            RenderSearchLocked();
            return true;
        }

        if (!_search.Active) return false;

        switch (key.Key)
        {
            case ConsoleKey.Enter:
                EndHistorySearchLocked();
                RenderBarLocked();
                return true;
            case ConsoleKey.Escape:
                CancelHistorySearchLocked();
                return true;
            case ConsoleKey.Backspace:
                _search.Backspace();
                ApplySearchMatchLocked();
                RenderBarLocked();
                RenderSearchLocked();
                return true;
            default:
                if (!char.IsControl(key.KeyChar))
                {
                    _search.AppendChar(key.KeyChar);
                    ApplySearchMatchLocked();
                    RenderBarLocked();
                    RenderSearchLocked();
                    return true;
                }
                EndHistorySearchLocked();
                return false;
        }
    }

    /// <summary>把命中整体放进输入框（无命中原样不动）；搜索是「插入内容」，顺带回到插入态。</summary>
    private static void ApplySearchMatchLocked()
    {
        if (_search.Match is null) return;
        _buffer.ReplaceInput(_search.Match);
        _vim.EnterInsert();
    }

    /// <summary>接受搜索：保留当前输入框内容（命中已在里面），只关掉提示行。</summary>
    private static void EndHistorySearchLocked()
    {
        _search.Accept();
        ClearSearchOverlayLocked();
    }

    /// <summary>取消搜索：恢复开始搜索前的草稿并重绘。</summary>
    private static void CancelHistorySearchLocked()
    {
        var draft = _search.Cancel();
        _buffer.ReplaceInput(draft);
        ClearSearchOverlayLocked();
        RenderBarLocked();
    }

    /// <summary>在栏体上边框正上方画一行搜索提示（查询串 + 命中；无命中显示「无匹配」）。</summary>
    private static void RenderSearchLocked()
    {
        try
        {
            if (!_search.Active || _barTop <= 1) return;
            var w = Console.WindowWidth;
            var match = _search.Match is null ? "无匹配" : _search.Match.Replace("\n", "⏎");
            var line = $"(反向搜索)'{_search.Query}': {match}";
            var hint = "  Ctrl+R 上一条 · Enter 接受 · Esc 取消";
            var text = FitOverlayLine(line + hint, Math.Max(0, w - 1));
            var row = _barTop - 1;
            _searchTop = row;
            _stdout?.Write($"\x1b[{row};1H\x1b[33m{text}\x1b[0m");
        }
        catch { }
    }

    /// <summary>清空搜索提示行。</summary>
    private static void ClearSearchOverlayLocked()
    {
        try
        {
            if (_searchTop <= 0 || !_active) { _searchTop = 0; return; }
            var w = Console.WindowWidth;
            if (_searchTop < _barTop)
                _stdout?.Write($"\x1b[{_searchTop};1H{new string(' ', Math.Max(0, w - 1))}");
            _searchTop = 0;
        }
        catch { _searchTop = 0; }
    }

    // ------------------------------------------------------------------
    // 应用内回滚（PageUp/PageDown / SGR 鼠标滚轮）
    // ------------------------------------------------------------------

    /// <summary>一页翻多少行：滚动区可见行数少留 1 行做重叠，方便对上文。</summary>
    private static int PageRowsLocked() => Math.Max(1, _regionBottom - 1);

    /// <summary>
    /// 普通按键路径的回滚路由（调用方须持有 _lock）：PageUp/PageDown 翻页并返回 true；
    /// 有鼠标选区时任意按键先取消选区（本次按键不连带退出历史视图）；
    /// 正在翻阅历史时遇到其它按键 → 先回到实时视图并返回 false，让按键继续按原语义处理。
    /// </summary>
    private static bool HandleScrollKeyLocked(ConsoleKeyInfo key)
    {
        if (_fullscreen && key.Key is (ConsoleKey.PageUp or ConsoleKey.PageDown))
        {
            ScrollByRowsLocked(key.Key == ConsoleKey.PageUp ? -PageRowsLocked() : PageRowsLocked());
            return true;
        }
        var hadSelection = _selecting || _hasSelection;
        if (hadSelection)
        {
            ClearSelectionLocked();
            RefreshAfterSelectionClearedLocked();
            if (key.Key == ConsoleKey.Escape) return true;
        }
        if (_scrollTop < 0) return false;
        if (hadSelection) return false; // 本次按键只用于取消选区，保留当前历史视图
        ExitScrollToLiveLocked();
        return false;
    }

    /// <summary>
    /// 按 delta 行滚动历史视窗（delta &lt; 0 向上看更早、&gt; 0 向下看更新）。
    /// 到最底自动回到实时视图。调用方须持有 _lock。
    /// </summary>
    private static void ScrollByRowsLocked(int delta)
    {
        if (!_active || !_fullscreen) return;
        try
        {
            // 滚轮/翻页即离开选区（滚动后原坐标已不在同一屏，保留高亮只会误导）。
            var hadSelection = _selecting || _hasSelection;
            if (hadSelection) ClearSelectionLocked();
            var w = SafeWindowWidth();
            var rows = _scrollback.BuildRowsWithLines(w);
            var next = NextScrollTop(_scrollTop, delta, rows.Count, Math.Max(1, _regionBottom));
            if (next == _scrollTop)
            {
                // 内容不足一屏滚不动：至少把下边框从「拖选」提示恢复过来
                if (hadSelection) RenderScrollHintLocked();
                return;
            }
            _scrollTop = next;
            if (next < 0)
            {
                _scrollHasNew = false;
                RenderLiveViewLocked();
            }
            else
            {
                RenderScrollViewLocked();
            }
        }
        catch { }
    }

    /// <summary>
    /// 滚动位置纯函数（供 E2E）：scrollTop = -1 表示实时视图；delta 是加到「视窗首行」上的有符号行数
    /// （负数向更早翻、正数向更新翻）。内容不足一屏返回 -1；翻到最底返回 -1（实时视图）。
    /// </summary>
    internal static int NextScrollTop(int scrollTop, int delta, int totalRows, int regionRows)
    {
        var maxTop = Math.Max(0, Math.Max(0, totalRows) - Math.Max(1, regionRows));
        if (maxTop <= 0) return -1;
        var current = scrollTop >= 0 ? Math.Min(scrollTop, maxTop) : maxTop;
        var next = Math.Clamp(current + delta, 0, maxTop);
        return next >= maxTop ? -1 : next;
    }

    /// <summary>把历史视窗画到滚动区域（整区重绘，行内截断到 w-1 防止折行滚屏），并刷新下边框提示。</summary>
    private static void RenderScrollViewLocked()
    {
        try
        {
            if (!_active || _scrollTop < 0) return;
            var w = SafeWindowWidth();
            var rows = _scrollback.BuildRowsWithLines(w);
            var regionRows = Math.Max(1, _regionBottom);
            var maxTop = Math.Max(0, rows.Count - regionRows);
            var top = Math.Clamp(_scrollTop, 0, maxTop);
            _scrollTop = top;
            var sb = new StringBuilder(WrapOff);
            for (var i = 0; i < regionRows; i++)
            {
                var abs = top + i;
                var text = abs < rows.Count ? rows[abs].Text : "";
                if (_hasSelection && abs < rows.Count) text = ApplySelectionHighlightLocked(text, abs);
                // 行尾补 reset：截断可能落在颜色生效区间内，避免残留颜色串到下一行/下边框。
                sb.Append($"\x1b[{i + 1};1H\x1b[2K{TruncateToWidth(text, Math.Max(0, w - 1))}\x1b[0m");
            }
            sb.Append(WrapOn);
            _stdout?.Write(sb.ToString());
            RenderScrollHintLocked();
        }
        catch { }
    }

    /// <summary>回到实时视图：按最近内容重绘整个滚动区域，光标放回实时行尾，再重绘栏体（恢复常规下边框提示）。</summary>
    private static void RenderLiveViewLocked()
    {
        try
        {
            if (!_active) return;
            var w = SafeWindowWidth();
            var rows = _scrollback.BuildRowsWithLines(w);
            var regionRows = Math.Max(1, _regionBottom);
            var start = Math.Max(0, rows.Count - regionRows);
            var sb = new StringBuilder(WrapOff);
            for (var i = 0; i < regionRows; i++)
            {
                var abs = start + i;
                var text = abs < rows.Count ? rows[abs].Text : "";
                if (_hasSelection && abs < rows.Count) text = ApplySelectionHighlightLocked(text, abs);
                sb.Append($"\x1b[{i + 1};1H\x1b[2K{TruncateToWidth(text, Math.Max(0, w - 1))}\x1b[0m");
            }
            var lastRow = Math.Max(1, Math.Min(regionRows, rows.Count - start));
            var col = ScrollCursorColumn(_scrollback.CurrentDisplayWidth, w);
            sb.Append($"\x1b[?25h\x1b[{lastRow};{col + 1}H");
            sb.Append(WrapOn);
            _stdout?.Write(sb.ToString());
            RenderBarLocked();
        }
        catch { }
    }

    /// <summary>退出翻阅历史回到实时视图（已处于实时视图时无操作）。调用方须持有 _lock。</summary>
    private static void ExitScrollToLiveLocked()
    {
        if (_scrollTop < 0) return;
        _scrollTop = -1;
        _scrollHasNew = false;
        RenderLiveViewLocked();
    }

    /// <summary>只重绘下边框与信息行并把光标放回输入插入符（滚动区不动）。</summary>
    private static void RenderScrollHintLocked()
    {
        try
        {
            if (!_active || _barBottom <= 0) return;
            var w = SafeWindowWidth();
            var border = BuildBottomBorder(w, null);
            // 最后一行写满整行时必须关自动换行：个别终端把提示里的字符按双列渲染，
            // 折行会把整屏向上顶一行，连续滚动时留下多份「PgUp/PgDn」提示。
            var sb = new StringBuilder(WrapOff);
            sb.Append($"\x1b[{_barBottom};1H\x1b[90m{border}\x1b[0m");
            if (_infoRow > 0)
                sb.Append($"\x1b[{_infoRow};1H\x1b[2K{BuildInfoLineLocked(w)}");
            sb.Append(WrapOn);
            _stdout?.Write(sb.ToString());
            if (_caretRow > 0)
                _stdout?.Write($"\x1b[?25h\x1b[{_caretRow};{Math.Max(1, _caretCol)}H");
        }
        catch { }
    }

    /// <summary>只重绘信息行并把光标放回输入插入符（SetInfoBar 高频调用，避免整栏重绘闪烁）。</summary>
    private static void RenderInfoRowLocked()
    {
        try
        {
            if (!_active || _infoRow <= 0) return;
            var w = SafeWindowWidth();
            _stdout?.Write($"{WrapOff}\x1b[{_infoRow};1H\x1b[2K{BuildInfoLineLocked(w)}{WrapOn}");
            if (_caretRow > 0)
                _stdout?.Write($"\x1b[?25h\x1b[{_caretRow};{Math.Max(1, _caretCol)}H");
        }
        catch { }
    }

    /// <summary>
    /// 信息行渲染（暗灰统计 + 右对齐暗青提示）。纯展示，不进对话历史。
    /// 统计为空且无提示时返回空串（整行清空）。
    /// </summary>
    private static string BuildInfoLineLocked(int width)
    {
        // 左右各留 InfoSideMargin 列；用 dim（SGR 2）+ 灰色模拟「更小更淡」的视觉层级
        // （终端是等宽单字号，无法真正改变某一行字号）。
        var inner = Math.Max(1, width - InfoSideMargin * 2);
        var line = InfoBarFormatter.Build(_infoData ?? EmptyInfo, inner + 1, InfoHintLocked());
        if (line.Text.Length == 0) return "";
        var sb = new StringBuilder();
        sb.Append(new string(' ', InfoSideMargin));
        sb.Append("\x1b[2;90m").Append(line.Stats).Append(line.Gap).Append("\x1b[0m");
        if (line.HasHint)
            sb.Append("\x1b[2;36m").Append(line.Hint).Append("\x1b[0m");
        return sb.ToString();
    }

    /// <summary>
    /// 下边框翻页提示文案（纯函数，供 E2E）。
    /// 注意：这里只用 ASCII 与「按 2 列计」的中文/全角标点，不能出现 ·（U+00B7）这类
    /// East-Asian Ambiguous 字符——中文 Windows 终端会按双列渲染，导致整行超宽折行滚屏。
    /// </summary>
    internal static string BuildScrollHint(bool hasNew)
        => hasNew ? "PgUp/PgDn 翻页，Esc 回到最新，有新输出" : "PgUp/PgDn 翻页，Esc 回到最新";

    /// <summary>
    /// 信息行当前该显示的提示（调用方须持有 _lock）：拖选/已选中优先于翻页与忙碌提示。
    /// </summary>
    private static string? InfoHintLocked()
    {
        if (_selecting) return BuildSelectionHint(true, null);
        if (_hasSelection) return BuildSelectionHint(false, _selStatus);
        if (_scrollTop >= 0) return BuildScrollHint(_scrollHasNew);
        if (ShouldShowPrefill(_prefillActive, _buffer.Input, _prefillText)) return "Tab 接受，Enter 发送";
        if (_busy)
            return _queued.Count > 0 ? $"Ctrl+C 中断 | 已排队 {_queued.Count} 条" : "Ctrl+C 中断";
        return null;
    }

    /// <summary>
    /// 拖选状态提示文案（纯函数，供 E2E）：拖动中提示松开复制；有选区时显示复制结果；
    /// 与 BuildScrollHint 同一约束——只用 ASCII 与 IsWide 双宽字符，不能出现 ·/… 等歧义宽度字符。
    /// </summary>
    internal static string BuildSelectionHint(bool selecting, string? status)
        => selecting
            ? "拖选复制中，松开鼠标复制，Esc 取消"
            : !string.IsNullOrEmpty(status) ? status! : "已选中文本，Esc 取消";

    /// <summary>
    /// 解析 SGR 鼠标序列 <c>ESC[&lt;b;x;yM</c>（纯函数，供 E2E）。返回按钮号与坐标；
    /// 不是 SGR 鼠标序列返回 false。
    /// </summary>
    internal static bool TryParseSgrMouse(string? seq, out int button, out int col, out int row)
    {
        button = 0; col = 0; row = 0;
        if (string.IsNullOrEmpty(seq) || seq.Length < 6) return false;
        if (!seq.StartsWith("[<", StringComparison.Ordinal)) return false;
        if (seq[^1] is not ('M' or 'm')) return false;
        var parts = seq[2..^1].Split(';');
        if (parts.Length != 3) return false;
        if (!int.TryParse(parts[0], out var b) || !int.TryParse(parts[1], out var x) || !int.TryParse(parts[2], out var y))
            return false;
        if (b < 0 || x < 0 || y < 0) return false;
        button = b; col = x; row = y;
        return true;
    }

    /// <summary>
    /// SGR 鼠标事件是否是「右键按下」——全屏时开启了鼠标上报（?1000h / ?1002h / ?1006h），
    /// 终端自身的右键粘贴不会再触发，需要把它映射成粘贴（纯函数，供 E2E）。
    /// 只认右键按下（final 'M'）；按住拖动（0x20 位移位）与释放（final 'm'）不算。
    /// </summary>
    internal static bool IsRightClickPasteEvent(string? seq)
        => TryParseSgrMouse(seq, out var button, out _, out _)
           && seq![^1] == 'M'
           && (button & 0x20) == 0   // 拖动/移动
           && (button & 0x40) == 0   // 滚轮
           && (button & 0x03) == 2;  // 右键

    /// <summary>
    /// 右键按下时是否执行粘贴（纯函数，供 E2E）：**有选区时只取消选区、不粘贴**——
    /// 刚拖选复制完就右击，剪贴板里正是刚选中的内容，直接粘贴会把输入框灌满误内容。
    /// </summary>
    internal static bool ShouldPasteOnRightClick(bool selecting, bool hasSelection)
        => !selecting && !hasSelection;

    /// <summary>
    /// 处理一条 SGR 鼠标事件：滚轮（0x40 位）上下翻历史；右键按下粘贴（有选区时只取消选区）；
    /// **左键按下开始拖选、按住移动扩展选区、松开复制到剪贴板**（?1002 提供按住移动事件）。
    /// 调用方须持有 _lock；返回是否已消费。
    /// </summary>
    private static bool HandleMouseEventLocked(string seq)
    {
        if (!_fullscreen) return false;
        if (!TryParseSgrMouse(seq, out var button, out var col, out var row)) return false;

        var isRelease = seq[^1] == 'm';
        var isMotion = (button & 0x20) != 0;   // ?1002 按住拖动
        var isWheel = (button & 0x40) != 0;

        if (isWheel)                           // 滚轮
        {
            if (isRelease) return false;       // 释放事件不滚
            var down = (button & 0x03) == 1;
            ScrollByRowsLocked(down ? WheelRows : -WheelRows);
            return true;
        }

        if (IsRightClickPasteEvent(seq))       // 右键按下 → 粘贴；有选区时只取消选区（避免刚复制就被灌进输入框）
        {
            if (!ShouldPasteOnRightClick(_selecting, _hasSelection))
            {
                ClearSelectionLocked();
                RefreshAfterSelectionClearedLocked();
                return true;
            }
            if (TryPasteClipboardLocked())
            {
                _prefillActive = false;
                _prefillText = "";
                RenderInputWithSuggestions();
            }
            return true;
        }

        var isLeft = (button & 0x03) == 0;
        if (isLeft && !isMotion && !isRelease)
        {
            BeginSelectionLocked(col, row);
            return true;
        }
        if (_selecting && isMotion)
        {
            ExtendSelectionLocked(col, row);
            return true;
        }
        if (_selecting && isRelease)
        {
            FinishSelectionLocked();
            return true;
        }

        return false;                          // 中键/其它移动与释放：吞掉
    }

    // ------------------------------------------------------------------
    // 鼠标拖选复制（全屏模式）
    // ------------------------------------------------------------------

    /// <summary>
    /// 左键按下：冻结当前视窗并记录选区起点。位置用「可视行绝对行号 + 0 基显示列」，
    /// 这样拖选期间新输出只进滚动缓冲、画面不会抖，选区也不会因内容增长而漂移。
    /// </summary>
    private static void BeginSelectionLocked(int screenCol, int screenRow)
    {
        try
        {
            if (!_active || !_fullscreen) return;
            if (screenRow < 1 || screenRow > Math.Max(1, _regionBottom)) return;
            var w = SafeWindowWidth();
            var rows = _scrollback.BuildRowsWithLines(w);
            var regionRows = Math.Max(1, _regionBottom);
            var maxTop = Math.Max(0, rows.Count - regionRows);
            // 实时视图取「最新一屏」首行；已在翻阅历史则沿用当前视窗首行。
            var top = _scrollTop >= 0 ? Math.Clamp(_scrollTop, 0, maxTop) : maxTop;
            _selFromLive = _scrollTop < 0;
            _scrollTop = top; // 即使内容不足一屏（top=0）也进入冻结态，拖选期间来新输出不会改写画面
            _scrollHasNew = false;
            var abs = Math.Clamp(top + screenRow - 1, 0, Math.Max(0, rows.Count - 1));
            _selecting = true;
            _hasSelection = true;
            _selStatus = null;
            _selAnchorRow = abs;
            _selAnchorCol = Math.Max(0, screenCol - 1);
            _selEndRow = abs;
            _selEndCol = Math.Max(0, screenCol - 1);
            RenderScrollViewLocked();
        }
        catch { }
    }

    /// <summary>拖动扩展选区：终点超出滚动区域时贴边，继续拖可选中更多行。</summary>
    private static void ExtendSelectionLocked(int screenCol, int screenRow)
    {
        if (!_selecting) return;
        try
        {
            var w = SafeWindowWidth();
            var rows = _scrollback.BuildRowsWithLines(w);
            var regionRows = Math.Max(1, _regionBottom);
            var maxTop = Math.Max(0, rows.Count - regionRows);
            var top = Math.Clamp(_scrollTop >= 0 ? _scrollTop : maxTop, 0, maxTop);
            var regionRow = Math.Clamp(screenRow, 1, Math.Max(1, _regionBottom));
            _selEndRow = Math.Clamp(top + regionRow - 1, 0, Math.Max(0, rows.Count - 1));
            _selEndCol = Math.Max(0, screenCol - 1);
            RenderScrollViewLocked();
        }
        catch { }
    }

    /// <summary>左键松开：提取选区文本写入剪贴板，保留高亮并在下边框显示结果。</summary>
    private static void FinishSelectionLocked()
    {
        if (!_selecting) return;
        _selecting = false;
        try
        {
            // 单击（按下后没有拖动）不算选区：恢复按下前的视图，避免误复制一个字符
            if (_selAnchorRow == _selEndRow && _selAnchorCol == _selEndCol)
            {
                var wasLive = _selFromLive;
                _selFromLive = false;
                ClearSelectionLocked();
                if (wasLive) _scrollTop = -1;
                if (_scrollTop >= 0) RenderScrollViewLocked();
                else RenderLiveViewLocked();
                return;
            }

            var text = GetSelectionTextLocked();
            if (string.IsNullOrEmpty(text))
            {
                _hasSelection = false;
                _selStatus = "未选中文本";
            }
            else
            {
                var result = ClipboardText.TryWrite(text);
                _selStatus = result.Success
                    ? $"已复制 {text.Length:N0} 字符到剪贴板，Esc 取消"
                    : $"复制失败：{result.Message}";
            }
            RenderScrollViewLocked();
        }
        catch { }
    }

    /// <summary>清空选区状态（不动滚动位置，也不动 _selFromLive——由 RefreshAfterSelectionClearedLocked 消费）。</summary>
    private static void ClearSelectionLocked()
    {
        _selecting = false;
        _hasSelection = false;
        _selAnchorRow = -1;
        _selAnchorCol = 0;
        _selEndRow = -1;
        _selEndCol = 0;
        _selStatus = null;
    }

    /// <summary>
    /// 取消选区后重绘当前视图：若按下前是实时视图（_selFromLive）就恢复实时跟随——否则拖选完会
    /// 留在「翻页态」，新输出只提示不显示；若本来就在翻阅历史则保持当前页（内容不足一屏时回实时）。
    /// </summary>
    private static void RefreshAfterSelectionClearedLocked()
    {
        var wasLive = _selFromLive;
        _selFromLive = false;
        if (wasLive)
        {
            _scrollTop = -1;
        }
        else if (_scrollTop == 0)
        {
            try
            {
                var rows = _scrollback.BuildRowsWithLines(SafeWindowWidth());
                if (rows.Count <= Math.Max(1, _regionBottom)) _scrollTop = -1;
            }
            catch { }
        }
        if (_scrollTop >= 0) RenderScrollViewLocked();
        else RenderLiveViewLocked();
    }

    /// <summary>当前选区的纯文本（按逻辑行还原换行：同一逻辑行的折行直接拼接）。</summary>
    private static string GetSelectionTextLocked()
    {
        var rows = _scrollback.BuildRowsWithLines(SafeWindowWidth());
        NormalizeSelectionLocked(out var startRow, out var startCol, out var endRow, out var endCol);
        return ExtractSelectionText(rows, startRow, startCol, endRow, endCol);
    }

    /// <summary>把锚点/终点规范成「从上到下、从左到右」（反向拖选会自动交换）。</summary>
    private static void NormalizeSelectionLocked(out int startRow, out int startCol, out int endRow, out int endCol)
    {
        var aRow = _selAnchorRow;
        var aCol = _selAnchorCol;
        var bRow = _selEndRow;
        var bCol = _selEndCol;
        if (aRow > bRow || (aRow == bRow && aCol > bCol))
        {
            (aRow, bRow) = (bRow, aRow);
            (aCol, bCol) = (bCol, aCol);
        }
        startRow = aRow;
        startCol = aCol;
        endRow = bRow;
        endCol = bCol;
    }

    /// <summary>给一条可视行加上选区反显（只影响显示，ANSI 颜色序列原样保留）。</summary>
    private static string ApplySelectionHighlightLocked(string text, int absoluteRow)
    {
        if (!_hasSelection) return text;
        NormalizeSelectionLocked(out var startRow, out var startCol, out var endRow, out var endCol);
        if (absoluteRow < startRow || absoluteRow > endRow) return text;
        var from = absoluteRow == startRow ? startCol : 0;
        var to = absoluteRow == endRow ? endCol : int.MaxValue;
        return HighlightSelection(text, from, to);
    }

    /// <summary>
    /// 把（含 ANSI 的）一行按显示列区间加上反显（纯函数，供 E2E）：startCol/endCol 都是 0 基显示列，
    /// 且 endCol 指向的字符也包含在选区内；双宽字符只要与区间相交就整体选中。
    /// </summary>
    internal static string HighlightSelection(string? text, int startCol, int endCol)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var plain = ScrollbackBuffer.StripAnsi(text);
        var (selStart, selEnd) = ColumnToCharRange(plain, startCol, endCol);
        if (selEnd <= selStart) return text!;

        var sb = new StringBuilder(text!.Length + 16);
        var charIndex = 0;
        var inSelection = false;
        for (var i = 0; i < text.Length;)
        {
            if (text[i] == '\x1b')
            {
                var len = ScrollbackBuffer.AnsiSequenceLength(text, i);
                if (len <= 0) { i++; continue; }
                var seq = text.Substring(i, len);
                sb.Append(seq);
                // 选区内遇到任意 SGR：重新声明反显，防止被颜色/重置序列打断
                if (inSelection && seq[^1] == 'm') sb.Append("\x1b[7m");
                i += len;
                continue;
            }
            var selected = charIndex >= selStart && charIndex < selEnd;
            if (selected && !inSelection) { sb.Append("\x1b[7m"); inSelection = true; }
            else if (!selected && inSelection) { sb.Append("\x1b[27m"); inSelection = false; }
            sb.Append(text[i]);
            charIndex++;
            i++;
        }
        if (inSelection) sb.Append("\x1b[27m");
        return sb.ToString();
    }

    /// <summary>
    /// 显示列区间 → 字符下标半开区间（纯函数，供 E2E）。CJK 按 2 列；startCol/endCol 都包含
    /// （endCol 指向的字符会被选中）；反向区间自动交换；空文本/越界返回 (0,0)。
    /// </summary>
    internal static (int Start, int End) ColumnToCharRange(string? plainText, int startCol, int endCol)
    {
        var text = plainText ?? "";
        if (startCol < 0) startCol = 0;
        if (endCol < 0) endCol = 0;
        if (endCol < startCol) (startCol, endCol) = (endCol, startCol);

        var start = -1;
        var end = -1;
        var col = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var cw = IsWide(text[i]) ? 2 : 1;
            var charStart = col;
            var charEnd = col + cw - 1; // inclusive
            if (charStart <= endCol && charEnd >= startCol)
            {
                if (start < 0) start = i;
                end = i + 1;
            }
            col += cw;
        }
        return start < 0 ? (0, 0) : (start, end);
    }

    /// <summary>
    /// 从可视行列表提取选区文本（纯函数，供 E2E）：同一逻辑行折出的多条可视行直接拼接，
    /// 不同逻辑行之间插入换行；ANSI 序列剥离；反向选区自动交换。
    /// </summary>
    internal static string ExtractSelectionText(
        IReadOnlyList<ScrollbackBuffer.VisualRow> rows,
        int startRow, int startCol, int endRow, int endCol)
    {
        if (rows is null || rows.Count == 0) return "";
        startRow = Math.Clamp(startRow, 0, rows.Count - 1);
        endRow = Math.Clamp(endRow, 0, rows.Count - 1);
        if (startRow > endRow || (startRow == endRow && startCol > endCol))
        {
            (startRow, endRow) = (endRow, startRow);
            (startCol, endCol) = (endCol, startCol);
        }

        var sb = new StringBuilder();
        for (var r = startRow; r <= endRow; r++)
        {
            var plain = ScrollbackBuffer.StripAnsi(rows[r].Text);
            var from = r == startRow ? startCol : 0;
            var to = r == endRow ? endCol : int.MaxValue;
            var (s, e) = ColumnToCharRange(plain, from, to);
            // 同一逻辑行折出来的可视行之间不能插换行（那会把一句话拆成两段）
            var sameLogical = r > startRow && rows[r].LineIndex == rows[r - 1].LineIndex;
            if (r > startRow && !sameLogical) sb.Append('\n');
            if (e > s) sb.Append(plain[s..e]);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 当前行写完后光标应处的列（0 基，纯函数供 E2E）：按显示宽度对窗口宽度取模；
    /// 空行/宽度为 0 回到行首，正好写满一行时贴最后一列（重绘用 w-1 截断，避免折行滚屏）。
    /// </summary>
    internal static int ScrollCursorColumn(int currentLineWidth, int windowWidth)
    {
        if (windowWidth <= 1) return 0;
        if (currentLineWidth <= 0) return 0;
        var col = ((currentLineWidth - 1) % windowWidth) + 1;
        return Math.Min(windowWidth - 1, col);
    }

    /// <summary>
    /// 在旧滚动区域内上滚指定行数（把 LF 写到区域底行触发 DECSTBM 滚动）：
    /// 栏体向上扩展（如忙碌时预留排队区）前调用，避免新占用的底行上已有输出被覆盖。
    /// </summary>
    private static void ScrollRegionUpLocked(int regionBottom, int lines)
    {
        try
        {
            if (regionBottom <= 0 || lines <= 0) return;
            var sb = new StringBuilder();
            sb.Append($"\x1b[{regionBottom};1H");
            sb.Append(new string('\n', lines));
            _stdout?.Write(sb.ToString());
        }
        catch { }
    }

    /// <summary>抹掉从 startRow 起 count 行（栏体高度变化后清理旧栏体区域）。调用方须持有 _lock。</summary>
    private static void ClearLinesLocked(int startRow, int count, int width)
    {
        try
        {
            if (startRow <= 0 || count <= 0) return;
            var sb = new StringBuilder();
            for (var i = 0; i < count; i++)
                sb.Append($"\x1b[{startRow + i};1H{new string(' ', Math.Max(0, width))}");
            _stdout?.Write(sb.ToString());
        }
        catch { }
    }

    /// <summary>
    /// 按显示宽度截断（CJK 按 2 列、ANSI 序列不占列且整段保留），避免提示行/回滚行折行盖住栏体。
    /// 回滚行里带 SGR 颜色序列，不能用逐字符计数（会把转义字节当列宽、还可能切出半条序列）。
    /// </summary>
    private static string TruncateToWidth(string text, int maxWidth)
        => ScrollbackBuffer.TruncateToWidth(text, maxWidth);

    /// <summary>
    /// 覆盖层单行格式化（纯函数，供 E2E 断言）：按显示宽度裁剪到 maxWidth 并补齐空格，
    /// 保证写入终端的覆盖行恰好 maxWidth 列、不会折行把视口推出内容区。
    /// 选项提示/命令候选/反向搜索提示都走这里，避免「窄窗口下提示行折行 → 输入框消失」。
    /// </summary>
    internal static string FitOverlayLine(string text, int maxWidth)
    {
        if (maxWidth <= 0) return "";
        var clipped = TruncateToWidth(text, maxWidth);
        return clipped + new string(' ', Math.Max(0, maxWidth - DisplayWidth(clipped)));
    }

    /// <summary>关闭命令建议：清空残留覆盖行 + 状态，恢复纯输入栏渲染。</summary>
    private static void DismissSuggestions()
    {
        ClearSuggestionOverlay();
        _suggestions = null;
        _suggestionHighlight = 0;
        RenderBarLocked();
    }

    /// <summary>输入变更后刷新渲染：重算候选 + 重置高亮 + 渲染栏体与候选（或仅栏体）。</summary>
    private static void RenderInputWithSuggestions()
    {
        // 先清空上次绘制的覆盖行：候选可能因输入变长而缩短/消失，残留行必须抹掉
        ClearSuggestionOverlay();
        // 根据当前输入实时重算候选：纯命令行（不含换行）且首字符为 '/' 才有候选；
        // 无匹配时置 null，保证外部 _suggestions != null 判断在“无候选”下为 false（方向键可正常编辑）。
        var matches = InputBuffer.MatchCommands(_buffer.Input);
        _suggestions = matches.Count > 0 ? matches : null;
        _suggestionHighlight = 0;
        RenderBarLocked();
        if (_suggestions is not null)
            RenderSuggestionsLocked();
    }

    /// <summary>重绘候选列表（输入未变、仅高亮移动时调用；不重算候选、不重置高亮）。</summary>
    private static void RenderSuggestionsLocked()
    {
        try
        {
            if (_suggestions is null || _suggestions.Count == 0) return;
            var w = Console.WindowWidth;
            if (_barTop <= 3) return; // 栏体尚未布局/窗口过小：不画候选（否则会画进栏体或第 1 行）
            // 候选列表显示在栏体上边框正上方，向上展开（最多显示前 8 条，且不能越过栏体上方的分隔行）
            var count = Math.Min(_suggestions.Count, Math.Min(8, _barTop - 3));
            if (count <= 0) return;
            var start = Math.Max(1, _barTop - 2 - count);
            _suggestionTop = start;

            // 提示行与候选行同样要按显示宽度截断：窄窗口下整行写入会折行并推动视口滚动。
            var sb = new StringBuilder();
            sb.Append($"\x1b[{_barTop - 1};1H\x1b[90m{new string('─', Math.Max(0, w - 2))}\x1b[0m");
            sb.Append($"\x1b[{start};1H\x1b[90m{FitOverlayLine("// 命令候选（↑↓ 选择，Tab 补全，Enter 执行，Esc 关闭）", Math.Max(0, w - 1))}\x1b[0m");
            for (var i = 0; i < count; i++)
            {
                var item = _suggestions[i];
                var isHighlight = i == _suggestionHighlight;
                var arrow = isHighlight ? "▶" : " ";
                var line = $"{arrow} {item.Command} {item.Args}  — {item.Description}";
                var color = isHighlight ? "\x1b[32m" : "\x1b[90m";
                sb.Append($"\x1b[{start + 1 + i};1H{color}{FitOverlayLine(line, Math.Max(0, w - 1))}\x1b[0m");
            }
            _stdout?.Write(sb.ToString());
        }
        catch { }
    }

    /// <summary>清空上次绘制的候选覆盖行（栏体上方，_suggestionTop ~ _barTop-1）。</summary>
    private static void ClearSuggestionOverlay()
    {
        try
        {
            if (_suggestionTop <= 0 || _barTop <= 1 || !_active) return;
            var w = Console.WindowWidth;
            var sb = new StringBuilder();
            for (var row = _suggestionTop; row <= _barTop - 1; row++)
            {
                if (row < 1) continue;
                sb.Append($"\x1b[{row};1H{new string(' ', Math.Max(0, w - 1))}");
            }
            _stdout?.Write(sb.ToString());
            _suggestionTop = 0;
        }
        catch { }
    }
}
