using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Configuration;
using SKAgent;
using SKAgent.Core;

// ----------------------------------------------------------------
// 启动引导（保持干净）：
//   1. 读取 appsettings.json 配置（模型/网关可配置）
//   2. 组装 Agent 会话服务（见 Core/AgentService.cs）
//   3. 进入对话循环（底部输入栏 + 排队发送，见 Core/TerminalUi.cs）
// 核心逻辑都在 Core/ 与 Plugins/ 中，这里只做组装与入口。
// ----------------------------------------------------------------

// 读取配置：优先取输出目录，找不到则回溯到运行目录（便于 dotnet run）
var basePath = AppContext.BaseDirectory;
if (!File.Exists(Path.Combine(basePath, "appsettings.json")))
    basePath = Directory.GetCurrentDirectory();

// 配置只在启动时绑定一次（下面的 GetSection("AgentSettings").Bind(settings)），没有热更新消费方：
// reloadOnChange 只会白挂一个 FileSystemWatcher 并在退出前持有配置文件句柄（headless 也照样挂）。
var configuration = new ConfigurationBuilder()
    .SetBasePath(basePath)
    .AddJsonFile("appsettings.json", optional: true, reloadOnChange: false)
    .Build();

var settings = new AgentSettings();
configuration.GetSection("AgentSettings").Bind(settings);

// 统一控制台编码，保证中文显示（必须在 --help/参数错误输出之前，管道里才是 UTF-8）
Console.OutputEncoding = System.Text.Encoding.UTF8;

// 命令行参数：-p/--print 无界面模式 + --output-format/--max-turns/--allowed-tools/--disallowed-tools/
// --model/--system-prompt/--settings/--resume。
// 参数覆盖在分层设置之后生效（见 CliOptions.Apply → AgentService.CreateAsync 的 applyOverrides）；
// --settings 作为最高优先级的设置层，在 .claude 两层之后、其它命令行覆盖之前应用。
var cli = CliOptions.Parse(args);
if (cli.ShowHelp)
{
    Console.WriteLine(CliOptions.Usage());
    return;
}
if (cli.ShowVersion)
{
    // 版本信息也要能用管道取：只写 stdout，退出码 0
    Console.WriteLine(CliOptions.VersionLine(settings.Model));
    return;
}
if (cli.Error is not null)
{
    Console.Error.WriteLine($"参数错误: {cli.Error}");
    Console.Error.WriteLine();
    Console.Error.WriteLine(CliOptions.Usage());
    Environment.ExitCode = 2;
    return;
}

// 诊断日志：在做任何耗时动作（设置层加载、ToolRegistry 构建、模型请求）之前配置好。
// 一律写 stderr，保证 -p 模式的 stdout 只有结果；给了 --log-file 时同一份内容再追加到文件
// （无人值守场景下 stderr 早被 CI 吞掉，事后排查只能靠文件）。
DebugLog.Configure(cli.DebugCategories, cli.Verbose, cli.LogFile);
if (cli.DebugCategories != DebugLog.Category.None || cli.Verbose)
    Console.Error.WriteLine(
        $"[debug] 诊断已启用: {DebugLog.Describe(DebugLog.Enabled)}"
        + (cli.Verbose ? "（verbose）" : "")
        + (DebugLog.LogFilePath is { } logPath ? $" → {logPath}" : ""));
if (DebugLog.LogFileError is { } logError)
    Console.Error.WriteLine($"! {logError}（诊断日志仅输出到 stderr）");

// 安装向导（--setup）：与 --help/--version 同一层级的终止型模式——不建会话、不连网关、不进全屏，
// 打印现状/配置网关/可加 PATH 后直接退出（--setup --check 只读、--setup --add-to-path 只加 PATH）。
// 必须在 -p 分支与单实例锁之前：它不是一次 Agent 会话。
if (cli.ShowSetup)
{
    Environment.ExitCode = SetupCommand.Run(cli, settings, AppContext.BaseDirectory);
    return;
}

