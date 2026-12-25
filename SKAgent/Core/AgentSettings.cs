namespace SKAgent.Core;

/// <summary>Agent 配置（模型可配置）。</summary>
public sealed class AgentSettings
{
    /// <summary>网关地址（OpenAI 兼容端点，含 /v1）。</summary>
    public string BaseUrl { get; set; } = "http://127.0.0.1:8318/v1";

    /// <summary>API Key。</summary>
    public string ApiKey { get; set; } = "nvapi-123456";

    /// <summary>默认模型名（会话内可用 /model 临时切换）。</summary>
    public string Model { get; set; } = "deepseek-v4-flash";

    /// <summary>
    /// 备用模型（<c>--fallback-model</c>）：主模型不可用（429/5xx/连接失败/超时）时
    /// 自动切换并重试本步，之后本会话继续使用备用模型（<c>/model</c> 可切回默认）。
    /// 空白或与当前模型相同表示不启用。
    /// </summary>
    public string? FallbackModel { get; set; }

    /// <summary>
    /// 可选模型清单（仅供 <c>/model</c> 列表展示与提示，不做校验）：
    /// 网关上有哪些模型由网关决定，这里只是把常用名字列出来方便切换。
    /// </summary>
    public List<string> Models { get; set; } = [];

    /// <summary>系统提示词。</summary>
    public string SystemPrompt { get; set; } =
        "你是一个智能体(Agent)助手，运行在本地产研项目中。你能访问 skills/ 目录下的技能文件。" +
        "当用户询问与某技能相关的问题时，优先调用对应技能函数读取说明并作答。" +
        "若用户要求创建新技能，调用创建技能函数。回答使用中文，简洁、准确。";

    /// <summary>
    /// 追加到核心提示之后的附加指令（对标 <c>--append-system-prompt</c>）：
    /// 不替换 <see cref="SystemPrompt"/>，而是在其后单独插入一节【附加指令】。
    /// 命令行、分层设置均可覆盖；空白视为未设置，超长会被截断。
    /// </summary>
    public string? AppendSystemPrompt { get; set; }

    // 下面五个「资产目录」的取值都是**目录名**（不是绝对路径），实际位置由
    // AgentService.ResolveAssetDir 按四层优先级解析：
    //   ① <运行目录>/.skagent/<名字>   （csproj 用 Include=".skagent/**/*" 整体拷贝，跑的就是编出来的那份）
    //   ② <脚本目录>/.skagent/<名字>   （源码树里的副本）
    //   ③ <运行目录>/<名字>            （旧版五个同级目录的布局）
    //   ④ <脚本目录>/<名字>            （旧版布局的源码树副本）
    // 两处 .skagent 刻意排在旧布局之前：统一目录一旦存在就整体接管，不会一半新一半旧。

    /// <summary>技能目录名（默认 <c>Skills</c>）。每个子目录一个 <c>SKILL.md</c>。</summary>
    public string SkillsDir { get; set; } = "Skills";

    /// <summary>
    /// 外部工具目录名（默认 <c>Tool</c>），与 Skills 同级。
    /// 这里只放**可执行文件**；登记清单 tools.json / .pids.json / NOTES.md 在 <c>&lt;StateDir&gt;/tools/</c>。
    /// </summary>
    public string ToolsDir { get; set; } = "Tool";

    /// <summary>
    /// **旧版**知识库目录名（默认 <c>Knowledge</c>，每分类一个 .md 文件）。
    /// 现在知识库存放于 <c>&lt;StateDir&gt;/knowledge/</c>（运行时积累的用户数据，不随构建清理消失）；
    /// 这个配置只用于首次启动时把旧位置已有的 .md 复制过去（只复制、不删旧文件）。
    /// 旧位置候选依次为 <c>&lt;脚本目录&gt;/.skagent/Knowledge</c>、<c>&lt;运行目录&gt;/Knowledge</c>、
    /// <c>&lt;脚本目录&gt;/Knowledge</c>，因此不经过 <see cref="SkillsDir"/> 那套四层解析。
    /// </summary>
    public string KnowledgeDir { get; set; } = "Knowledge";

