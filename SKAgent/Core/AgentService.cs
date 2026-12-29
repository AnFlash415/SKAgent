using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading;
using SKAgent.Llm;
using SKAgent.Plugins;

namespace SKAgent.Core;

/// <summary>
/// 会话 Agent 服务：负责与模型的对话循环、技能注入、工具自动调用与命令处理。
/// 核心逻辑与 UI 分离，Program.cs 只负责组装与启动。
/// 使用 CreateAsync 工厂创建（ToolRegistry 构建可能异步连接 MCP 服务器）。
/// </summary>
public sealed partial class AgentService : IAsyncDisposable
{
    /// <summary>慢速工具动态计时的“快慢分流”阈值：低于此毫秒数的调用走静态显示，≥此值启用 \r 动态刷新。</summary>
    private const int DynamicLiveMs = 1000;

    /// <summary>
    /// 工具参数的 JSON 反序列化选项：<b>属性名大小写不敏感</b>。
    /// <para>
    /// <see cref="JsonSerializerOptions"/> 不指定时，<c>System.Text.Json</c> 默认<b>属性名大小写敏感</b>。
    /// 模型把 <c>oldText</c> 写成 <c>OldText</c>（或反过来）时不会报错，而是把这个属性静默绑成默认值
    /// （实测：小写 <c>oldText/newText</c> 全部变成空串）——绑定器（见 <c>Llm/ToolBinding.cs</c>）因此
    /// 默认大小写不敏感。在 <c>edit_file</c> 上表现就是
    /// 「编辑未应用（整批拒绝，文件未修改）: 存在空的 oldText」——一个看不出真实原因的错误，
    /// 模型只能原样重试。统一在这里指定一次，所有插件的结构化参数（List&lt;T&gt;/嵌套对象）都受益。
    /// </para>
    /// </summary>
    internal static readonly JsonSerializerOptions ToolJsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = AppJsonContext.Default,
    };

    /// <summary>统一以 <see cref="ToolJsonOptions"/> 注册插件（不要再用 <c>ToolPlugin.FromObject</c> 的默认选项）。</summary>
    private static void AddPlugin<T>(ToolRegistry tools, T instance) where T : class
        => tools.Plugins.Add(ToolPlugin.FromObject(instance, ToolJsonOptions));

    /// <summary>
    /// 远程访问插件的注册形态：<see cref="AgentSettings.WebSearchEndpoint"/> 未配置（null/空白）时
    /// **不注册 web_search**，只保留 http_get / http_post / web_fetch。
    ///
    /// 实测会话 20261215-173934 17:49:27：模型看得到 web_search 就拿它搜——每次只拿回一句
    /// 「搜索未配置」，白烧一步并换着关键词重试。工具表里没有它，模型才不会去调；系统提示的
    /// 【工具契约】按实际注册的工具生成（见 ToolPromptCatalog），也一起消失。
    /// <see cref="WebPlugin"/> 本身仍保留 web_search（未配置时返回配置指引），供直接构造/E2E 使用。
    /// </summary>
    internal static ToolPlugin CreateWebPluginTools(AgentSettings st)
    {
        // 搜索令牌只从环境变量读，避免把密钥写进 appsettings.json 或会话记录。
        var searchApiKey = string.IsNullOrWhiteSpace(st.WebSearchApiKeyEnv)
            ? null
            : Environment.GetEnvironmentVariable(st.WebSearchApiKeyEnv.Trim());
        var plugin = ToolPlugin.FromObject(new WebPlugin(
            st.WebTimeoutSeconds, st.WebAllowedDomains, st.WebBlockedDomains,
            st.WebBlockPrivateAddresses, st.WebCacheMinutes,
            st.WebSearchEndpoint, searchApiKey), ToolJsonOptions);
        if (!string.IsNullOrWhiteSpace(st.WebSearchEndpoint))
            return plugin;
        return new ToolPlugin(plugin.Name, plugin.Description,
            plugin.Where(f => !f.Name.Equals("web_search", StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// 脚本目录下统一收纳资产的子目录名：<c>.skagent/{Agents,Commands,Knowledge,Skills,Tool}</c>。
    /// 注意与另外两个同名目录区分：<c>~/.skagent</c> 是**用户运行时状态**（会话/检查点/知识库），
    /// <c>&lt;WorkingRoot&gt;/.skagent</c> 是**项目配置与包管理账本**（settings.json 等），
    /// 这里的 <c>&lt;ScriptRoot&gt;/.skagent</c> 是**随程序走的资产**（可执行工具、技能、命令定义）。
    /// </summary>
    internal const string AssetDirName = ".skagent";

    private readonly AgentSettings _settings;
    private readonly ToolRegistry _tools;
    private readonly ChatClient _chat;
    private readonly ChatHistory _history;
    private readonly SessionStore _sessions;
    private readonly ToolRegistryPlugin _toolPlugin;
    private bool _sessionResumed;
    private bool _jobLifecycleSubscribed;

    /// <summary>会话事件脊柱的轮次/步数编号（续聊时从已加载记录恢复；步内编号每轮重置）。</summary>
    private int _turnCounter;
    private int _stepCounter;

    /// <summary>
    /// 后台任务完成通知的待注入队列：忙时入队，在下一次模型请求前注入历史；空闲时直接经
    /// <see cref="JobCompleted"/> 唤醒输入循环。队列里的文本以 <see cref="JobNotifications.Prefix"/> 开头。
    /// </summary>
    private readonly ConcurrentQueue<string> _jobNotifications = new();

    /// <summary>当前是否在一轮对话中（1 = 忙）。用 Interlocked 读写——后台任务在输出泵线程上结算。</summary>
    private int _inTurn;

    /// <summary>
    /// 空闲时的后台任务完成通知出口：Program 订阅后写入输入通道，开新一轮让模型处理结果。
    /// 忙碌时不触发（改为排队注入），避免同一时刻并发开两轮。
    /// </summary>
    public event Action<string>? JobCompleted;

    /// <summary>
    /// 最近一轮的回复是否已经「边生成边打印」到终端（流式）。
    /// 调用方（Program.cs）据此决定是否还要再输出一遍 reply，避免重复打印。
    /// </summary>
    public bool LastReplyStreamed { get; private set; }

    /// <summary>
    /// 最近一轮回复的原始 Markdown 文本（未渲染、未折行）。<c>/copy</c> 默认复制它，
    /// 比从滚动缓冲里按「Agent&gt;」标记猜更准确（不会混入工具进度行/状态栏）。
    /// </summary>
    public string LastReplyText { get; private set; } = "";

    /// <summary>记录最近一轮回复（Program 在拿到 reply 后调用；取消/异常轮不更新）。</summary>
    public void RememberLastReply(string? reply) => LastReplyText = reply ?? "";

    /// <summary>
    /// 本轮改动汇总的渲染文本（无改动为 null）。由入口在打印完回复后调用
    /// <see cref="FlushWorkspaceSummary"/> 展示——直接在 EndTurn 里打印会跑到非流式回复前面。
    /// </summary>
    public string? PendingWorkspaceSummary { get; private set; }

    /// <summary>打印并清空本轮改动汇总（无改动时什么也不做）。只在交互终端调用。</summary>
    public void FlushWorkspaceSummary()
    {
        var text = PendingWorkspaceSummary;
        PendingWorkspaceSummary = null;
        if (string.IsNullOrEmpty(text)) return;
        // 轮末改动汇总是一段独立的元信息：与正文之间空一行（OutputRhythm 负责去重）。
        OutputRhythm.Begin(BlockKind.Meta);
        Console.WriteLine(text);
    }

    /// <summary>
    /// 轮末推荐下一步（Program 在交互终端预填到输入框；不值得推荐时返回 null）。
    /// 只看本轮工具轨迹与任务清单，不调模型：验证失败 → 先修错；清单还有未完成项 →
    /// 接着做下一项；最后一个调用就失败 → 换方法；改了文件没验证/验证后又改 → 重新验证；
    /// 都没有就**不推荐**。轮换序号保证同类结果连续出现时换一种说法。
    /// 规则见 <see cref="PromptSuggestion"/>，事实来源见 <see cref="TurnToolLedger"/>。
    /// </summary>
    public string? SuggestFollowUp()
    {
        // 用户刚选择「沟通讨论 / 先别动 / 取消确认」：下一句由用户说，任何推荐都会抢在他的话前面。
        if (StopSignal.IsRequested) return null;

        var todo = NextUnfinishedTodo();
        var context = new PromptSuggestionContext
        {
            HadToolCalls = _lastTurnHadToolCalls,
            VerificationFailed = _turnLedger.VerificationFailed,
            FailedVerificationTool = _turnLedger.LastFailedVerificationTool,
            // 只有「最后一个调用就失败、且之后没有验证翻绿」才算还卡着：
            // 失败之后模型又绕过去了、或代码已经构建通过，都不再提——那正是本次会话的噪音来源。
            LastCallFailed = _turnLedger.LastCallFailed,
            LastFailedTool = _turnLedger.LastFailedTool,
            Verified = _turnLedger.HasVerified,
            ChangedAfterVerify = _turnLedger.ChangedAfterVerify,
            ChangedFiles = LastTurnChangedPaths,
            UnfinishedTodos = todo.Count,
            NextTodo = todo.Next,
            // 模型最后一句是在反问用户：它在等人拍板，这时推荐什么都是多余的。
            ReplyAsksUser = StatusQueryNudge.EndsWithQuestion(LastReplyText),
            Variation = _suggestionVariation++,
        };

        var suggestion = PromptSuggestion.Build(context);
        // 连续两轮状态完全相同（同一批文件、同样通过验证）时，轮换序号已能换说法；
        // 这里再兜一层：万一撞回上一句，就跳到下一套说法，保证输入框里不会出现一模一样的推荐。
        if (suggestion is not null && string.Equals(suggestion, _lastSuggestedFollowUp, StringComparison.Ordinal))
            suggestion = PromptSuggestion.Build(context with { Variation = _suggestionVariation++ });

        if (suggestion is not null)
            _lastSuggestedFollowUp = suggestion;
        return suggestion;
    }

    /// <summary>
    /// 任务清单上还剩几项、下一项是什么（供轮末推荐点名）。
    /// 下一项优先取标着 in_progress 的那条，其次取第一条 pending——与中区面板「还要做什么优先」同一口径。
    /// 清单为空或已全部完成时返回 (0, null)。
    /// </summary>
    private (int Count, string? Next) NextUnfinishedTodo()
    {
        var items = Todos?.Items;
        if (items is not { Count: > 0 }) return (0, null);

        var unfinished = items
            .Where(t => Plugins.TodoPlugin.NormalizeStatus(t.Status) != "completed")
            .ToList();
        if (unfinished.Count == 0) return (0, null);

        var next = unfinished.FirstOrDefault(t => Plugins.TodoPlugin.NormalizeStatus(t.Status) == "in_progress")
                   ?? unfinished[0];
        return (unfinished.Count, next.Content);
    }

    /// <summary>当前生效的模型名（`/model` 可切换；只影响之后的请求）。</summary>
    public string CurrentModel
    {
        get => _chat.CurrentModel;
        private set => _chat.CurrentModel = value;
    }

    /// <summary>配置里的默认模型（`/model default` 切回这里）。</summary>
    public string DefaultModel => _chat.DefaultModel;

    /// <summary>会话级 token 用量累计（网关返回的真实 usage，所有模型调用都计入）。</summary>
    public TokenUsageTracker Tokens => _chat.Usage;

    /// <summary>最近一轮对话的 token 用量（含本轮所有模型调用：工具循环、压缩摘要等）。</summary>
    public TokenUsage LastTurnUsage { get; private set; }

    /// <summary>最近一轮的费用估算；当前模型未配置 <see cref="AgentSettings.ModelPricing"/> 时为 null。</summary>
    public decimal? LastTurnCost { get; private set; }

    /// <summary>
    /// 流式事件回调（无界面 <c>--output-format stream-json</c> 用）：
    /// 正文增量、工具调用（执行前）、工具结果（执行后）。为 null 时不做任何额外工作。
    /// </summary>
    public Action<string>? OnTextDelta { get; set; }

    /// <summary>模型请求调用工具（在真正执行之前触发）。</summary>
    public Action<FunctionCallContent>? OnToolCall { get; set; }

    /// <summary>工具执行结果（参数为调用、结果文本、是否出错）。</summary>
    public Action<FunctionCallContent, string?, bool>? OnToolResult { get; set; }

    /// <summary>
    /// 实时事件流（方案 A 的发布端）：核心只发布「发生了什么」，终端/内联/stream-json/远程
    /// 等宿主各自订阅渲染。同步订阅者按发布顺序立即回调；订阅者异常只记录到
    /// <see cref="AgentEventHub.LastSubscriberError"/>，不影响 Agent 主流程。
    /// </summary>
    public AgentEventHub Events { get; } = new();

    /// <summary>
    /// 执行中用户消息的取用器（由 Program.cs 接到终端提交通道）：工具循环在每次模型调用前
    /// 调用它取走排队中的普通消息，注入当前轮（Claude Code 的「执行中参与讨论」）。
    /// 返回 null 表示队列为空，或队首是斜杠命令 / ! Shell / 后台通知——这些留给主循环按原语义处理。
    /// 见 <see cref="MidTurnInput"/>。
    /// </summary>
    public Func<string?>? TryTakePendingUserInput { get; set; }

    /// <summary>
    /// 队首是否已有用户开口的普通消息（**只看不取**，由 Program.cs 接到同一条通道）。
    /// 给 <c>show_intent</c> 用：计划默认展示即继续，但用户可能正是在那一刻开口纠正，
    /// 这时按计划往下推就是错的（见 <see cref="Plugins.IntentionPlugin.PendingUserInput"/>）。
    /// </summary>
    public Func<bool>? HasPendingUserInput { get; set; }

    /// <summary>门户文本：技能清单注入系统提示。</summary>
    public string SkillsDescription { get; private set; } = "";

    /// <summary>门户文本：外部工具清单注入系统提示（Agent 可知晓有哪些第三方工具可用）。</summary>
    public string ToolsDescription { get; private set; } = "（工具清单加载中...）";

    /// <summary>门户文本：知识库分类清单注入系统提示（Agent 先检索再干活）。</summary>
    public string KnowledgeDescription { get; private set; } = "（知识库加载中...）";

    /// <summary>
    /// 门户文本：跨项目索引注入系统提示（本机其他项目做过什么，能直接复用就不要再摸索）。
    /// 空串表示没有其他项目或索引不可用，此时不注入该节。
    /// </summary>
    public string ProjectIndexDescription { get; private set; } = "";

    /// <summary>跨项目索引目录（坐标卡存放处，见 <see cref="ProjectIndex"/>）。</summary>
    public string ProjectIndexDir { get; }

    /// <summary>自己脚本的目录（SKAgent 项目所在目录，即 Agent 自身的“家”）。</summary>
    public string ScriptRoot { get; }

    /// <summary>技能目录（运行输出目录下解析后的完整路径）。</summary>
    public string SkillsRoot { get; }

    /// <summary>外部工具目录（可执行文件所在位置；运行输出目录下解析后的完整路径）。</summary>
    public string ToolsRoot { get; }

    /// <summary>工具登记数据目录（tools.json / .pids.json / &lt;name&gt;/NOTES.md，在状态目录下）。</summary>
    public string ToolsRegistryRoot { get; }

    /// <summary>知识库目录（状态目录下的 knowledge/，运行时积累的用户经验，不随构建清理消失）。</summary>
    public string KnowledgeRoot { get; }

    /// <summary>自定义斜杠命令目录（运行输出目录下解析后的完整路径）。</summary>
    public string CommandsRoot { get; }

    /// <summary>已加载的自定义斜杠命令（启动时加载，`/commands` 与每次调用时刷新）。</summary>
    private List<CustomCommandStore.CustomCommand> _customCommands = [];

    /// <summary>已加载的命名子代理定义（`/agents` 与每次委派时刷新）。</summary>
    private List<AgentDefinitionStore.AgentDefinition> _agentDefinitions = [];

    /// <summary>子代理定义目录（运行输出目录下解析后的完整路径）。</summary>
    public string AgentsRoot { get; }

    /// <summary>当前已加载的命名子代理定义快照。</summary>
    public IReadOnlyList<AgentDefinitionStore.AgentDefinition> AgentDefinitions => _agentDefinitions;

    /// <summary>自定义输出风格目录（运行输出目录下解析后的完整路径）。</summary>
    public string OutputStylesRoot { get; }

    /// <summary>已加载的输出风格（内置在前，自定义在后）。</summary>
    private List<OutputStyleStore.OutputStyle> _outputStyles = [];

    /// <summary>当前输出风格（`/output-style` 切换，会话级；只影响系统提示的【输出风格】节）。</summary>
    private OutputStyleStore.OutputStyle _outputStyle = OutputStyleStore.BuiltIn[0];

    /// <summary>当前已加载的输出风格快照（供 `/output-style` 展示与测试）。</summary>
    public IReadOnlyList<OutputStyleStore.OutputStyle> OutputStyles => _outputStyles;

    /// <summary>当前输出风格。</summary>
    public OutputStyleStore.OutputStyle CurrentOutputStyle => _outputStyle;

    /// <summary>工具执行策略（允许/禁用清单 + 只读模式）；主 Agent 与子代理共用同一实例。</summary>
    public ToolPolicy ToolPolicy { get; }

    /// <summary>
    /// 任务清单插件的实例（与 ToolRegistry 里注册的是同一个）。<c>/todos</c> 直接读它，
    /// 不经过模型——模型调 <c>todo_read</c> 也会看到同一份进程内清单。
    /// </summary>
    public TodoPlugin? Todos { get; internal set; }

    /// <summary>
    /// 用户已确认的决策簿（与 ToolRegistry 里的 <see cref="Plugins.ClarifyPlugin"/> 共用同一实例）。
    /// <para>
    /// 它有两道载体：系统提示的【用户已确认的决策】分节（每次请求都看得到）与摘要尾部的
    /// <c>&lt;decisions&gt;</c> 块（压缩后由程序重新渲染）。实测会话 20261112-083427：
    /// 用户通过 <c>ask_questions</c> 明确否掉了定时任务，答案却随压缩消失，模型最后照着
    /// 旧结论实现了用户否掉的 <c>BackgroundService</c>——根因是答案没有任何确定性载体。
    /// </para>
    /// </summary>
    public DecisionLog Decisions { get; internal set; } = new();

    /// <summary>
    /// 本轮叫停信号（与 <see cref="Plugins.ClarifyPlugin"/>、<see cref="Plugins.IntentionPlugin"/>、
    /// <see cref="Plugins.FileSystemPlugin"/> 共用同一实例）。工具在用户选「先别动 / 沟通讨论」时置位，
    /// 工具循环在那一批之后直接结束本轮——回执文字拦不住模型，只有程序能让它停。
    /// </summary>
    internal TurnStopSignal StopSignal { get; private set; } = new();

    /// <summary>
    /// 意图展示插件（与 ToolRegistry 里注册的是同一实例）。主循环在用户发来新消息时调
    /// <see cref="IntentionPlugin.OnUserMessage"/>，让「先别动」只管到用户再开口为止。
    /// </summary>
    internal IntentionPlugin? Intentions { get; set; }

    /// <summary>
    /// 跨轮目标存储（与 ToolRegistry 里注册的 GoalPlugin 共用同一实例）。<c>/goal</c> 直接操作它；
    /// 每次变更都会通过 <c>goal/change</c> 事件落盘，续聊时严格回放还原。
    /// </summary>
    public GoalStore Goals { get; }

    /// <summary>跨轮目标驱动器：空闲且目标 active+armed 时申请下一轮（Program 主循环调用）。</summary>
    public GoalDriver GoalDriver { get; }

    /// <summary>本轮是否执行过至少一次工具调用（用于判断 goal 轮是否有实际进展）。</summary>
    private volatile bool _lastTurnHadToolCalls;

    /// <summary>
    /// 本轮每个工具的最新结果 + 失败/验证/写文件的先后顺序。
    /// 同一工具先失败后来重试成功时，失败标记会被最新结果覆盖；最后一次失败之后又验证通过的，
    /// 也不再算「未解决的失败」——轮末推荐据此判断「还有没有真正该做的一件事」，
    /// 不会对着一个模型早就绕过去的问题说「继续处理刚才失败的…」。见 <see cref="TurnToolLedger"/>。
    /// </summary>
    private readonly TurnToolLedger _turnLedger = new();

    /// <summary>推荐下一步的说法轮换序号：同一类结果连续出现时换一句，不总是同一文案。</summary>
    private int _suggestionVariation;

    /// <summary>上一条真正预填过的推荐（用于兜底避免连续两轮一模一样）。</summary>
    private string? _lastSuggestedFollowUp;

    /// <summary>
    /// `/bypass on` 之前的文件审批模式；`/bypass off` 用它精确还原（而不是回落到配置值），
    /// 这样「/approve deny → /bypass on → /bypass off」不会把用户设过的 deny 弄丢。
    /// </summary>
    private FileApprovalMode? _approvalBeforeBypass;

    /// <summary>
    /// `/bypass on` 之前的越界目录授权模式；`/bypass off` 用它精确还原。
    /// 与 <see cref="_approvalBeforeBypass"/> 同一套快照/恢复思路——旁路必须同时放行
    /// 「项目外目录」，否则改工作目录之外的文件仍会弹「是否允许访问该目录」。
    /// </summary>
    private PathAccessMode? _pathAccessBeforeBypass;

    /// <summary>
    /// 本轮是否执行过至少一次工具调用（轮末推荐下一步用）。
    /// **goal 进展判断不能只看它**——调过工具不等于有进展，还要看有没有一次调用没失败
    /// （<see cref="TurnToolLedger.AnySucceeded"/>，见 <see cref="CompleteGoalRound"/>）。
    /// </summary>
    public bool LastTurnHadToolCalls => _lastTurnHadToolCalls;

    /// <summary>本轮净改动的文件数（<see cref="EmitWorkspaceChanges"/> 记录；轮末推荐下一步用）。</summary>
    public int LastTurnChangedFiles { get; private set; }

    /// <summary>本轮净改动的文件相对路径（轮末推荐下一步点名具体文件用；无改动为空）。</summary>
    public IReadOnlyList<string> LastTurnChangedPaths { get; private set; } = Array.Empty<string>();

    /// <summary>当前这一轮是否由 goal 自动续行发起（只读，供 UI 与测试）。</summary>
    public bool InGoalRound => GoalDriver.InRound;

    /// <summary>
    /// 已加载的 Claude Code 兼容插件（含禁用的；<c>/plugin</c> 展示用）。
    /// 启用插件的技能/命令/子代理/钩子/MCP 组件合并进各自的现有加载链路。
    /// 注意：属性名不能叫 <c>Plugins</c>——会遮蔽 <c>SKAgent.Plugins</c> 命名空间。
    /// </summary>
    public IReadOnlyList<PluginManifest> PluginManifests { get; private set; } = [];

    /// <summary>当前启用的插件。</summary>
    public IEnumerable<PluginManifest> ActivePlugins => PluginManifests.Where(p => p.Enabled);

    /// <summary>插件登记文件（<c>&lt;StateDir&gt;/plugins.json</c>）。</summary>
    public string PluginsPath => Path.Combine(StateDir, "plugins.json");

    /// <summary>
    /// 技能注册表插件实例（与 ToolRegistry 里注册的是同一个）。
    /// 插件技能根变化时用它热更新，无需重建工具表。
    /// </summary>
    public SkillRegistryPlugin? SkillsPlugin { get; internal set; }

    /// <summary>
    /// MCP 注册表插件实例（与 ToolRegistry 里注册的是同一个）。<c>/mcp</c> 直接读它的合并清单渲染终端文本，
    /// 不再从 <c>mcp_list</c> 的 JSON 反序列化——那份 JSON 是给模型的契约，格式随时可能变。
    /// </summary>
    public McpRegistryPlugin? McpRegistry { get; internal set; }

    /// <summary>
    /// 权限规则持久化文件（<c>&lt;StateDir&gt;/permissions.json</c>）。
    /// appsettings 的 AllowedTools/DeniedTools 是基线，这里存 `/permissions` 的增量。
    /// </summary>
    public string PermissionsPath => Path.Combine(StateDir, "permissions.json");

    /// <summary>当前已持久化的权限规则（`/permissions` 展示与写回用）。</summary>
    public PermissionStore.PermissionRules PermissionRules { get; private set; } = PermissionStore.PermissionRules.Empty;

    /// <summary>
    /// 计划模式（`/plan` 切换，会话级）：只读调研并产出方案，写类工具被拦截。
    /// 状态存放在 <see cref="ToolPolicy"/> 上，保证主 Agent 与子代理看到的是同一个开关。
    /// </summary>
    public bool PlanMode => ToolPolicy.PlanMode;

    /// <summary>工具钩子（preToolUse 可阻断 / postToolUse 观察）；主 Agent 与子代理共用同一实例。</summary>
    public ToolHookRunner Hooks { get; }

    /// <summary>钩子规则文件（`/hooks` 的持久化增量，与 appsettings 的 Hooks 基线合并生效）。</summary>
    public string HooksPath => Path.Combine(StateDir, "hooks.json");

    /// <summary>当前已持久化的钩子（`/hooks` 展示与写回用；不含 appsettings 基线）。</summary>
    public List<HookStore.HookRule> HookRules { get; private set; } = [];

    /// <summary>分层设置（user → 项目 → 本地）的加载结果。</summary>
    public IReadOnlyList<SettingsLayers.LayerResult> SettingsLayerResults { get; }

    /// <summary>本次启用的设置层（<c>--setting-sources</c>；<c>/config set</c> 据此提示写回是否会在下次启动生效）。</summary>
    public SettingsLayers.SettingSources SettingSources { get; internal set; } = SettingsLayers.SettingSources.Default;

    /// <summary>
    /// <c>/config set|unset</c> 改过的键 → 生效来源说明（优先级高于启动时的分层结果，
    /// 否则刚写完仍显示「appsettings.json」，与磁盘内容矛盾）。
    /// </summary>
    private readonly Dictionary<string, string> _configKeySources = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>文件改动日志（/undo 撤销编辑）；主 Agent 与子代理共用同一实例。</summary>
    public FileChangeJournal FileChanges { get; }

    /// <summary>代码检查点（落盘到 <c>Sessions/checkpoints/&lt;会话ID&gt;/</c>）；供 <c>/rewind code</c> 跨进程回退。</summary>
    public CheckpointStore Checkpoints { get; }

    /// <summary>文件读写插件实例（/add-dir 扩展可访问目录时直接改这个共享实例）。</summary>
    public FileSystemPlugin FilePlugin { get; }

    /// <summary>
    /// Git 访问实例：模型侧只用到它的只读 ToolFunction（status/diff/log/show）；
    /// <c>/commit</c> 命令用同一个实例的 <see cref="GitPlugin.ExecuteAsync"/> 执行提交（写操作不暴露给模型）。
    /// </summary>
    public GitPlugin Git { get; }

    /// <summary>文件审批策略（ask/auto/deny，/approve 切换）；与 FileSystemPlugin 共用同一实例。</summary>
    public FileApprovalPolicy FileApproval { get; }

    /// <summary>当前要操作的目录（文件/命令插件的访问边界；按启动时的进程当前目录解析）。</summary>
    public string WorkingRoot { get; }

    /// <summary>临时脚本目录（WorkingRoot 下的 .agent-tmp/）：Agent 生成的临时脚本/中间产物放这里，不污染项目；退出时自动清空。</summary>
    public string TempRoot { get; }

    /// <summary>
    /// 本机工具链落盘位置（系统提示【本机工具链】分节正文）。启动时算一次：
    /// 它只随机器变化、不随会话变化，没必要每轮重算。空串 = 未开启或没探到任何一项。
    /// </summary>
    public string ToolchainFactsText { get; }

    /// <summary>
    /// 运行时状态根目录（会话 / 检查点 / 输入历史 / 权限 / 钩子 / 知识库 / 工具登记）。
    /// 默认在用户级目录 <c>~/.skagent/&lt;项目名&gt;-&lt;路径哈希&gt;/</c>（三个平台统一），
    /// **不在 bin 构建产物里**——构建清理不该删掉用户数据。
    /// 旧版本的 <c>%LOCALAPPDATA%\SKAgent\state\…</c> 首次启动会自动复制过来（只复制不删）。
    /// 配置项 <see cref="AgentSettings.StateDir"/> 可改。
    /// </summary>
    public string StateDir { get; }

    /// <summary>当前已注册到 ToolRegistry 的 MCP 插件名（McpRegistryPlugin 增删时据此增量连接/断开）。</summary>
    private readonly HashSet<string> _mcpPluginNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>当前会话 ID（Sessions/ 下文件名，不含扩展名）。</summary>
    public string SessionId => _sessions.SessionId;

    /// <summary>
    /// 本次会话开始的时间（进程内，续聊时是续聊那一刻）。<see cref="RecordProjectIndex"/> 用它
    /// 判断工作目录顶层哪些文件是**这次新写出来的**——脚本直接产出的成品不进
    /// <see cref="FileChangeJournal"/>（那个只看文件工具的写入），只能按时间扫。
    /// </summary>
    private readonly DateTime _sessionStartedAt = DateTime.Now;

    /// <summary>
    /// 系统提示【当前时间】分节的取值：进程内取一次、整段会话固定（含时区偏移）。
    /// 每轮重取会让系统提示每轮都变，前缀缓存整段失效；跨天运行的会话日期会停在启动日，
    /// 这是**刻意**的取舍——稳定性优先，跨天重启即可。
    /// </summary>
    private readonly DateTimeOffset _promptNow = DateTimeOffset.Now;

    /// <summary>会话标题（首条用户消息压成 ≤30 字）；还没有用户消息时回退会话 ID。</summary>
    public string SessionTitle => _sessions.Title ?? _sessions.SessionId;

    /// <summary>
    /// 状态栏模板（每轮结束后显示在输入栏上方）。初始值来自配置 <see cref="AgentSettings.StatusLine"/>，
    /// <c>/statusline</c> 可在会话内临时覆盖；写 <c>off</c> 关闭（此时 <see cref="FormatStatusLine"/> 返回空串）。
    /// </summary>
    public string StatusLineTemplate { get; private set; } = StatusLineFormatter.DefaultTemplate;

    /// <summary>本次启动是否续聊了既有会话（<c>--resume</c> 或 <c>--continue</c> 命中）。</summary>
    public bool IsSessionResumed => _sessionResumed;

    /// <summary>会话存储目录。</summary>
    public string SessionsDir => _sessions.SessionsDir;

    /// <summary>本次运行是否把会话落盘（<c>--no-session-persistence</c> 时为 false，退出时无可续会话）。</summary>
    public bool SessionPersistEnabled => _sessions.PersistEnabled;

    /// <summary>
    /// 退出时显示给用户的续聊提示（纯函数，供 Program 与 E2E）：会话已落盘且 ID 有效时
    /// 返回 <c>SKAgent --resume &lt;id&gt;</c>；不落盘/无 ID 返回空串（调用方回退「再见。」）。
    /// </summary>
    internal static string FormatResumeHint(string? sessionId)
        => string.IsNullOrWhiteSpace(sessionId)
            ? ""
            : $"本次会话已保存，续聊请运行: SKAgent --resume {sessionId.Trim()}";

    private AgentService(AgentSettings settings, ToolRegistry tools, string scriptRoot, string skillsRoot, string toolsRoot, string toolsRegistryRoot, string knowledgeRoot, string commandsRoot, string agentsRoot, string outputStylesRoot, string workingRoot, string tempRoot, string stateRoot, string sessionsRoot, IReadOnlyList<SettingsLayers.LayerResult> settingsLayers, FileChangeJournal fileChanges, ChatClient chat, FileApprovalPolicy fileApproval, FileSystemPlugin filePlugin, GitPlugin git, IReadOnlyList<PluginManifest> plugins, GoalStore goals, GoalDriver goalDriver, string? resumeId = null, bool forkSession = false, bool noSessionPersistence = false)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        StatusLineTemplate = string.IsNullOrWhiteSpace(settings.StatusLine)
            ? StatusLineFormatter.DefaultTemplate
            : settings.StatusLine.Trim();
        _tools = tools;
        // 模型感知的聊天服务：/model 切换只改它的 CurrentModel，
        // 主对话/流式/摘要/子代理共用同一实例，不会出现「切了但某环节还用旧模型」。
        _chat = chat ?? throw new ArgumentNullException(nameof(chat));
        _history = [];
        // 指标/追踪（Meter / ActivitySource "SKAgent"）：订阅事件总线换算耗时，Events.Complete() 时随之退订
        AgentTelemetry.Observe(Events);

        // 跨轮目标：由 CreateAsync 创建并传进来（ToolRegistry 里的 GoalPlugin 共用同一实例）。
        // 目标状态在续聊时由 LoadSessionIntoHistory 回放 goal/change 事件恢复（一律 disarmed）。
        Goals = goals ?? throw new ArgumentNullException(nameof(goals));
        GoalDriver = goalDriver ?? throw new ArgumentNullException(nameof(goalDriver));

        ScriptRoot = scriptRoot;
        SkillsRoot = skillsRoot;
        ToolsRoot = toolsRoot;
        ToolsRegistryRoot = toolsRegistryRoot;
        KnowledgeRoot = knowledgeRoot;
        // 跨项目索引放状态基目录下（默认 ~/.skagent/_index，与各项目目录平级），
        // 见 StateRoot.IndexDir 的说明：放进某个项目的状态根就失去「别的项目看得见」的意义了。
        ProjectIndexDir = StateRoot.IndexDir(workingRoot, settings.StateDir);
        CommandsRoot = commandsRoot;
        AgentsRoot = agentsRoot;
        OutputStylesRoot = outputStylesRoot;
        WorkingRoot = workingRoot;
        TempRoot = tempRoot;
        // 异常退出兜底（关终端窗口 / taskkill / SIGTERM）：正常退出走 DisposeAsync，
        // 但那条路在进程被直接干掉时不会执行，临时目录会一直留着。见 TempDirCleanup。
        _tempCleanupOnExit = TempDirCleanup.Register(tempRoot);
        // 只算一次：目录布局在会话期间不会变，而这一节每轮都进系统提示（前缀稳定性也靠它不变）。
        // 关掉 LoadToolchainFacts 只是不做本机扫描；「问工具本人」的命令表与机器无关，始终注入。
        ToolchainFactsText = settings.LoadToolchainFacts
            ? ToolchainFacts.BuildCurrent()
            : ToolchainFacts.Format(new ToolchainFacts.Facts([], [], []));
        StateDir = stateRoot;
        Git = git ?? throw new ArgumentNullException(nameof(git));
        SettingsLayerResults = settingsLayers ?? [];

        // 输出风格：内置 + 自定义（运行目录 OutputStyles/ 与 .claude/output-styles/）。
        // 配置里写了未知风格时回退 default 并提示，避免静默使用与用户预期不符的风格。
        _outputStyles = OutputStyleStore.Load(OutputStyleDirectories());
        _outputStyle = OutputStyleStore.Find(_outputStyles, settings.OutputStyle)
            ?? OutputStyleStore.Find(_outputStyles, OutputStyleStore.DefaultName)!;
        if (!string.IsNullOrWhiteSpace(settings.OutputStyle)
            && !string.Equals(_outputStyle.Name, settings.OutputStyle.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine(CommandOutput.Warning($"[输出风格] 未找到 \"{settings.OutputStyle}\"，已使用 {OutputStyleStore.DefaultName}（/output-style 查看可选风格）。"));
        }

        // 费用上限依赖 ModelPricing：没有任何单价时算不出费用，上限不会生效——启动就说清楚，
        // 避免用户以为设了预算却在不知不觉中花钱。
        if (settings.MaxBudgetUsd > 0 && settings.ModelPricing.Count == 0)
        {
            Console.WriteLine(CommandOutput.Warning("[费用上限] 未配置 ModelPricing，无法计算费用，--max-budget-usd 不会生效。"));
        }

        // 权限：配置基线 + /permissions 持久化增量（合并后生效；文件损坏时退化为只用配置）
        PermissionRules = PermissionStore.Load(PermissionsPath);
        var (allowedTools, deniedTools) = PermissionStore.Merge(
            settings.AllowedTools, settings.DeniedTools, PermissionRules);
        ToolPolicy = new ToolPolicy(allowedTools, deniedTools, settings.ReadOnlyMode);
        // 审批策略必须与 FileSystemPlugin 用同一实例：/approve 才能立刻影响后续工具调用
        FileApproval = fileApproval;
        // 插件清单必须在 Hooks 之前就位：MergedHooks 要把插件钩子并入配置基线
        PluginManifests = plugins ?? [];
        // 钩子：配置基线 + 插件钩子 + /hooks 持久化增量（合并后生效；文件损坏时退化为只用配置）
        HookRules = HookStore.Load(HooksPath);
        Hooks = new ToolHookRunner(MergedHooks(), workingRoot);
        FileChanges = fileChanges ?? new FileChangeJournal();
        FilePlugin = filePlugin ?? throw new ArgumentNullException(nameof(filePlugin));

        // 自定义斜杠命令：运行目录/Commands 优先，其次 WorkingRoot 的 .claude/commands（Claude Code 兼容）
        ReloadCustomCommands();

        // 命名子代理：运行目录/Agents 优先，其次 WorkingRoot 的 .claude/agents（Claude Code 兼容）
        ReloadAgentDefinitions();

        // 外部工具插件（供启动扫描/登记使用，工具清单刷新走 ToolRegistry 内同名实例）。
        // 可执行文件在 Tool/，登记数据在状态目录——必须与 ToolRegistry 里那份用同样的两个根，
        // 否则启动扫描登记进了状态目录、run_tool 却去 Tool/ 找清单。
        _toolPlugin = new ToolRegistryPlugin(toolsRoot, tempRoot, settings.MaxCommandOutputChars, toolsRegistryRoot);

        // 注入 LLM 登记草稿提取器：探测工具目录后，用主对话模型提炼登记草稿（失败回退逐项 Q&A）
        _toolPlugin.SetLlmExtractor(ExtractToolRegistrationDraftAsync);

        // 会话持久化：<StateDir>/Sessions（用户级状态目录，不随 bin 构建产物清理）；resumeId 非空则续聊既有会话。
        // --fork-session：把源会话记录复制到新 ID 再继续，原文件不动（可放心对比/回滚）。
        _sessions = new SessionStore(sessionsRoot, resumeId, forkSession, persist: !noSessionPersistence,
            workingRoot: WorkingRoot);
        // 目标每次持久变更都落一条 goal/change（事件溯源）：续聊时按顺序回放即可恢复，
        // 不需要在会话文件里存整份快照，也不会因为并发写覆盖而丢事件。
        Goals.OnChanged += change => _sessions.AppendGoalChange(change);
        _sessionResumed = !string.IsNullOrWhiteSpace(resumeId);
        if (!_sessions.PersistEnabled)
        {
            // 说清楚「这次不留痕」，避免用户之后翻 /sessions 找不到而以为丢了
            Console.WriteLine(CommandOutput.Warning($"[会话] --no-session-persistence：本次运行不落盘（会话 {_sessions.SessionId} 不可 --resume）"));
        }
        if (_sessions.ForkedFrom is { } forkSource)
        {
            Console.WriteLine(_sessions.ForkCopied
                ? $"  [会话] 已派生新会话 {_sessions.SessionId}（源 {forkSource}，原会话保持不变）"
                : $"  [会话] 未找到源会话 {forkSource}，已新建会话 {_sessions.SessionId}");
        }

        // 代码检查点：每次用户轮次落一个 turn，文件改动快照落盘到 Sessions/checkpoints/<会话ID>/，
        // 因此进程重启、/resume 续聊后仍能 /rewind code 把代码退回到某一轮之前。
        // 必须在确定 SessionId 之后接入；主 Agent 与子代理共用同一 FileChanges 实例，接一次即全部生效。
        // --no-session-persistence 时改放临时目录：本轮仍可 /rewind code，但退出随临时目录一起清掉。
        Checkpoints = new CheckpointStore(noSessionPersistence
            ? Path.Combine(TempRoot, "checkpoints", SessionId)
            : Path.Combine(SessionsDir, "checkpoints", SessionId));
        FileChanges.AttachCheckpoints(Checkpoints);

        // 后台任务生命周期：job/registered / job/settled 落盘 + 完成通知（忙时排队、空闲时唤醒输入循环）。
        // 进程级共享注册表；DisposeAsync 里 StopAllBackground 之后退订——收尾结算仍落盘，但不再唤醒垂死进程。
        // 先 -= 再 += 保证同一实例只订阅一次（重复订阅会把同一条通知处理两遍）。
        BackgroundCommandRegistry.Shared.Lifecycle -= OnJobLifecycle;
        BackgroundCommandRegistry.Shared.Lifecycle += OnJobLifecycle;
        _jobLifecycleSubscribed = true;

        // 技能清单默认占位（首次对话时异步刷新）
        SkillsDescription = "（技能清单加载中...）";

        // 记录构建阶段已注册的 MCP 插件名，供 ReloadMcpAsync 增删时精确断开
        foreach (var s in McpRegistryPlugin.CurrentlyActiveServers())
            _mcpPluginNames.Add(s.Name);

        // 跨项目索引：必须在建系统提示之前算好（续聊路径下面就会 BuildSystemMessage）。
        // 只读一次：它映的是本机别的项目，会话进行中不会变。
        RefreshProjectIndexDescription();

        // 续聊时把既有会话历史载回 _history
        if (_sessionResumed)
            LoadSessionIntoHistory();
    }

    /// <summary>异步创建 Agent 服务（构建 ToolRegistry 并联接入配置的 MCP 服务器）。</summary>
    /// <param name="applyOverrides">
    /// 分层设置应用之后再执行的配置覆盖（命令行参数用；命令行优先级最高）。
    /// 传 <c>null</c> 表示不覆盖。
    /// </param>
    /// <param name="continueLatest">
    /// <c>-c/--continue</c>：<paramref name="resumeId"/> 为空时自动续接最近一次会话；
    /// 没有历史会话则照常新建（打印提示）。两端（交互/无界面）共用这一处解析，
    /// 避免 Program.cs 与 PrintMode 各算一遍。
    /// </param>
    /// <param name="settingsFile">
    /// <c>--settings &lt;文件&gt;</c>：在 .claude 两层之上再叠一层显式设置文件
    /// （优先级最高，但仍低于 <paramref name="applyOverrides"/>）。
    /// </param>
    /// <param name="forkSession">
    /// <c>--fork-session</c>：续聊时把源会话记录复制到新 ID 再继续，原会话保持不变。
    /// 需要配合 <paramref name="resumeId"/> 或 <paramref name="continueLatest"/>（参数解析期已校验）。
    /// </param>
    /// <param name="noSessionPersistence">
    /// <c>--no-session-persistence</c>：本次运行不写会话文件（也不载入），退出后不留痕；
    /// 代码检查点改放临时目录（随退出清空）。只允许无界面模式（参数解析期已校验）。
    /// </param>
    /// <param name="settingSources">
    /// <c>--setting-sources</c>：启用哪些设置层（user / project / local）。null = 默认（project + local）。
    /// </param>
    public static async Task<AgentService> CreateAsync(
        AgentSettings settings, string? resumeId = null, Action<AgentSettings>? applyOverrides = null,
        bool continueLatest = false, string? settingsFile = null, bool forkSession = false,
        bool noSessionPersistence = false, SettingsLayers.SettingSources? settingSources = null)
    {
        settings ??= new AgentSettings();

        // 程序运行目录（exe 所在位置）：Skills/、Tool/（可执行文件）、Commands/、Agents/ 等**资产**
        // 跟随这里（构建时拷贝）；而会话/检查点/权限/钩子、知识库、工具登记清单等**运行时积累的用户数据**
        // 放用户级 StateDir（见下），不随 dotnet clean / 重装二进制一起消失。
        var runtimeDir = AppContext.BaseDirectory;

        // 自己脚本的目录：含 SKAgent.csproj 的那一层（用于 WorkingRoot 向上找解决方案根，而非资产存储基准）
        var scriptRoot = ResolveScriptRoot();

        // 当前要操作的目录：**进程当前目录**（对标 Claude Code，一份安装可被任意项目复用）。
        // cwd 落在程序自己的脚本树内时视为“没指定”，退回向上探测项目根
        // （sln(x) / CLAUDE.md / AGENTS.md / .claude / .skagent 任一命中）。
        // （必须先解析：下面的分层设置正是从 WorkingRoot 下的 .skagent/ 读取的）
        var workingResolution = ResolveWorkingRootDetailed(scriptRoot, Directory.GetCurrentDirectory());
        var workingRoot = workingResolution.Path;
        if (workingResolution.Marker is { } workingMarker)
            Console.WriteLine(CommandOutput.Hint($"[工作目录] 识别到项目标记 {workingMarker}，工作根: {workingRoot}"));

        // 核心提示词外置文件（SKAgent.md）：六七千字、几十条规则，写在 appsettings.json 里
        // 每个换行都得写成字面量 \n，改一句话要在整行里数转义（历史上已多次因此弄坏整段提示）。
        // 这里在「分层设置与命令行覆盖之前」读入 —— 优先级 **文件 < 分层设置 < 命令行**，
        // 因此 .claude/settings.json 与 --system-prompt 仍然能覆盖文件内容。
        // 文件缺失/读取失败不算启动失败：回退到配置里的 SystemPrompt。
        var promptFile = SystemPromptFile.Resolve(null, runtimeDir, scriptRoot);
        if (SystemPromptFile.Read(promptFile) is { } promptText)
        {
            settings.SystemPrompt = promptText;
            Console.WriteLine(CommandOutput.Hint($"[提示词] 已从 {Path.GetFileName(promptFile)} 载入（{promptText.Length} 字符）"));
        }
        else if (promptFile is not null)
        {
            Console.WriteLine(CommandOutput.Hint($"[提示词] {Path.GetFileName(promptFile)} 内容为空，回退到 appsettings.json 的 SystemPrompt"));
        }

        // 分层设置：用户 ~/.claude/settings.json → 项目 .claude/settings.json → 本机 .claude/settings.local.json
        // （后者优先；只覆盖文件里写了的字段，基线仍是 appsettings.json）
        // 默认不含用户级（~/.claude/settings.json 通常属于 Claude Code 本体），需 --setting-sources user 显式启用。
        var sources = settingSources ?? SettingsLayers.SettingSources.Default;
        if (settingSources is not null)
            Console.WriteLine(CommandOutput.Hint($"[设置] 启用的层: {SettingsLayers.DescribeSources(sources)}（--setting-sources）"));
        var settingsLayers = SettingsLayers.ApplyAll(settings, workingRoot, sources).ToList();

        // --settings <文件>：显式指定的设置层，优先级高于 .claude 两层，
        // 仍低于下面的命令行覆盖（--model / --allowed-tools 等）。
        // 文件存在性与 JSON 合法性已在 CliOptions.Parse 预检过，这里只加载。
        if (!string.IsNullOrWhiteSpace(settingsFile))
            settingsLayers.Add(SettingsLayers.ApplyFile(settings, settingsFile));

        foreach (var layer in settingsLayers)
        {
            if (!layer.Exists && layer.Error is null)
                continue; // 没写这两层是常态，不刷屏
            Console.WriteLine(CommandOutput.Hint($"[设置] {SettingsLayers.Describe(layer, workingRoot)}"));
        }

        // 命令行覆盖（-p 模式的 --model / --max-turns / --allowed-tools）：
        // 必须在分层设置之后应用，否则会被 .claude/settings.json 反过来覆盖。
        applyOverrides?.Invoke(settings);

        // 提醒开关（DisabledNudges）：必须在建 Agent 之前装配，否则首轮就可能触发一条本该关掉的提醒。
        // 拼错的名字要显式提示——静默失效会让用户以为关掉了，实际还在响；
        // 安全类护栏点名关闭同样提示被拒绝（它们不可关闭）。
        NudgeGate.Configure(settings.DisabledNudges, out var unknownNudges, out var protectedNudges);
        if (unknownNudges.Count > 0)
            Console.WriteLine(CommandOutput.Warning(
                $"[提醒] 不认识的 DisabledNudges 项：{string.Join("、", unknownNudges)}（用 /nudges 查看全部 id）"));
        if (protectedNudges.Count > 0)
            Console.WriteLine(CommandOutput.Warning(
                $"[提醒] 安全类护栏不可关闭，已忽略：{string.Join("、", protectedNudges)}"));

        // 五类资产目录（技能 / 外部工具 / 命令 / 子代理 / 输出风格）统一按 ResolveAssetDir 的优先级解析：
        // ① <运行目录>/.skagent/<名字>（新布局：随构建/发布拷贝，脚本目录不再被五个同级文件夹占满）
        // ② <脚本目录>/.skagent/<名字>（新布局的源码树副本）
        // ③ <运行目录>/<名字> ④ <脚本目录>/<名字>（旧布局）——四层都留，老安装与便携拷贝都能照常用。
        var skillsRoot = ResolveAssetDir(runtimeDir, scriptRoot, settings.SkillsDir);
        var toolsRoot = ResolveAssetDir(runtimeDir, scriptRoot, settings.ToolsDir);
        var commandsRoot = ResolveAssetDir(runtimeDir, scriptRoot, settings.CommandsDir);
        var agentsRoot = ResolveAssetDir(runtimeDir, scriptRoot, settings.AgentsDir);
        var outputStylesRoot = ResolveAssetDir(runtimeDir, scriptRoot, settings.OutputStylesDir);

        // 运行时状态目录（会话 / 检查点 / 输入历史 / 权限 / 钩子）：默认在**用户级目录**，
        // 不放在 bin 输出目录里——那是构建产物，dotnet clean / 删 bin 会连用户数据一起清掉。
        var stateRoot = StateRoot.Resolve(workingRoot, settings.StateDir);
        var sessionsRoot = Path.Combine(stateRoot, StateRoot.SessionsDirName);

        // --no-session-persistence 不落盘，连状态目录都不建（下面两处迁移都跳过）。
        if (!noSessionPersistence)
        {
            // 一次性迁移：旧默认状态目录（%LOCALAPPDATA%\SKAgent\state\<键>）整体复制到 ~/.skagent/<键>。
            // 会话/检查点/知识库/工具登记/权限/钩子都在里面，不迁的话升级后等于全部失联。
            // 只复制、不删旧文件。
            var legacyStateRoot = StateRoot.LegacyDefaultStateRoot(workingRoot);
            var stateMigrated = StateRoot.MigrateLegacyStateRoot(legacyStateRoot, stateRoot,
                msg => Console.WriteLine(CommandOutput.Hint($"[状态] {msg}")));
            if (stateMigrated > 0)
                Console.WriteLine(CommandOutput.Success($"[状态] 已从旧位置迁移 {stateMigrated} 个文件到 {stateRoot}（旧文件保留未删）"));

            // 一次性迁移：把更早的 <运行目录>/Sessions（bin/**/Sessions）会话与检查点也复制过来。
            var migrated = StateRoot.MigrateLegacySessions(sessionsRoot, runtimeDir,
                msg => Console.WriteLine(CommandOutput.Hint($"[状态] {msg}")));
            if (migrated.Count > 0)
                Console.WriteLine(CommandOutput.Success($"[状态] 已从旧位置迁移 {migrated.Count} 个会话到 {sessionsRoot}（旧文件保留未删）"));
        }

        // 一次性迁移：MCP 登记清单原来写在运行目录的 Tool/mcp.json（dotnet clean / 重装二进制就没了），
        // 现在放状态目录。只复制、不删旧文件；目标已存在时以状态目录为准。
        var mcpRegistryRoot = Path.Combine(stateRoot, "mcp");
        if (StateRoot.MigrateLegacyFile(Path.Combine(toolsRoot, McpRegistryPlugin.RegistryFile),
                Path.Combine(mcpRegistryRoot, McpRegistryPlugin.RegistryFile),
                msg => Console.WriteLine(CommandOutput.Hint($"[状态] {msg}"))))
            Console.WriteLine(CommandOutput.Success($"[状态] 已把 MCP 登记清单从 Tool/ 迁移到 {mcpRegistryRoot}（旧文件保留未删）"));

        // 知识库：note_knowledge 沉淀的是**运行时积累的用户经验**，和会话一样属于用户数据，
        // 不能放运行目录（dotnet clean / 重装二进制会连经验一起清掉）。放状态根下的 knowledge/。
        // 旧版本放在 <运行目录>/Knowledge（或源码树，或新布局的 <脚本目录>/.skagent/Knowledge），
        // 首次启动把里面的 .md 复制过来（只复制不删）。
        var knowledgeRoot = Path.Combine(stateRoot, "knowledge");
        Directory.CreateDirectory(knowledgeRoot);
        var legacyKnowledgeDirs = new[]
            {
                Path.Combine(scriptRoot, AssetDirName, settings.KnowledgeDir),
                Path.Combine(runtimeDir, settings.KnowledgeDir),
                Path.Combine(scriptRoot, settings.KnowledgeDir),
            }
            .Where(d => !string.Equals(Path.GetFullPath(d), Path.GetFullPath(knowledgeRoot), StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var knowledgeMigrated = 0;
        foreach (var legacy in legacyKnowledgeDirs)
            knowledgeMigrated += StateRoot.MigrateLegacyDirectory(legacy, knowledgeRoot, "*.md",
                msg => Console.WriteLine(CommandOutput.Hint($"[状态] {msg}")));
        if (knowledgeMigrated > 0)
            Console.WriteLine(CommandOutput.Success($"[状态] 已把 {knowledgeMigrated} 个知识库文件从 Knowledge/ 迁移到 {knowledgeRoot}（旧文件保留未删）"));

        // 工具登记清单（tools.json / .pids.json / <name>/NOTES.md）同样是用户数据：
        // 可执行文件仍留在 Tool/（资产，跟随安装位置），登记与踩坑记录放状态根下的 tools/。
        var toolsRegistryRoot = Path.Combine(stateRoot, "tools");
        Directory.CreateDirectory(toolsRegistryRoot);
        var registryMigrated = 0;
        foreach (var file in new[] { ToolRegistryPlugin.ManifestFile, ToolRegistryPlugin.PidsFile })
        {
            if (StateRoot.MigrateLegacyFile(Path.Combine(toolsRoot, file),
                    Path.Combine(toolsRegistryRoot, file),
                    msg => Console.WriteLine(CommandOutput.Hint($"[状态] {msg}"))))
                registryMigrated++;
        }
        // 每工具的使用经验 Tool/<name>/NOTES.md 也要跟着搬：不搬的话升级后模型会当它从未存在过，
        // 之前踩过的坑要重新踩一遍。逐个工具目录判断，非工具目录（如没有 NOTES.md）自然跳过。
        try
        {
            foreach (var toolDir in Directory.EnumerateDirectories(toolsRoot))
            {
                var toolName = Path.GetFileName(toolDir);
                if (toolName.StartsWith('.')) continue; // 与启动扫描口径一致：点开头的是私货
                if (StateRoot.MigrateLegacyFile(Path.Combine(toolDir, ToolRegistryPlugin.NotesFile),
                        Path.Combine(toolsRegistryRoot, toolName, ToolRegistryPlugin.NotesFile),
                        msg => Console.WriteLine(CommandOutput.Hint($"[状态] {msg}"))))
                    registryMigrated++;
            }
        }
        catch (Exception ex)
        {
            // 枚举失败（权限/占用）只记一行，不影响启动
            Console.WriteLine(CommandOutput.Warning($"[状态] 扫描工具目录失败，使用经验未迁移：{ex.Message}"));
        }
        if (registryMigrated > 0)
            Console.WriteLine(CommandOutput.Success($"[状态] 已把工具登记数据从 Tool/ 迁移到 {toolsRegistryRoot}（可执行文件仍留在 Tool/，旧文件保留未删）"));

        // 一次性迁移：pm.json / components.lock 原来放在 .claude/，现在放我们自己的 .skagent/。
        // 只复制、不删旧文件——.claude/ 是 Claude Code 的地盘，我们不删里面的东西。
        MigrateLegacyPmFiles(workingRoot, msg => Console.WriteLine(CommandOutput.Hint($"[配置] {msg}")));

        // -c/--continue：续接最近一次会话（没有历史会话就照常新建，不报错）
        if (continueLatest && string.IsNullOrWhiteSpace(resumeId))
        {
            var latest = SessionStore.FindLatestSessionId(sessionsRoot);
            if (latest is null)
                Console.WriteLine(CommandOutput.Hint("[续聊] --continue 未找到历史会话，已新建会话。"));
            else
            {
                resumeId = latest;
                Console.WriteLine(CommandOutput.Hint($"[续聊] --continue → 最近会话 {latest}"));
            }
        }

        // 临时脚本目录：WorkingRoot 下的 .agent-tmp/（Agent 生成的临时脚本/中间产物统一放这里，退出自动清空）
        var tempRoot = Path.Combine(workingRoot, settings.TempDir);

        // 插件：plugins.json 持久化增量 + 配置基线（appsettings.PluginDirs / --plugin-dir）。
        // 组件（技能/命令/子代理/钩子/MCP）不单独维护，全部合并进各自的现有加载链路。
        var pluginEntries = PluginStore.Merge(
            PluginStore.Load(Path.Combine(stateRoot, "plugins.json")),
            settings.PluginDirs, workingRoot);
        var pluginManifests = PluginManifest.LoadAll(pluginEntries, out var pluginMessages);
        foreach (var message in pluginMessages)
            Console.WriteLine(CommandOutput.Detail($"[插件] {message}"));
        foreach (var plugin in pluginManifests)
        {
            var version = string.IsNullOrWhiteSpace(plugin.Version) ? "" : $" v{plugin.Version}";
            Console.WriteLine(CommandOutput.Detail($"[插件] {(plugin.Enabled ? "已加载" : "已禁用")} {plugin.Name}{version}（{plugin.DescribeComponents()}）← {plugin.RootPath}"));
        }
        if (pluginManifests.Count > 0)
            Console.WriteLine(CommandOutput.Hint($"[插件] 共 {pluginManifests.Count} 个（启用 {pluginManifests.Count(p => p.Enabled)}），/plugin 查看"));

        // 文件改动日志：ToolRegistry 里的 FileSystemPlugin 要用它留撤销快照，所以先于 ToolRegistry 构建
        var fileChanges = new FileChangeJournal();

        // 文件审批策略：同样要先于 ToolRegistry 构建（FileSystemPlugin 与 /approve 共用同一实例）
        FileApprovalPolicy.TryParse(settings.ApprovalMode, out var approvalMode);
        var fileApproval = new FileApprovalPolicy(settings.ApproveFileChanges, approvalMode);

        // 读取记账：「先读后写」校验。RequireReadBeforeWrite 关闭时传 null，插件自动跳过全部核对
        var readRegistry = settings.RequireReadBeforeWrite ? new ReadRegistry() : null;

        // 本轮叫停信号：用户在确认框里选「先别动 / 沟通讨论」或取消时置位，
        // 主工具循环在当前工具批之后就地结束整轮（见 TurnStopSignal）。
        // 必须先于文件插件创建——写文件的确认门同样要能叫停整轮，而不只是回一句「已取消」。
        var stopSignal = new TurnStopSignal();

        // 文件读写插件先于 ToolRegistry 创建：/add-dir 需要直接扩展同一个实例的可访问目录。
        // 越界路径的会话级授权（PathAccessMode）也在这里生效：ask 时工具内就地询问用户。
        var pathAccessMode = PathAccessPolicy.Parse(settings.PathAccessMode);
        var filePlugin = new FileSystemPlugin(workingRoot, settings.ApproveFileChanges, tempRoot,
            fileChanges, fileApproval, readRegistry, pathAccessMode, stopSignal);

        // Git 访问实例先于 ToolRegistry 创建：模型侧注册只读函数，/commit 命令共用同一实例执行提交
        var gitPlugin = new GitPlugin(workingRoot);

        // 跨轮目标：GoalStore 持有领域状态（事件溯源 + CAS），GoalDriver 负责自动续行准入。
        // 两者都先于 ToolRegistry 创建——GoalPlugin 与主循环/命令层必须共用同一实例。
        var goalStore = new GoalStore(settings.GoalMaxRounds);
        var goalDriver = new GoalDriver(goalStore);

        // 决策簿：先于 ToolRegistry 创建——ClarifyPlugin 记录、系统提示与压缩摘要渲染都要用同一实例。
        // 续聊时由 agent.RestoreDecisionsFromLines() 回放 role="decision" 行恢复。
        var decisions = new DecisionLog();
        // 意图展示插件同样先于 ToolRegistry 创建：它要读决策簿，主循环要在用户开口时清掉「先别动」。
        var intentions = new IntentionPlugin(decisions, stopSignal);

        var (tools, chat, todoPlugin, skillsPlugin, presentPlugin) = await BuildToolsAsync(settings, skillsRoot, toolsRoot, toolsRegistryRoot, mcpRegistryRoot, knowledgeRoot, workingRoot, tempRoot, fileChanges, fileApproval, filePlugin, gitPlugin, pluginManifests, goalStore, goalDriver, decisions, intentions, stopSignal, sources);

        // 主 Agent 实例（子代理技能清单读取其后于引用）
        var agent = new AgentService(settings, tools, scriptRoot, skillsRoot, toolsRoot, toolsRegistryRoot, knowledgeRoot, commandsRoot, agentsRoot, outputStylesRoot, workingRoot, tempRoot, stateRoot, sessionsRoot, settingsLayers, fileChanges, chat, fileApproval, filePlugin, gitPlugin, pluginManifests, goalStore, goalDriver, resumeId, forkSession, noSessionPersistence);
        agent.Todos = todoPlugin;
        agent.Decisions = decisions;
        agent.Intentions = intentions;
        // 意图插件要能在用户选「只读侦察」时置位本轮只读（见 ToolPolicy.TurnReadOnly）。
        // 策略实例是主 Agent 构造时才建的，晚于插件，所以这里补一次注入。
        intentions.Policy = agent.ToolPolicy;
        // 默认不阻塞的计划展示要能看见「用户已经在打字」：与执行中消息共用同一条通道（只 peek 不取）。
        intentions.PendingUserInput = () => agent.HasPendingUserInput?.Invoke() == true;
        // 计划确认口径（PlanConfirmMode）：auto = 展示即继续（默认），ask = 每份计划都弹框等回答。
        intentions.ConfirmEveryPlan = IntentionPlugin.PlanConfirmModeIsAsk(settings.PlanConfirmMode);
        // 与文件/澄清/意图插件共用同一实例：工具置位，工具循环消费（见 TurnStopSignal）。
        agent.StopSignal = stopSignal;
        agent.SkillsPlugin = skillsPlugin;
        // 越界目录被工具内授权后立即重建系统提示：【额外可访问目录】分节要跟着变，
        // 否则模型在后续步骤里仍以为那里不可访问。
        filePlugin.RootGranted += _ => agent.RebuildSystemPromptAfterRootsChange();
        // 清单落盘 + 续聊恢复：构造阶段 Todos 还没挂上，这里补做一次。
        agent.WireTodoPersistence();
        // 交付声明落盘：present 成功后写 deliverables/presented 事件（模型可见 ⟺ 已记录）
        agent.WirePresentPersistence(presentPlugin);
        // 决策落盘 + 刷新系统提示：答案一记下就写 role="decision" 行，并让【用户已确认的决策】跟着变。
        agent.WireDecisionPersistence();
        if (agent.IsSessionResumed)
        {
            agent.RestoreTodosFromLines();
            agent.RestoreGoalFromLines();
            agent.RestoreDecisionsFromLines();
            agent.RebuildSystemPrompt();   // 让系统提示带上恢复出来的【当前任务清单】/【当前目标】/【用户已确认的决策】
        }
        agent.SettingSources = sources;

        // 跨会话引用插件：read_session 让模型主动回顾另一个已保存会话。
        // 读取走无副作用入口（SessionStore.ReadSessionLines 不碰当前会话标题），
        // 与用户输入的 @session:<id> 共用同一套渲染。
        tools.Plugins.Add(ToolPlugin.FromObject(
            new SessionPlugin(agent.LoadSessionForReference, () => agent.ListSessions()), ToolJsonOptions));

        // 子代理插件：需要已构建的 ToolRegistry + 主 Agent 的技能/工具清单读取器 + 同一份工具权限策略
        // agentProvider 让委派时能取到最新的命名子代理定义（/agents 刷新后立即生效）
        tools.Plugins.Add(ToolPlugin.FromObject(
            new SubagentPlugin(tools, chat, () => agent.SkillsDescription, () => agent.ToolsDescription,
                agent.ToolPolicy, agent.Hooks, settings.MaxSubagentSteps, settings.MaxParallelSubagents,
                () => agent.ReloadAgentDefinitions(), settings.MaxContextTokens,
                settings.SubagentTimeoutSeconds, workingRoot), ToolJsonOptions));

        // 工作流插件：JSON DAG 调度，每个节点复用子代理隔离执行；事件（run-start/node-start/
        // node-end/run-end）落会话文件，供审计与续聊复盘。构造参数与子代理保持一致。
        var workflowPlugin = new WorkflowPlugin(
            tools, chat, () => agent.SkillsDescription, () => agent.ToolsDescription,
            agent.ToolPolicy, agent.Hooks, settings.MaxSubagentSteps, settings.MaxParallelSubagents,
            () => agent.ReloadAgentDefinitions(), settings.MaxContextTokens,
            settings.SubagentTimeoutSeconds, workingRoot);
        agent.WireWorkflowPersistence(workflowPlugin);
        tools.Plugins.Add(ToolPlugin.FromObject(workflowPlugin, ToolJsonOptions));

        // MCP 注册表插件：运行时自管理 MCP 服务器（mcp_list/mcp_add/mcp_remove，
        // 持久化 <StateDir>/mcp/mcp.json——不再写运行目录的 Tool/mcp.json，那个会被 dotnet clean 清掉）
        // 回调指向主 Agent 的 ReloadMcpAsync，增删后即时增量连接/断开
        var mcpRegistryPlugin = new McpRegistryPlugin(mcpRegistryRoot, agent.ReloadMcpAsync);
        agent.McpRegistry = mcpRegistryPlugin;
        tools.Plugins.Add(ToolPlugin.FromObject(mcpRegistryPlugin, ToolJsonOptions));

        // [sessionStart 钩子] 会话启动（只观察）：配置与 ToolRegistry 就绪后运行一次，输出作为提示打印。
        await agent.RunSessionLifecycleHookAsync(ToolHookRunner.SessionStart);

        return agent;
    }

    /// <summary>列出已保存的会话（供 /sessions 与启动横幅）。</summary>
    public IReadOnlyList<SessionStore.SessionInfo> ListSessions() => _sessions.ListSessions();

    /// <summary>
    /// 读取某个已保存会话并渲染成可读文本，供用户输入的 @session:&lt;id&gt; 与 read_session 共用。
    /// **无副作用**：走 SessionStore.ReadSessionLines（不调 CaptureTitle），
    /// 不会把别的会话标题写成当前会话标题。找不到返回 null。
    /// </summary>
    public SessionReferenceContent? LoadSessionForReference(string sessionId)
        => BuildSessionReference(_sessions, sessionId);

    /// <summary>纯逻辑入口（供 E2E 直接验证渲染结果）。</summary>
    internal static SessionReferenceContent? BuildSessionReference(SessionStore sessions, string sessionId)
    {
        var info = sessions.FindSession(sessionId);
        if (info is null) return null;
        var lines = sessions.ReadSessionLines(info.Id);
        if (lines.Count == 0) return null;
        var body = SessionExporter.RenderMarkdown(lines, info.Id, DateTime.Now, maxToolResultChars: 1200);
        return new SessionReferenceContent(info.Id, info.Summary, body);
    }

    /// <summary>
    /// 本次续聊已读入的原始行，供「重建历史」与「终端复盘」共用。
    /// 不缓存会让同一个会话文件被 <see cref="SessionStore.LoadRawLines"/> 整篇读两遍
    /// （实测 600 条消息的会话：读 2 次、终端刷 644 行）。
    /// </summary>
    private IReadOnlyList<string>? _resumedLines;

    /// <summary>终端复盘最多回放的条目数（更早的只提示省略，不逐条打印）。</summary>
    internal const int ResumedPrintLimit = 20;

    /// <summary>把某个会话的历史载回内存，切换当前会话文件。返回是否成功。</summary>
    public bool ResumeSession(string resumeId, Action<string>? notify = null)
    {
        _sessions.Resume(resumeId, notify);
        LoadSessionIntoHistory(_sessions.LoadRawLines());
        _sessionResumed = true;
        return _history.Count > 0;
    }

    /// <summary>从当前会话文件末尾回退 N 条记录，并同步截断内存历史。返回实际移除条数。</summary>
    public int Rewind(int n)
    {
        var removed = _sessions.TrimTrailing(n);
        if (removed == 0) return 0;

        // 内存历史**以文件为准重建**，不能按 removed 条数直接 RemoveRange。
        // 会话文件按「行」计（一次工具调用、一条工具结果各占一行），内存历史按「消息」计，
        // 两者的条数根本不对应：按行数删消息会错位——要么多删掉本该保留的回复，
        // 要么留下没有结果回填的悬空工具调用（下一个请求直接 400）。
        // 重建走 RebuildChatHistory：工具调用/结果被聚合成一段文本，天然不会出现半截调用链。
        LoadSessionIntoHistory();
        return removed;
    }

    /// <param name="lines">
    /// 已读取的原始行；传 null 表示按当前会话文件重新读取（<see cref="Rewind"/> 必须重读，
    /// 否则会拿回退前的旧内容重建历史）。
    /// </param>
    private void LoadSessionIntoHistory(IReadOnlyList<string>? lines = null)
    {
        var loaded = lines ?? _sessions.LoadRawLines();
        // 复盘与清单恢复共用这份内容：构造阶段（CreateAsync 之前）就用它恢复不了清单
        // （Todos 尚未挂上），必须让 CreateAsync 再调 RestoreTodosFromLines 时还能拿到同一份行；
        // 之前只在「显式传入」时才保存，导致构造阶段读完就丢，续聊后 /todos 恒为空（实测踩过）。
        // 首次载入（构造 / 切换会话）才打印一行接续提示；/rewind 重载时不重复刷屏。
        var firstLoad = _history.Count == 0;
        _resumedLines = loaded;
        // 事件脊柱的轮次编号接着上次继续：只增不减，避免续聊后新一轮与旧记录撞号。
        _turnCounter = Math.Max(_turnCounter, SessionStore.MaxTurnNumber(loaded));
        // 用量接着算：/cost、/status 与 --max-budget-usd 在续聊后都要基于「本会话已花的钱」。
        // 放在建历史之前无所谓，但必须在任何模型调用之前（此时 _chat 已就绪）。
        RestoreUsageFromLines(firstLoad);
        // 上下文校准比值同理：只活在内存里，续聊/重启后不播种的话轮首压缩会拿未校准的字符估算
        // 去比 token 阈值（实测会话 20261224-114818 turn 6 因此多压了一次）。
        // 取最后一条带 calibratedTokens 的 request/header；没有就保持原样（新会话即空）。
        _contextCalibration.RestoreFromLines(loaded);
        // 先恢复清单再建系统提示：【当前任务清单】一节要带上它。
        // 构造阶段 Todos 还没挂上（CreateAsync 里才赋值），那次是空操作，
        // 之后由 CreateAsync 显式再调一次。
        RestoreTodosFromLines();
        // 决策同理：【用户已确认的决策】一节要用；/rewind 重载历史后也要重新对齐
        // （回退掉的那段里记录的答案不该继续生效，但当前这条链只做增量恢复，
        //  与清单口径一致——已有记录不会被清空）。
        RestoreDecisionsFromLines();
        // 目标同理：回放 goal/change 事件恢复当前目标，【当前目标】一节要用；
        // 恢复后一律 disarmed——跨轮自动续行是进程本地状态，续聊/派生后必须由人 /goal resume。
        RestoreGoalFromLines();
        _history.Clear();
        _history.AddRange(BuildResumedHistory(loaded, BuildSystemMessage()));
        // 历史整篇换掉了（续聊 / /rewind）：上一次留下的读取去重记录指向的正文已经不在上下文里，
        // 继续抑制会让模型永远拿不到那些内容。
        FilePlugin.InvalidateReadCache();
    }

    /// <summary>
    /// 把任务清单变更落到会话文件，并让系统提示里的【当前任务清单】跟着变
    /// （否则模型会看到「提示说 A、最近一次 todo_write 结果说 B」）。
    /// 轮内只登记、轮末统一重建，保住前缀缓存（见 <see cref="RefreshVolatileSystemPrompt"/>）。
    /// </summary>
    private void WireTodoPersistence()
    {
        if (Todos is null) return;
        Todos.OnChanged = items =>
        {
            _sessions.AppendTodo(items);
            // 常驻清单面板由宿主订阅这个事件刷新（TerminalUi 不直接依赖 TodoPlugin 实例）。
            Events.Publish(new TodoChangedEvent(items));
            RefreshVolatileSystemPrompt();
        };
    }

    /// <summary>
    /// 把用户已确认的决策落到会话文件（<c>role="decision"</c> 行），并让系统提示里的
    /// 【用户已确认的决策】跟着变——否则模型会看到「提示说没确认、工具结果说已确认」。
    /// 落盘失败不影响工具结果（答案已经在决策簿里，本轮照常生效）。
    /// 与任务清单一样轮内只登记、轮末统一重建（见 <see cref="RefreshVolatileSystemPrompt"/>）。
    /// </summary>
    private void WireDecisionPersistence()
    {
        Decisions.OnRecorded = decision =>
        {
            try
            {
                _sessions.AppendDecision(decision.Question, decision.Answer, decision.Supersedes);
            }
            catch (Exception ex)
            {
                DebugLog.Write(DebugLog.Category.Session, $"决策落盘失败：{ex.Message}");
            }
            RefreshVolatileSystemPrompt();
        };
        // 已批准的计划同样要落盘 + 进系统提示：压缩后它是「计划已经批过、别再问」的唯一确定性凭据。
        Decisions.OnPlanRecorded = plan =>
        {
            try
            {
                _sessions.AppendPlan(plan.Understanding, plan.Plan, plan.Objective, plan.Confirmed);
            }
            catch (Exception ex)
            {
                DebugLog.Write(DebugLog.Category.Session, $"计划落盘失败：{ex.Message}");
            }
            RefreshVolatileSystemPrompt();
        };
    }

    /// <summary>从已读入的会话行恢复用户已确认的决策（续聊 / /rewind 用）。没有记录时保持现状。</summary>
    internal void RestoreDecisionsFromLines()
    {
        var restored = DecisionLog.ParseFromLines(_resumedLines);
        if (restored.Count > 0) Decisions.Load(restored);
        // 计划同理：续聊后模型要知道「上一轮批的是哪个计划」，否则会从头再确认一遍。
        if (DecisionLog.ParsePlanFromLines(_resumedLines) is { } plan) Decisions.LoadPlan(plan);
    }

    /// <summary>把交付声明落到会话文件（deliverables/presented 事件）。失败不影响工具结果。</summary>
    private void WirePresentPersistence(PresentPlugin present)
    {
        // 省略 files 时的自动清单：系统本来就知道本轮改了哪些文件，不必让模型把路径逐个抄一遍。
        // 删除的文件与构建/临时目录不算交付物（与轮末汇总同一口径）；存在性校验交给 Present 自己做。
        present.AutoFiles = () =>
            ChangeSet.BuildSince(FileChanges, FileChanges.TurnStartId)
                .Where(c => !c.Deleted && !ChangeSet.IsIgnoredPath(c.RelPath))
                .Select(c => new PresentPlugin.Deliverable(c.FullPath, ""))
                .ToList();

        present.OnPresented = files =>
        {
            try
            {
                _sessions.AppendPresented(
                    _turnCounter,
                    files.Select(f => (f.Path, f.Description)).ToList());
            }
            catch (Exception ex)
            {
                DebugLog.Write(DebugLog.Category.Session, $"交付声明落盘失败：{ex.Message}");
            }
        };
    }

    /// <summary>
    /// 把工作流事件落到会话文件（workflow/run-start|node-start|node-end|run-end）。
    /// 事件观察者出错不能影响调度与工具结果，所以这里只记日志。
    /// </summary>
    private void WireWorkflowPersistence(WorkflowPlugin workflow)
    {
        workflow.OnEvent = evt =>
        {
            try
            {
                _sessions.AppendWorkflowEvent(_turnCounter, evt);
            }
            catch (Exception ex)
            {
                DebugLog.Write(DebugLog.Category.Session, $"工作流事件落盘失败：{ex.Message}");
            }
        };
    }

    /// <summary>
    /// 从已读入的会话行恢复最近一次任务清单（续聊用）。
    /// 会话里没有任何清单记录时保持现状——不能把刚恢复的清单又清空。
    /// </summary>
    internal void RestoreTodosFromLines()
    {
        if (Todos is null) return;
        if (ParseLastTodoRecord(_resumedLines) is not { } items) return;
        Todos.Load(items);
    }

    /// <summary>
    /// 从已读入的会话行回放 <c>goal/change</c> 事件恢复当前目标（续聊用）。
    /// 回放严格按顺序校验 revision；首个不一致即停止并保留已恢复部分（打印一行警告）。
    /// 恢复后自动续行恒为未启用（ARM 是进程本地状态，见 GoalStore.LoadFromLines）。
    /// </summary>
    internal void RestoreGoalFromLines()
    {
        Goals.LoadFromLines(_resumedLines);
        if (Goals.ReplayError is { } error)
            Console.WriteLine(CommandOutput.Warning($"[目标] 回放会话记录时出错（已回放至出错点）：{error}"));
        else if (Goals.Current is { } goal)
            Console.WriteLine(CommandOutput.Hint($"[目标] 已恢复：{goal.Objective}（{GoalStore.PhaseLabel(goal.Phase)}，"
                + $"{goal.RoundsStarted}/{goal.MaxGoalRounds} 轮；自动续行未启用，/goal resume 可继续）"));
    }

    /// <summary>
    /// 取会话里**最后一条** todo 记录（纯函数，供 E2E）：空数组也算有效记录（表示已清空），
    /// 用来覆盖更早的清单；没有这类记录返回 null。坏行跳过，不影响其余记录。
    /// </summary>
    internal static List<Plugins.TodoPlugin.TodoItem>? ParseLastTodoRecord(
        IReadOnlyList<string>? lines)
    {
        if (lines is null) return null;
        List<Plugins.TodoPlugin.TodoItem>? last = null;
        foreach (var line in lines)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (!root.TryGetProperty("role", out var role) || role.GetString() != "todo") continue;
                if (!root.TryGetProperty("items", out var arr) || arr.ValueKind != JsonValueKind.Array) continue;

                var items = new List<Plugins.TodoPlugin.TodoItem>();
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    var content = el.TryGetProperty("content", out var c) ? c.GetString() : null;
                    if (string.IsNullOrWhiteSpace(content)) continue;
                    var status = el.TryGetProperty("status", out var s) ? s.GetString() : null;
                    items.Add(new Plugins.TodoPlugin.TodoItem(
                        content, Plugins.TodoPlugin.NormalizeStatus(status)));
                }
                last = items;
            }
            catch
            {
                // 单行损坏时跳过，不影响其它记录
            }
        }
        return last;
    }

    /// <summary>
    /// 续聊时把会话里已记录的用量接续回累计器。
    ///
    /// **为什么必须做**：用量每轮都落盘（<c>role=usage</c>），但早先续聊时没人读回，
    /// 于是 <c>--resume</c> 后 <c>/cost</c> 与 <c>/status</c> 一律显示「暂无数据」，
    /// <c>--max-budget-usd</c> 也把已经花掉的钱当成 0——同一类缺陷：数据已持久化却没在续聊时恢复。
    ///
    /// 没有任何用量记录时直接返回、**不清空**当前累计：老会话可能一条 usage 都没有，
    /// 而当前进程里也许已经有（未被持久化的）用量，不能因此归零。
    /// </summary>
    private void RestoreUsageFromLines(bool announce)
    {
        var records = ParseUsageRecords(_resumedLines);
        if (records.Count == 0) return;

        var total = _chat.Usage.Restore(records);
        if (announce)
            Console.WriteLine(CommandOutput.Hint($"[用量] 已接续 {records.Count} 条用量记录（累计 {TokenUsageFormatter.Format(total)}）"));
    }

    /// <summary>
    /// 从会话行里回放 <c>role=usage</c> 记录（纯函数，供 E2E）。返回**按写入顺序**的
    /// (模型, 用量) 列表——用量记录是每轮**增量**，必须逐条累加，不能像 todo 那样只取最后一条。
    ///
    /// 容错口径与 <see cref="UsageStats.ScanSession"/> 一致：坏行 / 非对象 / 非 usage 行跳过；
    /// 模型名空白归入 <c>unknown</c>；缺 <c>requests</c> 的旧记录按 1 次请求算；
    /// 既无 token 也无请求次数的空记录忽略；负数按 0 处理（统计不该因脏数据倒扣）。
    /// </summary>
    internal static List<(string Model, TokenUsage Usage)> ParseUsageRecords(
        IReadOnlyList<string>? lines)
    {
        var records = new List<(string Model, TokenUsage Usage)>();
        if (lines is null) return records;

        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;
                if (!root.TryGetProperty("role", out var role) || role.GetString() != "usage") continue;

                var model = root.TryGetProperty("model", out var mv) ? (mv.GetString() ?? "").Trim() : "";
                if (model.Length == 0) model = "unknown";

                var prompt = ReadUsageInt(root, "prompt");
                var completion = ReadUsageInt(root, "completion");
                var cached = ReadUsageInt(root, "cached");
                var reasoning = ReadUsageInt(root, "reasoning");
                var requests = ReadUsageInt(root, "requests");

                if (requests == 0 && prompt + completion == 0) continue;
                if (requests == 0) requests = 1;

                records.Add((model, new TokenUsage(prompt, completion, cached, reasoning, requests)));
            }
            catch
            {
                // 单行损坏时跳过，不影响其它记录
            }
        }
        return records;
    }

    /// <summary>读一个非负整数用量字段；缺失 / 非数字 / 负数按 0。</summary>
    private static int ReadUsageInt(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el)) return 0;
        var value = el.ValueKind switch
        {
            JsonValueKind.Number when el.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(el.GetString(), out var s) => s,
            _ => 0,
        };
        return Math.Max(0, value);
    }

    /// <summary>
    /// 把会话原始行组装成续聊历史（纯函数，供 E2ETest 直接验证）。
    /// 系统提示**必须**是第 0 条：多处刷新（技能/工具/知识库清单、/output-style、/memory…）
    /// 都按「替换第 0 条」重建它。若漏加，第一条历史消息会被当成系统提示覆盖掉——
    /// 续聊时表现为「模型不记得开头说过的话」（实测踩过）。
    /// </summary>
    internal static List<ChatMessageContent> BuildResumedHistory(
        IReadOnlyList<string> lines, ChatMessageContent systemPrompt)
    {
        var history = new List<ChatMessageContent> { systemPrompt };
        history.AddRange(RebuildChatHistory(lines));
        return history;
    }

    /// <summary>
    /// 在终端展示本次续聊载入的既有会话记录（供 --resume / /resume 复盘上下文）。
    /// 只读文本消息与工具调用事件，工具结果不逐行展开；且只回放最近
    /// <see cref="ResumedPrintLimit"/> 条——长会话逐条打印会把输入栏顶出屏幕。
    /// </summary>
    public void PrintResumedHistory()
    {
        // 复用 ResumeSession 已读入的行，不再整篇重读；复盘只做一次，用完即释放。
        var lines = _resumedLines ?? _sessions.LoadRawLines();
        _resumedLines = null;
        if (lines.Count == 0)
        {
            Console.WriteLine(CommandOutput.Hint("（该会话暂无历史记录）"));
            return;
        }

        // 交互终端里复盘也做 Markdown 渲染（表格/颜色），管道/关闭渲染时保持纯文本。
        var renderMarkdown = _settings.RenderMarkdown && !Console.IsOutputRedirected;
        var maxWidth = renderMarkdown ? Math.Max(20, TerminalUi.SafeWindowWidth() - 1) : 0;
        // 上次进程没把最后一轮收尾（崩溃 / 强杀 / 中断）：历史停在半路，用户需要知道停在哪、
        // 当时上下文多满——否则只会看到一段没收尾的记录，猜不透上一轮到底做完没有。
        if (SessionTimeline.DetectUnfinishedTurn(lines) is { } unfinished)
            Console.WriteLine(CommandOutput.Warning(SessionTimeline.FormatUnfinishedTurn(unfinished)));
        var entries = FormatResumedEntries(lines, ResumedPrintLimit, out var skipped, renderMarkdown, maxWidth);
        Console.WriteLine(CommandOutput.Section($"续聊会话 {SessionId} 的历史记录"));
        if (skipped > 0)
            Console.WriteLine(CommandOutput.Hint($"（较早的 {skipped} 条记录已省略；/search 可检索，/sessions 可看概要）"));
        foreach (var entry in entries) Console.WriteLine(entry);
        Console.WriteLine(CommandOutput.Detail($"- 已载入 {_history.Count - 1} 条消息上下文，可直接继续对话。"));
        Console.WriteLine(CommandOutput.Hint("（长内容已截断显示，工具结果不展示；/sessions 可看完整概要）"));
    }

    /// <summary>
    /// 把会话原始行格式化成终端复盘条目（纯函数，供 E2ETest 直接验证）。
    /// 只保留最后 <paramref name="limit"/> 条（至少 1 条），<paramref name="skipped"/> 返回省略的条数。
    /// </summary>
    internal static List<string> FormatResumedEntries(
        IReadOnlyList<string> lines, int limit, out int skipped,
        bool renderMarkdown = false, int maxWidth = 0)
    {
        var entries = new List<string>();
        // 复盘历史也走 Markdown 渲染（表格/标题/代码块）并给角色前缀上色；
        // 默认 renderMarkdown=false 保持纯文本逐字不变（E2E 与管道输出依赖）。
        string Style(string text, string code) => renderMarkdown ? $"\x1b[{code}m{text}\x1b[0m" : text;
        // 多行条目（正文/摘要里带换行）的续行也要缩进到同一条左边界，否则第二行从第 0 列起排、
        // 把前面的角色前缀顶成孤立的一行。缩进量 = 条目前缀宽度（2 列），与对话流状态槽一致。
        static string Indent(string text)
            => text.Contains('\n') ? text.Replace("\n", "\n  ") : text;
        foreach (var line in lines)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var role = root.TryGetProperty("role", out var r) ? r.GetString() : "";

                switch (role)
                {
                    case "meta":
                    {
                        var summary = root.TryGetProperty("summary", out var sv) ? sv.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(summary))
                            entries.Add($"  {Style("[摘要]", "90")} {Indent(Truncate(summary, 200))}");
                        break;
                    }
                    case "user":
                    {
                        var c = root.TryGetProperty("content", out var cc) ? cc.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(c))
                            // 用户输入：亮青 + 加粗（1;96），续聊复盘里也一眼能认出「谁说的」
                            entries.Add($"  {Style("你>", "1;96")} {Indent(Truncate(c, 200))}");
                        break;
                    }
                    case "notification":
                    {
                        var c = root.TryGetProperty("content", out var cc) ? cc.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(c))
                            entries.Add($"  {Style("[后台通知]", "33")} {Indent(Truncate(c, 200))}");
                        break;
                    }
                    case "assistant":
                    {
                        var c = root.TryGetProperty("content", out var cc) ? cc.GetString() : "";
                        // partial = 工具调用前的过程说明，用不同前缀区分，避免看着像"跑题的回答"
                        var partial = root.TryGetProperty("partial", out var pt) && pt.ValueKind == JsonValueKind.True;
                        if (!string.IsNullOrWhiteSpace(c))
                        {
                            if (partial)
                                entries.Add($"  {Style("助手·", "90")} {Indent(Truncate(c, 200))}");
                            else if (renderMarkdown)
                                // 复盘已有「  助手> 」前缀，不能用 gutter（会再缩两列）；
                                // 改为把渲染结果的续行缩进 2 列，与「  」前缀同一条左边界。
                                entries.Add($"  {Style("助手>", "32")} {Indent(MarkdownRenderer.Render(Truncate(c, 4000), ansi: true, maxWidth).TrimEnd('\n', '\r'))}");
                            else
                                entries.Add($"  助手> {Indent(Truncate(c, 200))}");
                        }
                        break;
                    }
                    case "tool_call":
                    {
                        var plugin = root.TryGetProperty("plugin", out var pv) ? pv.GetString() : "";
                        var fn = root.TryGetProperty("function", out var fv) ? fv.GetString() : "";
                        var args = root.TryGetProperty("arguments", out var av)
                            ? SummarizeToolArguments(av)
                            : "";
                        // 用 `[调用]` 标签而不是 `⚙`：齿轮是 East-Asian Ambiguous 字符，
                        // 中文终端按双列渲染会把这行正文右移一列；标签形式也与同块的
                        // `[摘要]`/`[后台通知]`/`[任务清单]` 一致，统一落在 `  ` 明细槽里。
                        var call = string.IsNullOrEmpty(args)
                            ? $"  [调用] {plugin}.{fn}"
                            : $"  [调用] {plugin}.{fn}({Truncate(args, 120)})";
                        entries.Add(Style(call, "90"));
                        break;
                    }
                    case "decision":
                    {
                        // 用户拍板的答案：复盘里要能看出「当初定的是什么」，
                        // 否则续聊后用户只看到一堆工具调用，不知道结论从哪来。
                        var q = root.TryGetProperty("question", out var qv) ? qv.GetString() : "";
                        var a = root.TryGetProperty("answer", out var av) ? av.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(q) && !string.IsNullOrWhiteSpace(a))
                            entries.Add($"  {Style("[决策]", "36")} {Indent(Truncate($"{q} → {a}", 200))}");
                        break;
                    }
                    case "todo":
                    {
                        var count = 0;
                        var done = 0;
                        string? current = null;
                        if (root.TryGetProperty("items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in arr.EnumerateArray())
                            {
                                if (el.ValueKind != JsonValueKind.Object) continue;
                                count++;
                                var status = el.TryGetProperty("status", out var st) ? st.GetString() : "";
                                if (status == "completed") done++;
                                else if (status == "in_progress" && current is null
                                         && el.TryGetProperty("content", out var cc))
                                    current = cc.GetString();
                            }
                        }
                        var todo = count == 0
                            ? "  [任务清单] 已清空"
                            : $"  [任务清单] {count} 项（已完成 {done}）"
                              + (current is null ? "" : $"，进行中：{Truncate(current, 60)}");
                        entries.Add(Style(todo, "90"));
                        break;
                    }
                }
            }
            catch
            {
                // 单行损坏时跳过
            }
        }

        var keep = Math.Max(1, limit);
        skipped = Math.Max(0, entries.Count - keep);
        return skipped == 0 ? entries : entries.GetRange(skipped, entries.Count - skipped);
    }

    // ------------------------------------------------------------------
    // ToolRegistry 组装（模型可配置 + 内置工具插件 + MCP 服务器）
    // ------------------------------------------------------------------
    private static async Task<(ToolRegistry Tools, ChatClient Chat, TodoPlugin Todos, SkillRegistryPlugin Skills, PresentPlugin Present)> BuildToolsAsync(
        AgentSettings st, string skillsRoot, string toolsRoot, string toolsRegistryRoot, string mcpRegistryRoot,
        string knowledgeRoot, string projectRoot,
        string tempRoot, FileChangeJournal journal, FileApprovalPolicy approval, FileSystemPlugin filePlugin,
        GitPlugin gitPlugin, IReadOnlyList<PluginManifest> plugins, GoalStore goals, GoalDriver goalDriver,
        DecisionLog decisions, IntentionPlugin intentions, TurnStopSignal stopSignal,
        SettingsLayers.SettingSources? settingSources = null)
    {
        // 启用插件的组件路径（技能根 / 命令目录 / 子代理目录 / 钩子 / MCP）合并进内置清单
        var activePlugins = (plugins ?? []).Where(p => p.Enabled).ToList();
        var pluginSkillRoots = activePlugins.SelectMany(p => p.SkillPaths).ToList();
        var pluginMcpEntries = activePlugins.SelectMany(p => p.McpEntries).ToList();
        var tools = new ToolRegistry();

        // OpenAI 兼容端点接入（你的网关，带限流重试）。
        // TimeoutSeconds ≤ 0 时沿用 HttpClient 的默认 100 秒。
        var timeout = st.TimeoutSeconds > 0 ? TimeSpan.FromSeconds(st.TimeoutSeconds) : TimeSpan.FromSeconds(100);
        // 每次请求单独带模型名：/model 切换只改 CurrentModel，不用按模型另建客户端。
        var chat = new ChatClient(HttpClients.CreateWithRetry(timeout), new Uri(st.BaseUrl), st.ApiKey, st.Model);

        // 技能插件：把 skills/、项目 .claude/skills 与插件技能根下的技能注册为 ToolFunction
        // 实例回传给 AgentService：/plugin reload 时热更新插件技能根，不用重建 ToolRegistry
        var skillPlugin = new SkillRegistryPlugin(skillsRoot, projectRoot, pluginSkillRoots);
        skillPlugin.SetProjectExtraRoots(ProjectSkillRoots(projectRoot));
        skillPlugin.SetProjectWritableRoot(ProjectWritableSkillRoot(projectRoot));
        if (settingSources is { } src && (src & SettingsLayers.SettingSources.User) != 0)
        {
            var userSkillsRoot = SettingsLayers.ResolveUserSkillsDir();
            if (!string.IsNullOrWhiteSpace(userSkillsRoot))
                skillPlugin.SetUserExtraRoots([userSkillsRoot]);
        }
        skillPlugin.Chat = chat;
        AddPlugin(tools, skillPlugin);

        // 外部工具插件：把 Tool/ 下登记的工具暴露为 ToolFunction（list_tools/read_tool/run_tool/stop_tool/unregister_tool）
        // 可执行文件在 Tool/（资产），登记清单与使用经验在状态目录（用户数据）
        AddPlugin(tools, new ToolRegistryPlugin(toolsRoot, tempRoot, st.MaxCommandOutputChars, toolsRegistryRoot));

        // 知识库插件：Knowledge/ 分类沉淀（list_knowledge/read_knowledge/note_knowledge）
        AddPlugin(tools, new KnowledgePlugin(knowledgeRoot));

        // 文件读写插件（默认限定在项目根目录内；/add-dir 可扩展为多目录并集）
        // 带文件改动日志：每次写/改/追加/删除都留一份「改动前」快照，供 /undo 撤销
        AddPlugin(tools, filePlugin);

        // 图片查看（工具侧多模态）：工具结果通道是纯文本，图片由 AgentService 在批结束后
        // 追加为一条多模态消息（见 DeliverPendingImages）。复用 filePlugin 的访问边界——
        // 不传它的话 view_image 就成了绕过目录边界读任意路径的后门。
        AddPlugin(tools, new ImagePlugin(filePlugin, tempRoot));

        // 本地命令执行插件（工作目录为项目根目录，保证 git/dir/构建等命令在项目上下文执行；
        // 临时脚本/中间产物由系统提示引导写入临时目录 TempRoot，退出自动清空）
        AddPlugin(tools, new CommandPlugin(
            projectRoot, tempRoot, st.MaxCommandOutputChars, CommandGuard.ParseMode(st.CommandGuard)));

        // 构建与测试插件（run_build / run_tests / run_lint；自动探测项目类型，完整日志落盘临时目录）
        AddPlugin(tools, new BuildPlugin(projectRoot, tempRoot));

        // Git 只读查询插件（status/diff/log/show；刻意不提供提交/切换等写操作，
        // 提交只能由用户在 /commit 命令里确认后触发）
        AddPlugin(tools, gitPlugin);

        // 远程访问插件（HTTP 请求 + 网页正文抓取 + 联网搜索；域名策略/超时/缓存来自配置）
        // WebSearchEndpoint 未配置时不暴露 web_search（见 CreateWebPluginTools）。
        tools.Plugins.Add(CreateWebPluginTools(st));

        // 意图澄清插件：模型对意图不确定/高代价操作前可调用 clarify 向用户确认（复用统一选择器）。
        // 决策簿共用同一实例：用户拍板的答案由程序记录，压缩后仍会重新注入（见 DecisionLog）。
        AddPlugin(tools, new ClarifyPlugin(decisions, stopSignal));

        // 意图展示插件：动手前调用 show_intent 把理解/复用/计划打印到终端（静默展示，不等待确认）
        // 与决策簿共用：clarify 已拍板执行者时不再弹执行者确认框。
        AddPlugin(tools, intentions);

        // 交付声明插件：任务完成、生成了文件后调用 present 声明交付物
        // （校验路径真实存在 → 打印清单到终端 → 落 deliverables/presented 事件）
        // 传入 tempRoot：临时目录里的文件活不过下次启动/退出，不能让它们进交付清单
        // （省略 files 的自动清单早已被 ChangeSet.IsIgnoredPath 滤掉，这里补上显式清单的口径）。
        var presentPlugin = new PresentPlugin(projectRoot, tempRoot);
        AddPlugin(tools, presentPlugin);

        // 任务清单插件：多步骤任务先列计划，执行中更新状态并渲染到终端（todo_write / todo_read）
        // 实例要回传给 AgentService —— /todos 命令直接读同一份进程内清单（不经模型）
        var todoPlugin = new TodoPlugin();
        AddPlugin(tools, todoPlugin);

        // 跨轮目标工具：get_goal / create_goal / update_goal。
        // 与主循环、/goal 命令共用同一 GoalStore/GoalDriver；inAutonomousRound 限制自主轮只能 complete/block。
        AddPlugin(tools, new GoalPlugin(goals, st.GoalAutoContinue, () => goalDriver.InRound));

        // MCP 的 resources / prompts（工具之外的两类能力，需显式查询）
        AddPlugin(tools, new McpResourcesPlugin());

        // MCP 服务器：appsettings 静态配置 + mcp.json 持久化合并后一起注册
        // （McpRegistryPlugin 本体在 CreateAsync 中注册——它需要主 Agent 的 ReloadMcpAsync 回调）
        // --mcp-config 在这些之上按名字覆盖；--strict-mcp-config 则只用它指定的服务器。
        // --mcp-config 与插件自带的 MCP 配置合并为同一批条目（后者按名字覆盖前者）
        var mcpConfigEntries = (st.McpConfigFiles ?? []).Concat(pluginMcpEntries).ToList();
        var mcpServers = McpConfigFile.Resolve(
            st.McpServers, McpRegistryPlugin.LoadPersistedServers(mcpRegistryRoot),
            mcpConfigEntries, st.StrictMcpConfig, projectRoot, out var mcpConfigErrors);
        foreach (var mcpError in mcpConfigErrors)
            Console.WriteLine(CommandOutput.Warning($"[MCP] {mcpError}"));
        McpRegistryPlugin.SetActiveServers(mcpServers);
        if (mcpServers.Count > 0)
            await McpPlugin.RegisterMcpServersAsync(tools, mcpServers);

        return (tools, chat, todoPlugin, skillPlugin, presentPlugin);
    }

    /// <summary>
    /// 解析“自己脚本的目录”：即 SKAgent 项目所在目录（含 *.csproj 的那一层）。
    /// 注意：AppContext.BaseDirectory 是 bin 输出目录（bin/Release/net9.0/），
    /// 而脚本资产（Skills/、SKILL.md、生成技能）以项目目录为家，因此向上找 csproj。
    /// </summary>
    private static string ResolveScriptRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (dir.GetFiles("*.csproj").Length > 0)
                return dir.FullName;
            dir = dir.Parent;
        }
        return AppContext.BaseDirectory;
    }

    /// <summary>
    /// 解析一类资产目录（Skills / Tool / Commands / Agents / OutputStyles），按优先级：
    /// ① <c>&lt;运行目录&gt;/.skagent/&lt;名字&gt;</c>——新布局随构建/发布拷贝到输出，**跑的就是编出来的那份**；
    /// ② <c>&lt;脚本目录&gt;/.skagent/&lt;名字&gt;</c>——新布局的源码树副本（csproj 从这儿拷到 ①）；
    /// ③ <c>&lt;运行目录&gt;/&lt;名字&gt;</c>——旧布局（五个同级文件夹，老安装与老发布照常可用）；
    /// ④ <c>&lt;脚本目录&gt;/&lt;名字&gt;</c>——旧布局的源码树副本。
    /// ①② 先于 ③④ 是因为统一目录一旦存在就应该整体生效，不能一半新一半旧。
    /// 只返回**已存在**的目录；四者都不存在时返回 ③（调用方按需创建，如 <c>/agents new</c>）。
    /// 纯路径判定，不建目录、不抛异常。
    /// </summary>
    internal static string ResolveAssetDir(string runtimeDir, string scriptRoot, string configuredName)
    {
        var inRuntimeConsolidated = Path.Combine(runtimeDir, AssetDirName, configuredName);
        if (Directory.Exists(inRuntimeConsolidated)) return inRuntimeConsolidated;

        var inScriptConsolidated = Path.Combine(scriptRoot, AssetDirName, configuredName);
        if (Directory.Exists(inScriptConsolidated)) return inScriptConsolidated;

        var inRuntime = Path.Combine(runtimeDir, configuredName);
        if (Directory.Exists(inRuntime)) return inRuntime;

        var inScript = Path.Combine(scriptRoot, configuredName);
        if (Directory.Exists(inScript)) return inScript;

        return inRuntime;
    }

    /// <summary>
    /// 启动期解析当前工作根（与 <see cref="CreateAsync"/> 内部**同一套**规则）。
    /// 供「必须在建 Agent 之前就知道工作目录」的入口使用，目前是交互模式的单实例锁
    /// （<see cref="SingleInstance"/>）：按工作目录隔离，不同项目共用一份安装时互不影响。
    /// 两个入口必须走同一个函数——算法一旦分叉，就会出现「同一个项目能开两个窗口」。
    /// </summary>
    internal static string ResolveStartupWorkingRoot()
        => ResolveWorkingRoot(ResolveScriptRoot(), Directory.GetCurrentDirectory());

    /// <summary>
    /// 解析“当前要操作的目录”（文件/命令工具的访问边界）—— 对标 Claude Code：**从哪个目录启动就操作哪个目录**。
    /// 1. 进程当前目录作准，因此一份安装可以被任意项目复用（<c>cd 项目 &amp;&amp; SKAgent.exe</c>）；
    /// 2. 但 cwd 落在程序自己的脚本树内时视为“没指定”——<c>cd SKAgent &amp;&amp; dotnet run</c> 仍按
    ///    项目根工作，不会把 SKAgent 自身当成要开发的项目；
    /// 3. 没有可用 cwd 时向上找**项目根**：`*.slnx` / `*.sln`、`CLAUDE.md` / `AGENTS.md`、
    ///    `.claude/`、`.skagent/` 任一命中即停（见 <see cref="FindProjectMarker"/>），都不命中才退回脚本目录。
    ///    这样把本程序装进项目里的任意子目录（如 <c>&lt;项目&gt;/.skagent/bin</c>）启动，也能正确认到项目根，
    ///    而不是把自己那一层当成工作目录；向上探测**止步于用户主目录**（主目录的 <c>~/.claude</c>
    ///    是用户级配置，不当项目根，否则等于把整个家目录变成访问边界）。
    /// 不读取任何配置项：工作目录只由“从哪儿启动”决定，配置改了也不会影响它。
    /// </summary>
    internal static string ResolveWorkingRoot(string scriptRoot, string? currentDirectory)
        => ResolveWorkingRootDetailed(scriptRoot, currentDirectory).Path;

    /// <summary>
    /// <see cref="ResolveWorkingRoot"/> 的详细版：额外带回命中的项目标记（cwd 直接命中时为 null），
    /// 供启动日志说明“为什么工作根是这里”。算法只有这一份，简单版是它的薄封装。
    /// </summary>
    internal static (string Path, string? Marker) ResolveWorkingRootDetailed(
        string scriptRoot, string? currentDirectory)
    {
        if (!string.IsNullOrWhiteSpace(currentDirectory))
        {
            try
            {
                var cwd = Path.GetFullPath(currentDirectory);
                if (!IsSameOrInside(cwd, scriptRoot))
                    return (cwd, null);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                          or PathTooLongException or IOException
                                          or UnauthorizedAccessException)
            {
                // cwd 不可解析（目录已删除/无权限）：退回下面的探测，不让启动失败
            }
        }

        // 自动：从脚本目录往上找最近的**项目根**。
        // 但**绝不越过用户主目录**：主目录通常有 ~/.claude（Claude Code 的用户级配置），
        // 若把它当成项目根，装在临时目录或主目录下任意子目录的程序都会把整个家目录变成访问边界。
        var home = UserHomeDirectory();
        var dir = new DirectoryInfo(scriptRoot);
        while (dir is not null)
        {
            if (home is not null && IsSameOrInside(home, dir.FullName)) break;
            // 脚本目录自身的 .skagent/ 是**本程序自己的资产目录**（Skills/Tool/Agents…），
            // 不是“用户项目根”的标记——否则 SKAgent 源码树会被当成要开发的项目，
            // cwd 落在脚本树里时工作根就停在自己那一层，文件工具连仓库都出不去。
            // 只忽略**脚本目录这一层**：更上层（如包住它的解决方案）的 .skagent/ 仍算项目标记。
            var isScriptRoot = string.Equals(
                Path.TrimEndingDirectorySeparator(dir.FullName),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(scriptRoot)),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            if (FindProjectMarker(dir.FullName, ignoreOwnAssetDir: isScriptRoot) is { } marker)
                return (dir.FullName, marker);
            dir = dir.Parent;
        }

        // 兜底：脚本目录自身
        return (scriptRoot, null);
    }

    /// <summary>用户主目录（探测失败返回 null）；供项目根探测止步于主目录使用。</summary>
    private static string? UserHomeDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetEnvironmentVariable("USERPROFILE")
                   ?? Environment.GetEnvironmentVariable("HOME");
        return string.IsNullOrWhiteSpace(home) ? null : home;
    }

    /// <summary>
    /// 判定某目录是不是项目根，是则返回命中的标记名（否则 null）。
    /// 标记集合对齐 Claude Code 的项目识别习惯：
    /// <c>*.slnx</c> / <c>*.sln</c>（.NET 解决方案）、<c>CLAUDE.md</c> / <c>AGENTS.md</c>（项目约定）、
    /// <c>.claude/</c>（Claude Code 项目配置，本程序兼容读取）、<c>.skagent/</c>（本程序自己的项目配置与资产目录）。
    /// 刻意**不认** <c>.git</c>：git 仓库根常常远在项目之上（如整个 wwwroot 是一个仓库），
    /// 拿它当边界会把访问范围放大到与用户意图无关的目录。
    /// 纯 IO 探测，任何异常都返回 null，不抛。
    /// </summary>
    /// <param name="dir">要判定的目录。</param>
    /// <param name="ignoreOwnAssetDir">
    /// 忽略 <c>.skagent/</c> 标记。只用于**脚本目录自身**这一层：那里的 <c>.skagent/</c> 是本程序
    /// 收纳资产的目录（见 <see cref="ResolveAssetDir"/>），不代表“用户项目根”。
    /// </param>
    internal static string? FindProjectMarker(string dir, bool ignoreOwnAssetDir = false)
    {
        try
        {
            if (!Directory.Exists(dir)) return null;
            if (Directory.GetFiles(dir, "*.slnx").Length > 0) return "*.slnx";
            if (Directory.GetFiles(dir, "*.sln").Length > 0) return "*.sln";
            if (File.Exists(Path.Combine(dir, "CLAUDE.md"))) return "CLAUDE.md";
            if (File.Exists(Path.Combine(dir, "AGENTS.md"))) return "AGENTS.md";
            if (Directory.Exists(Path.Combine(dir, ".claude"))) return ".claude/";
            if (!ignoreOwnAssetDir && Directory.Exists(Path.Combine(dir, ".skagent"))) return ".skagent/";
            return null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                      or PathTooLongException or IOException
                                      or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// <paramref name="path"/> 是否等于 <paramref name="basePath"/> 或位于其下（纯字符串比较，不访问磁盘）。
    /// Windows 下大小写不敏感、其它平台敏感；末尾分隔符不影响判定；无法解析的路径返回 false。
    /// </summary>
    internal static bool IsSameOrInside(string path, string basePath)
    {
        try
        {
            var cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            var p = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var b = Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath));
            return string.Equals(p, b, cmp)
                || p.StartsWith(b + Path.DirectorySeparatorChar, cmp);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException
                                      or PathTooLongException or IOException
                                      or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // ------------------------------------------------------------------
    // 技能/工具清单刷新（供系统提示注入，异步）
    // ------------------------------------------------------------------
    public async Task RefreshToolsDescriptionAsync()
    {
        if (!_tools.Plugins.TryGetPlugin("ToolRegistryPlugin", out var plugin))
        {
            ToolsDescription = "（工具插件未加载）";
            return;
        }

        if (plugin.TryGetFunction("list_tools", out var listFn))
        {
            var result = await listFn.InvokeAsync() as string;
            var text = result ?? "（暂无工具）";
            ToolsDescription = $"工具清单：{text}";
        }
        else
        {
            ToolsDescription = "（工具插件缺少 list_tools 函数）";
        }

        if (_history.Count > 0)
            _history[0] = BuildSystemMessage();
    }

    /// <summary>
    /// 刷新跨项目索引文本（供系统提示注入）。**只在启动/续聊时算一次**：
    /// 它映的是「本机别的项目做过什么」，会话期间基本不变，每轮重算只会无谓地搅动提示前缀缓存。
    /// </summary>
    public void RefreshProjectIndexDescription()
    {
        try
        {
            var others = ProjectIndex.ReadOthers(ProjectIndexDir, StateRoot.ProjectKey(WorkingRoot));
            ProjectIndexDescription = ProjectIndex.FormatOverview(others, ProjectIndexDir);
        }
        catch (Exception ex)
        {
            ProjectIndexDescription = "";
            DebugLog.Write(DebugLog.Category.Session, $"[索引] 读取跨项目索引失败：{ex.Message}");
        }
    }

    /// <summary>
    /// 把本项目的坐标卡写进跨项目索引。**由程序在会话收尾时顺手完成**，不额外占用一次模型动作：
    /// 知识分类来自知识库目录、涉及目录来自 <c>/add-dir</c>、产出指纹来自文件改动日记
    /// （<see cref="FileChangeEntry.AfterHash"/> 在改动时已经算过，这里不重复读盘）。
    ///
    /// 只写坐标不写正文；任何失败只记诊断日志——索引是缓存，写不进去不该影响会话收尾。
    /// <c>--no-session-persistence</c> 时整段跳过（用户明确要求这次不留痕）。
    /// </summary>
    public void RecordProjectIndex()
    {
        if (!SessionPersistEnabled) return;
        try
        {
            var key = StateRoot.ProjectKey(WorkingRoot);
            var update = new ProjectIndex.ProjectRecord
            {
                Key = key,
                Path = WorkingRoot,
                // 只记真正的标题：SessionTitle 在没有用户消息时回退成会话 ID，
                // 「20261118-093012」对别的项目没有任何信息量，留着反而挤掉上一次的标题。
                Title = _sessions.Title ?? "",
                LastActive = DateTime.Now,
                KnowledgeTopics = ProjectIndex.CollectKnowledgeTopics(KnowledgeRoot),
                Directories = FilePlugin.ExtraRoots.ToList(),
                // 两批来源：文件改动日记（只覆盖经由文件工具的写入）+ 工作目录顶层的新文件。
                // 后者是脚本直接产出的成品（python-docx 写 .docx、构建脚本写 exe/pdf），
                // 改动日记里一条都没有——而那正是别的项目最想复用的东西（实测会话 20261126-214748）。
                Artifacts = ProjectIndex.UnionArtifacts(
                    ProjectIndex.CollectArtifacts(
                        FileChanges.ListEntries(FileChangeJournal.MaxEntries),
                        workingRoot: WorkingRoot, tempDir: _settings.TempDir),
                    ProjectIndex.CollectFreshFiles(
                        WorkingRoot, _sessionStartedAt, tempDir: _settings.TempDir)),
            };
            var existing = ProjectIndex.Load(ProjectIndex.FilePath(ProjectIndexDir, key));
            // 旧版本会把临时脚本目录里的脚手架也登记进去（实测一个项目 45 条产出里 44 条是
            // `.agent-tmp\*.py`）。合并不是只并新值——旧值里同样要剔掉临时目录，
            // 否则脏数据会一直粘在索引里，并且挤掉真正的交付物（FormatOverview 每项目只显示 3 条）。
            ProjectIndex.PurgeTempScopedArtifacts(existing, WorkingRoot, _settings.TempDir);
            ProjectIndex.Save(ProjectIndexDir, ProjectIndex.Merge(existing, update));
        }
        catch (Exception ex)
        {
            DebugLog.Write(DebugLog.Category.Session, $"[索引] 写入跨项目索引失败：{ex.Message}");
        }
    }

    /// <summary>刷新知识库分类清单（供系统提示注入，异步）。</summary>
    public async Task RefreshKnowledgeDescriptionAsync()
    {
        if (!_tools.Plugins.TryGetPlugin("KnowledgePlugin", out var plugin))
        {
            KnowledgeDescription = "（知识库插件未加载）";
            return;
        }

        if (plugin.TryGetFunction("list_knowledge", out var listFn))
        {
            var result = await listFn.InvokeAsync() as string;
            var text = result ?? "";
            // 列表 JSON 里带每类首条摘要，渲染成「分类（N 条）：摘要」——
            // 只给分类名时模型判断不了该不该读，等于没给。
            KnowledgeDescription = KnowledgePlugin.FormatKnowledgeOverview(text);
        }
        else
        {
            KnowledgeDescription = "（知识库插件缺少 list_knowledge 函数）";
        }

        if (_history.Count > 0)
            _history[0] = BuildSystemMessage();
    }

    // ------------------------------------------------------------------
    // MCP 服务器动态连接（McpRegistryPlugin 增删后调用）
    // ------------------------------------------------------------------

    /// <summary>
    /// 重新同步 ToolRegistry 中已注册的 MCP 插件：以「appsettings 静态 + mcp.json（状态目录）持久化」的合并结果为准，
    /// 对新增服务器做增量连接，对已移除/同名覆盖的服务器先断开再连接。
    /// </summary>
    private async Task ReloadMcpAsync(CancellationToken ct = default)
    {
        // 插件自带的 MCP 配置与 --mcp-config 同属「外部配置条目」，后者按名字覆盖前者
        var mcpConfigEntries = (_settings.McpConfigFiles ?? [])
            .Concat(ActivePlugins.SelectMany(p => p.McpEntries)).ToList();
        var merged = McpConfigFile.Resolve(
            _settings.McpServers,
            McpRegistryPlugin.LoadPersistedServers(McpRegistryRoot),
            mcpConfigEntries, _settings.StrictMcpConfig, WorkingRoot, out var configErrors);
        foreach (var configError in configErrors)
            Console.WriteLine(CommandOutput.Warning($"[MCP] {configError}"));

        // 先移除已不再存在的插件（或被覆盖的同名插件，下面会重新添加）
        var names = new HashSet<string>(merged.Select(s => s.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var pluginName in _mcpPluginNames.ToList())
        {
            if (!names.Contains(pluginName) && _tools.Plugins.TryGetPlugin(pluginName, out var p))
            {
                _tools.Plugins.Remove(p);
                _mcpPluginNames.Remove(pluginName);
            }
            if (!names.Contains(pluginName))
                await McpPlugin.DisconnectAsync(pluginName);   // 同时释放 MCP 客户端连接
        }

        // 增量连接：同名先移除再添加（McpPlugin.RegisterMcpServerAsync 内部处理去重）
        foreach (var cfg in merged)
        {
            try
            {
                if (await McpPlugin.RegisterMcpServerAsync(_tools, cfg))
                    _mcpPluginNames.Add(cfg.Name);
            }
            catch (Exception ex)
            {
                // 与启动注册、/mcp 增删共用同一个失败描述（见 McpPlugin.DescribeConnectFailure：
                // 子进程 stderr 在 SDK 里按 UTF-8 有损解码，直接打 ex.Message 会甩出 U+FFFD 乱码）
                Console.WriteLine(CommandOutput.Failure($"[MCP] {McpPlugin.DescribeConnectFailure(cfg, ex)}"));
            }
        }

        McpRegistryPlugin.SetActiveServers(merged);
        DebugLog.Write(DebugLog.Category.Mcp,
            $"重连完成 服务器={merged.Count}（{string.Join("、", merged.Select(s => s.Name))}）");
        Console.WriteLine(CommandOutput.Success($"[MCP] 已同步 {merged.Count} 台 MCP 服务器。"));
    }

    // ------------------------------------------------------------------
    // 外部工具：启动时扫描 + 交互登记（不进 ToolFunction，交互在宿主进程）
    // ------------------------------------------------------------------
    /// <summary>启动时扫描 Tool/ 下未登记的新工具目录并提示/交互登记。返回登记结果文本。</summary>
    public async Task<string> ScanNewToolsAsync()
    {
        var unreg = _toolPlugin.FindUnregisteredToolDirs();
        if (unreg.Count == 0)
            return "";

        var msg = await _toolPlugin.RegisterNewToolsAsync();
        await RefreshToolsDescriptionAsync();
        return msg;
    }

    /// <summary>交互登记 Tool/ 下新放入的工具（/register-tool）。</summary>
    private async Task RegisterNewToolsAsync()
    {
        Console.WriteLine(await _toolPlugin.RegisterNewToolsAsync());
        await RefreshToolsDescriptionAsync();
    }

    /// <summary>
    /// 用主对话模型把工具的「探测上下文」提炼为登记草稿 JSON。
    /// 供 ToolRegistryPlugin 首次登记使用；网关不可用/解析失败返回 null（调用方回退逐项 Q&amp;A）。
    /// 返回 JSON 形如 { "type": "executable|service", "description": "...", "capabilities": [...], "usage": "...", "endpoint": "http://..." }。
    /// </summary>
    private async Task<string?> ExtractToolRegistrationDraftAsync(string dirName, string probeContext, CancellationToken ct)
    {
        try
        {
            var prompt = new ChatHistory();
            prompt.AddSystemMessage(
                "你是工具登记助手。根据给定工具目录的探测上下文（文件名/文档片段/--help 输出），" +
                "提炼该工具的登记信息草稿。要求：\n" +
                "- 只能基于探测上下文推断，不得编造探测中不存在的字段；\n" +
                "- type：该工具是可前台执行一次出结果的 CLI 则 executable；常驻后台进程提供服务则 service；无法判断默认 executable；\n" +
                "- description：一句话用途（模型据此判断何时使用该工具）；\n" +
                "- capabilities：能力关键词数组（2~5 个，逗号/顿号分隔）；\n" +
                "- usage：一个典型使用示例（executable 型给命令，service 型给访问方式）；\n" +
                "- endpoint：service 型若有明显的 HTTP 基址（如端口）才填，否则省略；\n" +
                "只返回 JSON，不要解释、不要 markdown 代码块。");
            prompt.AddUserMessage($"工具目录: Tool/{dirName}\n\n【探测上下文】\n{probeContext}");

            // 纯文本提炼：不带主工具表（见 ChatRequestOptions.TextOnly）。
            var settings = ChatRequestOptions.TextOnly(maxTokens: 600, temperature: 0);
            var result = await _chat.CompleteAsync(prompt, settings, ct);
            var text = result.Content?.Trim();
            if (string.IsNullOrWhiteSpace(text)) return null;

            // 剥离包裹代码块（部分模型会在 JSON 外加 ```json ... ```）
            text = text.Trim();
            if (text.StartsWith("```"))
            {
                var firstNl = text.IndexOf('\n');
                if (firstNl >= 0) text = text[(firstNl + 1)..];
                var end = text.LastIndexOf("```", StringComparison.Ordinal);
                if (end >= 0) text = text[..end];
                text = text.Trim();
            }
            // 合法性校验：能解析为对象即返回，否则调用方走回退
            using (var doc = JsonDocument.Parse(text))
            {
                return doc.RootElement.ValueKind == JsonValueKind.Object ? text : null;
            }
        }
        catch
        {
            return null;
        }
    }

    public async Task RefreshSkillsDescriptionAsync()
    {
        // 清单按「此刻盘上的技能」重建，指纹跟着更新——下一轮的变更检测从这里接着比。
        _skillsSignature = SkillSignature();
        // 通过插件查找工具函数（Plugins 集合中按插件名查找）
        if (!_tools.Plugins.TryGetPlugin("SkillRegistryPlugin", out var plugin))
        {
            SkillsDescription = "（技能插件未加载）";
            return;
        }

        // 调用 list_skills 函数获取技能清单
        if (plugin.TryGetFunction("list_skills", out var listFn))
        {
            var result = await listFn.InvokeAsync() as string;
            var text = result ?? "（暂无技能）";
            SkillsDescription = $"技能清单：{text}";
        }
        else
        {
            SkillsDescription = "（技能插件缺少 list_skills 函数）";
        }

        if (_history.Count > 0)
            _history[0] = BuildSystemMessage();
    }

    /// <summary>
    /// 会改技能目录的工具（create_skill / edit_skill / delete_skill / generate_skill_from_project）。
    /// 调用成功后要立刻刷新技能清单（<see cref="RefreshSkillsDescriptionAsync"/>）：
    /// 模型刚改完的技能下一步就该在 list_skills 与系统提示里看得见。
    /// </summary>
    internal static bool IsSkillMutationTool(string? functionName)
        => ToolFailure.ToolName(functionName) is "create_skill" or "edit_skill" or "delete_skill" or "generate_skill_from_project";

    // ------------------------------------------------------------------
    // 系统提示构建
    // ------------------------------------------------------------------
    /// <summary>上一次构建的分节，用于分节级 diff（只记录变化，便于排查提示词为何变化）。</summary>
    private IReadOnlyList<SystemPromptSection>? _lastPromptSections;

    /// <summary>项目约定文件名（与 Claude Code 对齐）。</summary>
    private static readonly string[] ProjectConventionFileNames = ["CLAUDE.md", "AGENTS.md"];

    /// <summary>项目约定向上回溯的层数（从 WorkingRoot 起算）。</summary>
    private const int ProjectConventionsMaxAncestors = 2;

    /// <summary>
    /// 项目约定向下扫描的层数。真实项目常把通用约定放在根 CLAUDE.md、再指向各子系统的
    /// 详细规范（如 <c>Admin/CLAUDE.md</c>、<c>UI/CLAUDE.md</c>）；只向上回溯会把这些全部漏掉。
    /// </summary>
    private const int ProjectConventionsMaxDescendantDepth = 2;

    /// <summary>
    /// 项目内的 Claude Code 技能目录（<c>&lt;WorkingRoot&gt;/.claude/skills</c>）。
    /// 常见布局是 <c>&lt;分类&gt;/&lt;技能名&gt;.md</c> 的扁平文件，与项目技能、插件技能的
    /// <c>&lt;name&gt;/SKILL.md</c> 不同；<see cref="SkillRegistryPlugin"/> 两种布局都识别。
    ///
    /// **目录不存在时也照样登记这个坐标**，不能返回空数组。旧实现是
    /// <c>Directory.Exists(root) ? [root] : []</c>，只在启动与 <c>/plugin reload</c> 时采样一次——
    /// 实测会话 20261120-144004 从空目录起步，15:23 把 24 个技能文档复制进来，
    /// 之后 <c>list_skills</c> / <c>read_skill</c> 整个会话都看不见它们，系统提示里的技能清单
    /// 也停在启动那一刻，用户不得不连说三次「看项目的 .claude」。
    /// 技能根是**坐标**不是快照：登记路径、枚举时现查存在性（<see cref="SkillRegistryPlugin"/>
    /// 的列举/查找本身就带 <c>Directory.Exists</c> / <c>File.Exists</c> 检查），
    /// 项目中途长出技能目录也能立刻用上。
    /// </summary>
    private static string[] ProjectSkillRoots(string projectRoot)
    {
        if (string.IsNullOrWhiteSpace(projectRoot))
            return [];
        return [Path.Combine(projectRoot, SettingsLayers.CompatDirName, "skills")];
    }

    /// <summary>
    /// 当前项目**可写**的技能根（<c>&lt;WorkingRoot&gt;/.skagent/Skills</c>）：
    /// <c>create_skill</c> / <c>edit_skill</c> / <c>delete_skill</c> 落在这里，
    /// 让 Agent 能维护「当前项目」的技能而不是改写安装目录里的资产。
    /// 与只读的 <c>.claude/skills</c> 分开：Claude Code 的目录保持只读，不越权改它。
    /// </summary>
    internal static string ProjectWritableSkillRoot(string projectRoot)
        => string.IsNullOrWhiteSpace(projectRoot)
            ? ""
            : Path.Combine(projectRoot, SettingsLayers.ConfigDirName, "Skills");

    /// <summary>技能清单指纹要扫的根：项目只读技能根（<c>.claude/skills</c>）+ 项目可写技能根（<c>.skagent/Skills</c>）；不存在的调用方会跳过。</summary>
    internal static IEnumerable<string> ProjectSignatureRoots(string projectRoot)
    {
        foreach (var root in ProjectSkillRoots(projectRoot))
            yield return root;
        var writable = ProjectWritableSkillRoot(projectRoot);
        if (writable.Length > 0) yield return writable;
    }

    /// <summary>
    /// 上一次构建技能清单时项目技能目录的指纹（目录/文件数 + 最近修改时间）。
    /// 为空表示还没算过，首次对话时会补算一次。
    /// </summary>
    private string? _skillsSignature;

    /// <summary>
    /// 项目技能目录的指纹：用来判断「技能清单要不要重建」。
    ///
    /// 只扫一层元数据（不读文件内容）：项目 <c>.claude/skills</c> 常是
    /// <c>&lt;分类&gt;/&lt;技能名&gt;.md</c> 的扁平布局，一次 <c>EnumerateFiles</c> 的代价远低于
    /// 每轮重建系统提示、把整段前缀缓存打掉。目录不存在时返回空串（表示「现在一个技能也没有」）。
    /// 读盘失败按空处理——技能清单是辅助信息，不能因为它影响整轮对话。
    /// </summary>
    private string SkillSignature() => SkillSignatureOf(WorkingRoot);

    /// <summary>按项目根算技能清单指纹（纯 IO 读取元数据，供实例方法与 E2E 共用）。</summary>
    internal static string SkillSignatureOf(string projectRoot)
    {
        try
        {
            var sb = new StringBuilder();
            foreach (var root in ProjectSignatureRoots(projectRoot))
            {
                if (!Directory.Exists(root)) continue;
                var files = Directory.EnumerateFiles(root, "*.md", SearchOption.AllDirectories)
                    .OrderBy(f => f, StringComparer.Ordinal);
                var count = 0;
                long latestTicks = 0;
                foreach (var file in files)
                {
                    count++;
                    try
                    {
                        var ticks = File.GetLastWriteTimeUtc(file).Ticks;
                        if (ticks > latestTicks) latestTicks = ticks;
                    }
                    catch
                    {
                        // 单个文件读不到元数据不影响整体签名
                    }
                }
                sb.Append(root).Append('|').Append(count).Append('|').Append(latestTicks).Append(';');
            }
            return sb.ToString();
        }
        catch
        {
            return "";
        }
    }

    private string? _projectMemoryCache;
    private string _projectMemoryStamp = "";

    /// <summary>
    /// 命令生成的「交给模型的提示」（如 <c>/pr-comments --fix</c>）。
    /// 命令本身不调用模型：<c>Program.cs</c> 在命令返回后取走它，走正常对话路径（带中断、图片、引用等）。
    /// </summary>
    private string? _pendingPrompt;

    /// <summary>取出并清空命令留给模型的提示；没有则返回 null。</summary>
    public string? TakePendingPrompt()
    {
        var prompt = _pendingPrompt;
        _pendingPrompt = null;
        return prompt;
    }

    /// <summary>本次已注入的项目约定来源（rel 路径，逗号分隔）。</summary>
    public string ProjectMemorySummary { get; private set; } = "";

    // ------------------------------------------------------------------
    // 自定义斜杠命令（Commands/*.md、.claude/commands/*.md）
    // ------------------------------------------------------------------

    /// <summary>
    /// 重新扫描自定义命令目录，并把命令名注册到输入栏的命令候选里。
    /// 每次启动与 `/commands` 时调用；目录不存在时命令列表为空，不影响内置命令。
    /// </summary>
    public void ReloadCustomCommands()
    {
        var dirs = new[] { CommandsRoot, Path.Combine(WorkingRoot, ".claude", "commands") }
            .Concat(ActivePlugins.SelectMany(p => p.CommandPaths));
        _customCommands = CustomCommandStore.Load(dirs);
        InputBuffer.SetDynamicCommands(_customCommands.Select(c =>
            new CommandSuggestion("/" + c.Name, "", string.IsNullOrWhiteSpace(c.Description) ? "自定义命令" : c.Description)));
    }

    /// <summary>
    /// 把 `/名字 参数…` 展开成完整提示词。不是自定义命令时返回 null（调用方按原输入处理）。
    /// 会在终端打印一行说明，让用户知道实际发给模型的是什么。
    /// </summary>
    public string? ExpandCustomCommand(string input)
    {
        if (string.IsNullOrWhiteSpace(input) || input[0] != '/') return null;

        // 允许运行中新增/修改命令文件：只在确实要以自定义命令执行时才重新扫描
        ReloadCustomCommands();
        var hit = CustomCommandStore.ExpandInvocation(_customCommands, input);
        if (hit is not { } m) return null;

        Console.WriteLine(CommandOutput.Hint($"[自定义命令] /{m.Command.Name} → 已展开为提示词（{m.Prompt.Length} 字符，来源 {Path.GetFileName(m.Command.SourcePath)}）"));
        return m.Prompt;
    }

    // ------------------------------------------------------------------
    // 命名子代理（Agents/*.md、.claude/agents/*.md）
    // ------------------------------------------------------------------

    /// <summary>
    /// 重新扫描子代理定义目录。目录不存在时列表为空（委派仍可用通用子代理）。
    /// 每次启动、`/agents` 与委派发生时调用，因此改文件无需重启。
    /// </summary>
    public IReadOnlyList<AgentDefinitionStore.AgentDefinition> ReloadAgentDefinitions()
    {
        var dirs = new[] { AgentsRoot, Path.Combine(WorkingRoot, ".claude", "agents") }
            .Concat(ActivePlugins.SelectMany(p => p.AgentPaths));
        _agentDefinitions = AgentDefinitionStore.Load(dirs);
        return _agentDefinitions;
    }

    /// <summary>按名字取子代理定义（大小写不敏感）；找不到返回 null。</summary>
    public AgentDefinitionStore.AgentDefinition? FindAgent(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var defs = ReloadAgentDefinitions();
        return defs.FirstOrDefault(d => string.Equals(d.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------
    // 输出风格（OutputStyles/*.md、.claude/output-styles/*.md）
    // ------------------------------------------------------------------

    /// <summary>输出风格目录（运行目录优先；再读项目的 .claude/output-styles）。</summary>
    private string[] OutputStyleDirectories()
        => [OutputStylesRoot, Path.Combine(WorkingRoot, ".claude", "output-styles")];

    /// <summary>
    /// 重新扫描输出风格目录（`/output-style` 每次调用前刷新，改文件无需重启）。
    /// 当前风格若仍有同名定义则换成新实例（正文可能已改），否则回退 default。
    /// </summary>
    public IReadOnlyList<OutputStyleStore.OutputStyle> ReloadOutputStyles()
    {
        _outputStyles = OutputStyleStore.Load(OutputStyleDirectories());
        _outputStyle = OutputStyleStore.Find(_outputStyles, _outputStyle.Name)
            ?? OutputStyleStore.Find(_outputStyles, OutputStyleStore.DefaultName)!;
        return _outputStyles;
    }

    // ------------------------------------------------------------------
    // 工具钩子（appsettings.Hooks 基线 + hooks.json 增量）
    // ------------------------------------------------------------------

    /// <summary>
    /// 项目 Claude Code 设置文件里的钩子：<c>&lt;WorkingRoot&gt;/.claude/settings.json</c>。
    ///
    /// 不少项目把 <c>hooks.PreToolUse/PostToolUse</c> 直接写在 settings.json，而不是插件目录下的
    /// <c>hooks/hooks.json</c>；只认后者会让这些钩子（如 <c>pre-edit.ps1</c> / <c>pre-write.ps1</c>）
    /// 完全静默失效——项目以为「改文件前会先备份」，实际一次都没跑过。
    ///
    /// 解析直接复用 <see cref="PluginManifest.ParseHooksJson"/>：它同时支持 Claude 风格
    /// （<c>{ hooks: { PreToolUse: [{ matcher, hooks: [{ type, command, timeout }] }] } }</c>）
    /// 与本程序的扁平风格，并把 Bash/Edit/Write 等工具名映射成实际函数名。
    /// 文件缺失返回空；读失败或格式坏只记诊断日志，绝不影响启动。
    /// </summary>
    private IReadOnlyList<ToolHookConfig> ClaudeSettingsHooks()
    {
        var path = Path.Combine(WorkingRoot, ".claude", "settings.json");
        if (!File.Exists(path))
            return [];

        var hooks = new List<ToolHookConfig>();
        var messages = new List<string>();
        try
        {
            var text = FileSystemPlugin.DecodeWithEncoding(File.ReadAllBytes(path)).Text;
            PluginManifest.ParseHooksJson(text, path, hooks, messages);
        }
        catch (Exception ex)
        {
            messages.Add($"{path}: 读取失败（{ex.Message}）");
        }

        foreach (var message in messages)
            DebugLog.Write(DebugLog.Category.Hook, message);

        if (hooks.Count > 0)
            Console.WriteLine(CommandOutput.Hint($"[钩子] 已从 .claude/settings.json 加载 {hooks.Count} 个"));

        return hooks;
    }

    /// <summary>
    /// 配置基线 → 项目 .claude/settings.json → 插件钩子 → 持久化增量
    /// （顺序影响 pre 钩子的执行先后）。
    /// </summary>
    private IEnumerable<ToolHookConfig> MergedHooks()
        => (_settings.Hooks ?? [])
            .Concat(ClaudeSettingsHooks())
            .Concat(ActivePlugins.SelectMany(p => p.Hooks))
            .Concat(HookRules.Select(r => r.ToConfig()));

    /// <summary>
    /// 就地重建 <see cref="Hooks"/>（`/hooks` 改动后热更新）。
    /// 用 Reset 而不是 new：子代理持有同一个 runner 引用。
    /// </summary>
    public void ReloadHooks() => Hooks.Reset(MergedHooks());

    // ------------------------------------------------------------------
    // 插件（Claude Code 兼容：skills/commands/agents/hooks/mcp）
    // ------------------------------------------------------------------

    /// <summary>
    /// 重新读取 plugins.json 与配置基线，重建插件清单并热更新全部组件：
    /// 技能根、自定义斜杠命令、命名子代理、生命周期钩子、MCP 服务器与系统提示。
    /// `/plugin` 的 add/remove/enable/disable/reload 都走这里。
    /// </summary>
    public async Task ReloadPluginsAsync(CancellationToken ct = default)
    {
        var entries = PluginStore.Merge(
            PluginStore.Load(PluginsPath), _settings.PluginDirs, WorkingRoot);
        var manifests = PluginManifest.LoadAll(entries, out var messages);
        foreach (var message in messages)
            Console.WriteLine(CommandOutput.Detail($"[插件] {message}"));
        PluginManifests = manifests;

        SkillsPlugin?.SetExtraRoots(ActivePlugins.SelectMany(p => p.SkillPaths));
        SkillsPlugin?.SetProjectExtraRoots(ProjectSkillRoots(WorkingRoot));
        SkillsPlugin?.SetProjectWritableRoot(ProjectWritableSkillRoot(WorkingRoot));
        if ((SettingSources & SettingsLayers.SettingSources.User) != 0)
        {
            var userSkillsRoot = SettingsLayers.ResolveUserSkillsDir();
            SkillsPlugin?.SetUserExtraRoots(string.IsNullOrWhiteSpace(userSkillsRoot) ? [] : [userSkillsRoot]);
        }
        ReloadCustomCommands();
        ReloadAgentDefinitions();
        ReloadHooks();
        RebuildSystemPrompt();
        await RefreshSkillsDescriptionAsync();
        await ReloadMcpAsync(ct);

        Console.WriteLine(CommandOutput.Success($"[插件] 已重新加载 {manifests.Count} 个插件（启用 {ActivePlugins.Count()}）。"));
    }

    // ------------------------------------------------------------------
    // 命令处理（供 UI 调用）
    // ------------------------------------------------------------------
    public void ResetHistory()
    {
        _history.Clear();
        _history.Add(BuildSystemMessage());
        // /reset 之后上文清空，读取去重缓存同样要作废（否则模型重读只会收到「内容未变」）。
        FilePlugin.InvalidateReadCache();
    }

    // ------------------------------------------------------------------
    // 会话搜索（/search）
    // ------------------------------------------------------------------

    /// <summary>单次搜索最多返回的命中条数。</summary>
    private const int SearchMaxResults = 100;

    private void EnsureHistoryInitialized()
    {
        if (_history.Count == 0)
            _history.Add(BuildSystemMessage());
    }

    /// <summary>续聊工具账本里单个参数值的最大显示字符数（超出只保留长度，避免长正文撑爆上下文）。</summary>
    internal const int ToolArgValueMaxChars = 60;

    /// <summary>续聊工具账本里单次调用最多列出的参数字段数。</summary>
    internal const int ToolArgMaxFields = 6;

    /// <summary>续聊工具账本里单次调用参数摘要的总长度上限。</summary>
    internal const int ToolArgSummaryMaxChars = 240;

    /// <summary>续聊工具账本里工具结果保留的最大字符数。</summary>
    internal const int ToolResultPreviewChars = 160;

    /// <summary>
    /// 续聊工具账本单个块最多保留的条目数（超出保留最近的，更早的折叠成一行计数）。
    /// 长任务一轮可能有几十次调用，不加闸门会让一条 assistant 消息直接吃掉大量预算。
    /// </summary>
    internal const int ToolLedgerMaxEntries = 120;

    /// <summary>
    /// 把一次工具调用的 <c>arguments</c> 压成一行可读摘要（纯函数，供 E2E）。
    /// 续聊重建历史时如果只写「调用 write_file」，模型就不知道当初写的是哪个文件、
    /// 跑的是什么命令，只能重做一遍——工具账本必须带上参数。
    /// 字符串超长只留长度、数组/对象只留规模、敏感字段脱敏，避免 40KB 正文原样进上下文。
    /// </summary>
    internal static string SummarizeToolArguments(JsonElement arguments)
    {
        if (arguments.ValueKind != JsonValueKind.Object)
            return "";

        var parts = new List<string>();
        var skipped = 0;
        foreach (var prop in arguments.EnumerateObject())
        {
            if (parts.Count >= ToolArgMaxFields)
            {
                skipped++;
                continue;
            }
            parts.Add($"{prop.Name}={FormatArgValue(prop.Name, prop.Value)}");
        }
        if (skipped > 0)
            parts.Add($"另有 {skipped} 个参数");

        var text = string.Join(", ", parts);
        return text.Length > ToolArgSummaryMaxChars
            ? SafeCut(text, ToolArgSummaryMaxChars) + "…"
            : text;
    }

    /// <summary>
    /// 按字符数截断，但**不把代理对劈成半个**：半个代理对是非法 UTF-16，
    /// 序列化成请求体时会让整轮对话直接抛异常（emoji 正好落在边界就会踩到）。
    /// </summary>
    private static string SafeCut(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut];
    }

    private static string FormatArgValue(string name, JsonElement value)
    {
        if (IsSensitiveArgName(name))
            return "***";

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
            {
                var s = (value.GetString() ?? "").ReplaceLineEndings(" ");
                return s.Length > ToolArgValueMaxChars
                    ? $"\"{SafeCut(s, ToolArgValueMaxChars)}…(共 {s.Length} 字符)\""
                    : $"\"{s}\"";
            }
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return value.GetRawText();
            case JsonValueKind.Array:
                return $"<{value.GetArrayLength()} 项>";
            case JsonValueKind.Object:
                return "<对象>";
            default:
                return "null";
        }
    }

    /// <summary>
    /// 把累积的工具记录拼成账本文本；条目过多时只保留最近的
    /// <see cref="ToolLedgerMaxEntries"/> 条，头部注明省略数量（纯函数，供 E2E）。
    /// </summary>
    internal static string BuildToolLedgerBody(IReadOnlyList<string> entries)
    {
        if (entries.Count <= ToolLedgerMaxEntries)
            return string.Join("\n", entries);

        var omitted = entries.Count - ToolLedgerMaxEntries;
        return $"  …（另有 {omitted} 条较早记录已省略，只保留最近 {ToolLedgerMaxEntries} 条）\n"
               + string.Join("\n", entries.Skip(omitted));
    }

    /// <summary>参数名像密钥就不记值（工具账本会跟着会话留档，不该把 token 写进上下文）。</summary>
    private static bool IsSensitiveArgName(string name)
    {
        var lower = name.ToLowerInvariant();
        return lower.Contains("key") || lower.Contains("token") || lower.Contains("password")
               || lower.Contains("secret") || lower.Contains("authorization");
    }

    /// <summary>
    /// 从 jsonl 原始行重建 ChatHistory（供 /resume 续聊）。
    /// 只还原纯文本消息（system / user / assistant）与 meta 摘要；
    /// 工具调用/结果不重建为工具角色消息（跨轮重放工具链会导致网关 400 配对错误），
    /// 而是聚合为一条「【历史工具调用】」的 assistant 文本，让模型知道之前做过什么，但不会试图回放。
    /// 每条记录带参数摘要与失败标记，否则模型只看到「调过 write_file」，不知道改的是哪个文件。
    /// </summary>
    /// <remarks>纯函数（不读实例状态），internal static 供 E2ETest 直接验证 meta 摘要往返。</remarks>
    internal static List<ChatMessageContent> RebuildChatHistory(IReadOnlyList<string> lines)
    {
        var chat = new List<ChatMessageContent>();
        if (lines.Count == 0)
            return chat;

        var toolLog = new List<string>();   // 累积同轮工具调用记录
        var textList = new List<ChatMessageContent>();

        void FlushToolLog()
        {
            if (toolLog.Count == 0) return;

            var body = BuildToolLedgerBody(toolLog);
            textList.Add(new ChatMessageContent(AuthorRole.Assistant,
                "【历史工具调用】（此前对话执行过，勿重新执行）\n" + body));
            toolLog.Clear();
        }

        // 只保留最后一条 meta：每条 meta 都是**累积快照**（增量摘要把上一版全部合并进来，
        // 文件/构建/任务等块也由程序继承重写），所以最后一条已经包含之前所有摘要的信息。
        // 旧的「每条 meta 还原成一条系统消息」会让 6 次压缩的会话在续聊时灌进 6 份互相
        // 重叠的摘要（同一批「已完成」条目重复 6 遍），而 ExtractPreviousSummary 取到的是
        // **第一条**（最旧）那份——后续压缩反而丢掉了最近的进展。
        var lastMetaIndex = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (!lines[i].Contains("\"meta\"", StringComparison.Ordinal)) continue;
            try
            {
                using var probe = JsonDocument.Parse(lines[i]);
                if (probe.RootElement.TryGetProperty("role", out var pr)
                    && pr.GetString() == "meta")
                {
                    lastMetaIndex = i;
                }
            }
            catch
            {
                // 坏行交给主循环的容错分支处理，这里只负责定位最后一条 meta。
            }
        }

        var lineIndex = -1;
        foreach (var line in lines)
        {
            lineIndex++;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                var role = root.TryGetProperty("role", out var r) ? r.GetString() : "";

                switch (role)
                {
                    case "system":
                        var scs = root.TryGetProperty("content", out var sc) ? sc.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(scs))
                            textList.Add(new ChatMessageContent(AuthorRole.System, scs));
                        break;

                    case "meta":
                        // 只还原最后一条（见上方 lastMetaIndex 的说明）：更早的都是被取代的旧快照。
                        if (lineIndex != lastMetaIndex) break;
                        var summary = root.TryGetProperty("summary", out var sv) ? sv.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(summary))
                            // 必须与 CompactHistoryAsync 写入内存的格式一致（同一个标记 + 换行分隔），
                            // 否则 ExtractPreviousSummary 找不到摘要 → 续聊后「增量更新」静默退化为重写。
                            textList.Add(new ChatMessageContent(AuthorRole.System, SummaryMarker + "\n" + summary));
                        break;

                    case "user":
                        FlushToolLog();
                        var uc = root.TryGetProperty("content", out var ucc) ? ucc.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(uc))
                            textList.Add(new ChatMessageContent(AuthorRole.User, uc));
                        break;

                    case "notification":
                        // 后台任务完成通知：重建为带注入标记的 User 消息（Role 仍是 User，网关协议不变；
                        // 标记保证压缩摘要不把它当成用户最新指令）。不能走普通 user 分支，否则续聊后
                        // 会被 ExtractPendingTask 当成用户任务原文。
                        FlushToolLog();
                        var nc = root.TryGetProperty("content", out var ncv) ? ncv.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(nc))
                            textList.Add(InjectedUserMessage(nc));
                        break;

                    case "goal/round":
                        // goal 自动续轮提示词：同样是系统生成，重建为注入消息（Role=User + 标记），
                        // 否则续聊后第一轮会把「继续目标」当成用户的新任务（压缩时也会误当用户指令）。
                        FlushToolLog();
                        var gc = root.TryGetProperty("content", out var gcv) ? gcv.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(gc))
                            textList.Add(InjectedUserMessage(gc));
                        break;

                    case "assistant":
                        FlushToolLog();
                        var ac = root.TryGetProperty("content", out var acc) ? acc.GetString() : "";
                        if (!string.IsNullOrWhiteSpace(ac))
                            textList.Add(new ChatMessageContent(AuthorRole.Assistant, ac));
                        break;

                    case "tool_call":
                    {
                        var plugin = root.TryGetProperty("plugin", out var pv) ? pv.GetString() : "";
                        var fn = root.TryGetProperty("function", out var fv) ? fv.GetString() : "";
                        var args = root.TryGetProperty("arguments", out var av)
                            ? SummarizeToolArguments(av)
                            : "";
                        toolLog.Add(string.IsNullOrEmpty(args)
                            ? $"  - 调用 {plugin}.{fn}"
                            : $"  - 调用 {plugin}.{fn}({args})");
                        break;
                    }

                    case "tool_result":
                    {
                        var fn = root.TryGetProperty("function", out var fv2) ? fv2.GetString() : "";
                        // 失败标记必须带上：否则续聊后模型以为上一步成功了，会沿着错的方向继续做，
                        // 或者把同一个失败调用原样重试一遍。
                        var failed = root.TryGetProperty("isError", out var ev)
                                     && ev.ValueKind == JsonValueKind.True;
                        var result = root.TryGetProperty("result", out var rv) ? rv.ToString() : "";
                        var trimmed = result is { Length: > ToolResultPreviewChars }
                            ? SafeCut(result, ToolResultPreviewChars) + "…"
                            : result ?? "";
                        toolLog.Add($"  → {fn}{(failed ? "（失败）" : "")}: {trimmed.ReplaceLineEndings(" ")}");
                        break;
                    }
                }
            }
            catch
            {
                // 单行损坏时跳过，不阻塞整个会话载入
            }
        }
        FlushToolLog();
        return textList;
    }

    // ------------------------------------------------------------------
    // 对话循环：调用模型，自动工具调用（FunctionChoiceBehavior.Auto）
    // ------------------------------------------------------------------
    // ------------------------------------------------------------------
    // 模型调用：流式完成 / 非流式回退
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // 上下文压缩（参考 Claude Code compact_boundary：token 超阈值 → 摘要替换旧历史）
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // 压缩辅助：切点安全化 / 摘要继承 / 文件清单
    // ------------------------------------------------------------------

    /// <summary>早期摘要消息的固定前缀（压缩后写回历史，续聊时也按它还原）。</summary>
    internal const string SummaryMarker = "【早期会话摘要】";

    /// <summary>摘要序列化时单条工具结果的最大字符数（超出截断，避免摘要请求比被摘要的上下文还大）。</summary>
    internal const int SummaryToolResultMaxChars = 2000;

    private static readonly string[] FileReadToolNames = ["read_file", "read_json_path"];

    private static readonly string[] FileModifyToolNames = ["write_file", "append_file", "edit_file", "delete_file", "copy_file"];

    /// <summary>摘要输出格式：进度用复选框，便于下一轮增量更新时把「进行中」挪到「已完成」。</summary>
    private const string SummaryFormat = """
        ## 【用户目标】
        [用户在做什么；跨多个任务时逐条列出]

        ## 【约束与偏好】
        - [只填用户本人说过的话（[用户] 行）；没有写 (无)]

        ## 【进度】
        ### 已完成
        - [v] [最近的写在最前（时间倒序）；每条一行，写清文件/命令/结论；最多 15 条，更早的合并成「早期工作：…」]

        ### 进行中
        - [ ] [当前正在做的事；没有写 (无)]

        ### 受阻
        - [卡住的原因；没有写 (无)]

        ## 【下一步】
        1. [按顺序列出接下来该做什么]

        ## 【关键上下文】
        - [必须保留的事实：文件路径、接口字段、数据结构、具体参数/命令、踩坑结论，能保留原文就保留原文]
        """;

    /// <summary>
    /// 摘要里禁止把程序注入的提醒当成用户要求。
    /// RenderMessage 已把系统注入的伪用户消息标成 [系统备注]（见 AgentService.Context.cs），
    /// 但只改标签还不够——模型仍可能在【约束与偏好】里复述它的内容。实测会话 20261106-223346：
    /// ReconBudget 的「一处文件都没改…」被写成「- 用户明确催促：不要再整篇读文件侦察…」，
    /// StepBudget 的「工具步数预算已用」被写成「- 工具步数预算紧张（已用 48/60）」，下一轮模型就按
    /// 这些「用户要求」行事，把程序提醒当成了用户指令。
    /// </summary>
    private const string SummaryInjectionRule =
        "特别注意：[系统备注] 开头的是程序自动注入的运行期提醒（步数预算、侦察提醒、验证提醒等），" +
        "**不是用户说的话**，绝不能把它们的措辞写成【约束与偏好】里的「用户要求/用户催促」；" +
        "需要保留这类信息时只记客观事实（如「尚未运行构建验证」），不要写成用户的要求。";

    /// <summary>首次压缩用的摘要指令。</summary>
    private const string SummaryInstruction =
        "你是会话压缩器。请把 <conversation> 里的历史对话压缩为一份**结构化摘要**，供另一个模型接着干活。\n" +
        "严格遵守下面的格式（缺项写 (无)，不要增删小节）：\n\n" + SummaryFormat + "\n\n" +
        "要求：不要丢失重要事实；进行中的任务必须写清停在哪里、还剩什么；" +
        "「已完成」每条都要落到可核对的事实（改了哪个文件、跑了什么命令、得出什么结论），" +
        "不要写「查看了相关文件」这类无法验证的空话；" +
        "同一件事只写一条，不要把同类事实拆成多条重复条目；" +
        SummaryInjectionRule + "\n" +
        "只输出摘要本身，不要解释，也不要继续对话或回答对话里的问题。";

    /// <summary>已有摘要时用的增量更新指令：保留旧信息、只合并新进展（不是重写）。</summary>
    private const string SummaryUpdateInstruction =
        "你是会话压缩器。下面是【已有摘要】和之后产生的【新对话】，请把它们**合并更新**为一份结构化摘要。\n" +
        "规则：\n" +
        "1. 保留已有摘要里的全部事实；但「已完成」必须**合并去重**——同一件事只留一条，" +
        "换了一种说法的重复条目挑最具体的一条留下，不要把同一件事列两遍。" +
        "（只增不减指的是事实不能丢，不是条目不能合并。）\n" +
        "2. 新对话里真正做完的事，从「进行中」移到「已完成」，并写清产物（文件、命令、结论）。\n" +
        "3. 必须相对【已有摘要】产生实质变化：不新增事实、只换措辞不算更新。\n" +
        "4. 若新对话确实没有推进，就原样保留对应的「进行中」「下一步」条目，" +
        "不要改写成同义句，也不要凭空补充猜测性的进展。\n" +
        "5. 更新「下一步」；已被推翻的决定删掉；文件路径、字段名、错误信息等原样保留。\n" +
        "6. **用户已经回答过的问题，答案就是结论**：新对话里出现 clarify / ask_questions 的回答时，" +
        "必须把对应问题从「尚未确认 / 待定 / 下一步去问用户」改写成已确定的结论（写清用户选了什么），" +
        "并同步修正「进行中」与「下一步」；旧摘要里那句「还没确认…下一步询问用户」必须删掉。" +
        "绝不能因为旧摘要写过「尚未确认」就继续保留它——那会让后来的会话按被用户否掉的方案继续做。\n" +
        "7. " + SummaryInjectionRule + "\n" +
        "严格遵守下面的格式（缺项写 (无)，不要增删小节）：\n\n" + SummaryFormat + "\n\n" +
        "只输出合并后的摘要本身，不要解释，也不要继续对话或回答对话里的问题。";

    /// <summary>
    /// 退出兜底清理的句柄（构造时注册，正常退出时撤销）。见 <see cref="TempDirCleanup"/>。
    /// </summary>
    private readonly IDisposable? _tempCleanupOnExit;

    /// <summary>清空临时脚本目录（退出时调用）：删除其中所有文件与子目录，目录本身保留。</summary>
    public void CleanTempDir() => TempDirCleanup.Clean(TempRoot);

    public async ValueTask DisposeAsync()
    {
        // [sessionEnd 钩子] 会话结束（只观察）：先跑钩子再清理，给用户留一次收尾机会。
        await RunSessionLifecycleHookAsync(ToolHookRunner.SessionEnd);

        // 跨项目索引：会话收尾时顺手登记「本项目做过什么」，让下一个项目能看见。
        // 放在钩子之后（钩子可能有用户配置的收尾动作，不该被写索引挤掉），且不抛异常。
        RecordProjectIndex();

        // 先停后台命令（对标 Claude Code 会话结束清理后台任务），再清临时目录
        var stopped = CommandPlugin.StopAllBackground();
        if (stopped > 0)
            Console.WriteLine(CommandOutput.Hint($"[后台命令] 会话结束，已停止 {stopped} 个后台进程"));
        // 收尾结算（teardown）已经落盘，之后退订生命周期：进程要退出了，不需要再唤醒输入循环
        if (_jobLifecycleSubscribed)
        {
            BackgroundCommandRegistry.Shared.Lifecycle -= OnJobLifecycle;
            _jobLifecycleSubscribed = false;
        }
        // 释放 MCP 客户端连接（stdio 服务器进程随之退出）
        try { await McpPlugin.DisposeAllAsync(); } catch { /* 退出阶段忽略 */ }
        // 释放模型客户端自带的 HttpClient（含连接池）；ChatClient 自身不实现 IAsyncDisposable
        try { _chat.Dispose(); } catch { /* 退出阶段忽略 */ }
        // 结束事件流：通知频道订阅者（异步宿主）自然收尾，之后的发布被忽略
        Events.Complete();
        CleanTempDir();
        // 已经正常清过一遍，撤掉退出兜底：进程随后退出时不再重复扫一遍目录，
        // 也避免句柄在 ProcessExit 时指向一个已经删空的目录。
        _tempCleanupOnExit?.Dispose();
        GC.SuppressFinalize(this);
    }

    // ------------------------------------------------------------------
    // 工具权限：把被禁用的工具从「模型可选项」里去掉
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // 工具钩子辅助
    // ------------------------------------------------------------------

    /// <summary>
    /// 跑一次会话级钩子（sessionStart / sessionEnd）。只观察：输出作为提示打印，不改结果；
    /// 启动/退出阶段不得因钩子失败而中断，因此异常只提示不外抛。
    /// </summary>
    private async Task RunSessionLifecycleHookAsync(string evt)
    {
        if (!Hooks.HasEvent(evt)) return;
        try
        {
            var note = await Hooks.RunObservingAsync(evt, "",
                new Dictionary<string, string> { ["AGENT_SESSION_ID"] = SessionId },
                CancellationToken.None);
            if (!string.IsNullOrWhiteSpace(note))
                Console.WriteLine(CommandOutput.Hint($"钩子 {evt}: {note}"));
        }
        catch (Exception ex)
        {
            Console.WriteLine(CommandOutput.Warning($"钩子 {evt} 执行异常：{ex.Message}"));
        }
    }

    // ------------------------------------------------------------------
    // 工具调用进度展示：目标（打开了什么）+ 用时
    // ------------------------------------------------------------------

    /// <summary>
    /// 把注入系统提示的完整 JSON 清单（技能/工具/知识库，形如「技能：JSON数组」）压缩为
    /// 「N 个（名称1、名称2…）」在终端展示，只给用户看个数/名称，不刷原文。
    /// 完整 JSON 仍注入系统提示给模型；本方法只影响展示层。供命令与启动横幅共用。
    /// </summary>
    public static string SummarizeRegistry(string description, string itemLabel = "项")
    {
        if (string.IsNullOrWhiteSpace(description))
            return "0 个";
        var colon = description.IndexOf('：', StringComparison.Ordinal);
        var payload = colon >= 0 ? description[(colon + 1)..] : description;

        var names = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                    {
                        var name = n.GetString();
                        if (!string.IsNullOrWhiteSpace(name))
                            names.Add(name);
                    }
                    else if (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String)
                    {
                        var cat = c.GetString();
                        if (!string.IsNullOrWhiteSpace(cat))
                            names.Add(cat);
                    }
                    else if (el.ValueKind == JsonValueKind.String)
                    {
                        var s = el.GetString();
                        if (!string.IsNullOrWhiteSpace(s))
                            names.Add(s);
                    }
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("name", out var on) && on.ValueKind == JsonValueKind.String)
            {
                var s = on.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    names.Add(s);
            }
        }
        catch
        {
            // 非 JSON（如"（暂无技能）"占位）→ 原样返回
            return description.Trim();
        }

        if (names.Count == 0)
            return "0 个";

        var preview = string.Join("、", names.Take(12));
        if (names.Count > 12)
            preview += "…";
        return $"{names.Count} 个（{preview}）";
    }

    /// <summary>
    /// 动态计时行：在交互终端下用 \r 原地刷新「旋转指示器 + 已耗时」，避免长时间黑屏等待（如 1分3秒）。
    /// 仅当 stdout 未被重定向且为交互终端时启用；管道/CI 下由调用方走静态分支。
    ///
    /// <paramref name="detailProvider"/> 用于显示任务的最新一行输出
    /// （如 <c>run_command</c> 训练脚本的 <c>epoch 3/10 loss=1.23</c>）：
    /// 只有秒数的行看不出「卡住了」还是「还在跑」，带上最新输出才能判断进展。
    /// </summary>
    internal sealed class LiveElapsed : IDisposable
    {
        /// <summary>Braille 旋转帧：约 1.2 秒转一圈，比一串静止的数字更直观地表示「还在跑」。</summary>
        private static readonly string[] SpinnerFrames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

        private const int FrameIntervalMs = 120;

        private readonly string _prefix;
        private readonly Stopwatch _sw;
        private readonly Func<string?>? _detailProvider;
        private readonly bool _color;
        private readonly object _gate = new();
        private Timer? _timer;
        private int _width;
        private int _frame;
        private bool _finished;

        /// <summary>已画出的最大显示宽度：新帧更短时补空格覆盖残影，Finish 时按它清行。</summary>
        private int _maxDrawnWidth;

        public LiveElapsed(string prefix, Stopwatch sw, Func<string?>? detailProvider = null)
        {
            _prefix = prefix;
            _sw = sw;
            _detailProvider = detailProvider;
            _color = TerminalStyle.Enabled;
        }

        public void Start()
        {
            // 留 1 列余量：整行写满窗口会触发自动换行，冲掉下一行
            try { _width = Math.Max(24, Console.WindowWidth - 1); } catch { _width = 79; }
            _sw.Restart();
            // 首次立即画一行（无计时），避免“等 1 秒才出现”的延迟
            Draw();
            _timer = new Timer(_ => Draw(), null,
                TimeSpan.FromMilliseconds(FrameIntervalMs), TimeSpan.FromMilliseconds(FrameIntervalMs));
        }

        private void Draw()
        {
            // 与 Finish 互斥：Timer.Dispose() 不会等待正在执行的回调，若不互斥，
            // 收尾清行之后仍可能有一帧 \r 写出，把最终结果行覆盖掉。
            lock (_gate)
            {
                if (_finished) return;
                DrawLocked();
            }
        }

        private void DrawLocked()
        {
            try
            {
                // 窗口可能被拖动改宽；按当前宽度刷新预算，不能用启动时的快照算
                try
                {
                    var w = Console.WindowWidth - 1;
                    if (w >= 24) _width = w;
                }
                catch { /* 非交互终端取不到宽度，沿用上次 */ }

                var frame = SpinnerFrames[_frame++ % SpinnerFrames.Length];
                var line = $"{_prefix}{TerminalStyle.Accent(frame, _color)} {TerminalStyle.Muted(FormatElapsed(_sw.Elapsed), _color)}";

                // 追加最新一行输出（截到窗口剩余宽度），让用户看到任务跑到哪一步。
                // 宽度计算必须跳过 ANSI 序列，否则带颜色的前缀会把预算算小一半。
                // 保留尾部而不是头部：构建输出最有信息量的是当前状态（Building 42%），
                // 头截只会留下每次都一样的开头。
                var budget = _width - ScrollbackBuffer.WidthOf(line) - 3;
                if (budget >= 12 && SafeDetail(budget) is { Length: > 0 } detail)
                    line += "  " + detail;

                // 兜底硬截：明细的宽度口径可能和终端不一致（Ambiguous / 替换符按双列渲染），
                // 一行超出窗口宽度就会自动折行——\r 只回第一个视觉行，溢出部分永久卡在滚动区。
                line = ClampToWindow(line, _width);

                // 原地刷新行：\r 回到行首；比上一帧短时补空格，避免旧内容残留在右侧
                var width = ScrollbackBuffer.WidthOf(line);
                if (width < _maxDrawnWidth)
                    line += new string(' ', _maxDrawnWidth - width);
                _maxDrawnWidth = Math.Max(_maxDrawnWidth, width);

                Console.Out.Write("\r" + line);
            }
            catch { /* 控制台不可用时忽略 */ }
        }

        /// <summary>
        /// 把要写进 <c>\r</c> 刷新行的文本硬截到窗口宽度以内。
        ///
        /// <para>预算内拼装还不够：<see cref="TextWidth"/> 把 East Asian Ambiguous 按 1 列算，
        /// 而终端可能按 2 列渲染（换行符、替换符、制表线），只要有一处口径差，整行就超过窗口宽度
        /// 自动折行；<c>\r</c> 只回到第一个视觉行的行首，溢出部分永远留在滚动区。
        /// 这里按同一份宽度再截一次，保证「实际写出的行」不可能折行。</para>
        /// </summary>
        internal static string ClampToWindow(string line, int width)
        {
            if (width <= 0 || ScrollbackBuffer.WidthOf(line) <= width) return line;
            var kept = ScrollbackBuffer.TruncateToWidth(line, width);
            // 截断可能把颜色序列的收尾丢在窗口外：补一个 reset，避免把颜色带到下一行。
            return kept.Contains('\x1b') ? kept + TerminalStyle.Reset : kept;
        }

        private string? SafeDetail(int budget)
        {
            try
            {
                // 自定义明细（E2E / 其它调用方）可能是任意文本：自己过滤宽度不可信的字符；
                // 默认路径走 CommandProgress.DetailFor——它已经过滤过，尾部截断也在那做。
                var raw = _detailProvider?.Invoke();
                if (string.IsNullOrWhiteSpace(raw)) return null;
                var safe = TextWidth.SafeForDisplay(raw);
                return ScrollbackBuffer.TailToWidth(safe, budget);
            }
            catch { return null; }
        }

        /// <summary>
        /// 收尾：先清掉动态行，再输出最终结果行。
        /// <paramref name="appendElapsed"/> 为 true 时自动补「 · 耗时」；调用方给的整行已含耗时就传 false。
        /// 空行只清屏不打印（<see cref="Dispose"/> 不会留下多余空行）；重复调用无副作用。
        /// </summary>
        public void Finish(string finalLine, bool appendElapsed = true)
        {
            lock (_gate)
            {
                if (_finished) return;
                _finished = true;
                _timer?.Dispose();
                _timer = null;
                try
                {
                    // 按实际画过的最大宽度清行（超过窗口宽度反而会换行）
                    var blank = Math.Min(Math.Max(_maxDrawnWidth, 1), _width);
                    Console.Out.Write("\r" + new string(' ', blank) + "\r");
                }
                catch { }
                _maxDrawnWidth = 0;
            }
            if (string.IsNullOrEmpty(finalLine)) return;
            var suffix = appendElapsed
                ? " · " + TerminalStyle.Muted(FormatElapsed(_sw.Elapsed), _color)
                : "";
            Console.WriteLine(finalLine + suffix);
        }

        public void Dispose() => Finish("");
    }
}