// 无界面模式：不打印横幅、不建输入栏，只跑一轮；结果写 stdout，日志走 stderr。
if (cli.Mode == CliOptions.RunMode.Print)
{
    Environment.ExitCode = await PrintMode.RunAsync(cli, settings);
    return;
}

// 交互模式的单实例保护：同一个工作目录同时只允许一个交互窗口。
//   -p/--print 不受限制（脚本/CI 天生要并发，见上面的提前 return）；
// 不同项目共用一份安装时互不影响（按工作目录取锁，而不是按安装目录）；
// 保护机制本身起不来时（权限/平台不支持）直接放行，不能因此让程序启动失败。
var startupWorkingRoot = AgentService.ResolveStartupWorkingRoot();
var instanceStatus = SingleInstance.TryAcquire(startupWorkingRoot, out var instanceLock, out var instanceMutex);
if (instanceStatus == SingleInstance.Status.AlreadyRunning)
{
    Console.Error.WriteLine($"! {SingleInstance.DescribeAlreadyRunning(startupWorkingRoot)}");
    Environment.ExitCode = SingleInstance.AlreadyRunningExitCode;
    return;
}
using var _instanceLock = instanceLock; // 持有到进程结束；Unavailable 时为 null，using 对 null 安全
DebugLog.Write(DebugLog.Category.Session,
    $"单实例锁 {instanceStatus}: {instanceMutex}（工作目录 {startupWorkingRoot}）");

// 交互终端进入全屏备用屏（alternate screen）：终端自身的滚动条/回滚被隐藏，鼠标滚轮不能把视口
// 滚离底部，输入栏才能真正钉在屏幕最下面（类 Claude Code 的全屏渲染）。管道/CI 与小窗口自动跳过；
// 退出（含异常退出的 ProcessExit 兜底）时 TerminalUi 负责恢复原屏幕。
TerminalUi.EnterFullscreen();
TerminalUi.SetTitle("SKAgent"); // 终端窗口标题：空闲时显示程序名，执行任务时切换为任务主题

// 启动横幅与命令输出共用同一条排版：左侧两列状态槽（`* ` 标题 / `  - ` 条目 / `~ ` 提示）。
// 分隔线用区块标题而不是 `new string('─', 60)`：固定 60 列在窄窗口会折行、宽窗口又对不齐，
// 且 `─` 是 East-Asian Ambiguous（中文终端可能按双列渲染）。
Console.WriteLine(CommandOutput.Section($"会话 Agent v{CliOptions.ShortVersion()}（.NET 10）"));
Console.WriteLine(CommandOutput.Detail($"- 网关：{settings.BaseUrl}"));
Console.WriteLine(CommandOutput.Detail($"- 模型：{settings.Model}"));
Console.WriteLine(CommandOutput.Hint("输入 /help 查看命令，/exit 退出（Enter 发送，Shift/Alt+Enter 或粘贴换行）"));
Console.WriteLine(CommandOutput.Hint("图片：把图片文件拖进终端或粘贴图片路径，随消息一起发送（png/jpg/gif/webp/bmp，单张 ≤8MB，最多 4 张）"));
Console.WriteLine(CommandOutput.Detail("- Ctrl+V 粘贴剪贴板文本（剪贴板是截图时插入图片路径），Alt+V 只粘贴截图，/paste-image 同效"));
Console.WriteLine(CommandOutput.Hint("运行中按 Ctrl+C 中断当前轮；空闲时连按两次 Ctrl+C 退出"));

// 构建 Agent（连接网关 + 注册技能/文件/命令/远程/MCP 工具；命令行覆盖项在分层设置之后应用）
// 续聊入口：--resume <会话ID> 或 -c/--continue（后者在 CreateAsync 里解析成最近会话）；
// --fork-session 会把源记录复制到新会话再继续，原会话保持不变。
await using var agent = await AgentService.CreateAsync(
    settings, cli.ResumeId, cli.Apply, cli.ContinueLatest, cli.SettingsFile, cli.ForkSession,
    cli.NoSessionPersistence, cli.SettingSources);