    /// <summary>
    /// 自定义斜杠命令目录名（默认 <c>Commands</c>，与 Skills/Tool 同级；每个 .md 一个命令）。
    /// 另外也会读取 WorkingRoot 下的 `.claude/commands/`（与 Claude Code 兼容），同名以本目录为准。
    /// </summary>
    public string CommandsDir { get; set; } = "Commands";

    /// <summary>
    /// 子代理定义目录名（默认 <c>Agents</c>，与 Skills/Tool 同级；每个 .md 一个命名子代理）。
    /// 另外也会读取 WorkingRoot 下的 `.claude/agents/`（与 Claude Code 兼容），同名以本目录为准。
    /// </summary>
    public string AgentsDir { get; set; } = "Agents";

    /// <summary>
    /// 自定义输出风格目录名（默认 <c>OutputStyles</c>，与 Skills/Tool 同级；每个 .md 一个风格）。
    /// 另外也会读取 WorkingRoot 下的 `.claude/output-styles/`（与 Claude Code 兼容）。
    /// </summary>
    public string OutputStylesDir { get; set; } = "OutputStyles";

    /// <summary>
    /// 初始输出风格（会话内可用 <c>/output-style</c> 切换）：
    /// 内置 default / concise / explanatory / learning，或自定义风格名。
    /// default 不注入任何【输出风格】节；未知名字启动时回退 default。
    /// </summary>
    public string OutputStyle { get; set; } = OutputStyleStore.DefaultName;

    /// <summary>临时脚本目录（相对 WorkingRoot）：Agent 生成的临时脚本/中间产物放这里，不污染项目；退出时自动清空。</summary>
    public string TempDir { get; set; } = ".agent-tmp";

    /// <summary>
    /// 运行时状态目录（会话 / 检查点 / 输入历史 / 权限 / 钩子）。
    /// 留空 = 用户级默认位置 <c>~/.skagent/&lt;项目名&gt;-&lt;路径哈希&gt;</c>（三个平台统一），
    /// **不放在 bin 构建产物目录里**——否则 <c>dotnet clean</c> 或删除 bin 会连用户数据一起清掉。
    /// 旧版本在 <c>%LOCALAPPDATA%\SKAgent\state\…</c>，首次启动会自动复制过来（只复制不删）。
    /// 相对路径以 WorkingRoot 为基准；写绝对路径可把状态放到别的盘。
    /// </summary>
    public string StateDir { get; set; } = "";

    /// <summary>
    /// 单次模型请求的超时秒数（<see cref="HttpClient"/> 级别）。
    /// 默认 300：真实的编码任务里，长上下文请求经常超过 2 分钟，而 120 秒超时会被误记成
    /// 「用户自己中断」（两者抛的是同一个 <c>TaskCanceledException</c>），白白烧掉一整轮。
    /// 经常超时就再调大，或配置 <see cref="FallbackModel"/>。
    /// </summary>
    public double TimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// 修改已有文件（覆盖写/追加/删除）前是否要求用户确认。
    /// 开启时：先展示 diff 预览，按 y/n 确认后才真正执行；新建文件不确认。
    /// 非交互环境（stdin 被重定向/管道）自动跳过确认，直接执行。
    /// </summary>
    public bool ApproveFileChanges { get; set; } = true;

    /// <summary>
    /// 文件改动的初始审批模式：<c>ask</c>（默认，展示 diff 并确认）/ <c>auto</c>（展示 diff 后自动执行）
    /// / <c>deny</c>（拒绝一切文件改动）。会话内可用 <c>/approve</c> 切换；<see cref="ApproveFileChanges"/>
    /// 为 false 时恒为 auto（兼容旧配置）。
    /// </summary>
    public string ApprovalMode { get; set; } = "ask";

    /// <summary>
    /// <c>show_intent</c> 展示计划后是否弹「这份计划可以吗」的阻塞确认框：
    /// <c>auto</c>（默认，展示即继续——用户随时可以用一句话改方向）/ <c>ask</c>（弹框，等到回答再动手）。
    ///
    /// 默认是 <c>auto</c>，因为 <c>SKAgent.md</c> 承诺的就是「默认不等待确认、展示后继续执行」，
    /// 而实测会话 20261126-214748 里这个框阻塞了 868.9 秒（占整场 43%），用户并不在看。
    /// 想要「每份计划都先点头」的用法（高风险项目 / 演示）把它设成 <c>ask</c>：
    /// 届时「按计划做 / 只做只读侦察 / 先别动」三项照旧，只读侦察仍会由程序置位本轮只读。
    /// 不受此开关影响的一档是 <c>executor == NewBackground</c>——那是方案级决定，永远阻塞。
    /// </summary>
    public string PlanConfirmMode { get; set; } = "auto";

