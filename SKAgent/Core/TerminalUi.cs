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
    // 其它线程会读 IsActive（日志/门控），写入只在 Init/Shutdown/输入线程，跨线程可见性需要 volatile
    private static volatile bool _active;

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
    // 渲染路径复用同一份折行结果缓冲（调用方都持 _lock，且用完前不会重入渲染）：
    // 每帧/每下滚轮都重新折几千行会白分配一份 List&lt;VisualRow&gt;。
    private static readonly List<ScrollbackBuffer.VisualRow> _renderRows = new();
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
    private static int _regionBottom = 1;   // 上区（滚动区）最后一行（1 基）
    private static int _barTop;             // 输入框上边框行（1 基）
    private static int _barBottom;          // 输入框下边框行（1 基）
    private static int _infoRow;            // 信息行（输入框下方、窗口最后一行，1 基）
    // 中区（dock）：夹在滚动区与输入框之间，只在有内容时占行。
    // 不变量：DockBottom == BarTop - 1 且 RegionBottom == DockTop - 1（无空隙、不重叠）。
    private static int _dockTop;            // 中区首行（1 基，0 = 无中区）
    private static int _dockRows;           // 上一帧布局实际给出的中区行数（窗口过矮时已砍过）
    private static DockKind _dockKind;      // 中区当前占用者（见 DockKind 优先级）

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

    // 执行期间常驻底部的任务清单（Program 通过 SetTaskPanel 推送，零 token 成本）。
    // 只存展示所需的快照：清单变化时才重绘，且**全部完成即收起**（见 TaskPanel.ShouldShow）。
    // 它画在输入框下边框与信息行之间，属于「信息区」而不在滚动区域内，Agent 输出滚不到。
    // 模型给的**权威**清单快照（只在 todo_write / 续聊恢复时更新）。
    private static IReadOnlyList<TodoPlugin.TodoItem>? _taskItems;
    // 推断投影后的**显示用**清单：用工具调用目标把进度往前推，于是面板不必等模型回写就能
    // 跟着实际动作走（见 TaskPanel.InferCurrentIndex / Project）。模型下一次 todo_write
    // 会重置它——写入永远是权威，推断只填补两次写入之间的空白。
    private static IReadOnlyList<TodoPlugin.TodoItem>? _taskDisplay;
    // 本轮见过的线索词（工具目标 → TaskPanel.Keywords），最新的在后。上限见 TaskPanel.MaxKeywords。
    private static readonly List<string> _taskKeywords = [];
    // 已经推进到第几项。**只前进不后退**：模型来回改文件时不能让面板倒着走。
    private static int _inferredIndex = -1;
    // 本轮是否已经跑过「执行类」工具。清单面板**只在执行阶段**占中区：模型刚写下清单、
    // 还在 clarify / show_intent 里讨论时，那几行该留给对话（见 TaskPanel.RowCount 的重载）。
    private static bool _executingThisTurn;
    // 行数上限以 TaskPanel.MaxRows 为唯一口径（含标题行，放不下时末行换成「还有 N 项」）。
    private const int MaxTaskRows = TaskPanel.MaxRows;

    private static TextWriter? _stdout;      // 原始 stdout（BarTextWriter 的转发目标）
    private static Channel<string>? _submit; // 排队通道（Program 主循环消费）

    // 终端窗口标题：进入全屏时记下原标题，退出时恢复；运行期由 Program 按当前任务主题更新。
    // 用 OSC 0 序列直写原始 stdout（绕过 BarTextWriter），标题不会进入回滚缓冲。
    private static string? _originalTitle;
    internal const int TitleMaxWidth = 40; // 显示列数（中文按 2 列）——标题要简短

    // AskChoice 模态：栏模式下由输入线程路由按键（避免双线程读 stdin）
    private static string _choicePrompt = "";
    private static int _choiceHighlight;
    private static IReadOnlyList<OptionSpec>? _choiceOptions;
    private static bool _choiceMulti;
    private static bool _choiceDiscuss;   // 末尾是否附加「沟通讨论」选项
    private static bool _choiceAddCustom; // 末尾是否附加「输入自定义回答」选项（排在沟通讨论之前）
    private static string _choiceCustom = ""; // 用户敲进去的自定义回答（高亮在自定义行时直接在下方输入栏编辑）
    // 选项模态里收到了括号粘贴（ESC[200~ … ESC[201~）：粘贴内容属于自定义回答，
    // 不进输入栏缓冲（那里看不见，收尾后还会残留）；粘贴期间的新行/制表符只是正文。
    private static bool _choicePasting;
    // 自定义回答的编辑缓冲：选项模态里高亮在「输入自定义回答」行时，下方输入栏渲染的是它（带真实光标、
    // 左右移动、Home/End、Backspace/Delete/Ctrl+U），与主输入缓冲 _buffer 完全隔离——模态开关/换题
    // 不会动用户的日常输入。文字由 SyncChoiceCustomLocked 同步进 _choiceCustom（布局、提交、E2E 读的都是它）。
    private static readonly InputBuffer _choiceInput = new();
    // 输入栏上一帧显示的是不是自定义回答编辑缓冲（离开编辑态时要重画一次栏体，切回主输入缓冲）。
    private static bool _choiceBarEditShown;
    private static bool _choiceReview;        // 多题全部答完后的复盘页（提交 / 取消）
    private static int _choiceReviewHighlight;
    private static readonly HashSet<int> _choiceSelected = new();
    private static TaskCompletionSource<ChoiceResult>? _choiceTcs;
    // 选项块的屏幕位置记账（见 Core/FrameSlot.cs）：
    //   · ReportBottom = 提示块最后一行的屏幕行号（1 基，0 = 未知）。选项先作为普通输出打印出来
    //     再原地重绘，重绘必须落在**打印的位置**而不是滚动区底部——否则内容较短时会把选项画到别处；
    //   · 多问题固定块：开题时只打印一次足够高的预留区，之后每答一题/换题/复盘都在原位重绘，
    //     不再追加输出——旧做法每答一题就「Advance + 空行 + 再打印一整块」，在满屏时会触发
    //     N+1 行上滚，三道题答完第一题已经滚出可视区（用户反馈「问题会上移」）。
    private static FrameSlot _choiceSlot;
    private static int _choiceBlockLines;
    // 中区模态：整轮都放得进中区（≤ DockCap）时走「中区逐帧重绘」，不打印、不用锚点；
    // 放不下（预览分栏/题目太多/窗口太矮）时整轮退回「打印进对话流 + FrameSlot 锚定」的旧路径。
    // 在模态**打开时**一次定死，不在换页中途切换——中途切换会让块一半在屏幕上、一半在历史里。
    // _choiceDockRows > 0 即表示本轮走中区：它是整轮最高页的行数（中区高度，少行时下方补白）。
    private static int _choiceDockRows;
    private static bool ChoiceInDock => _choiceDockRows > 0;
    // 中区模式下「答完题该补进对话流的那一页」。收尾时中区还占着行、滚动区还矮着，
    // 此刻打印等于硬挤一行上滚；留给下一次 RenderBarLocked（中区已让位）补印。
    private static List<string>? _choiceDockRecord;
    // 开题时打印进对话流的那几行（回滚缓冲尾部）。模态结束时用最终页换掉这份过期快照，
    // 否则翻历史看到的是第一题的选项块；替换前逐行比对，期间有别的输出插进来就不动
    // （删错行比留下过期快照更糟）。
    private static List<string>? _choiceTailPrint;

    // 多问题模态（AskQuestions）：一次性问好几道题、逐题作答，每题独立单选/多选。
    // _choiceOptions 始终指向「当前题」的候选，因此上面所有「模态是否打开」的判定
    // （_choiceOptions is not null）无需改动；这些字段只在多问题模式里额外维护。
    // 已确认的答案按题号存槽（Tab 换题不丢已勾选内容），全部答完后进入复盘页再统一提交。
    private static IReadOnlyList<ChoiceQuestion>? _choiceQuestions;
    private static int _choiceQuestionIndex;
    private static List<ChoiceResult?>? _choiceAnswerSlots;
    private static List<HashSet<int>>? _choiceSelectionSlots;
    private static List<string>? _choiceCustomSlots;
    private static TaskCompletionSource<ChoiceAnswers>? _choiceAnswersTcs;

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

    // 命令建议：输入首字符为 '/' 时弹出的候选命令列表（栏模式下由输入线程路由）。
    // 候选与反向搜索提示都是**中区占用者**（优先级高于任务清单、低于选择模态），
    // 不再各自维护「覆盖行起点」——位置由布局算出，收回由中区整块清空完成。
    private static IReadOnlyList<CommandSuggestion>? _suggestions;
    private static int _suggestionHighlight;

    // 输入历史：↑/↓ 在「命令建议未激活」时回看历史；提交时记录并持久化。
    private static InputHistory? _history;
    private static string? _historyPath;

    // 反向搜索（Ctrl+R）：纯逻辑在 Core/HistorySearch.cs。
    private static readonly HistorySearch _search = new();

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

    // 覆盖层文案（E2E 断言的可达面）。**只用 ASCII 与宽字符**：`·`(U+00B7)、`…`(U+2026)、
    // `⏎`(U+23CE)、`↑↓`(U+2191/93) 都是 East-Asian Ambiguous，中文终端可能按双列渲染，
    // 而 DisplayWidth 只按 1 列算——覆盖行没有关自动换行，算少两列就会在末行折行、
    // 把视口推进缓冲空白区（表现为输入框消失、整屏变黑）。
    internal const string InputPlaceholder = "输入消息...（/ 命令 | @ 文件 | Shift+Enter 换行）";
    internal const string SuggestionHeader = "// 命令候选（上下键 选择，Tab 补全，Enter 执行，Esc 关闭）";
    internal const string SearchHint = "  Ctrl+R 上一条 | Enter 接受 | Esc 取消";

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
            // 「本轮是否已经动手」与轮次同生命周期：轮首、轮末都清零。轮末不清会让上一轮的
            // 执行状态延续到下一轮，用户下一句只是在讨论时又平白多出四行清单。
            // 进度推断同样按轮重置：线索词是「这一轮在做什么」的证据，跨轮留着会让下一轮的
            // 第一次工具调用直接跳到上一轮推断到的位置（清单本身跨轮保留，基线从模型给的状态起算）。
            _executingThisTurn = false;
            _taskKeywords.Clear();
            _inferredIndex = -1;
            _taskDisplay = _taskItems;
            if (!busy) FlushQueuedLocked();
            RenderBarLocked();
        }
    }

    /// <summary>
    /// 记录一次工具调用（Program 从 <c>ToolStartedEvent</c> 推送）。本轮第一次跑**执行类**工具时
    /// 清单面板才占中区；<c>clarify</c> / <c>show_intent</c> / <c>todo_write</c> 这类讨论类调用不算，
    /// 否则模型刚排完计划、还在问用户时，中区就先把对话挤掉四行。
    /// </summary>
    public static void MarkToolRan(string? toolName, string? target = null)
    {
        lock (_lock)
        {
            if (!_active) return;
            // 讨论类工具（clarify / show_intent / todo_write）既不开中区，也不该用它的目标
            // 去推断进度——「更新任务清单」「向用户提问」不是「做了哪件事」。
            if (!TaskPanel.IsExecutionTool(toolName)) return;

            var redraw = false;
            if (!_executingThisTurn)
            {
                _executingThisTurn = true;
                redraw = true;
            }

            // 用工具目标把清单往前推：模型不必每次 todo_write，面板也能跟着实际动作走。
            if (_taskItems is { Count: > 0 })
            {
                foreach (var keyword in TaskPanel.Keywords(target)) AddTaskKeywordLocked(keyword);
                var index = TaskPanel.InferCurrentIndex(_taskItems, _taskKeywords);
                // 只前进不后退：编辑器在两个文件间来回跳时，面板不能倒着走。
                if (index > _inferredIndex)
                {
                    _inferredIndex = index;
                    RecomputeTaskDisplayLocked();
                    redraw = true;
                }
            }

            if (redraw) RenderBarLocked();
        }
    }

    /// <summary>追加一条线索词（调用方须持有 _lock）。超过上限丢最旧的——旧线索只会让匹配越走越偏。</summary>
    private static void AddTaskKeywordLocked(string keyword)
    {
        if (keyword.Length == 0) return;
        _taskKeywords.RemoveAll(k => string.Equals(k, keyword, StringComparison.OrdinalIgnoreCase));
        _taskKeywords.Add(keyword);
        if (_taskKeywords.Count > TaskPanel.MaxKeywords)
            _taskKeywords.RemoveRange(0, _taskKeywords.Count - TaskPanel.MaxKeywords);
    }

    /// <summary>按当前推断重置显示用清单（调用方须持有 _lock）。</summary>
    private static void RecomputeTaskDisplayLocked()
        => _taskDisplay = _taskItems is null ? null : TaskPanel.Project(_taskItems, _inferredIndex);

    /// <summary>面板实际要画的清单：有推断时用投影后的版本，否则用模型给的原样快照。</summary>
    private static IReadOnlyList<TodoPlugin.TodoItem>? TaskItemsToDraw
        => _inferredIndex > 0 ? _taskDisplay ?? _taskItems : _taskItems;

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
    /// 更新执行期间常驻底部的任务清单面板（传 <c>null</c> 或空清单即收起）。
    /// 清单**全部完成时自动收起**：面板回答的是「还要做什么」，做完就让它回到 /todos。
    /// 行数变化会改变布局（滚动区域高度），所以这里直接重绘整栏——清单一次任务只变几次，
    /// 不像信息行那样每步都刷新，不需要 <see cref="RenderInfoRowLocked"/> 那套轻量路径。
    /// </summary>
    public static void SetTaskPanel(IReadOnlyList<TodoPlugin.TodoItem>? items)
    {
        lock (_lock)
        {
            // 收起口径复用 TaskPanel.ShouldShow（空清单或全部完成 → null），避免两处各写一遍判定
            var next = TaskPanel.ShouldShow(items) ? items!.ToArray() : null;
            if (SameTaskItems(_taskItems, next)) return;

            // 模型的写入是**权威**：清单结构或内容变了就重置推断基线（线索词与已推进位置都作废），
            // 否则旧推断会把新清单投影成它以前的样子。同样的清单重复下发则保留推断——
            // 模型每次 todo_write 都传全量，内容没变时不该把面板打回第 1 项。
            _taskItems = next;
            _taskKeywords.Clear();
            _inferredIndex = -1;
            _taskDisplay = next;
            if (_active) RenderBarLocked();
        }
    }

    /// <summary>清单快照是否与上次相同（内容 + 状态 + 顺序）。避免每步都因「内容没变」重绘整栏。</summary>
    private static bool SameTaskItems(
        IReadOnlyList<TodoPlugin.TodoItem>? a, IReadOnlyList<TodoPlugin.TodoItem>? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!string.Equals(a[i].Content, b[i].Content, StringComparison.Ordinal)
                || !string.Equals(a[i].Status, b[i].Status, StringComparison.Ordinal))
                return false;
        return true;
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
            WriteEcho(text);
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
            WriteEcho(text);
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
                // 从**中区首行**一路清到窗口末行：中区可能画着清单/候选/选项块（行数不定），
                // 只清栏体会在干净退出后留下几行残影。
                var clearFrom = _dockTop > 0 ? Math.Min(_dockTop, _barTop) : _barTop;
                var clearTo = Math.Max(h, Math.Max(_barBottom, _infoRow));
                for (var r = clearFrom; r <= clearTo; r++)
                {
                    Console.SetCursorPosition(0, RowToBuffer(r));
                    _stdout?.Write(new string(' ', Math.Max(0, w - 1)));
                }
                _infoRow = 0;
                _dockRows = 0;
                _dockTop = 0;
                _dockKind = DockKind.None;
                _taskItems = null;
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
    /// 提交回显文本（纯函数，供 E2E 断言）：把用户提交的内容排成「&gt; 第一行 / 续行缩进两格」，
    /// 让滚动区能看出这句话是用户刚发的——此前提交后原文只进模型上下文，终端上完全看不到，
    /// 用户会怀疑「是不是没发出去」。多行输入逐行保留。
    ///
    /// 前缀固定 2 列，与工具行（<c>o </c>/<c>v </c>）、assistant 正文的状态槽
    /// （见 <see cref="MarkdownStreamRenderer.GutterWidth"/>）对齐，整屏只有一个文字左边界。
    ///
    /// <c>&gt;</c> 这一列现在**专属于用户**（工具的进行中用 <c>o</c>）：<paramref name="color"/>
    /// 为真时整条回显用亮青 + 加粗（见 <see cref="TerminalStyle.UserInput"/>），与 Agent 的正文、
    /// 工具行、提示行一眼分开——一屏长输出里回头找「我刚才说了什么」不用逐行辨认。
    /// 默认 false（管道/CI 与 E2E 保持纯文本，日志不留控制码）。
    /// </summary>
    internal static string FormatEcho(string text, bool color = false)
    {
        var normalized = (text ?? "").Replace("\r\n", "\n").Replace("\r", "\n").TrimEnd('\n');
        var sb = new StringBuilder();
        var first = true;
        foreach (var line in normalized.Split('\n'))
        {
            var body = (first ? "> " : "  ") + line;
            // color 是「显式要求上色」，不再二次判定输出是否重定向：调用方（WriteEcho）已经判过，
            // 这样 E2E 在重定向的 stdout 上也能断言配色字符串本身。
            sb.Append(color ? TerminalStyle.UserInput(body, enabled: true) : body).Append('\n');
            first = false;
        }
        return sb.ToString();
    }

    /// <summary>
    /// 终端里写一条用户回显：前面空一行（与上一段 Agent 输出隔开），整条亮青加粗。
    /// 管道/CI 不上色（日志不留控制码）——这里统一判一次，<see cref="FormatEcho"/> 只管渲染。
    /// </summary>
    internal static void WriteEcho(string text)
    {
        var body = FormatEcho(text, color: !Console.IsOutputRedirected);
        if (body.Length == 0) return;
        Console.Write("\n" + body);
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
        // 三条回显路径（立即回显 / 排队送达 / 轮末补显）必须同一套渲染，
        // 否则「忙时发的」是亮青加粗、「闲时发的」却是纯文本，用户会以为样式随机。
        WriteEcho(text);
    }

    /// <summary>
    /// 排队区文本（纯函数，供 E2E）：最多取最近 3 条，每条一行「&gt; 内容」，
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
            // 只截断不补白：调用方随后会 FitOverlayLine 到栏体内宽。
            lines.Add(PaintBlock.Cut("> " + flat, maxWidth));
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

            // 输入缓冲按行拆开；栏体高度随行数展开（上限留出窗口余量 + 信息行 + 中区）。
            // 中区（dock）只按**当前占用者实际会画的行数**预留：没有占用者时 0 行，
            // 布局与没有中区时逐行一致（不出现「底部平白多出几行空白」）。
            // 占用者优先级见 ResolveDockKind：选择模态 > 候选/搜索 > 任务清单。
            // 清单只在**执行阶段**占中区：只是排好计划、还在 clarify / show_intent 里讨论时，
            // 面板回答不了任何问题，留着它只会把对话挤掉四行。
            var taskRows = TaskPanel.RowCount(TaskItemsToDraw, MaxTaskRows, _executingThisTurn);
            // 选择模态只有在**装进中区**时才占中区；装不下而退回「打印进对话流」时它不在中区里，
            // 中区就该让给下一位占用者（任务清单），否则底部会平白空出几行。
            var dockKind = ResolveDockKind(
                choiceActive: ChoiceActive && ChoiceInDock,
                overlayActive: _suggestions is not null || _search.Active,
                hasTasks: taskRows > 0);
            var dockRows = DockWantedRows(dockKind, taskRows);
            // 选项模态高亮在「输入自定义回答」行时，下方输入栏就是它的编辑框（光标、插入、删除都在这上面）。
            var editingCustom = ChoiceEditingCustomLocked();
            _choiceBarEditShown = editingCustom;
            var buffer = editingCustom ? _choiceInput : _buffer;
            var lines = buffer.Input.Split('\n');

            // 排队消息显示在栏体内部顶部（灰色，最多 3 行）。只按**实际排队条数**预留行数：
            // 固定预留 3 行会在没有排队消息时把上下边框之间空出一大段（用户反馈的「框很高」）。
            // 队列行位于滚动区域之外；增删导致布局变化时，ScrollRegionUpLocked/ClearLinesLocked 负责腾挪。
            // 用布局**实际给出**的中区行数（窗口过矮时内部已砍过），不要用上面那个未夹取的期望值。
            var (regionBottom, _, queueRows, barTop, barBottom, dockTop, layoutDockRows, infoRow, contentRows) =
                ComputeLayoutWithDock(h, lines.Length, _busy ? _queued.Count : 0, dockRows, InfoRowCount);
            dockRows = layoutDockRows;
            if (regionBottom < 1) return;
            var startLine = lines.Length - contentRows; // 显示靠后的行（光标通常在末尾）

            // 中区从滚动区域底部借行：布局收缩前先把旧滚动区域的内容上滚，避免最底部几行输出被盖住。
            // 窗口变矮时旧栏体行号已超出新窗口（oldBarTop > h），此时不能按旧坐标滚动/清理，直接按新布局重画。
            // 翻阅历史时不能滚动区域：那会把正在看的历史页整页推走（由下面的重绘按新尺寸接管）。
            var shrink = _regionBottom - regionBottom;
            var oldBarTop = _barTop;
            var oldRegionBottom = _regionBottom;
            var oldLayoutValid = oldBarTop > 0 && oldBarTop <= h;
            if (shrink > 0 && oldLayoutValid && _scrollTop < 0) ScrollRegionUpLocked(_regionBottom, shrink);

            // 布局变化（输入变多 / 排队区增删 / 中区占行）会让滚动区底行上移：锚点块若仍挂在旧底行，
            // 重绘会画到栏体里去。这里把锚点整体按差值平移，块内相对位置保持不变；
            // 平移后顶部被挤出区域就作废锚点（退回逐题打印，至少内容不丢）。
            if (oldLayoutValid)
                _choiceSlot.Shift(_regionBottom - regionBottom, regionBottom);

            var oldDockTop = _dockTop;
            var oldDockRows = _dockRows;
            _regionBottom = regionBottom;
            _barTop = barTop;
            _barBottom = barBottom;
            _infoRow = infoRow;
            _dockTop = dockTop;
            _dockRows = dockRows;
            _dockKind = dockKind;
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
            // 先抹掉上一帧的中区（并集：旧中区 ∪ 新中区）。中区变矮时上方几行已归还滚动区，
            // 但那里的内容要等下一次输出才会填上——此刻不清就会留着「半行清单」。
            // 放在最前面写：下面的输入框/边框帧后写，会自然盖掉落在它们身上的部分。
            var clearFrom = int.MaxValue;
            var clearTo = 0;
            if (oldLayoutValid && oldDockRows > 0)
            {
                clearFrom = Math.Min(clearFrom, oldDockTop);
                clearTo = Math.Max(clearTo, oldDockTop + oldDockRows - 1);
            }
            if (dockRows > 0)
            {
                clearFrom = Math.Min(clearFrom, dockTop);
                clearTo = Math.Max(clearTo, dockTop + dockRows - 1);
            }
            for (var r = clearFrom; r > 0 && r <= clearTo && r <= h; r++)
                sb.Append($"\x1b[{r};1H\x1b[2K");
            // 方角边框、左侧不画竖线；输入为空时首行显示灰字占位提示，不进入输入缓冲。
            var topBorder = "┌" + new string('─', Math.Max(0, w - 2)) + "┐";
            // 下边框只画纯边框：操作提示统一放到下方信息行右侧（见 BuildInfoLineLocked），
            // 这样提示不会随输入框行数变化而跳动，窄窗口下也优先保留。
            var bottomBorder = BuildBottomBorder(w, null);
            var placeholder = editingCustom ? ChoiceCustomPlaceholder : InputPlaceholder;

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
            var (caretLine, caretCol) = LocateCaret(buffer.Cursor, buffer.Input);
            var caretScreenRow = -1;
            var caretScreenCol = -1;
            // vim 模式在首行前缀里显示当前态（黄色 N / 绿色 I）；续行补齐同宽，保证光标列计算一致。
            // 编辑自定义回答时不显示 vim 态前缀：那条分支不参与 vim 编辑，前缀空出来更干净。
            var vimMode = _vim.Enabled && !editingCustom;
            for (var i = 0; i < contentRows; i++)
            {
                var li = startLine + i;
                var lineText = li < lines.Length ? lines[li] : "";
                var isCaret = li == caretLine;
                string prefix;
                int prefixWidth;
                // 前缀固定 2 列（vim 模式 4 列）：「> 」与对话流的状态槽、用户回显的「> 」同一起点，
                // 整屏只有一条文字左边界（Claude Code 版式）。
                if (vimMode && i == 0)
                {
                    prefix = _vim.Current == VimInputMode.Mode.Normal
                        ? "\x1b[33mN\x1b[0m\x1b[36m > \x1b[0m"
                        : "\x1b[32mI\x1b[0m\x1b[36m > \x1b[0m";
                    prefixWidth = 4;
                }
                else if (vimMode)
                {
                    prefix = "\x1b[36m    \x1b[0m";
                    prefixWidth = 4;
                }
                else
                {
                    prefix = i == 0 ? "\x1b[36m> \x1b[0m" : "\x1b[36m  \x1b[0m";
                    prefixWidth = 2;
                }
                // 可用显示列：右侧留一列给插入符/竖线。超宽行必须裁剪——整行写入会在窗口底行折行，
                // 把视口一路推入缓冲空白区（输入框消失、整屏变黑），回车清空输入后才恢复。
                var avail = Math.Max(1, w - 2 - prefixWidth);
                // 空输入首行：优先显示推荐文本幽灵提示（首字符反显），否则显示占位提示。
                // 两者都只显示、不写入缓冲，光标仍在插入符位置。
                var isEmptyPrompt = buffer.Input.Length == 0 && i == 0;
                var caretDisplayCol = 0;
                string shownText;
                string content;
                if (isEmptyPrompt && !editingCustom && ShouldShowPrefill(_prefillActive, _buffer.Input, _prefillText))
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

            // 中区（输入框上边框上方）：占用者按优先级画（上面已整片清空）。
            AppendDockLocked(sb, dockTop, dockRows, dockKind, w);

            // 输入框下边框以下只剩信息行（中区已挪到输入框上方）。
            if (_infoRow > 0)
                sb.Append($"\x1b[{_infoRow};1H\x1b[2K{BuildInfoLineLocked(w)}");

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

            // 中区模态刚收起：此刻中区已让位、滚动区已是满高，才把最终页补进对话流。
            if (_choiceDockRecord is { } record)
            {
                _choiceDockRecord = null;
                if (_scrollTop < 0)
                {
                    EmitChoiceRecordLocked(record);
                    // 补印把光标留在滚动区里了：放回输入插入符，否则用户的下一行输入看起来落在正文里。
                    if (_caretRow > 0)
                        _stdout?.Write($"\x1b[?25h\x1b[{_caretRow};{Math.Max(1, _caretCol)}H");
                }
            }
        }
        catch { /* 控制台不可用时忽略 */ }
    }

    /// <summary>
    /// 把中区模态的最终页写进对话流（只写屏幕 + 回滚缓冲，不再参与锚点记账）。
    /// 中区模式下模态从没打印过块，不补这一下，答完题翻历史就完全查不到问过什么。
    /// </summary>
    private static void EmitChoiceRecordLocked(IReadOnlyList<string> lines)
    {
        if (lines.Count == 0) return;
        try
        {
            // 块前留一行空白（意图树/正文与提问是两段），与打印路径的 OutputRhythm 同一节奏。
            OutputRhythm.Begin(BlockKind.Choice);
            // 走 Console 输出通道（BarTextWriter）：它会写回滚缓冲，并把光标拉回滚动区内。
            // 末尾补一个换行让光标落到下一行，后续输出不会盖住最后一行选项
            //（BarTextWriter 已把这段文本整体写进缓冲，不用再手工 Append）。
            Console.Write(string.Join('\n', lines) + "\n");
        }
        catch { }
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
    /// 中区（dock）的占用者。**同一时刻只有一个**，按优先级取胜：
    /// 选择模态 &gt; 候选/搜索 &gt; 任务清单。
    /// <para>
    /// 为什么按优先级而不是「互斥地关掉别人」：旧做法是「有候选就不画清单」（见历史实现），
    /// 那是散落在渲染函数里的临时判断，加第三块内容就得再补一条两两互斥关系。
    /// 分好区以后，任何新展示功能只要声明「我占中区、优先级多少」即可。
    /// </para>
    /// </summary>
    internal enum DockKind
    {
        /// <summary>没有占用者：中区 0 行，布局与「没有中区」逐字一致。</summary>
        None = 0,
        /// <summary>任务清单（最低优先级）。</summary>
        Tasks = 1,
        /// <summary>命令候选 / 反向搜索提示。</summary>
        Overlay = 2,
        /// <summary>选择模态（最高优先级）。</summary>
        Choice = 3,
    }

    /// <summary>中区最多占窗口高度的百分比（给上区留出正文空间）。</summary>
    internal const int DockMaxPercent = 40;

    /// <summary>有中区时，上区（会话记录）至少保留的行数。</summary>
    internal const int MinRegionRows = 5;

    /// <summary>
    /// 中区行数上限（纯函数，供 E2E）：窗口高度的 <see cref="DockMaxPercent"/>%，
    /// 且必须给上区留出 <see cref="MinRegionRows"/> 行（窗口太矮时上限可能为 0 —— 宁可不显示中区，
    /// 也不要把会话记录挤没）。
    /// </summary>
    internal static int ComputeDockCap(int windowHeight, int infoRows = 1)
    {
        var h = windowHeight;
        var info = Math.Clamp(infoRows, 0, MaxInfoRows);
        var byRatio = Math.Max(0, h * DockMaxPercent / 100);
        var byRegion = Math.Max(0, h - info - 3 - MinRegionRows);
        return Math.Min(byRatio, byRegion);
    }

    /// <summary>中区最多显示几条命令候选（连同表头一行）。</summary>
    internal const int MaxDockSuggestions = 8;

    /// <summary>
    /// 中区占用者优先级（纯函数，供 E2E）：选择模态 &gt; 候选/搜索 &gt; 任务清单。
    /// 三者都不成立时返回 <see cref="DockKind.None"/>。
    /// </summary>
    internal static DockKind ResolveDockKind(bool choiceActive, bool overlayActive, bool hasTasks)
        => choiceActive ? DockKind.Choice
            : overlayActive ? DockKind.Overlay
            : hasTasks ? DockKind.Tasks
            : DockKind.None;

    /// <summary>当前占用者想占几行（调用方须持有 _lock）。行数还会被 <see cref="ComputeLayoutWithDock"/> 按窗口夹取。</summary>
    private static int DockWantedRows(DockKind kind, int taskRows) => kind switch
    {
        DockKind.Tasks => Math.Min(taskRows, MaxTaskRows),
        // 候选列表 = 表头 1 行 + 若干条；搜索提示只有 1 行。
        DockKind.Overlay => _suggestions is not null
            ? Math.Min(_suggestions.Count, MaxDockSuggestions) + 1
            : 1,
        // 选择模态的行数在**开题时**一次定死（整轮最高页），0 = 整轮走打印+锚定路径。
        DockKind.Choice => _choiceDockRows,
        _ => 0,
    };

    /// <summary>
    /// 三区布局（纯函数，供 E2E 锁定不变量）：自上而下 **上区（滚动）→ 中区（dock）→ 输入框 → 信息行**。
    /// <list type="bullet">
    ///   <item>信息行占窗口最后 info 行，输入框**下边框固定在 <c>h - info</c>**——清单/候选出现或消失时输入框不动，
    ///         只有上区高度变化（旧布局把清单放在输入框下面，清单一行行冒出来会把正在打字的输入框一路往上顶）；</item>
    ///   <item>中区紧贴输入框上边框上方：<c>DockBottom == BarTop - 1</c>；</item>
    ///   <item>上区紧贴中区上方：<c>RegionBottom == DockTop - 1</c>（无中区时 <c>RegionBottom == BarTop - 1</c>）；</item>
    ///   <item>中区行数夹在 <c>0..<see cref="ComputeDockCap"/></c>：放不下时**中区先让**（先砍到位），
    ///         其次砍排队行，最后才让输入框缩到 1 行内容——上区是本就要被压缩的那块，输入框最不该动。</item>
    /// </list>
    /// dockRows = 0 时结果与 <see cref="ComputeLayoutWithQueue"/> 完全一致（无中区 = 旧布局）。
    /// </summary>
    internal static (int RegionBottom, int QueueTop, int QueueRows, int BarTop, int BarBottom,
        int DockTop, int DockRows, int InfoRow, int ContentRows) ComputeLayoutWithDock(
        int windowHeight, int contentRows, int queueRows, int dockRows, int infoRows = 1)
    {
        var h = windowHeight;
        var info = Math.Clamp(infoRows, 0, MaxInfoRows);
        var d = Math.Clamp(dockRows, 0, ComputeDockCap(h, info));
        // 中区先让：至少留 1 行上区 + 3 行输入框（上下边框 + 1 行内容）+ 信息行。
        d = Math.Min(d, Math.Max(0, h - info - 3 - 1));
        var c = Math.Min(contentRows, Math.Max(1, h - info - 3 - d));
        var q = Math.Clamp(queueRows, 0, 3);
        q = Math.Min(q, Math.Max(0, h - info - (c + 2) - d - 1));
        var barHeight = c + q + 2;             // 上下边框 + 排队行 + 输入内容行
        var barBottom = h - info;
        var barTop = barBottom - barHeight + 1;
        var dockTop = d > 0 ? barTop - d : 0;
        var regionBottom = (d > 0 ? dockTop : barTop) - 1;
        var queueTop = q > 0 ? barTop + 1 : barTop;
        var infoRow = info > 0 ? h - info + 1 + (info - 1) / 2 : 0;
        return (regionBottom, queueTop, q, barTop, barBottom, dockTop, d, infoRow, c);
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
    private static (int Line, int Col) LocateCaret(int cursorIndex, string input)
    {
        var line = 0;
        var offset = 0;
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

    /// <summary>文本终端显示宽度估算（CJK 全角按 2 列）。转发 <see cref="TextWidth"/>，别在这里再写一份。</summary>
    internal static int DisplayWidth(string? s) => TextWidth.Of(s);

    /// <summary>单个字符是否占两列（CJK / 全角）。转发 <see cref="TextWidth"/>。</summary>
    internal static bool IsWide(char ch) => TextWidth.IsWide(ch);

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
                // 多问题锚点块打开时，任何走这条通道的输出都会写进/挤动那块预留区，行号随之失效。
                // 作废锚点（本次之后按底部兜底重绘，宁可块下移也不盖掉别人的输出）；
                // 回滚缓冲里的尾部快照仍由 _choiceTailPrint 记录，模态结束时照样会被最终页替换。
                _choiceSlot.Invalidate();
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
                    Task? pendingClipboard = null;
                    lock (_lock)
                    {
                        if (_active) pendingClipboard = HandleEscapeSequenceLocked(resumedSeq);
                    }
                    if (pendingClipboard is not null)
                        await pendingClipboard.ConfigureAwait(false);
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
                Task? pendingClipboard = null;
                lock (_lock)
                {
                    if (!_active) continue;
                    pendingClipboard = HandleEscapeSequenceLocked(seq);
                }
                if (pendingClipboard is not null)
                    await pendingClipboard.ConfigureAwait(false);
                continue;
            }

            Task<bool>? pendingPaste = null;
            lock (_lock)
            {
                if (!_active) continue;
                // 选项模态优先于粘贴状态：粘贴状态若因终端丢失 [201~ 而卡住，原先会吞掉
                // Enter/数字键，整个选择器看起来完全没反应。模态里本来也没有「粘贴文本」语义。
                if (ChoiceActive)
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
                // 剪贴板 I/O 可能很慢（外部工具），在锁外异步完成；未消费时（无图片目录）再按普通键处理。
                if (IsClipboardPasteKey(key))
                    pendingPaste = TryPasteClipboardAsync(imagesOnly: key.Modifiers.HasFlag(ConsoleModifiers.Alt));
                else
                    HandleEditingKeyLocked(key);
            }
            if (pendingPaste is not null)
            {
                var pasted = false;
                try { pasted = await pendingPaste.ConfigureAwait(false); }
                catch { }
                if (!pasted)
                {
                    lock (_lock)
                    {
                        if (_active) HandleEditingKeyLocked(key);
                    }
                }
            }
        }
    }

    /// <summary>
    /// 普通编辑按键路由（调用方须持有 <see cref="_lock"/>）：搜索 / 候选 / 历史 / 推荐文本 / vim 与输入缓冲，末尾重绘。
    /// </summary>
    private static void HandleEditingKeyLocked(ConsoleKeyInfo key)
    {
        // Ctrl+R 反向搜索历史：优先于命令候选/历史浏览/vim（搜索中接管字符与编辑键）
        if (TryHistorySearchKeyLocked(key))
            return;
        if (RouteSuggestionSpecialKey(key))
        {
            // Tab/Enter/Esc 已在 Accept/Dismiss 内重绘；仅 Up/Down 需要这里补绘制
            if (_suggestions is not null && (key.Key is ConsoleKey.UpArrow or ConsoleKey.DownArrow))
                RenderSuggestionsLocked();
            return;
        }
        // 历史回看先于编辑：↑/↓ 只在没有命令候选/选项模态时生效（那些场景方向键另有语义）
        if (TryHistoryKeyLocked(key.Key))
        {
            _prefillActive = false;
            _prefillText = "";
            RenderBarLocked();
            return;
        }
        // 推荐文本幽灵提示：Tab / 右方向键接受为真实输入（不发送）；
        // Enter 也接受，但继续走下面的提交路径（Claude Code：Enter 直接发送建议）。
        if (ShouldShowPrefill(_prefillActive, _buffer.Input, _prefillText))
        {
            if (key.Key is ConsoleKey.Tab or ConsoleKey.RightArrow)
            {
                AcceptPrefillLocked();
                RenderInputWithSuggestions();
                return;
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
    /// 返回非 null 表示触发了剪贴板 I/O（右键粘贴/松开复制）：调用方须先释放 _lock 再 await。
    /// </summary>
    private static Task? HandleEscapeSequenceLocked(string seq)
    {
        // SGR 鼠标（ESC[<b;x;yM）：滚轮翻历史、右键按下粘贴（有选区时只取消选区）；左键拖选复制；
        // 其它鼠标事件（移动/释放）一律吞掉，绝不当文本插入。
        // 选项模态打开时只放行滚轮（答题常要往上翻计划）；拖选/右键仍拦（见 ShouldAllowMouseWhileChoice）。
        if (seq.StartsWith("[<", StringComparison.Ordinal))
        {
            if (ShouldHandleMouseSequence(ChoiceActive, seq))
                return HandleMouseEventLocked(seq);
            return null;
        }
        // 翻页键：无论当前是否在翻阅历史都生效（实时视图里按 PageUp 从最新开始往前翻）。
        var scrollKey = MapEscapeSeqToKey(seq);
        if (_fullscreen && scrollKey is (ConsoleKey.PageUp or ConsoleKey.PageDown))
        {
            ScrollByRowsLocked(scrollKey == ConsoleKey.PageUp ? -PageRowsLocked() : PageRowsLocked());
            return null;
        }
        // 有鼠标选区时：非翻页按键先取消选区（保留当前视图）；Esc 到此为止，不连带退出历史视图。
        var hadSelection = _selecting || _hasSelection;
        if (hadSelection)
        {
            ClearSelectionLocked();
            RefreshAfterSelectionClearedLocked();
            if (seq == "\x1b") return null;
        }
        // 翻阅历史时：其它按键先回到实时视图，再按原语义处理（Esc 只负责回到最新）。
        // 例外：选项模态打开时留在当前视图——否则按 ↑/↓ 选完之后画面会跳回最新，
        // 用户刚翻到的记录又看不见了（模态按键在下面统一路由）。
        if (_scrollTop >= 0 && !ChoiceActive)
        {
            if (!hadSelection) ExitScrollToLiveLocked();
            if (seq == "\x1b") return null;
        }
        // 选项模态里的括号粘贴：内容属于「输入自定义回答」，不进输入栏缓冲——
        // 否则粘贴的文字会灌进看不见的输入框，模态收尾后还留在那里。
        if (ChoiceActive && seq is "[200~" or "[201~")
        {
            _choicePasting = seq == "[200~";
            if (_choicePasting && _choiceAddCustom)
            {
                _choiceHighlight = ChoiceCustomIndex;
                LoadChoiceInputLocked(_choiceCustom);
                RenderChoiceLocked();
                RenderBarLocked(); // 进入自定义行编辑态：输入栏切到编辑缓冲
            }
            else
            {
                RenderChoiceLocked();
            }
            return null;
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
            return null;
        }
        if (ChoiceActive)
        {
            var mapped = MapEscapeSeqToKey(seq);
            if (mapped is not null)
            {
                // 方向键：路由到选项模态（高亮移动），不是取消
                ApplyMappedKeyLocked(mapped.Value);
            }
            else if (seq == "[Z") // Shift+Tab → 多问题里回到上一题
            {
                NavigateChoiceQuestionLocked(shift: true);
            }
            else if (seq == "\x1b") // 孤立 ESC → 翻历史时回到最新，实时视图里才是取消（见 RouteChoiceKey）
            {
                RouteChoiceKey(new ConsoleKeyInfo('\x1b', ConsoleKey.Escape, false, false, false));
            }
            /* 其它 CSI/SS3 序列在选项中忽略 */
            return null;
        }

        // 反向搜索中：孤立 ESC 取消并恢复草稿；方向键在 ApplyMappedKeyLocked 里先结束搜索再编辑。
        if (_search.Active && seq == "\x1b")
        {
            CancelHistorySearchLocked();
            return null;
        }
        // 推荐文本幽灵提示显示中：孤立 ESC 丢弃整段提示（Claude Code 同款）。
        if (seq == "\x1b" && ShouldShowPrefill(_prefillActive, _buffer.Input, _prefillText))
        {
            _prefillActive = false;
            _prefillText = "";
            RenderInputWithSuggestions();
            return null;
        }
        // 命令建议激活时：方向键导航候选、Tab 补全、孤立 ESC 关闭建议；
        // 命令名输入阶段方向键留给「导航候选」，不移动编辑光标。
        if (_suggestions is not null && seq == "\x1b")
        {
            DismissSuggestions(); // 孤立 ESC → 关闭命令建议（保留输入）
            return null;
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
        return null;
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
    /// Alt+V（imagesOnly）只取截图，保持原有语义。调用方必须持有 <see cref="_lock"/> 发起，
    /// 但**不得持锁等待**返回的任务：剪贴板 I/O 在锁外进行，结果落地时自己重新加锁。
    /// 返回 null 表示按键未被消费（按普通编辑键处理）；Task 结果 true 表示已消费。
    /// </summary>
    private static Task<bool>? TryPasteClipboardAsync(bool imagesOnly = false)
    {
        var clipboardDir = _clipboardDir;
        // 没有图片目录且只要图片：不需要读文本，按键按普通键处理（保持原语义）
        if (imagesOnly && string.IsNullOrWhiteSpace(clipboardDir))
            return null;

        return TryPasteClipboardCoreAsync(imagesOnly, clipboardDir);
    }

    private static async Task<bool> TryPasteClipboardCoreAsync(bool imagesOnly, string? clipboardDir)
    {
        // 文本优先：开启 VT 输入后终端不再自己处理 Ctrl+V，必须由程序读剪贴板补回来。
        // 剪贴板里是截图时 TryRead 会返回失败，再走下面的图片路径。
        var textResult = imagesOnly ? null : await ClipboardText.TryReadAsync().ConfigureAwait(false);
        if (textResult is { Success: true, Text: not null })
        {
            lock (_lock)
            {
                if (!_active) return true;
                ApplyPastedInputLocked(textResult.Text, CommandOutput.Hint($"[剪贴板] {textResult.Message}"));
            }
            return true;
        }

        if (string.IsNullOrWhiteSpace(clipboardDir))
        {
            // 没有图片目录（非交互/未配置）：Ctrl+V 至少要把文本读取的失败原因告诉用户，
            // 否则按键被静默吞掉，看起来就是「粘贴没反应」。
            if (textResult is not null)
            {
                lock (_lock)
                {
                    if (_active) Console.WriteLine(CommandOutput.Hint($"[剪贴板] {textResult.Message}"));
                }
                return true;
            }
            return false;
        }

        // 提示先打出来：外部工具启动可能耗时，避免用户以为按键没反应
        Console.WriteLine(CommandOutput.Hint("[图片] 正在读取剪贴板…"));
        var image = await ClipboardImage.TrySaveAsync(clipboardDir!).ConfigureAwait(false);
        lock (_lock)
        {
            if (!_active) return true;
            if (image.Success && image.Path is not null)
            {
                ApplyPastedInputLocked($"\"{image.Path}\"", CommandOutput.Success($"[图片] {image.Message}"));
                return true;
            }
            // 文本和图片都没有：合并成一条提示，不把两个失败原因都刷出来
            Console.WriteLine(textResult is not null
                ? CommandOutput.Hint("[剪贴板] 没有可粘贴的文本或图片。")
                : CommandOutput.Failure($"[图片] {image.Message}"));
        }
        return true;
    }

    /// <summary>把粘贴内容插入输入框并打印提示（调用方须持有 <see cref="_lock"/>）。</summary>
    private static void ApplyPastedInputLocked(string content, string notice)
    {
        _vim.EnterInsert(); // vim 普通模式下也能粘贴（插入点落到末尾）
        _buffer.InsertAtCursor(content);
        _prefillActive = false; // 插入了剪贴板内容，输入框已不再是推荐文本
        _prefillText = "";
        Console.WriteLine(notice);
        RenderInputWithSuggestions();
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

        if (ChoiceActive)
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
    /// multiSelect=true 时多选（Space 勾选）；addDiscuss=true 时末尾追加「沟通讨论」选项；
    /// addCustom=true 时在候选之后追加「输入自定义回答」行（用户可直接打字，见 RouteChoiceKey）。
    /// </summary>
    public static ChoiceResult AskChoice(string prompt, IReadOnlyList<OptionSpec> options, int defaultIndex, bool multiSelect = false, bool addDiscuss = false, bool addCustom = false)
    {
        TaskCompletionSource<ChoiceResult> tcs;
        lock (_lock)
        {
            if (!_active || options is null || options.Count == 0)
                return ChoiceResult.Ok(new[] { defaultIndex });
            if (_scrollTop >= 0) ExitScrollToLiveLocked(); // 翻历史时提问会看不到提示：先回实时视图
            tcs = new TaskCompletionSource<ChoiceResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            ClearChoiceStateLocked();
            _choicePrompt = prompt;
            _choiceOptions = options;
            _choiceMulti = multiSelect;
            _choiceDiscuss = addDiscuss;
            _choiceAddCustom = addCustom;
            LoadChoiceInputLocked("");
            _choiceHighlight = Math.Clamp(defaultIndex, 0, options.Count - 1);
            _choiceTcs = tcs;
            // 装得进中区就整轮走中区（逐帧重绘、不打印），否则退回打印 + 锚定的旧路径。
            TryEnterChoiceDockLocked(Math.Max(20, SafeWindowWidth()));
            EmitChoiceBlockLocked();
            RenderBarLocked();   // 中区占行会改布局：整栏重绘一次，块由 AppendDockLocked 画进去
            RenderChoiceLocked();
            // 信息行的提示随模态切换（模态里显示「滚轮/PgUp 翻历史」）：开题时同步刷新一次，
            // 否则要等到下一次输出才会变。
            RenderInfoRowLocked();
        }
        var result = tcs.Task.GetAwaiter().GetResult();
        lock (_lock)
        {
            // 答题期间可以翻历史（滚轮/PgUp）：先回实时视图再做收尾，
            // 否则块下方的换行会落在历史页上，答完题画面也还停在旧历史页、看不到回执。
            ExitScrollToLiveLocked();
            CaptureChoiceDockRecordLocked(); // 中区模式记最终页待补印；否则走旧的锚点收尾
            ClearChoiceStateLocked();
            RenderBarLocked();
        }
        return result;
    }

    /// <summary>清空模态的全部状态（打开前 / 关闭后都调用，避免上一轮的答案漏到下一轮）。</summary>
    private static void ClearChoiceStateLocked()
    {
        _choicePrompt = "";
        _choiceOptions = null;
        _choiceQuestions = null;
        _choiceQuestionIndex = 0;
        _choiceAnswerSlots = null;
        _choiceSelectionSlots = null;
        _choiceCustomSlots = null;
        _choiceAnswersTcs = null;
        _choiceTcs = null;
        _choiceSelected.Clear();
        _choiceCustom = "";
        LoadChoiceInputLocked("");
        _choiceAddCustom = false;
        _choicePasting = false;
        _choiceReview = false;
        _choiceReviewHighlight = 0;
        _choiceBlockLines = 0;
        _choiceSlot.Clear();
        _choiceTailPrint = null;
        _choiceDockRows = 0;
        // 注意：**不清** _choiceDockRecord——它在模态收尾时刚写好，要等下一次
        // RenderBarLocked 把中区行还给滚动区之后才补印。
    }

    /// <summary>
    /// 中区模态收尾：屏幕上的块由下一帧中区让位抹掉，对话流里则补一份最终页。
    /// 此刻中区还占着行（滚动区还矮），不能立刻打印——先记下来，等 RenderBarLocked 收尾时补。
    /// </summary>
    private static void CaptureChoiceDockRecordLocked()
    {
        if (!ChoiceInDock) { FinishChoiceModalLocked(); return; }
        _choiceDockRecord = BuildChoiceLayoutLocked(Math.Max(20, SafeWindowWidth())).Lines;
        _choiceSlot.Invalidate();
        _choiceTailPrint = null;
    }

    /// <summary>纯文本候选的便捷重载（无描述行）。</summary>
    public static ChoiceResult AskChoice(string prompt, IReadOnlyList<string> options, int defaultIndex, bool multiSelect = false, bool addDiscuss = false, bool addCustom = false)
        => AskChoice(
            prompt,
            options?.Select(o => new OptionSpec(o)).ToList() ?? new List<OptionSpec>(),
            defaultIndex,
            multiSelect,
            addDiscuss,
            addCustom);

    /// <summary>
    /// 栏模式下的「多问题」选择器（对标 Claude Code 的 AskUserQuestion）：一次问好几道题，
    /// 逐题作答，每题独立单选/多选。作答过程中 <see cref="_choiceOptions"/> 始终指向**当前题**的候选，
    /// 因此所有「模态是否打开」的判定（_choiceOptions is not null）都无需区分单题与多题。
    /// 全部答完后进入复盘页（Review your answers），确认才提交。
    /// 非栏模式或没有题目时按每题默认项直接返回（不渲染、不挂起）。
    /// </summary>
    public static ChoiceAnswers AskQuestions(IReadOnlyList<ChoiceQuestion> questions)
    {
        var normalized = (questions ?? Array.Empty<ChoiceQuestion>())
            .Where(q => q is not null)
            .Select(q => q.Normalize())
            .ToList();

        TaskCompletionSource<ChoiceAnswers> tcs;
        lock (_lock)
        {
            if (!_active || normalized.Count == 0)
                return ChoiceAnswers.From(normalized.Select(q => ChoiceResult.Ok(new[] { q.DefaultIndex })));
            if (_scrollTop >= 0) ExitScrollToLiveLocked();

            tcs = new TaskCompletionSource<ChoiceAnswers>(TaskCreationOptions.RunContinuationsAsynchronously);
            ClearChoiceStateLocked();
            _choiceQuestions = normalized;
            _choiceAnswerSlots = new List<ChoiceResult?>(normalized.Count);
            _choiceSelectionSlots = new List<HashSet<int>>(normalized.Count);
            _choiceCustomSlots = new List<string>(normalized.Count);
            for (var i = 0; i < normalized.Count; i++)
            {
                _choiceAnswerSlots.Add(null);
                _choiceSelectionSlots.Add(new HashSet<int>());
                _choiceCustomSlots.Add("");
            }
            _choiceAnswersTcs = tcs;
            _choiceTcs = null; // 多题模式只走聚合 TCS，避免单题路径抢先完成
            InitChoiceQuestionLocked(0);
            // 整轮（答题页 + 复盘页）都装得进中区才走中区；否则整轮打印 + 锚定。
            TryEnterChoiceDockLocked(Math.Max(20, SafeWindowWidth()));
            EmitChoiceBlockLocked();
            RenderBarLocked();
            RenderChoiceLocked();
            RenderInfoRowLocked(); // 信息行切到「滚轮/PgUp 翻历史」提示
        }

        var result = tcs.Task.GetAwaiter().GetResult();
        lock (_lock)
        {
            // 答题期间可以翻历史（滚轮/PgUp）：先回实时视图再收尾，
            // 否则回执与后续输出都落在旧历史页上。
            ExitScrollToLiveLocked();
            CaptureChoiceDockRecordLocked(); // 中区模式记最终页待补印；否则走旧的锚点收尾
            ClearChoiceStateLocked();
            RenderBarLocked();
        }
        return result;
    }

    /// <summary>
    /// 关闭模态收尾：把光标移到块下方一行。
    /// <para>
    /// 锚点模式下屏幕上的块只打印过一次（第一题），而回滚缓冲里保存的还是那份开题快照——
    /// 用最终页（复盘页 / 取消时停住的那一题）替换掉尾部这一块，翻历史才看到的是真实结果。
    /// 替换前后都校验缓冲尾部仍是当初打印的行，期间有别的输出插进来就放弃替换。
    /// </para>
    /// </summary>
    private static void FinishChoiceModalLocked()
    {
        if (_choiceTailPrint is { Count: > 0 } expected)
        {
            try
            {
                var finalLines = BuildChoiceLayoutLocked(Math.Max(20, SafeWindowWidth())).Lines;
                // 补到与打印时同样的高度：屏幕上是「最终页 + 空白」，历史里也应该是同一块，
                // 否则后续输出在两者之间会差出几行。
                if (finalLines.Count < expected.Count)
                    finalLines.AddRange(Enumerable.Repeat("", expected.Count - finalLines.Count));
                _scrollback.ReplaceTail(expected, finalLines);
            }
            catch { }
            // 只作废锚点，保留 ReportBottom：AdvanceBelowChoiceLocked 还要靠它把光标带到块下面一行。
            _choiceSlot.Invalidate();
            _choiceTailPrint = null;
        }
        AdvanceBelowChoiceLocked();
    }

    /// <summary>把第 index 题装载为当前题（必须在 _lock 内调用）。已勾选内容按题号回填。</summary>
    private static void InitChoiceQuestionLocked(int index)
    {
        var qs = _choiceQuestions;
        if (qs is null || qs.Count == 0) return;
        index = Math.Clamp(index, 0, qs.Count - 1);
        _choiceQuestionIndex = index;
        var q = qs[index];
        _choicePrompt = q.Prompt;
        _choiceOptions = q.Options;
        _choiceMulti = q.MultiSelect;
        _choiceDiscuss = q.AddDiscuss;
        _choiceAddCustom = q.AddCustom;
        _choiceSelected.Clear();
        if (_choiceSelectionSlots is not null && index < _choiceSelectionSlots.Count)
        {
            foreach (var i in _choiceSelectionSlots[index]) _choiceSelected.Add(i);
        }
        _choiceCustom = _choiceCustomSlots is not null && index < _choiceCustomSlots.Count
            ? _choiceCustomSlots[index] : "";
        LoadChoiceInputLocked(_choiceCustom);
        _choiceReview = false;
        // 回到已作答的题（Tab 回看 / 复盘页「返回修改」）时，把高亮落回上次的答案。
        _choiceHighlight = _choiceAnswerSlots is not null
            && index < _choiceAnswerSlots.Count
            && _choiceAnswerSlots[index] is { } prev
            && prev.SingleIndex is var prevIndex
            && prevIndex >= 0 && prevIndex < q.Options.Count
                ? prevIndex
                : Math.Clamp(q.DefaultIndex, 0, q.Options.Count - 1);
    }

    /// <summary>把当前题的勾选与自定义文字存回按题号的槽（Tab 换题 / 进入复盘前调用）。</summary>
    private static void StashChoiceAnswerLocked()
    {
        var index = _choiceQuestionIndex;
        if (_choiceSelectionSlots is not null && index < _choiceSelectionSlots.Count)
        {
            _choiceSelectionSlots[index].Clear();
            foreach (var i in _choiceSelected) _choiceSelectionSlots[index].Add(i);
        }
        if (_choiceCustomSlots is not null && index < _choiceCustomSlots.Count)
            _choiceCustomSlots[index] = _choiceCustom;
    }

    /// <summary>
    /// 提交当前题的答案（单题/多题共用出口，必须在 _lock 内调用）。
    /// 多题模式：本题答案存槽后前进到下一道未作答的题；全部答完进入复盘页（<see cref="_choiceReview"/>），
    /// 复盘页确认才完成聚合 TCS。取消/沟通讨论在多题模式里终止整轮并带上题号。
    /// 单题模式（_choiceQuestions 为 null）保持原来的 _choiceTcs 语义不变。
    /// </summary>
    private static void CommitChoiceQuestionLocked(ChoiceResult answer)
    {
        var qs = _choiceQuestions;
        if (qs is null || _choiceAnswersTcs is null)
        {
            _choiceTcs?.TrySetResult(answer);
            return;
        }

        if (answer.IsCancel)
        {
            _choiceAnswersTcs.TrySetResult(ChoiceAnswers.Cancelled(AnsweredSoFarLocked(), _choiceQuestionIndex));
            return;
        }
        if (answer.IsDiscuss)
        {
            _choiceAnswersTcs.TrySetResult(ChoiceAnswers.DiscussAt(AnsweredSoFarLocked(), _choiceQuestionIndex));
            return;
        }

        _choiceAnswerSlots![_choiceQuestionIndex] = answer;
        StashChoiceAnswerLocked();

        // 找下一道还没作答的题；全部答完则进入复盘页。
        var next = -1;
        for (var offset = 1; offset <= qs.Count; offset++)
        {
            var candidate = (_choiceQuestionIndex + offset) % qs.Count;
            if (_choiceAnswerSlots[candidate] is null) { next = candidate; break; }
        }
        if (next < 0)
        {
            EnterChoiceReviewLocked();
            return;
        }

        InitChoiceQuestionLocked(next);
        // 上一题与这一题共用同一块区域时原位重绘；块高不够（预览分栏 / 窗口太窄）时
        // 由 ShowChoicePageLocked 退回「空一行再打印下一题」的降级路径。
        ShowChoicePageLocked();
    }

    /// <summary>已作答的题（按题号顺序，未作答的跳过），用于取消/讨论时的回执。</summary>
    private static List<ChoiceResult> AnsweredSoFarLocked()
    {
        var list = new List<ChoiceResult>();
        if (_choiceAnswerSlots is null) return list;
        foreach (var slot in _choiceAnswerSlots)
        {
            if (slot is { } r) list.Add(r);
        }
        return list;
    }

    /// <summary>
    /// 进入复盘页：列出每题的问题与答案，最后给「提交答案 / 返回修改 / 取消」三选一。
    /// <para>
    /// 锚点块只按**答题页**预留，复盘页通常更高（逐题罗列）。放不下时在这里降级为
    /// 「抹掉预留区 + 在区域底部当作普通输出重新打印」——这是整轮最后一次翻页，
    /// 一次上滚可以接受；反过来从第一题起就为它空出几行，才是平时看着「预留太高」的原因。
    /// </para>
    /// </summary>
    private static void EnterChoiceReviewLocked()
    {
        _choiceReview = true;
        _choiceReviewHighlight = 0;
        ShowChoicePageLocked();
    }

    /// <summary>
    /// 显示「当前页」（某道题或复盘页），三选一：
    ///  ① 页高 ≤ 现有预留块 → 原地重绘，一帧不动（答题页之间换题走这条）；
    ///  ② 页比预留块高（复盘页通常如此）→ 抹掉预留区，在区域底部当作普通输出重新打印，
    ///     并把新打印的这块采纳为锚点（之后「返回修改」回到答题页仍是原地重绘）；
    ///  ③ 没启用锚点（块放不下/预览让页太高）→ 与旧路径一致，重新打印。
    /// </summary>
    private static void ShowChoicePageLocked()
    {
        var width = Math.Max(20, SafeWindowWidth());
        // 中区模式：整轮最高页都装得下，换页只需重画中区（布局已按整轮高度预留，不会变）。
        if (ChoiceInDock)
        {
            RenderChoiceLocked();
            return;
        }
        var height = BuildChoiceLayoutLocked(width).Lines.Count;
        if (_choiceSlot.Fits(height))
        {
            RenderChoiceLocked();
            return;
        }
        if (_choiceSlot.IsActive) DropAnchorForReprintLocked();
        AdvanceBelowChoiceLocked();
        OutputRhythm.Blank();
        EmitChoiceBlockLocked();
        AdoptPrintedBlockAsAnchorLocked(width);
        RenderChoiceLocked();
    }

    /// <summary>抹掉当前预留区并让光标落到它下面一行，为「重新打印一整块」腾地方。</summary>
    private static void DropAnchorForReprintLocked()
    {
        var bottom = _choiceSlot.Bottom;
        // 宽度用 w-1：写满整行会让光标进到下一行，若正好在滚动区末行就会触发一次上滚，
        // 把刚抹掉的区域又推走一行。
        ClearLinesLocked(
            _choiceSlot.Top, Math.Max(0, bottom - _choiceSlot.Top + 1),
            Math.Max(0, SafeWindowWidth() - 1));
        // Drop 把块底记成原末行：AdvanceBelowChoiceLocked 从这里往下走一行。
        _choiceSlot.Drop();
        // 屏幕上那块已经抹掉了，回滚缓冲里的开题快照也该一并撤掉，否则历史里会留着
        // 一份旧页 + 后面再接新页，等于同一轮出现两次。
        if (_choiceTailPrint is { Count: > 0 } snapshot)
        {
            try { _scrollback.ReplaceTail(snapshot, []); } catch { }
            _choiceTailPrint = null;
        }
    }

    /// <summary>把 <see cref="EmitChoiceBlockLocked"/> 刚按普通输出打印的整块采纳为锚点
    /// （只有完整落在滚动区内、且整块不超过可视行数时才采纳；否则维持非锚点路径，
    /// 由 <see cref="RenderChoiceLocked"/> 兜底。超高的块一旦锚定，渲染侧会强制
    /// <c>first = 0</c> 而不跟着高亮滚窗口——下方选项会被裁掉，正是「选项凭空消失」）。</summary>
    private static void AdoptPrintedBlockAsAnchorLocked(int width)
    {
        var lines = BuildChoiceLayoutLocked(width).Lines;
        if (!_choiceSlot.Adopt(_choiceSlot.ReportBottom, lines.Count, _regionBottom)) return;
        _choiceTailPrint = lines;
    }

    /// <summary>复盘页三选项：0 提交 / 1 返回修改 / 2 取消。</summary>
    private static readonly string[] ReviewOptions = ["提交答案", "返回修改", "取消"];

    /// <summary>
    /// 多题模式下用 Tab / Shift+Tab（以及左右键）在题目间切换，已作答的内容按题号保留，
    /// 回到已答题时高亮落回上次的答案。单题与复盘页是空操作。
    /// </summary>
    private static void NavigateChoiceQuestionLocked(bool shift)
    {
        var qs = _choiceQuestions;
        if (qs is null || _choiceReview) return;
        var next = ChoiceNavTarget(qs.Count, _choiceQuestionIndex, shift ? -1 : 1);
        if (next < 0) return;
        if (ChoiceEditingCustomLocked()) SyncChoiceCustomLocked();
        StashChoiceAnswerLocked();
        InitChoiceQuestionLocked(next);
        // 换题后输入栏要跟着切换：新题若停在自定义行则进入编辑态（装载它的自定义缓冲、光标就位），
        // 否则退出编辑态（上一帧若显示的是编辑缓冲，切回主输入缓冲）。
        if (ChoiceActive && (ChoiceEditingCustomLocked() || _choiceBarEditShown))
            RenderBarLocked();
        RenderChoiceLocked();
    }

    /// <summary>
    /// 换题目标（纯函数，供 E2E 锁定边界）：返回 −1 表示不动。
    /// **到头不循环**——首题按左、末题按右都停在原地，避免连按方向键时绕回另一端。
    /// </summary>
    internal static int ChoiceNavTarget(int count, int current, int delta)
    {
        if (count <= 1 || delta == 0) return -1;
        var next = current + Math.Sign(delta);
        return next < 0 || next >= count ? -1 : next;
    }

    /// <summary>
    /// 把当前题目的提示与选项作为**普通输出**写进对话流（同时进回滚缓冲），之后
    /// <see cref="RenderChoiceLocked"/> 只是原地重绘高亮。调用方须持有 _lock。
    /// <para>
    /// 旧实现只用绝对定位把提示+选项画在滚动区最底部，会**直接盖掉刚打印的内容**
    /// （意图树最后几行、正文结尾），用户看到的就是「上面那块少了最后几行」；
    /// 被盖掉的部分还不在回滚缓冲里，翻历史也对不上。先占行再重绘之后，选项本身就是
    /// 一段正常记录，答完仍留在屏幕上。
    /// </para>
    /// <para>
    /// 多问题（锚点模式）：只打印**一次**、高度按整轮最大页预留（不足补空行），之后每答一题/
    /// 换题/复盘都在原位重绘。旧做法每答一题就「Advance + 空行 + 再打印一整块」，满屏时
    /// 每答一题上滚「块高 + 1」行——三道题答完，第一题早已滚出可视区（用户反馈「问题会上移」）。
    /// 预留高度超过可视区（题目太多/说明太长）时退回逐题打印：宁可滚动，不能截断。
    /// </para>
    /// <para>块前留空白（<see cref="OutputRhythm.GapLines"/> 行）：意图树/正文与提问是两段，不该贴在一起。</para>
    /// </summary>
    private static void EmitChoiceBlockLocked()
    {
        try
        {
            if (!_active || _barTop <= 1) return;
            if (!_choiceReview && (_choiceOptions is null || _choiceOptions.Count == 0)) return;
            var width = Math.Max(20, SafeWindowWidth());

            // 中区模式：块**不打印**（屏幕上由 AppendChoiceDockLocked 逐帧重绘，打印会重复一份）。
            // 对话流里的记录在模态结束时补：那时中区刚好让出同样多的行，补印基本不会触发上滚
            // （见 FinishChoiceDockPageLocked）。
            if (ChoiceInDock)
            {
                _choiceBlockLines = BuildChoiceLayoutLocked(width).Lines.Count;
                _choiceSlot.Invalidate();
                _choiceTailPrint = null;
                return;
            }

            // 提问是独立的一段：与上面的意图树/正文之间空一行（同类不重复空）。
            OutputRhythm.Begin(BlockKind.Choice);

            var layout = BuildChoiceLayoutLocked(width);
            var lines = layout.Lines;

            // 复盘页**永远不锚定**（`!_choiceReview`）：它比任何答题页都高，按它预留在整轮里
            // 会一直空着几行。放得下就原地重绘（走 RenderChoiceLocked，不经过这里），
            // 放不下就由 EnterChoiceReviewLocked 抹掉预留区后在这里按普通输出打印一次。
            var anchor = !_choiceReview && _choiceQuestions is { Count: > 1 }
                ? ComputeChoiceAnchorHeightLocked(width)
                : 0;
            var maxRows = Math.Max(1, _regionBottom - 1);
            if (anchor > maxRows) anchor = 0; // 放不下：退回逐题打印

            // 顶对齐：块第一行**永远**落在同一行，换页时标签条与题干不上下跳；空行垫在下面，
            // 之后被重绘抹白。底对齐会让页高不同时题干每次换页都移动，等于换了个方向的上移。
            var printLines = anchor > 0
                ? lines.Concat(Enumerable.Repeat("", Math.Max(0, anchor - lines.Count))).ToList()
                : lines;

            // 走 Console 输出通道：BarTextWriter 同时写回滚缓冲，并保证光标在滚动区内。
            // 末尾不留换行：光标停在最后一行行尾，重绘时按这一行反推块位置（见 FrameSlot.ReportBottom）。
            Console.Write(string.Join('\n', printLines));

            var lastRow = Console.CursorTop - WindowTopOffset + 1; // 块最后一行的屏幕行（1 基）
            _choiceSlot.ReportBottom = Math.Clamp(lastRow, 1, Math.Max(1, _regionBottom));
            _choiceBlockLines = lines.Count;

            if (anchor > 0)
            {
                _choiceSlot.Reserve(_choiceSlot.ReportBottom, anchor);
                // 回滚缓冲里追加的正是这几行：模态结束时用最终页把它们换掉。
                _choiceTailPrint = printLines;
            }
            else
            {
                _choiceSlot.Invalidate();
                _choiceTailPrint = null;
            }
        }
        catch { }
    }

    /// <summary>
    /// 整轮多问题**答题页**所需的块高（调用方须持有 _lock）：取每一题、每个高亮位置的最大行数。
    /// 答题页之间高矮接近，按最大值预留即可稳定换题。
    /// </summary>
    private static int ComputeChoiceAnchorHeightLocked(int width)
        => ComputeChoiceAnchorHeight(_choiceQuestions, width);

    /// <summary>
    /// 同上，纯函数供 E2E：给整轮多问题预估固定块高（0 表示不需要锚点）。
    /// <para>
    /// **复盘页不参与估算**：它是逐题罗列 + 三选一，比任何答题页都高，按它预留会让整轮
    /// 多出 4~6 行空白（用户反馈「预留的高度有些大」）。进复盘时如果放不下，
    /// 由 <see cref="EnterChoiceReviewLocked"/> 降级为「在区域底部重新打印」——
    /// 那是整轮最后一次翻页，一次上滚可以接受，远好过从第一题起就一直空着几行。
    /// </para>
    /// </summary>
    internal static int ComputeChoiceAnchorHeight(IReadOnlyList<ChoiceQuestion>? questions, int width)
    {
        if (questions is null || questions.Count == 0) return 0;
        // 已答态只把 `[ ]` 换成 `[x]`，显示宽度不变，按全未答估算即可。
        var chips = BuildChoiceChips(questions, _ => false);
        var max = 0;
        foreach (var q in questions)
        {
            // 逐个候选取最大值：带 preview 的候选会走分栏，而不同候选的框图行数不同，
            // 只按 highlight=-1（不分栏）估会低估换高亮后的页高，锚点区放不下就得上滚。
            for (var h = -1; h < q.Options.Count; h++)
            {
                var layout = BuildChoiceLayout(
                    chips, q.Prompt, ChoiceHint(q.MultiSelect, q.AddCustom, questions.Count > 1),
                    q.Options, q.AddDiscuss, q.MultiSelect, width,
                    addCustom: q.AddCustom, custom: "", highlight: h, selected: null);
                max = Math.Max(max, layout.Lines.Count);
            }
        }
        return max;
    }

    /// <summary>
    /// 整轮（答题页 + 复盘页）最高页的行数——中区要装下**最高那一页**，翻页才不会跳。
    /// 复盘页高度可直接算出（<see cref="BuildChoiceReviewLayout"/> 是定长的），不必等答案齐了再量。
    /// </summary>
    internal static int ComputeChoiceRoundHeight(IReadOnlyList<ChoiceQuestion>? questions, int width)
    {
        if (questions is null || questions.Count == 0) return 0;
        var pages = ComputeChoiceAnchorHeight(questions, width);
        // 复盘页：标签条（多题才有）+「复核答案」+ 每题一行 +「确认提交？」+ 三个选项。
        var review = (questions.Count > 1 ? 1 : 0) + 1 + questions.Count + 1 + ReviewOptions.Length;
        return Math.Max(pages, review);
    }

    /// <summary>
    /// 决定整轮走「中区」还是「打印进对话流 + 锚定」（调用方须持有 _lock，开题时调用一次）。
    /// <para>
    /// 中区只占窗口高度的 <see cref="DockMaxPercent"/>%，而复盘页至少要「题数 + 5」行、带预览的
    /// 答题页更高，所以这道门必须开在**开题前**：整轮装得下才走中区，装不下就整轮退回旧路径。
    /// 中途再切换的话，屏幕上会一半是重绘的块、一半是打印进历史的块。
    /// </para>
    /// </summary>
    private static bool TryEnterChoiceDockLocked(int width)
    {
        var h = SafeWindowHeight();
        var cap = ComputeDockCap(h, InfoRowCount);
        var need = _choiceQuestions is { Count: > 0 }
            ? ComputeChoiceRoundHeight(_choiceQuestions, width)
            : BuildChoiceLayoutLocked(width).Lines.Count;
        _choiceDockRows = need > 0 && need <= cap ? need : 0;
        return _choiceDockRows > 0;
    }

    /// <summary>取窗口高度（控制台不可用时回落到 24）。</summary>
    private static int SafeWindowHeight()
    {
        try { return Math.Max(1, Console.WindowHeight); }
        catch { return 24; }
    }


    /// <summary>选项模态是否处于打开状态（答题页或复盘页）。</summary>
    private static bool ChoiceActive => _choiceOptions is not null || _choiceReview;

    /// <summary>当前题里「输入自定义回答」行的下标；未启用为 -1。</summary>
    private static int ChoiceCustomIndex => _choiceAddCustom ? _choiceOptions?.Count ?? 0 : -1;

    /// <summary>当前题里「沟通讨论」行的下标；未启用为 -1。</summary>
    private static int ChoiceDiscussIndex
        => _choiceDiscuss ? (_choiceOptions?.Count ?? 0) + (_choiceAddCustom ? 1 : 0) : -1;

    /// <summary>
    /// 选项模态是否处于「编辑自定义回答」态：答题页、启用了自定义行、高亮正停在它上面。
    /// 此态下下方输入栏渲染的是 <see cref="_choiceInput"/>，按键也交给 <see cref="RouteChoiceEditKeyLocked"/>。
    /// </summary>
    private static bool ChoiceEditingCustomLocked()
        => !_choiceReview && _choiceOptions is not null && _choiceAddCustom
           && _choiceHighlight == ChoiceCustomIndex;

    /// <summary>把编辑缓冲同步回 <see cref="_choiceCustom"/>（布局、提交、槽位与 E2E 读的都是它）。</summary>
    private static void SyncChoiceCustomLocked()
        => _choiceCustom = _choiceInput.Input;

    /// <summary>装载 / 清空自定义回答编辑缓冲（光标落到末尾）。</summary>
    private static void LoadChoiceInputLocked(string text) => _choiceInput.ReplaceInput(text);

    /// <summary>在自定义回答里直接打字时输入栏的占位提示（空内容时显示）。</summary>
    internal const string ChoiceCustomPlaceholder = "输入自定义回答，Enter 确认，Esc 取消";

    /// <summary>当前题的总行数（候选 + 自定义 + 沟通讨论）。</summary>
    private static int ChoiceRowCount
        => (_choiceOptions?.Count ?? 0) + (_choiceAddCustom ? 1 : 0) + (_choiceDiscuss ? 1 : 0);

    /// <summary>
    /// 按当前状态生成整块的行（答题页或复盘页）。调用方须持有 _lock。
    /// 与 <see cref="FormatChoiceBlock"/> 共用同一套渲染，保证「打印」与「重绘」逐字一致。
    /// </summary>
    private static ChoiceLayout BuildChoiceLayoutLocked(int width)
    {
        if (_choiceReview)
        {
            return BuildChoiceReviewLayout(
                BuildChoiceChips(), _choiceQuestions, _choiceAnswerSlots,
                ReviewOptions, _choiceReviewHighlight, width);
        }
        return BuildChoiceLayout(
            BuildChoiceChips(), _choicePrompt, ChoiceHint(),
            _choiceOptions ?? Array.Empty<OptionSpec>(), _choiceDiscuss, _choiceMulti, width,
            _choiceAddCustom, _choiceCustom, _choiceHighlight, _choiceSelected);
    }

    /// <summary>
    /// 多问题模式顶部的标签条（对标截图）：每题一个 <c>[x] 短标题</c> / <c>[ ] 短标题</c>，
    /// 末尾固定一个 <c>[+] 提交</c>。单题返回空串（不占行）。
    /// 只用 ASCII：截图里的 <c>✓</c> / <c>←</c> / <c>→</c> 都是 East-Asian Ambiguous 字符，
    /// 中文终端按双列渲染会让标签条整体错列。
    /// </summary>
    private static string BuildChoiceChips()
        => BuildChoiceChips(
            _choiceQuestions,
            i => _choiceAnswerSlots is not null
                && i < _choiceAnswerSlots.Count
                && _choiceAnswerSlots[i] is not null);

    /// <summary>同上，但已答状态由调用方给定（锚点高度要在开题前预估所有页，纯函数供 E2E）。</summary>
    internal static string BuildChoiceChips(IReadOnlyList<ChoiceQuestion>? questions, Func<int, bool>? answered)
    {
        if (questions is null || questions.Count <= 1) return "";
        var sb = new StringBuilder();
        for (var i = 0; i < questions.Count; i++)
        {
            if (i > 0) sb.Append("  ");
            var done = answered is not null && answered(i);
            sb.Append(done ? "[x] " : "[ ] ").Append(ShortChipTitle(questions[i].Title));
        }
        sb.Append("  [+] 提交");
        return sb.ToString();
    }

    /// <summary>标签条上的短标题：按显示宽度截到 10 列，超出以 ASCII "..." 结尾。</summary>
    internal static string ShortChipTitle(string? title)
    {
        var text = (title ?? "").ReplaceLineEndings(" ").Trim();
        if (text.Length == 0) return "?";
        if (DisplayWidth(text) <= 10) return text;
        var sb = new StringBuilder();
        var used = 0;
        foreach (var ch in text)
        {
            var cw = IsWide(ch) ? 2 : 1;
            if (used + cw > 7) break;
            sb.Append(ch);
            used += cw;
        }
        return sb.Append("...").ToString();
    }

    /// <summary>答题页的操作提示（只在答题页出现；复盘页另给提示）。</summary>
    private static string ChoiceHint()
        => ChoiceHint(_choiceMulti, _choiceAddCustom, _choiceQuestions is { Count: > 1 });

    /// <summary>同上的纯函数版本（锚点高度预估要对每一题分别算）。</summary>
    internal static string ChoiceHint(bool multiSelect, bool addCustom, bool multipleQuestions)
    {
        var parts = new List<string>();
        if (multiSelect) parts.Add("空格 勾选");
        if (addCustom) parts.Add("选中自定义行直接打字");
        parts.Add("Enter 提交");
        // 只写中文措辞，不写 Tab/←/→ 这类符号：←→ 是 East-Asian Ambiguous，
        // 中文终端按双列渲染会让整行错列（与标签条用 [x] 而不是 ✓ 同一原因）。
        if (multipleQuestions) parts.Add("Tab/左右键 换题");
        return "（" + string.Join("、", parts) + "）";
    }

    /// <summary>
    /// 选项块的纯文本渲染（提示行 + 每个选项一行，行间 <c>\n</c>，末尾不换行）。
    /// 每行按显示宽度裁剪到 <paramref name="width"/>-1，避免超宽行在窗口里折行。
    /// 纯函数，供 <see cref="EmitChoiceBlockLocked"/> 与 E2E 直接断言。
    /// </summary>
    internal static string FormatChoiceBlock(
        string header, string prompt, string multiHint,
        IReadOnlyList<OptionSpec> options, bool discuss, bool multiSelect, int width,
        bool addCustom = false, string custom = "", int highlight = -1, IReadOnlyCollection<int>? selected = null)
        => string.Join('\n', BuildChoiceLayout(
            header, prompt, multiHint, options, discuss, multiSelect, width,
            addCustom, custom, highlight, selected).Lines);

    /// <summary>
    /// 一块选项/复盘内容的渲染结果（<see cref="RenderBlock"/> 的派生）：每行文本 + 需要高亮的行
    /// + 标签条/题干行（着色用）。继承统一类型后，绘制入口只有 <see cref="PaintBlock.Build"/>，
    /// 「截断到 w-1 再补齐」这条纪律不再由每个覆盖层各写一遍。
    /// <para>
    /// <see cref="SplitChars"/> 非 null 表示整块走了「左选项 / 右预览」分栏：第 i 项是第 i 行里
    /// 右侧预览的**字符**下标（0 表示该行没有右侧内容）。记字符下标而不是显示列，是因为左栏含
    /// 中文时两者不等，按列切会把字符串切坏；右栏着色需要按这个下标分段。
    /// </para>
    /// </summary>
    internal sealed record ChoiceLayout(
        List<string> Lines, int HighlightLine, int ChipsLine, int PromptLine,
        IReadOnlyList<int>? SplitChars = null) : RenderBlock(Lines);

    /// <summary>
    /// 选项块的分行渲染（纯函数，供 <see cref="FormatChoiceBlock"/>、终端重绘与 E2E 共用）：
    ///  - 第 1 行：标签条（多问题才有）；
    ///  - 第 2 行：题干 + 操作提示；
    ///  - 之后每个候选一行，带 Description 的候选再跟一行缩进说明（缩进到正文列）；
    ///  - 末尾可选「输入自定义回答」（直接打字）与「沟通讨论」。
    /// </summary>
    internal static ChoiceLayout BuildChoiceLayout(
        string header, string prompt, string multiHint,
        IReadOnlyList<OptionSpec> options, bool discuss, bool multiSelect, int width,
        bool addCustom = false, string custom = "", int highlight = -1, IReadOnlyCollection<int>? selected = null)
    {
        var limit = Math.Max(1, width - 1);
        var lines = new List<string>();
        var chipsLine = -1;
        var promptLine = -1;

        if (!string.IsNullOrEmpty(header))
        {
            chipsLine = lines.Count;
            lines.Add(TruncateToWidth(header, limit));
        }
        promptLine = lines.Count;
        lines.Add(TruncateToWidth($"{prompt}{multiHint}", limit));

        // 选项列表的起始行（预览从这一行起右对齐）：说明行会折行，行数不固定，
        // 只能在加第一个候选之前记下来，不能事后反推。
        var optionStart = lines.Count;

        var selectedSet = selected is null
            ? new HashSet<int>()
            : selected as HashSet<int> ?? new HashSet<int>(selected);
        var customIndex = addCustom ? options.Count : -1;
        var discussIndex = discuss ? options.Count + (addCustom ? 1 : 0) : -1;
        var indent = ChoiceTextIndentFor(multiSelect);
        var highlightLine = promptLine;

        for (var i = 0; i < options.Count; i++)
        {
            var isHighlight = i == highlight;
            if (isHighlight) highlightLine = lines.Count;
            lines.Add(TruncateToWidth(FormatChoiceLine(isHighlight, multiSelect, selectedSet.Contains(i), false, i, options[i].Title), limit));
            if (!string.IsNullOrEmpty(options[i].Description))
            {
                // 说明缩进到正文列，与选项标题左对齐（截图里每个候选下面那行解释）。
                var budget = Math.Max(8, limit - indent);
                foreach (var piece in IntentionPlugin.WrapToWidth(options[i].Description!, budget))
                    lines.Add(TruncateToWidth(new string(' ', indent) + piece, limit));
            }
        }

        if (addCustom)
        {
            var isHighlight = highlight == customIndex;
            if (isHighlight) highlightLine = lines.Count;
            var text = string.IsNullOrEmpty(custom)
                ? $"{ChoiceResult.CustomLabel}（直接打字）"
                : $"{ChoiceResult.CustomLabel}: {custom}";
            lines.Add(TruncateToWidth(FormatChoiceLine(isHighlight, multiSelect, false, true, customIndex, text), limit));
        }

        if (discuss)
        {
            var isHighlight = highlight == discussIndex;
            if (isHighlight) highlightLine = lines.Count;
            lines.Add(TruncateToWidth(FormatChoiceLine(isHighlight, multiSelect, false, true, discussIndex, ChoiceResult.DiscussLabel), limit));
        }

        // 排版预览分栏：高亮候选带 preview 时，把示意画在右侧（左选项、右预览）。
        // 触发条件放在最后，是为了让竖向排版在「没有预览 / 窗口太窄」时**逐字不变**——
        // 3.213 / 3.214 那些用例断言的是完整字符串。
        var split = TrySplitPreview(lines, optionStart, options, highlight, width);
        return split is null
            ? new ChoiceLayout(lines, highlightLine, chipsLine, promptLine)
            : new ChoiceLayout(split.Value.Lines, highlightLine, chipsLine, promptLine, split.Value.SplitChars);
    }

    /// <summary>分栏触发的**最小总宽度**：再窄左栏就放不下一句中文标题了。</summary>
    internal const int PreviewMinWidth = 90;
    /// <summary>左栏最小宽度（列）：低于它宁可放弃预览，也要保证选项本身可读。</summary>
    internal const int PreviewMinLeftCols = 24;
    /// <summary>预览最宽列数：再宽就喧宾夺主，而且挪走左栏的宽度。</summary>
    internal const int PreviewMaxCols = 46;
    /// <summary>预览最多显示几行：超出以 <c>...</c> 收尾。</summary>
    internal const int PreviewMaxLines = 16;
    /// <summary>左右之间的分隔符：只用 ASCII，理由同 <see cref="FormatChoiceLine"/>。</summary>
    internal const string PreviewSeparator = " | ";

    /// <summary>
    /// 把高亮候选的 <see cref="OptionSpec.Preview"/> 画到左栏右侧（纯函数）。
    /// 返回 null 表示不分栏（窗口太窄 / 没有任何候选带预览），此时排版必须与改动前逐字一致。
    /// <para>
    /// 预览从**选项列表第一行**起顶格对齐——题干与标签条留在左栏，右侧整块属于高亮的那个候选，
    /// 换高亮时整块预览跟着换。行数取左右较大者，短的一侧补空格行，保证每行等宽。
    /// </para>
    /// </summary>
    private static (List<string> Lines, IReadOnlyList<int> SplitChars)? TrySplitPreview(
        List<string> lines, int optionStart, IReadOnlyList<OptionSpec> options, int highlight, int width)
    {
        if (width < PreviewMinWidth || options.Count == 0) return null;
        if (highlight < 0 || highlight >= options.Count) return null;
        if (string.IsNullOrWhiteSpace(options[highlight].Preview)) return null;
        if (optionStart < 0 || optionStart > lines.Count) return null;

        var preview = RenderPreviewLines(options[highlight].Preview!, width, out var paneCols);
        if (preview.Count == 0) return null;

        var leftCols = width - 1 - paneCols - PreviewSeparator.Length;
        if (leftCols < PreviewMinLeftCols) return null;

        var result = new List<string>(Math.Max(lines.Count, optionStart + preview.Count));
        var splitChars = new List<int>(Math.Max(lines.Count, optionStart + preview.Count));

        for (var i = 0; i < lines.Count; i++)
        {
            // 题干 / 标签条在预览上方，右侧没有内容：原样保留，**不**补空格到左栏宽——
            // 补了会在行尾留下一长串空白，复制这段文字时会带出去。
            if (i < optionStart)
            {
                result.Add(lines[i]);
                splitChars.Add(0);
                continue;
            }
            // 走 PaintBlock.Fit（ANSI 感知）：左栏一旦含颜色序列，按 DisplayWidth 补白会少补空格。
            var text = PaintBlock.Fit(lines[i], leftCols);
            var p = i - optionStart;
            var right = p < preview.Count ? preview[p] : "";
            result.Add(text + PreviewSeparator + right);
            splitChars.Add(text.Length + PreviewSeparator.Length);
        }

        // 预览比左栏长：右侧多出来的行左栏留空（只有预览）
        for (var p = lines.Count - optionStart; p < preview.Count; p++)
        {
            var left = new string(' ', leftCols);
            result.Add(left + PreviewSeparator + preview[p]);
            splitChars.Add(leftCols + PreviewSeparator.Length);
        }

        return (result, splitChars);
    }

    /// <summary>
    /// 把预览文本规范成等宽的若干行：换行归一 → tab 换 4 空格 → 剥 ANSI → 逐行裁到栏宽 →
    /// 截到 <see cref="PreviewMaxLines"/> 行（超出时末行加 <c>...</c>）。
    /// 预览是模型给的纯文本框图，刻意不做换行重排——重新折行会把画框拆散。
    /// </summary>
    private static List<string> RenderPreviewLines(string preview, int width, out int paneCols)
    {
        var raw = preview.ReplaceLineEndings("\n").Replace("\t", "    ");
        raw = ScrollbackBuffer.StripAnsi(raw);
        var all = raw.Split('\n').Select(l => l.TrimEnd()).ToList();
        while (all.Count > 0 && all[^1].Length == 0) all.RemoveAt(all.Count - 1);

        var widest = all.Count == 0 ? 0 : all.Max(DisplayWidth);
        paneCols = Math.Clamp(widest, 20, Math.Min(PreviewMaxCols, Math.Max(20, width / 2 - 4)));

        var lines = new List<string>();
        for (var i = 0; i < all.Count && i < PreviewMaxLines; i++)
            lines.Add(TruncateToWidth(all[i], paneCols));
        if (all.Count > PreviewMaxLines)
        {
            // 末行换成省略标记：宁可明确告诉用户「下面还有」，也不要静默截断
            if (lines.Count == 0) lines.Add("...");
            else lines[^1] = TruncateToWidth("...", paneCols);
        }
        return lines;
    }

    /// <summary>
    /// 复盘页渲染（对标截图的 Review your answers）：**每题一行**「题干 => 答案」，
    /// 最后给「提交答案 / 返回修改 / 取消」三选一。纯函数，供 E2E 直接断言。
    /// <para>
    /// 每题一行是有意为之：复盘页只是最后确认一次，前面刚答过的内容都还在屏幕上；
    /// 两行式（题干一行 + 答案缩进两行）会让整块高度变成 3×题数，而它不用来预留定点块
    /// ——见 <see cref="EnterChoiceReviewLocked"/>。
    /// </para>
    /// </summary>
    internal static ChoiceLayout BuildChoiceReviewLayout(
        string header, IReadOnlyList<ChoiceQuestion>? questions, IReadOnlyList<ChoiceResult?>? answers,
        IReadOnlyList<string> reviewOptions, int highlight, int width)
    {
        var limit = Math.Max(1, width - 1);
        var lines = new List<string>();
        var chipsLine = -1;
        if (!string.IsNullOrEmpty(header))
        {
            chipsLine = lines.Count;
            lines.Add(TruncateToWidth(header, limit));
        }

        // 题干与答案都用 ASCII 标记（`- ` / `=> `）：`●` 与 `→` 都是 East-Asian Ambiguous，
        // 中文终端按双列渲染会让答案行整体右移一列。
        lines.Add(TruncateToWidth("复核答案", limit));
        var count = Math.Min(questions?.Count ?? 0, answers?.Count ?? 0);
        for (var i = 0; i < count; i++)
            lines.Add(FormatReviewLine(questions![i], answers![i], limit));

        lines.Add(TruncateToWidth("确认提交？", limit));
        var highlightLine = lines.Count;
        for (var i = 0; i < reviewOptions.Count; i++)
        {
            var isHighlight = i == highlight;
            if (isHighlight) highlightLine = lines.Count;
            lines.Add(TruncateToWidth(FormatChoiceLine(isHighlight, false, false, false, i, reviewOptions[i]), limit));
        }
        return new ChoiceLayout(lines, highlightLine, chipsLine, -1);
    }

    /// <summary>
    /// 复盘页的一行：<c>- 题干 =&gt; 答案</c>，超出宽度按显示宽度截断并以 ASCII <c>...</c> 收尾。
    /// 截断只是显示层——提交给模型的仍然是完整答案。
    /// </summary>
    internal static string FormatReviewLine(ChoiceQuestion question, ChoiceResult? answer, int limit)
    {
        var text = $"- {question.Title} => {DescribeAnswer(question, answer)}".ReplaceLineEndings(" ");
        return DisplayWidth(text) <= limit ? text : TruncateToWidth(text, Math.Max(1, limit - 3)) + "...";
    }

    /// <summary>把一题的答案渲染成一句话（多选以「、」连接，自定义文字原样带出）。</summary>
    internal static string DescribeAnswer(ChoiceQuestion question, ChoiceResult? answer)
    {
        if (answer is not { } r) return "（未作答）";
        if (r.IsDiscuss) return ChoiceResult.DiscussLabel;
        if (r.IsCancel) return "（已取消）";
        var picked = r.Selections
            .Where(idx => idx >= 0 && idx < question.Options.Count)
            .Select(idx => question.Options[idx].Title)
            .ToList();
        if (r.CustomText is { Length: > 0 } custom) picked.Add(custom);
        return picked.Count == 0 ? "（未选择）" : string.Join("、", picked);
    }

    /// <summary>
    /// 选项答完后把光标移到提示块下面一行，并给对话流补一个换行。调用方须持有 _lock。
    /// 不做这一步的话，后续工具结果/正文会从模态重绘后的光标位置继续写，
    /// 直接盖掉最后一行选项（「4) 沟通讨论」被 `+ show_intent` 吃掉就是这个原因）。
    /// </summary>
    private static void AdvanceBelowChoiceLocked()
    {
        try
        {
            var bottom = _choiceSlot.ReportBottom;
            var row = bottom > 0 ? Math.Min(bottom, Math.Max(1, _regionBottom)) : 0;
            _choiceSlot.ReportBottom = 0;
            if (!_active || row <= 0) return;
            _stdout?.Write($"\x1b[{row};1H\n"); // 行首换行：在区域底行会触发一次上滚
            _scrollback.Append("\n");
        }
        catch { }
    }

    private static void RenderChoiceLocked()
    {
        try
        {
            // 选项弹窗可以画在历史视窗之上：不要在这里回退到实时视图（否则用户一翻历史就被拉回最新，
            // 且 RenderLiveViewLocked → RenderChoiceLocked 会形成无限互递归）。
            var w = SafeWindowWidth();
            if (!ChoiceActive || _barTop <= 1) return; // 栏体尚未布局/窗口过小：不画（否则会画到第 1 行）

            // 中区模式：块画在中区（滚动区之外），翻历史也不会被整区重绘抹掉——
            // 这是分区相对旧锚定方案最大的好处，不需要 FrameSlot 那套「重绘后再补画」。
            if (ChoiceInDock)
            {
                if (_dockRows <= 0 || _dockTop <= 0) return;
                var sbDock = new StringBuilder();
                AppendChoiceDockLocked(sbDock, _dockTop, _dockRows, w);
                sbDock.Append(CaretRestoreSequence());
                _stdout?.Write(sbDock.ToString());
                return;
            }

            var layout = BuildChoiceLayoutLocked(w);
            var lines = layout.Lines;
            if (lines.Count == 0) return;

            // 块行数多于可视行数时只画跟随高亮的窗口：否则高亮移出屏幕，用户看到的就是「上下键没反应」。
            // 锚点模式下可视行数是**预留高度**，不是当前页行数——页短了也要按预留区定窗口/起点。
            // 窗口变窄后行数可能超过开题时的预留（说明行折行变多）：此时退回底部窗口重绘，
            // 宁可块下移也不能把超出的行裁掉（裁剪 = 选项凭空消失）。
            // 翻历史（PgUp/PgDn）时**仍然锚定**：块本来就画在屏幕固定行上，历史在块后面翻页，
            // 一旦退回底部兜底位置，块又会跳一格——那正是用户反馈的「问题往上跑」。
            var maxRows = Math.Max(1, _regionBottom - 1);
            var anchorMode = _choiceSlot.WithinRegion(_regionBottom) && lines.Count <= _choiceSlot.Height;
            var total = anchorMode ? Math.Max(_choiceSlot.Height, lines.Count) : lines.Count;
            var (first, shown) = ComputeChoiceWindow(total, layout.HighlightLine, maxRows);

            // 起点优先级：
            //  ① 锚点模式：钉在开题时算好的块顶，**换题/复盘/翻历史都不动**（这正是修上移的关键）。
            //     与打印时一致顶对齐，空行垫在预留区下部；
            //  ② 普通模式：画在 EmitChoiceBlockLocked 打印出来的位置（内容不足一屏时块不在屏幕底部）；
            //  ③ 兜底（块已被滚出区域 / 单题提问）：区域底部，由 ComputeChoiceWindow 负责滚动窗口。
            var start = Math.Max(1, _regionBottom - shown);
            if (anchorMode)
            {
                start = _choiceSlot.Top; // 与打印时一致：顶对齐
                first = 0;
            }
            else if (_scrollTop < 0 && _choiceSlot.ReportBottom > 0 && first == 0 && _choiceBlockLines == lines.Count)
            {
                var blockTop = _choiceSlot.ReportBottom - lines.Count + 1;
                if (blockTop >= 1 && _choiceSlot.ReportBottom <= _regionBottom) start = blockTop;
            }

            // 单帧 ANSI（PaintBlock.Build）：逐行定位 + 截断补白 + 一次写出，避免闪动。
            // 锚点模式把**整块预留区**都刷一遍：上一页比这一页高时，多出来的行必须抹掉。
            var cells = anchorMode ? Math.Max(0, _choiceSlot.Bottom - start + 1) : shown;
            var rows = new PaintBlock.Row[cells];
            for (var i = 0; i < rows.Length; i++)
            {
                var abs = first + i;
                if (abs >= lines.Count) { rows[i] = PaintBlock.Plain(""); continue; }
                var color = abs == layout.HighlightLine ? "\x1b[32m"
                    : abs == layout.ChipsLine ? "\x1b[90m"
                    : abs == layout.PromptLine ? "\x1b[33m"
                    : "\x1b[90m";
                // 分栏行：左段沿用本行配色，右段（预览）统一暗灰——框图是辅助信息，不该跟着高亮一起变绿。
                var splitAt = layout.SplitChars is { } sc && abs < sc.Count ? sc[abs] : 0;
                rows[i] = new PaintBlock.Row(lines[abs], color, splitAt, splitAt > 0 ? "\x1b[90m" : "");
            }
            _stdout?.Write(PaintBlock.Build(start, rows, Math.Max(0, w - 1)) + CaretRestoreSequence());
        }
        catch { }
    }

    /// <summary>
    /// 把系统光标放回输入栏插入符的 ANSI 序列（重绘选项块/中区之后调用：PaintBlock.Build 会把光标留在
    /// 最后一行行尾，不平回来，编辑自定义回答时的真实光标就跑到选项块上去了）。栏体未布局返回空串。
    /// </summary>
    private static string CaretRestoreSequence()
        => _caretRow > 0 ? $"\x1b[?25h\x1b[{_caretRow};{Math.Max(1, _caretCol)}H" : "";

    /// <summary>编辑自定义回答后的整帧重绘：选项块（中区模式由栏体带出）→ 输入栏（光标落在插入符）。</summary>
    private static void RenderChoiceEditFrameLocked()
    {
        if (!ChoiceInDock) RenderChoiceLocked();
        RenderBarLocked();
    }

    /// <summary>
    /// 高亮位置变化后的重绘：落在自定义行上时进入编辑态（装载编辑缓冲、输入栏切过去并显示光标），
    /// 离开时把输入栏切回主输入缓冲；两种切换都要刷新输入栏，只是移动高亮时不必重画栏体。
    /// </summary>
    private static void RenderChoiceAfterHighlightChangeLocked()
    {
        if (ChoiceEditingCustomLocked())
        {
            LoadChoiceInputLocked(_choiceCustom);
            RenderChoiceEditFrameLocked();
            return;
        }
        RenderChoiceLocked();
        if (_choiceBarEditShown) RenderBarLocked();
    }

    /// <summary>
    /// 渲染一行选项（纯函数，供 E2E 直接断言）。只用 ASCII：旧版高亮用 <c>▶</c>（U+25B6）、
    /// 多选用 <c>✓</c>（U+2713），两者都是 East-Asian Ambiguous 字符——中文终端按双列渲染时，
    /// 高亮行/已选行会比其它行宽一列，选项文字整体错列。
    /// <para>
    /// 结构对齐 Claude Code 的询问界面：单选 <c>&gt; 1. 标题</c>（正文列 5），
    /// 多选 <c>&gt; 1. [x] 标题</c>（正文列 9）。「沟通讨论」是动作行，不带勾选位。
    /// </para>
    /// </summary>
    internal static string FormatChoiceLine(
        bool highlight, bool multiSelect, bool selected, bool isDiscuss, int index, string text)
    {
        var arrow = highlight ? ">" : " ";
        if (isDiscuss) return $"{arrow} {index + 1}. {text}";
        return multiSelect
            ? $"{arrow} {index + 1}. {(selected ? "[x]" : "[ ]")} {text}"
            : $"{arrow} {index + 1}. {text}";
    }

    /// <summary>选项正文列（标题与说明行的左边界）：单选 5 列、多选 9 列。</summary>
    internal static int ChoiceTextIndentFor(bool multiSelect) => multiSelect ? 9 : 5;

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
        // 翻历史时 Esc 只回最新视图，**不取消提问**（答题页与复盘页都适用）：
        // 题干常是「按照这个计划做」这类，用户必须往上翻看全计划才能作答；
        // 看完按 Esc 想回去时若直接取消，整个提问就白问了。底边框提示「Esc 回到最新」与此一致。
        if (key.Key == ConsoleKey.Escape && !ShouldCancelChoiceOnEscape(inScrollView: _scrollTop >= 0))
        {
            // ExitScrollToLiveLocked → RenderLiveViewLocked 末尾会重画选项块，这里不用再画一次。
            ExitScrollToLiveLocked();
            return;
        }
        if (_choiceReview)
        {
            RouteChoiceReviewKey(key);
            return;
        }
        if (_choiceOptions is null) return;
        var count = ChoiceRowCount;

        // 高亮在「输入自定义回答」行：这一行是正文编辑态，交给下方输入栏的编辑路由。
        if (ChoiceEditingCustomLocked())
        {
            RouteChoiceEditKeyLocked(key);
            return;
        }

        // 括号粘贴：粘贴中的换行/制表符只是自定义回答的一部分，不能当成 Enter 提交或 Tab 换题——
        // 否则粘贴一句话就会把半截答案交上去。只在存在自定义行时生效：别的题型没有「粘贴」语义，
        // 不能让一个丢失的 [201~ 把 Enter 也吞掉。Esc 不在粘贴字符里，卡住时总能退出。
        if (_choicePasting && _choiceAddCustom && IsChoicePasteChar(key))
        {
            _choiceHighlight = ChoiceCustomIndex;
            LoadChoiceInputLocked(_choiceCustom);
            _choiceInput.InsertAtCursor(key.KeyChar is '\r' or '\n' or '\t' ? " " : key.KeyChar.ToString());
            SyncChoiceCustomLocked();
            RenderChoiceEditFrameLocked();
            return;
        }

        switch (key.Key)
        {
            case ConsoleKey.Enter:
                // 单选停在「输入自定义回答」行却一个字没敲：继续留在该行，不把空答案交上去。
                if (!_choiceMulti && _choiceHighlight == ChoiceCustomIndex && _choiceCustom.Trim().Length == 0)
                    break;
                CommitChoiceQuestionLocked(BuildCurrentAnswerLocked());
                break;
            case ConsoleKey.Escape:
                CommitChoiceQuestionLocked(ChoiceResult.Cancel());
                break;
            case ConsoleKey.Tab:
                // 多问题时在题目间切换（各题单选/多选相互独立）；单问题时是空操作。
                NavigateChoiceQuestionLocked((key.Modifiers & ConsoleModifiers.Shift) != 0);
                break;
            // 左右键与 Tab 同义（← 上一题 / → 下一题）：手放在方向键上时不必再去找 Tab。
            // 停在「输入自定义回答」行时不切题——那一行用户是在打字（左右键是移光标，见 RouteChoiceEditKeyLocked）。
            case ConsoleKey.LeftArrow when _choiceHighlight != ChoiceCustomIndex:
                NavigateChoiceQuestionLocked(shift: true);
                break;
            case ConsoleKey.RightArrow when _choiceHighlight != ChoiceCustomIndex:
                NavigateChoiceQuestionLocked(shift: false);
                break;
            case ConsoleKey.Spacebar:
                // 停在自定义回答行时已在上面的编辑路由里处理（空格是「打字」而不是「勾选」）。
                if (_choiceMulti && _choiceHighlight < _choiceOptions.Count)
                {
                    if (!_choiceSelected.Add(_choiceHighlight))
                        _choiceSelected.Remove(_choiceHighlight);
                    RenderChoiceLocked();
                }
                break;
            case ConsoleKey.Backspace:
                break; // 自定义回答行的退格在 RouteChoiceEditKeyLocked；其它行无操作
            case ConsoleKey.UpArrow:
                if (count > 0)
                {
                    _choiceHighlight = (_choiceHighlight - 1 + count) % count;
                    RenderChoiceAfterHighlightChangeLocked();
                }
                break;
            case ConsoleKey.DownArrow:
                if (count > 0)
                {
                    _choiceHighlight = (_choiceHighlight + 1) % count;
                    RenderChoiceAfterHighlightChangeLocked();
                }
                break;
            // 选项模态里也要能翻历史：PgUp/PgDn 只滚动滚动区，不改变高亮、不结束模态。
            case ConsoleKey.PageUp:
                ScrollByRowsLocked(-PageRowsLocked());
                break;
            case ConsoleKey.PageDown:
                ScrollByRowsLocked(PageRowsLocked());
                break;
            case ConsoleKey.Home:
                _choiceHighlight = 0;
                RenderChoiceAfterHighlightChangeLocked();
                break;
            case ConsoleKey.End:
                _choiceHighlight = count - 1;
                RenderChoiceAfterHighlightChangeLocked();
                break;
            default:
                // 启用了自定义行时，可打印字符**从任意高亮行**都直接落进「输入自定义回答」：
                // 用户往往一看到选项就开始敲自己的答案，高亮还停在第一项时若把字丢掉，
                // 表现就是「选了自定义回答却打不了字」。两条例外：
                //  - 数字键：高亮在选项上时仍是「按编号选第 N 项」的快捷选择；
                //    高亮已经在自定义行时数字就是正文（onCustom 分支在前，顺序不能反）。
                //  - Ctrl/Alt 组合键另有语义（粘贴、控制键），不当正文。
                if (_choiceAddCustom
                    && !char.IsControl(key.KeyChar)
                    && (key.Modifiers & (ConsoleModifiers.Control | ConsoleModifiers.Alt)) == 0)
                {
                    var onCustom = _choiceHighlight == ChoiceCustomIndex;
                    if (onCustom || key.KeyChar is not (>= '1' and <= '9'))
                    {
                        _choiceHighlight = ChoiceCustomIndex;
                        LoadChoiceInputLocked(_choiceCustom);
                        RouteChoiceEditKeyLocked(key);
                        break;
                    }
                }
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
                        else if (idx == ChoiceCustomIndex)
                        {
                            // 自定义回答行：只把高亮移过去，输入栏随即切到它的编辑缓冲，接着打字即可，不立即提交。
                            _choiceHighlight = idx;
                            LoadChoiceInputLocked(_choiceCustom);
                            RenderChoiceEditFrameLocked();
                        }
                        else
                        {
                            _choiceHighlight = idx;
                            CommitChoiceQuestionLocked(BuildCurrentAnswerLocked());
                        }
                    }
                }
                break;
        }
    }

    /// <summary>
    /// 选项模态「输入自定义回答」行的正文编辑路由（高亮停在该行时 <see cref="RouteChoiceKey"/> 转来这里）。
    /// 下方输入栏就是它的编辑框（<see cref="_choiceInput"/>）：可打印字符落进光标处，退格/Delete/←/→/Home/End
    /// 都在光标上操作（修复「输入的文字无法删除、没有光标」）；Enter 提交、Esc 取消、Tab 换题、
    /// ↑/↓ 离开自定义行回到选项列表（左右键让给光标，换题只留 Tab/Shift+Tab）。
    /// </summary>
    private static void RouteChoiceEditKeyLocked(ConsoleKeyInfo key)
    {
        // 编辑缓冲与 _choiceCustom 必须以 _choiceCustom 为准对齐：正常路径每次编辑都同步，
        // 这里兜的是外部直接改写 _choiceCustom 的情况（E2E 反射设字段），避免旧缓冲内容串进来。
        if (!string.Equals(_choiceInput.Input, _choiceCustom, StringComparison.Ordinal))
            LoadChoiceInputLocked(_choiceCustom);

        // 括号粘贴进行中：换行/制表符入正文（换成空格），绝不能当 Enter 提交。
        if (_choicePasting && IsChoicePasteChar(key))
        {
            _choiceInput.InsertAtCursor(key.KeyChar is '\r' or '\n' or '\t' ? " " : key.KeyChar.ToString());
            SyncChoiceCustomLocked();
            RenderChoiceEditFrameLocked();
            return;
        }

        switch (key.Key)
        {
            case ConsoleKey.Enter:
                // 单选停在「输入自定义回答」行却一个字没敲：继续留在该行，不把空答案交上去。
                if (!_choiceMulti && _choiceCustom.Trim().Length == 0)
                    break;
                CommitChoiceQuestionLocked(BuildCurrentAnswerLocked());
                // 换题后输入栏要跟着切换（退出编辑态 / 装载下一题的自定义缓冲）。
                if (ChoiceActive && (ChoiceEditingCustomLocked() || _choiceBarEditShown))
                    RenderBarLocked();
                return;
            case ConsoleKey.Escape:
                CommitChoiceQuestionLocked(ChoiceResult.Cancel());
                return;
            case ConsoleKey.Tab:
                NavigateChoiceQuestionLocked((key.Modifiers & ConsoleModifiers.Shift) != 0);
                return;
            case ConsoleKey.UpArrow:
            case ConsoleKey.DownArrow:
            {
                var count = ChoiceRowCount;
                if (count <= 0) return;
                _choiceHighlight = key.Key == ConsoleKey.UpArrow
                    ? (_choiceHighlight - 1 + count) % count
                    : (_choiceHighlight + 1) % count;
                RenderChoiceAfterHighlightChangeLocked();
                return;
            }
            case ConsoleKey.PageUp:
                ScrollByRowsLocked(-PageRowsLocked());
                return;
            case ConsoleKey.PageDown:
                ScrollByRowsLocked(PageRowsLocked());
                return;
            case ConsoleKey.U when key.Modifiers.HasFlag(ConsoleModifiers.Control):
                _choiceInput.Clear();
                SyncChoiceCustomLocked();
                RenderChoiceEditFrameLocked();
                return;
            default:
                // 其余（可打印字符、空格、Backspace 含裸 \x7f/\b、Delete、←/→、Home/End）交给输入缓冲状态机——
                // 判定与主输入栏同一套（见 InputBuffer.ApplyKey），不会出现「这里能打那里不能删」。
                _choiceInput.FeedKey(key, nextKeyQueued: false);
                SyncChoiceCustomLocked();
                RenderChoiceEditFrameLocked();
                return;
        }
    }

    /// <summary>括号粘贴期间哪些字符算「文本」：换行/制表符入正文（换成空格），其它非控制字符原样。</summary>
    private static bool IsChoicePasteChar(ConsoleKeyInfo key)
        => key.KeyChar is '\r' or '\n' or '\t' || !char.IsControl(key.KeyChar);

    /// <summary>把当前高亮行翻译成答案：候选 → 选中项；自定义行 → 自定义文字；讨论行 → 讨论。</summary>
    private static ChoiceResult BuildCurrentAnswerLocked()
    {
        if (_choiceHighlight == ChoiceDiscussIndex)
            return ChoiceResult.Discuss();
        if (_choiceHighlight == ChoiceCustomIndex)
        {
            // 多选时把已勾选项一并带上；没打字也没勾选则保持空（调用方会提示）。
            return ChoiceResult.Ok(_choiceMulti ? _choiceSelected : Array.Empty<int>(), _choiceCustom);
        }
        if (_choiceMulti)
            return ChoiceResult.Ok(_choiceSelected, _choiceCustom);
        return ChoiceResult.Ok(new[] { _choiceHighlight }, _choiceCustom);
    }

    /// <summary>复盘页按键：↑/↓ 在「提交答案 / 返回修改 / 取消」间移动，Enter 执行。</summary>
    private static void RouteChoiceReviewKey(ConsoleKeyInfo key)
    {
        var count = ReviewOptions.Length;
        switch (key.Key)
        {
            case ConsoleKey.Enter:
            {
                switch (_choiceReviewHighlight)
                {
                    case 1: // 返回修改：回到最后一题继续编辑
                        _choiceReview = false;
                        InitChoiceQuestionLocked(Math.Max(0, (_choiceQuestions?.Count ?? 1) - 1));
                        RenderBarLocked(); // 复盘页期间输入栏是主输入缓冲：回到答题页后按当前高亮切换
                        // 复盘页比答题页高：锚点块是复盘页那块时，这里会降级成重新打印一次
                        // （整轮最后一次翻页，可接受；反过来为答题页预留复盘页高度才是浪费）。
                        ShowChoicePageLocked();
                        break;
                    case 2: // 取消
                        _choiceAnswersTcs?.TrySetResult(
                            ChoiceAnswers.Cancelled(AnsweredSoFarLocked(), Math.Max(0, (_choiceQuestions?.Count ?? 1) - 1)));
                        break;
                    default: // 提交
                        _choiceAnswersTcs?.TrySetResult(ChoiceAnswers.From(AnsweredSoFarLocked()));
                        break;
                }
                break;
            }
            case ConsoleKey.Escape:
                _choiceAnswersTcs?.TrySetResult(
                    ChoiceAnswers.Cancelled(AnsweredSoFarLocked(), Math.Max(0, (_choiceQuestions?.Count ?? 1) - 1)));
                break;
            case ConsoleKey.UpArrow:
                _choiceReviewHighlight = (_choiceReviewHighlight - 1 + count) % count;
                RenderChoiceLocked();
                break;
            case ConsoleKey.DownArrow:
                _choiceReviewHighlight = (_choiceReviewHighlight + 1) % count;
                RenderChoiceLocked();
                break;
            case ConsoleKey.Home:
                _choiceReviewHighlight = 0;
                RenderChoiceLocked();
                break;
            case ConsoleKey.End:
                _choiceReviewHighlight = count - 1;
                RenderChoiceLocked();
                break;
            case ConsoleKey.PageUp:
                ScrollByRowsLocked(-PageRowsLocked());
                break;
            case ConsoleKey.PageDown:
                ScrollByRowsLocked(PageRowsLocked());
                break;
            default:
                if (key.KeyChar is >= '1' and <= '9')
                {
                    var idx = key.KeyChar - '1';
                    if (idx < count)
                    {
                        _choiceReviewHighlight = idx;
                        RouteChoiceReviewKey(new ConsoleKeyInfo('\0', ConsoleKey.Enter, false, false, false));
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
    ///  - 用户已在命令后手动输入参数（如 /learn 网络知识 内容）→ 保留原输入并提交；
    ///  - 有参命令（/resume、/config、/pm …）在参数还没输入时**不提交**，只把输入栏回填成
    ///    「命令 + 空格」并把光标停在参数位，等用户继续输入（Enter 与 Tab 都一样）——
    ///    否则空参数直接提交必然当场失败，用户还得重新打一遍命令；
    ///  - 无参命令（/skills、/help …）submitNow=true（Enter）整条排队提交；
    ///    false（Tab）只回填输入栏供继续编辑。
    /// </summary>
    private static void AcceptSuggestion(bool submitNow)
    {
        if (_suggestions is null || _suggestions.Count == 0) return;
        var pick = _suggestions[_suggestionHighlight];
        var text = ConfirmCommand();
        var submit = submitNow && InputBuffer.ShouldSubmitSuggestion(_buffer.Input, pick);
        // 有参命令回填后多留一个空格，光标正好落在参数位；无参命令保持原样。
        var filled = string.IsNullOrWhiteSpace(pick.Args) ? text : text + " ";

        // 提交路径直接清空输入缓冲（等同行发送），栏体恢复空输入待打字；
        // 回填路径保留补全结果（有参命令连同空格）供继续编辑。
        _buffer.ReplaceInput(submit ? "" : filled);
        DismissSuggestions();
        _prefillActive = false;
        _prefillText = "";

        if (submit && text.Length > 0)
        {
            EchoSubmittedLocked(text); // 与普通回车提交一致：回显到滚动区
            _submit?.Writer.TryWrite(text);
            RecordHistory(text); // 与普通回车提交一致：用候选提交的命令也进历史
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
        if (_suggestions is not null || ChoiceActive) return false;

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

    /// <summary>
    /// 重画搜索提示。搜索提示是中区占用者（优先级高于任务清单、低于选择模态），
    /// 行数不变，所以只重画中区那一块；中区尚未布局（窗口过小）时什么也不做。
    /// </summary>
    private static void RenderSearchLocked()
    {
        try
        {
            if (!_search.Active || _dockKind != DockKind.Overlay || _dockRows <= 0 || _dockTop <= 0) return;
            var sb = new StringBuilder();
            AppendOverlayDockLocked(sb, _dockTop, _dockRows, SafeWindowWidth());
            _stdout?.Write(sb.ToString());
        }
        catch { }
    }

    /// <summary>
    /// 搜索提示不再是独立覆盖行：它是中区占用者，收回由下一帧 <see cref="RenderBarLocked"/>
    /// 清空中区完成（调用方本来都会紧跟着重绘）。这里只清记账。
    /// </summary>
    private static void ClearSearchOverlayLocked()
    {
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
            var rows = _scrollback.BuildRowsWithLines(w, _renderRows);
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
            var rows = _scrollback.BuildRowsWithLines(w, _renderRows);
            var regionRows = Math.Max(1, _regionBottom);
            var maxTop = Math.Max(0, rows.Count - regionRows);
            var top = Math.Clamp(_scrollTop, 0, maxTop);
            _scrollTop = top;
            _stdout?.Write(PaintBlock.Wrapped(BuildScrollRows(top, rows, regionRows, w)));
            RenderScrollHintLocked();
            // 翻阅历史时选项弹窗会被整区重绘抹掉：重画一遍，保持「历史在上、选项固定在底部」。
            if (ChoiceActive) RenderChoiceLocked();
        }
        catch { }
    }

    /// <summary>
    /// 把从 <paramref name="top"/> 起的一屏可视行画成 ANSI 帧（滚动区整区重绘共用）。
    /// 选区高亮在逐行拼装里完成；截断/补白交给 <see cref="PaintBlock"/>。
    /// </summary>
    private static string BuildScrollRows(
        int top, IReadOnlyList<ScrollbackBuffer.VisualRow> rows, int regionRows, int width)
    {
        var painted = new PaintBlock.Row[regionRows];
        for (var i = 0; i < regionRows; i++)
        {
            var abs = top + i;
            var text = abs < rows.Count ? rows[abs].Text : "";
            if (_hasSelection && abs < rows.Count) text = ApplySelectionHighlightLocked(text, abs);
            painted[i] = PaintBlock.Plain(text);
        }
        return PaintBlock.Build(1, painted, Math.Max(0, width - 1), erase: true);
    }

    /// <summary>回到实时视图：按最近内容重绘整个滚动区域，光标放回实时行尾，再重绘栏体（恢复常规下边框提示）。</summary>
    private static void RenderLiveViewLocked()
    {
        try
        {
            if (!_active) return;
            var w = SafeWindowWidth();
            var rows = _scrollback.BuildRowsWithLines(w, _renderRows);
            var regionRows = Math.Max(1, _regionBottom);
            var start = Math.Max(0, rows.Count - regionRows);
            var lastRow = Math.Max(1, Math.Min(regionRows, rows.Count - start));
            var col = ScrollCursorColumn(_scrollback.CurrentDisplayWidth, w);
            _stdout?.Write(PaintBlock.Wrapped(
                BuildScrollRows(start, rows, regionRows, w)
                + $"\x1b[?25h\x1b[{lastRow};{col + 1}H"));
            RenderBarLocked();
            if (ChoiceActive) RenderChoiceLocked();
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

    /// <summary>
    /// 画中区（dock）的当前占用者。同一时刻只有一个（优先级见 <see cref="ResolveDockKind"/>），
    /// 行数由布局给好，这里不再二次裁剪——「算 3 行、画 4 行」会溢到输入框上边框。
    /// </summary>
    private static void AppendDockLocked(StringBuilder sb, int dockTop, int dockRows, DockKind kind, int width)
    {
        if (dockRows <= 0 || dockTop <= 0) return;
        switch (kind)
        {
            case DockKind.Tasks:
                AppendTaskPanelLocked(sb, dockTop, dockRows, width);
                break;
            case DockKind.Overlay:
                AppendOverlayDockLocked(sb, dockTop, dockRows, width);
                break;
            case DockKind.Choice:
                AppendChoiceDockLocked(sb, dockTop, dockRows, width);
                break;
        }
    }

    /// <summary>
    /// 命令候选 / 反向搜索提示画在中区。行数与内容形状和旧覆盖层一致，只是位置从
    /// 「栏体上边框上方、向上展开」改成「中区整块、顶对齐」——高度由布局预留，
    /// 不再需要在 <see cref="RenderBarLocked"/> 里临时把任务清单砍成 0 行来避让。
    /// </summary>
    private static void AppendOverlayDockLocked(StringBuilder sb, int dockTop, int dockRows, int width)
    {
        var rows = new PaintBlock.Row[dockRows];
        if (_suggestions is not null)
        {
            rows[0] = new PaintBlock.Row(SuggestionHeader, "\x1b[90m");
            var count = Math.Min(_suggestions.Count, Math.Max(0, dockRows - 1));
            for (var i = 0; i < count; i++)
            {
                var item = _suggestions[i];
                var isHighlight = i == _suggestionHighlight;
                // 箭头用 ASCII：`▶` 是 East-Asian Ambiguous 字符，中文终端按双列渲染时
                // 高亮行比其它行宽一列，候选的命令名会整体错列。分隔符同理用 ` - ` 而非 `—`(U+2014)。
                var arrow = isHighlight ? ">" : " ";
                rows[i + 1] = new PaintBlock.Row(
                    $"{arrow} {item.Command} {item.Args}  - {item.Description}",
                    isHighlight ? "\x1b[32m" : "\x1b[90m");
            }
        }
        else
        {
            // 反向搜索：换行用字面量 `\n` 表示（`⏎` 是 Ambiguous）。
            var match = _search.Match is null ? "无匹配" : _search.Match.Replace("\n", "\\n");
            rows[0] = new PaintBlock.Row(
                $"(反向搜索)'{_search.Query}': {match}{SearchHint}", "\x1b[33m");
        }
        sb.Append(PaintBlock.Build(dockTop, rows, Math.Max(0, width - 1)));
    }

    /// <summary>
    /// 选择模态画在中区：整块顶对齐、逐帧重绘，块比中区矮时下方补白。
    /// 走到这里说明开题时已确认整轮最高页装得下（见 <see cref="TryEnterChoiceDockLocked"/>）；
    /// 万一窗口变小导致装不下，退回「跟随高亮的滚动窗口」——宁可裁掉未高亮的行，也不能把高亮行挤出屏幕。
    /// </summary>
    private static void AppendChoiceDockLocked(StringBuilder sb, int dockTop, int dockRows, int width)
    {
        if (!ChoiceActive) return;
        var layout = BuildChoiceLayoutLocked(width);
        var lines = layout.Lines;
        if (lines.Count == 0) return;

        var (first, shown) = ComputeChoiceWindow(lines.Count, layout.HighlightLine, dockRows);
        var painted = new PaintBlock.Row[dockRows];
        for (var i = 0; i < dockRows; i++)
        {
            var abs = first + i;
            if (i >= shown || abs >= lines.Count) { painted[i] = PaintBlock.Plain(""); continue; }
            var color = abs == layout.HighlightLine ? "\x1b[32m"
                : abs == layout.ChipsLine ? "\x1b[90m"
                : abs == layout.PromptLine ? "\x1b[33m"
                : "\x1b[90m";
            // 分栏行：左段沿用本行配色，右段（预览）统一暗灰——框图是辅助信息，不该跟着高亮一起变绿。
            var splitAt = layout.SplitChars is { } sc && abs < sc.Count ? sc[abs] : 0;
            painted[i] = new PaintBlock.Row(lines[abs], color, splitAt, splitAt > 0 ? "\x1b[90m" : "");
        }
        sb.Append(PaintBlock.Build(dockTop, painted, Math.Max(0, width - 1)));
    }

    /// <summary>
    /// 把任务清单面板追加到 <paramref name="sb"/>。面板是**纯展示**：行数由布局算好传进来，
    /// 这里不再二次裁剪，避免「算 3 行、画 4 行」时溢出到相邻区域。
    /// 颜色与 <see cref="TodoPlugin.Format"/> 同一套：进行中亮色、待办白、已完成灰、标题暗灰加粗。
    /// </summary>
    private static void AppendTaskPanelLocked(StringBuilder sb, int taskTop, int taskRows, int width)
    {
        if (taskRows <= 0) return;
        var rows = TaskPanel.Build(TaskItemsToDraw, taskRows, Math.Max(1, width - InfoSideMargin * 2));
        // 左侧留 InfoSideMargin 列；PaintBlock 负责补齐到整行宽——面板行紧贴信息行上方，
        // 上一条滚动输出若更长会在右侧留下残迹。
        var indent = new string(' ', InfoSideMargin);
        var painted = new PaintBlock.Row[Math.Min(rows.Count, taskRows)];
        for (var i = 0; i < painted.Length; i++)
        {
            var row = rows[i];
            painted[i] = new PaintBlock.Row(indent + row.Text, row.Kind switch
            {
                TaskPanel.RowKind.Header => "\x1b[2;90m",
                TaskPanel.RowKind.Current => "\x1b[93m",
                TaskPanel.RowKind.Done or TaskPanel.RowKind.Overflow => "\x1b[90m",
                _ => "\x1b[37m",
            });
        }
        sb.Append(PaintBlock.Build(taskTop, painted, Math.Max(0, width - 1)));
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
            // 中区在翻阅历史期间保持可见：任务清单显示的是整轮进度，正是翻历史时最想确认的东西。
            // 行数/位置用上一帧布局实际给出的值：窗口过矮时 RenderBarLocked 已经砍过，
            // 这里若按期望值画回去会直接盖到输入框上边框。
            if (_dockRows > 0 && _dockTop > 0)
            {
                for (var r = _dockTop; r <= _dockTop + _dockRows - 1; r++)
                    sb.Append($"\x1b[{r};1H\x1b[2K");
                AppendDockLocked(sb, _dockTop, _dockRows, _dockKind, w);
            }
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
    /// 答题中（实时视图）的下边框提示（纯函数，供 E2E）：告诉用户历史能翻——
    /// 题干常是「按照这个计划做」，不往上翻根本没法判断选哪一项，但用户不会凭空猜到滚轮可用。
    /// 翻进历史后改由 <see cref="BuildScrollHint"/> 接管（那条提示才说明「Esc 回到最新」）。
    /// </summary>
    internal static string BuildChoiceScrollHint() => "滚轮/PgUp 翻历史，Esc 取消";

    /// <summary>
    /// 信息行当前该显示的提示（调用方须持有 _lock）：拖选/已选中优先于翻页与忙碌提示。
    /// </summary>
    private static string? InfoHintLocked()
    {
        if (_selecting) return BuildSelectionHint(true, null);
        if (_hasSelection) return BuildSelectionHint(false, _selStatus);
        if (_scrollTop >= 0) return BuildScrollHint(_scrollHasNew);
        // 答题中且没翻历史：提示「历史可翻」。题干常引用上文（「按照这个计划做」），
        // 用户得能往上翻；不提示的话没人会想到滚轮在模态里还能用。
        // 压在 _busy 之前：模态里 Ctrl+C 并不取消提问（按键走选项路由），显示「Ctrl+C 中断」是误导。
        if (ChoiceActive) return BuildChoiceScrollHint();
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

    /// <summary>滚轮事件（SGR 按钮号的 0x40 位）。</summary>
    internal static bool IsWheelEvent(int button) => (button & 0x40) != 0;

    /// <summary>
    /// 选项模态打开时某类鼠标事件是否放行（纯函数，供 E2E）：**只放行滚轮**。
    /// <para>
    /// 答题时经常要往上翻：题干本身就写着「按照这个计划做」，不看全计划根本没法判断选哪一项。
    /// 所以历史必须能翻。滚轮之所以曾经被整体禁掉，是因为会把块顶上移——那是旧问题
    /// （<see cref="RenderChoiceLocked"/> 当时要求 <c>_scrollTop &lt; 0</c> 才走锚点），
    /// 现在锚点在历史视图里照样钉死，滚轮可以放开。
    /// </para>
    /// <para>
    /// 左键拖选与右键粘贴继续拦：它们不是「看」而是「写」——拖选会冻结视窗并整区重绘，
    /// 右键会把剪贴板内容灌进答题状态，两者都会把弹窗抹掉。
    /// </para>
    /// </summary>
    internal static bool ShouldAllowMouseWhileChoice(int button) => IsWheelEvent(button);

    /// <summary>
    /// 一条 SGR 鼠标序列是否交给 <see cref="HandleMouseEventLocked"/> 处理（纯函数，供 E2E）。
    /// 非模态时与旧行为一致（合法序列就处理）；模态里只放行滚轮，见
    /// <see cref="ShouldAllowMouseWhileChoice"/>。
    /// </summary>
    internal static bool ShouldHandleMouseSequence(bool choiceActive, string? seq)
        => TryParseSgrMouse(seq, out var button, out _, out _)
           && (!choiceActive || ShouldAllowMouseWhileChoice(button));

    /// <summary>
    /// 模态里按 Esc 时该做什么（纯函数，供 E2E）：**正在翻历史 → 只回到最新视图，不取消提问**。
    /// <para>
    /// 翻历史看计划是答题的常规动作，看完本能地按 Esc 想回去；若仍然按「Esc = 取消」处理，
    /// 用户会在看清选项之后把整个提问误取消掉。实时视图里按 Esc 才是取消。
    /// 底边框提示（<see cref="BuildScrollHint"/>）写的正是「PgUp/PgDn 翻页，Esc 回到最新」，语义一致。
    /// </para>
    /// </summary>
    internal static bool ShouldCancelChoiceOnEscape(bool inScrollView) => !inScrollView;

    /// <summary>
    /// 处理一条 SGR 鼠标事件：滚轮（0x40 位）上下翻历史；右键按下粘贴（有选区时只取消选区）；
    /// **左键按下开始拖选、按住移动扩展选区、松开复制到剪贴板**（?1002 提供按住移动事件）。
    /// 调用方须持有 _lock；返回非 null 表示触发了剪贴板 I/O，调用方须先释放 _lock 再 await。
    /// </summary>
    private static Task? HandleMouseEventLocked(string seq)
    {
        if (!_fullscreen) return null;
        if (!TryParseSgrMouse(seq, out var button, out var col, out var row)) return null;

        var isRelease = seq[^1] == 'm';
        var isMotion = (button & 0x20) != 0;   // ?1002 按住拖动
        var isWheel = (button & 0x40) != 0;

        if (isWheel)                           // 滚轮
        {
            if (isRelease) return null;        // 释放事件不滚
            var down = (button & 0x03) == 1;
            ScrollByRowsLocked(down ? WheelRows : -WheelRows);
            return null;
        }

        if (IsRightClickPasteEvent(seq))       // 右键按下 → 粘贴；有选区时只取消选区（避免刚复制就被灌进输入框）
        {
            if (!ShouldPasteOnRightClick(_selecting, _hasSelection))
            {
                ClearSelectionLocked();
                RefreshAfterSelectionClearedLocked();
                return null;
            }
            return TryPasteClipboardAsync() ?? Task.CompletedTask;
        }

        var isLeft = (button & 0x03) == 0;
        if (isLeft && !isMotion && !isRelease)
        {
            BeginSelectionLocked(col, row);
            return null;
        }
        if (_selecting && isMotion)
        {
            ExtendSelectionLocked(col, row);
            return null;
        }
        if (_selecting && isRelease)
        {
            return FinishSelectionAsync();
        }

        return null;                           // 中键/其它移动与释放：吞掉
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
            var rows = _scrollback.BuildRowsWithLines(w, _renderRows);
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
            var rows = _scrollback.BuildRowsWithLines(w, _renderRows);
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

    /// <summary>
    /// 左键松开：提取选区文本写入剪贴板，保留高亮并在下边框显示结果。
    /// 写剪贴板是外部进程 I/O，放到锁外异步完成（结果落地时重新加锁刷新状态行）。
    /// </summary>
    private static Task? FinishSelectionAsync()
    {
        if (!_selecting) return null;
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
                return null;
            }

            var text = GetSelectionTextLocked();
            if (string.IsNullOrEmpty(text))
            {
                _hasSelection = false;
                _selStatus = "未选中文本";
                RenderScrollViewLocked();
                return null;
            }
            return CopySelectionAsync(text);
        }
        catch { return null; }
    }

    private static async Task CopySelectionAsync(string text)
    {
        try
        {
            var result = await ClipboardText.TryWriteAsync(text).ConfigureAwait(false);
            lock (_lock)
            {
                if (!_active) return;
                _selStatus = result.Success
                    ? $"已复制 {text.Length:N0} 字符到剪贴板，Esc 取消"
                    : $"复制失败：{result.Message}";
                RenderScrollViewLocked();
            }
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
                var rows = _scrollback.BuildRowsWithLines(SafeWindowWidth(), _renderRows);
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
        var rows = _scrollback.BuildRowsWithLines(SafeWindowWidth(), _renderRows);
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
            var frame = PaintBlock.Blank(startRow, count, width);
            if (frame.Length > 0) _stdout?.Write(frame);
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
        => PaintBlock.Fit(text, maxWidth);

    /// <summary>关闭命令建议：清状态并重绘栏体（候选是栏体布局的一部分，重绘即收回）。</summary>
    private static void DismissSuggestions()
    {
        _suggestions = null;
        _suggestionHighlight = 0;
        RenderBarLocked();
    }

    /// <summary>输入变更后刷新渲染：重算候选 + 重置高亮 + 重绘栏体（候选由中区画）。</summary>
    private static void RenderInputWithSuggestions()
    {
        // 根据当前输入实时重算候选：纯命令行（不含换行）且首字符为 '/' 才有候选；
        // 无匹配时置 null，保证外部 _suggestions != null 判断在“无候选”下为 false（方向键可正常编辑）。
        var matches = InputBuffer.MatchCommands(_buffer.Input);
        _suggestions = matches.Count > 0 ? matches : null;
        _suggestionHighlight = 0;
        // 候选的行数参与布局（中区占行），所以必须整栏重绘而不是只补画覆盖行。
        RenderBarLocked();
    }

    /// <summary>
    /// 重绘候选列表（输入未变、仅高亮移动时调用；不重算候选、不重置高亮）。
    /// 候选现在是中区占用者：行数不变，所以只重画中区那一块，不必整栏重绘。
    /// </summary>
    private static void RenderSuggestionsLocked()
    {
        try
        {
            if (_suggestions is null || _suggestions.Count == 0) return;
            if (_dockKind != DockKind.Overlay || _dockRows <= 0 || _dockTop <= 0) return;
            var sb = new StringBuilder();
            AppendOverlayDockLocked(sb, _dockTop, _dockRows, SafeWindowWidth());
            _stdout?.Write(sb.ToString());
        }
        catch { }
    }

    /// <summary>
    /// 兼容入口：候选/搜索不再有独立的「覆盖行」，都画在中区里，收回由下一帧中区清空完成。
    /// 保留这个空实现是为了让 <see cref="Shutdown"/> 与旧的调用点不用改语义——它们只关心「别留残影」，
    /// 而中区本来就在每次 RenderBarLocked 里整块清空。
    /// </summary>
    private static void ClearSuggestionOverlay()
    {
    }
}