// 启动时清空上次残留的临时脚本（崩溃/强退可能遗留），保证临时目录干净
agent.CleanTempDir();

// 启动时应用权限模式（--permission-mode）：plan 需要在这里设置会话级 PlanMode
agent.ApplyStartupPermissionMode(cli.Permission);

// 启动即扩展可访问目录（--add-dir，可重复）：与 /add-dir 同一套校验，仅本次运行有效
agent.ApplyStartupDirs(cli.AddDirs);

// 启动横幅：分清「自己脚本的目录」与「当前要操作的目录」
Console.WriteLine();
Console.WriteLine(CommandOutput.Head("自己脚本的目录（代理的“家”：脚本/技能/工具可执行文件/命令所在）"));
Console.WriteLine(CommandOutput.Detail($"- 脚本：{agent.ScriptRoot}"));
Console.WriteLine(CommandOutput.Detail($"- 技能：{agent.SkillsRoot}"));
Console.WriteLine(CommandOutput.Detail($"- 工具：{agent.ToolsRoot}"));
Console.WriteLine(CommandOutput.Detail($"- 命令：{agent.CommandsRoot}"));
Console.WriteLine(CommandOutput.Head("当前要操作的目录（文件/命令工具的访问边界）"));
Console.WriteLine(CommandOutput.Detail($"- 工作目录：{agent.WorkingRoot}"));
Console.WriteLine(CommandOutput.Head("临时脚本目录（代理生成的临时脚本/中间产物统一放这里，退出自动清空）"));
Console.WriteLine(CommandOutput.Detail($"- 临时目录：{agent.TempRoot}"));
Console.WriteLine(CommandOutput.Head("运行时状态（会话/检查点/知识库/工具登记/权限/钩子；不随 bin 构建清理）"));
Console.WriteLine(CommandOutput.Detail($"- 状态目录：{agent.StateDir}"));
Console.WriteLine(CommandOutput.Detail($"- 会话目录：{agent.SessionsDir}"));
Console.WriteLine(CommandOutput.Detail($"- 知识库：{agent.KnowledgeRoot}"));
Console.WriteLine(CommandOutput.Detail($"- 工具登记：{agent.ToolsRegistryRoot}"));
Console.WriteLine(CommandOutput.Detail($"- 当前会话：{agent.SessionId}{(agent.IsSessionResumed ? "（续聊）" : "（新会话）")}"));

// 续聊时展示既有会话记录，方便复盘上下文（--resume <id> / --continue）
if (agent.IsSessionResumed)
{
    agent.PrintResumedHistory();
    Console.WriteLine();
}

// 启动时刷新技能清单
await agent.RefreshSkillsDescriptionAsync();
Console.WriteLine();
Console.WriteLine(CommandOutput.Detail($"- 已加载技能：{AgentService.SummarizeRegistry(agent.SkillsDescription, "技能")}"));

// 启动时扫描 Tool/ 未登记的新工具并交互登记，再刷新工具清单
var toolScan = await agent.ScanNewToolsAsync();
if (!string.IsNullOrEmpty(toolScan))
{
    Console.WriteLine();
    Console.WriteLine(CommandOutput.Hint(toolScan));
}
await agent.RefreshToolsDescriptionAsync();
Console.WriteLine();
Console.WriteLine(CommandOutput.Detail($"- 已加载工具：{AgentService.SummarizeRegistry(agent.ToolsDescription, "工具")}"));

// 启动时刷新知识库分类清单
await agent.RefreshKnowledgeDescriptionAsync();
Console.WriteLine();
Console.WriteLine(CommandOutput.Detail($"- 已加载知识库：{AgentService.SummarizeRegistry(agent.KnowledgeDescription, "知识分类")}"));