    /// <summary>
    /// 文件工具遇到可访问目录**之外**的路径时怎么办：<c>ask</c>（默认，交互终端里就地问一次，
    /// 同意后该目录本次会话可读写；非交互环境直接拒绝）/ <c>auto</c>（直接授权）/ <c>deny</c>（从不授权，
    /// 只认 <c>/add-dir</c>）。授权只影响「能访问哪里」，写文件仍逐个走审批。
    /// </summary>
    public string PathAccessMode { get; set; } = "ask";

    /// <summary>
    /// 是否使用流式输出（正文边生成边显示）。默认开启；
    /// 网关不支持 streaming 时会自动回退到非流式，行为与关闭时一致。
    /// </summary>
    public bool UseStreaming { get; set; } = true;

    /// <summary>
    /// 终端是否把模型回复按 Markdown 渲染（标题/粗体/代码块高亮/列表等）。
    /// 默认开启；输出被重定向（管道/CI）时自动关闭、原样输出，避免日志里混入 ANSI 控制码。
    /// </summary>
    public bool RenderMarkdown { get; set; } = true;

    /// <summary>
    /// 是否把项目约定（WorkingRoot 及其上级目录的 CLAUDE.md / AGENTS.md）注入系统提示。
    /// 开启后模型执行任务时会先遵守这些项目规则。
    /// </summary>
    public bool LoadProjectConventions { get; set; } = true;

    /// <summary>项目约定注入的最大字符数（多个文件按「近→远」顺序累加，超出部分截断）。</summary>
    public int ProjectConventionsMaxChars { get; set; } = 12000;

    /// <summary>
    /// 是否把本机工具链（PATH 上的 node/python/go…、npm 全局包目录、npx 缓存、cargo registry 等）
    /// 注入系统提示。这些由程序从 PATH + 环境变量 + 跨平台默认布局推导（零进程，几十次 stat），
    /// 目的是让模型不用再递归遍历磁盘去找包。关掉它只是少了「本机探到的」那几行，
    /// 各生态的自述命令表仍然保留（那部分与机器无关）。见 <see cref="ToolchainFacts"/>。
    /// </summary>
    public bool LoadToolchainFacts { get; set; } = true;

    /// <summary>
    /// 工具白名单（函数名，大小写不敏感）。非空时**只有**清单里的工具可执行；
    /// 空数组 = 不启用白名单。与 <see cref="DeniedTools"/> 同时配置时黑名单优先。
    /// </summary>
    public string[] AllowedTools { get; set; } = [];

    /// <summary>工具黑名单（函数名，大小写不敏感）：命中即拦截，优先级最高。</summary>
    public string[] DeniedTools { get; set; } = [];

    /// <summary>
    /// 「先读后写」校验（默认开启）：修改已有文件前必须在本会话内 read_file 读过它，
    /// 且读过之后文件不能再被外部改动——防止模型盲改，或用过期内容回滚别人的修改。
    /// <c>write_file</c> 整篇覆盖要求**完整**读过；<c>edit_file</c>/<c>append_file</c>/<c>delete_file</c> 只需读过。
    /// 新建文件、临时脚本目录内的文件始终放行。
    /// </summary>
    public bool RequireReadBeforeWrite { get; set; } = true;

    /// <summary>
    /// 只读模式：拦截所有会改文件/改系统状态/起进程/写网络的工具
    /// （write_file / edit_file / run_command / run_tool / note_knowledge 等），只保留检索与读取类工具。
    /// 主 Agent 与子代理共用同一策略，子代理无法绕过。
    /// </summary>
    public bool ReadOnlyMode { get; set; }

    /// <summary>温度。</summary>
    public double Temperature { get; set; } = 0.3;

    /// <summary>
    /// 单次回复的最大输出 Token。
    /// 默认 16384：8192 时稍长一点的文件/模板就会被 <c>finish_reason=length</c> 截断
    /// （正文看着正常、其实半句话没了），而自动续写只有两次机会。
    /// 网关不支持这么大的输出时，把它调回 8192 即可。
    /// </summary>
    public int MaxTokens { get; set; } = 16384;

    /// <summary>
    /// 单轮对话允许的工具调用步数上限（默认 150）。达到上限后禁用工具再问一次，
    /// 强制模型基于已有信息收尾，防止失控循环。
    /// 注意：<c>run_build</c> / <c>run_tests</c> / <c>run_lint</c> **不占**这个预算，
    /// 它们走独立的 <see cref="MaxVerifySteps"/>，长构建/测试循环不会挤掉正常的工具步数。
    /// </summary>
    public int MaxToolSteps { get; set; } = 150;

    /// <summary>
    /// 构建/测试类工具（run_build / run_tests / run_lint）单轮的独立步数上限（默认 30，夹取 1~200）。
    /// 长任务里「改代码 → 构建 → 看报错 → 再改 → 再构建」会反复调用验证工具，
    /// 若与普通工具共用 50 步预算，真正写代码的步数会被构建吃掉（实测会话里 7 次后台构建 + 15 次轮询）。
    /// 用完后只禁用这三个工具，其它工具照常，模型可以继续修改并在交付时说明未验证。
    /// </summary>
    public int MaxVerifySteps { get; set; } = 30;

    /// <summary>
    /// 会话历史的消息条数兜底上限（默认 60，含系统提示）。超出后从最旧的消息开始丢弃；
    /// 主要防线仍是 <see cref="MaxContextTokens"/> 的摘要压缩。
    /// </summary>
    public int MaxHistoryMessages { get; set; } = 60;

    /// <summary>
    /// <c>run_command</c> 单次返回给模型的最大字符数（默认 50KB）。超出部分截断，
    /// 完整输出落盘到临时脚本目录并返回路径。
    /// </summary>
    public int MaxCommandOutputChars { get; set; } = 50 * 1024;

    /// <summary>
    /// 命令护栏模式（<c>run_command</c> 执行前的破坏性命令检查）：
    /// <c>off</c> 不检查、<c>warn</c> 只提示、<c>ask</c> 高危需确认（默认，非交互直接拒绝）、
    /// <c>block</c> 高危一律拒绝。文件写入有审批门与 /undo 快照，命令没有——这是命令侧的那道闸。
    /// </summary>
    public string CommandGuard { get; set; } = "ask";

    /// <summary>
    /// 子代理（<c>invoke_subagent</c>）未显式指定 maxSteps 时的默认工具调用步数上限（默认 10，服务器端夹取 1~50）。
    /// </summary>
    public int MaxSubagentSteps { get; set; } = 10;

    /// <summary>invoke_subagents 并行执行时同时运行的子代理上限（1~16）。</summary>
    public int MaxParallelSubagents { get; set; } = 4;

    /// <summary>
    /// 单个子代理的整体超时（秒，默认 300，夹取 10~3600）。到点后中断子代理，并用一次无工具的
    /// 短调用把已获得的阶段性结论收尾（避免几十秒的调研成果随超时一起丢掉）。
    /// 必须不小于 <see cref="TimeoutSeconds"/>：否则单次模型请求还在跑，子代理预算就先到期了。
    /// </summary>
    public int SubagentTimeoutSeconds { get; set; } = 300;

    /// <summary>
    /// 模型单价（键为模型名，大小写不敏感），单位：美元 / 百万 token。
    /// 配置后 /status 与每轮 [用量] 行会附带费用估算；未配置的模型只显示 token 数。
    /// </summary>
    public Dictionary<string, ModelPricing> ModelPricing { get; set; } = [];

    /// <summary>
    /// 会话历史累计上下文 **token** 阈值（默认 120000）。超过该值后自动把旧对话压缩为摘要
    /// （丢弃旧历史、只保留摘要 + 后续对话），防止上下文无限膨胀导致模型"延续旧任务"。
    /// 口径是 token：比较时用网关返回的 <c>prompt_tokens</c> 校准过的用量（<see cref="ContextCalibration"/>），
    /// 不是按字符累加的原始估算单位——后者对中文普遍高估 1.3–1.9 倍，直接比会让压缩提前好几倍。
    /// 0/负数 = 关闭自动压缩（仅靠消息条数截断）。
    /// </summary>
    public int MaxContextTokens { get; set; } = 120000;