// 状态栏：每轮结束与启动时固定显示一行（/statusline 改模板，off 关闭）
var startupStatusLine = agent.FormatStatusLine();
if (startupStatusLine.Length > 0)
{
    Console.WriteLine();
    Console.WriteLine(CommandOutput.Detail(startupStatusLine));
}

// ----------------------------------------------------------------
// 底部常驻输入栏（交互终端）：
//   - 上方输出区（滚动区域）+ 底部边框输入行（┌ ┐ / │ > 输入 │ / └ ┘）；
//   - Agent 工作时可继续输入并排队（Channel）：普通消息在下一步模型调用前注入当前轮
//     （参与当前任务讨论），斜杠命令与 ! Shell 等当前轮结束后由主循环按原语义处理；
//   - 输入支持多行：Enter 发送；粘贴/Shift+Alt+Enter 换行（回车转 \n，不触发发送）；
//   - 管道/CI（stdin/stdout 重定向）自动退化为普通逐行输入，不启用栏体。
// 输入读取与多行（粘贴）都在 TerminalUi 的输入线程完成，主循环只消费队列。
// ----------------------------------------------------------------
var submit = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
// 输入历史与 Sessions 同目录（用户级状态目录，不随构建清理）；文件不存在按空历史处理。
// 剪贴板截图存到临时脚本目录（退出自动清空），Ctrl+V（文本优先）/ Alt+V（仅截图）可用。
TerminalUi.Init(submit, Path.Combine(agent.SessionsDir, "input-history.jsonl"), agent.TempRoot);
var inputTask = Task.Run(() => TerminalUi.ReadLoopAsync(CancellationToken.None));

// 输入框下方信息行：本轮 token / 步数 / 缓存命中 / 会话累计 + 右对齐操作提示。
// 数据全部来自本地事件与用量计数器（AgentEventHub 同步发布），只写终端、不进对话历史，零 token 成本。
var infoMaxSteps = Math.Clamp(settings.MaxToolSteps, 1, 500);
var infoMaxVerifySteps = Math.Clamp(settings.MaxVerifySteps, 1, 200);
var infoTurnStart = agent.Tokens.Total;
var infoTurnUsage = TokenUsage.Zero;
var infoSteps = 0;
var infoVerifySteps = 0;
// 并行工具批次会从线程池线程并发发布 ToolStartedEvent：计数与刷新统一在锁内读写，
// 否则 ++ 是读改写会丢计数，RefreshInfoBar 也会并发进 TerminalUi。
var infoGate = new object();

void RefreshInfoBar()
{
    InfoBarFormatter.Data data;
    lock (infoGate)
        data = new InfoBarFormatter.Data(
            infoTurnUsage, agent.Tokens.Total, infoSteps, infoMaxSteps, infoVerifySteps, infoMaxVerifySteps);
    TerminalUi.SetInfoBar(data);
}

using var infoBarSub = agent.Events.Subscribe(evt =>
{
    switch (evt)
    {
        case ModelRequestFinishedEvent:
        case TurnFinishedEvent:
            var turnUsage = agent.Tokens.Total - infoTurnStart;
            lock (infoGate) infoTurnUsage = turnUsage;
            break;
        case ToolStartedEvent tool:
            // 与 AgentService 的步数预算同口径：构建/测试/静态检查走独立的验证预算
            lock (infoGate)
            {
                if (StepBudget.IsVerificationTool(tool.Tool)) infoVerifySteps++;
                else infoSteps++;
            }
            // 本轮第一次跑执行类工具（非 clarify / show_intent / todo_write）才让清单面板占中区，
            // 讨论阶段那几行留给对话。轮次结束由 SetBusy(false) 一并收起。
            // 顺带把「这次动了哪个文件/哪个模式」交给面板，用它把清单进度往前推——
            // 模型不必每次 todo_write，面板也能跟着实际动作走。
            TerminalUi.MarkToolRan(tool.Tool, tool.Target);
            break;
        case TodoChangedEvent todo:
            // 执行期间常驻底部的任务清单面板：只写终端、不进对话历史，零 token 成本。
            // 全部完成 / 清空时 TerminalUi 自动收起（面板回答的是「还要做什么」）。
            TerminalUi.SetTaskPanel(todo.Items);
            return;
        default:
            return;
    }
    RefreshInfoBar();
}, "info-bar");
RefreshInfoBar();
// 续聊时清单在订阅建立之前就恢复了：先按当前快照画一次，面板不会等到下一次 todo_write 才出现。
TerminalUi.SetTaskPanel(agent.Todos?.Items);

// 后台任务完成通知（空闲时）：直接写进输入通道，开新一轮让模型处理结果。
// 忙碌时通知由 AgentService 排队、在工具循环内注入，不会触发这里（避免同时开两轮）。
agent.JobCompleted += notice => submit.Writer.TryWrite(notice);

// 执行中用户消息（Claude Code 的「一边跑一边说」）：工具循环在每次模型调用前经它取走
// 队列里的普通消息注入当前轮，模型下一步就能按新要求调整；斜杠命令与 ! Shell 会留在通道里，
// 由主循环照常按命令处理（不会把 /exit 当成聊天内容发给模型）。
agent.TryTakePendingUserInput = () => MidTurnInput.TryTake(submit.Reader);
// 「用户已经在打字」：只 peek 不取，show_intent 据此决定要不要按计划往下推（见 IntentionPlugin.PendingUserInput）。
agent.HasPendingUserInput = () => MidTurnInput.HasPending(submit.Reader);
// 长耗时工具（wait_command）的让位探针：等待期间队伍里出现用户消息就提前返回，
// 由工具循环在下一步注入——否则一条 600 秒的等待会把用户的话拖到等待结束才看见。
// 直接读通道（而不是经 agent.HasPendingUserInput）：那个属性是宿主可关的对外接口，
// 让位依赖的是「这条消息确实在队列里、下一步确实会被注入」这个事实本身。
// 子代理 / 工作流节点里由 MidTurnInput.Suppress 抑制（它们没有注入点）。
MidTurnInput.PendingProbe = () => MidTurnInput.HasPending(submit.Reader);

// ------------------------------------------------------------------
// Ctrl+C：不直接杀进程，而是「中断当前轮」；空闲时连按两次退出。
//   - 有轮次在跑 → 取消该轮的 CancellationToken（模型请求与工具循环都会停下）；
//   - 空闲       → 第一次提示，2 秒内再按一次等价于 /exit（走正常清理路径）。
// 走 /exit 而不是 Environment.Exit，保证 TerminalUi.Shutdown 与临时目录清理都会执行。
// （进程被直接干掉 / 用户关窗口时这条路径不会跑，临时目录由 TempDirCleanup 的退出兜底收尾。）
// ------------------------------------------------------------------
CancellationTokenSource? currentTurn = null;
var lastCtrlCAt = 0L;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // 阻止默认的进程终止

    var cts = currentTurn; // 引用读取是原子的
    if (cts is { IsCancellationRequested: false })
    {
        try { cts.Cancel(); }
        catch (ObjectDisposedException) { } // 与上一轮收尾并发时忽略
        Console.WriteLine("\n" + CommandOutput.Warning("正在中断当前轮…"));
        return;
    }

    var now = Environment.TickCount64;
    if (now - Interlocked.Read(ref lastCtrlCAt) <= 2000)
    {
        submit.Writer.TryWrite("/exit");
        return;
    }
    Interlocked.Exchange(ref lastCtrlCAt, now);
    Console.WriteLine("\n" + CommandOutput.Detail("（再按一次 Ctrl+C 退出，或输入 /exit）"));
};