    /// <summary>
    /// 会话费用上限（美元，<c>--max-budget-usd</c>）。0 或负数 = 不限制。
    /// 达到上限后：本轮立即停止、后续轮次不再发起模型请求（避免继续花钱）。
    /// 依赖 <see cref="ModelPricing"/>：未配置单价的模型无法计入，等于无法限制——
    /// 启动时会提示，且只对配置了价格的模型生效。
    /// </summary>
    public decimal MaxBudgetUsd { get; set; }

    /// <summary>
    /// 状态栏模板（每轮结束后显示在输入栏上方）。占位符见 <see cref="StatusLineFormatter"/>：
    /// <c>{model}</c> / <c>{context}</c> / <c>{todos}</c> / <c>{cost}</c> / <c>{session}</c> / <c>{dir}</c>；
    /// 留空用默认模板，写 <c>off</c> 关闭。<c>/statusline</c> 可在会话内临时覆盖。
    /// </summary>
    public string? StatusLine { get; set; }

    /// <summary>
    /// 工具钩子：在执行工具前（preToolUse，非零退出可阻断）或成功后（postToolUse）运行本地命令。
    /// 工具名与参数通过 AGENT_TOOL_NAME / AGENT_TOOL_ARGS / AGENT_TOOL_RESULT 环境变量传入。
    /// </summary>
    public List<ToolHookConfig> Hooks { get; set; } = [];

    /// <summary>网络请求（http_get / http_post / web_fetch / web_search）单次超时秒数，默认 30（夹取 1~300）。</summary>
    public int WebTimeoutSeconds { get; set; } = 30;

    /// <summary>
    /// 允许访问的域名（空 = 不限制）。条目写 example.com 即连同子域放行，也可写 *。
    /// 面向公网抓取时配合 <see cref="WebBlockedDomains"/> 收窄可访问范围。
    /// </summary>
    public string[] WebAllowedDomains { get; set; } = [];

    /// <summary>禁止访问的域名（优先于允许列表；写法同 <see cref="WebAllowedDomains"/>）。</summary>
    public string[] WebBlockedDomains { get; set; } = [];

    /// <summary>
    /// 是否拦截本地/私网地址（localhost、*.local、127/8、10/8、172.16/12、192.168/16 等）。
    /// 默认 false：本机常有本地网关/服务接口需要访问；只想抓公网时可设 true 防 SSRF。
    /// </summary>
    public bool WebBlockPrivateAddresses { get; set; }

    /// <summary>web_fetch 对同一 URL 的结果缓存分钟数（0 = 关闭），默认 15。</summary>
    public int WebCacheMinutes { get; set; } = 15;

    /// <summary>
    /// web_search 的搜索端点（SearXNG 兼容的 JSON 接口，如 <c>https://searx.example.com/search</c>）。
    /// 也可写含 <c>{query}</c> 占位符的模板；留空表示未配置——此时**不注册也不暴露 web_search 工具**
    /// （只保留 http_get / http_post / web_fetch），避免模型反复调用一个只会返回「搜索未配置」的工具。
    /// </summary>
    public string? WebSearchEndpoint { get; set; }

    /// <summary>
    /// web_search 的鉴权令牌所在的**环境变量名**（可选，如 <c>SEARX_API_KEY</c>）：
    /// 配置后启动时读取其值并以 <c>Authorization: Bearer …</c> 发送，避免把密钥写进配置文件。
    /// </summary>
    public string? WebSearchApiKeyEnv { get; set; }

    /// <summary>MCP 服务器列表（可配置多个，Agent 启动时自动连接并注册工具）。</summary>
    public List<McpServerConfig> McpServers { get; set; } = [];

    /// <summary>
    /// 额外的 MCP 配置文件（<c>--mcp-config</c>，可多个：文件路径或内联 JSON）。
    /// 在 appsettings/mcp.json 的合并结果之上按名字覆盖，后出现的优先；见 <see cref="McpConfigFile"/>。
    /// </summary>
    public List<string> McpConfigFiles { get; set; } = [];

    /// <summary>
    /// 严格 MCP 配置（<c>--strict-mcp-config</c>）：只使用 <see cref="McpConfigFiles"/>，
    /// 忽略 appsettings 的 <see cref="McpServers"/> 与状态目录下的持久化 mcp.json。
    /// </summary>
    public bool StrictMcpConfig { get; set; }

    /// <summary>
    /// 插件目录基线（<c>--plugin-dir</c>，可多个）：启用其中的 Claude Code 兼容插件
    /// （<c>.claude-plugin/plugin.json</c>，含 skills/commands/agents/hooks/mcp 组件）。
    /// 配置项恒为启用且优先于 <c>&lt;StateDir&gt;/plugins.json</c> 的持久化增量；见 <see cref="PluginManifest"/>。
    /// </summary>
    public List<string> PluginDirs { get; set; } = [];

    /// <summary>
    /// 要关闭的启发式提醒（按 <see cref="NudgeGate"/> 的 id 写，如 <c>["intent","todo"]</c>）。
    /// 默认空 = 全部开启。**安全类护栏不在可关闭范围内**（覆写缩短保护、危险命令护栏、
    /// 重复失败拦截）——点名关闭会被拒绝并提示，不会静默失效。
    /// <para>
    /// 关掉的只是「注入」，计数照常推进：重新打开后行为可预期，也不会拖累相邻提醒。
    /// 用 <c>/nudges</c> 看全部 id 与当前命中次数——命中率是判断某条启发式该删该调的**唯一依据**。
    /// </para>
    /// </summary>
    public string[] DisabledNudges { get; set; } = [];

    /// <summary>
    /// 跨轮目标（Goal）自动续行的最大轮数，默认 32（夹取 1~256）。
    /// 达到上限后目标以 <c>round-limit</c> 阻塞，需用户检查后 <c>/goal resume</c>。
    /// </summary>
    public int GoalMaxRounds { get; set; } = 32;

    /// <summary>
    /// 创建目标后是否立即启用自动续行（对应 <c>--goal-auto-continue</c>）。
    /// 默认 false：目标创建后保持未启用，必须由用户 <c>/goal resume</c> 才开始自动跑；
    /// 续聊/派生会话后无论此值如何都一律未启用（进程本地状态不持久化）。
    /// </summary>
    public bool GoalAutoContinue { get; set; }
}

/// <summary>模型单价（美元 / 百万 token），用于费用估算。</summary>
public sealed class ModelPricing
{
    /// <summary>普通输入（提示）token 单价。</summary>
    public decimal InputPerMillion { get; set; }

    /// <summary>输出（补全）token 单价。</summary>
    public decimal OutputPerMillion { get; set; }

    /// <summary>缓存命中的输入 token 单价；为 0 时按普通输入价计。</summary>
    public decimal CachedInputPerMillion { get; set; }
}

/// <summary>单个 MCP 服务器配置。</summary>
public sealed class McpServerConfig
{
    /// <summary>服务器名称（唯一，作为插件名）。</summary>
    public string Name { get; set; } = "";

    /// <summary>传输方式：http（HTTP/SSE 远程）或 stdio（本地子进程）。</summary>
    public McpTransportType Transport { get; set; } = McpTransportType.Http;

    /// <summary>HTTP 端点地址（Transport=Http 时使用）。</summary>
    public string? Endpoint { get; set; }

    /// <summary>stdio 启动命令（Transport=Stdio 时使用）。</summary>
    public string? Command { get; set; }

    /// <summary>stdio 可执行参数（可选）。</summary>
    public string[]? Arguments { get; set; }

    /// <summary>连接超时秒数。</summary>
    public double TimeoutSeconds { get; set; } = 30;

    /// <summary>额外请求头（HTTP 时可选，如认证）。</summary>
    public Dictionary<string, string>? Headers { get; set; }
}

/// <summary>MCP 传输方式。</summary>
public enum McpTransportType
{
    /// <summary>HTTP / Streamable HTTP（远程访问）。</summary>
    Http,

    /// <summary>标准输入输出（本地子进程）。</summary>
    Stdio,
}