// 退出收尾：恢复终端后显示续聊提示（--no-session-persistence 时没有可续会话，仍显示「再见。」）
void ExitCleanly()
{
    TerminalUi.Shutdown();
    var hint = agent.SessionPersistEnabled ? AgentService.FormatResumeHint(agent.SessionId) : "";
    Console.WriteLine();
    // 退出行同样落 `~ ` 提示槽：整场会话的输出共用同一条左边界，最后一行也不例外
    Console.WriteLine(CommandOutput.Hint(hint.Length > 0 ? hint : "再见。"));
}

// 主对话循环：从队列取输入（可排队），逐条处理
while (true)
{
    string? input = null;
    var goalRound = false;

    // 跨轮目标（goal-round-driver）：人类输入优先——队列里有用户刚输入的内容就先处理它；
    // 队列为空且目标 active + armed + 还有轮次余量时，直接开下一轮（不再需要用户说「继续」）。
    // TryNextRound 内部会先 CAS 预占 roundsStarted+1，只有获准的轮次才消耗额度。
    if (agent.GoalDriver.CanStart && !submit.Reader.TryRead(out input))
    {
        if (agent.TryBeginGoalRound(out var goalPrompt))
        {
            input = goalPrompt;
            goalRound = true;
        }
    }

    if (input is null)
    {
        try
        {
            input = await submit.Reader.ReadAsync();
        }
        catch (ChannelClosedException)
        {
            // 输入线程已结束（stdin EOF / 控制台关闭）
            ExitCleanly();
            break;
        }
    }

    // 以下预处理只针对「人输入」：goal 轮是系统注入的提示词，不经过 shell/斜杠命令/
    // 自定义命令/图片/@文件 任何一层，直接进入模型对话。
    IReadOnlyList<ImageAttachment>? images = null;
    var taskTitle = "";
    if (!goalRound)
    {
        if (string.IsNullOrWhiteSpace(input))
            continue;

        input = input.Trim();
        // 终端标题的主题来源：取用户原文（自定义命令/图片/@文件展开前），标题要短、可辨识。
        taskTitle = input;
        if (input is "/exit" or "/quit" or "退出")
        {
            ExitCleanly();
            break;
        }

        // 直接 Shell 模式：!开头直接执行本机命令（不经过模型），输出进终端并写入上下文。
        // 用独立的 CTS，让 Ctrl+C 能中断正在执行的命令（RunShellAsync 会杀掉整棵进程树）。
        if (ShellMode.IsShellInput(input))
        {
            using var shellCts = new CancellationTokenSource();
            Interlocked.Exchange(ref currentTurn, shellCts);
            TerminalUi.SetBusy(true); // 下边框提示「Ctrl+C 中断」
            try
            {
                await agent.TryRunShellAsync(input, shellCts.Token);
            }
            catch (OperationCanceledException)
            {
                Console.WriteLine("\n" + CommandOutput.Warning("已中断"));
            }
            finally
            {
                Interlocked.Exchange(ref currentTurn, null);
                TerminalUi.SetBusy(false);
            }
            TerminalUi.RenderBar();
            continue;
        }

        // 内置命令（技能清单、重置、生成技能、帮助）
        if (await agent.TryHandleCommandAsync(input, CancellationToken.None))
        {
            TerminalUi.RenderBar();
            // 命令可能留下一条要交给模型的提示（如 /pr-comments --fix）：
            // 取走它继续走下面的正常对话路径，这样能复用中断、图片、引用等全部机制。
            if (agent.TakePendingPrompt() is not { } followUp)
                continue;
            input = followUp;
        }

        // 自定义斜杠命令（Commands/*.md）：展开成完整提示词后按普通对话执行
        input = agent.ExpandCustomCommand(input) ?? input;

        // 统一预处理（图片附件 → @session → @文件）：与执行中消息、无界面模式共用同一条管线，
        // 见 Core/InputEnrichment.cs。不存在的图片路径保持原文不动（可能只是用户想生成的文件名）。
        var enriched = InputEnrichment.Prepare(input, agent.WorkingRoot, agent.LoadSessionForReference);
        foreach (var notice in enriched.Notices)
            Console.WriteLine(notice.Level == InputNoticeLevel.Warning
                ? CommandOutput.Warning(notice.Text)
                : CommandOutput.Success(notice.Text));
        input = enriched.Text;
        images = enriched.Images.Count > 0 ? enriched.Images : null;
    }

    // 正常对话：模型自动决定是否调用插件函数（技能/文件/命令/远程/MCP）
    // 每轮一个独立 CTS：Ctrl+C 只取消本轮，不影响后续对话
    using var turnCts = new CancellationTokenSource();
    Interlocked.Exchange(ref currentTurn, turnCts);
    var turnSucceeded = false;

    // 新一轮信息行归零：基线取在 SendAsync 入口之前，与 [用量] 同口径（含轮首压缩消耗）。
    infoTurnStart = agent.Tokens.Total;
    lock (infoGate)
    {
        infoTurnUsage = TokenUsage.Zero;
        infoSteps = 0;
        infoVerifySteps = 0;
    }
    RefreshInfoBar();

    TerminalUi.SetBusy(true); // 信息行右侧提示「Ctrl+C 中断」
    try
    {
        // 终端标题跟随当前任务：goal 轮用目标原文，普通轮用用户输入原文（NormalizeTitle 内部截断）。
        TerminalUi.SetTitle(goalRound ? agent.Goals.Current?.Objective : taskTitle);

        // 助手回合不再打印 `助手> ` 前缀：它不是 2 列状态槽，会破坏整屏唯一的文字左边界——
        // 交互终端下与正文首行的 `* ` 叠成 `助手> * 正文`，管道下与思考行的 `O ` 叠成
        // `助手> O 思考中 ...`。正文身份由 `* ` 槽（渲染开）或思考行 `O 思考中`（管道）承担。
        Console.WriteLine();
        var reply = await agent.SendAsync(input, images, turnCts.Token, goalRound: goalRound);
        agent.RememberLastReply(reply); // /copy 默认复制最近一轮回复
        if (agent.LastReplyStreamed)
        {
            Console.WriteLine();   // 流式时正文已边生成边打印，这里只补一个换行
        }
        else
        {
            // 非流式（或网关回退）：整段渲染后再输出。重定向时不加 ANSI，原样打印。
            Console.WriteLine(MarkdownRenderer.Render(
                reply, settings.RenderMarkdown && !Console.IsOutputRedirected,
                Math.Max(20, TerminalUi.SafeWindowWidth() - 1), gutter: true));
        }

        // 轮末改动汇总：在回复之后展示（SendAsync 内打印会跑到非流式回复前面）
        agent.FlushWorkspaceSummary();
        turnSucceeded = true;

        // goal 轮正常结束：记录本轮是否有实际进展（连续两轮无工具调用会以 no-progress 自动阻塞）
        if (goalRound)
            agent.CompleteGoalRound();
    }
    catch (OperationCanceledException)
    {
        // 用户按 Ctrl+C 中断：不是错误，直接回到输入状态
        Console.WriteLine("\n" + CommandOutput.Warning("已中断当前轮（可重新下指令，或直接追问继续）"));
        // 取消绝不自动重启：只解除 armed，目标保持原阶段，等用户 /goal resume
        if (goalRound)
            agent.AbortGoalRound();
    }
    catch (BudgetExceededException ex)
    {
        // 费用上限：不是故障，给出可操作的提示，避免每轮都继续烧钱
        Console.WriteLine("\n" + CommandOutput.Warning(ex.Message));
        if (goalRound)
            agent.AbortGoalRound();
    }
    catch (ModelTimeoutException ex)
    {
        // 模型请求超时：不是用户按了 Ctrl+C。旧版会走到上面的取消分支打印「已中断当前轮」，
        // 让人误以为自己误触（会话 20261027-175104 的 24 次「自己中断」都是 120 秒超时）。
        Console.WriteLine("\n" + CommandOutput.Warning(ex.Message));
        Console.WriteLine(CommandOutput.Hint("（可稍后重试；经常超时就把 TimeoutSeconds 调大，或配置备用模型）"));
        if (goalRound)
            agent.AbortGoalRound();
    }
    catch (Exception ex)
    {
        // 网关限流/超时等异常不应让会话崩溃，提示后回到对话循环。
        // 「网关不认识当前模型名」单独出一类处置：换模型就能解决，别让用户去 /reset 清历史。
        Console.WriteLine(CommandOutput.Failure($"[对话失败] {ex.Message}"));
        Console.WriteLine(CommandOutput.Hint(ModelNameResolver.IsUnknownModel(ex)
            ? ModelNameResolver.Hint(ex, agent.CurrentModel)
            : "（可稍后重试，或 /reset 清空历史后重试）"));
        // 出错也不自动重启，避免在故障上无限续跑
        if (goalRound)
            agent.AbortGoalRound();
    }
    finally
    {
        Interlocked.Exchange(ref currentTurn, null);
        TerminalUi.SetBusy(false);
    }

    // 每轮结束后显示上下文用量估算，便于决定何时 /compact（用量单位是字符近似，非精确 token）；
    // 再附上最近一次请求的真实输入 token 数，便于把估算与实际情况对照。
    // 轮末元信息（上下文/用量/状态栏）自成一段：与上面的回复/汇总之间空一行。
    OutputRhythm.Begin(BlockKind.Meta);
    var contextLine = CommandOutput.Detail("[上下文] " + AgentService.FormatContextUsage(agent.GetContextUsage()));
    if (agent.Tokens.LastRequest.Requests > 0)
        contextLine += $"；最近一次请求实际输入 {agent.Tokens.LastRequest.PromptTokens:N0} tokens";
    Console.WriteLine(contextLine);

    // 本轮真实 token 用量（网关返回的 usage；网关不返回时该行不打印，只保留上面的估算）
    if (agent.LastTurnUsage.Requests > 0)
    {
        var line = CommandOutput.Detail("[用量] " + TokenUsageFormatter.Format(agent.LastTurnUsage)
                 + $"（{agent.LastTurnUsage.Requests} 次请求）");
        if (agent.LastTurnCost is { } turnCost)
            line += $"，费用约 {TokenCost.Format(turnCost)}";
        Console.WriteLine(line);
    }

    // 状态栏：模型 / 上下文 / 待办（/statusline 改模板，off 关闭）
    var statusLine = agent.FormatStatusLine();
    if (statusLine.Length > 0)
        Console.WriteLine(CommandOutput.Detail(statusLine));

    // 轮末推荐下一步：把一句可直接发送的提示预填进输入框（Claude Code 同款）——
    // 只根据本轮工具轨迹推断（失败/改文件未验证/可自检），按 Esc（内容未改动）或 Ctrl+U 一键清空。
    // 仅在「人输入 + 正常完成 + 没有排队消息」时预填；输入框里已有用户正在打的字时不覆盖。
    if (!goalRound && turnSucceeded && !submit.Reader.TryPeek(out _)
        && agent.SuggestFollowUp() is { } suggestion)
    {
        TerminalUi.PrefillInput(suggestion);
    }

    // 每轮结束后重绘输入栏，保证框体始终钉在底部
    TerminalUi.RenderBar();
}

Console.WriteLine();

// 注：启动横幅汇总用 AgentService.SummarizeRegistry（公共静态方法），
// 与命令 /skills /tools /knowledge 的展示共用同一实现，避免两份漂移。