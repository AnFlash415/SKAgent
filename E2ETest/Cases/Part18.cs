using System.Text;
using System.Text.Json;
using SKAgent;
using SKAgent.Core;
using SKAgent.Llm;
using SKAgent.Plugins;

// -----------------------------------------------------------------
// 离线用例：测试 3.286 – 3.361。
// 前五个（3.286 – 3.290）来自会话 20261124-161754（PDF → Word，项目目录里没有任何构建系统）：
//   3.286 验证密度只看调用名、不看结果 → 用 run_command 跑的构建不算验证（计数一路涨）；
//   3.287 写进 .agent-tmp 的脚手架被算成「改了用户代码」→ 32 次写入、0 个项目文件；
//   3.288 项目根本验证不了时仍强制「只开放验证类工具一轮」→ 那一轮工具表是空的；
//   3.289 「这一轮只开放 X」只是请求里的一句话，执行侧没有任何核对；
//   3.290 失败的写操作被算成「改了一处」（edit_file 整批拒绝时文件一字未动）。
// 后三个（3.291 – 3.293）是同一缺陷类在其它消费点的排查结果：
//   3.291 轮末推荐把被拦下 / 写在临时目录的调用算成「写了」→ 催着重跑一次没必要的构建；
//   3.292 子代理的「强制收尾（禁用工具）」只在请求里说，执行侧照样跑；
//   3.293 只读 / 计划模式下收尾的「落盘轮」「只写轮」拼出空表，白烧一次请求。
// 3.298 – 3.300 来自会话 20261125-142447（PDF → Word 表单位置还原）：
//   3.298 `py a.py; py b.py` 在 cmd 下把 `;` 吃进文件名，报错像「路径不存在」，模型从此不敢组合命令；
//   3.299 request/header 只记原始估算单位，复盘时没法跟 token 阈值比；
//   3.300 同一根因的消费侧：/context 与 /status 把估算单位直接跟 token 阈值拼成百分比。
// 3.294 / 3.295 来自会话 20261125-095500（同一场）：
//   3.294 同一次调用的 tool_call / tool_result 两行插件名不一致；
//   3.295 系统提示里没有工作目录，模型只好调 get_base_path 去问；
//   3.296 同一调用一轮跑 21 次、累计 213K 字符，现有的「同结果」「连续链」两条规则都没触发；
//   3.297 关终端窗口时 DisposeAsync 不执行，.agent-tmp 留下 22 个文件。
// 3.301 – 3.306 来自会话 20261126-135729（PDF → Word，148 步）：
//   3.301 list_files 的每个汉字都被写成 \uXXXX，一次返回 58% 是转义噪声（list_skills 同病）；
//   3.302 跨项目索引把 44 个临时脚本登记成「产出」，真正的成品被挤掉；
//   3.303 空参数失败的诊断自相矛盾：「一个参数都没传」+「多半是内容过长」并列出现；
//   3.304 内联 Python 读 GBK 文件失败，被误诊成「引号被 shell 吃掉」（编码规则排在引用规则之后）；
//   3.305 被拦下的命令里带 `>` / `|` 时，模型以为前半段照跑、去读了根本不存在的文件；
//   3.306 收尾沉淀提醒只认 present，成品写到项目外（copy_file）时一次都没触发。
// 3.307 / 3.308 同来自 20261126-214748：
//   3.307 脚本直接写出的成品不进跨项目索引（只认文件工具的写入）；
//   3.308 `dir 某个文件` 被指向 list_files，对文件只会回「不能当目录用」。
// 3.309 – 3.311 来自会话 20261127-082058（PDF → Word）与 20261127-115600（客户公池功能）：
//   3.309 副作用提示只看命中的那一段 → 重定向在另一段时漏说「整条没执行」；
//   3.310 findstr 的 /C:"…" 搜索词被丢掉 → 文件路径顶替成 grep 的 pattern；
//   3.311 建议行给相对 target、末尾又叫换目录 → 模型只跟第一条，解析成「目标不存在」。
//   3.312 重定向建议的参数名不是工具真实形参（list_files(path=) → 静默列错目录）；
//   3.313 二进制文件的先读后写：read_file / strings 不记账 → copy_file 覆盖被拒，模型只好写脚本绕过。
//   3.316 wait_command 一口气等到超时，执行中消息要等它结束才注入 → 用户的话白等 18 分钟。
//   3.317 – 3.319 同一根因的前台版本：run_command / run_tool / run_build 在前台跑时同样插不进话，
//      用户开口即把进程整体转后台（不杀、不重跑），wait_command 拿到的仍是原来的完整结果。
// 3.320 – 3.322 来自会话 20261128-091837（U 盘提速分析）：
//   3.320 二进制按「出现一个 NUL」判 → 含 1.9% U+0000 的正常文本被 read_file / grep 同时拒之门外；
//   3.321 系统提示没有当前时间 → 交付报告把知识条目的时间戳当成「今天」，日期写错一天；
//   3.322 PowerShell 的 `\$` 被当成命令名，报错与「命令不存在」同形 → 建议去 where 找一个不存在的命令。
// 3.323 – 3.328 来自会话 20261130-143547（PDF 批量签字），都是「程序知道事实、却答了相反的结论」：
//   3.323 Python 运行期异常（缺依赖 / API 改名）被答成「引号被 shell 吃掉」，模型只改命令写法；
//   3.324 整篇读计数不认文件版本 → 每次读前都被脚本重新生成的日志，第 4 次读被拒且理由不成立；
//   3.325 `dir /o:d`（比新旧）被重定向成只有名字的 list_files → 问题没有工具能回答；
//   3.326 present 把「目录」说成「不存在」，且显式清单漏列本轮改动时一声不吭（回复却宣称全交付）；
//   3.327 命令护栏的拒执被算进「不同调用接连失败」→ 正常推进的轮次被劝「换思路」；
//   3.328 脚本名撞标准库（circular import）与 WinRT 类型未预加载，都只给出泛泛的改代码建议。
// 3.329 – 3.334 来自会话 20261201-095607（PPT 封面 / 5 轮 · 231 次工具调用），同一根因的延续：
//   3.329 清理命令把结果日志一起删了 → 退出码 0 的命令静默变成「（无输出）」；
//   3.330 Python PermissionError（文件被 wpp.exe 锁着）被答成「代码本身写错」；
//   3.331 `ImportError … same name as the standard library module` 没走「脚本名撞库」；
//   3.332 `'NoneType' object has no attribute` 被答成「库版本改名」，真因是调用返回了 None；
//   3.333 read_skill 不告诉技能目录 → 模型去项目里找 pptx 的 scripts/validate.py；
//   3.334 UnicodeEncodeError 只提「写文件」，实际是 print 到控制台（需要 PYTHONIOENCODING）。
// 3.335 – 3.339 来自会话 20261202-095642（华铭 ERP 客户跟进 / 公海，5 轮 · 231 次调用）：
//   3.335 vuedx 的 `file:line:col - error 2741:` 一条都没解析，失败构建只回 suggestion 尾巴；
//   3.336 `npm run build 2>&1 | tail -40` 被当「脚本名后带参数」放行，cmd 下管道劈开、构建没跑；
//   3.337 todo_mark 的 target 抄了提示里的序号（「12. 前端构建验证」），清单内容本身不带序号；
//   3.338 上面那条没跑起来的命令被压缩摘要记成「构建失败」，suggestion 尾巴还顶替了错误详情；
//   3.339 日志里 grep `error TS` 零命中，拿到的却是「换 file_outline / glob」这条无效建议。
// 3.340 – 3.343 来自会话 20261202-134147（党建海报 / 4 轮 · 183 步 · 5.16M 输入 token）：
//   3.340 图片 / @session / @文件 只接在轮首输入上 → 执行中发的图与 -p 的图都只剩裸路径；
//   3.341 目录里没有构建系统，验证提醒仍点名 run_build / run_tests（劝一条不存在的路）；
//   3.342 `py … > fin.log 2>&1` 失败时只回「（无输出）」，不指向重定向文件；
//   3.343 `cv::findDecoder … imread_(…)` 被 NoneType 规则答成「检查路径 / 匹配条件」。
// 3.344 – 3.346 来自会话 20261203-085848（党建海报 / 5 轮 · 220 次调用 · 11.87M 输入 token）：
//   3.344 present 接受临时目录里的文件当交付物，重启后（TempDirCleanup）用户拿到的是失效路径；
//   3.345 同一根因的读侧：临时目录里的文件没了，只回「路径不存在 + 相近名」，不说目录会被清空；
//   3.346 `dir /b X && py final_check.py` 被拦时只解释 dir 段，验证那半段其实也没跑。
// 3.355 / 3.356 来自会话 20261204-151645（压力表说明书整理 / 77 步 · 29 个临时 OCR 脚本）：
//   图片输入只挂在用户消息上，模型自己「打开」图片没有任何工具 → 它只能写 OCR / ASCII 网格脚本
//   间接看图，系统提示还用「图片属于二进制、用 strings」帮倒忙。
//   3.355 `view_image` 的判定全在程序侧（扩展名 + 文件头 + 大小 + 张数），并复用文件工具的访问边界；
//   3.356 工具结果通道是纯文本，图片必须由宿主在批结束后追加为一条多模态消息（线上 image_url）；
//   3.357 同一会话 77 步 / 83 次调用、0 次 show_intent：失败识别（3.354）与看图（3.355）都修好之后，
//         仍缺一条按**整轮步数**触发的计划闸门——写临时脚本会清零侦察计数、又不动项目写入计数。
// 3.347 来自会话 20261203-105945（百度离线 SDK / flutter build）：
//   子进程 GBK/UTF-8 混排 → 明细带替换符与制表线，宽度按 1 列算、终端按 2 列渲染 →
//   \r 刷新行溢出折行，一次 95 秒构建在滚动区堆了近 30 行残影（3.347）；
//   构建器专有开关没有出口（run_build 只认 platform/configuration）→ 模型去改 android/app/build.gradle，
//   还把 Gradle 的 verbose 调试开关留在里面（3.348）；
//   gradlew 报「JAVA_HOME is not set」，模型用 wmic 猜 Android Studio 的 jre 再逐条命令写死 →
//   JDK / Android SDK 由程序按环境变量 + PATH + 各安装器默认布局探到，构建子进程自动补齐（3.349）。
// 共同点：程序算出的结论与事实相反时，模型收到的是自相矛盾的指令——
// 所以修法都是「用程序已经知道的事实替换启发式猜测」，而不是再加一句提醒。
// -----------------------------------------------------------------
partial class Program
{
    static void Part18(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        _ = cmdArgs; _ = onlyChat; _ = root; _ = skillsDir;
        if (!onlyPlugin && onlyChat) return;   // 只有对话模式时不跑

        TestVerifyDensity286();
        TestTempDirWrites287();
        TestVerificationAvailability288();
        TestToolOfferGuard289();
        TestFailedWrite290();
        TestProjectWritePredicate291();
        TestSubagentOfferGate292().GetAwaiter().GetResult();
        TestTightenedTools293();
        TestPersistedIdentity294();
        TestWorkingDirectorySection295();
        TestCumulativeRepeat296();
        TestTempDirCleanup297();
        TestSemicolonSeparator298();
        TestCalibratedTokens299();
        TestCalibratedContextDisplay300();
        TestJsonChineseUnescaped301();
        TestIndexTempArtifacts302();
        TestEmptyArgsAdvice303();
        TestEncodingHintOrder304();
        TestBlockedCommandSideEffect305();
        TestKnowledgeDeliveryTrigger306();
        TestScriptDeliverables307();
        TestListFileTarget308();
        TestWholeCommandSideEffect309();
        TestFindstrPatterns310();
        TestWorkdirAbsoluteTarget311();
        TestRedirectAdviceParams312();
        TestBinaryReadBeforeWrite313();
        TestLargeFileAdvice314();
        TestWaitCommandLifetime315();
        TestWaitCommandYield316();
        TestForegroundCommandAdopt317();
        TestForegroundToolAdopt318();
        TestForegroundBuildAdopt319();
        TestBinaryRatioJudgement320();
        TestCurrentTimeSection321();
        TestEscapedPowerShellDollar322();
        TestPythonRuntimeError323();
        TestWholeReadVersion324();
        TestListFilesDetailSort325();
        TestPresentDirectoryAndOmission326();
        TestRedirectNotMindset327();
        TestCircularImportAndWinRt328();
        TestCommandOutputSurvivesLogDeletion329();
        TestPermissionErrorAdvice330();
        TestStdlibShadowImportError331();
        TestNoneTypeAttribute332();
        TestReadSkillDirectory333();
        TestConsoleEncodeAdvice334();
        TestVuedxDiagnostics335();
        TestPipeFilterRedirect336();
        TestTodoOrdinalPrefix337();
        TestBuildStateNotExecuted338();
        TestGrepLogHint339();
        TestInputEnrichment340();
        TestVerifyWordingNoBuild341();
        TestRedirectEmptyOutput342();
        TestOpenCvNonAsciiPath343();
        TestPresentTempDeliverable344();
        TestPathMissingTempNote345();
        TestCompoundCommandUnrun346();
        TestLiveDetailWidth347();
        TestBuildExtraArgs348();
        TestBuildToolchainEnv349();
        TestAnchoredErrorSection350();
        TestMassKillGuard351();
        TestLintAdvisoryOnly352();
        TestWriteRoundKeepsReads353();
        TestPackageLauncherAdvice354();
        TestViewImageValidation355();
        TestViewImageDelivery356();
        TestLongTurnIntent357();
        TestDartDashDiagnostics358();
        TestGuardAdviceFromResult359();
        TestVerificationNotBlocked360();
        TestUserActionFailure361();
    }

    static void TestCalibratedContextDisplay300()
    {
        Console.WriteLine("【测试 3.300】/context 与 /status 的用量与阈值同口径（校准后 token）");

        // 与 3.299 同一个根因：压缩阈值比的是校准后的 token，而 /context 把原始估算单位
        // 直接和它比。会话 20261125-142447 末步 153,886 单位 / 120,000 阈值 —— 旧显示
        // 「128% 已超限」，读者会以为压缩没生效；校准后其实约 86K = 72%，不压是对的。
        var calibration = new ContextCalibration();
        var segments = new List<ContextReport.Segment>
        {
            new("系统提示", 40_000), new("工具定义", 20_000), new("对话消息", 93_886),
        };
        var raw = new ContextReport.Report(segments, 120_000, 12);

        // ① 没样本：原样返回，标题与上限都标注「估算单位」
        var uncalibrated = AgentService.ApplyCalibration(raw, calibration, "m300");
        var text300 = ContextReport.Format(uncalibrated);
        var okNoSample = !uncalibrated.Calibrated
            && ReferenceEquals(uncalibrated, raw)
            && text300.Contains("估算单位")
            && text300.Contains("120,000 单位")
            && uncalibrated.Used == 153_886;
        Console.WriteLine($"  无样本时保持估算口径: {(okNoSample ? "OK" : "FAIL")}");

        // ② 有样本（153,886 单位 → 86,000 token）：各分段等比折算，合计与阈值同口径
        var accepted = calibration.Observe("m300", 153_886, 86_000);
        var calibrated = AgentService.ApplyCalibration(raw, calibration, "m300");
        var textCalibrated = ContextReport.Format(calibrated);
        var okScaled = accepted
            && calibrated.Calibrated
            && calibrated.Used == 86_000
            && calibrated.Segments.Count == segments.Count
            && calibrated.Segments[0].Name == "系统提示"
            && calibrated.Segments[0].Units < segments[0].Units
            && calibrated.Segments.Sum(s => s.Units) == calibrated.Used;
        Console.WriteLine($"  各分段等比折算且合计与阈值同口径: {(okScaled ? "OK" : "FAIL")}");

        // ③ 渲染：标题改用 token，上限行不再写「单位」
        var okRender = textCalibrated.Contains("prompt_tokens 校准")
            && textCalibrated.Contains("120,000 token")
            && !textCalibrated.Contains("120,000 单位")
            && textCalibrated.Contains("71.7%")   // 86,000 / 120,000
            && textCalibrated.Split('\n').Skip(1).All(l => l.StartsWith("  - ", StringComparison.Ordinal));
        Console.WriteLine($"  标题与上限行同步改口径: {(okRender ? "OK" : "FAIL")}");

        // ④ 换模型时比值不适用：校准器按模型隔离，不能拿 A 的比值折算 B 的估算
        var otherModel = AgentService.ApplyCalibration(raw, calibration, "另一个模型");
        var okModelIsolated = !otherModel.Calibrated && otherModel.Used == 153_886;
        Console.WriteLine($"  换模型不套用旧比值: {(okModelIsolated ? "OK" : "FAIL")}");

        // ⑤ 单行用量描述同步：/status、/compact 与轮末提示共用
        var usageRaw = new AgentService.ContextUsage(153_886, 120_000, 12);
        var usageCal = new AgentService.ContextUsage(86_000, 120_000, 12, Calibrated: true);
        var okUsageLine = AgentService.FormatContextUsage(usageRaw).Contains("单位")
            && AgentService.FormatContextUsage(usageCal).Contains("token")
            && AgentService.FormatContextUsage(usageCal).Contains("71.7%")
            && StatusLineFormatter.FormatContext(new AgentService.ContextUsage(86_000, 0, 3, true)) == "86,000 token"
            && StatusLineFormatter.FormatContext(new AgentService.ContextUsage(86_000, 0, 3)) == "86,000 单位";
        Console.WriteLine($"  单行描述与状态栏同步改口径: {(okUsageLine ? "OK" : "FAIL")}");

        var ok300 = okNoSample && okScaled && okRender && okModelIsolated && okUsageLine;
        Console.WriteLine($"  【测试 3.300】{(ok300 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestVerifyDensity286()
    {
        Console.WriteLine("【测试 3.286】验证密度按结果判定：run_command 跑的构建算验证");

        static ToolFailure.ToolOutcome Judge286(string name, string? command, string? result)
            => ToolFailure.Judge(name, result, command);

        // ① 与「验证过期」同一口径：命令形态的构建（含后台 + wait_command）就是一次验证
        var okCommandVerify =
            VerifyStaleness.Classify("run_command", "npm run build",
                Judge286("run_command", "npm run build", "退出码: 0\n（构建输出）")) == VerificationVerdict.Verified
            && VerifyStaleness.Classify("run_command", "dotnet test",
                Judge286("run_command", "dotnet test", "退出码: 0\n（测试输出）")) == VerificationVerdict.Verified
            && VerifyStaleness.Classify("wait_command", "npm run build:prod",
                Judge286("wait_command", "npm run build:prod", "退出码: 0\nPID 88 已结束（耗时 9.1s）")) == VerificationVerdict.Verified
            // 失败的构建不算验证：失败恰恰是需要继续修的信号
            && VerifyStaleness.Classify("run_command", "npm run build",
                Judge286("run_command", "npm run build", "退出码: 1\n（编译错误）")) == VerificationVerdict.None
            // 后台启动本身没有结论（还在跑）
            && VerifyStaleness.Classify("run_command", "npm run build",
                Judge286("run_command", "npm run build", "已在后台启动（PID 88）。\n命令: npm run build")) == VerificationVerdict.None
            // ② 不是构建形态的命令仍不算：一句 `dir` 成功不能把计数清零
            && VerifyStaleness.Classify("run_command", "dir",
                Judge286("run_command", "dir", "退出码: 0\n（文件列表）")) == VerificationVerdict.None
            && VerifyStaleness.Classify("run_command", "node check.js",
                Judge286("run_command", "node check.js", "退出码: 0\nOK")) == VerificationVerdict.None
            && VerifyStaleness.Classify("run_command", "npm run dev",
                Judge286("run_command", "npm run dev", "退出码: 0\n（服务已起）")) == VerificationVerdict.None;
        Console.WriteLine($"  run_command 的构建算验证、其它命令不算: {(okCommandVerify ? "OK" : "FAIL")}");

        // ③ 步数预算仍按工具名分（run_build / run_tests / run_lint 才是独立预算的内含），
        //    两套口径刻意解耦：预算管「跑了几次」，密度管「验证过没有」。
        var okBudgets = StepBudget.IsVerificationTool("run_build")
            && StepBudget.IsVerificationTool("run_tests")
            && StepBudget.IsVerificationTool("run_lint")
            && !StepBudget.IsVerificationTool("run_command")
            && !StepBudget.IsVerificationTool("read_file");
        Console.WriteLine($"  步数预算仍只认三个构建类工具: {(okBudgets ? "OK" : "FAIL")}");

        // ④ 计数推进：验证过就清零，否则累加（调用方据此维护「自上次验证以来改了几处」）
        var okAdvance = VerifyStaleness.Advance(5, VerificationVerdict.Verified) == 0
            && VerifyStaleness.Advance(5, VerificationVerdict.Write) == 6
            && VerifyStaleness.Advance(0, VerificationVerdict.None) == 0;
        Console.WriteLine($"  验证清零 / 改动累加: {(okAdvance ? "OK" : "FAIL")}");

        var ok286 = okCommandVerify && okBudgets && okAdvance;
        Console.WriteLine($"  【测试 3.286】{(ok286 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestTempDirWrites287()
    {
        Console.WriteLine("【测试 3.287】写在临时脚本目录里的脚手架不算「改了用户代码」");

        var root = Path.Combine(Path.GetTempPath(), "skagent-e2e-287-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(root);
            static Dictionary<string, object?> Args287(string key, string value)
                => new(StringComparer.OrdinalIgnoreCase) { [key] = value };

            // ① 相对路径按项目根解析：.agent-tmp/** 命中，项目内其它文件不命中
            var okRelative =
                VerifyReminder.IsTempScopedWrite("write_file", Args287("path", ".agent-tmp/check.js"), root, ".agent-tmp")
                && VerifyReminder.IsTempScopedWrite("write_file", Args287("path", ".agent-tmp/sub/deep/probe.py"), root, ".agent-tmp")
                && !VerifyReminder.IsTempScopedWrite("write_file", Args287("path", "src/a.cs"), root, ".agent-tmp")
                // 前缀相近但不是该目录（.agent-tmp2）不能误伤
                && !VerifyReminder.IsTempScopedWrite("write_file", Args287("path", ".agent-tmp2/x.js"), root, ".agent-tmp");
            Console.WriteLine($"  相对路径按项目根解析: {(okRelative ? "OK" : "FAIL")}");

            // ② 绝对路径、Windows 反斜杠、大小写（Win 上不敏感）都要认
            var absInside = Path.Combine(root, ".agent-tmp", "probe.cs");
            var absOutside = Path.Combine(root, "src", "a.cs");
            var okAbsolute =
                VerifyReminder.IsTempScopedWrite("write_file", Args287("path", absInside), root, ".agent-tmp")
                && !VerifyReminder.IsTempScopedWrite("write_file", Args287("path", absOutside), root, ".agent-tmp")
                && VerifyReminder.IsTempScopedWrite("write_file", Args287("path", ".AGENT-TMP/Up.js"), root, ".agent-tmp");
            Console.WriteLine($"  绝对路径 / 反斜杠 / 大小写: {(okAbsolute ? "OK" : "FAIL")}");

            // ③ 各写类工具的目标键不同：copy_file 看 destination（source 只读），
            //    replace_in_files 没有单一目标 → 不享受豁免（宁可多算）
            var okPerTool =
                VerifyReminder.IsTempScopedWrite("copy_file",
                    Args287("destination", ".agent-tmp/out.txt"), root, ".agent-tmp")
                // source 在临时目录、destination 在项目里：写的是项目 → 不算临时
                && !VerifyReminder.IsTempScopedWrite("copy_file",
                    new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["source"] = ".agent-tmp/a.txt", ["destination"] = "src/a.txt",
                    }, root, ".agent-tmp")
                && !VerifyReminder.IsTempScopedWrite("replace_in_files",
                    Args287("path", ".agent-tmp"), root, ".agent-tmp");
            Console.WriteLine($"  copy_file/replace_in_files 的目标口径: {(okPerTool ? "OK" : "FAIL")}");

            // ④ 非写类工具永远不算；自定义临时目录名跟着配置走
            var okMisc =
                !VerifyReminder.IsTempScopedWrite("read_file", Args287("path", ".agent-tmp/x.js"), root, ".agent-tmp")
                && VerifyReminder.IsTempScopedWrite("write_file", Args287("path", ".scratch/x.js"), root, ".scratch")
                && !VerifyReminder.IsTempScopedWrite("write_file", Args287("path", ".agent-tmp/x.js"), root, ".scratch")
                // 白名单里的定界：目录自身（不以分隔符结尾）不算「在其内部」
                && !VerifyReminder.IsTempScopedWrite("write_file", Args287("path", ".agent-tmp"), root, ".agent-tmp");
            Console.WriteLine($"  非写类 / 自定义临时目录名: {(okMisc ? "OK" : "FAIL")}");

            // ⑤ 参数缺失或取不到路径时按「不是临时目录」处理（宁可多算，不漏记真实改动）
            var okMissing = !VerifyReminder.IsTempScopedWrite("write_file", null, root, ".agent-tmp")
                && !VerifyReminder.IsTempScopedWrite("write_file", Args287("path", "x.cs"), null, ".agent-tmp")
                && !VerifyReminder.IsTempScopedWrite("write_file", Args287("path", "x.cs"), root, "  ");
            Console.WriteLine($"  拿不到参数/根目录时保守处理: {(okMissing ? "OK" : "FAIL")}");

            var ok287 = okRelative && okAbsolute && okPerTool && okMisc && okMissing;
            Console.WriteLine($"  【测试 3.287】{(ok287 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    static void TestVerificationAvailability288()
    {
        Console.WriteLine("【测试 3.288】项目里没有可跑的构建/测试时不收紧工具集");

        var empty = Path.Combine(Path.GetTempPath(), "skagent-e2e-288-empty-" + Guid.NewGuid().ToString("N")[..8]);
        var npmDocs = Path.Combine(Path.GetTempPath(), "skagent-e2e-288-npm-" + Guid.NewGuid().ToString("N")[..8]);
        var npmBuild = Path.Combine(Path.GetTempPath(), "skagent-e2e-288-build-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(empty);
            Directory.CreateDirectory(npmDocs);
            Directory.CreateDirectory(npmBuild);
            // 只有 package.json、没有 scripts：npm 项目但跑不了构建
            File.WriteAllText(Path.Combine(npmDocs, "package.json"),
                """{"name":"docs-only","version":"1.0.0","dependencies":{}}""");
            File.WriteAllText(Path.Combine(npmBuild, "package.json"),
                """{"name":"app","version":"1.0.0","scripts":{"build":"vite build"}}""");

            // ① 判定：空目录与「有 package.json 但没 build 脚本」都算验证不了
            var okDetect = !BuildPlugin.HasRunnableVerification(empty)
                && !BuildPlugin.HasRunnableVerification(npmDocs)
                && BuildPlugin.HasRunnableVerification(npmBuild);
            Console.WriteLine($"  空目录 / 无 build 脚本 / 有 build 脚本: {(okDetect ? "OK" : "FAIL")}");

            // ② 越过硬阈值时：验证得了才收紧，验证不了就不收紧（计数照样保留，下一轮还会判断）
            var okForce = VerifyReminder.ShouldForceVerify(VerifyReminder.HardThreshold, verificationAvailable: true)
                && !VerifyReminder.ShouldForceVerify(VerifyReminder.HardThreshold, verificationAvailable: false)
                && !VerifyReminder.ShouldForceVerify(VerifyReminder.HardThreshold - 1, verificationAvailable: true);
            Console.WriteLine($"  硬阈值只在验证得了时才收紧: {(okForce ? "OK" : "FAIL")}");

            // ③ 第 3 档文案必须改口：不能再说「下一步只开放验证类工具」（那是程序说到做不到的话）
            var forced = VerifyReminder.Format(VerifyReminder.HardThreshold * 3);
            var degraded = VerifyReminder.Format(VerifyReminder.HardThreshold * 3, verificationAvailable: false);
            var okDegradedText = degraded != forced
                && degraded.Contains("不会为此收紧工具集", StringComparison.Ordinal)
                && !degraded.Contains("只开放验证类工具", StringComparison.Ordinal)
                // 降级后仍要点出可执行的动作，不是撒手不管
                && degraded.Contains("run_command", StringComparison.Ordinal)
                && degraded.Contains("尚未验证", StringComparison.Ordinal)
                // 每一档都必须能被压缩识别为「系统注入」
                && AgentService.IsInjectedPrompt(forced)
                && AgentService.IsInjectedPrompt(degraded)
                // HintFor 透传同一开关
                && VerifyReminder.HintFor(VerifyReminder.HardThreshold * 3, -1, verificationAvailable: false)
                    is { } viaHint && viaHint == degraded;
            Console.WriteLine($"  无可执行验证时文案不谎称收紧工具集: {(okDegradedText ? "OK" : "FAIL")}");

            var line = VerifyReminder.ConsoleLine(VerifyReminder.HardThreshold * 3, verificationAvailable: false);
            var okConsole = line.Contains("未收紧工具集", StringComparison.Ordinal)
                && !line.Contains("已只开放", StringComparison.Ordinal)
                && VerifyReminder.ConsoleLine(VerifyReminder.HardThreshold * 3).Contains("已只开放", StringComparison.Ordinal);
            Console.WriteLine($"  终端提示同样区分「未收紧」: {(okConsole ? "OK" : "FAIL")}");

            var ok288 = okDetect && okForce && okDegradedText && okConsole;
            Console.WriteLine($"  【测试 3.288】{(ok288 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            foreach (var dir in new[] { empty, npmDocs, npmBuild })
                try { Directory.Delete(dir, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    static void TestToolOfferGuard289()
    {
        Console.WriteLine("【测试 3.289】工具集收紧在执行侧生效（本轮没下发的就不执行）");

        static List<ToolFunction> Fns(params string[] names)
            => [.. names.Select(n => ToolFunction.Create(n, "test", (_, _) => ValueTask.FromResult<object?>("ok")))];

        // ① Offered：null = 不限制（整个工具表都下发了）；空集 = 一个都没开放
        var full = ToolOfferGuard.Offered(Fns("run_build", "run_tests", "read_file"));
        var none = ToolOfferGuard.Offered(Fns());
        var okOffered = ToolOfferGuard.Offered(null) is null
            && full is { Count: 3 }
            && none is { Count: 0 };
        Console.WriteLine($"  null=不限制、空集=全禁用: {(okOffered ? "OK" : "FAIL")}");

        // ② null 放行一切；空集拒绝一切并说明「下一轮恢复完整工具集」
        var okUnrestricted = ToolOfferGuard.Denial("write_file", null) is null
            && ToolOfferGuard.Denial("anything_at_all", null) is null;
        var noneDenial = ToolOfferGuard.Denial("run_command", none);
        var okNone = noneDenial is not null
            && noneDenial.StartsWith(ToolOfferGuard.FailurePrefix, StringComparison.Ordinal)
            && noneDenial.Contains("run_command", StringComparison.Ordinal)
            && noneDenial.Contains("下一轮", StringComparison.Ordinal);
        Console.WriteLine($"  不限制放行 / 全禁用拒绝: {(okUnrestricted && okNone ? "OK" : "FAIL")}");

        // ③ 部分开放：放行开放项，拒绝其余并列出可用的那几个
        var partial = ToolOfferGuard.Offered(Fns("run_build", "run_tests"));
        var allowDenial = ToolOfferGuard.Denial("run_build", partial);
        var listedDenial = ToolOfferGuard.Denial("write_file", partial);
        var okPartial = allowDenial is null
            && listedDenial is not null
            && listedDenial.Contains("run_build", StringComparison.Ordinal)
            && listedDenial.Contains("run_tests", StringComparison.Ordinal)
            && !listedDenial.Contains("read_file", StringComparison.Ordinal);
        Console.WriteLine($"  部分开放：列可用项、拒其它: {(okPartial ? "OK" : "FAIL")}");

        // ④ 调用名的几种写法：裸函数名是常态；大小写不敏感；模型偶尔把「插件.函数」整个塞进函数名
        //    （见 ToolNameResolver ①）也要认；插件前缀写错时无法判断是哪个插件 → 保守拒绝，
        //    与「宁可多拦一次、不要执行一个没下发的工具」一致。
        var okNormalize = ToolOfferGuard.Denial("run_build", full) is null
            && ToolOfferGuard.Denial("RUN_BUILD", full) is null
            && ToolOfferGuard.Denial("BuildPlugin.run_build", full) is null
            && ToolOfferGuard.Denial("BuildPlugin-write_file", partial) is not null
            && ToolOfferGuard.Denial(null, partial) is not null
            && ToolOfferGuard.Denial("", partial) is not null
            // 空集时任何写法都拒绝（这一轮连一个工具都没开放）
            && ToolOfferGuard.Denial("BuildPlugin.run_build", none) is not null;
        Console.WriteLine($"  调用名归一（大小写/插件.函数）: {(okNormalize ? "OK" : "FAIL")}");

        // ⑤ 拒绝文案必须被 ToolFailure 认成失败：否则「没执行」在 /stats、失败护栏、isError
        //    三处都会被当成成功（与 3.194 里 lint 失败漏登记同源）
        var okFailure = ToolFailure.IsFailure("run_command", noneDenial)
            && ToolFailure.Judge("run_command", listedDenial) == ToolFailure.ToolOutcome.Failure
            // 不能误伤：正常工具结果里提到「本轮未开放」四个字不算失败（只认首行前缀）
            && !ToolFailure.IsFailure("read_file", "说明：本轮未开放该工具是程序的行为，不是失败。");
        Console.WriteLine($"  拒绝文案登记为工具失败: {(okFailure ? "OK" : "FAIL")}");

        // ⑥ 大量工具时只列前 10 个，避免把提示淹掉
        var many = ToolOfferGuard.Offered(Fns(
            [.. Enumerable.Range(0, 25).Select(i => $"tool_{i:00}")]));
        var manyDenial = ToolOfferGuard.Denial("write_file", many)!;
        var okCapped = manyDenial.Contains("等 25 个", StringComparison.Ordinal)
            && manyDenial.Split(" / ").Length == 10;
        Console.WriteLine($"  只列前 10 个并报总数: {(okCapped ? "OK" : "FAIL")}");

        var ok289 = okOffered && okUnrestricted && okNone && okPartial && okNormalize && okFailure && okCapped;
        Console.WriteLine($"  【测试 3.289】{(ok289 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestFailedWrite290()
    {
        Console.WriteLine("【测试 3.290】失败的写操作不算「改了一处」");

        static ToolFailure.ToolOutcome Judge290(string name, string? result)
            => ToolFailure.Judge(name, result);

        // ① edit_file 整批拒绝：文件一字未动 → 既不是 Write，也不让「验证过期」+1
        var rejected = "编辑未应用（整批拒绝，文件未修改）: oldText 在文件中不唯一（出现 2 次）。";
        var okRejected = ToolFailure.IsFailure("edit_file", rejected)
            && VerifyStaleness.Classify("edit_file", null, Judge290("edit_file", rejected)) == VerificationVerdict.None
            && VerifyStaleness.Advance(0, VerifyStaleness.Classify("edit_file", null, Judge290("edit_file", rejected))) == 0;
        Console.WriteLine($"  整批拒绝的编辑不算改动: {(okRejected ? "OK" : "FAIL")}");

        // ② 其它写类工具的失败形态（后写拒绝 / 路径无效 / 复制未执行）
        var okOtherFailures =
            VerifyStaleness.Classify("write_file", null,
                Judge290("write_file", "写入被拒绝：审批模式为 deny。")) == VerificationVerdict.None
            && VerifyStaleness.Classify("write_file", null,
                Judge290("write_file", "写入被拦下：内容比原文件短很多。")) == VerificationVerdict.None
            && VerifyStaleness.Classify("append_file", null,
                Judge290("append_file", "文件不存在: src/none.cs")) == VerificationVerdict.None
            && VerifyStaleness.Classify("copy_file", null,
                Judge290("copy_file", "复制未执行：目标已存在且 overwrite=false。")) == VerificationVerdict.None
            && VerifyStaleness.Classify("replace_in_files", null,
                Judge290("replace_in_files", "正则无效: (未闭合")) == VerificationVerdict.None;
        Console.WriteLine($"  其它写类工具的失败形态同样不算: {(okOtherFailures ? "OK" : "FAIL")}");

        // ③ 成功的写照常计数。「未产生变化」是例外：文件一个字节都没动，不该算改过
        //    （会话 20261202-095642 第 32 步 oldText 与 newText 相同，一次什么都没做的编辑
        //     却推高了 verify_density；3.338 起按「零变化 → None」判定）。
        var okStillCounts =
            VerifyStaleness.Classify("edit_file", null, Judge290("edit_file", "编辑完成: src/a.cs")) == VerificationVerdict.Write
            && VerifyStaleness.Classify("write_file", null, Judge290("write_file", "已写入: a.txt")) == VerificationVerdict.Write
            && VerifyStaleness.Classify("delete_file", null, Judge290("delete_file", "已删除: a.txt")) == VerificationVerdict.Write
            && VerifyStaleness.Classify("notebook_edit", null, Judge290("notebook_edit", "已替换单元格 2")) == VerificationVerdict.Write
            && VerifyStaleness.Classify("edit_file", null, Judge290("edit_file", "未产生变化: a.txt（新内容与原文相同）"),
                "未产生变化: a.txt（新内容与原文相同）") == VerificationVerdict.None
            && VerifyStaleness.Classify("write_file", null, Judge290("write_file", "未产生变化: a.txt（新内容与原文相同）"),
                "未产生变化: a.txt（新内容与原文相同）") == VerificationVerdict.None;
        Console.WriteLine($"  成功写入照常计数（零变化除外）: {(okStillCounts ? "OK" : "FAIL")}");

        // ④ 只读工具与验证类工具的判定不受影响（回归 3.194）
        var okRegression = VerifyStaleness.Classify("read_file", null, Judge290("read_file", "内容")) == VerificationVerdict.None
            && VerifyStaleness.Classify("run_build", null, Judge290("run_build", "构建成功（退出码 0，用时 1.0s）")) == VerificationVerdict.Verified
            && VerifyStaleness.Classify("run_build", null, Judge290("run_build", "构建失败（退出码 1，用时 1.0s）")) == VerificationVerdict.None;
        Console.WriteLine($"  只读/验证类判定不受影响: {(okRegression ? "OK" : "FAIL")}");

        var ok290 = okRejected && okOtherFailures && okStillCounts && okRegression;
        Console.WriteLine($"  【测试 3.290】{(ok290 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestProjectWritePredicate291()
    {
        Console.WriteLine("【测试 3.291】轮末推荐与密度计数共用「改了项目文件」这一条判据");

        var root = Path.Combine(Path.GetTempPath(), "skagent-e2e-291-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(root);
            static Dictionary<string, object?> Args291(string path)
                => new(StringComparer.OrdinalIgnoreCase) { ["path"] = path };

            // ① 正常写项目文件 → 算
            var okNormal = VerifyReminder.CountsAsProjectWrite(
                "write_file", failed: false, Args291("src/a.cs"), root, ".agent-tmp");
            // ② 失败 / 被拦下的写（文件没动）→ 不算（此前轮末推荐会据此说「验证已过期」）
            var okFailed = !VerifyReminder.CountsAsProjectWrite(
                "edit_file", failed: true, Args291("src/a.cs"), root, ".agent-tmp");
            // ③ 临时脚本目录里的脚手架 → 不算（那次会话 32 处写入全在这里）
            var okTemp = !VerifyReminder.CountsAsProjectWrite(
                "write_file", failed: false, Args291(".agent-tmp/check.js"), root, ".agent-tmp");
            // ④ 非写类工具 → 不算
            var okRead = !VerifyReminder.CountsAsProjectWrite(
                "read_file", failed: false, Args291("src/a.cs"), root, ".agent-tmp");
            // ⑤ 工作根 / 临时目录拿不到时保守按「是项目改动」处理（宁多算，不漏记）
            var okConservative = VerifyReminder.CountsAsProjectWrite(
                "write_file", failed: false, Args291("src/a.cs"), null, null);

            // ⑥ 账本：验证通过 → 被拒绝的编辑，不应判定 ChangedAfterVerify
            //    （否则轮末推荐会催模型重跑一次完全没必要的构建）
            var ledgerBlocked = new TurnToolLedger();
            ledgerBlocked.Record("run_build", failed: false, verification: true, verified: true,
                wrote: VerifyReminder.CountsAsProjectWrite("run_build", false, null, root, ".agent-tmp"));
            ledgerBlocked.Record("edit_file", failed: true, verification: false, verified: false,
                wrote: VerifyReminder.CountsAsProjectWrite("edit_file", true, Args291("src/a.cs"), root, ".agent-tmp"));
            var okLedgerBlocked = !ledgerBlocked.ChangedAfterVerify;

            // ⑦ 临时目录里的写入同样不推翻一次成功的构建
            var ledgerTemp = new TurnToolLedger();
            ledgerTemp.Record("run_build", failed: false, verification: true, verified: true, wrote: false);
            ledgerTemp.Record("write_file", failed: false, verification: false, verified: false,
                wrote: VerifyReminder.CountsAsProjectWrite(
                    "write_file", false, Args291(".agent-tmp/probe.py"), root, ".agent-tmp"));
            var okLedgerTemp = !ledgerTemp.ChangedAfterVerify;

            // ⑧ 真的改了项目文件时仍要判定过期（不能把这一条改坏）
            var ledgerReal = new TurnToolLedger();
            ledgerReal.Record("run_build", failed: false, verification: true, verified: true, wrote: false);
            ledgerReal.Record("write_file", failed: false, verification: false, verified: false,
                wrote: VerifyReminder.CountsAsProjectWrite(
                    "write_file", false, Args291("src/a.cs"), root, ".agent-tmp"));
            var okLedgerReal = ledgerReal.ChangedAfterVerify;

            var ok291 = okNormal && okFailed && okTemp && okRead && okConservative
                        && okLedgerBlocked && okLedgerTemp && okLedgerReal;
            Console.WriteLine($"  正常写算 / 失败·临时·只读不算 / 拿不到路径保守算: "
                + $"{((okNormal && okFailed && okTemp && okRead && okConservative) ? "OK" : "FAIL")}");
            Console.WriteLine($"  账本在「被拒绝的写 / 临时脚手架 / 真实改动」三种情形下: "
                + $"{((okLedgerBlocked && okLedgerTemp && okLedgerReal) ? "OK" : "FAIL")}");
            Console.WriteLine($"  【测试 3.291】{(ok291 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
    }

    /// <summary>
    /// 3.292：子代理循环的「强制收尾」必须在**执行侧**成立。
    ///
    /// 直接跑真正的 <see cref="SubagentService.ExecuteAsync"/>（假网关 + 真工具表），
    /// 不复刻循环逻辑：`maxSteps = 1` 让第二次请求走 <see cref="ChatRequestOptions.TextOnly"/>
    /// （工具表只剩占位工具），此时脚本里的模型仍然发一个 write_file 调用——
    /// 修之前它会**真的执行**，「强制收尾」只是一句劝说；修之后应当被 ToolOfferGuard 拦下，
    /// 熔断器记一次失败，且探针的调用计数保持 0。
    /// </summary>
    static async Task TestSubagentOfferGate292()
    {
        Console.WriteLine("【测试 3.292】子代理强制收尾后，没下发的工具同样不执行");

        await using var gateway = FakeLlmGateway.Start();
        var probe = new SubagentWriteProbe292();
        var tools = new ToolRegistry([ToolPlugin.FromObject(probe, "FileSystemPlugin")]);
        var chat = new ChatClient(HttpClients.CreateWithRetry(TimeSpan.FromSeconds(20)), gateway.Endpoint, "k", "fake");
        var service = new SubagentService(tools, chat);

        // 第一次请求：正常的工具表，模型发 write_file → 真的执行（步骤 1/1）。
        gateway.Enqueue(FakeLlmResponse.Json("""
            {"id":"c1","object":"chat.completion","created":1,"model":"fake","choices":[{"index":0,
             "message":{"role":"assistant","content":null,"tool_calls":[{"id":"w1","type":"function",
             "function":{"name":"FileSystemPlugin-write_file","arguments":"{\"path\":\"a.txt\"}"}}]},
             "finish_reason":"tool_calls"}]}
            """));
        // 第二次请求：已达上限 → TextOnly。模型照发一个调用（网关忽略 tool_choice 的形态）。
        gateway.Enqueue(FakeLlmResponse.Json("""
            {"id":"c2","object":"chat.completion","created":1,"model":"fake","choices":[{"index":0,
             "message":{"role":"assistant","content":null,"tool_calls":[{"id":"w2","type":"function",
             "function":{"name":"FileSystemPlugin-write_file","arguments":"{\"path\":\"b.txt\"}"}}]},
             "finish_reason":"tool_calls"}]}
            """));
        // 第三次请求：给出结论，结束循环。
        gateway.Enqueue(FakeLlmResponse.Json("""
            {"id":"c3","object":"chat.completion","created":1,"model":"fake","choices":[{"index":0,
             "message":{"role":"assistant","content":"已完成。"},"finish_reason":"stop"}]}
            """));

        var result = await service.ExecuteAsync(
            "写一个文件然后收尾", systemPrompt: null, skillsDescription: "", toolsDescription: null,
            maxSteps: 1, timeoutSeconds: 30, CancellationToken.None);

        var requests = gateway.Requests.Select(r => r.Body).ToList();
        // 最后一次请求的 tools 里只剩占位工具 + tool_choice:"none"——确认「强制收尾」确实发生在请求层
        var lastRequest = requests.Count > 0 ? requests[^1] : "";
        var okOffer = requests.Count == 3
            && lastRequest.Contains("NonInvocableTool", StringComparison.Ordinal)
            && lastRequest.Contains("\"tool_choice\":\"none\"", StringComparison.Ordinal);
        Console.WriteLine($"  第二次请求只剩占位工具 + tool_choice:none: {(okOffer ? "OK" : "FAIL")}");

        // 核心断言：收尾轮那个 write_file 没有真正执行（此前会写进去）
        var okNoExec = probe.Invocations == 1;
        Console.WriteLine($"  收尾轮的工具调用没有执行（探针只被调 1 次）: {(okNoExec ? "OK" : "FAIL")}");

        var okCompleted = result.Text.Contains("已完成", StringComparison.Ordinal);
        Console.WriteLine($"  子代理正常给出最终结论: {(okCompleted ? "OK" : "FAIL")}");

        var ok292 = okOffer && okNoExec && okCompleted;
        Console.WriteLine($"  【测试 3.292】{(ok292 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestTightenedTools293()
    {
        Console.WriteLine("【测试 3.293】收紧轮的工具表为空时不发空表；写类被拦的三种模式都认得出来");

        // 收紧后可能一个工具都不剩的两种成因：
        //  ① 这一类工具被只读 / 计划模式挡着 → 落盘轮、侦察只写轮拼出空表；
        //  ② 允许清单里恰好没有这一类 → 禁读轮 / 强制验证轮拼出空表。
        // 修法是按**真实的收紧结果**判定（TightenedChoice 在空表时返回 null，调用方保持原工具集），
        // 而不是另写一套「哪些模式会拦哪类工具」的推测——后者每加一种策略就要补一处。
        var readOnly = new ToolPolicy(readOnlyMode: true);
        var plan = new ToolPolicy { PlanMode = true };
        var bypassReadOnly = new ToolPolicy(readOnlyMode: true) { BypassPermissions = true };
        var turnReadOnly = new ToolPolicy();
        turnReadOnly.EnterTurnReadOnly();
        var onlyReadsAllowed = new ToolPolicy(allowedTools: ["read_file", "grep"]);

        // ① WritesBlocked：三种会拦写类工具的模式都算（此前只认 TurnReadOnly）；
        //    /bypass 放行一切 → 不再算；只配了允许清单不算（写类工具是否可写取决于清单内容）；
        //    默认策略当然不算。
        var okBlocked = readOnly.WritesBlocked && plan.WritesBlocked && turnReadOnly.WritesBlocked
            && !bypassReadOnly.WritesBlocked
            && !onlyReadsAllowed.WritesBlocked
            && !new ToolPolicy().WritesBlocked;
        Console.WriteLine($"  只读 / 计划 / 本轮只读三种都算「写类被拦」: {(okBlocked ? "OK" : "FAIL")}");

        // ② 过滤本身：用生产那一份（ToolTightening.Filter），不在测试里另抄一遍 Where 链
        var files = new[]
        {
            Function("write_file", "FileSystemPlugin"),
            Function("read_file", "FileSystemPlugin"),
            Function("grep", "FileSystemPlugin"),
            Function("run_build", "BuildPlugin"),
        };

        // 落盘轮只留写类 + 构建类；只读模式下这些被策略剔掉 → 空表。
        // 写类工具在时连读工具一起发（先读后写闸门，E2E 3.353）：这里故意把 read_file 放进去。
        var flushNormal = ToolTightening.Filter(files, new ToolPolicy(), writeOnly: true);
        var flushUnderReadOnly = ToolTightening.Filter(files, readOnly, writeOnly: true);
        var okWriteOnly = flushNormal.Select(f => f.Name).OrderBy(n => n).SequenceEqual(["read_file", "run_build", "write_file"])
            && flushUnderReadOnly.Count == 0;
        Console.WriteLine($"  落盘轮：正常剩写类+构建类（+前置读）、只读模式下为空: {(okWriteOnly ? "OK" : "FAIL")}");

        // 强制验证轮只留构建类；允许清单里没有构建类时为空（这正是那次会话踩到的形态）
        var verifyNormal = ToolTightening.Filter(files, new ToolPolicy(), verifyOnly: true);
        var verifyUnderWhitelist = ToolTightening.Filter(files, onlyReadsAllowed, verifyOnly: true);
        var okVerifyOnly = verifyNormal.Count == 1 && verifyNormal[0].Name == "run_build"
            && verifyUnderWhitelist.Count == 0;
        Console.WriteLine($"  验证轮：正常只剩 run_build、清单排除后为空: {(okVerifyOnly ? "OK" : "FAIL")}");

        // 禁读轮剔除纯侦察类；清单里全是读类时为空
        var noReconNormal = ToolTightening.Filter(files, new ToolPolicy(), noRecon: true);
        var noReconWhitelist = ToolTightening.Filter(files, onlyReadsAllowed, noRecon: true);
        var okNoRecon = noReconNormal.Select(f => f.Name).OrderBy(n => n).SequenceEqual(["run_build", "write_file"])
            && noReconWhitelist.Count == 0;
        Console.WriteLine($"  禁读轮：剔除读类、清单排除后为空: {(okNoRecon ? "OK" : "FAIL")}");

        // 不收紧时过滤只受权限影响（回归：不能把正常轮也削掉）
        var okNormal = ToolTightening.Filter(files, new ToolPolicy()).Count == 4
            && ToolTightening.Filter(files, onlyReadsAllowed).Count == 2;
        Console.WriteLine($"  不收紧时只受权限影响: {(okNormal ? "OK" : "FAIL")}");

        var ok293 = okBlocked && okWriteOnly && okVerifyOnly && okNoRecon && okNormal;
        Console.WriteLine($"  【测试 3.293】{(ok293 ? "全部 OK" : "存在失败项")}\n");

        // 与线上工具表同形：ToolFunction.Create(name, description, invoke, schema)
        static ToolFunction Function(string name, string plugin)
            => ToolFunction.Create(name, "test", (_, _) => ValueTask.FromResult<object?>("ok"))
                .WithPlugin(plugin);
    }

    static void TestPersistedIdentity294()
    {
        Console.WriteLine("【测试 3.294】会话账本里同一次调用的 tool_call / tool_result 身份一致");

        // 会话 20261125-095500 第 755/767 行：同一次 read_file 调用，tool_call 写着
        // plugin="FileSystemPlugin"，tool_result 却是 plugin=""。
        // 成因是两条落盘路径各算各的：call 走 PersistedPluginName（能按清单反查），
        // result 直接写 call.PluginName ?? ""，而 Apply 在「只给函数名、全局唯一」时刻意留 null。
        // 现在两边共用 PersistedIdentity —— 这里把它钉死。
        var catalog = new (string Plugin, string Function)[]
        {
            ("FileSystemPlugin", "read_file"),
            ("FileSystemPlugin", "write_file"),
            ("CommandPlugin", "run_command"),
            ("DupPluginA", "shared_tool"),
            ("DupPluginB", "shared_tool"),
        };

        // ① 只给函数名（Apply 之后 PluginName 仍为 null）→ 按清单反查唯一归属
        var bare = new FunctionCallContent("read_file", null, "c1", null);
        var (barePlugin, bareFunction) = ToolNameResolver.PersistedIdentity(bare, catalog);
        var okBare = barePlugin == "FileSystemPlugin" && bareFunction == "read_file";
        Console.WriteLine($"  只给函数名 → 反查出插件: {(okBare ? "OK" : "FAIL")}（{barePlugin}/{bareFunction}）");

        // ② 已解析的插件名原样保留（大小写与空白照旧按 PersistedPluginName 的规则处理）
        var explicitCall = new FunctionCallContent("run_command", "CommandPlugin", "c2", null);
        var (explicitPlugin, explicitFunction) = ToolNameResolver.PersistedIdentity(explicitCall, catalog);
        var okExplicit = explicitPlugin == "CommandPlugin" && explicitFunction == "run_command";
        Console.WriteLine($"  已给插件名 → 原样保留: {(okExplicit ? "OK" : "FAIL")}");

        // ③ 同名函数挂多个插件：无从判断 → 插件名留空（宁可空也不写错的），函数名照写
        var ambiguousCall = new FunctionCallContent("shared_tool", null, "c3", null);
        var (ambPlugin, ambFunction) = ToolNameResolver.PersistedIdentity(ambiguousCall, catalog);
        var okAmbiguous = ambPlugin == "" && ambFunction == "shared_tool";
        Console.WriteLine($"  同名多插件 → 插件留空、函数保留: {(okAmbiguous ? "OK" : "FAIL")}");

        // ④ 未知函数：同样是 ("", 原名)
        var unknownCall = new FunctionCallContent("no_such_tool", null, "c4", null);
        var (unknownPlugin, unknownFunction) = ToolNameResolver.PersistedIdentity(unknownCall, catalog);
        var okUnknown = unknownPlugin == "" && unknownFunction == "no_such_tool";
        Console.WriteLine($"  未知函数 → 插件留空、函数保留: {(okUnknown ? "OK" : "FAIL")}");

        // ⑤ 核心断言：无论 call.PluginName 是什么形态，身份都只由这一个函数算出，
        //    与 PersistedPluginName 逐字一致 —— 两条落盘路径不可能再写出不同的插件名
        var okSameSource =
            barePlugin == ToolNameResolver.PersistedPluginName(null, "read_file", catalog)
            && explicitPlugin == ToolNameResolver.PersistedPluginName("CommandPlugin", "run_command", catalog)
            && ambPlugin == ToolNameResolver.PersistedPluginName(null, "shared_tool", catalog)
            && ambFunction == "shared_tool";
        Console.WriteLine($"  与 PersistedPluginName 同源: {(okSameSource ? "OK" : "FAIL")}");

        var ok294 = okBare && okExplicit && okAmbiguous && okUnknown && okSameSource;
        Console.WriteLine($"  【测试 3.294】{(ok294 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestWorkingDirectorySection295()
    {
        Console.WriteLine("【测试 3.295】系统提示注入工作目录：项目根与临时目录直接给出，不再让模型调工具去问");

        // 会话 20261125-095500：模型为确认工作目录单独调用 get_base_path（全机 6 个会话 20 次）。
        // 这两个路径 AgentService 构造时就有，此前从未进过系统提示。
        var section = AgentService.BuildWorkingDirectorySection(@"E:\proj\demo", @"E:\proj\demo\.agent-tmp");

        // ① 两个路径都逐字出现；相对路径的基准写明是项目根
        var okPaths = section.Contains(@"E:\proj\demo", StringComparison.Ordinal)
            && section.Contains(@"E:\proj\demo\.agent-tmp", StringComparison.Ordinal)
            && section.Contains("相对路径", StringComparison.Ordinal);
        Console.WriteLine($"  项目根与临时目录逐字给出: {(okPaths ? "OK" : "FAIL")}");

        // ② 明确劝阻用工具探路——这句是这次修复的重点，缺了模型仍可能去调 get_base_path
        var okDiscourage = section.Contains("get_base_path", StringComparison.Ordinal)
            && section.Contains("不要", StringComparison.Ordinal);
        Console.WriteLine($"  明确不要为确认工作目录去调工具: {(okDiscourage ? "OK" : "FAIL")}");

        // ③ 纯函数：同样输入两次结果逐字相同（进系统提示 = 进缓存前缀，不能抖动）
        var okStable = section == AgentService.BuildWorkingDirectorySection(
            @"E:\proj\demo", @"E:\proj\demo\.agent-tmp");
        Console.WriteLine($"  同样输入结果稳定: {(okStable ? "OK" : "FAIL")}");

        // ④ 不硬编码本机路径：Windows / Unix 两种形态都按传入值原样渲染
        var unix = AgentService.BuildWorkingDirectorySection("/home/u/proj", "/home/u/proj/.agent-tmp");
        var okPortable = unix.Contains("/home/u/proj/.agent-tmp", StringComparison.Ordinal)
            && !unix.Contains(@"E:\", StringComparison.Ordinal);
        Console.WriteLine($"  按传入值渲染、不写死本机路径: {(okPortable ? "OK" : "FAIL")}");

        // ⑤ 分节名稳定（改名会让这一节在系统提示里换个位置/名字，前缀缓存与排查口径都跟着变）
        var okName = AgentService.WorkingDirectorySectionName.Contains("工作目录", StringComparison.Ordinal);
        Console.WriteLine($"  分节名含「工作目录」: {(okName ? "OK" : "FAIL")}");

        // ⑤b 成品默认位置（会话 20261126-135729：源 PDF 在微信接收目录、项目根在 E 盘，
        //     程序从没说过成品放哪，模型照「输出到 PDF 同目录」把 docx 落在了聊天记录里，
        //     项目根一个文件都没有）。这一节必须写明默认值，且点破「源文件在别处」这个错选理由；
        //     同时保留「用户指定优先」与「拿不准就问」两个出口，不能变成一律硬压。
        var okDeliverable = section.Contains("成品", StringComparison.Ordinal)
            && section.Contains("默认写到项目根目录", StringComparison.Ordinal)
            && section.Contains("不要因为源文件不在项目里", StringComparison.Ordinal)
            && section.Contains("用户明确指定", StringComparison.Ordinal)
            // 默认值已经给定 → 不要让模型为「放哪」再问一遍（只在用户提了却没说是哪里时才问）
            && section.Contains("不要为此专门问一句", StringComparison.Ordinal)
            && section.Contains("clarify", StringComparison.Ordinal)
            // 不写死具体路径：默认值只描述「项目根」，不出现任何真实盘符
            && !section.Contains(@"D:\", StringComparison.Ordinal)
            && unix == AgentService.BuildWorkingDirectorySection("/home/u/proj", "/home/u/proj/.agent-tmp");
        Console.WriteLine($"  成品默认位置写明且不写死路径: {(okDeliverable ? "OK" : "FAIL")}");

        // ⑤c 工具契约也得跟着改口：SKAgent.md 说了「成品保存路径不用问」，若 clarify 的工具说明
        //     还写着「保存路径不唯一或没指定就要问」，模型读到的两份规则直接打架，仍会问一句。
        //     这里守住两件事：明确了成品例外，且旧的整体表述已不存在。
        var okClarifyContract = ToolContracts.TryGet("clarify", out var clarifyContract)
            && clarifyContract.Guidelines.Count > 0
            && clarifyContract.Guidelines[0].Contains("成品", StringComparison.Ordinal)
            && clarifyContract.Guidelines[0].Contains("不在此列", StringComparison.Ordinal)
            && !clarifyContract.Guidelines[0].Contains("保存路径不唯一", StringComparison.Ordinal)
            && clarifyContract.Guidelines[0].Contains("成品默认写项目根", StringComparison.Ordinal);
        Console.WriteLine($"  clarify 契约不再要求为成品保存路径提问: {(okClarifyContract ? "OK" : "FAIL")}");

        // ⑤d 同一份系统提示里的「临时脚本规范」写着「绝对禁止写到项目根目录」——若不点明成品例外，
        //     模型会把交付物也当成「污染项目」的东西塞进临时目录，而临时目录退出即清空。
        var tempRule = AgentService.BuildTempScriptSection(@"E:\proj\demo\.agent-tmp");
        var okTempRule = tempRule.Contains("成品/交付物不在此列", StringComparison.Ordinal)
            && tempRule.Contains(@"E:\proj\demo\.agent-tmp", StringComparison.Ordinal)
            && tempRule.Contains("绝对禁止写到项目根目录", StringComparison.Ordinal)
            && tempRule.Contains("程序退出时会自动清空", StringComparison.Ordinal)
            && tempRule.Contains(AgentService.WorkingDirectorySectionName, StringComparison.Ordinal)
            // 临时脚本仍要写进临时目录，不能因为成品例外就放宽
            && tempRule.Contains("一律写入临时目录", StringComparison.Ordinal)
            && AgentService.TempScriptSectionName.Contains("临时脚本", StringComparison.Ordinal);
        Console.WriteLine($"  临时脚本规范点明成品例外: {(okTempRule ? "OK" : "FAIL")}");

        // ⑥ 子代理有独立上下文，看不到主提示——同一份工作目录必须单独注入，否则它照样会去调
        //    get_base_path 探路。没传 workingRoot 时不注入（回归：不能凭空造一个目录）
        var subPrompt = SubagentService.BuildSystemMessage("测试提示", "", null, null, @"E:\proj\demo").Content ?? "";
        var subPromptNone = SubagentService.BuildSystemMessage("测试提示", "", null, null, null).Content ?? "";
        var okSubagent = subPrompt.Contains(@"E:\proj\demo", StringComparison.Ordinal)
            && subPrompt.Contains("工作目录", StringComparison.Ordinal)
            && !subPromptNone.Contains("工作目录", StringComparison.Ordinal);
        Console.WriteLine($"  子代理系统提示也带工作目录: {(okSubagent ? "OK" : "FAIL")}");

        var ok295 = okPaths && okDiscourage && okStable && okPortable && okName
            && okDeliverable && okClarifyContract && okTempRule && okSubagent;
        Console.WriteLine($"  【测试 3.295】{(ok295 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestCumulativeRepeat296()
    {
        Console.WriteLine("【测试 3.296】同一调用本轮累计跑很多次且输出很大 → 提醒改走落文件 + 只看差异");

        // 会话 20261125-095500：check.py 一轮跑了 21 次、累计约 213K 字符（占总工具输出 49%），
        // 结果每次都略有不同，中间又隔着读写调用 —— 「逐字节相同」不成立、「连续链」被打断，
        // 两条旧规则一次都没触发。这里钉住新增的累计规则，以及它和前两条规则不重叠。
        static FunctionCallContent Call296(string fn, params (string Key, object? Value)[] args)
        {
            var ka = new ToolArguments();
            foreach (var (k, v) in args) ka[k] = v;
            return new FunctionCallContent(fn, "P", null, ka);
        }

        var check296 = Call296("run_command", ("command", "python .agent-tmp/check.py"));
        var read296 = Call296("read_file", ("path", ".agent-tmp/report.md"));

        // ① 每次结果都不同、且中间夹着别的工具（连续链被打断）→ 第 3 / 6 次各提醒一次
        var guard296 = new ToolRepeatGuard();
        var hints296 = new List<string?>();
        for (var i = 1; i <= 6; i++)
        {
            hints296.Add(guard296.Observe(check296, $"第 {i} 次输出\n" + new string((char)('a' + i), 5000)));
            guard296.Observe(read296, $"报告 {i}");   // 打断连续链
        }
        var okCumulative296 = hints296[0] is null && hints296[1] is null
            && hints296[2] is { } h3 && h3.Contains("累计执行 3 次", StringComparison.Ordinal)
            && h3.Contains("15K", StringComparison.Ordinal)   // 3 × 5009 字符
            && h3.Contains(".agent-tmp", StringComparison.Ordinal)   // 给出具体出路
            && hints296[3] is null && hints296[4] is null
            && hints296[5] is { } h6 && h6.Contains("累计执行 6 次", StringComparison.Ordinal)
            && guard296.RunCount(check296) == 6
            && guard296.TotalChars(check296) > 30_000;
        Console.WriteLine($"  累计第 3/6 次提醒（不连续也算）: {(okCumulative296 ? "OK" : "FAIL")}");

        // ② 输出小（每次几十字符）→ 反复跑也不提醒：短回执不占上下文，提醒只会变成噪音
        var small296 = new ToolRepeatGuard();
        var smallHints296 = new List<string?>();
        for (var i = 1; i <= 8; i++)
        {
            smallHints296.Add(small296.Observe(check296, $"OK {i}"));
            small296.Observe(read296, $"报告 {i}");
        }
        var okSmall296 = smallHints296.All(x => x is null) && small296.RunCount(check296) == 8;
        Console.WriteLine($"  短输出不提醒: {(okSmall296 ? "OK" : "FAIL")}");

        // ③ 与连续链不重叠：连续执行的大输出由链规则（3/5/8）提醒，累计规则不重复发一遍
        var chain296 = new ToolRepeatGuard();
        var chainHints296 = new List<string?>();
        for (var i = 1; i <= 8; i++)
            chainHints296.Add(chain296.Observe(check296, $"第 {i} 次\n" + new string((char)('a' + i), 5000)));
        var okNoDouble296 = chainHints296[2] is { } c3
            && c3.Contains("连续执行第 3 次", StringComparison.Ordinal)
            && !c3.Contains("累计执行", StringComparison.Ordinal)
            && chainHints296[4] is { } c5 && c5.Contains("连续执行第 5 次", StringComparison.Ordinal)
            && chainHints296.All(h => h is null || !h.Contains("累计执行", StringComparison.Ordinal));
        Console.WriteLine($"  连续链只按链规则提醒、不重复累计提醒: {(okNoDouble296 ? "OK" : "FAIL")}");

        // ④ 每轮重置：上一轮跑 6 次不影响新的一轮重新计数
        guard296.Reset();
        var afterReset296 = guard296.Observe(check296, "新一轮");
        var okReset296 = afterReset296 is null && guard296.RunCount(check296) == 1;
        Console.WriteLine($"  每轮重置: {(okReset296 ? "OK" : "FAIL")}");

        var ok296 = okCumulative296 && okSmall296 && okNoDouble296 && okReset296;
        Console.WriteLine($"  【测试 3.296】{(ok296 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestTempDirCleanup297()
    {
        Console.WriteLine("【测试 3.297】异常退出兜底清理临时目录（关终端窗口时 DisposeAsync 不会执行）");

        // 会话 20261125-095500 / 20261125-142447：直接关终端窗口，ExitCleanly / DisposeAsync /
        // CleanTempDir 全都没跑，.agent-tmp 留下 22 / 15 个文件。实测探针确认：关窗口与
        // `taskkill`（不带 /F）走的是 CTRL_CLOSE_EVENT，**不会**触发 AppDomain.ProcessExit，
        // 所以真正吃下这条路径的是 SetConsoleCtrlHandler；ProcessExit / Unloading 只是另外两条补充。
        var root = Path.Combine(Path.GetTempPath(), "skagent-e2e-297-" + Guid.NewGuid().ToString("N")[..8]);
        var temp = Path.Combine(root, ".agent-tmp");
        try
        {
            Directory.CreateDirectory(temp);
            File.WriteAllText(Path.Combine(temp, "check.py"), "print(1)");
            File.WriteAllText(Path.Combine(temp, "out.log"), "log");
            var nested = Path.Combine(temp, "frames");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "a.png"), "x");

            // ① 清空文件与子目录，返回删除项数，目录本身保留
            var removed = TempDirCleanup.Clean(temp);
            var okClean = removed == 3
                && Directory.Exists(temp)
                && Directory.GetFiles(temp).Length == 0
                && Directory.GetDirectories(temp).Length == 0;
            Console.WriteLine($"  文件与子目录全部清空、目录本身保留: {(okClean ? "OK" : "FAIL")}");

            // ② 空目录 / 不存在的目录 / 空路径：返回 0 且不抛（退出路径上不允许异常）
            var missing = Path.Combine(root, "nope");
            var okIdempotent = TempDirCleanup.Clean(temp) == 0
                && TempDirCleanup.Clean(missing) == 0
                && TempDirCleanup.Clean(null) == 0
                && TempDirCleanup.Clean("  ") == 0;
            Console.WriteLine($"  重复清理 / 目录不存在 / 空路径都不抛: {(okIdempotent ? "OK" : "FAIL")}");

            // ③ 注册与撤销：接受后登记在册，撤销后移除；重复 Dispose 无害
            File.WriteAllText(Path.Combine(temp, "late.txt"), "x");
            var before = TempDirCleanup.RegisteredRootCount;
            var handle = TempDirCleanup.Register(temp);
            var okRegistered = TempDirCleanup.RegisteredRootCount == before + 1;
            handle.Dispose();
            handle.Dispose();                       // 幂等
            var okRegister = okRegistered
                && TempDirCleanup.RegisteredRootCount == before;
            Console.WriteLine($"  注册进清单、撤销后移除、重复撤销无害: {(okRegister ? "OK" : "FAIL")}");

            // ④ 控制台事件：关窗口走的正是 CTRL_CLOSE_EVENT，.NET 不会把它转成 ProcessExit。
            //    真关窗口无法在进程内模拟，但「哪些事件接管、哪些放行」这条契约可以断言：
            //    2/5/6 清理并返回 true；0/1（Ctrl+C / Ctrl+Break）必须返回 false，
            //    否则 Console.CancelKeyPress 收不到，而本程序里 Ctrl+C 是「中断当前轮」。
            Directory.CreateDirectory(temp);
            File.WriteAllText(Path.Combine(temp, "onclose.txt"), "x");
            using var closeHandle = TempDirCleanup.Register(temp);
            var okCtrlReadable = TempDirCleanup.ConsoleHandlerInstalled;
            var tookClose = TempDirCleanup.HandleConsoleCtrlForTest(2);
            var cleanedOnClose = Directory.GetFiles(temp).Length == 0;
            var tookCtrlC = TempDirCleanup.HandleConsoleCtrlForTest(0)
                || TempDirCleanup.HandleConsoleCtrlForTest(1);
            var okConsole = okCtrlReadable && tookClose && cleanedOnClose && !tookCtrlC;
            Console.WriteLine($"  CTRL_CLOSE 接管并清理、Ctrl+C/Break 放行: {(okConsole ? "OK" : "FAIL")}");

            // ⑤ 显式清理仍按预期工作
            File.WriteAllText(Path.Combine(temp, "again.txt"), "x");
            var okStillWorks = TempDirCleanup.Clean(temp) == 1 && Directory.Exists(temp);
            Console.WriteLine($"  显式清理仍按预期工作: {(okStillWorks ? "OK" : "FAIL")}");

            var ok297 = okClean && okIdempotent && okRegister && okConsole && okStillWorks;
            Console.WriteLine($"  【测试 3.297】{(ok297 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    static void TestCalibratedTokens299()
    {
        Console.WriteLine("【测试 3.299】request/header 同时记原始估算单位与校准后 token");

        // 会话 20261125-142447 复盘时踩的坑：末步 estimatedTokens=153,886、阈值 120,000，
        // 看着像「超了却没压缩」，实际按网关真实 prompt_tokens 校准后约 86K。
        // 两个口径差一倍多，只落一个数，每次复盘都得重新推算。
        var root = Path.Combine(Path.GetTempPath(), "skagent-e2e-299-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(root);
            var store = new SessionStore(root);

            // ① 有校准值时两个字段都在，且 estimatedTokens 仍是原始估算单位
            store.AppendRequestHeader(1, 7, 1, "m", 42, 153886, 16384, true, calibratedTokens: 86000);
            // ② 没有校准值（首步还没有真实用量）时不写该字段——不能拿估算值冒充
            store.AppendRequestHeader(1, 8, 1, "m", 44, 160000, 16384, true);
            // ③ 兼容旧调用：省略参数照常工作
            store.AppendRequestHeader(1, 9, 1, "m", 46, 165000, 16384, false);

            var file = Path.Combine(root, store.SessionId + ".jsonl");
            var rows = File.ReadAllLines(file, System.Text.Encoding.UTF8)
                .Where(l => l.Contains("\"request/header\"", StringComparison.Ordinal))
                .Select(l => System.Text.Json.JsonDocument.Parse(l).RootElement.Clone())
                .ToList();

            long Field299(System.Text.Json.JsonElement e, string name)
                => e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : long.MinValue;

            var okBoth = rows.Count == 3
                && Field299(rows[0], "estimatedTokens") == 153886
                && Field299(rows[0], "calibratedTokens") == 86000;
            Console.WriteLine($"  两个口径都落盘: {(okBoth ? "OK" : "FAIL")}");

            var okAbsent = !rows[1].TryGetProperty("calibratedTokens", out _)
                && Field299(rows[1], "estimatedTokens") == 160000;
            Console.WriteLine($"  无校准样本时不写冒充值: {(okAbsent ? "OK" : "FAIL")}");

            var okCompat = !rows[2].TryGetProperty("calibratedTokens", out _);
            Console.WriteLine($"  旧调用形式兼容: {(okCompat ? "OK" : "FAIL")}");

            var ok299 = okBoth && okAbsent && okCompat;
            Console.WriteLine($"  【测试 3.299】{(ok299 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    static void TestSemicolonSeparator298()
    {
        Console.WriteLine("【测试 3.298】cmd 不认 `;` 分隔符时给出正确出路，而不是「去确认路径」");

        // 会话 20261125-142447 第 33 步：`py gen_docx.py; py check_full.py` 在 cmd 下
        // 把 `;` 拼进了文件名，报 can't open file '…\gen_docx.py;'。旧逻辑命中
        // 「No such file or directory」→ 建议「先用 list_files / glob 确认实际位置」，
        // 模型于是怀疑路径；此后 37 次 run_command 再没用过组合命令（全部拆成单条）。
        var real = "退出码: 2\r\n错误输出:\n"
            + "D:\\Python\\Python313\\python.exe: can't open file "
            + "'C:\\\\work\\\\demo\\\\.agent-tmp\\\\gen_docx.py;': "
            + "[Errno 2] No such file or directory";

        // ① 识别指纹
        var okDetect298 = FailureHint.HasSemicolonSuffixedPath(real)
            && FailureHint.HasSemicolonSuffixedPath("can't open file \"/tmp/a.py;\": [Errno 2] No such file or directory")
            && FailureHint.HasSemicolonSuffixedPath("No such file or directory: 'C:\\x\\b.ps1;'")
            // 真的路径写错（不以分号结尾）不算
            && !FailureHint.HasSemicolonSuffixedPath("can't open file 'C:\\x\\a.py': [Errno 2] No such file or directory")
            && !FailureHint.HasSemicolonSuffixedPath("No such file or directory: '/tmp/notes;draft.txt'");
        Console.WriteLine($"  指纹只认「文件名以分号结尾」: {(okDetect298 ? "OK" : "FAIL")}");

        // ② 建议讲清替代写法，且**不**叫模型去确认路径
        var advice298 = FailureHint.For(real) ?? "";
        var okAdvice298 = advice298.Contains("cmd 不把 `;` 当命令分隔符")
            && advice298.Contains("a && b")
            && !advice298.Contains("list_files")
            && !advice298.Contains("确认");
        Console.WriteLine($"  建议指向 `&&` / `&` 而不是确认路径: {(okAdvice298 ? "OK" : "FAIL")}");

        // ③ 必须排在「路径不存在」规则之前（真的路径错误仍然走原来那条）
        var trulyMissing = FailureHint.For("退出码: 2\r\n错误输出:\ncan't open file 'C:\\x\\a.py': [Errno 2] No such file or directory") ?? "";
        var okOrder298 = trulyMissing.Contains("路径不存在") && !trulyMissing.Contains("当命令分隔符");
        Console.WriteLine($"  真的路径错误仍给「确认位置」: {(okOrder298 ? "OK" : "FAIL")}");

        // ④ 退出码 2 的这条结果确实被判成失败（否则建议压根不会被追加）
        var okFailure298 = ToolFailure.IsFailure("run_command", real);
        Console.WriteLine($"  结果被判为失败: {(okFailure298 ? "OK" : "FAIL")}");

        var ok298 = okDetect298 && okAdvice298 && okOrder298 && okFailure298;
        Console.WriteLine($"  【测试 3.298】{(ok298 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestJsonChineseUnescaped301()
    {
        Console.WriteLine("【测试 3.301】list_files / list_skills 的中文不转义（\\uXXXX 噪声）");

        // 会话 20261126-135729 的复盘发现：一次 list_files 返回 11,904 字符，解码后只有约 5,039，
        // 58% 的体积是纯转义噪声全进了上下文。这两个工具与 glob / list_knowledge 是同一类返回，
        // 口径必须一致——这里直接断言「返回里没有 \u」，而不是比对长度（文件数会变）。
        var root = Path.Combine(Path.GetTempPath(), "skagent-e2e-301-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var sub = Path.Combine(root, "子目录");
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(root, "检验报告书.docx"), "x");
            File.WriteAllText(Path.Combine(sub, "安全阀清单.csv"), "x");

            var fs301 = new FileSystemPlugin(root, approveChanges: true);
            var listing = fs301.ListFiles();

            var okFiles = listing.Contains("检验报告书.docx", StringComparison.Ordinal)
                && listing.Contains("子目录", StringComparison.Ordinal)
                && !listing.Contains("\\u", StringComparison.Ordinal);
            Console.WriteLine($"  list_files 返回原文中文: {(okFiles ? "OK" : "FAIL")}");

            // 技能的 description 几乎全是中文，是同一个缺陷的另一个消费点
            var skills301 = Path.Combine(root, ".skagent", "Skills");
            var skillDir = Path.Combine(skills301, "docx-gen");
            Directory.CreateDirectory(skillDir);
            File.WriteAllText(Path.Combine(skillDir, "SKILL.md"),
                "---\ndescription: 把 PDF 转成 Word 并还原表格与占位符\n---\n");
            var skills = new SkillRegistryPlugin(skills301, root).ListSkills();

            var okSkills = skills.Contains("把 PDF 转成 Word 并还原表格与占位符", StringComparison.Ordinal)
                && skills.Contains("docx-gen", StringComparison.Ordinal)
                && !skills.Contains("\\u", StringComparison.Ordinal);
            Console.WriteLine($"  list_skills 返回原文中文: {(okSkills ? "OK" : "FAIL")}");

            // 仍然要能当 JSON 解析（放松编码不等于放弃转义规则：引号/控制字符照样转义）
            var okValidJson = System.Text.Json.JsonDocument.Parse(listing).RootElement
                    .TryGetProperty("文件", out var filesNode)
                && filesNode.EnumerateArray().Any(v => v.GetString() == "检验报告书.docx");
            Console.WriteLine($"  仍是合法 JSON 且字段名不变: {(okValidJson ? "OK" : "FAIL")}");

            var ok301 = okFiles && okSkills && okValidJson;
            Console.WriteLine($"  【测试 3.301】{(ok301 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    static void TestIndexTempArtifacts302()
    {
        Console.WriteLine("【测试 3.302】跨项目索引不把临时脚本登记成「产出」");

        // 会话 20261126-135729 收尾登记 45 条产出，44 条是 .agent-tmp\*.py，真正的 docx 只占 1 条；
        // 而系统提示每个项目只展示 3 条产出——别的项目进来看到的全是脚本噪音。
        // 另两个项目的索引同样被脚本占满（27 / 50 条），所以旧值也要洗。
        var root = Path.Combine(Path.GetTempPath(), "skagent-e2e-302-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var tempDir = Path.Combine(root, ".agent-tmp");
            var srcDir = Path.Combine(root, "out");
            Directory.CreateDirectory(tempDir);
            Directory.CreateDirectory(srcDir);

            var real1 = Path.Combine(srcDir, "DN25检验报告书.docx");
            var real2 = Path.Combine(root, "汇总表.xlsx");
            var scratch1 = Path.Combine(tempDir, "gen_report.py");
            var scratch2 = Path.Combine(tempDir, "check_layout.py");
            foreach (var f in new[] { real1, real2, scratch1, scratch2 })
                File.WriteAllText(f, "x");

            static FileChangeEntry Entry302(int id, string full, string rel)
                => new()
                {
                    Id = id, Action = "写入文件", FullPath = full, RelPath = rel,
                    At = DateTime.Now, ExistedBefore = false,
                    AfterHash = "HASH" + id, Undoable = true,
                };

            var entries = new[]
            {
                Entry302(1, scratch1, @".agent-tmp\gen_report.py"),
                Entry302(2, real1, @"out\DN25检验报告书.docx"),
                Entry302(3, scratch2, @".agent-tmp\check_layout.py"),
                Entry302(4, real2, "汇总表.xlsx"),
            };

            // ① 不传根目录时不过滤（兼容旧调用点）
            var unfiltered = ProjectIndex.CollectArtifacts(entries);
            Console.WriteLine($"  省略根目录时不过滤（兼容）: {(unfiltered.Count == 4 ? "OK" : "FAIL")}");

            // ② 传根目录 + 临时目录名时只留真产出，且顺序按最近改动
            var filtered = ProjectIndex.CollectArtifacts(entries, workingRoot: root, tempDir: ".agent-tmp");
            var okFiltered = filtered.Count == 2
                && filtered[0].Name == "汇总表.xlsx"
                && filtered[1].Name == @"out\DN25检验报告书.docx"
                && filtered.All(a => !a.Name.Contains(".agent-tmp", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"  只登记项目内的真产出: {(okFiltered ? "OK" : "FAIL")}");

            // ③ 判定函数本身：相对/绝对/前缀相近/参数缺失
            var okPredicate =
                ProjectIndex.IsTempScopedArtifact(@".agent-tmp/a.py", root, ".agent-tmp")
                && ProjectIndex.IsTempScopedArtifact(scratch1, root, ".agent-tmp")
                && !ProjectIndex.IsTempScopedArtifact("out/a.py", root, ".agent-tmp")
                && !ProjectIndex.IsTempScopedArtifact(".agent-tmp2/a.py", root, ".agent-tmp")
                && !ProjectIndex.IsTempScopedArtifact(null, root, ".agent-tmp")
                && !ProjectIndex.IsTempScopedArtifact(".agent-tmp/a.py", null, ".agent-tmp")
                && !ProjectIndex.IsTempScopedArtifact(".agent-tmp/a.py", root, "  ");
            Console.WriteLine($"  临时目录判定（含前缀相近/缺参保守）: {(okPredicate ? "OK" : "FAIL")}");

            // ④ 旧值里已经粘上的脏条目要被洗掉——Merge 是并集，不洗就会永远留着
            var stale = new ProjectIndex.ProjectRecord
            {
                Key = "k302", Path = root,
                Artifacts =
                [
                    new ProjectIndex.ArtifactRecord { Sha256 = "OLD1", Name = @".agent-tmp\gen_report.py" },
                    new ProjectIndex.ArtifactRecord { Sha256 = "OLD2", Name = @".agent-tmp\check_layout.py" },
                    new ProjectIndex.ArtifactRecord { Sha256 = "OLD3", Name = @"out\DN25检验报告书.docx" },
                ],
            };
            var purged = ProjectIndex.PurgeTempScopedArtifacts(stale, root, ".agent-tmp");
            var merged = ProjectIndex.Merge(stale, new ProjectIndex.ProjectRecord { Key = "k302", Path = root });
            var okPurge = purged == 2
                && stale.Artifacts.Count == 1
                && stale.Artifacts[0].Name == @"out\DN25检验报告书.docx"
                && merged.Artifacts.All(a => !a.Name.Contains(".agent-tmp", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"  旧脏条目在合并前被洗掉: {(okPurge ? "OK" : "FAIL")}");

            var okClean = ProjectIndex.PurgeTempScopedArtifacts(null, root, ".agent-tmp") == 0
                && ProjectIndex.PurgeTempScopedArtifacts(new ProjectIndex.ProjectRecord(), root, ".agent-tmp") == 0;
            Console.WriteLine($"  干净的卡片原样不动: {(okClean ? "OK" : "FAIL")}");

            var ok302 = unfiltered.Count == 4 && okFiltered && okPredicate && okPurge && okClean;
            Console.WriteLine($"  【测试 3.302】{(ok302 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    static void TestEmptyArgsAdvice303()
    {
        Console.WriteLine("【测试 3.303】空参数失败时不再并列说「内容过长」");

        // 会话 20261126-135729 第 24/32 步：write_file 两次空参失败。结果里已经由 InvalidToolArgs
        // 写明「一个参数都没传」，ToolFailureGuard 却又追加「多半是单次内容过长」——
        // 两段结论互相打架，模型直到下一步才自己想明白。现在空参数单独改口。
        static FunctionCallContent Call303(string fn, params (string Key, object? Value)[] args)
        {
            var ka = new ToolArguments();
            foreach (var (k, v) in args) ka[k] = v;
            return new FunctionCallContent(fn, "P", null, ka);
        }

        // ① 空参数：第 2 次失败起给的调整方向必须承认「没传参数」，且不再说内容过长
        var guardEmpty = new ToolFailureGuard();
        var empty = new FunctionCallContent("write_file", "P", null, null);
        var e1 = guardEmpty.Record(empty, failed: true);
        var e2 = guardEmpty.Record(empty, failed: true) ?? "";
        var e3 = guardEmpty.Record(empty, failed: true) ?? "";
        var blockedEmpty = guardEmpty.BlockReason(empty) ?? "";

        var okEmpty = e1 is null
            && e2.Contains("一个参数都没传", StringComparison.Ordinal)
            && !e2.Contains("单次内容过长", StringComparison.Ordinal)
            && e3.Contains("一个参数都没传", StringComparison.Ordinal)
            && blockedEmpty.Contains("一个参数都没传", StringComparison.Ordinal)
            && !blockedEmpty.Contains("单次内容过长", StringComparison.Ordinal);
        Console.WriteLine($"  空参数：承认没传参数、不再说内容过长: {(okEmpty ? "OK" : "FAIL")}");

        // ② 空对象 {} 与 null 同判
        var guardObject = new ToolFailureGuard();
        var emptyObject = new FunctionCallContent("write_file", "P", null, new ToolArguments());
        var o1 = guardObject.Record(emptyObject, failed: true);
        var o2 = guardObject.Record(emptyObject, failed: true) ?? "";
        var okObject = o1 is null && o2.Contains("一个参数都没传", StringComparison.Ordinal);
        Console.WriteLine($"  空对象 {{}} 与 null 同判: {(okObject ? "OK" : "FAIL")}");

        // ③ 传了参数但失败（内容真的过长）仍走原建议——不能因为个例影响全局
        var guardArgs = new ToolFailureGuard();
        var withArgs = Call303("write_file", ("path", "big.txt"), ("content", "x"));
        guardArgs.Record(withArgs, failed: true);
        var a2 = guardArgs.Record(withArgs, failed: true) ?? "";
        var okArgs = a2.Contains("单次内容过长", StringComparison.Ordinal)
            && !a2.Contains("一个参数都没传", StringComparison.Ordinal);
        Console.WriteLine($"  有参数时仍按内容过长给建议: {(okArgs ? "OK" : "FAIL")}");

        // ④ 其它工具的空参数也是同一口径（不是 write_file 特例）
        var guardOther = new ToolFailureGuard();
        guardOther.Record(new FunctionCallContent("run_command", "P", null, null), failed: true);
        var other2 = guardOther.Record(new FunctionCallContent("run_command", "P", null, null), failed: true) ?? "";
        var okOther = other2.Contains("一个参数都没传", StringComparison.Ordinal)
            && !other2.Contains("换一种写法或改用专用工具", StringComparison.Ordinal);
        Console.WriteLine($"  非 write_file 工具同样改口: {(okOther ? "OK" : "FAIL")}");

        var ok303 = okEmpty && okObject && okArgs && okOther;
        Console.WriteLine($"  【测试 3.303】{(ok303 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestEncodingHintOrder304()
    {
        Console.WriteLine("【测试 3.304】编码错误优先于「引号被 shell 吃掉」");

        // 会话 20261126-135729 第 125 步：`-c` 那段代码语法完全正确，只是用 utf-8 打开了 GBK 日志。
        // 报错栈里同时有 `File "<string>", line 1`，旧规则表按顺序先命中「引号被 shell 吃掉」，
        // 模型照着改成写脚本文件——问题不在那，白绕一轮。
        var decode = "Traceback (most recent call last):\n"
            + "  File \"<string>\", line 1, in <module>\n"
            + "UnicodeDecodeError: 'utf-8' codec can't decode byte 0xb1 in position 0: invalid start byte";
        var decodeAdvice = FailureHint.For(decode) ?? "";
        var okDecode = decodeAdvice.Contains("文件编码", StringComparison.Ordinal)
            && decodeAdvice.Contains("gbk", StringComparison.OrdinalIgnoreCase)
            && !decodeAdvice.Contains("引号被 shell 吃掉", StringComparison.Ordinal);
        Console.WriteLine($"  读 GBK 文件失败指向编码而非引号: {(okDecode ? "OK" : "FAIL")}");

        // 写出方向同口径（中文 Windows 控制台 GBK 写 emoji）
        var encode = "UnicodeEncodeError: 'gbk' codec can't encode character '\\U0001f600' in position 3";
        var encodeAdvice = FailureHint.For(encode) ?? "";
        var okEncode = encodeAdvice.Contains("写出时的编码", StringComparison.Ordinal)
            && encodeAdvice.Contains("utf-8", StringComparison.OrdinalIgnoreCase);
        Console.WriteLine($"  写出编码失败给出 utf-8 写法: {(okEncode ? "OK" : "FAIL")}");

        // 真的只是引号被吃掉（没有编码错误）时仍走原建议——顺序调整不能覆盖原规则
        var quoting = "  File \"<string>\", line 1\n    print('hello)\n                 ^\n"
            + "SyntaxError: unterminated string literal (detected at line 1)";
        var quotingAdvice = FailureHint.For(quoting) ?? "";
        var okQuoting = quotingAdvice.Contains("引号被 shell 吃掉", StringComparison.Ordinal);
        Console.WriteLine($"  纯引号错误仍给写脚本文件的建议: {(okQuoting ? "OK" : "FAIL")}");

        // 失败判定与建议来源一致：run_command 的真实结果首行是退出码，这段输出确实被判为失败，
        // 建议才会被追加（FailureHint 只负责「说什么」，失败判定是另一条链）
        var okFailure304 = ToolFailure.IsFailure("run_command", "退出码: 1\r\n错误输出:\n" + decode)
            && !ToolFailure.IsFailure("run_command", "退出码: 0\r\n标准输出:\n" + decode);
        Console.WriteLine($"  结果被判为失败: {(okFailure304 ? "OK" : "FAIL")}");

        var ok304 = okDecode && okEncode && okQuoting && okFailure304;
        Console.WriteLine($"  【测试 3.304】{(ok304 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestBlockedCommandSideEffect305()
    {
        Console.WriteLine("【测试 3.305】被拦下的命令要说明「重定向/管道也没发生」");

        // 会话 20261126-135729 第 69 步：`py … > .agent-tmp\p.xml & type … | findstr …` 被拦，
        // 模型下一步照样去读 p.xml（第 120 步又踩一次）。它只知道「被拦下了」，
        // 很容易以为前半段照跑——程序得把「整条没执行、文件不存在」说出来。
        // ① 纯函数：带重定向/管道才补，带引号的 `>` 不算
        var okDetect =
            CommandRedirect.SideEffectNote("py a.py > out.xml")?.Contains("整条没有执行") == true
            && CommandRedirect.SideEffectNote("dotnet build 2>&1 | head -20")?.Contains("整条没有执行") == true
            && CommandRedirect.SideEffectNote("type a.txt") is null
            // findstr 的搜索词里含 `>`：不是重定向
            && CommandRedirect.SideEffectNote("findstr \"a>b\" x.txt") is null
            && CommandRedirect.SideEffectNote(null) is null
            && CommandRedirect.SideEffectNote("  ") is null;
        Console.WriteLine($"  只认未加引号的重定向/管道: {(okDetect ? "OK" : "FAIL")}");

        // ② 接到真实的重定向文案后面：文件工具那条
        var blockedRead = CommandRedirect.TryRedirect("type \"E:\\data\\a.txt\" > out.txt") ?? "";
        var okAppended = blockedRead.Contains("错误: 未执行", StringComparison.Ordinal)
            && blockedRead.Contains("read_file", StringComparison.Ordinal)
            && blockedRead.Contains("整条没有执行", StringComparison.Ordinal)
            && blockedRead.Contains("不要去读", StringComparison.Ordinal);
        Console.WriteLine($"  文件工具重定向补副作用说明: {(okAppended ? "OK" : "FAIL")}");

        // ③ 构建类重定向同样补（模型最容易以为 build 已经跑过了）
        var blockedBuild = CommandRedirect.TryRedirect("dotnet build -c Release > build.log") ?? "";
        var okBuild = blockedBuild.Contains(CommandRedirect.VerificationMarker, StringComparison.Ordinal)
            && blockedBuild.Contains("整条没有执行", StringComparison.Ordinal);
        Console.WriteLine($"  构建类重定向同样补: {(okBuild ? "OK" : "FAIL")}");

        // ④ 不带的正常命令不加这句噪音（回归 3.136 的放行语义）
        var blockedPlain = CommandRedirect.TryRedirect("type \"E:\\data\\a.txt\"") ?? "";
        var okNoNoise = blockedPlain.Contains("错误: 未执行", StringComparison.Ordinal)
            && !blockedPlain.Contains("整条没有执行", StringComparison.Ordinal);
        Console.WriteLine($"  无重定向时不加噪音: {(okNoNoise ? "OK" : "FAIL")}");

        var ok305 = okDetect && okAppended && okBuild && okNoNoise;
        Console.WriteLine($"  【测试 3.305】{(ok305 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestKnowledgeDeliveryTrigger306()
    {
        Console.WriteLine("【测试 3.306】成品写到项目外也算「交付」，触发收尾沉淀提醒");

        // 会话 20261126-135729 全程没调 present：收尾是 copy_file + 正文说明，
        // 于是 ShouldHint 的 presented 永远 false，提醒一次都没发——学到的经验随会话蒸发。
        var root = Path.Combine(Path.GetTempPath(), "skagent-e2e-306-" + Guid.NewGuid().ToString("N")[..8]);
        // 「项目外」的目标目录单列：清理时只删这一层，绝不能在 finally 里对临时目录根动手
        var outsideDir = Path.Combine(Path.GetTempPath(), "skagent-e2e-306-out-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(outsideDir);
            var outside = Path.Combine(outsideDir, "报告.docx");

            static Dictionary<string, object?> Args306(params (string Key, object? Value)[] kv)
            {
                var d = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var (k, v) in kv) d[k] = v;
                return d;
            }

            // ① 复制/写到项目外 = 交付；写到项目内只是改代码
            var okOutside =
                KnowledgeNudge.CountsAsDelivery(true, "copy_file",
                    Args306(("source", ".agent-tmp/build.docx"), ("destination", outside)), root, ".agent-tmp")
                && KnowledgeNudge.CountsAsDelivery(true, "write_file",
                    Args306(("path", outside), ("content", "x")), root, ".agent-tmp")
                && !KnowledgeNudge.CountsAsDelivery(true, "write_file",
                    Args306(("path", "src/a.cs"), ("content", "x")), root, ".agent-tmp")
                && !KnowledgeNudge.CountsAsDelivery(true, "copy_file",
                    Args306(("source", ".agent-tmp/a.txt"), ("destination", "out/a.txt")), root, ".agent-tmp");
            Console.WriteLine($"  写到项目外才算交付: {(okOutside ? "OK" : "FAIL")}");

            // ② 临时目录内的写入不算（那是脚手架，不是成品）；失败/非写类也不算
            var okExclusions =
                !KnowledgeNudge.CountsAsDelivery(true, "write_file",
                    Args306(("path", ".agent-tmp/x.py"), ("content", "x")), root, ".agent-tmp")
                && !KnowledgeNudge.CountsAsDelivery(false, "copy_file",
                    Args306(("source", ".agent-tmp/a"), ("destination", outside)), root, ".agent-tmp")
                && !KnowledgeNudge.CountsAsDelivery(true, "read_file",
                    Args306(("path", outside)), root, ".agent-tmp")
                // replace_in_files 没有单一目标 → 不视为交付（宁可漏提醒，不要每轮催）
                && !KnowledgeNudge.CountsAsDelivery(true, "replace_in_files",
                    Args306(("path", outside)), root, ".agent-tmp")
                && !KnowledgeNudge.CountsAsDelivery(true, "write_file",
                    Args306(("path", outside), ("content", "x")), null, ".agent-tmp");
            Console.WriteLine($"  临时目录/失败/非写类不算: {(okExclusions ? "OK" : "FAIL")}");

            // ③ 触发组合：交付过 + 没记过知识 + 没提醒过（同轮只提醒一次）
            var okShould = KnowledgeNudge.ShouldHint(true, false, false)
                && !KnowledgeNudge.ShouldHint(true, true, false)
                && !KnowledgeNudge.ShouldHint(true, false, true)
                && !KnowledgeNudge.ShouldHint(false, false, false);
            Console.WriteLine($"  触发组合与一次性: {(okShould ? "OK" : "FAIL")}");

            // ④ 两种来源的文案都要如实：present 那条保留旧措辞（3.180 依赖），
            //    非 present 那条不能谎称调用过 present，且都要能被压缩识别为系统注入
            var viaPresent = KnowledgeNudge.Format();
            var viaDelivery = KnowledgeNudge.Format(presented: false);
            var okText = viaPresent.Contains("present", StringComparison.Ordinal)
                && !viaDelivery.Contains("present", StringComparison.Ordinal)
                && viaDelivery.Contains("交付到项目之外", StringComparison.Ordinal)
                && AgentService.IsInjectedPrompt(viaPresent)
                && AgentService.IsInjectedPrompt(viaDelivery)
                && KnowledgeNudge.ConsoleLine(presented: false).Contains("交付成品", StringComparison.Ordinal)
                && KnowledgeNudge.ConsoleLine(presented: false) != KnowledgeNudge.ConsoleLine();
            Console.WriteLine($"  两种来源文案如实且可被压缩识别: {(okText ? "OK" : "FAIL")}");

            var ok306 = okOutside && okExclusions && okShould && okText;
            Console.WriteLine($"  【测试 3.306】{(ok306 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
            try { Directory.Delete(outsideDir, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.307 脚本直接产出的成品也要进索引（会话 20261126-214748）
    //      那次 PDF→Word 的交付物是 python-docx / 构建脚本直接写出来的，全程没走 write_file，
    //      FileChangeJournal 里一条都没有——索引里这个项目看起来「没产出过东西」。
    // -----------------------------------------------------------------
    static void TestScriptDeliverables307()
    {
        Console.WriteLine("【测试 3.307】脚本产出的成品也进跨项目索引");
        var root = Path.Combine(Path.GetTempPath(), "skagent-e2e-307-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(root);
            Directory.CreateDirectory(Path.Combine(root, ".agent-tmp"));
            Directory.CreateDirectory(Path.Combine(root, "out"));

            var started = DateTime.Now.AddSeconds(-2);
            // 会话开始后脚本写出的成品（顶层）
            var deliverable = Path.Combine(root, "DN25安全阀检验报告书.docx");
            var audio = Path.Combine(root, "汇总.mp3");
            File.WriteAllText(deliverable, "docx-bytes");
            File.WriteAllText(audio, "mp3-bytes");
            // 顶层但会话之前就在的旧文件 / 隐藏文件 / 临时目录里的脚本
            var old = Path.Combine(root, "old.txt");
            File.WriteAllText(old, "old");
            File.SetLastWriteTime(old, started.AddHours(-3));
            File.WriteAllText(Path.Combine(root, ".hidden"), "h");
            File.WriteAllText(Path.Combine(root, ".agent-tmp", "gen_report.py"), "print(1)");
            // 子目录里新写的文件不算顶层成品
            File.WriteAllText(Path.Combine(root, "out", "nested.txt"), "n");

            var fresh = ProjectIndex.CollectFreshFiles(root, started, tempDir: ".agent-tmp");
            var names = fresh.Select(a => a.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
            var okFresh = names.SequenceEqual(["DN25安全阀检验报告书.docx", "汇总.mp3"])
                && fresh.All(a => !string.IsNullOrWhiteSpace(a.Sha256) && a.Size > 0)
                && fresh.All(a => !a.Name.StartsWith('.'));
            Console.WriteLine($"  顶层新文件被登记（旧文件/隐藏/临时目录/子目录不算）: {(okFresh ? "OK" : "FAIL")}");

            // 会话开始时间缺省（续聊前 / 首启用）时整段跳过，不能把整个目录当成「本次产出」
            var okSkip = ProjectIndex.CollectFreshFiles(root, DateTime.MinValue, tempDir: ".agent-tmp").Count == 0
                && ProjectIndex.CollectFreshFiles(null, started, tempDir: ".agent-tmp").Count == 0
                && ProjectIndex.CollectFreshFiles(root, started, max: 0, tempDir: ".agent-tmp").Count == 0;
            Console.WriteLine($"  缺开始时间/根目录/上限时不扫: {(okSkip ? "OK" : "FAIL")}");

            // 两批来源合并：改动日记那份优先（有准确 SHA256），同名不重复；脚本大文件无哈希时按名字去重
            var journal = new List<ProjectIndex.ArtifactRecord>
            {
                new() { Sha256 = "AAA", Name = "a.txt", Size = 1, At = started },
            };
            var scanned = new List<ProjectIndex.ArtifactRecord>
            {
                new() { Sha256 = "AAA", Name = "a.txt", Size = 1, At = started },       // 同一份
                new() { Sha256 = "", Name = "big.bin", Size = 999_999_999, At = started },
                new() { Sha256 = "", Name = "big.bin", Size = 999_999_999, At = started }, // 无哈希按名字去重
                new() { Sha256 = "BBB", Name = "b.docx", Size = 2, At = started },
            };
            var union = ProjectIndex.UnionArtifacts(journal, scanned);
            var okUnion = union.Count == 3
                && union[0].Sha256 == "AAA"
                && union.Any(a => a.Name == "big.bin" && a.Sha256.Length == 0)
                && union.Count(a => a.Name == "big.bin") == 1
                && union.Any(a => a.Name == "b.docx");
            Console.WriteLine($"  两批来源合并（哈希/名字各自去重）: {(okUnion ? "OK" : "FAIL")}");

            // 合并进旧卡片：仍然按并集保留历史产出，超出上限从尾部截断
            var existing = new ProjectIndex.ProjectRecord
            {
                Key = "k307", Path = root,
                Artifacts = [new ProjectIndex.ArtifactRecord { Sha256 = "OLD", Name = "last-week.xlsx", Size = 3 }],
            };
            var merged = ProjectIndex.Merge(existing, new ProjectIndex.ProjectRecord
            {
                Key = "k307", Path = root, Artifacts = union,
            });
            var okMerge = merged.Artifacts.Count == 4
                && merged.Artifacts[0].Sha256 == "AAA"
                && merged.Artifacts[^1].Name == "last-week.xlsx";
            Console.WriteLine($"  合并保留历史产出: {(okMerge ? "OK" : "FAIL")}");

            // 概览里大文件如实写「未算哈希」，不写空的 sha256
            var overview = ProjectIndex.FormatOverview(
            [
                new ProjectIndex.ProjectRecord
                {
                    Key = "k307", Path = @"E:\proj", LastActive = DateTime.Now, Title = "PDF转Word",
                    Artifacts = [new ProjectIndex.ArtifactRecord { Sha256 = "", Name = "big.bin", Size = 1024 * 1024 }],
                },
            ], Path.Combine(root, "_index"));
            var okOverview = overview.Contains("big.bin（1.0 MB，未算哈希）", StringComparison.Ordinal)
                && !overview.Contains("sha256 ", StringComparison.Ordinal);
            Console.WriteLine($"  大文件概览如实标注: {(okOverview ? "OK" : "FAIL")}");

            var ok307 = okFresh && okSkip && okUnion && okMerge && okOverview;
            Console.WriteLine($"  【测试 3.307】{(ok307 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.308 `dir` 指向文件时改给 glob（会话 20261126-214748）
    //      模型用 `dir "DN25…报告.docx"` 想看一个自己刚写出的文件，被重定向到
    //      list_files 列那个文件，而 list_files 对文件只会回「路径是文件，不能当目录用」——
    //      照做一遍、再被劝回来，白跑两步。形状判据全是纯函数，不需要真实文件。
    // -----------------------------------------------------------------
    static void TestListFileTarget308()
    {
        Console.WriteLine("【测试 3.308】列目录命令指向文件时改给 glob");

        // ① 文件名 / 带目录的文件 → 只给 glob，不再给会失败的那条 list_files
        var file308 = CommandRedirect.TryRedirect("dir /b \"DN25安全阀检验报告书.docx\"") ?? "";
        var okFile = file308.Contains("glob(pattern=\"DN25安全阀检验报告书.docx\")", StringComparison.Ordinal)
            && !file308.Contains("list_files(dir=\"DN25安全阀检验报告书.docx\")", StringComparison.Ordinal)
            && file308.Contains("错误: 未执行", StringComparison.Ordinal)
            && file308.Contains("其实是名字里带点的目录", StringComparison.Ordinal);
        Console.WriteLine($"  文件名 → glob: {(okFile ? "OK" : "FAIL")}");

        // ② 带目录的文件：pattern 只取文件名，目录进 path；/s 递归时加 **/
        var nested308 = CommandRedirect.TryRedirect("dir out\\report.docx") ?? "";
        var okNested = nested308.Contains("glob(path=\"out\", pattern=\"report.docx\")", StringComparison.Ordinal);
        var recursive308 = CommandRedirect.TryRedirect("dir /s out\\report.docx") ?? "";
        var okRecursive = recursive308.Contains("glob(path=\"out\", pattern=\"**/report.docx\")", StringComparison.Ordinal);
        Console.WriteLine($"  目录 + 文件名（含 /s）: {(okNested && okRecursive ? "OK" : "FAIL")}");

        // ③ shell 通配符同理：本来就要按名字找，交给 glob 而不是 shell 展开
        var wild308 = CommandRedirect.TryRedirect("ls *.docx") ?? "";
        var okWild = wild308.Contains("glob(pattern=\"*.docx\")", StringComparison.Ordinal)
            && !wild308.Contains("list_files(dir=\"*.docx\")", StringComparison.Ordinal);
        Console.WriteLine($"  通配符 → glob: {(okWild ? "OK" : "FAIL")}");

        // ④ 目录名不能误判：名字里的点不算扩展名；普通目录照旧走 list_files
        var dotted308 = CommandRedirect.TryRedirect("dir .github") ?? "";
        var plain308 = CommandRedirect.TryRedirect("dir assets") ?? "";
        var okDir = dotted308.Contains("list_files(dir=\".github\")", StringComparison.Ordinal)
            && !dotted308.Contains("glob(pattern=\".github\"", StringComparison.Ordinal)
            && plain308.Contains("list_files(dir=\"assets\")", StringComparison.Ordinal);
        Console.WriteLine($"  目录名不误判: {(okDir ? "OK" : "FAIL")}");

        // ⑤ 判据本身：版本号式 / 隐藏目录 / 末尾点 都不是文件
        var okPredicate = CommandRedirect.LooksLikeFileTarget("a.docx")
            && CommandRedirect.LooksLikeFileTarget("报告 2026.docx")
            && CommandRedirect.LooksLikeFileTarget("setup.exe")
            && !CommandRedirect.LooksLikeFileTarget(".github")
            && !CommandRedirect.LooksLikeFileTarget("v1.2")
            && !CommandRedirect.LooksLikeFileTarget("trailing.")
            && !CommandRedirect.LooksLikeFileTarget("assets")
            && CommandRedirect.LooksLikeWildcard("*.cs")
            && !CommandRedirect.LooksLikeWildcard("src");
        Console.WriteLine($"  形状判据: {(okPredicate ? "OK" : "FAIL")}");

        var ok308 = okFile && okNested && okRecursive && okWild && okDir && okPredicate;
        Console.WriteLine($"  【测试 3.308】{(ok308 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestWholeCommandSideEffect309()
    {
        Console.WriteLine("【测试 3.309】副作用提示看整条命令，不看命中的那一段");

        // 会话 20261127-082058 第 82 步：`py … > .agent-tmp\o2.txt 2>&1 & findstr …`
        // 命中的是**后一段**（既没重定向也没管道），旧实现据此判定「没有副作用」而不补提示，
        // 模型下一步照样去 grep o2.txt → 路径不存在。重定向在前一段，整条命令其实一个字都没写。
        var cross = CommandRedirect.TryRedirect(
            "py gen.py > .agent-tmp\\o2.txt 2>&1 & findstr /C:x .agent-tmp\\o2.txt") ?? "";
        var okCross = cross.Contains("错误: 未执行", StringComparison.Ordinal)
            && cross.Contains("整条没有执行", StringComparison.Ordinal);
        Console.WriteLine($"  重定向在前一段、命中在后一段: {(okCross ? "OK" : "FAIL")}");

        // 反过来也一样：命中前一段、重定向在后一段
        var reversed = CommandRedirect.TryRedirect("type a.txt & py gen.py > out.txt") ?? "";
        var okReversed = reversed.Contains("错误: 未执行", StringComparison.Ordinal)
            && reversed.Contains("整条没有执行", StringComparison.Ordinal);
        Console.WriteLine($"  重定向在后一段: {(okReversed ? "OK" : "FAIL")}");

        // 整条都没有重定向/管道时不补（回归 3.305 的「不加噪音」）
        var plain = CommandRedirect.TryRedirect("type a.txt & findstr foo b.txt") ?? "";
        var okPlain = plain.Contains("错误: 未执行", StringComparison.Ordinal)
            && !plain.Contains("整条没有执行", StringComparison.Ordinal);
        Console.WriteLine($"  整条无重定向时不加: {(okPlain ? "OK" : "FAIL")}");

        // 建议不能指向「本应产生、此刻并不存在」的文件（实测第 82 步的两条指令打架）
        var produced = CommandRedirect.RedirectTargets(
            "py gen.py > .agent-tmp\\o2.txt 2>&1 & findstr /C:x .agent-tmp\\o2.txt");
        var okProduced = produced.Count == 1 && produced[0] == ".agent-tmp\\o2.txt";
        var blanked = CommandRedirect.BlankProducedTargets(
            "建议: grep(pattern=\"x\", path=\".agent-tmp\\o2.txt\")", produced);
        var okBlank = blanked.Contains("path=\"...\"", StringComparison.Ordinal)
            && !blanked.Contains("o2.txt", StringComparison.Ordinal);
        Console.WriteLine($"  建议不指向不存在的产物: {(okProduced && okBlank ? "OK" : "FAIL")}");

        // 会话原句的最终形态：搜索词来自 /C:，路径是占位符，且两条指令不再打架
        var real = CommandRedirect.TryRedirect(
            "py -3 .agent-tmp\\dump.py .agent-tmp\\out.pdf > .agent-tmp\\o2.txt 2>&1 & "
            + "findstr /C:\"报告编号\" /C:\"GB/T\" /C:\"2026\" /C:\"A1\" /C:\"氧\" .agent-tmp\\o2.txt") ?? "";
        var okReal = real.Contains("pattern=\"报告编号|GB/T|2026|A1|氧\"", StringComparison.Ordinal)
            && real.Contains("path=\"...\"", StringComparison.Ordinal)
            && !real.Contains("o2.txt", StringComparison.Ordinal)
            && real.Contains("整条没有执行", StringComparison.Ordinal)
            && real.Contains("把前半段单独用 run_command 跑一次", StringComparison.Ordinal);
        Console.WriteLine($"  会话原句最终文案自洽: {(okReal ? "OK" : "FAIL")}");

        var ok309 = okCross && okReversed && okPlain && okProduced && okBlank && okReal;
        Console.WriteLine($"  【测试 3.309】{(ok309 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestFindstrPatterns310()
    {
        Console.WriteLine("【测试 3.310】findstr 的 /C: 搜索词要变成 grep 的 pattern，文件路径不能顶替");

        // 会话 20261127-082058 第 82 步：`findstr /C:"报告编号" /C:"GB/T" … .agent-tmp\o2.txt`
        // 旧实现跳过所有 / 开头的词，只剩文件路径 → grep(pattern=".agent-tmp\o2.txt")，搜不到任何东西。
        var multi = CommandRedirect.TryRedirect(
            "findstr /C:\"报告编号\" /C:\"GB/T\" .agent-tmp\\o2.txt") ?? "";
        var okMulti = multi.Contains("pattern=\"报告编号|GB/T\"", StringComparison.Ordinal)
            && multi.Contains("path=\".agent-tmp\\o2.txt\"", StringComparison.Ordinal);
        Console.WriteLine($"  /C: 多个搜索词 + 文件路径: {(okMulti ? "OK" : "FAIL")}");

        // 位置参数形态：最后一个才是被搜文件，其余是搜索词
        var positional = CommandRedirect.TryRedirect("findstr /I foo bar.txt") ?? "";
        var okPositional = positional.Contains("pattern=\"foo\"", StringComparison.Ordinal)
            && positional.Contains("path=\"bar.txt\"", StringComparison.Ordinal);
        Console.WriteLine($"  位置参数：最后一个是文件: {(okPositional ? "OK" : "FAIL")}");

        // /C: 搜索词 + 仅一个位置参数 → 那个位置参数必然是文件
        var onePositional = CommandRedirect.TryRedirect("findstr /C:x .\\a.txt") ?? "";
        var okOne = onePositional.Contains("pattern=\"x\"", StringComparison.Ordinal)
            && onePositional.Contains("path=\".\\a.txt\"", StringComparison.Ordinal);
        Console.WriteLine($"/C: + 仅一个位置参数: {(okOne ? "OK" : "FAIL")}");

        // /R 是正则：不能再转义（否则 ^foo 变成匹配字面量「^foo」）；字面量形态必须转义
        var regexMode = CommandRedirect.TryRedirect("findstr /R \"^foo\" a.txt") ?? "";
        var literalMode = CommandRedirect.TryRedirect("findstr \"^foo\" a.txt") ?? "";
        var okRegex = regexMode.Contains("pattern=\"^foo\"", StringComparison.Ordinal)
            && literalMode.Contains("pattern=\"\\^foo\"", StringComparison.Ordinal);
        Console.WriteLine($"  /R 正则不转义、字面量转义: {(okRegex ? "OK" : "FAIL")}");

        // 分不清有无文件（只有一个位置参数、也没有 /C:）时按搜索词处理，不猜路径
        var ambiguous = CommandRedirect.FindstrSearchTerms(CommandRedirect.Tokenize("findstr foo"));
        var okAmbiguous = ambiguous.Pattern == "foo" && ambiguous.Path is null;
        Console.WriteLine($"  只剩一个位置参数时不当路径: {(okAmbiguous ? "OK" : "FAIL")}");

        // /G: 的搜索词在文件里：不能编 pattern，但也**不能**把被搜文件当搜索词（本方法要修的正是这个）
        var fromFile = CommandRedirect.TryRedirect("findstr /G:keys.txt .agent-tmp\\o2.txt") ?? "";
        var okFromFile = fromFile.Contains("path=\".agent-tmp\\o2.txt\"", StringComparison.Ordinal)
            && !fromFile.Contains("pattern=\"keys.txt\"", StringComparison.Ordinal)
            && !fromFile.Contains("pattern=\".agent-tmp\\o2.txt\"", StringComparison.Ordinal);
        Console.WriteLine($"/G: 不猜搜索词、路径不顶替: {(okFromFile ? "OK" : "FAIL")}");

        var ok310 = okMulti && okPositional && okOne && okRegex && okAmbiguous && okFromFile;
        Console.WriteLine($"  【测试 3.310】{(ok310 ? "全部 OK" : "存在失败项")}\n");
    }

    static void TestWorkdirAbsoluteTarget311()
    {
        Console.WriteLine("【测试 3.311】工作目录下的 target 在建议行里展开成绝对路径");

        // 会话 20261127-115600 第 36→39 步：命令在 Admin 目录下执行，旧建议给相对路径 + 末尾一句
        // 「上面的 target 请直接写成该目录」；模型只跟第一条 → run_build 以项目根解析 →
        // 「目标不存在」（第 37 步），重试旧参数又被护栏拦掉（第 38 步），白烧三步。
        var workdir = Path.Combine(Path.GetTempPath(), "skagent-e2e-311");
        var workdirFull = Path.GetFullPath(workdir);
        var expected = Path.GetFullPath(Path.Combine(workdir, "X.csproj"));

        var relative = CommandRedirect.TryRedirect("dotnet build X.csproj -c Release", null, workdir) ?? "";
        var okRelative = relative.Contains($"target=\"{expected}\"", StringComparison.Ordinal)
            && relative.Contains("已按该目录展开成完整路径", StringComparison.Ordinal)
            && !relative.Contains("上面的 target", StringComparison.Ordinal);
        Console.WriteLine($"  相对 target 展开成绝对: {(okRelative ? "OK" : "FAIL")}");

        // 没给 target：该目录本身就是等价 target（BuildPlugin 会从那里向上找标记文件）
        var noTarget = CommandRedirect.TryRedirect("dotnet test", null, workdir) ?? "";
        var okNoTarget = noTarget.Contains($"target=\"{workdirFull}\"", StringComparison.Ordinal);
        Console.WriteLine($"  无 target 时用该目录: {(okNoTarget ? "OK" : "FAIL")}");

        // 已是绝对路径：原样保留，不再拼一次（加引号：临时目录可能带空格，不能让分词把路径拆开）
        var absolute = CommandRedirect.TryRedirect($"dotnet build \"{expected}\"", null, workdir) ?? "";
        var okAbsolute = absolute.Contains($"target=\"{expected}\"", StringComparison.Ordinal);
        Console.WriteLine($"  绝对 target 原样保留: {(okAbsolute ? "OK" : "FAIL")}");

        // 文件工具那条提示不变：相对路径仍以项目根为基准，不能把它也展开
        var file = CommandRedirect.TryRedirect("type a.txt", null, workdir) ?? "";
        var okFile = file.Contains("文件工具的相对路径以项目根为基准", StringComparison.Ordinal)
            && !file.Contains("已按该目录展开成完整路径", StringComparison.Ordinal);
        Console.WriteLine($"  文件工具提示保持原样: {(okFile ? "OK" : "FAIL")}");

        var ok311 = okRelative && okNoTarget && okAbsolute && okFile;
        Console.WriteLine($"  【测试 3.311】{(ok311 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.312 重定向建议里的每个参数名都必须是工具的**真实形参**
    //      会话 20261127-141257：ListMessage 一直写 list_files(path="…")，而工具的形参是 dir。
    //      ToolBinder 对未知键静默忽略（Llm/ToolBinding.cs），于是照抄建议的工具照常成功、
    //      只是列的是基础目录——一个看起来成功的错答案，比报错更难发现。
    //      这里不逐个字符串比对，而是拿工具表里**真实的** ToolFunction.Parameters 去核对建议行。
    // -----------------------------------------------------------------
    static void TestRedirectAdviceParams312()
    {
        Console.WriteLine("【测试 3.312】重定向建议的参数名与工具形参一致");

        // ① 真实工具表：只建参数校验用得到的那两个插件（构造只读元数据，不执行任何工具）
        var baseDir = Path.Combine(Path.GetTempPath(), "skagent-e2e-312");
        Directory.CreateDirectory(baseDir);
        var tools = new ToolRegistry();
        tools.Plugins.Add(ToolPlugin.FromObject(
            new FileSystemPlugin(baseDir, approveChanges: false), AgentService.ToolJsonOptions));
        tools.Plugins.Add(ToolPlugin.FromObject(
            new CommandPlugin(baseDir, baseDir, maxOutputChars: 4000), AgentService.ToolJsonOptions));
        tools.Plugins.Add(ToolPlugin.FromObject(
            new BuildPlugin(baseDir, baseDir), AgentService.ToolJsonOptions));

        // ② 检查器：从 "建议: …" 行里取工具名与形参名，与工具表逐一核对
        static List<(string Tool, string Param)> AdviceParams(string message)
        {
            var found = new List<(string, string)>();
            foreach (var line in message.Split('\n'))
            {
                if (!line.StartsWith("建议: ", StringComparison.Ordinal)) continue;
                foreach (System.Text.RegularExpressions.Match m in
                         System.Text.RegularExpressions.Regex.Matches(line, @"\b([a-z_]+)\(([^)]*)"))
                {
                    var tool = m.Groups[1].Value;
                    foreach (System.Text.RegularExpressions.Match p in
                             System.Text.RegularExpressions.Regex.Matches(m.Groups[2].Value, @"([A-Za-z_]+)\s*="))
                        found.Add((tool, p.Groups[1].Value));
                }
            }
            return found;
        }

        var samples = new[]
        {
            "dir assets",
            "dir /s /b assets",
            "ls -la src",
            "powershell -Command \"Get-ChildItem -Path . -Recurse -Filter *.dart\"",
            "type a.txt",
            "copy a.txt b.txt",
            "del old.txt",
            "echo x > out.txt",
            "findstr foo bar.txt",
            "powershell -Command \"Get-Content a.txt\"",
            "dotnet build X.csproj",
            "timeout /t 30",
        };
        var bad = new List<string>();
        var checkedCount = 0;
        foreach (var sample in samples)
        {
            var advice = CommandRedirect.TryRedirect(sample) ?? "";
            foreach (var (toolName, param) in AdviceParams(advice))
            {
                // 建议里的「对话式」工具名（占位符 <模式> 之类不算参数）必须能查到；查不到说明建议不可执行
                if (!tools.TryGetFunction(null, toolName, out var fn))
                {
                    bad.Add($"{sample} → 建议里的工具 {toolName} 不在工具表中");
                    continue;
                }
                checkedCount++;
                if (!fn.Parameters.Any(p => string.Equals(p.Name, param, StringComparison.OrdinalIgnoreCase)))
                    bad.Add($"{sample} → {toolName}.{param} 不是形参（实际: {string.Join(", ", fn.Parameters.Select(p => p.Name))}）");
            }
        }
        Console.WriteLine($"  建议行参数名逐项核对（{checkedCount} 处）: {(bad.Count == 0 ? "OK" : "FAIL")}");
        foreach (var b in bad) Console.WriteLine($"    {b}");

        // ③ 具体回归：list_files 的形参叫 dir，建议里不能出现 path=
        var dir312 = CommandRedirect.TryRedirect("dir assets") ?? "";
        var okDir312 = dir312.Contains("list_files(dir=\"assets\")", StringComparison.Ordinal)
            && !dir312.Contains("list_files(path=", StringComparison.Ordinal);
        Console.WriteLine($"  list_files 用 dir=: {(okDir312 ? "OK" : "FAIL")}");

        // ④ 副作用占位符同样要认 dir=（否则建议会指向本应产生、此刻不存在的文件）
        var blanked312 = CommandRedirect.BlankProducedTargets(
            "建议: list_files(dir=\"o2.txt\") 列一层目录", ["o2.txt"]);
        var okBlank312 = blanked312.Contains("dir=\"...\"", StringComparison.Ordinal)
            && !blanked312.Contains("o2.txt", StringComparison.Ordinal);
        Console.WriteLine($"  占位符覆盖 dir=: {(okBlank312 ? "OK" : "FAIL")}");

        var ok312 = bad.Count == 0 && checkedCount >= 10 && okDir312 && okBlank312;
        Console.WriteLine($"  【测试 3.312】{(ok312 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.313 二进制文件的「先读后写」：read_file / strings 都要记账，但只记 Partial
    //      会话 20261127-141257：copy_file 覆盖已存在的 UD.7z 连续两次被「未读取就尝试修改」拒绝，
    //      strings 读了也没用（它不记账），模型最后写 python `shutil.copy` 绕过——正是
    //      PathAccessPolicy.NoShellWorkaroundNote 明令禁止的那条路。二进制读不出正文，
    //      但「看过这个文件」这件事必须落地；同时 write_file 的整篇覆盖不能被这次记账放水。
    // -----------------------------------------------------------------
    static void TestBinaryReadBeforeWrite313()
    {
        Console.WriteLine("【测试 3.313】二进制文件的先读后写（读记账 + 文本工具仍拒绝）");

        var dir313 = Path.Combine(Path.GetTempPath(), "skagent-e2e-313");
        try
        {
            Directory.CreateDirectory(dir313);
            var reads313 = new ReadRegistry();
            var fs313 = new FileSystemPlugin(dir313, approveChanges: false, reads: reads313);

            // 造一个真二进制：PNG 头 + NUL（read_file 的解码后文本必含 NUL）
            var blob313 = new byte[512];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(blob313, 0);
            "skagent-e2e-binary-marker"u8.ToArray().CopyTo(blob313, 16);
            File.WriteAllBytes(Path.Combine(dir313, "UD.7z"), blob313);
            File.WriteAllBytes(Path.Combine(dir313, "new.7z"), blob313);

            // ① 没读过就覆盖：拒绝，且文案必须指向 strings（不能还叫人去 read_file 读二进制）
            var blind313 = fs313.CopyFile("new.7z", "UD.7z");
            var okBlind313 = blind313.Contains("未读取", StringComparison.Ordinal)
                && blind313.Contains("strings", StringComparison.Ordinal)
                && !blind313.Contains("请先 read_file", StringComparison.Ordinal)
                && fs313.DeleteFile("UD.7z").Contains("未读取", StringComparison.Ordinal);

            // ② read_file 读到二进制：如实拒绝，但要记 Partial（不是 Complete——正文没看到）
            var read313 = fs313.ReadFile("UD.7z");
            var okReadRecorded313 = read313.Contains("按文本读取只会得到乱码", StringComparison.Ordinal)
                && reads313.Check(Path.Combine(dir313, "UD.7z")) == ReadRegistry.ReadState.Partial;
            Console.WriteLine($"  read_file 记账为 Partial: {(okReadRecorded313 ? "OK" : "FAIL")}");

            // ③ 文本工具对二进制始终不适用：write_file 要求整篇（Partial 不够）、
            //    edit_file / append_file 是「读过就放行」但内容根本写不进去，必须自己拒绝
            var write313 = fs313.WriteFile("UD.7z", "文本内容");
            var edit313 = fs313.EditFile("UD.7z", [new FileSystemPlugin.EditOperation { OldText = "x", NewText = "y" }]);
            var append313 = fs313.AppendFile("UD.7z", "追加");
            var okTextTools313 = write313.Contains("是二进制文件，write_file 只能写文本", StringComparison.Ordinal)
                && edit313.Contains("是二进制文件，edit_file 只能改文本", StringComparison.Ordinal)
                && append313.Contains("是二进制文件，append_file 只能追加文本", StringComparison.Ordinal)
                && File.ReadAllBytes(Path.Combine(dir313, "UD.7z")).AsSpan().SequenceEqual(blob313);
            Console.WriteLine($"  文本工具仍拒绝且文件未变: {(okTextTools313 ? "OK" : "FAIL")}");

            // ④ copy_file 覆盖 / delete_file 放行（这才是二进制的正确改法）
            var copy313 = fs313.CopyFile("new.7z", "UD.7z");
            var okCopy313 = copy313.StartsWith("已覆盖复制", StringComparison.Ordinal)
                && File.ReadAllBytes(Path.Combine(dir313, "UD.7z")).AsSpan().SequenceEqual(blob313);
            var del313 = fs313.DeleteFile("UD.7z");
            var okDel313 = del313.StartsWith("已删除", StringComparison.Ordinal)
                && !File.Exists(Path.Combine(dir313, "UD.7z"));
            Console.WriteLine($"  复制覆盖 / 删除放行: {(okCopy313 && okDel313 ? "OK" : "FAIL")}");

            // ⑤ strings 读过同样放行：copy_file 覆盖前不会再被「未读取」挡回
            File.WriteAllBytes(Path.Combine(dir313, "data.bin"), blob313);
            File.WriteAllBytes(Path.Combine(dir313, "data2.bin"), blob313);
            var strings313 = fs313.Strings("data.bin");
            var okStrings313 = !strings313.StartsWith("读取失败", StringComparison.Ordinal)
                && reads313.Check(Path.Combine(dir313, "data.bin")) == ReadRegistry.ReadState.Partial;
            var copy2_313 = fs313.CopyFile("data2.bin", "data.bin");
            Console.WriteLine($"  strings 记账后复制覆盖放行: {(okStrings313 && copy2_313.StartsWith("已覆盖复制", StringComparison.Ordinal) ? "OK" : "FAIL")}");

            // ⑥ 文本文件不受影响：未读拒绝的老文案保持原样（二进制分流不能误伤文本）
            File.WriteAllText(Path.Combine(dir313, "note.txt"), "原文", new System.Text.UTF8Encoding(false));
            var textBlind313 = fs313.WriteFile("note.txt", "覆盖");
            var okTextUnchanged313 = textBlind313.Contains("请先 read_file 读一遍确认现有内容", StringComparison.Ordinal)
                && !textBlind313.Contains("二进制", StringComparison.Ordinal)
                && File.ReadAllText(Path.Combine(dir313, "note.txt")) == "原文";
            Console.WriteLine($"  文本文件提示保持原样: {(okTextUnchanged313 ? "OK" : "FAIL")}");

            // ⑦ 无 BOM 的 UTF-16 文本：字节里有 NUL，但 read_file 能正常读，不能被当成二进制
            var utf16Path313 = Path.Combine(dir313, "utf16.txt");
            File.WriteAllText(utf16Path313, string.Concat(Enumerable.Repeat("宽字符日志行\r\n", 64)), new System.Text.UnicodeEncoding(false, false));
            var readUtf16_313 = fs313.ReadFile("utf16.txt");
            var okUtf16313 = !readUtf16_313.Contains("二进制", StringComparison.Ordinal)
                && readUtf16_313.Contains("宽字符日志行", StringComparison.Ordinal)
                && FileSystemPlugin.IsBinaryBytes(blob313)
                && !FileSystemPlugin.IsBinaryBytes(File.ReadAllBytes(utf16Path313));
            Console.WriteLine($"  UTF-16 文本不误判: {(okUtf16313 ? "OK" : "FAIL")}");

            var ok313 = okBlind313 && okReadRecorded313 && okTextTools313 && okCopy313 && okDel313
                && okStrings313 && copy2_313.StartsWith("已覆盖复制", StringComparison.Ordinal)
                && okTextUnchanged313 && okUtf16313;
            Console.WriteLine($"  【测试 3.313】{(ok313 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir313, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.314 超过 2MB 上限时的建议按文件类型分流
    //      同一个「过大」结论，文本文件该叫它 read_file 分段读；二进制（压缩包/可执行文件/大图片）
    //      叫它 read_file 只会再撞一次「按文本读取只会得到乱码」，白白多一轮。
    //      判定只看文件头 8KB，不能为了挑一句提示把 2MB+ 整份读进来。
    // -----------------------------------------------------------------
    static void TestLargeFileAdvice314()
    {
        Console.WriteLine("【测试 3.314】超限建议按二进制/文本分流（grep / file_outline）");

        var dir314 = Path.Combine(Path.GetTempPath(), "skagent-e2e-314");
        try
        {
            Directory.CreateDirectory(dir314);
            var fs314 = new FileSystemPlugin(dir314, approveChanges: false);
            // 略超 2MB：文本按行写，二进制在头部塞 NUL
            var textLines314 = Enumerable.Repeat("plain text line for grep", 90_000).ToArray();
            File.WriteAllText(Path.Combine(dir314, "big.log"), string.Join("\n", textLines314), new System.Text.UTF8Encoding(false));
            var bin314 = new byte[2 * 1024 * 1024 + 4096];
            bin314[0] = 0x1F; bin314[1] = 0x8B;   // gzip 头，第 3 字节起是 0（NUL）
            File.WriteAllBytes(Path.Combine(dir314, "big.bin"), bin314);

            var textAdvice314 = fs314.Grep("needle", path: "big.log");
            var binAdvice314 = fs314.Grep("needle", path: "big.bin");
            var okGrep314 = textAdvice314.Contains("请用 read_file 分段读取", StringComparison.Ordinal)
                && !textAdvice314.Contains("strings", StringComparison.Ordinal)
                && binAdvice314.Contains("strings(path=…)", StringComparison.Ordinal)
                && !binAdvice314.Contains("请用 read_file 分段读取", StringComparison.Ordinal);
            Console.WriteLine($"  grep 超限建议分流: {(okGrep314 ? "OK" : "FAIL")}");

            var textOutline314 = fs314.FileOutline("big.log");
            var binOutline314 = fs314.FileOutline("big.bin");
            var okOutline314 = textOutline314.Contains("请用 read_file 分段读取", StringComparison.Ordinal)
                && !textOutline314.Contains("strings", StringComparison.Ordinal)
                && binOutline314.Contains("strings(path=…)", StringComparison.Ordinal)
                && !binOutline314.Contains("请用 read_file 分段读取", StringComparison.Ordinal);
            Console.WriteLine($"  file_outline 超限建议分流: {(okOutline314 ? "OK" : "FAIL")}");

            // 二进制但仍然 ≤2MB：用户点名搜它时也要指路 strings（这一条没有大小前提）
            var smallBin314 = new byte[64];
            smallBin314[0] = 0x00;
            File.WriteAllBytes(Path.Combine(dir314, "small.bin"), smallBin314);
            var smallBinAdvice314 = fs314.Grep("x", path: "small.bin");
            var okSmall314 = smallBinAdvice314.Contains("无法用 grep 搜索", StringComparison.Ordinal)
                && smallBinAdvice314.Contains("strings(path=…)", StringComparison.Ordinal);
            Console.WriteLine($"  小二进制也指路 strings: {(okSmall314 ? "OK" : "FAIL")}");

            var ok314 = okGrep314 && okOutline314 && okSmall314;
            Console.WriteLine($"  【测试 3.314】{(ok314 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir314, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.315 wait_command 的两处口径错误
    //      会话 20261127-141257：17:46:04 的 wait_command 报「PID 56484 已结束（耗时 481.6s）」，
    //      而该任务从启动算起已经跑了 30 分钟（完成通知与 job/settled 都是 30m02s），
    //      且日志文件在此后 12 分钟里还在增长——进程根本没结束。
    //      ① 耗时算的是「这一次 wait 等了多久」，不是任务活了多久；
    //      ② 等到的只是启动器（cmd.exe）退出，输出泵还在读 = 派生进程仍持有管道，此时不能宣告结束。
    // -----------------------------------------------------------------
    static void TestWaitCommandLifetime315()
    {
        Console.WriteLine("【测试 3.315】wait_command 的耗时口径与提前宣告结束");

        var dir315 = Path.Combine(Path.GetTempPath(), "skagent-e2e-315");
        var reg315 = new BackgroundCommandRegistry();
        var isWin315 = OperatingSystem.IsWindows();
        try
        {
            Directory.CreateDirectory(dir315);

            // ① 任务先跑了 ~3 秒，第二次 wait 才等到它：耗时必须是任务寿命，不是这次调用的几毫秒
            var slow315 = isWin315 ? "ping -n 4 127.0.0.1 > nul" : "sleep 3";
            var (okStart315, msg315) = reg315.Start(slow315, dir315, dir315);
            var pid315 = ParsePid(msg315);
            var first315 = okStart315 && pid315 > 0
                ? reg315.WaitAsync(pid315, 1200, 5, CancellationToken.None).GetAwaiter().GetResult()
                : "";
            var second315 = pid315 > 0
                ? reg315.WaitAsync(pid315, 20000, 5, CancellationToken.None).GetAwaiter().GetResult()
                : "";
            var seconds315 = System.Text.RegularExpressions.Regex.Match(second315, @"已结束（耗时 ([\d.]+)s）") is { Success: true } m315
                ? double.Parse(m315.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)
                : -1;
            var okLifetime315 = first315.Contains("仍在运行", StringComparison.Ordinal)
                && second315.StartsWith("退出码: 0", StringComparison.Ordinal)
                && seconds315 >= 2.5;   // 第一次就等了 1.2s，任务总共 ~3s；旧实现只会报「~0.0s」
            Console.WriteLine($"  耗时按任务寿命计（实测 {seconds315:F1}s）: {(okLifetime315 ? "OK" : "FAIL")}");

            // ② 启动器先退、输出泵还在读：此时子进程仍持有管道，不能报「已结束」
            if (isWin315)
            {
                // start /b 立刻返回，ping 子进程继承父进程的 stdout（管道），4 次回显约 3 秒
                var (okStart316, msg316) = reg315.Start("start /b ping -n 4 127.0.0.1", dir315, dir315);
                var pid316 = ParsePid(msg316);
                var premature315 = okStart316 && pid316 > 0
                    ? reg315.WaitAsync(pid316, 15000, 5, CancellationToken.None).GetAwaiter().GetResult()
                    : "";
                var okPremature315 = premature315.Contains("输出仍在继续", StringComparison.Ordinal)
                    && !premature315.Contains("已结束（耗时", StringComparison.Ordinal)
                    && !premature315.StartsWith("退出码: 0", StringComparison.Ordinal);
                // 子进程收尾后，同一个 PID 再等一次要能正常结算
                // 清单（list_commands / /bashes）必须用同一条判据：此刻启动器已退、泵仍在读，
                // 条目标成「已退出」会让用户以为任务结束、不再等它。
                var listedRunning315 = pid316 > 0 && reg315.List().Any(s => s.Pid == pid316 && s.Running);
                var settled315 = pid316 > 0
                    ? reg315.WaitAsync(pid316, 20000, 5, CancellationToken.None).GetAwaiter().GetResult()
                    : "";
                var okLateSettle315 = settled315.Contains("已结束（耗时", StringComparison.Ordinal);
                Console.WriteLine($"  派生进程未收完时不宣告结束: {(okPremature315 ? "OK" : "FAIL")}");
                Console.WriteLine($"  收尾后仍能正常结算: {(okLateSettle315 ? "OK" : "FAIL")}");
                Console.WriteLine($"  清单口径一致: {(listedRunning315 ? "OK" : "FAIL")}");
                if (!(okPremature315 && okLateSettle315))
                {
                    Console.WriteLine($"    premature: {premature315.Replace("\n", " | ")}");
                    Console.WriteLine($"    settled:   {settled315.Replace("\n", " | ")}");
                }
                var ok315 = okLifetime315 && okPremature315 && okLateSettle315 && listedRunning315;
                Console.WriteLine($"  【测试 3.315】{(ok315 ? "全部 OK" : "存在失败项")}\n");
            }
            else
            {
                Console.WriteLine("  派生进程未收完时不宣告结束: SKIP（仅 Windows 有 cmd 启动器语义）");
                var ok315 = okLifetime315;
                Console.WriteLine($"  【测试 3.315】{(ok315 ? "全部 OK" : "存在失败项")}\n");
            }
        }
        finally
        {
            try { reg315.StopAll(); } catch { }
            try { Directory.Delete(dir315, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.316 wait_command 遇到用户消息时让位
    //      会话 20261127-141257：17:27:58 起的两条 600 秒 wait_command 连在一起，
    //      用户 17:46:04 说的「C盘满了…」直到第二次等待返回的同一秒才被注入——白等 18 分钟。
    //      修法：等待期间每 500ms peek 一次队列，队首有普通消息就提前返回（任务不杀），
    //      由工具循环在下一步注入。让位结果必须仍是「仍在跑」的中间态：
    //      ① 不是失败（尾部日志里可能残留「退出码: N」）；
    //      ② 不是成功（JobDriver 的进展判定、验证结论都不能被它骗过）；
    //      ③ 任务确实还在跑，之后还能正常结算。
    // -----------------------------------------------------------------
    static void TestWaitCommandYield316()
    {
        Console.WriteLine("【测试 3.316】wait_command 让位给用户消息");

        var dir316 = Path.Combine(Path.GetTempPath(), "skagent-e2e-316");
        var reg316 = new BackgroundCommandRegistry();
        var isWin316 = OperatingSystem.IsWindows();
        var hasPending316 = false;
        try
        {
            Directory.CreateDirectory(dir316);

            // 队友模拟：队首有一条普通消息（与 Program.cs 的接线同一条判据）
            MidTurnInput.PendingProbe = () => hasPending316;

            // ① 等待中途「用户开口」→ 立刻返回，且任务仍在跑
            var long316 = isWin316 ? "ping -n 20 127.0.0.1 > nul" : "sleep 18";
            var (okStart316, msg316) = reg316.Start(long316, dir316, dir316);
            var pid316 = ParsePid(msg316);
            var sw316 = System.Diagnostics.Stopwatch.StartNew();
            string yield316 = "";
            if (pid316 > 0)
            {
                // 700ms 后才「说」：足够让让位轮询跑过一两轮空转
                var unblock = Task.Run(async () =>
                {
                    await Task.Delay(700);
                    hasPending316 = true;
                });
                yield316 = reg316.WaitAsync(pid316, 60_000, 5, CancellationToken.None).GetAwaiter().GetResult();
                unblock.GetAwaiter().GetResult();
            }
            sw316.Stop();
            hasPending316 = false;

            var okYield316 = yield316.Contains("仍在运行", StringComparison.Ordinal)
                && yield316.Contains("用户发来了新消息", StringComparison.Ordinal)
                && !yield316.Contains("已结束（耗时", StringComparison.Ordinal)
                && sw316.ElapsedMilliseconds < 10_000;   // 旧实现要等满 60 秒
            var okStillRunning316 = pid316 > 0 && reg316.List().Any(s => s.Pid == pid316 && s.Running);
            Console.WriteLine($"  中途让位（{sw316.ElapsedMilliseconds}ms 返回）: {(okYield316 ? "OK" : "FAIL")}");
            Console.WriteLine($"  让位后任务仍在跑: {(okStillRunning316 ? "OK" : "FAIL")}");

            // ② 让位结果不能被当成失败 / 成功，即使尾部日志里有一行「退出码: 5」
            //    真实场景：任务上一轮结算的残留、或任务自身打印的越界信息。
            var tailWithCode = "退出码: 5\npartial output\n";
            var judge316 = ToolFailure.Judge("wait_command", yield316 + tailWithCode);
            var okJudge316 = judge316 == ToolFailure.ToolOutcome.Unknown
                && !ToolFailure.IsFailure("wait_command", yield316 + tailWithCode);
            Console.WriteLine($"  让位结果判 Unknown（不当失败/成功）: {(okJudge316 ? "OK" : "FAIL")}");

            // ③ 让位之后任务照常结算：再等一次要拿到退出码与耗时
            var settled316 = pid316 > 0
                ? reg316.WaitAsync(pid316, 40_000, 5, CancellationToken.None).GetAwaiter().GetResult()
                : "";
            var okSettled316 = settled316.StartsWith("退出码: 0", StringComparison.Ordinal)
                && settled316.Contains("已结束（耗时", StringComparison.Ordinal);
            Console.WriteLine($"  让位后仍能正常结算: {(okSettled316 ? "OK" : "FAIL")}");
            if (!okSettled316) Console.WriteLine($"    settled: {settled316.Replace("\n", " | ")}");

            // ④ 没人开口时行为不变：一次性等待、按超时返回
            var (okStart317, msg317) = reg316.Start(long316, dir316, dir316);
            var pid317 = ParsePid(msg317);
            var noYield316 = pid317 > 0
                ? reg316.WaitAsync(pid317, 1_500, 5, CancellationToken.None).GetAwaiter().GetResult()
                : "";
            // 文案已随 P2（单次上限 180 秒）改为「本次等待到达上限 Ns」：仍然是「仍在运行」的中间态
            var okNoYield316 = noYield316.Contains("到达上限", StringComparison.Ordinal)
                && noYield316.Contains("仍在运行", StringComparison.Ordinal)
                && !noYield316.Contains("用户发来了新消息", StringComparison.Ordinal);
            Console.WriteLine($"  无人开口时按超时返回: {(okNoYield316 ? "OK" : "FAIL")}");

            // ⑤ 子代理 / 工作流节点里抑制让位：没有注入点，让位只会把等待切碎
            var suppressYield316 = false;
            using (MidTurnInput.Suppress())
            {
                hasPending316 = true;
                var (okStart318, msg318) = reg316.Start(long316, dir316, dir316);
                var pid318 = ParsePid(msg318);
                var suppressed316 = pid318 > 0
                    ? reg316.WaitAsync(pid318, 1_500, 5, CancellationToken.None).GetAwaiter().GetResult()
                    : "";
                suppressYield316 = suppressed316.Contains("到达上限", StringComparison.Ordinal)
                    && !suppressed316.Contains("用户发来了新消息", StringComparison.Ordinal);
                hasPending316 = false;
                try { if (pid318 > 0) reg316.Stop(pid318); } catch { }
            }
            Console.WriteLine($"  委派期间不把等待切碎: {(suppressYield316 ? "OK" : "FAIL")}");

            var ok316 = okYield316 && okStillRunning316 && okJudge316 && okSettled316
                && okNoYield316 && suppressYield316;
            Console.WriteLine($"  【测试 3.316】{(ok316 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            MidTurnInput.PendingProbe = null;
            try { reg316.StopAll(); } catch { }
            try { Directory.Delete(dir316, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.317 – 3.319 前台长命令在用户开口时「转后台」（不杀、不重跑）
    //      3.316 只解决了 wait_command 的干等；用户真正被拖住的 5 分钟 × 2 是**前台** run_command
    //      （进程挂在一次工具调用里，排队消息没有注入点）。修法：等待期间每 500ms 看一眼队列，
    //      用户开口就把进程整体移交给后台登记表，工具立刻返回「已转入后台（PID N）」。
    //      三条不变量：① 只转不杀；② 之后 wait_command 拿到的仍是**原工具那份完整结果**
    //      （诊断摘要/测试汇总/stdout 都在）；③ 没人开口 / 子代理里行为与改动前逐字一致。
    //
    // 注意：长命令必须是**脚本文件路径**。ping -n / sleep / timeout /t 直接写进 run_command
    // 会被 CommandRedirect 拦成 wait_command（见 3.136），工具根本不会执行。
    // -----------------------------------------------------------------
    static void TestForegroundCommandAdopt317()
    {
        Console.WriteLine("【测试 3.317】前台 run_command 在用户开口时转后台");

        var dir317 = Path.Combine(Path.GetTempPath(), "skagent-e2e-317");
        var isWin317 = OperatingSystem.IsWindows();
        var hasPending317 = false;
        var pids317 = new List<int>();
        try
        {
            if (Directory.Exists(dir317)) Directory.Delete(dir317, recursive: true);
            Directory.CreateDirectory(dir317);

            MidTurnInput.PendingProbe = () => hasPending317;
            var cmd317 = new CommandPlugin(dir317, dir317);

            var script317 = Path.Combine(dir317, isWin317 ? "slow.cmd" : "slow.sh");
            if (isWin317)
                File.WriteAllText(script317,
                    "@echo off\r\necho START-MARKER\r\nping -n 6 127.0.0.1 >nul\r\necho DONE-MARKER\r\n");
            else
                File.WriteAllText(script317, "#!/bin/sh\necho START-MARKER\nsleep 5\necho DONE-MARKER\n");
            var command317 = isWin317 ? $"\"{script317}\"" : $"sh \"{script317}\"";

            // ① 没人开口：与改动前逐字一致（回归——这次改动不能影响普通命令）
            var normal317 = cmd317.RunCommandAsync("echo plain-hi", 15000).GetAwaiter().GetResult();
            var okNormal317 = normal317.StartsWith("退出码: 0", StringComparison.Ordinal)
                && normal317.Contains("标准输出:", StringComparison.Ordinal)
                && normal317.Contains("plain-hi", StringComparison.Ordinal)
                && !normal317.Contains("已转入后台", StringComparison.Ordinal);
            Console.WriteLine($"  无人开口时行为不变: {(okNormal317 ? "OK" : "FAIL")}");
            if (!okNormal317) Console.WriteLine($"    normal: {normal317.Replace("\n", " | ")}");

            // ② 跑到一半「用户开口」→ 立刻返回、进程转后台（不杀）
            var run317 = Task.Run(() => cmd317.RunCommandAsync(command317, 120_000));
            var sw317 = System.Diagnostics.Stopwatch.StartNew();
            Task.Delay(700).GetAwaiter().GetResult();
            hasPending317 = true;
            var adopt317 = run317.GetAwaiter().GetResult();
            sw317.Stop();
            hasPending317 = false;

            var pid317 = ParsePid(adopt317);
            if (pid317 > 0) pids317.Add(pid317);
            var okAdopt317 = adopt317.StartsWith("已转入后台（", StringComparison.Ordinal)
                && adopt317.Contains("用户发来了新消息", StringComparison.Ordinal)
                // 让位文案要求「先正面回答用户的提问」：用户插话常是提问/纠正，不说明白模型会
                // 直接回到任务进度（会话 20261202-134147：13:45 问的问题 13:53 才答）
                && adopt317.Contains("先用一两句话正面回答", StringComparison.Ordinal)
                && pid317 > 0
                && sw317.ElapsedMilliseconds < 10_000;   // 旧实现要等满 120 秒
            var okRunning317 = pid317 > 0
                && BackgroundCommandRegistry.Shared.List().Any(s => s.Pid == pid317 && s.Running);
            var okJudge317 = ToolFailure.Judge("run_command", adopt317) == ToolFailure.ToolOutcome.Unknown
                && !ToolFailure.IsFailure("run_command", adopt317);
            Console.WriteLine($"  开口即转后台（{sw317.ElapsedMilliseconds}ms 返回）: {(okAdopt317 ? "OK" : "FAIL")}");
            Console.WriteLine($"  转后台后进程仍在跑: {(okRunning317 ? "OK" : "FAIL")}");
            Console.WriteLine($"  转后台结果判 Unknown（不当失败/成功）: {(okJudge317 ? "OK" : "FAIL")}");
            if (!okAdopt317) Console.WriteLine($"    adopt: {adopt317.Replace("\n", " | ")}");

            // ③ 之后 wait_command 拿到的是**前台那份完整结果**（退出码 + 标准输出），不是裸日志尾部
            var waited317 = pid317 > 0
                ? BackgroundCommandRegistry.Shared
                    .WaitAsync(pid317, 90_000, 20, CancellationToken.None).GetAwaiter().GetResult()
                : "";
            var okWait317 = waited317.StartsWith("退出码: 0", StringComparison.Ordinal)
                && waited317.Contains("标准输出:", StringComparison.Ordinal)
                && waited317.Contains("START-MARKER", StringComparison.Ordinal)
                && waited317.Contains("DONE-MARKER", StringComparison.Ordinal)
                && waited317.Contains("已结束（耗时", StringComparison.Ordinal);
            var okWaitJudge317 = ToolFailure.Judge("wait_command", waited317) == ToolFailure.ToolOutcome.Success;
            Console.WriteLine($"  wait_command 续取完整结果: {(okWait317 ? "OK" : "FAIL")}");
            Console.WriteLine($"  续取结果判 Success: {(okWaitJudge317 ? "OK" : "FAIL")}");
            if (!okWait317) Console.WriteLine($"    waited: {waited317.Replace("\n", " | ")}");

            // ④ 子代理 / 工作流里抑制：不让位，一次等到结束（没有注入点，让位只会把等待切碎）
            var okSuppress317 = false;
            using (MidTurnInput.Suppress())
            {
                hasPending317 = true;
                var suppressed317 = cmd317.RunCommandAsync(command317, 120_000).GetAwaiter().GetResult();
                okSuppress317 = !suppressed317.Contains("已转入后台", StringComparison.Ordinal)
                    && suppressed317.StartsWith("退出码: 0", StringComparison.Ordinal)
                    && suppressed317.Contains("DONE-MARKER", StringComparison.Ordinal);
                hasPending317 = false;
            }
            Console.WriteLine($"  委派期间不让位: {(okSuppress317 ? "OK" : "FAIL")}");

            var ok317 = okNormal317 && okAdopt317 && okRunning317 && okJudge317
                && okWait317 && okWaitJudge317 && okSuppress317;
            Console.WriteLine($"  【测试 3.317】{(ok317 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            MidTurnInput.PendingProbe = null;
            foreach (var pid in pids317)
                try { BackgroundCommandRegistry.Shared.Stop(pid); } catch { }
            try { Directory.Delete(dir317, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
    }

    static void TestForegroundToolAdopt318()
    {
        Console.WriteLine("【测试 3.318】前台 run_tool 在用户开口时转后台");

        var root318 = Path.Combine(Path.GetTempPath(), "skagent-e2e-318");
        var isWin318 = OperatingSystem.IsWindows();
        var hasPending318 = false;
        var pid318 = -1;
        try
        {
            if (Directory.Exists(root318)) Directory.Delete(root318, recursive: true);
            var toolDir318 = Path.Combine(root318, "slowtool");
            Directory.CreateDirectory(toolDir318);

            var entryName318 = isWin318 ? "slow.cmd" : "slow.sh";
            var entryPath318 = Path.Combine(toolDir318, entryName318);
            if (isWin318)
                File.WriteAllText(entryPath318,
                    "@echo off\r\necho TOOL-START\r\nping -n 6 127.0.0.1 >nul\r\necho TOOL-DONE\r\n");
            else
            {
                File.WriteAllText(entryPath318, "#!/bin/sh\necho TOOL-START\nsleep 5\necho TOOL-DONE\n");
                // run_tool 直接执行入口文件（不是 sh 包装），必须有执行位
                File.SetUnixFileMode(entryPath318,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var manifest318 = new ToolRegistryPlugin.ToolManifest
            {
                Tools =
                [
                    new ToolRegistryPlugin.ToolEntry
                    {
                        Name = "slowtool",
                        Type = "executable",
                        Entry = "slowtool/" + entryName318,
                        Description = "前台让位测试工具",
                        Capabilities = ["测试"],
                    },
                ],
            };
            File.WriteAllText(Path.Combine(root318, "tools.json"),
                System.Text.Json.JsonSerializer.Serialize(manifest318));

            MidTurnInput.PendingProbe = () => hasPending318;
            var tools318 = new ToolRegistryPlugin(root318, root318);

            var run318 = Task.Run(() => tools318.RunToolAsync("slowtool", null, 120_000));
            var sw318 = System.Diagnostics.Stopwatch.StartNew();
            Task.Delay(700).GetAwaiter().GetResult();
            hasPending318 = true;
            var adopt318 = run318.GetAwaiter().GetResult();
            sw318.Stop();
            hasPending318 = false;

            pid318 = ParsePid(adopt318);
            var okAdopt318 = adopt318.StartsWith("已转入后台（", StringComparison.Ordinal)
                && pid318 > 0 && sw318.ElapsedMilliseconds < 10_000;
            Console.WriteLine($"  开口即转后台（{sw318.ElapsedMilliseconds}ms 返回）: {(okAdopt318 ? "OK" : "FAIL")}");
            if (!okAdopt318) Console.WriteLine($"    adopt: {adopt318.Replace("\n", " | ")}");

            // wait_command 必须拿到 run_tool 原本那份结果（工具名 + 退出码 + 标准输出），不是日志尾部
            var waited318 = pid318 > 0
                ? BackgroundCommandRegistry.Shared
                    .WaitAsync(pid318, 90_000, 20, CancellationToken.None).GetAwaiter().GetResult()
                : "";
            var okWait318 = waited318.StartsWith("工具: slowtool", StringComparison.Ordinal)
                && waited318.Contains("退出码: 0", StringComparison.Ordinal)
                && waited318.Contains("标准输出:", StringComparison.Ordinal)
                && waited318.Contains("TOOL-DONE", StringComparison.Ordinal)
                && waited318.Contains("已结束（耗时", StringComparison.Ordinal);
            Console.WriteLine($"  wait_command 续取 run_tool 完整结果: {(okWait318 ? "OK" : "FAIL")}");
            if (!okWait318) Console.WriteLine($"    waited: {waited318.Replace("\n", " | ")}");

            var ok318 = okAdopt318 && okWait318;
            Console.WriteLine($"  【测试 3.318】{(ok318 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            MidTurnInput.PendingProbe = null;
            try { if (pid318 > 0) BackgroundCommandRegistry.Shared.Stop(pid318); } catch { }
            try { Directory.Delete(root318, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
    }

    static void TestForegroundBuildAdopt319()
    {
        Console.WriteLine("【测试 3.319】前台 run_build 在用户开口时转后台");

        var root319 = Path.Combine(Path.GetTempPath(), "skagent-e2e-319");
        var isWin319 = OperatingSystem.IsWindows();
        var hasPending319 = false;
        var pid319 = -1;
        try
        {
            if (Directory.Exists(root319)) Directory.Delete(root319, recursive: true);
            var proj319 = Path.Combine(root319, "proj");
            Directory.CreateDirectory(proj319);

            // 在构建目标前插一段「像用户一样慢」的等待；XML 里 > 要转义
            var exec319 = isWin319 ? "ping -n 6 127.0.0.1 &gt;nul" : "sleep 5";
            File.WriteAllText(Path.Combine(proj319, "Mini.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\">\n"
                + "  <PropertyGroup><TargetFramework>net10.0</TargetFramework><OutputType>Library</OutputType></PropertyGroup>\n"
                + $"  <Target Name=\"WaitForUser\" BeforeTargets=\"Build\"><Exec Command=\"{exec319}\" /></Target>\n"
                + "</Project>\n");
            File.WriteAllText(Path.Combine(proj319, "A.cs"),
                "namespace Mini; public static class A { public static int X => 1; }\n");

            MidTurnInput.PendingProbe = () => hasPending319;
            var build319 = new BuildPlugin(root319, root319);

            var run319 = Task.Run(() => build319.RunBuildAsync(proj319, "Debug", timeoutMs: 180_000));
            var sw319 = System.Diagnostics.Stopwatch.StartNew();
            Task.Delay(700).GetAwaiter().GetResult();
            hasPending319 = true;
            var adopt319 = run319.GetAwaiter().GetResult();
            sw319.Stop();
            hasPending319 = false;

            pid319 = ParsePid(adopt319);
            var okAdopt319 = adopt319.StartsWith("已转入后台（", StringComparison.Ordinal)
                && pid319 > 0 && sw319.ElapsedMilliseconds < 10_000;
            Console.WriteLine($"  开口即转后台（{sw319.ElapsedMilliseconds}ms 返回）: {(okAdopt319 ? "OK" : "FAIL")}");
            if (!okAdopt319) Console.WriteLine($"    adopt: {adopt319.Replace("\n", " | ")}");

            // 结算结果必须仍是 run_build 的排版：首行「构建成功（退出码 0，用时…）」+ 项目/命令行，
            // 且 Judge 要认成 Success——否则「转后台的构建」永远不算已验证（VerifyStaleness 失效）。
            var waited319 = pid319 > 0
                ? BackgroundCommandRegistry.Shared
                    .WaitAsync(pid319, 180_000, 20, CancellationToken.None).GetAwaiter().GetResult()
                : "";
            var okWait319 = waited319.StartsWith("构建成功（退出码 0，用时", StringComparison.Ordinal)
                && waited319.Contains("项目: .NET / Mini.csproj", StringComparison.Ordinal)
                && waited319.Contains("已结束（耗时", StringComparison.Ordinal);
            var okWaitJudge319 = ToolFailure.Judge("wait_command", waited319) == ToolFailure.ToolOutcome.Success;
            Console.WriteLine($"  wait_command 续取 run_build 完整结果: {(okWait319 ? "OK" : "FAIL")}");
            Console.WriteLine($"  续取的构建结果判 Success: {(okWaitJudge319 ? "OK" : "FAIL")}");
            if (!okWait319) Console.WriteLine($"    waited: {waited319.Replace("\n", " | ")}");

            var ok319 = okAdopt319 && okWait319 && okWaitJudge319;
            Console.WriteLine($"  【测试 3.319】{(ok319 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            MidTurnInput.PendingProbe = null;
            try { if (pid319 > 0) BackgroundCommandRegistry.Shared.Stop(pid319); } catch { }
            try { Directory.Delete(root319, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.320 二进制判定从「出现一个 NUL」改成「控制字符占比 ≥10%」
    //      会话 20261128-091837 第 15~21 步：模型把从 EXE 里按 UTF-16LE 抽出的中文明文写成
    //      .agent-tmp/cn_strings.txt——74 万字符的正常 UTF-8 行式文本，只是脚本把 0x0000 码元
    //      也一起写了进来，首 8000 字符里有 153 个 U+0000（1.9%）。旧的「有 NUL 就算二进制」
    //      让 read_file 回「请用 strings」、grep 静默跳过（「已搜索 0 个文件」），三件工具同时失效，
    //      模型只好把同一个筛选脚本再写一遍——白烧 7 步。
    //      真实二进制的控制字节占比有下界（均匀分布 ≈11.3%，本机实测 7z 11.6% / ZIP 12.6% /
    //      WIM 24% / EXE 52% / DLL 62%），文本是 0%~3%，10% 这条界两边都留了余量。
    // -----------------------------------------------------------------
    static void TestBinaryRatioJudgement320()
    {
        Console.WriteLine("【测试 3.320】二进制按控制字符占比判定（含 NUL 的文本照常读/搜）");

        // ① 纯函数边界：1.9% NUL 的文本不是二进制；恰好 10% 才跨过界
        var textWithNuls = new string('a', 8000);
        var sb320 = new System.Text.StringBuilder(textWithNuls);
        for (var i = 0; i < 153; i++) sb320[i * 52] = '\0';   // 153/8000 = 1.91%
        var okText320 = !FileSystemPlugin.LooksBinaryText(sb320.ToString())
            && FileSystemPlugin.LooksBinaryText("abc\0def")   // 短样本没有统计意义：沿用旧口径
            && !FileSystemPlugin.LooksBinaryText("")
            && FileSystemPlugin.LooksBinaryText(new string('\u0001', 800) + new string('a', 7200))
            && !FileSystemPlugin.LooksBinaryText(new string('\u0001', 799) + new string('a', 7201));
        Console.WriteLine($"  占比边界（1.9% 放行 / 10% 判二进制）: {(okText320 ? "OK" : "FAIL")}");

        var dir320 = Path.Combine(Path.GetTempPath(), "skagent-e2e-320");
        try
        {
            Directory.CreateDirectory(dir320);
            var fs320 = new FileSystemPlugin(dir320, approveChanges: false);

            // ② 复刻会话里的那份文本：中文行式文本，散落 1.7% 的 U+0000
            var lines320 = new System.Text.StringBuilder();
            for (var i = 0; lines320.Length < 60_000; i++)
            {
                lines320.Append("第 ").Append(i).Append(" 行：从 EXE 里抽出的中文明文示例文本");
                if (i == 3) lines320.Append(" HEADER-320");   // 只落一行，避免 200 条命中把结果顶到上限
                if (i % 3 == 0) lines320.Append('\0');
                lines320.Append('\n');
            }
            var nulTextPath320 = Path.Combine(dir320, "cn_nul.txt");
            File.WriteAllText(nulTextPath320, lines320.ToString(), new System.Text.UTF8Encoding(false));

            // ③ 两个真二进制：高熵（近似均匀分布，NUL 只有 0.4%，旧的按 NUL 判法反而会漏）
            //    与密集 NUL（压缩包/图片形态）
            var entropy320 = new byte[256 * 64];
            for (var i = 0; i < entropy320.Length; i++) entropy320[i] = (byte)(i & 0xFF);
            File.WriteAllBytes(Path.Combine(dir320, "entropy.bin"), entropy320);
            var dense320 = new byte[4096];
            dense320[0] = 0x1F; dense320[1] = 0x8B;   // gzip 头
            File.WriteAllBytes(Path.Combine(dir320, "dense.bin"), dense320);

            var okBytes320 = !FileSystemPlugin.IsBinaryBytes(File.ReadAllBytes(nulTextPath320))
                && FileSystemPlugin.IsBinaryBytes(entropy320)
                && FileSystemPlugin.IsBinaryBytes(dense320);
            Console.WriteLine($"  字节层：含 NUL 的文本放行、高熵/密集 NUL 判二进制: {(okBytes320 ? "OK" : "FAIL")}");

            // ④ read_file 正常读出正文（不再叫它去 use strings）
            var read320 = fs320.ReadFile("cn_nul.txt", limit: 6);   // HEADER-320 在第 4 行
            var okRead320 = !read320.Contains("二进制", StringComparison.Ordinal)
                && read320.Contains("HEADER-320", StringComparison.Ordinal);
            Console.WriteLine($"  read_file 读出含 NUL 的文本: {(okRead320 ? "OK" : "FAIL")}");
            if (!okRead320) Console.WriteLine($"    read: {read320.Replace("\n", " | ")}");

            // ⑤ 目录 grep：文本被搜到、两个二进制被跳过且**被点名**（不能只有「已搜索 N 个文件」）
            var hit320 = fs320.Grep("HEADER-320");
            var okHit320 = hit320.Contains("cn_nul.txt:4:", StringComparison.Ordinal)
                && hit320.Contains("搜索 1 个文件", StringComparison.Ordinal)
                && hit320.Contains("另有 2 个二进制文件未参与搜索", StringComparison.Ordinal);
            Console.WriteLine($"  grep 命中含 NUL 的文本并报出跳过数: {(okHit320 ? "OK" : "FAIL")}");
            if (!okHit320) Console.WriteLine($"    grep: {hit320.Replace("\n", " | ")}");

            // ⑥ 零命中时同样要说清「搜了 1 个、跳过 2 个」，不能被读成「这里没有文件」
            var miss320 = fs320.Grep("NO-SUCH-MARKER-320");
            var okMiss320 = miss320.StartsWith("未找到匹配", StringComparison.Ordinal)
                && miss320.Contains("已搜索 1 个文件", StringComparison.Ordinal)
                && miss320.Contains("另有 2 个二进制文件未参与搜索", StringComparison.Ordinal);
            Console.WriteLine($"  零命中时说明跳过范围: {(okMiss320 ? "OK" : "FAIL")}");

            // ⑦ 点名单个二进制文件时，老文案不变（仍然指路 strings，不假装「未找到匹配」）
            var single320 = fs320.Grep("x", path: "dense.bin");
            var okSingle320 = single320.Contains("是二进制文件，无法用 grep 搜索", StringComparison.Ordinal)
                && single320.Contains("strings(path=…)", StringComparison.Ordinal);
            Console.WriteLine($"  点名二进制仍指路 strings: {(okSingle320 ? "OK" : "FAIL")}");

            var ok320 = okText320 && okBytes320 && okRead320 && okHit320 && okMiss320 && okSingle320;
            Console.WriteLine($"  【测试 3.320】{(ok320 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir320, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.321 系统提示注入【当前时间】（程序给定，纯函数 + 子代理同一节）
    //      会话 20261128-091837：用户在 2026-11-28 09:19 提问，交付报告首行写「实测日期：2026-11-27」——
    //      它把第 1 步 read_knowledge 返回的知识条目时间戳（2026-11-27 14:29）当成了「今天」。
    //      程序握着真实时间却从没写进提示，属于「程序能算的别让模型猜」。
    //      取值在进程内固定一次（_promptNow），每轮重取会让系统提示每轮都变、前缀缓存整段失效。
    // -----------------------------------------------------------------
    static void TestCurrentTimeSection321()
    {
        Console.WriteLine("【测试 3.321】系统提示注入【当前时间】（会话内固定）");

        // ① 日期/星期/时刻逐字给出，并说明「以这里为准」
        var fixed321 = new DateTimeOffset(2026, 11, 28, 9, 19, 0, TimeSpan.FromHours(8));
        var section321 = AgentService.BuildCurrentTimeSection(fixed321);
        var okContent321 = section321.Contains("2026-11-28", StringComparison.Ordinal)
            && section321.Contains("星期六", StringComparison.Ordinal)
            && section321.Contains("09:19", StringComparison.Ordinal)
            && section321.Contains("UTC+8", StringComparison.Ordinal)
            && section321.Contains("以这里为准", StringComparison.Ordinal)
            && section321.Contains("不是现在的时间", StringComparison.Ordinal);
        Console.WriteLine($"  日期/星期/时区逐字给出: {(okContent321 ? "OK" : "FAIL")}");
        if (!okContent321) Console.WriteLine($"    section: {section321}");

        // ② 纯函数：同一取值调用两次结果逐字相同（会话内固定、不随时间流动）
        var okStable321 = section321 == AgentService.BuildCurrentTimeSection(fixed321)
            && section321 != AgentService.BuildCurrentTimeSection(fixed321.AddDays(1));
        Console.WriteLine($"  同一取值输出恒定: {(okStable321 ? "OK" : "FAIL")}");

        // ③ 时区写法：负偏移与非整点时区（印度 +5:30 / 纽芬兰 -3:30）都要如实写
        var okOffset321 = AgentService.BuildCurrentTimeSection(
                new DateTimeOffset(2026, 3, 1, 8, 5, 0, TimeSpan.FromHours(-5)))
                .Contains("UTC-5", StringComparison.Ordinal)
            && AgentService.BuildCurrentTimeSection(
                new DateTimeOffset(2026, 3, 1, 8, 5, 0, new TimeSpan(5, 30, 0)))
                .Contains("UTC+5:30", StringComparison.Ordinal)
            && AgentService.BuildCurrentTimeSection(
                new DateTimeOffset(2026, 3, 1, 8, 5, 0, new TimeSpan(-3, -30, 0)))
                .Contains("UTC-3:30", StringComparison.Ordinal)
            && AgentService.BuildCurrentTimeSection(
                new DateTimeOffset(2026, 3, 1, 8, 5, 0, TimeSpan.FromHours(-5)))
                .Contains("星期日", StringComparison.Ordinal);
        Console.WriteLine($"  负偏移/非整点时区写法: {(okOffset321 ? "OK" : "FAIL")}");

        // ④ 子代理看不到主系统提示，必须自己带一节（同一个纯函数，时间由调用方给）
        var sub321 = SubagentService.BuildSystemMessage(
            prompt: null, skillsDescription: "", toolsDescription: null,
            workingRoot: @"E:\proj\demo", now: fixed321);
        var okSub321 = (sub321.Content ?? "").Contains("【当前时间】", StringComparison.Ordinal)
            && (sub321.Content ?? "").Contains("2026-11-28", StringComparison.Ordinal)
            && (sub321.Content ?? "").Contains("以这里为准", StringComparison.Ordinal);
        Console.WriteLine($"  子代理系统提示同样带时间: {(okSub321 ? "OK" : "FAIL")}");

        var ok321 = okContent321 && okStable321 && okOffset321 && okSub321;
        Console.WriteLine($"  【测试 3.321】{(ok321 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.322 把 PowerShell 的 `\$` 转义失败从「命令不存在」里分出来
    //      会话 20261128-091837 第 7 步：模型给 run_command 传
    //      `… | Where-Object {\$_.InterfaceType -eq 'USB'}`，PowerShell 把整个 `\$_.InterfaceType`
    //      当成命令名，报「无法将“\$_.InterfaceType”项识别为 cmdlet」。这句与「命令不存在」同形，
    //      旧逻辑按缺失命令处理，建议它去 `where` 找一个叫 `\$_.InterfaceType` 的命令——方向完全错。
    // -----------------------------------------------------------------
    static void TestEscapedPowerShellDollar322()
    {
        Console.WriteLine("【测试 3.322】PowerShell `\\$` 转义失败的专用建议");

        // 会话里的原始报错（run_command 的渲染结果）
        var actual322 = "退出码: 1\n错误输出:\n"
            + "\\$_.InterfaceType : 无法将“\\$_.InterfaceType”项识别为 cmdlet、函数、脚本文件或可运行程序的名称。"
            + "请检查名称的拼写，如果包括路径，请确保路径正确，然后再试一次。\n"
            + "所在位置 行:1 字符: 47\n"
            + "+ ... t-WmiObject Win32_DiskDrive | Where-Object {\\$_.InterfaceType -eq 'US ...\n"
            + "+                                                 ~~~~~~~~~~~~~~~~~\n"
            + "    + CategoryInfo          : ObjectNotFound: (\\$_.InterfaceType:String) [], CommandNotFoundException";

        var advice322 = FailureHint.For(actual322);
        var okAdvice322 = advice322 is not null
            && advice322 == FailureHint.EscapedPowerShellVariableAdvice
            && advice322.Contains("不需要反斜杠转义", StringComparison.Ordinal)
            && advice322.Contains("$_", StringComparison.Ordinal)
            && !advice322.Contains("本机不存在", StringComparison.Ordinal);
        Console.WriteLine($"  识别为 \\$ 转义并给出直写 $_ 的建议: {(okAdvice322 ? "OK" : "FAIL")}");

        // 判据是纯函数：同形英文文案（The term '\$x' is not recognized）也命中
        var okDetect322 = FailureHint.LooksLikeEscapedPowerShellVariable(actual322)
            && FailureHint.LooksLikeEscapedPowerShellVariable(
                "The term '\\$_.Name' is not recognized as the name of a cmdlet, function, script file, or operable program.")
            // 反例：普通的命令不存在不受影响（仍按缺失命令给替代）
            && !FailureHint.LooksLikeEscapedPowerShellVariable(
                "无法将“adb”项识别为 cmdlet、函数、脚本文件或可运行程序的名称。")
            // 反例：只是内容里出现了 `\$`（正则、路径），不是「被识别为 cmdlet」的形态
            && !FailureHint.LooksLikeEscapedPowerShellVariable(@"正则: \$foo 匹配到了 3 行");
        Console.WriteLine($"  \\$ 判据只认「被识别为 cmdlet」形态: {(okDetect322 ? "OK" : "FAIL")}");

        // 普通「命令不存在」仍走原来的分支，顺序不能被这条新规则劫持
        var adb322 = FailureHint.For("无法将“adb”项识别为 cmdlet、函数、脚本文件或可运行程序的名称。");
        var okOrder322 = adb322 is not null
            && adb322.Contains("adb", StringComparison.Ordinal)
            && adb322 != FailureHint.EscapedPowerShellVariableAdvice;
        // 纯文本里出现 `\$` 不该产生任何建议（不能因为一个词就误报）
        var okNoFalse322 = FailureHint.For(@"正则: \$foo 匹配到了 3 行") is null;
        Console.WriteLine($"  普通缺失命令不被劫持: {(okOrder322 ? "OK" : "FAIL")}");
        Console.WriteLine($"  仅含 \\$ 的文本不误报: {(okNoFalse322 ? "OK" : "FAIL")}");

        var ok322 = okAdvice322 && okDetect322 && okOrder322 && okNoFalse322;
        Console.WriteLine($"  【测试 3.322】{(ok322 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.323 Python 运行期异常不再被答成「引号被 shell 吃掉」
    //      会话 20261130-143547：
    //        第 77 步 `where tesseract & py -3 -c "import pytesseract; …"` 三条 ModuleNotFoundError
    //                （OCR 库全缺），返回的却是「引号被吃」；第 1043 步 `pym.load_page(0)` →
    //                AttributeError，返回的还是同一句。
    //      根因：任何 `-c` 内联脚本的 traceback 都带 `File "<string>"`，规则表按顺序先命中它。
    //      与 3.304 的编码那条同类（当时只救了编码），这里按错误**类型**统一分流。
    // -----------------------------------------------------------------
    static void TestPythonRuntimeError323()
    {
        Console.WriteLine("【测试 3.323】Python 运行期异常按类型分流，不再答「引号被吃掉」");

        // ① 缺依赖 + where 同时查不到（第 77 步原文形态）：必须指向装依赖，且不落进 where 建议
        var missing323 = "退出码: 1\n错误输出:\n信息: 用提供的模式无法找到文件。\n"
            + "Traceback (most recent call last):\n"
            + "  File \"<string>\", line 1, in <module>\n"
            + "    import pytesseract; print('pytesseract ok')\n"
            + "ModuleNotFoundError: No module named 'pytesseract'\n"
            + "Traceback (most recent call last):\n"
            + "  File \"<string>\", line 1, in <module>\n"
            + "    import easyocr; print('easyocr ok')\n"
            + "ModuleNotFoundError: No module named 'easyocr'";
        var advMissing323 = FailureHint.For(missing323) ?? "";
        // 运行期分流只认「首个非语法/编码族」的异常名 —— ModuleNotFoundError 在分流里返回 null，
        // 与它自己那条规则同形，所以两种来源都指向「装依赖」，断言只看文案。
        var okMissing323 = advMissing323.Contains("缺少 Python 模块", StringComparison.Ordinal)
            && !advMissing323.Contains("引号被 shell 吃掉", StringComparison.Ordinal);
        Console.WriteLine($"  缺依赖优先于 where / 引号: {(okMissing323 ? "OK" : "FAIL")}");

        // ② 代码调错 API（第 1043 步原文形态）：AttributeError → 按库/版本查用法。
        //    **不带** circular import 尾注（那是 3.328 的形态，文案不同，见下）。
        var attribute323 = "退出码: 1\n错误输出:\nTraceback (most recent call last):\n"
            + "  File \"<string>\", line 1, in <module>\n"
            + "    import pymupdf; doc = pymupdf.open(f); print(doc.load_page(0).parent.page_count)\n"
            + "AttributeError: 'Document' object has no attribute 'load_page'";
        var advAttribute323 = FailureHint.For(attribute323) ?? "";
        var okAttribute323 = advAttribute323 == FailureHint.HasNoAttributeAdvice
            && advAttribute323.Contains("库版本的 API 名不同", StringComparison.Ordinal)
            && !advAttribute323.Contains("引号被 shell 吃掉", StringComparison.Ordinal);
        Console.WriteLine($"  AttributeError 指向 API/版本: {(okAttribute323 ? "OK" : "FAIL")}");

        // ③ 其它运行期异常走通用文案，仍不提引号
        var keyError323 = "Traceback (most recent call last):\n"
            + "  File \"<string>\", line 1, in <module>\n"
            + "KeyError: 'name'";
        var advKey323 = FailureHint.For(keyError323) ?? "";
        var okKey323 = advKey323.Contains("运行期异常 KeyError", StringComparison.Ordinal)
            && advKey323.Contains("代码本身", StringComparison.Ordinal)
            && !advKey323.Contains("引号被 shell 吃掉", StringComparison.Ordinal);
        Console.WriteLine($"  KeyError 走运行期建议: {(okKey323 ? "OK" : "FAIL")}");

        // ④ 语法族不受影响：真的截断仍答「写成脚本文件」
        var syntax323 = "Traceback (most recent call last):\n"
            + "  File \"<string>\", line 1, in <module>\n"
            + "    print('hello)\n"
            + "SyntaxError: unterminated string literal (detected at line 1)";
        var advSyntax323 = FailureHint.For(syntax323) ?? "";
        var okSyntax323 = advSyntax323.Contains("引号被 shell 吃掉", StringComparison.Ordinal);

        // ⑤ 编码族仍是 3.304 的答案（分流不能把它抢走）
        var decode323 = "Traceback (most recent call last):\n"
            + "  File \"<string>\", line 1, in <module>\n"
            + "UnicodeDecodeError: 'utf-8' codec can't decode byte 0xb6 in position 4: invalid start byte";
        var advDecode323 = FailureHint.For(decode323) ?? "";
        var okDecode323 = advDecode323.Contains("文件编码", StringComparison.Ordinal)
            && !advDecode323.Contains("运行期异常", StringComparison.Ordinal);
        Console.WriteLine($"  语法/编码族仍走原规则: {(okSyntax323 && okDecode323 ? "OK" : "FAIL")}");

        // ⑥ 判据是纯函数：无 traceback 的普通文本不产生运行期判定
        var okDetect323 = FailureHint.PythonRuntimeError(attribute323) == "AttributeError"
            && FailureHint.PythonRuntimeError(syntax323) is null
            && FailureHint.PythonRuntimeError("KeyError: 'x'") is null;
        Console.WriteLine($"  仅有 traceback 的运行期异常才命中: {(okDetect323 ? "OK" : "FAIL")}");

        var ok323 = okMissing323 && okAttribute323 && okKey323 && okSyntax323 && okDecode323 && okDetect323;
        Console.WriteLine($"  【测试 3.323】{(ok323 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.324 整篇读拒绝要认文件版本
    //      会话 20261130-143547 第 719/738/763/800 步：density.log 每次读之前都被脚本重新生成，
    //      第 725/744/769 步接连读到不同内容；第 806 步第 4 次整篇读却被拒，理由写着
    //      「再整篇读一遍不会带来新信息」——前提根本不成立。
    //      护栏本意（同一份没变的文件压缩后反复整篇拉）必须保留，所以只放过「版本变了」。
    // -----------------------------------------------------------------
    static void TestWholeReadVersion324()
    {
        Console.WriteLine("【测试 3.324】整篇读计数按文件版本重置（重新生成的文件不再被误拒）");

        var root324 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_VerRead_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root324);
        try
        {
            var path324 = Path.Combine(root324, "density.log");
            var fs324 = new FileSystemPlugin(root324, approveChanges: false);

            // ① 文件不变：压缩后连续整篇拉，第 4 次被拒（护栏本意）
            File.WriteAllText(path324, "rev1\n", new System.Text.UTF8Encoding(false));
            var r1 = fs324.ReadFile("density.log");
            fs324.InvalidateReadCache();
            var r2 = fs324.ReadFile("density.log");
            fs324.InvalidateReadCache();
            var r3 = fs324.ReadFile("density.log");
            fs324.InvalidateReadCache();
            var r4 = fs324.ReadFile("density.log");
            // 第 4 次不先清缓存时会被「内容未变」挡在前面（另一条规则，同样不返回正文）——
            // 这里要验证的是**整篇计数**那条规则，所以与压缩后的真实形态一致：缓存已清空。
            var okSame324 = r1.Contains("rev1") && r2.Contains("rev1") && r3.Contains("rev1")
                && r4.Contains("拒绝重复整篇读取");

            // ② 每次读之前脚本都重新生成：每次都是新内容，必须都能读到（会话里的真实形态）
            File.WriteAllText(path324, "rev2\nlonger line\n", new System.Text.UTF8Encoding(false));
            var v2 = fs324.ReadFile("density.log");
            File.WriteAllText(path324, "rev3\nlonger line than before\n", new System.Text.UTF8Encoding(false));
            var v3 = fs324.ReadFile("density.log");
            File.WriteAllText(path324, "rev4\nlongest line of all three\n", new System.Text.UTF8Encoding(false));
            var v4 = fs324.ReadFile("density.log");
            var okRewritten324 = v2.Contains("rev2")
                && v3.Contains("rev3") && !v3.Contains("拒绝重复整篇读取")
                && v4.Contains("rev4") && !v4.Contains("拒绝重复整篇读取");
            Console.WriteLine($"  版本变化后整篇可读: {(okRewritten324 ? "OK" : "FAIL")}");

            // ③ 长度与修改时间都没变（同一秒内快速重写同样长度）时仍按同一版本处理——
            //    这是版本判定的已知边界，宁可偶尔多拒一次，也不让计数因时间精度噪声而失效。
            File.WriteAllText(path324, "stable\n", new System.Text.UTF8Encoding(false));
            var s1 = fs324.ReadFile("density.log");
            var s2 = fs324.ReadFile("density.log");
            var okStable324 = s1.Contains("stable") && (s2.Contains("stable") || s2.Contains("内容未变"));
            Console.WriteLine($"  同一版本行为不变: {(okSame324 && okStable324 ? "OK" : "FAIL")}");

            var ok324 = okSame324 && okRewritten324 && okStable324;
            Console.WriteLine($"  【测试 3.324】{(ok324 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root324, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.325 list_files 的 detail / sort 与重定向建议
    //      会话 20261130-143547 第 503 步：`dir /o:d 签字版`（想比文件新旧）被重定向为
    //      list_files/glob，而两者都只有名字——这个问题没有工具能回答。现在 list_files 可以，
    //      重定向建议也直接给带 sort 的调用。默认输出必须逐字不变。
    // -----------------------------------------------------------------
    static void TestListFilesDetailSort325()
    {
        Console.WriteLine("【测试 3.325】list_files 支持大小/修改时间与按时间排序");

        var root325 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_ListDetail_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root325);
        try
        {
            var oldPath = Path.Combine(root325, "old.pdf");
            var newPath = Path.Combine(root325, "new.pdf");
            File.WriteAllText(oldPath, "old", new System.Text.UTF8Encoding(false));
            File.WriteAllText(newPath, "newer content", new System.Text.UTF8Encoding(false));
            // 显式拉开修改时间：NTFS 精度够，但排序断言不该依赖「写入耗时 > 0」
            File.SetLastWriteTime(oldPath, DateTime.Now.AddHours(-5));
            File.SetLastWriteTime(newPath, DateTime.Now.AddMinutes(-1));
            Directory.CreateDirectory(Path.Combine(root325, "sub"));

            var fs325 = new FileSystemPlugin(root325, approveChanges: false);

            // ① 默认输出与旧版逐字一致（只有文件夹/文件两个键、名字数组）
            var plain325 = fs325.ListFiles();
            var plainNode325 = System.Text.Json.Nodes.JsonNode.Parse(plain325)!.AsObject();
            var okPlain325 = plainNode325["文件夹"] is System.Text.Json.Nodes.JsonArray
                && plainNode325["文件"] is System.Text.Json.Nodes.JsonArray
                && plain325.Contains("\"new.pdf\"", StringComparison.Ordinal)
                && !plain325.Contains("修改时间", StringComparison.Ordinal)
                && !plain325.Contains("大小", StringComparison.Ordinal);
            Console.WriteLine($"  默认输出逐字不变: {(okPlain325 ? "OK" : "FAIL")}");

            // ② detail=basic：文件带大小与修改时间，文件夹带修改时间
            var basic325 = System.Text.Json.Nodes.JsonNode.Parse(fs325.ListFiles(detail: "basic"))!.AsObject();
            var basicFiles325 = basic325["文件"]!.AsArray();
            var basicFile325 = basicFiles325
                .FirstOrDefault(n => (string?)n!.AsObject()["名称"] == "new.pdf");
            var okBasic325 = basicFile325 is not null
                && (long?)basicFile325.AsObject()["大小"] == 13
                && ((string?)basicFile325.AsObject()["修改时间"])?.Length == 19
                && basic325["文件夹"]!.AsArray().All(n => n!.AsObject()["修改时间"] is not null);
            Console.WriteLine($"  detail=basic 带大小/时间: {(okBasic325 ? "OK" : "FAIL")}");

            // ③ sort=time：新的在前（old 5 小时前、new 1 分钟前）
            var sorted325 = System.Text.Json.Nodes.JsonNode.Parse(fs325.ListFiles(sort: "time"))!.AsObject();
            var names325 = sorted325["文件"]!.AsArray().Select(n => (string?)n).ToList();
            var okSorted325 = names325.Count == 2 && names325[0] == "new.pdf"
                && (string?)sorted325["说明"] is { } note && note.Contains("从新到旧", StringComparison.Ordinal);
            Console.WriteLine($"  sort=time 新的在前: {(okSorted325 ? "OK" : "FAIL")}");

            // ④ 非法参数给出可读结论（不是静默按默认值跑）
            var bad325 = fs325.ListFiles(detail: "verbose");
            var okBad325 = bad325.Contains("detail 无效", StringComparison.Ordinal);
            Console.WriteLine($"  非法 detail 给出提示: {(okBad325 ? "OK" : "FAIL")}");

            // ⑤ 重定向建议：`dir /o:d` 类命令要给出带 sort="time" 的调用；普通 dir 不给
            var metaMsg325 = CommandRedirect.TryRedirect("dir /o:d \"签字版\"") ?? "";
            var plainMsg325 = CommandRedirect.TryRedirect("dir .agent-tmp") ?? "";
            var psMeta325 = CommandRedirect.TryRedirect(
                "powershell -NoProfile -Command \"Get-ChildItem -Path . | Sort-Object LastWriteTime -Descending\"") ?? "";
            var okRedirect325 = metaMsg325.Contains("sort=\"time\"", StringComparison.Ordinal)
                && psMeta325.Contains("sort=\"time\"", StringComparison.Ordinal)
                && !plainMsg325.Contains("sort=", StringComparison.Ordinal)
                && CommandRedirect.WantsListMetadata(["/o:d"])
                && CommandRedirect.WantsListMetadata(["-SortBy", "LastWriteTime"])
                && !CommandRedirect.WantsListMetadata(["签字版"]);
            Console.WriteLine($"  重定向建议带 sort=time: {(okRedirect325 ? "OK" : "FAIL")}");

            var ok325 = okPlain325 && okBasic325 && okSorted325 && okBad325 && okRedirect325;
            Console.WriteLine($"  【测试 3.325】{(ok325 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root325, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.326 present：目录与不存在分开说；显式清单漏掉本轮改动时点出来
    //      会话 20261130-143547 第 1061 步声明了 签字版/签名素材（目录），文案答「文件不存在
    //      （或不是文件）」；第 1067 步重试时手挑 8 条，漏了 陈研.pdf，回复却宣称「8 份」。
    // -----------------------------------------------------------------
    static void TestPresentDirectoryAndOmission326()
    {
        Console.WriteLine("【测试 3.326】present 区分目录/不存在，并点出漏列的本轮改动");

        var root326 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Present326_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root326);
        try
        {
            var a326 = Path.Combine(root326, "a.pdf");
            var b326 = Path.Combine(root326, "b.pdf");
            var sub326 = Path.Combine(root326, "素材");
            File.WriteAllText(a326, "a", new System.Text.UTF8Encoding(false));
            File.WriteAllText(b326, "b", new System.Text.UTF8Encoding(false));
            Directory.CreateDirectory(sub326);

            var presented326 = new List<PresentPlugin.Deliverable>();
            var present326 = new PresentPlugin(root326)
            {
                OnPresented = files => presented326.AddRange(files),
                AutoFiles = () => [new PresentPlugin.Deliverable(a326, ""), new PresentPlugin.Deliverable(b326, "")],
            };

            // ① 目录 → 单独说是目录，并给出「逐个声明 / 先打包」
            var dirMsg326 = present326.Present("""[{"path":"素材"}]""");
            var okDir326 = dirMsg326.Contains("**目录**", StringComparison.Ordinal)
                && dirMsg326.Contains("逐个声明", StringComparison.Ordinal)
                && !dirMsg326.Contains("**不存在**", StringComparison.Ordinal)
                && ToolFailure.IsFailure("present", dirMsg326);
            Console.WriteLine($"  目录单独说明: {(okDir326 ? "OK" : "FAIL")}");

            // ② 不存在 → 单独说是不存在
            var missMsg326 = present326.Present("""[{"path":"nope.pdf"}]""");
            var okMiss326 = missMsg326.Contains("**不存在**", StringComparison.Ordinal)
                && !missMsg326.Contains("**目录**", StringComparison.Ordinal);
            Console.WriteLine($"  不存在单独说明: {(okMiss326 ? "OK" : "FAIL")}");

            // ③ 显式清单漏了 b.pdf → 点出来（但不代它补进清单）
            var okMsg326 = present326.Present("""[{"path":"a.pdf"}]""");
            var okOmit326 = okMsg326.StartsWith("已声明 1 个交付物", StringComparison.Ordinal)
                && okMsg326.Contains("未列入清单", StringComparison.Ordinal)
                && okMsg326.Contains("b.pdf", StringComparison.Ordinal)
                && presented326.Count == 1 && presented326[0].Path == a326;
            Console.WriteLine($"  漏列的本轮改动被点出: {(okOmit326 ? "OK" : "FAIL")}");

            // ④ 清单完整时不多嘴（避免每轮都刷一句）
            presented326.Clear();
            var fullMsg326 = present326.Present("""[{"path":"a.pdf"},{"path":"b.pdf"}]""");
            var okFull326 = fullMsg326 == "已声明 2 个交付物。";
            Console.WriteLine($"  清单完整时不提示: {(okFull326 ? "OK" : "FAIL")}");

            var ok326 = okDir326 && okMiss326 && okOmit326 && okFull326;
            Console.WriteLine($"  【测试 3.326】{(ok326 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root326, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.327 命令护栏的拒执不计入「换思路」
    //      会话 20261130-143547：6 次不同失败里 3 次是 `dir` 被重定向（第 15/40/504 步），
    //      第 6 次在 504 触发「这说明当前这条路走不通」——而模型正在正常推进。
    //      同签名重复与连续失败仍照常计数：拒执同样是「失败」，防死循环不减。
    // -----------------------------------------------------------------
    static void TestRedirectNotMindset327()
    {
        Console.WriteLine("【测试 3.327】命令护栏拒执不计入换思路，但照常计入重复失败");

        NudgeGate.Reset();
        try
        {
            static SKAgent.Llm.FunctionCallContent Call327(string arg)
            {
                var a = new ToolArguments { ["command"] = arg };
                return new FunctionCallContent("run_command", "P", null, a);
            }

            const string redirect = "错误: 未执行——查看目录/文件清单请用 list_files 或 glob，不要用 shell 的 dir。\n"
                + "建议: list_files(dir=\"x\") 列一层目录。";

            // ① 纯重定向失败：不计入不同签名，6 次也不触发换思路
            var guardA327 = new ToolFailureGuard();
            var mindsetA327 = string.Empty;
            for (var i = 0; i < 8; i++)
            {
                var hint = guardA327.Record(Call327($"dir d{i}"), failed: true, redirect);
                if (hint is not null && hint.Contains("换的是思路", StringComparison.Ordinal))
                    mindsetA327 = hint;
            }
            var okA327 = mindsetA327.Length == 0 && guardA327.DistinctFailures == 0;
            Console.WriteLine($"  纯重定向不触发换思路: {(okA327 ? "OK" : "FAIL")}");

            // ② 同签名重复：第 1 次只计数；第 2 次提示「别再原样重试」；第 3 次起拦截——口径不变
            //    （拦截在调用前查 BlockReason，所以第 3 次真实执行后计数就是 3，之后再调用直接拦下）
            var guardB327 = new ToolFailureGuard();
            var first327 = guardB327.Record(Call327("dir same"), failed: true, redirect);
            var second327 = guardB327.Record(Call327("dir same"), failed: true, redirect);
            var okB327 = first327 is null
                && second327 is not null && second327.Contains("不要再原样重试", StringComparison.Ordinal)
                && guardB327.FailureCount(Call327("dir same")) == 2
                && guardB327.BlockReason(Call327("dir same")) is null;
            guardB327.Record(Call327("dir same"), failed: true, redirect);
            okB327 = okB327
                && guardB327.FailureCount(Call327("dir same")) == 3
                && guardB327.BlockReason(Call327("dir same")) is not null;
            Console.WriteLine($"  同签名重复照常提示/拦截: {(okB327 ? "OK" : "FAIL")}");
            if (!okB327)
                Console.WriteLine($"    诊断 first=[{first327}] second=[{second327}] count={guardB327.FailureCount(Call327("dir same"))} block=[{guardB327.BlockReason(Call327("dir same"))}]");

            // ③ 混入真实失败：重定向不计入，真实失败到第 6 个仍触发
            var guardC327 = new ToolFailureGuard();
            var mindsetC327 = string.Empty;
            for (var i = 0; i < 3; i++)
                guardC327.Record(Call327($"dir c{i}"), failed: true, redirect);
            for (var i = 0; i < 6; i++)
            {
                var hint = guardC327.Record(
                    Call327($"py -3 fail{i}.py"), failed: true, "退出码: 1\n错误输出:\nTraceback");
                if (hint is not null && hint.Contains("换的是思路", StringComparison.Ordinal))
                    mindsetC327 = hint;
            }
            var okC327 = mindsetC327.Length > 0 && guardC327.DistinctFailures == 6;
            Console.WriteLine($"  真实失败仍按 6 次触发: {(okC327 ? "OK" : "FAIL")}");

            // ④ 不传 result 时行为与旧版一致（调用方迁移期/第三方调用不受影响）
            var guardD327 = new ToolFailureGuard();
            for (var i = 0; i < 6; i++)
                guardD327.Record(Call327($"dir old{i}"), failed: true);
            var okD327 = guardD327.DistinctFailures == 6;
            Console.WriteLine($"  不传结果时维持旧口径: {(okD327 ? "OK" : "FAIL")}");

            // ⑤ 判据只认首行（日志正文里出现同字样不算）
            var okE327 = ToolFailure.IsRedirectRefusal(redirect)
                && !ToolFailure.IsRedirectRefusal("退出码: 0\n标准输出:\n错误: 未执行——这只是在日志里");
            Console.WriteLine($"  只认首行: {(okE327 ? "OK" : "FAIL")}");

            var ok327 = okA327 && okB327 && okC327 && okD327 && okE327;
            Console.WriteLine($"  【测试 3.327】{(ok327 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            NudgeGate.Reset();
        }
    }

    // -----------------------------------------------------------------
    // 3.328 Python 脚本名撞标准库（circular import）与 PowerShell WinRT 类型加载
    //      会话 20261130-143547 第 28 步 `.agent-tmp/inspect.py` →
    //      partially initialized module … (most likely due to a circular import)，改名后通过；
    //      第 101 步 `New-Object Windows.Globalization.Language` → 找不到类型，模型两步后自恢复。
    // -----------------------------------------------------------------
    static void TestCircularImportAndWinRt328()
    {
        Console.WriteLine("【测试 3.328】脚本名撞标准库与 WinRT 类型加载的专用建议");

        // 真实 traceback 的异常行是 `AttributeError: partially initialized module 'x' …`——
        // 异常名与「has no attribute」都在同一行。两条规则都会说「改代码」，但只有 circular import
        // 告诉模型「是文件名撞了标准库，改名即可」，所以它必须排在 `has no attribute` 之前。
        var circular328 = "退出码: 1\n错误输出:\nTraceback (most recent call last):\n"
            + "  File \"E:\\proj\\.agent-tmp\\inspect.py\", line 1, in <module>\n"
            + "    import pymupdf, sys, glob, os\n"
            + "  File \"…\\pymupdf\\__init__.py\", line 18, in <module>\n"
            + "    import inspect\n"
            + "  File \"E:\\proj\\.agent-tmp\\inspect.py\", line 3, in <module>\n"
            + "    doc = pymupdf.open(f)\n"
            + "AttributeError: partially initialized module 'pymupdf' from '…\\pymupdf\\__init__.py'"
            + " has no attribute 'open' (most likely due to a circular import)";
        var advCircular328 = FailureHint.For(circular328) ?? "";
        // 文案全文相同，但规则表里的版本不带「运行期异常」前缀——用包含判据，别绑死来源。
        var okCircular328 = advCircular328.Contains("脚本的文件名与标准库", StringComparison.Ordinal)
            && advCircular328.Contains("改名（如 scan_pdfs.py）", StringComparison.Ordinal)
            && !advCircular328.Contains("库版本的 API 名不同", StringComparison.Ordinal);
        Console.WriteLine($"  circular import 指向「脚本名撞标准库」: {(okCircular328 ? "OK" : "FAIL")}");

        var winrt328 = "退出码: 1\n错误输出:\n"
            + "New-Object : 找不到类型 [Windows.Globalization.Language]: 请确认加载了包含该类型的程序集。\n"
            + "所在位置 E:\\proj\\.agent-tmp\\ocr_one.ps1:14 字符: 9\n"
            + "+ $lang = New-Object Windows.Globalization.Language 'zh-Hans-CN'";
        var advWinrt328 = FailureHint.For(winrt328) ?? "";
        var okWinrt328 = advWinrt328 == FailureHint.WinRtTypeAdvice
            && advWinrt328.Contains("ContentType=WindowsRuntime", StringComparison.Ordinal);
        Console.WriteLine($"  WinRT 类型给出预加载程序集写法: {(okWinrt328 ? "OK" : "FAIL")}");

        // 反例：普通「找不到文件」不能被这条劫持
        var okNoFalse328 = FailureHint.For("错误: 找不到文件 x.txt")?.Contains("WinRT", StringComparison.Ordinal) != true;
        Console.WriteLine($"  普通报错不被劫持: {(okNoFalse328 ? "OK" : "FAIL")}");

        var ok328 = okCircular328 && okWinrt328 && okNoFalse328;
        Console.WriteLine($"  【测试 3.328】{(ok328 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.329 – 3.334：会话 20261201-095607（PPT 封面），逐条见下方用例实现。
    // -----------------------------------------------------------------

    // 3.329 命令输出被自己的清理命令删掉后仍能完整返回（内存镜像）
    static void TestCommandOutputSurvivesLogDeletion329()
    {
        Console.WriteLine("【测试 3.329】结果日志被命令删掉后输出不丢失");
        var dir329 = Path.Combine(Path.GetTempPath(), "skagent-e2e-329-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(dir329);

            // ① 单元层：写入 → 删除落盘文件 → ReadText 仍返回全文，且不标记 OutputLost
            var path329a = Path.Combine(dir329, "a.out");
            var cap329a = new CommandPlugin.OutputCapture(path329a);
            var payload329a = Encoding.UTF8.GetBytes("cleaned\n第二行中文\n");
            cap329a.Write(payload329a, payload329a.Length);
            File.Delete(path329a);   // 与清理命令 glob('.agent-tmp\\*') 的效果相同
            var text329a = cap329a.ReadText();
            var okMirror329 = text329a.Contains("cleaned", StringComparison.Ordinal)
                && text329a.Contains("第二行中文", StringComparison.Ordinal)
                && !cap329a.OutputLost;
            cap329a.Dispose();
            Console.WriteLine($"  落盘日志被删后仍返回全文: {(okMirror329 ? "OK" : "FAIL")}");

            // ② 未删文件时镜像与落盘内容一致（不能让镜像悄悄改变正常路径的结果）
            var path329b = Path.Combine(dir329, "b.out");
            var cap329b = new CommandPlugin.OutputCapture(path329b);
            var payload329b = Encoding.GetEncoding(936).GetBytes("GBK 行一\n");
            cap329b.Write(payload329b, payload329b.Length);
            var okSame329 = cap329b.ReadText().TrimEnd() == "GBK 行一"
                && cap329b.OutputLost == false;
            cap329b.Dispose();
            Console.WriteLine($"  未删文件时内容与编码不变: {(okSame329 ? "OK" : "FAIL")}");

            // ③ 真实 run_command：脚本（与 cmd-run-*.out 不同目录，避免删掉自己）把落盘日志所在
            //    目录清空——与实测会话的清理命令同频——然后打印标记。cmd-run-*.out/.err 此时
            //    仍被写入句柄开着，删除成功（FileShare.Delete），按路径重开必然失败。
            var spill329 = Path.Combine(dir329, ".agent-tmp");
            Directory.CreateDirectory(spill329);
            var scriptDir329 = Path.Combine(dir329, "scripts");
            Directory.CreateDirectory(scriptDir329);
            var script329 = Path.Combine(scriptDir329,
                OperatingSystem.IsWindows() ? "clean-then-print.cmd" : "clean-then-print.sh");
            if (OperatingSystem.IsWindows())
                File.WriteAllText(script329,
                    "@echo off\r\n"
                    + $"del /q \"{spill329}\\*\" 2>nul\r\n"
                    + "echo cleaned-after-delete\r\n");
            else
                File.WriteAllText(script329,
                    $"#!/bin/sh\nrm -f '{spill329}'/* 2>/dev/null\necho cleaned-after-delete\n");
            var cmd329 = new CommandPlugin(dir329, spill329);
            var command329 = OperatingSystem.IsWindows() ? $"\"{script329}\"" : $"sh \"{script329}\"";
            var result329 = cmd329.RunCommandAsync(command329, 20000).GetAwaiter().GetResult();
            var okRun329 = result329.StartsWith("退出码: 0", StringComparison.Ordinal)
                && result329.Contains("cleaned-after-delete", StringComparison.Ordinal)
                && !result329.Contains("（无输出）", StringComparison.Ordinal);
            Console.WriteLine($"  真实命令删掉自身日志后仍返回输出: {(okRun329 ? "OK" : "FAIL")}");
            if (!okRun329) Console.WriteLine($"    result: {result329.Replace("\n", " | ")}");

            var ok329 = okMirror329 && okSame329 && okRun329;
            Console.WriteLine($"  【测试 3.329】{(ok329 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir329, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // 3.330 Python PermissionError（文件被占用）给「查占用进程」，不再说「代码本身写错」
    static void TestPermissionErrorAdvice330()
    {
        Console.WriteLine("【测试 3.330】PermissionError 指向文件占用而非代码写错");

        // 原文形态：会话 20261201-095607 第 17 步（残留 wpp.exe 锁着 .pptx）
        var permission330 = "退出码: 1\n错误输出:\nTraceback (most recent call last):\n"
            + "  File \"E:\\proj\\build_deck.py\", line 88, in <module>\n"
            + "PermissionError: [Errno 13] Permission denied: 'E:\\proj\\聚力跨境·赋能出海-政务版.pptx'";
        var advPermission330 = FailureHint.For(permission330) ?? "";
        var okPermission330 = advPermission330 == FailureHint.FileInUseAdvice
            && advPermission330.Contains("文件被占用", StringComparison.Ordinal)
            && advPermission330.Contains("~$", StringComparison.Ordinal)
            && advPermission330.Contains("tasklist", StringComparison.OrdinalIgnoreCase)
            && !advPermission330.Contains("运行期异常", StringComparison.Ordinal)
            && !advPermission330.Contains("错在**代码本身**", StringComparison.Ordinal);
        Console.WriteLine($"  PermissionError 指向占用进程: {(okPermission330 ? "OK" : "FAIL")}");

        // 系统文案（cmd 的「拒绝访问」）仍是同一条建议
        var denied330 = "错误输出:\n拒绝访问。";
        var okDenied330 = FailureHint.For(denied330) == FailureHint.FileInUseAdvice;
        Console.WriteLine($"  「拒绝访问」与 PermissionError 同一条建议: {(okDenied330 ? "OK" : "FAIL")}");

        // 反例：其它运行期异常仍走通用文案（不能被权限族吞掉）
        var other330 = "Traceback (most recent call last):\n  File \"x.py\", line 3, in <module>\nKeyError: 'name'";
        var okOther330 = FailureHint.For(other330)?.Contains("运行期异常 KeyError", StringComparison.Ordinal) == true;
        Console.WriteLine($"  KeyError 仍走运行期建议: {(okOther330 ? "OK" : "FAIL")}");

        var ok330 = okPermission330 && okDenied330 && okOther330;
        Console.WriteLine($"  【测试 3.330】{(ok330 ? "全部 OK" : "存在失败项")}\n");
    }

    // 3.331 ImportError 的同名撞库形态（同属「脚本名撞标准库」）
    static void TestStdlibShadowImportError331()
    {
        Console.WriteLine("【测试 3.331】cannot import name + same name as stdlib → 脚本改名");

        // 原文形态：会话 20261201-095607 第 68 步（.agent-tmp\bisect.py）
        var bisect331 = "退出码: 1\n错误输出:\nTraceback (most recent call last):\n"
            + "  File \"E:\\proj\\.agent-tmp\\bisect.py\", line 12, in <module>\n"
            + "    from pptx import Presentation\n"
            + "ImportError: cannot import name 'bisect' from 'bisect' (consider renaming "
            + "'E:\\proj\\.agent-tmp\\bisect.py' since it has the same name as the standard "
            + "library module named 'bisect' and prevents importing that standard library module)";
        var advBisect331 = FailureHint.For(bisect331) ?? "";
        var okBisect331 = advBisect331 == FailureHint.CircularImportAdvice
            && advBisect331.Contains("改名（如 scan_pdfs.py）", StringComparison.Ordinal)
            && !advBisect331.Contains("运行期异常", StringComparison.Ordinal);
        Console.WriteLine($"  ImportError 同名撞库指向改名: {(okBisect331 ? "OK" : "FAIL")}");

        // 3.328 的 circular import 形态仍走同一条建议（回归）
        var circular331 = "AttributeError: partially initialized module 'pymupdf' has no attribute 'open'"
            + " (most likely due to a circular import)";
        var okCircular331 = FailureHint.For(circular331) == FailureHint.CircularImportAdvice;
        Console.WriteLine($"  circular import 形态不受影响: {(okCircular331 ? "OK" : "FAIL")}");

        // 反例：普通 ImportError（依赖自身缺符号、无同名标记）仍走运行期建议
        var plain331 = "Traceback (most recent call last):\n  File \"x.py\", line 2, in <module>\n"
            + "ImportError: cannot import name 'foo' from 'mylib'";
        var okPlain331 = FailureHint.For(plain331)?.Contains("运行期异常 ImportError", StringComparison.Ordinal) == true;
        Console.WriteLine($"  普通 ImportError 仍走运行期建议: {(okPlain331 ? "OK" : "FAIL")}");

        var ok331 = okBisect331 && okCircular331 && okPlain331;
        Console.WriteLine($"  【测试 3.331】{(ok331 ? "全部 OK" : "存在失败项")}\n");
    }

    // 3.332 'NoneType' 的属性错误是「调用返回了 None」，不是「库改名」
    static void TestNoneTypeAttribute332()
    {
        Console.WriteLine("【测试 3.332】NoneType 属性错误区分于库版本改名");

        // 原文形态：会话 20261201-095607 第 3 步（WPS COM Open 返回 None）
        var none332 = "退出码: 1\n错误输出:\nTraceback (most recent call last):\n"
            + "  File \"render.py\", line 41, in <module>\n"
            + "    slide = pres.Slides.Add(1, 2)\n"
            + "AttributeError: 'NoneType' object has no attribute 'Slides'";
        var advNone332 = FailureHint.For(none332) ?? "";
        var okNone332 = advNone332 == FailureHint.NoneAttributeAdvice
            && advNone332.Contains("返回了 None", StringComparison.Ordinal)
            && advNone332.Contains("ActivePresentation", StringComparison.Ordinal)
            && !advNone332.Contains("库版本的 API 名不同", StringComparison.Ordinal);
        Console.WriteLine($"  NoneType 指向「调用返回 None」: {(okNone332 ? "OK" : "FAIL")}");

        // 3.323 ② 的 API 改名形态必须继续命中 HasNoAttributeAdvice（回归）
        var renamed332 = "Traceback (most recent call last):\n  File \"x.py\", line 3, in <module>\n"
            + "AttributeError: 'Document' object has no attribute 'load_page'";
        var okRenamed332 = FailureHint.For(renamed332) == FailureHint.HasNoAttributeAdvice;
        Console.WriteLine($"  真正的 API 改名仍给版本建议: {(okRenamed332 ? "OK" : "FAIL")}");

        var ok332 = okNone332 && okRenamed332;
        Console.WriteLine($"  【测试 3.332】{(ok332 ? "全部 OK" : "存在失败项")}\n");
    }

    // 3.333 read_skill / list_skills 给出技能目录（正文相对路径的基准）
    static void TestReadSkillDirectory333()
    {
        Console.WriteLine("【测试 3.333】read_skill / list_skills 给出技能目录");
        var root333 = Path.Combine(Path.GetTempPath(), "skagent-e2e-333-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var skills333 = Path.Combine(root333, "skills");
            var dir333 = Path.Combine(skills333, "pptx");
            Directory.CreateDirectory(Path.Combine(dir333, "scripts"));
            File.WriteAllText(Path.Combine(dir333, "SKILL.md"),
                "---\nname: pptx\ndescription: 生成演示文稿\n---\n\n# pptx\n脚本路径相对本技能目录：scripts/validate.py\n");
            var plugin333 = new SkillRegistryPlugin(skills333, root333);

            // ① 正文前有「技能目录: <绝对路径>」，模型据此拼脚本路径
            var read333 = plugin333.ReadSkill("pptx");
            var expectedDir333 = Path.GetDirectoryName(Path.Combine(dir333, "SKILL.md"))!;
            var okRead333 = read333.StartsWith($"技能目录: {expectedDir333}", StringComparison.Ordinal)
                && read333.Contains("scripts/validate.py", StringComparison.Ordinal);
            Console.WriteLine($"  read_skill 首行给出技能目录: {(okRead333 ? "OK" : "FAIL")}");

            // ② list_skills 每项带 path（SKILL.md 的绝对路径）
            using var list333 = JsonDocument.Parse(plugin333.ListSkills());
            var item333 = list333.RootElement.EnumerateArray().Single(e => e.GetProperty("name").GetString() == "pptx");
            var okList333 = item333.GetProperty("path").GetString() == Path.Combine(dir333, "SKILL.md");
            Console.WriteLine($"  list_skills 带 SKILL.md 路径: {(okList333 ? "OK" : "FAIL")}");

            // ③ 3.277 非法名的文案不变（前缀与「直接用这个名字重试即可」）
            var illegal333 = plugin333.ReadSkill("Pptx Deck");
            var okIllegal333 = illegal333.Contains("技能不存在", StringComparison.Ordinal)
                && ToolFailure.IsFailure("read_skill", illegal333);
            Console.WriteLine($"  非法名文案不变: {(okIllegal333 ? "OK" : "FAIL")}");

            var ok333 = okRead333 && okList333 && okIllegal333;
            Console.WriteLine($"  【测试 3.333】{(ok333 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root333, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // 3.334 UnicodeEncodeError 补控制台输出方向的出路
    static void TestConsoleEncodeAdvice334()
    {
        Console.WriteLine("【测试 3.334】UnicodeEncodeError 覆盖控制台输出（PYTHONIOENCODING）");

        // 原文形态：会话 20261201-095607 第 47 步（print 子进程输出 GBK 控制台）
        var encode334 = "Traceback (most recent call last):\n  File \"x.py\", line 9, in <module>\n"
            + "UnicodeEncodeError: 'gbk' codec can't encode character '\\u2713' in position 2: illegal multibyte sequence";
        var adv334 = FailureHint.For(encode334) ?? "";
        var ok334 = adv334.Contains("写出时的编码", StringComparison.Ordinal)   // 3.304 的判据不变
            && adv334.Contains("PYTHONIOENCODING", StringComparison.Ordinal)
            && adv334.Contains("utf-8", StringComparison.OrdinalIgnoreCase)
            && !adv334.Contains("运行期异常", StringComparison.Ordinal);
        Console.WriteLine($"  给出 PYTHONIOENCODING 出路: {(ok334 ? "OK" : "FAIL")}");

        Console.WriteLine($"  【测试 3.334】{(ok334 ? "全部 OK" : "存在失败项")}\n");
    }

    // 3.335 vuedx / vue-tsc 的 `file:line:col - error NNNN: msg` 诊断格式
    static void TestVuedxDiagnostics335()
    {
        Console.WriteLine("【测试 3.335】vuedx 横杠式诊断能解析、失败兜底不再只给 suggestion 尾巴");

        // 会话 20261202-095642 第 47 步：run_build 72.4s / 退出码 2，vuedx 报了 38 个错误，
        // 旧解析器一条都不认——结果正文只有 suggestion 6387 的尾巴，模型只好再花三步翻日志。
        var vuedx335 = string.Join("\n",
        [
            "> hm-erp@3.1.0 build",
            "> vuedx-typecheck && vite build",
            "",
            "src/views/crm/mock/data/user.ts:66:10 - error 2741: Property 'ownerUserId' is missing in type '{ name: string; }' but required in type 'Customer'.",
            "src/views/crm/mock/data/customer.ts:12:5 - error 2322: Type 'string' is not assignable to type 'number'.",
            "src/views/crm/mock/data/user.ts:72:3 - warning 6133: 'unusedVar' is declared but its value is never read.",
            "src/views/crm/mock/data/user.ts:80:5 - suggestion 6387: 'ownerUserId' is deprecated; use 'ownerId' instead.",
            "src/views/crm/mock/data/user.ts:88:5 - suggestion 6387: 'ownerName' is deprecated; use 'owner' instead.",
            "",
            "Found 2 errors.Running for E:\\proj\\hm-erp",
        ]);

        // ① 解析：error / warning 都进列表，suggestion 不进（它们不影响构建结果）
        var diags335 = BuildPlugin.ParseDiagnostics(vuedx335);
        var err335 = diags335.Where(d => d.Severity == "error").ToList();
        var okParse335 = err335.Count == 2
            && err335[0].Code == "2741"
            && err335[0].File == "src/views/crm/mock/data/user.ts"
            && err335[0].Line == 66 && err335[0].Column == 10
            && err335[0].Message.StartsWith("Property 'ownerUserId' is missing", StringComparison.Ordinal)
            && err335[1].Code == "2322" && err335[1].Line == 12
            && diags335.Count(d => d.Severity == "warning") == 1
            && !diags335.Any(d => d.Code == "6387");
        Console.WriteLine($"  横杠式 error/warning 解析、suggestion 排除: {(okParse335 ? "OK" : "FAIL")}");

        // ② 渲染：条数、错误清单、suggestion 计数，以及「自报 2 个」的解释
        var render335 = BuildPlugin.RenderDiagnostics(vuedx335, preferErrors: true);
        var okRender335 = render335.Contains("错误 2 个、警告 1 个", StringComparison.Ordinal)
            && render335.Contains("2741", StringComparison.Ordinal)
            && render335.Contains("user.ts:66", StringComparison.Ordinal)
            && render335.Contains("另有 2 条 suggestion", StringComparison.Ordinal)
            && !render335.Contains("6387", StringComparison.Ordinal);
        Console.WriteLine($"  渲染：错误在前、suggestion 只计数: {(okRender335 ? "OK" : "FAIL")}");

        // ③ 旧格式不受影响（回归 3.87）：MSBuild / GCC / 裸错误码
        var legacy335 = BuildPlugin.ParseDiagnostics(
            "A.cs(10,5): error CS1002: ; expected\n"
            + "C:\\src\\b.cpp:3:7: error: 'x' was not declared in this scope\n"
            + "error NU1101: Unable to find package Foo");
        var okLegacy335 = legacy335.Count == 3
            && legacy335[0].Code == "CS1002"
            && legacy335[1].Severity == "error" && legacy335[1].Line == 3
            && legacy335[2].Code == "NU1101";
        Console.WriteLine($"  MSBuild / GCC / 裸错误码格式不受影响: {(okLegacy335 ? "OK" : "FAIL")}");

        // ④ 完全不认识的格式失败：明说「没能解析」+ 自报条数；有含 error 的行就给错误段，没有才给尾部
        var unknown335 = "some tool said things\nWARNING: weird output\nFound 5 errors.\nlast line";
        var renderUnknown335 = BuildPlugin.RenderDiagnostics(unknown335, preferErrors: true);
        var okUnknown335 = renderUnknown335.Contains("未能解析出诊断", StringComparison.Ordinal)
            && renderUnknown335.Contains("输出自报 5 个错误", StringComparison.Ordinal)
            && renderUnknown335.Contains("--- 错误段 ---", StringComparison.Ordinal)
            && renderUnknown335.Contains("Found 5 errors.", StringComparison.Ordinal);
        var blind335 = "some tool said things\nstack overflow\nlast line";
        var renderBlind335 = BuildPlugin.RenderDiagnostics(blind335, preferErrors: true);
        var okUnknown335b = renderBlind335.Contains("未能解析出诊断", StringComparison.Ordinal)
            && renderBlind335.Contains("--- 输出尾部 ---", StringComparison.Ordinal)
            && renderBlind335.Contains("last line", StringComparison.Ordinal);
        Console.WriteLine($"  不认识的格式明说解析失败: {(okUnknown335 && okUnknown335b ? "OK" : "FAIL")}");

        // ⑤ 有显式 `--- 错误输出 ---` 分段时优先取那一段（不是盲取尾部）
        var sectioned335 = "退出码: 1\n--- 错误输出 ---\nTraceback (most recent call last):\n"
            + "  ModuleNotFoundError: No module named 'pptx'\n--- 标准输出 ---\nprogress 90%";
        var renderSection335 = BuildPlugin.RenderDiagnostics(sectioned335, preferErrors: true);
        var okSection335 = renderSection335.Contains("ModuleNotFoundError", StringComparison.Ordinal)
            && !renderSection335.Contains("progress 90%", StringComparison.Ordinal);
        Console.WriteLine($"  有错误分段时只取该段: {(okSection335 ? "OK" : "FAIL")}");

        // ⑥ 成功构建不触发兜底文案（preferErrors=false 且无诊断 → 不追加任何东西）
        var okSuccess335 = BuildPlugin.RenderDiagnostics("vite built in 113.8s\n✓ built", preferErrors: false) == "";
        Console.WriteLine($"  成功构建不加兜底段: {(okSuccess335 ? "OK" : "FAIL")}");

        // ⑦ 同类脚本提示：跑 build 时把 build:prod 露出来（D9-lite），不抄 package.json
        var root335 = Path.Combine(Path.GetTempPath(), "skagent-e2e-335-" + Guid.NewGuid().ToString("N")[..8]);
        var okOthers335 = false;
        try
        {
            Directory.CreateDirectory(Path.Combine(root335, "web"));
            File.WriteAllText(Path.Combine(root335, "web", "package.json"),
                """{"scripts":{"build":"vuedx-typecheck && vite build","build:prod":"vite build --mode production","test":"vitest","dev":"vite"}}""");
            var project335 = new BuildPlugin.BuildProject(
                BuildPlugin.BuildKind.Npm, Path.Combine(root335, "web"), "web", "web");
            var others335 = BuildPlugin.OtherVerificationScripts(project335, BuildPlugin.VerificationGoal.Build);
            okOthers335 = others335.Count == 1 && others335[0] == "build:prod";
            Console.WriteLine($"  同类脚本只列 build:prod: {(okOthers335 ? "OK" : "FAIL")}");
        }
        finally
        {
            try { Directory.Delete(root335, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }

        var ok335 = okParse335 && okRender335 && okLegacy335 && okUnknown335 && okUnknown335b
            && okSection335 && okSuccess335 && okOthers335;
        Console.WriteLine($"  【测试 3.335】{(ok335 ? "全部 OK" : "存在失败项")}\n");
    }

    // 3.336 管道过滤器尾巴（`npm run build 2>&1 | tail -40`）改走 run_build
    static void TestPipeFilterRedirect336()
    {
        Console.WriteLine("【测试 3.336】验证命令的纯读管道尾巴改走专用工具，不劈给 shell");

        // 会话 20261202-095642 第 46 步：旧实现把脚本名后的 token 一律当「转发参数」放行，
        // cmd 按 `|` 切成两条命令，`tail` 不存在（退出码 255）——构建根本没跑。
        var piped336 = CommandRedirect.TryRedirect("npm run build 2>&1 | tail -40") ?? "";
        var okPiped336 = piped336.Contains("run_build", StringComparison.Ordinal)
            && piped336.Contains(CommandRedirect.VerificationMarker, StringComparison.Ordinal)
            && piped336.Contains("管道过滤器", StringComparison.Ordinal)
            && piped336.Contains("已忽略", StringComparison.Ordinal);
        Console.WriteLine($"  npm run build 2>&1 | tail -40 → run_build: {(okPiped336 ? "OK" : "FAIL")}");

        // 脚本名与其它 flag 原样保留
        var yarn336 = CommandRedirect.TryRedirect("yarn build:prod 2>&1 | head -20") ?? "";
        var okYarn336 = yarn336.Contains("run_build", StringComparison.Ordinal)
            && yarn336.Contains("script=\"build:prod\"", StringComparison.Ordinal)
            && yarn336.Contains("| head -20", StringComparison.Ordinal);
        Console.WriteLine($"  yarn build:prod + 管道尾巴仍带 script: {(okYarn336 ? "OK" : "FAIL")}");

        // 真转发参数 / 会写文件的过滤器 / 执行别的命令：一律放行（回归 3.136 的语义）
        var okPass336 = CommandRedirect.TryRedirect("npm run build -- --mode production") is null
            && CommandRedirect.TryRedirect("npm run build 2>&1 | tee build.log") is null
            && CommandRedirect.TryRedirect("npm run build 2>&1 | py -3 post.py") is null
            && CommandRedirect.TryRedirect("npm run build > build.log") is null
            && CommandRedirect.TryRedirect("npm run build 2>&1 | tail -40 > out.txt") is null;
        Console.WriteLine($"  真参数 / 写文件 / 执行命令仍放行: {(okPass336 ? "OK" : "FAIL")}");

        // 粘在词上的竖线（2>&1|tail）同样识别
        var glued336 = CommandRedirect.TryRedirect("npm run build 2>&1|tail -40") ?? "";
        var okGlued336 = glued336.Contains("run_build", StringComparison.Ordinal);
        Console.WriteLine($"  2>&1|tail 粘连形态: {(okGlued336 ? "OK" : "FAIL")}");

        // 副作用提示：纯管道不提「文件不存在」，也不把命令推回 shell（3.305 的文件重定向文案不变）
        var pipeNote336 = CommandRedirect.SideEffectNote("npm run build 2>&1 | tail -40") ?? "";
        var fileNote336 = CommandRedirect.SideEffectNote("dotnet build > build.log") ?? "";
        var okSide336 = pipeNote336.Contains("整条没有执行", StringComparison.Ordinal)
            && pipeNote336.Contains("管道", StringComparison.Ordinal)
            && !pipeNote336.Contains("文件此刻并不存在", StringComparison.Ordinal)
            && !pipeNote336.Contains("把前半段单独用 run_command 跑一次", StringComparison.Ordinal)
            && fileNote336.Contains("文件此刻并不存在", StringComparison.Ordinal)
            && fileNote336.Contains("把前半段单独用 run_command 跑一次", StringComparison.Ordinal);
        Console.WriteLine($"  纯管道不指向「不存在文件」: {(okSide336 ? "OK" : "FAIL")}");

        // 流重定向（2>&1 / >nul）不算文件重定向：没有管道时也不该补「文件不存在」
        var okStreamOnly336 = CommandRedirect.SideEffectNote("npm run build 2>&1") is null
            && CommandRedirect.SideEffectNote("npm run build >nul") is null
            && CommandRedirect.SideEffectNote("npm run build > NUL") is null;
        Console.WriteLine($"  流重定向不按文件重定向处理: {(okStreamOnly336 ? "OK" : "FAIL")}");

        // 无管道的普通验证命令：文案与改动前一致（不附加任何说明）
        var plain336 = CommandRedirect.TryRedirect("npm run build") ?? "";
        var okPlain336 = plain336.Contains("run_build", StringComparison.Ordinal)
            && !plain336.Contains("管道过滤器", StringComparison.Ordinal);
        Console.WriteLine($"  无管道时文案不变: {(okPlain336 ? "OK" : "FAIL")}");

        // 文件工具重定向的副作用文案（3.305）不变
        var blockedRead336 = CommandRedirect.TryRedirect("type \"E:\\data\\a.txt\" > out.txt") ?? "";
        var okFile305336 = blockedRead336.Contains("不要去读", StringComparison.Ordinal)
            && blockedRead336.Contains("把前半段单独用 run_command 跑一次", StringComparison.Ordinal);
        Console.WriteLine($"  文件重定向文案回归: {(okFile305336 ? "OK" : "FAIL")}");

        var ok336 = okPiped336 && okYarn336 && okPass336 && okGlued336 && okSide336
            && okStreamOnly336 && okPlain336 && okFile305336;
        Console.WriteLine($"  【测试 3.336】{(ok336 ? "全部 OK" : "存在失败项")}\n");
    }

    // 3.337 todo_mark 的 target 抄了序号前缀（「12. 前端构建验证」）
    static void TestTodoOrdinalPrefix337()
    {
        Console.WriteLine("【测试 3.337】todo_mark 忽略 target 的序号前缀");

        // ① 纯函数矩阵：只剥「开头就是序号」的一种，正文中间的数字不动
        var okStrip337 =
            TodoPlugin.StripOrdinalPrefix("12. 前端构建验证") == "前端构建验证"
            && TodoPlugin.StripOrdinalPrefix("12、前端构建验证") == "前端构建验证"
            && TodoPlugin.StripOrdinalPrefix("12) 前端构建验证") == "前端构建验证"
            && TodoPlugin.StripOrdinalPrefix("12）前端构建验证") == "前端构建验证"
            && TodoPlugin.StripOrdinalPrefix("12 前端构建验证") == "前端构建验证"
            && TodoPlugin.StripOrdinalPrefix("第12项 前端构建验证") == "前端构建验证"
            && TodoPlugin.StripOrdinalPrefix("第 12 条 前端构建验证") == "前端构建验证"
            // 小数不是序号
            && TodoPlugin.StripOrdinalPrefix("修复 12.5 的精度") == "修复 12.5 的精度"
            && TodoPlugin.StripOrdinalPrefix("12.5 精度") == "12.5 精度"
            // 只有序号没有内容：返回空串（调用方保留原文报错）
            && TodoPlugin.StripOrdinalPrefix("第12项") == ""
            && TodoPlugin.StripOrdinalPrefix("第12项。") == ""
            && TodoPlugin.StripOrdinalPrefix("12.") == ""
            && TodoPlugin.StripOrdinalPrefix("") == "";
        Console.WriteLine($"  序号前缀剥离矩阵: {(okStrip337 ? "OK" : "FAIL")}");

        // ② 端到端：清单内容不带序号，target 抄了提示里的「12. 前端构建验证」也能改中第 12 项
        var todos337 = new TodoPlugin();
        var lines337 = Enumerable.Range(1, 12)
            .Select(i => i == 12 ? "- [ ] 前端构建验证" : $"- [ ] 步骤 {i}")
            .ToList();
        todos337.TodoWrite(string.Join("\n", lines337));
        var mark337 = todos337.TodoMark("12. 前端构建验证", "completed");
        var okMark337 = mark337.Contains("第 12 项", StringComparison.Ordinal)
            && mark337.Contains("completed", StringComparison.Ordinal)
            && todos337.Items[11].Status == "completed"
            && todos337.Items.Take(11).All(t => t.Status == "pending");
        Console.WriteLine($"  抄了序号前缀也能改中: {(okMark337 ? "OK" : "FAIL")}");

        // ③ 命不中时的报错说明「序号前缀会被忽略」，并给出实际匹配词
        var miss337 = todos337.TodoMark("12. 不存在的项", "completed");
        var okMiss337 = miss337.Contains("清单里没有含", StringComparison.Ordinal)
            && miss337.Contains("序号前缀会被忽略", StringComparison.Ordinal)
            && miss337.Contains("不存在的项", StringComparison.Ordinal)
            && miss337.Contains("当前清单", StringComparison.Ordinal);
        Console.WriteLine($"  命不中时说明前缀被忽略: {(okMiss337 ? "OK" : "FAIL")}");

        // ④ 不带前缀的普通片段：文案与之前一致（不追加「前缀被忽略」）
        var missPlain337 = todos337.TodoMark("不存在的项", "completed");
        var okMissPlain337 = missPlain337.Contains("清单里没有含「不存在的项」的项", StringComparison.Ordinal)
            && !missPlain337.Contains("序号前缀会被忽略", StringComparison.Ordinal);
        Console.WriteLine($"  普通片段报错文案不变: {(okMissPlain337 ? "OK" : "FAIL")}");

        // ⑤ 回归 3.252：纯数字序号与精确片段照常定位
        var okRegression337 = todos337.TodoMark("3", "in_progress").Contains("第 3 项", StringComparison.Ordinal)
            && todos337.TodoMark("前端构建", "pending").Contains("第 12 项", StringComparison.Ordinal);
        Console.WriteLine($"  纯序号 / 片段定位回归: {(okRegression337 ? "OK" : "FAIL")}");

        var ok337 = okStrip337 && okMark337 && okMiss337 && okMissPlain337 && okRegression337;
        Console.WriteLine($"  【测试 3.337】{(ok337 ? "全部 OK" : "存在失败项")}\n");
    }

    // 3.338 压缩摘要的构建状态：没跑起来的命令不记成「构建失败」，详情优先错误段
    static void TestBuildStateNotExecuted338()
    {
        Console.WriteLine("【测试 3.338】未执行的构建命令不进「最近一次构建结果」，详情取错误段");

        // ① 判定矩阵：命令不存在 / 预检失败 → 未执行；真实结果（成功或失败）→ 照常记录
        var okJudge338 =
            AgentService.BuildNotExecuted("run_command",
                "退出码: 255\n错误输出:\n'tail' 不是内部或外部命令，也不是可运行的程序")
            && AgentService.BuildNotExecuted("run_command",
                "退出码: 127\n错误输出:\nsh: 1: tail: command not found")
            && AgentService.BuildNotExecuted("run_build",
                "错误: 脚本 \"build:prod\" 不存在于 package.json（可用: build）")
            && !AgentService.BuildNotExecuted("run_build", "构建失败（退出码 2，用时 72.4s）\n项目: web")
            && !AgentService.BuildNotExecuted("run_build", "构建成功（退出码 0，用时 113.8s）\n项目: web")
            && !AgentService.BuildNotExecuted("run_command", "退出码: 0\n标准输出:\nBuilt")
            // 构建脚本内部打印的同名文案不算（退出码是 0）
            && !AgentService.BuildNotExecuted("run_command",
                "退出码: 0\n标准输出:\nC:\\tools\\sh.exe: tail: command not found");
        Console.WriteLine($"  未执行判定矩阵: {(okJudge338 ? "OK" : "FAIL")}");

        static ChatMessageContent BuildCall338(string id, string fn, ToolArguments args)
        {
            var msg = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
            msg.Items.Add(new FunctionCallContent(fn, "BuildPlugin", id, args));
            return msg;
        }

        static ChatMessageContent BuildResult338(string id, string fn, string plugin, string result)
            => new FunctionResultContent(
                new FunctionCallContent(fn, plugin, id, new ToolArguments()), result).ToChatMessage();

        // ② 真实的失败构建 + 之后一条没跑起来的命令：「最近一次构建结果」仍是那次真失败
        var history338 = new List<ChatMessageContent>
        {
            BuildCall338("b1", "run_build", new ToolArguments { ["target"] = "web" }),
            BuildResult338("b1", "run_build", "BuildPlugin",
                "构建失败（退出码 2，用时 72.4s）\n项目: web\n命令: npm run build\n"
                + "错误 1 个、警告 0 个\n"
                + "另有 2 条 suggestion（废弃 API / 未使用变量等，不影响构建）未列出。\n"
                + "--- 错误 ---\n"
                + "src/views/crm/mock/data/user.ts:66:10 error 2741: Property 'ownerUserId' is missing\n"
                + "--- 警告 ---\n"
                + "src/views/crm/mock/data/user.ts:80:5 - suggestion 6387: 'ownerUserId' is deprecated\n"
                + "同类其它脚本: build:prod（当前跑的是 build，需要时用 script 指定）\n"
                + "完整日志: C:\\tmp\\build.log"),
            BuildCall338("c1", "run_command", new ToolArguments { ["command"] = "npm run build 2>&1 | tail -40" }),
            BuildResult338("c1", "run_command", "CommandPlugin",
                "退出码: 255\n错误输出:\n'tail' 不是内部或外部命令，也不是可运行的程序"),
        };
        var states338 = AgentService.CollectBuildStates(history338);
        var okLatest338 = states338.TryGetValue("run_build", out var rb338)
            && rb338.Verdict.Contains("构建失败", StringComparison.Ordinal)
            && rb338.Detail.Contains("2741", StringComparison.Ordinal)
            && !rb338.Detail.Contains("6387", StringComparison.Ordinal)
            && !rb338.Detail.Contains("同类其它脚本", StringComparison.Ordinal)
            && states338.TryGetValue("run_command", out var rc338)
            && rc338.Verdict.Contains("未执行", StringComparison.Ordinal);
        Console.WriteLine($"  真失败保留、没跑起来标未执行: {(okLatest338 ? "OK" : "FAIL")}");
        if (!okLatest338 && states338.TryGetValue("run_build", out var dbg338))
            Console.WriteLine($"    run_build detail: {dbg338.Detail}");

        // ③ 只有一条没跑起来的命令：状态是「未执行」，不能写成「构建失败」
        // 只留 c1 的调用与结果（结果消息里没有 FunctionCallContent，不能按调用过滤）
        var only338 = AgentService.CollectBuildStates(history338.Skip(2).ToList());
        var okOnly338 = only338.TryGetValue("run_command", out var onlyRc338)
            && onlyRc338.Verdict.StartsWith("未执行", StringComparison.Ordinal)
            && !onlyRc338.Verdict.Contains("构建失败", StringComparison.Ordinal);
        Console.WriteLine($"  只有未执行记录时不冒充构建失败: {(okOnly338 ? "OK" : "FAIL")}");

        // ④ 摘要渲染：结论是「未执行」，命令不存在的那行不冒充错误详情
        var formatted338 = AgentService.FormatBuildStates(states338);
        var okFormat338 = formatted338.Contains("verdict: 未执行", StringComparison.Ordinal)
            && !formatted338.Contains("not recognized", StringComparison.Ordinal);
        Console.WriteLine($"  摘要渲染: {(okFormat338 ? "OK" : "FAIL")}");

        // ⑤ 扩展 3.142：没有「未执行」标记的常规失败，详情照常进摘要
        var plainFail338 = new List<ChatMessageContent>
        {
            BuildCall338("b2", "run_build", new ToolArguments { ["target"] = "web" }),
            BuildResult338("b2", "run_build", "BuildPlugin",
                "构建失败（退出码 1，用时 3.0s）\n项目: web\n命令: dotnet build\n"
                + "错误 1 个、警告 0 个\n--- 错误 ---\nA.cs(1,1): error CS1002: ; expected"),
        };
        var plain338 = AgentService.CollectBuildStates(plainFail338);
        var okPlain338 = plain338.TryGetValue("run_build", out var p338)
            && p338.Detail.Contains("CS1002", StringComparison.Ordinal)
            && p338.Verdict.Contains("构建失败", StringComparison.Ordinal);
        Console.WriteLine($"  扩展 3.142：常规失败详情照常: {(okPlain338 ? "OK" : "FAIL")}");

        var ok338 = okJudge338 && okLatest338 && okOnly338 && okFormat338 && okPlain338;
        Console.WriteLine($"  【测试 3.338】{(ok338 ? "全部 OK" : "存在失败项")}\n");
    }

    // 3.339 日志文件里的 grep 低产出：给「照日志自己的词搜」，不给 file_outline / glob
    static void TestGrepLogHint339()
    {
        Console.WriteLine("【测试 3.339】grep 低产出提示按目标区分源码与日志");

        // ① 目标识别：.log / .agent-tmp 下的文件是日志，源码不是
        var okDetect339 =
            FileSystemPlugin.LooksLikeLogTarget(".agent-tmp/build-1.log")
            && FileSystemPlugin.LooksLikeLogTarget("logs/run.LOG")
            && FileSystemPlugin.LooksLikeLogTarget("D:\\proj\\.agent-tmp\\out.txt")
            && !FileSystemPlugin.LooksLikeLogTarget("src/A.cs")
            && !FileSystemPlugin.LooksLikeLogTarget("src/logging.ts")
            && !FileSystemPlugin.LooksLikeLogTarget(null)
            && !FileSystemPlugin.LooksLikeLogTarget("  ");
        Console.WriteLine($"  日志目标识别: {(okDetect339 ? "OK" : "FAIL")}");

        // ② 日志专用提示：不推 file_outline / glob，改成「照日志的词搜 / 按行号读」+ 程序数出的 error 行数
        var logZero339 = FileSystemPlugin.GrepLowYieldHintForLog(0, 45);
        var okLogZero339 = logZero339.Contains("日志文件", StringComparison.Ordinal)
            && logZero339.Contains("45 行含 error", StringComparison.Ordinal)
            && logZero339.Contains("read_file", StringComparison.Ordinal)
            && logZero339.Contains("不是源码", StringComparison.Ordinal)
            && !logZero339.Contains("改用 file_outline", StringComparison.Ordinal);
        Console.WriteLine($"  日志零命中：照日志的词搜: {(okLogZero339 ? "OK" : "FAIL")}");

        // ③ 日志里根本没有 error 行的情形：明说，不让模型以为「关键词不对」
        var logEmpty339 = FileSystemPlugin.GrepLowYieldHintForLog(0, 0);
        var okLogEmpty339 = logEmpty339.Contains("没有含 error", StringComparison.Ordinal)
            && logEmpty339.Contains("read_file", StringComparison.Ordinal);
        Console.WriteLine($"  日志无 error 行时说明: {(okLogEmpty339 ? "OK" : "FAIL")}");

        // ④ 源码目标的提示不变（回归 3.177）
        var srcHint339 = FileSystemPlugin.GrepLowYieldHint(0);
        var okSrc339 = srcHint339.Contains("file_outline", StringComparison.Ordinal)
            && srcHint339.Contains("glob", StringComparison.Ordinal);
        Console.WriteLine($"  源码提示不变: {(okSrc339 ? "OK" : "FAIL")}");

        var root339 = Path.Combine(Path.GetTempPath(), "skagent-e2e-339-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(Path.Combine(root339, ".agent-tmp"));
            File.WriteAllText(Path.Combine(root339, ".agent-tmp", "build-1.log"),
                "> vuedx-typecheck\nsrc/a.ts:1:1 - error 2741: missing\nsrc/b.ts:2:1 - error 2741: missing\n"
                + "Found 2 errors.\n",
                new System.Text.UTF8Encoding(false));
            File.WriteAllText(Path.Combine(root339, "A.cs"),
                "class A { int Needle; }", new System.Text.UTF8Encoding(false));

            // ⑤ 端到端：日志里搜 `error TS`（日志用的是 ` - error 2741`）零命中 → 日志口径
            var fsLog339 = new FileSystemPlugin(root339, approveChanges: false);
            var logMiss339 = fsLog339.Grep("error TS", ".agent-tmp/build-1.log", "*", 200, true, "content", 0);
            var okLogMiss339 = logMiss339.StartsWith("未找到匹配", StringComparison.Ordinal)
                && logMiss339.Contains("这是日志文件", StringComparison.Ordinal)
                // 两条 error 行 + `Found 2 errors.` 统计行都含 error，共 3 行
                && logMiss339.Contains("3 行含 error", StringComparison.Ordinal)
                && !logMiss339.Contains("改用 file_outline", StringComparison.Ordinal);
            Console.WriteLine($"  日志文件 grep 零命中走日志口径: {(okLogMiss339 ? "OK" : "FAIL")}");
            if (!okLogMiss339) Console.WriteLine($"    logMiss: {logMiss339.Replace("\n", " | ")}");

            // ⑥ 源码文件同一模式仍走源码口径
            var fsSrc339 = new FileSystemPlugin(root339, approveChanges: false);
            var srcMiss339 = fsSrc339.Grep("NotThere", "A.cs", "*", 200, true, "content", 0);
            var okSrcMiss339 = srcMiss339.StartsWith("未找到匹配", StringComparison.Ordinal)
                && srcMiss339.Contains("file_outline", StringComparison.Ordinal)
                && !srcMiss339.Contains("这是日志文件", StringComparison.Ordinal);
            Console.WriteLine($"  源码文件 grep 仍走源码口径: {(okSrcMiss339 ? "OK" : "FAIL")}");

            // ⑦ 零变化编辑：文案点明 oldText == newText，且不算失败 / 不算 Write（D5）
            File.WriteAllText(Path.Combine(root339, "a.txt"), "line1\nline2\n", new System.Text.UTF8Encoding(false));
            var fsEdit339 = new FileSystemPlugin(root339, approveChanges: false);
            var noOp339 = fsEdit339.EditFile("a.txt",
                [new FileSystemPlugin.EditOperation { OldText = "line1", NewText = "line1" }]);
            var okNoOp339 = noOp339.StartsWith("未产生变化", StringComparison.Ordinal)
                && noOp339.Contains("oldText 与 newText 相同", StringComparison.Ordinal)
                && !ToolFailure.IsFailure("edit_file", noOp339)
                && ToolFailure.Judge("edit_file", noOp339) != ToolFailure.ToolOutcome.Failure
                && VerifyStaleness.Classify("edit_file", null, ToolFailure.Judge("edit_file", noOp339), noOp339)
                    == VerificationVerdict.None;
            Console.WriteLine($"  零变化编辑不算改过文件: {(okNoOp339 ? "OK" : "FAIL")}");

            // ⑧ 经典的「新内容与原文相同」文案仍是非失败、不计 Write（回归 3.102，纯判定层）
            const string sameText339 = "未产生变化: b.txt（新内容与原文相同）";
            var okSame339 = !ToolFailure.IsFailure("edit_file", sameText339)
                && VerifyStaleness.Classify("edit_file", null,
                    ToolFailure.Judge("edit_file", sameText339), sameText339) == VerificationVerdict.None;
            Console.WriteLine($"  替换后内容相同文案不变: {(okSame339 ? "OK" : "FAIL")}");

            var ok339 = okDetect339 && okLogZero339 && okLogEmpty339 && okSrc339
                && okLogMiss339 && okSrcMiss339 && okNoOp339 && okSame339;
            Console.WriteLine($"  【测试 3.339】{(ok339 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root339, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // 3.340 图片 / @session / @文件 三条预处理入口共用一条管线（执行中消息、-p 不再漏）
    static void TestInputEnrichment340()
    {
        Console.WriteLine("【测试 3.340】输入预处理管线覆盖图片 / @session / @文件");

        var root340 = Path.Combine(Path.GetTempPath(), "skagent-e2e-340-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(root340);
            var pngBytes340 = Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
            // 中文文件名：非 ASCII 路径与实测会话一致
            var imgName340 = "党建背景.png";
            var imgPath340 = Path.Combine(root340, imgName340);
            File.WriteAllBytes(imgPath340, pngBytes340);
            File.WriteAllText(Path.Combine(root340, "notes.md"), "需求：海报主色用红色\n",
                new System.Text.UTF8Encoding(false));

            // ① 图片 + @文件 同时出现：图片转附件、文件注入内容，@文件 不把图片当文本读
            var r340 = InputEnrichment.Prepare($"用 \"{imgPath340}\" 做底图，@notes.md 是需求", root340);
            var okImage340 = r340.Images.Count == 1
                && r340.Images[0].FileName == imgName340
                && r340.Text.Contains($"[图片 1：{imgPath340}]", StringComparison.Ordinal)
                && !r340.Text.Contains(imgPath340 + " 做底图", StringComparison.Ordinal);
            Console.WriteLine($"  中文路径图片转附件: {(okImage340 ? "OK" : "FAIL")}");
            if (!okImage340) Console.WriteLine($"    text: {r340.Text.Replace("\n", " | ")}");

            var okMention340 = r340.Text.Contains("[文件 1：", StringComparison.Ordinal)
                && r340.Text.Contains("<agent-file path=\"notes.md\">", StringComparison.Ordinal)
                && r340.Text.Contains("海报主色用红色", StringComparison.Ordinal);
            Console.WriteLine($"  @文件 内容随消息注入: {(okMention340 ? "OK" : "FAIL")}");

            var okNotice340 = r340.Notices.Any(n => n.Level == InputNoticeLevel.Info
                    && n.Text.Contains("已附加 1 张", StringComparison.Ordinal))
                && r340.Notices.Any(n => n.Level == InputNoticeLevel.Info
                    && n.Text.Contains("已附加 1 个文件", StringComparison.Ordinal));
            Console.WriteLine($"  两类提示分开上报: {(okNotice340 ? "OK" : "FAIL")}");

            // ② @session：loader 给出会话内容 → 注入不可信内容块；不给 loader 时按普通文本保留
            var sessionCalls340 = new List<string>();
            Func<string, SessionReferenceContent?> loader340 = id =>
            {
                sessionCalls340.Add(id);
                return id == "abc123" ? new SessionReferenceContent("abc123", "海报需求", "用户要党建联学主题的海报。") : null;
            };
            var r340b = InputEnrichment.Prepare("@session:abc123 接着这个会话的需求做", root340, loader340);
            var okSession340 = sessionCalls340.SequenceEqual(["abc123"])
                && r340b.Text.Contains("[会话 1：abc123]", StringComparison.Ordinal)
                && r340b.Text.Contains("<agent-session", StringComparison.Ordinal)
                && r340b.Notices.Any(n => n.Text.Contains("已引用 1 个会话", StringComparison.Ordinal));
            Console.WriteLine($"  @session 走 loader 注入: {(okSession340 ? "OK" : "FAIL")}");

            var r340c = InputEnrichment.Prepare("@session:abc123 继续", root340);
            var okNoLoader340 = r340c.Text == "@session:abc123 继续" && r340c.Notices.Count == 0;
            Console.WriteLine($"  无 loader 时 @session 原文不动: {(okNoLoader340 ? "OK" : "FAIL")}");

            // ③ 只发图片路径 → 文本替换成占位符、图片转附件。占位符本身非空，
            //    所以 ImageOnlyFallback 只在「替换后确实一个字都没剩」时兜底（保留为安全网）。
            var r340d = InputEnrichment.Prepare(imgPath340, root340);
            var okImageOnly340 = r340d.Images.Count == 1
                && r340d.Text == $"[图片 1：{imgPath340}]"
                && InputEnrichment.ImageOnlyFallback.Length > 0;
            Console.WriteLine($"  只发图片路径转附件: {(okImageOnly340 ? "OK" : "FAIL")}");
            if (!okImageOnly340) Console.WriteLine($"    text: {r340d.Text}");

            // ④ 不存在的图片路径保持原文（可能只是用户想生成的文件名），普通文本原样返回
            var r340e = InputEnrichment.Prepare("帮我生成 logo.png", root340);
            var okPlain340 = r340e.Text == "帮我生成 logo.png"
                && r340e.Images.Count == 0 && r340e.Notices.Count == 0;
            Console.WriteLine($"  普通文本原样返回: {(okPlain340 ? "OK" : "FAIL")}");

            // ⑤ 三者顺序：图片 → @session → @文件。先替换图片可避免 @文件 把二进制当文本，
            //    @session 在 @文件 之前（冒号不是合法路径字符）。一条输入里全带上验证。
            var r340f = InputEnrichment.Prepare(
                $"\"{imgPath340}\" @session:abc123 @notes.md", root340, loader340);
            var okOrder340 = r340f.Images.Count == 1
                && r340f.Text.Contains("[图片 1：", StringComparison.Ordinal)
                && r340f.Text.Contains("[会话 1：abc123]", StringComparison.Ordinal)
                && r340f.Text.Contains("[文件 1：", StringComparison.Ordinal);
            Console.WriteLine($"  图片 → @session → @文件 顺序: {(okOrder340 ? "OK" : "FAIL")}");
            if (!okOrder340) Console.WriteLine($"    text: {r340f.Text.Replace("\n", " | ")}");

            var ok340 = okImage340 && okMention340 && okNotice340 && okSession340
                && okNoLoader340 && okImageOnly340 && okPlain340 && okOrder340;
            Console.WriteLine($"  【测试 3.340】{(ok340 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root340, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // 3.341 没有可执行构建时，验证提醒的低两档也不点名 run_build / run_tests
    static void TestVerifyWordingNoBuild341()
    {
        Console.WriteLine("【测试 3.341】验证提醒在无构建目录不点名 run_build / run_tests");

        // 第 1 档（初犯）/ 第 2 档（再犯）：verificationAvailable=false 时不出现「运行 run_build」
        var degraded041 = VerifyReminder.Format(VerifyReminder.WriteThreshold, verificationAvailable: false);
        var degraded1341 = VerifyReminder.Format(VerifyReminder.WriteThreshold * 2, verificationAvailable: false);
        var okDegraded341 = degraded041 != VerifyReminder.Format(VerifyReminder.WriteThreshold)
            && degraded1341 != VerifyReminder.Format(VerifyReminder.WriteThreshold * 2)
            && degraded041.Contains("没有可执行的构建/测试", StringComparison.Ordinal)
            && degraded1341.Contains("没有可执行的构建/测试", StringComparison.Ordinal)
            && degraded041.Contains("客观核对", StringComparison.Ordinal)
            && degraded1341.Contains("客观核对", StringComparison.Ordinal)
            && !degraded041.Contains("run_build", StringComparison.Ordinal)
            && !degraded1341.Contains("run_build", StringComparison.Ordinal)
            // 仍要给可执行动作，不是撒手不管
            && degraded041.Contains("read_json_path", StringComparison.Ordinal)
            && degraded1341.Contains("check_placeholder_diff", StringComparison.Ordinal);
        Console.WriteLine($"  低两档改口为客观核对: {(okDegraded341 ? "OK" : "FAIL")}");
        if (!okDegraded341)
            Console.WriteLine($"    l0: {degraded041.Replace("\n", " | ")}\n    l1: {degraded1341.Replace("\n", " | ")}");

        // 每一档都必须能被压缩识别为系统注入（标记随文案变化，别漏）
        var okMarker341 = AgentService.IsInjectedPrompt(degraded041)
            && AgentService.IsInjectedPrompt(degraded1341)
            && AgentService.IsInjectedPrompt(VerifyReminder.Format(VerifyReminder.HardThreshold, verificationAvailable: false));
        Console.WriteLine($"  三档都可被识别为注入: {(okMarker341 ? "OK" : "FAIL")}");

        // 有构建能力时文案逐字不变（回归 3.315）：低两档仍点名 run_build / run_tests
        var normal041 = VerifyReminder.Format(VerifyReminder.WriteThreshold);
        var normal1341 = VerifyReminder.Format(VerifyReminder.WriteThreshold * 2);
        var okNormal341 = normal041.Contains("run_build", StringComparison.Ordinal)
            && normal1341.Contains("run_build", StringComparison.Ordinal)
            && normal041.Contains("但还没有验证过", StringComparison.Ordinal);
        Console.WriteLine($"  有构建能力时文案不变: {(okNormal341 ? "OK" : "FAIL")}");

        // 终端行同口径：低两档不写「已验证 / 立刻验证」这类有构建才成立的措辞
        var line041 = VerifyReminder.ConsoleLine(VerifyReminder.WriteThreshold, verificationAvailable: false);
        var line1341 = VerifyReminder.ConsoleLine(VerifyReminder.WriteThreshold * 2, verificationAvailable: false);
        var okConsole341 = line041.Contains("客观核对", StringComparison.Ordinal)
            && line041.Contains("本目录无可执行的构建/测试", StringComparison.Ordinal)
            && line1341.Contains("第 2 次提醒", StringComparison.Ordinal)
            && VerifyReminder.ConsoleLine(VerifyReminder.WriteThreshold)
                != VerifyReminder.ConsoleLine(VerifyReminder.WriteThreshold, verificationAvailable: false);
        Console.WriteLine($"  终端行同口径: {(okConsole341 ? "OK" : "FAIL")}");

        // HintFor 透传同一开关（调用方只传一个 bool）
        var okHint341 = VerifyReminder.HintFor(VerifyReminder.WriteThreshold, -1, verificationAvailable: false)
            == degraded041;
        Console.WriteLine($"  HintFor 透传 verificationAvailable: {(okHint341 ? "OK" : "FAIL")}");

        var ok341 = okDegraded341 && okMarker341 && okNormal341 && okConsole341 && okHint341;
        Console.WriteLine($"  【测试 3.341】{(ok341 ? "全部 OK" : "存在失败项")}\n");
    }

    // 3.342 run_command 把输出重定向进文件且失败时，结果要指向那个文件
    static void TestRedirectEmptyOutput342()
    {
        Console.WriteLine("【测试 3.342】输出被重定向到文件且失败时指向文件");

        var dir342 = Path.Combine(Path.GetTempPath(), "skagent-e2e-342-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(dir342);
            var cmd342 = new CommandPlugin(dir342, dir342);

            // ① 失败 + 输出全进文件 → 结果给出重定向目标。
            //    用脚本文件而不是 py -3：E2E 要在没装 Python 的机器上也能跑，
            //    且脚本文件执行走「一律放行」，不会被重定向规则拦掉。
            var failScript342 = Path.Combine(dir342, OperatingSystem.IsWindows() ? "fail.cmd" : "fail.sh");
            if (OperatingSystem.IsWindows())
                File.WriteAllText(failScript342, "@echo off\r\necho boom 1>&2\r\nexit /b 1\r\n");
            else
            {
                File.WriteAllText(failScript342, "#!/bin/sh\necho boom 1>&2\nexit 1\n");
                File.SetUnixFileMode(failScript342,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            var redirect342 = OperatingSystem.IsWindows()
                ? $"\"{failScript342}\" > fin.log 2>&1"
                : $"sh \"{failScript342}\" > fin.log 2>&1";
            var r342 = cmd342.RunCommandAsync(redirect342, 20000).GetAwaiter().GetResult();
            var okNote342 = r342.StartsWith("退出码:", StringComparison.Ordinal)
                && !r342.StartsWith("退出码: 0", StringComparison.Ordinal)
                && r342.Contains("（无输出）", StringComparison.Ordinal)
                && r342.Contains("重定向到了文件", StringComparison.Ordinal)
                && r342.Contains("fin.log", StringComparison.Ordinal)
                && r342.Contains("read_file", StringComparison.Ordinal);
            Console.WriteLine($"  失败 + 重定向 → 指向文件: {(okNote342 ? "OK" : "FAIL")}");
            if (!okNote342) Console.WriteLine($"    r: {r342.Replace("\n", " | ")}");

            // ② 成功 + 重定向：不补「失败原因在里面」（避免噪音）。
            //    非 Windows 以 `sh -c 'exit 0' > ok.log` 跑，同样一个字节都捕获不到。
            var command342b = OperatingSystem.IsWindows() ? "echo done > ok.log" : "sh -c 'exit 0' > ok.log 2>&1";
            var r342b = cmd342.RunCommandAsync(command342b, 20000).GetAwaiter().GetResult();
            var okSuccess342 = r342b.StartsWith("退出码: 0", StringComparison.Ordinal)
                && r342b.Contains("（无输出）", StringComparison.Ordinal)
                && !r342b.Contains("重定向到了文件", StringComparison.Ordinal);
            Console.WriteLine($"  成功 + 重定向不补提示: {(okSuccess342 ? "OK" : "FAIL")}");
            if (!okSuccess342) Console.WriteLine($"    r: {r342b.Replace("\n", " | ")}");

            // ③ 失败但没有重定向：只说「（无输出）」，不凭空指向文件
            var plain342 = OperatingSystem.IsWindows() ? "exit /b 3" : "exit 3";
            var r342c = cmd342.RunCommandAsync(plain342, 20000).GetAwaiter().GetResult();
            var okPlain342 = r342c.Contains("（无输出）", StringComparison.Ordinal)
                && !r342c.Contains("重定向到了文件", StringComparison.Ordinal);
            Console.WriteLine($"  无重定向时不指路: {(okPlain342 ? "OK" : "FAIL")}");

            // ④ 纯函数层：目标解析跳过 2>&1 / >nul / $null（流重定向不是文件）
            var okTargets342 = CommandRedirect.RedirectTargets("py a.py > out/a.txt 2>&1").SequenceEqual(["out/a.txt"])
                && CommandRedirect.RedirectTargets("cmd >nul 2>&1").Count == 0
                && CommandRedirect.RedirectTargets("cmd > $null").Count == 0;
            Console.WriteLine($"  重定向目标解析: {(okTargets342 ? "OK" : "FAIL")}");

            var ok342 = okNote342 && okSuccess342 && okPlain342 && okTargets342;
            Console.WriteLine($"  【测试 3.342】{(ok342 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(dir342, recursive: true); } catch { /* 清理失败不影响判定 */ }
        }
    }

    // 3.343 OpenCV 打不开非 ASCII 路径的图片 → 按根因回答，不落到 NoneType「检查路径」
    static void TestOpenCvNonAsciiPath343()
    {
        Console.WriteLine("【测试 3.343】OpenCV 非 ASCII 路径失败给出 imdecode 出路");

        // 原文形态：会话 20261202-134147 第 14:00 步（中文文件名 + 控制台到文件的重定向）
        var cvText343 = "[ WARN:0@120.1] global D:\\a\\opencv\\modules\\imgcodecs\\src\\loadsave.cpp (239) "
            + "cv::findDecoder imread_('党建联学聚合力-产教融合促发展.png'): can't open/read file: check file path/integrity\n"
            + "Traceback (most recent call last):\n  File \"render.py\", line 12, in <module>\n"
            + "    h, w = img.shape[:2]\n"
            + "AttributeError: 'NoneType' object has no attribute 'shape'";
        var adv343 = FailureHint.For(cvText343) ?? "";
        var okAdv343 = adv343 == FailureHint.OpenCvNonAsciiPathAdvice
            && adv343.Contains("非 ASCII", StringComparison.Ordinal)
            && adv343.Contains("np.fromfile", StringComparison.Ordinal)
            && adv343.Contains("cv2.imdecode", StringComparison.Ordinal)
            && adv343.Contains("cv2.imencode", StringComparison.Ordinal)
            && !adv343.Contains("Open` 失败会返回 None", StringComparison.Ordinal)
            && adv343 != FailureHint.NoneAttributeAdvice;
        Console.WriteLine($"  OpenCV 非 ASCII 路径按根因回答: {(okAdv343 ? "OK" : "FAIL")}");

        // 两种标记都能命中：只有 imread_ 那行（日志截断/没带 Traceback 时）
        var okMarker343 = FailureHint.For("cv2.error: imread_('a.png'): can't open/read file")
                == FailureHint.OpenCvNonAsciiPathAdvice
            && FailureHint.For("cv::findDecoder imread_ failed") == FailureHint.OpenCvNonAsciiPathAdvice;
        Console.WriteLine($"  两种标记都能命中: {(okMarker343 ? "OK" : "FAIL")}");

        // 回归 3.332 / 3.323：普通 NoneType 与 API 改名仍走各自的建议
        var okRegression343 =
            FailureHint.For("AttributeError: 'NoneType' object has no attribute 'Slides'")
                == FailureHint.NoneAttributeAdvice
            && FailureHint.For("AttributeError: 'Document' object has no attribute 'load_page'")
                == FailureHint.HasNoAttributeAdvice;
        Console.WriteLine($"  NoneType / API 改名回归: {(okRegression343 ? "OK" : "FAIL")}");

        var ok343 = okAdv343 && okMarker343 && okRegression343;
        Console.WriteLine($"  【测试 3.343】{(ok343 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.344 present 拒绝临时目录里的交付物（会话 20261203-085848 第 1219 步：重启后路径不存在）
    // -----------------------------------------------------------------
    static void TestPresentTempDeliverable344()
    {
        Console.WriteLine("【测试 3.344】present 拒绝临时目录里的交付物，成品要先复制到项目根");

        var root344 = Path.Combine(Path.GetTempPath(), "skagent-e2e344-" + Guid.NewGuid().ToString("N")[..8]);
        var temp344 = Path.Combine(root344, ".agent-tmp");
        string? others344 = null;
        try
        {
            Directory.CreateDirectory(temp344);
            var product344 = Path.Combine(root344, "海报.png");
            var script344 = Path.Combine(temp344, "draw_v2.py");
            var saved344 = Path.Combine(temp344, "海报.png");   // 曾直接画进临时目录的那一版
            File.WriteAllText(product344, "png", new UTF8Encoding(false));
            File.WriteAllText(script344, "print(1)", new UTF8Encoding(false));
            File.WriteAllText(saved344, "png", new UTF8Encoding(false));

            var presented344 = new List<PresentPlugin.Deliverable>();
            var present344 = new PresentPlugin(root344, temp344)
            {
                OnPresented = files => presented344.AddRange(files),
            };

            // ① 显式声明临时目录里的文件 → 拒绝，且点名是该文件、说清目录会被清空、给出 copy_file 出路
            var msgTemp344 = present344.Present("""[{"path":".agent-tmp/海报.png","description":"v2 成品"}]""");
            var okTemp344 = msgTemp344.StartsWith("交付声明失败：", StringComparison.Ordinal)
                && msgTemp344.Contains("临时脚本目录", StringComparison.Ordinal)
                && msgTemp344.Contains(saved344, StringComparison.Ordinal)
                && msgTemp344.Contains("自动清空", StringComparison.Ordinal)
                && msgTemp344.Contains("copy_file", StringComparison.Ordinal)
                && msgTemp344.Contains("项目根", StringComparison.Ordinal)
                && presented344.Count == 0
                && ToolFailure.IsFailure("present", msgTemp344);
            Console.WriteLine($"  临时目录里的交付物被拒: {(okTemp344 ? "OK" : "FAIL")}");

            // ② 项目根里的文件照常通过（回归 3.145 / 3.326 的正常路径）
            var okMsg344 = present344.Present("""[{"path":"海报.png","description":"成品"}]""");
            var okRoot344 = okMsg344 == "已声明 1 个交付物。"
                && presented344.Count == 1
                && presented344[0].Path == product344;
            Console.WriteLine($"  项目根里的交付物照常通过: {(okRoot344 ? "OK" : "FAIL")}");

            // ③ 副本已复制到项目根：只声明副本（不碰临时目录那个）→ 通过
            presented344.Clear();
            var copy344 = Path.Combine(root344, "绘制脚本-v2.py");
            File.Copy(script344, copy344);
            var okCopy344 = present344.Present("""[{"path":"绘制脚本-v2.py"}]""") == "已声明 1 个交付物。"
                && presented344.Count == 1 && presented344[0].Path == copy344;
            Console.WriteLine($"  复制到项目根后可声明: {(okCopy344 ? "OK" : "FAIL")}");

            // ④ 混合清单：混了一个临时目录文件就整单拒绝（不能只滤掉它、默许其余通过——
            //    模型会以为 v2 成品也交付了）；AutoFiles 自动清单本身已被 IsIgnoredPath 滤净
            presented344.Clear();
            var mixed344 = present344.Present("""[{"path":"海报.png"},{"path":".agent-tmp/draw_v2.py"}]""");
            var okMixed344 = mixed344.StartsWith("交付声明失败：", StringComparison.Ordinal)
                && mixed344.Contains("draw_v2.py", StringComparison.Ordinal)
                && presented344.Count == 0;
            Console.WriteLine($"  混合清单整单拒绝: {(okMixed344 ? "OK" : "FAIL")}");

            // ④b 自动清单（程序生成，模型没有选择权）：临时目录项静默剔除；剔空时明说原因
            var presentedAuto344 = new List<PresentPlugin.Deliverable>();
            var autoPresent344 = new PresentPlugin(root344, temp344)
            {
                OnPresented = files => presentedAuto344.AddRange(files),
                AutoFiles = () => [new PresentPlugin.Deliverable(product344, ""),
                                   new PresentPlugin.Deliverable(saved344, "")],
            };
            var autoOk344 = autoPresent344.Present();
            var emptyAuto344 = new PresentPlugin(root344, temp344)
            {
                OnPresented = files => presentedAuto344.AddRange(files),
                AutoFiles = () => [new PresentPlugin.Deliverable(saved344, "")],
            };
            var autoEmpty344 = emptyAuto344.Present();
            var okAuto344 = autoOk344 == "已声明 1 个交付物（按本轮改动自动生成）。"
                && presentedAuto344.Count == 1 && presentedAuto344[0].Path == product344
                && autoEmpty344.StartsWith("交付声明失败：", StringComparison.Ordinal)
                && autoEmpty344.Contains("临时脚本目录", StringComparison.Ordinal)
                && ToolFailure.IsFailure("present", autoEmpty344);
            Console.WriteLine($"  自动清单剔除临时目录项: {(okAuto344 ? "OK" : "FAIL")}");

            // ⑤ 路径前缀只按分隔符比：`<root>/.agent-tmp2` 不是临时目录
            var temp2Dir344 = Path.Combine(root344, ".agent-tmp2");
            Directory.CreateDirectory(temp2Dir344);
            var temp2File344 = Path.Combine(temp2Dir344, "a.txt");
            File.WriteAllText(temp2File344, "x", new UTF8Encoding(false));
            presented344.Clear();
            var okPrefix344 = present344.Present("""[{"path":".agent-tmp2/a.txt"}]""") == "已声明 1 个交付物。"
                && presented344.Count == 1
                && present344.IsUnderTempDir(saved344)
                && !present344.IsUnderTempDir(temp2File344);
            Console.WriteLine($"  前缀相似目录不误判: {(okPrefix344 ? "OK" : "FAIL")}");

            // ⑥ 只认「项目根的子目录」：tempRoot 配成项目根本身 / 项目外目录时不生效——
            //    一次配置失误（TempDir 写成 "." 或绝对路径写错）不能放大成「所有交付物都被拒」
            var standalone344 = new PresentPlugin(root344);
            var sameRoot344 = new PresentPlugin(root344, root344);
            var outsideTemp344 = new PresentPlugin(root344, Path.GetTempPath());
            others344 = Path.Combine(Path.GetTempPath(), "skagent-e2e344-other-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(others344);
            var outsideFile344 = Path.Combine(others344, "x.png");
            File.WriteAllText(outsideFile344, "x", new UTF8Encoding(false));
            var okStandalone344 =
                standalone344.Present("""[{"path":".agent-tmp/海报.png"}]""") == "已声明 1 个交付物。"
                && sameRoot344.Present("""[{"path":"海报.png"}]""") == "已声明 1 个交付物。"
                && !sameRoot344.IsUnderTempDir(product344)
                && !outsideTemp344.IsUnderTempDir(outsideFile344)
                && !present344.IsUnderTempDir(outsideFile344)
                && present344.IsUnderTempDir(saved344);
            Console.WriteLine($"  临时目录须在项目根内才生效: {(okStandalone344 ? "OK" : "FAIL")}");

            var ok344 = okTemp344 && okRoot344 && okCopy344 && okMixed344 && okAuto344
                && okPrefix344 && okStandalone344;
            Console.WriteLine($"  【测试 3.344】{(ok344 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root344, recursive: true); } catch { /* 清理失败不影响判定 */ }
            try { if (others344 is not null) Directory.Delete(others344, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.345 临时目录里的文件没了：说清「目录会被清空」，不要只报相近名
    // -----------------------------------------------------------------
    static void TestPathMissingTempNote345()
    {
        Console.WriteLine("【测试 3.345】临时目录里的路径不存在时，点明目录会被清空");

        var root345 = Path.Combine(Path.GetTempPath(), "skagent-e2e345-" + Guid.NewGuid().ToString("N")[..8]);
        var temp345 = Path.Combine(root345, ".agent-tmp");
        try
        {
            Directory.CreateDirectory(temp345);
            var gone345 = Path.Combine(temp345, "draw_v2.py");

            // ① 纯函数：首行前缀不变（ToolFailure 判据），末尾补临时目录说明
            var tempMsg345 = FileSystemPlugin.PathMissingMessage("draw_v2.py", gone345, null, temp345);
            var okPrefixShape345 = tempMsg345.StartsWith("路径不存在: draw_v2.py", StringComparison.Ordinal)
                && tempMsg345.Contains("临时脚本目录", StringComparison.Ordinal)
                && tempMsg345.Contains("自动清空", StringComparison.Ordinal)
                && tempMsg345.Contains("项目根", StringComparison.Ordinal)
                && ToolFailure.IsFailure("read_file", tempMsg345);
            Console.WriteLine($"  临时目录路径带清空说明: {(okPrefixShape345 ? "OK" : "FAIL")}");

            // ② 非临时目录：一个字都不多（回归 3.145 之前的普通路径文案）
            var normal345 = FileSystemPlugin.PathMissingMessage("a.txt", Path.Combine(Path.GetTempPath(), "a.txt"), null, temp345);
            var okNormal345 = normal345 == $"路径不存在: a.txt（解析为 {Path.Combine(Path.GetTempPath(), "a.txt")}）。相对路径以基础目录为基准。";
            Console.WriteLine($"  普通路径不加说明: {(okNormal345 ? "OK" : "FAIL")}");

            // ③ 没传 tempRoot：与改动前逐字一致
            var noTemp345 = FileSystemPlugin.PathMissingMessage("draw_v2.py", gone345);
            var okNoTemp345 = !noTemp345.Contains("临时脚本目录", StringComparison.Ordinal)
                && noTemp345.StartsWith("路径不存在: draw_v2.py", StringComparison.Ordinal);
            Console.WriteLine($"  未配置临时目录时不加说明: {(okNoTemp345 ? "OK" : "FAIL")}");

            // ④ 相近名提示与清空说明并存：相近名在前，清空说明在尾部（两个提示都保留）
            var withSibling345 = FileSystemPlugin.PathMissingMessage(
                "draw_v3.py", gone345, ["draw_v2.py", "check.py"], temp345);
            var nearIdx345 = withSibling345.IndexOf("相近名称", StringComparison.Ordinal);
            var tempIdx345 = withSibling345.IndexOf("临时脚本目录", StringComparison.Ordinal);
            var okBoth345 = nearIdx345 > 0 && tempIdx345 > nearIdx345;
            Console.WriteLine($"  相近名 + 清空说明共存: {(okBoth345 ? "OK" : "FAIL")}");

            // ⑤ 真实 read_file：临时目录里不存在的文件，返回的正是这条文案
            //    （临时目录必须是**基础目录的子目录**，否则 FileSystemPlugin 不认——见构造函数的包含判定）
            var fs345 = new FileSystemPlugin(root345, approveChanges: false, tempRoot: temp345);
            var read345 = fs345.ReadFile(".agent-tmp/draw_v2.py");   // 相对项目根解析 → 正是临时目录里那个
            var okReal345 = read345.StartsWith("路径不存在: ", StringComparison.Ordinal)
                && read345.Contains("临时脚本目录", StringComparison.Ordinal);
            Console.WriteLine($"  真实 read_file 命中同一文案: {(okReal345 ? "OK" : "FAIL")}");

            // ⑥ 同一根因的目录侧：`list_files .agent-tmp/某个被清掉的子目录` 也要说清原因
            //    （首行前缀「目录不存在: 」不变，ToolFailure 判据照旧）
            var list345 = fs345.ListFiles(".agent-tmp/gone");
            var okList345 = list345.StartsWith("目录不存在: ", StringComparison.Ordinal)
                && list345.Contains("临时脚本目录", StringComparison.Ordinal)
                && ToolFailure.IsFailure("list_files", list345);
            Console.WriteLine($"  list_files 目录侧同一口径: {(okList345 ? "OK" : "FAIL")}");

            var ok345 = okPrefixShape345 && okNormal345 && okNoTemp345 && okBoth345 && okReal345 && okList345;
            Console.WriteLine($"  【测试 3.345】{(ok345 ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            try { Directory.Delete(root345, recursive: true); } catch { }
        }
    }

    // -----------------------------------------------------------------
    // 3.346 组合命令被拦：其余片段也没执行（会话 20261203-085848 第 622 步）
    // -----------------------------------------------------------------
    static void TestCompoundCommandUnrun346()
    {
        Console.WriteLine("【测试 3.346】组合命令被拦时，点明其余片段也没有执行");

        // 会话原句：目录查询 + 验证检查拼成一条，被拦后只解释了 dir 那一半，
        // 模型以为 final_check.py 已经跑过（实际一次都没跑）。
        var compound346 = CommandRedirect.TryRedirect(
            "dir /b .agent-tmp\\v2.png && py -3 .agent-tmp\\final_check.py") ?? "";
        var okCompound346 = compound346.Contains("错误: 未执行", StringComparison.Ordinal)
            && compound346.Contains("其余片段也都没有执行", StringComparison.Ordinal)
            && compound346.Contains("final_check.py", StringComparison.Ordinal)
            && !compound346.Contains("`dir /b", StringComparison.Ordinal);
        Console.WriteLine($"  验证那半段被点明没跑: {(okCompound346 ? "OK" : "FAIL")}");

        // 三段命令：两段未执行都得列出
        var three346 = CommandRedirect.TryRedirect("type a.txt; py b.py; dotnet build") ?? "";
        var okThree346 = three346.Contains("其余片段也都没有执行", StringComparison.Ordinal)
            && three346.Contains("py b.py", StringComparison.Ordinal)
            && three346.Contains("dotnet build", StringComparison.Ordinal);
        Console.WriteLine($"  多段命令逐段列出: {(okThree346 ? "OK" : "FAIL")}");

        // 纯函数层：单段 / 非法下标返回 null（不给单段命令加噪音）
        var okSeg346 = CommandRedirect.UnrunSegments(["dir d"], 0) is null
            && CommandRedirect.UnrunSegments(["dir d", "py x.py"], 0)?.Contains("py x.py", StringComparison.Ordinal) == true
            && CommandRedirect.UnrunSegments(["dir d", "py x.py"], 5) is null
            && CommandRedirect.UnrunSegments(null, 0) is null;
        Console.WriteLine($"  单段/非法下标不补噪音: {(okSeg346 ? "OK" : "FAIL")}");

        // 回归 3.305 / 3.309：单段命令文案不变，多段命令的原有断言仍然成立
        var single346 = CommandRedirect.TryRedirect("type \"E:\\data\\a.txt\"") ?? "";
        var okSingle346 = single346.Contains("错误: 未执行", StringComparison.Ordinal)
            && !single346.Contains("其余片段", StringComparison.Ordinal);
        var cross346 = CommandRedirect.TryRedirect(
            "py gen.py > .agent-tmp\\o2.txt 2>&1 & findstr /C:x .agent-tmp\\o2.txt") ?? "";
        var okCross346 = cross346.Contains("整条没有执行", StringComparison.Ordinal)
            && cross346.Contains("其余片段也都没有执行", StringComparison.Ordinal)
            && cross346.Contains("`py gen.py", StringComparison.Ordinal);
        Console.WriteLine($"  单段不变 / 多段叠加(3.305·3.309 回归): {(okSingle346 && okCross346 ? "OK" : "FAIL")}");

        // 放行的组合命令仍然放行（不因多段被误拦）
        var okPass346 = CommandRedirect.TryRedirect("py a.py && py b.py") is null
            && CommandRedirect.TryRedirect("git status; git diff") is null;
        Console.WriteLine($"  正常组合命令照常放行: {(okPass346 ? "OK" : "FAIL")}");

        var ok346 = okCompound346 && okThree346 && okSeg346 && okSingle346 && okCross346 && okPass346;
        Console.WriteLine($"  【测试 3.346】{(ok346 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.347 进度行动画：明细宽度不可信的字符撑破行宽 → 每帧堆一行
    // -----------------------------------------------------------------
    static void TestLiveDetailWidth347()
    {
        Console.WriteLine("【测试 3.347】动态计时行的明细按可信宽度过滤/尾截，不再撑破行宽");

        // 会话原文：flutter build 的子进程输出 GBK/UTF-8 混排，逐行解码后带 U+FFFD 与制表线 ╪ ║，
        // TextWidth 按 1 列算、终端按 2 列渲染 → 行溢出折行，\r 只覆盖第一视觉行，
        // 一次 95 秒的构建在滚动区堆了近 30 行残影。

        // A：宽度白名单——ASCII 与 CJK 保留，替换符 / 私用区 / 制表线 / Ambiguous 一律丢弃
        var mixed = "构建 OK�╪║·✓42%";
        var safe = TextWidth.SafeForDisplay(mixed);
        var okSafe = safe == "构建 OK42%"
            && TextWidth.SafeForDisplay(null) == ""
            && TextWidth.SafeForDisplay("plain ascii -Xlint:deprecation") == "plain ascii -Xlint:deprecation";
        Console.WriteLine($"  宽度白名单过滤: {(okSafe ? "OK" : "FAIL")}（{safe}）");

        // B：LineTap.Clean 消费同一份白名单（进度明细不会再把乱码送进 LiveElapsed）
        var cleaned = CommandPlugin.LineTap.Clean("  javac ╪ -Xlint:deprecation �  ");
        var okClean = cleaned == "javac -Xlint:deprecation";
        Console.WriteLine($"  明细清理顺带过滤: {(okClean ? "OK" : "FAIL")}（{cleaned}）");

        // C：尾部截断——保留的是「现在」（42%），不是每次一样的开头
        var longText = "Building bundle for release with a very long prefix that matters less 42%";
        var tail = ScrollbackBuffer.TailToWidth(longText, 20);
        var okTail = ScrollbackBuffer.WidthOf(tail) <= 20
            && tail.StartsWith('…') && tail.EndsWith("42%")
            && ScrollbackBuffer.TailToWidth("short", 20) == "short"
            && ScrollbackBuffer.TailToWidth("", 20) == "";
        Console.WriteLine($"  超宽保留尾部: {(okTail ? "OK" : "FAIL")}（{tail}）");

        // D：双宽字符不从中间劈开（宽度预算 7：… + 3 个汉字 = 7 列）
        var cjkTail = ScrollbackBuffer.TailToWidth("开头可以丢掉的文字结束", 7);
        var okCjk = ScrollbackBuffer.WidthOf(cjkTail) <= 7 && cjkTail.StartsWith('…');
        Console.WriteLine($"  CJK 尾截不劈字: {(okCjk ? "OK" : "FAIL")}（{cjkTail}）");

        // E：ClampToWindow 兜底——整行超宽时截到窗口内，带颜色的行补 reset
        var colored = "\x1b[36m" + new string('x', 200) + "\x1b[0m";
        var clamped = AgentService.LiveElapsed.ClampToWindow(colored, 40);
        var okClamp = ScrollbackBuffer.WidthOf(clamped) <= 40
            && clamped.EndsWith(TerminalStyle.Reset, StringComparison.Ordinal)
            && AgentService.LiveElapsed.ClampToWindow("short", 40) == "short";
        Console.WriteLine($"  超宽兜底硬截: {(okClamp ? "OK" : "FAIL")}");

        // F：真实 LiveElapsed——先喂乱码、再喂超长 ASCII，写出的每一帧都不超过窗口宽度
        int expectedWidth;
        try { expectedWidth = Math.Max(24, Console.WindowWidth - 1); } catch { expectedWidth = 79; }

        var liveWriter = new StringWriter();
        var originalOut = Console.Out;
        try
        {
            Console.SetOut(liveWriter);
            CommandProgress.Begin();
            // 第一段：宽度不可信的字符（混排解码残留）只能整段丢掉，不能进帧
            CommandProgress.Report("  garbled ╪║" + new string('�', 40) + "   ");
            using var live = new AgentService.LiveElapsed(
                "  O run_build ", System.Diagnostics.Stopwatch.StartNew(),
                () => CommandProgress.LastDetail);
            // Start 立即画一帧（此时明细是上面那条乱码，应被整段过滤掉）
            live.Start();
            // 第二段：超长 ASCII，按窗口尾截后仍以最有信息量的结尾收束
            CommandProgress.Report("Building bundle with Gradle and a long prefix " + new string('x', 200) + " tail-marker-42%");
            Thread.Sleep(300);
            live.Finish("");
        }
        finally
        {
            CommandProgress.End();
            Console.SetOut(originalOut);
        }

        var frames = liveWriter.ToString().Split('\r', StringSplitOptions.RemoveEmptyEntries);
        var maxWidth = frames.Length == 0 ? 0 : frames.Max(ScrollbackBuffer.WidthOf);
        var okFrames = frames.Length > 0
            && maxWidth <= expectedWidth
            && frames.All(f => !f.Contains('�') && !f.Contains('╪') && !f.Contains('║'))
            && frames.Any(f => f.Contains("tail-marker-42%", StringComparison.Ordinal));
        Console.WriteLine($"  真实刷新帧不超宽且保留尾部: {(okFrames ? "OK" : "FAIL")}（最宽 {maxWidth}/{expectedWidth} 列，{frames.Length} 帧）");

        var ok347 = okSafe && okClean && okTail && okCjk && okClamp && okFrames;
        Console.WriteLine($"  【测试 3.347】{(ok347 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.348 构建器专有开关走 extraArgs，不再逼模型改构建脚本
    // -----------------------------------------------------------------
    static void TestBuildExtraArgs348()
    {
        Console.WriteLine("【测试 3.348】run_build 支持 extraArgs 透传构建器开关");

        // A：校验——只收以 - 开头的开关，shell 特殊字符一律拒绝
        var (okArgs, okErr) = BuildPlugin.ResolveExtraArgs("--no-tree-shake-icons --dart-define=API=prod");
        var (badPos, posErr) = BuildPlugin.ResolveExtraArgs("apk --release");
        var (badChar, charErr) = BuildPlugin.ResolveExtraArgs("--dart-define=A|x");
        var okResolve = okArgs.SequenceEqual(["--no-tree-shake-icons", "--dart-define=API=prod"])
            && okErr is null
            && badPos.Count == 0 && posErr?.Contains("以 - 开头", StringComparison.Ordinal) == true
            && badChar.Count == 0 && charErr?.Contains("会被 shell 解释", StringComparison.Ordinal) == true
            && BuildPlugin.ResolveExtraArgs(null).Args.Count == 0
            && BuildPlugin.ResolveExtraArgs("   ").Args.Count == 0;
        Console.WriteLine($"  开关白名单校验: {(okResolve ? "OK" : "FAIL")}");

        // B：参数切分——引号包裹的一段算一个参数
        var split = BuildPlugin.SplitExtraArgs("--dart-define=\"A=b c\" --no-tree-shake-icons");
        var okSplit = split.SequenceEqual(["--dart-define=A=b c", "--no-tree-shake-icons"]);
        Console.WriteLine($"  引号成对切分: {(okSplit ? "OK" : "FAIL")}");

        // C：各生态的开关追加在自身参数之后（位置不顶掉配置/目标）
        var dotnetProject = new BuildPlugin.BuildProject(BuildPlugin.BuildKind.DotNet,
            ".", "App.slnx", ".NET / App.slnx");
        var okDotnet = BuildPlugin.BuildPlan(dotnetProject, "Release", null, ["--no-incremental"])
            .Arguments.SequenceEqual(["build", "App.slnx", "-c", "Release", "--nologo", "-v", "minimal", "--no-incremental"]);
        var cargoProject = new BuildPlugin.BuildProject(BuildPlugin.BuildKind.Cargo, ".", "Cargo.toml", "Rust / Cargo");
        var okCargo = BuildPlugin.BuildPlan(cargoProject, "Release", null, ["--locked"])
            .Arguments.SequenceEqual(["build", "--release", "--locked"]);
        var goProject = new BuildPlugin.BuildProject(BuildPlugin.BuildKind.Go, ".", "go.mod", "Go / go.mod");
        var okGo = BuildPlugin.BuildPlan(goProject, "Release", null, ["-trimpath"])
            .Arguments.SequenceEqual(["build", "./...", "-trimpath"]);
        var okEmpty = BuildPlugin.BuildPlan(dotnetProject, "Release").Arguments
            .SequenceEqual(["build", "App.slnx", "-c", "Release", "--nologo", "-v", "minimal"]);
        Console.WriteLine($"  .NET / Cargo / Go 追加且空参不变: {(okDotnet && okCargo && okGo && okEmpty ? "OK" : "FAIL")}");

        // D：Flutter——开关排在 build <platform> <mode> 之后，Display 也要带上（模型据此核对跑的命令）
        var flutterProject = new BuildPlugin.BuildProject(BuildPlugin.BuildKind.Flutter,
            ".", "pubspec.yaml", "Flutter / pubspec.yaml");
        var flutterPlan = BuildPlugin.BuildPlan(flutterProject, "Release", "apk", ["--no-tree-shake-icons"]);
        var okFlutter = flutterPlan.Arguments.Last() == "--no-tree-shake-icons"
            && flutterPlan.Display.Contains("--no-tree-shake-icons", StringComparison.Ordinal)
            && flutterPlan.Display.Contains("build apk --release", StringComparison.Ordinal);
        Console.WriteLine($"  Flutter 开关追加在末尾: {(okFlutter ? "OK" : "FAIL")}（{flutterPlan.Display}）");

        // E：被拦的 shell 命令——开关原样带进建议调用，不让模型以为「传不过去」
        var redirect = CommandRedirect.TryRedirect(
            "flutter build apk --release --no-tree-shake-icons") ?? "";
        var okRedirect = redirect.Contains("extraArgs=\"--no-tree-shake-icons\"", StringComparison.Ordinal)
            && redirect.Contains("platform=\"apk\"", StringComparison.Ordinal)
            && redirect.Contains("run_build(", StringComparison.Ordinal);
        Console.WriteLine($"  重定向建议带上开关: {(okRedirect ? "OK" : "FAIL")}");

        // F：纯函数层——受管开关（--release/--profile）与展示开关（-v）不重复传给 extraArgs
        var flags = CommandRedirect.FlutterBuildFlags(
            ["flutter", "build", "apk", "--release", "--no-tree-shake-icons", "--dart-define=A=1", "-v"], "apk", 3);
        var okFlags = flags.SequenceEqual(["--no-tree-shake-icons", "--dart-define=A=1"]);
        Console.WriteLine($"  受管/展示开关不重复传递: {(okFlags ? "OK" : "FAIL")}（{string.Join(" ", flags)}）");

        // G：不带开关的重定向文案与改动前一致（不给普通命令加噪音）
        var plain = CommandRedirect.TryRedirect("flutter build apk --release") ?? "";
        var okPlain = !plain.Contains("extraArgs", StringComparison.Ordinal);
        Console.WriteLine($"  无自定义开关时不加 extraArgs: {(okPlain ? "OK" : "FAIL")}");

        var ok348 = okResolve && okSplit && okDotnet && okCargo && okGo && okEmpty && okFlutter
            && okRedirect && okFlags && okPlain;
        Console.WriteLine($"  【测试 3.348】{(ok348 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.349 JDK / Android SDK 由程序探到并补进构建环境
    // -----------------------------------------------------------------
    static void TestBuildToolchainEnv349()
    {
        Console.WriteLine("【测试 3.349】JDK / Android SDK 探测与构建环境补齐（换台机器仍成立）");

        static Func<string, bool> ExistsSet(params string[] paths)
        {
            var set = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
            return p => !string.IsNullOrWhiteSpace(p) && set.Contains(p);
        }

        // ① JAVA_HOME 显式设置 → 直接采信
        var envJdk = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["JAVA_HOME"] = @"D:\jdks\temurin-21",
        };
        var existsJdk = ExistsSet(@"D:\jdks\temurin-21");
        var byEnv = ToolchainFacts.Build(envJdk, existsJdk, existsJdk, windows: true, listDirs: _ => []);
        var okEnv = byEnv.Store(ToolchainFacts.JdkLabel) == @"D:\jdks\temurin-21";

        // ② 没设 JAVA_HOME，但 PATH 上的 java 能推出 home（<home>\bin\java.exe 的上两级）
        var envPathJava = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PATH"] = @"C:\Program Files\Eclipse Adoptium\jdk-21\bin",
        };
        var existsPathJava = ExistsSet(
            @"C:\Program Files\Eclipse Adoptium\jdk-21\bin\java.exe",
            @"C:\Program Files\Eclipse Adoptium\jdk-21");
        var byPath = ToolchainFacts.Build(envPathJava, existsPathJava, existsPathJava, windows: true, listDirs: _ => []);
        var okPath = byPath.Store(ToolchainFacts.JdkLabel) == @"C:\Program Files\Eclipse Adoptium\jdk-21";

        // ③ 目录套目录（Program Files\Java 下有多个 JDK）：取第一个带 bin 的
        var envNested = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ProgramFiles"] = @"C:\Program Files",
        };
        var existsNested = ExistsSet(
            @"C:\Program Files\Java",
            @"C:\Program Files\Java\jdk-17",
            @"C:\Program Files\Java\jdk-17\bin");
        var byNested = ToolchainFacts.Build(envNested, existsNested, existsNested, windows: true,
            listDirs: p => p.Equals(@"C:\Program Files\Java", StringComparison.OrdinalIgnoreCase)
                ? [@"C:\Program Files\Java\jdk-17", @"C:\Program Files\Java\jre-8"]
                : []);
        var okNested = byNested.Store(ToolchainFacts.JdkLabel) == @"C:\Program Files\Java\jdk-17";

        // ④ Android SDK：环境变量优先，其次各平台默认布局；都不存在就不写
        var envSdk = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANDROID_SDK_ROOT"] = @"E:\android-sdk",
        };
        var sdkExists = ExistsSet(@"E:\android-sdk");
        var bySdk = ToolchainFacts.Build(envSdk, sdkExists, sdkExists, windows: true, listDirs: _ => []);
        var defaultEnv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["LOCALAPPDATA"] = @"C:\Users\t\AppData\Local",
        };
        var defaultExists = ExistsSet(@"C:\Users\t\AppData\Local\Android\Sdk");
        var byDefault = ToolchainFacts.Build(defaultEnv, defaultExists, defaultExists, windows: true, listDirs: _ => []);
        var noneExists = ToolchainFacts.Build(new Dictionary<string, string>(), _ => false, _ => false,
            windows: true, listDirs: _ => []);
        var okSdk = bySdk.Store(ToolchainFacts.AndroidSdkLabel) == @"E:\android-sdk"
            && byDefault.Store(ToolchainFacts.AndroidSdkLabel) == @"C:\Users\t\AppData\Local\Android\Sdk"
            && noneExists.Store(ToolchainFacts.AndroidSdkLabel) is null
            && noneExists.Store(ToolchainFacts.JdkLabel) is null;
        Console.WriteLine($"  JAVA_HOME / PATH / 目录套目录 / SDK 默认布局: {(okEnv && okPath && okNested && okSdk ? "OK" : "FAIL")}");

        // ⑤ 构建子进程环境补齐：空的补上、用户设了的原样保留
        var facts = ToolchainFacts.Build(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["JAVA_HOME"] = @"D:\jdks\temurin-21",
                ["ANDROID_HOME"] = @"E:\android-sdk",
            },
            ExistsSet(@"D:\jdks\temurin-21", @"E:\android-sdk", @"E:\android-sdk"),
            ExistsSet(@"D:\jdks\temurin-21", @"E:\android-sdk"), windows: true, listDirs: _ => []);

        var emptyPsi = new System.Diagnostics.ProcessStartInfo("dotnet");
        emptyPsi.Environment.Clear();
        var filled = ToolchainFacts.FillBuildEnvironment(emptyPsi, facts);

        var presetPsi = new System.Diagnostics.ProcessStartInfo("dotnet");
        presetPsi.Environment.Clear();
        presetPsi.Environment["JAVA_HOME"] = @"C:\my-jdk";
        presetPsi.Environment["ANDROID_HOME"] = @"C:\my-sdk";
        var preset = ToolchainFacts.FillBuildEnvironment(presetPsi, facts);

        var nullPsi = new System.Diagnostics.ProcessStartInfo("dotnet");
        nullPsi.Environment.Clear();
        var nullFilled = ToolchainFacts.FillBuildEnvironment(nullPsi, null);

        var okFill = emptyPsi.Environment["JAVA_HOME"] == @"D:\jdks\temurin-21"
            && emptyPsi.Environment["ANDROID_HOME"] == @"E:\android-sdk"
            && emptyPsi.Environment["ANDROID_SDK_ROOT"] == @"E:\android-sdk"
            && filled.Count == 2
            && presetPsi.Environment["JAVA_HOME"] == @"C:\my-jdk"
            && presetPsi.Environment["ANDROID_HOME"] == @"C:\my-sdk"
            && preset.Count == 0
            && nullFilled.Count == 0 && !nullPsi.Environment.ContainsKey("JAVA_HOME");
        Console.WriteLine($"  子进程环境补齐且不覆盖用户值: {(okFill ? "OK" : "FAIL")}");

        // ⑥ 自述命令表要点名 JAVA_HOME（探不到的机器也能自己问）
        var cheat = ToolchainFacts.Format(
            new ToolchainFacts.Facts([], [], []));
        var okCheat = cheat.Contains("JAVA_HOME", StringComparison.Ordinal)
            && cheat.Contains("java.home", StringComparison.Ordinal)
            && cheat.Contains("sdk.dir", StringComparison.Ordinal);
        Console.WriteLine($"  自述命令表覆盖 JDK/SDK: {(okCheat ? "OK" : "FAIL")}");

        var ok349 = okEnv && okPath && okNested && okSdk && okFill && okCheat;
        Console.WriteLine($"  【测试 3.349】{(ok349 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.350 Flutter / Gradle 失败靠锚点取原因，别被定位清单挤掉
    // -----------------------------------------------------------------
    static void TestAnchoredErrorSection350()
    {
        Console.WriteLine("【测试 3.350】失败锚点（Target … failed / BUILD FAILED）连同邻近原因一起取出");

        // 会话 20261203-105945 的真实片段：28 行 `- file:///…` 定位清单在前，
        // 唯一那句原因 `Target aot_android_asset_bundle failed: Exception: Avoid non-constant…`
        // 在后，再接 Gradle 的样板。旧兜底按「含 error」取不到 → 回退尾部 40 行，预算全被清单吃掉。
        var flutter = new StringBuilder();
        flutter.Append("Running Gradle task 'assembleRelease'...\n");
        for (var i = 0; i < 28; i++)
            flutter.Append($"  - file:///E:/proj/lib/pages/f{i}.dart:{100 + i}:25\n");
        flutter.Append("Target aot_android_asset_bundle failed: Exception: Avoid non-constant invocations of IconData or try to build again with --no-tree-shake-icons.\n");
        flutter.Append("FAILURE: Build failed with an exception.\n");
        flutter.Append("* What went wrong:\n");
        flutter.Append("Execution failed for task ':app:compileFlutterBuildRelease'.\n");
        flutter.Append("> Process 'command 'E:\\Flutter\\bin\\flutter.bat'' finished with non-zero exit value 1\n");
        flutter.Append("* Try:\n");
        flutter.Append("> Run with --stacktrace option to get the stack trace.\n");
        flutter.Append("* Get more help at https://help.gradle.org\n");
        flutter.Append("BUILD FAILED in 5m 25s\n");

        var text350 = flutter.ToString();
        var render350 = BuildPlugin.RenderDiagnostics(text350, preferErrors: true);
        var okAnchor350 = render350.Contains("--- 错误段 ---", StringComparison.Ordinal)
            && render350.Contains("Avoid non-constant invocations of IconData", StringComparison.Ordinal)
            && render350.Contains("finished with non-zero exit value 1", StringComparison.Ordinal)
            && render350.Contains("另有 22 行同类清单未列出", StringComparison.Ordinal)
            && !render350.Contains("--stacktrace", StringComparison.Ordinal)
            && render350.Contains("file:///E:/proj/lib/pages/f27.dart", StringComparison.Ordinal);
        Console.WriteLine($"  Flutter 锚点 + 原因 + 清单摘要: {(okAnchor350 ? "OK" : "FAIL")}");

        // 只有 `BUILD FAILED`（无异常消息）时也要能取出，且不把 `* Try:` 带进来
        var gradleOnly = "> Task :app:lint\nBUILD FAILED in 3s\n3 actionable tasks: 3 executed";
        var renderGradle350 = BuildPlugin.RenderDiagnostics(gradleOnly, preferErrors: true);
        var okGradle350 = renderGradle350.Contains("--- 错误段 ---", StringComparison.Ordinal)
            && renderGradle350.Contains("BUILD FAILED in 3s", StringComparison.Ordinal)
            && !renderGradle350.Contains("actionable tasks", StringComparison.Ordinal)
            && !renderGradle350.Contains("> Task :app:lint", StringComparison.Ordinal);
        Console.WriteLine($"  纯 BUILD FAILED 也可取出: {(okGradle350 ? "OK" : "FAIL")}");

        // 显式分段仍最优先（回归 3.335 ⑤）；不含锚点的普通输出仍走尾部（回归 3.335 ④）
        var explicit350 = "--- 错误输出 ---\nModuleNotFoundError: No module named 'pptx'\n"
            + "Target foo failed: later\n--- 标准输出 ---\nprogress";
        var okExplicit350 = BuildPlugin.ExtractErrorSection(explicit350)
            == "ModuleNotFoundError: No module named 'pptx'\nTarget foo failed: later";
        var blind350 = "some tool said things\nstack overflow\nlast line";
        var renderBlind350 = BuildPlugin.RenderDiagnostics(blind350, preferErrors: true);
        var okBlind350 = renderBlind350.Contains("--- 输出尾部 ---", StringComparison.Ordinal)
            && !renderBlind350.Contains("--- 错误段 ---", StringComparison.Ordinal);
        Console.WriteLine($"  显式分段/无锚点兜底不变: {(okExplicit350 && okBlind350 ? "OK" : "FAIL")}");

        // 锚点前置清单不足 6 行时不写省略提示
        var small350 = "  - file:///a.dart:1:1\n  - file:///b.dart:2:2\n"
            + "Target x failed: boom\n";
        var section350 = BuildPlugin.ExtractErrorSection(small350);
        var okSmall350 = section350.Contains("- file:///a.dart:1:1", StringComparison.Ordinal)
            && section350.Contains("Target x failed: boom", StringComparison.Ordinal)
            && !section350.Contains("未列出", StringComparison.Ordinal);
        Console.WriteLine($"  少量清单不写省略提示: {(okSmall350 ? "OK" : "FAIL")}");

        var ok350 = okAnchor350 && okGradle350 && okExplicit350 && okBlind350 && okSmall350;
        Console.WriteLine($"  【测试 3.350】{(ok350 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.351 按名字批量杀进程要拦：它波及整台机器，不止当前项目
    // -----------------------------------------------------------------
    static void TestMassKillGuard351()
    {
        Console.WriteLine("【测试 3.351】命令护栏拦「按名字批量杀进程」，按 PID 杀照常放行");

        static bool HasRule(string cmd, string rule)
            => CommandGuard.Analyze(cmd).Any(r => r.Rule == rule);
        static CommandRiskLevel LevelOf(string cmd) => CommandGuard.Highest(CommandGuard.Analyze(cmd));

        // ① 会话 20261203-105945 的原句：user 编辑器里的 Dart Analysis Server / 别的项目的
        //    Gradle daemon 会被一起杀掉。跨平台几种写法都要命中。
        var okTaskkill = HasRule("taskkill /F /IM dart.exe", "kill.by.image")
            && HasRule("taskkill /F /IM java.exe & wmic OS get FreePhysicalMemory", "kill.by.image")
            && HasRule("TASKKILL /f /im:node.exe", "kill.by.image")
            && LevelOf("taskkill /F /IM java.exe") == CommandRiskLevel.High
            && HasRule("cmd /c taskkill /F /IM dart.exe", "kill.by.image");
        Console.WriteLine($"  taskkill /IM 命中且为高危: {(okTaskkill ? "OK" : "FAIL")}");

        // ② PowerShell / Unix 的同类写法
        var okOthers = HasRule("Stop-Process -Name dart -Force", "kill.by.name")
            && HasRule("stop-process -name java", "kill.by.name")
            && HasRule("Get-Process dart | Stop-Process", "kill.by.name")
            && HasRule("killall java", "kill.by.pattern")
            && HasRule("pkill -f flutter_tools", "kill.by.pattern");
        Console.WriteLine($"  Stop-Process / killall / pkill 命中: {(okOthers ? "OK" : "FAIL")}");

        // ③ 按 PID 是安全做法：wait_command / stop_command 就是自己启动的进程
        var okPid = !HasRule("taskkill /PID 1234 /T /F", "kill.by.image")
            && !HasRule("Stop-Process -Id 1234 -Force", "kill.by.name")
            && !HasRule("stop-process -id 4242", "kill.by.name")
            && !HasRule("kill 1234", "kill.by.name")
            && LevelOf("Stop-Process -Id 1234 -Force") == CommandRiskLevel.None;
        Console.WriteLine($"  按 PID 结束不拦: {(okPid ? "OK" : "FAIL")}");

        // ④ 不误伤：这些命令名字含 kill 但不是批量杀
        var okNoFalsePositive = !HasRule("tasklist /FI \"IMAGENAME eq dart.exe\"", "kill.by.image")
            && !HasRule("Get-Process dart", "kill.by.name")
            && CommandGuard.Analyze("tasklist") .Count == 0
            && CommandGuard.Analyze("dotnet build") .Count == 0;
        Console.WriteLine($"  查进程不误报: {(okNoFalsePositive ? "OK" : "FAIL")}");

        // ⑤ 拒绝文案要给出 PID 出路（不是只说「不许」）
        var refused = CommandGuard.FormatRefused("taskkill /F /IM dart.exe",
            CommandGuard.Analyze("taskkill /F /IM dart.exe"), CommandGuard.DescribeMode(CommandGuardMode.Ask));
        var okRefused = refused.Contains("已拦截", StringComparison.Ordinal)
            && refused.Contains("stop_command", StringComparison.Ordinal)
            && refused.Contains("PID", StringComparison.Ordinal)
            && refused.Contains("不要换一种写法绕过", StringComparison.Ordinal);
        Console.WriteLine($"  拒绝文案指向 PID 出路: {(okRefused ? "OK" : "FAIL")}");

        var ok351 = okTaskkill && okOthers && okPid && okNoFalsePositive && okRefused;
        Console.WriteLine($"  【测试 3.351】{(ok351 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.352 静态检查退出码 1 但只有 info/warning：不算失败
    // -----------------------------------------------------------------
    static void TestLintAdvisoryOnly352()
    {
        Console.WriteLine("【测试 3.352】flutter analyze 退出码 1 但 0 个 error → 按「跑完了」而不是「发现问题」");

        // 会话 20261203-105945 的真实形态：flutter analyze 对 info 也返回 1。
        var analyze352 =
            "Analyzing eraapp...\n"
            + "   info • Use 'const' with the constructor to improve performance • lib/pages/a.dart:12:7 • prefer_const_constructors\n"
            + "   info • Unused import: 'dart:io' • lib/pages/b.dart:3:8 • unused_import\n"
            + "   warning • The value of the local variable 'x' isn't used • lib/pages/c.dart:9:9 • unused_local_variable\n"
            + "3 issues found.\n";

        var okAdvisory352 = BuildPlugin.IsAdvisoryOnly(1, analyze352)
            && !BuildPlugin.IsAdvisoryOnly(0, analyze352);
        Console.WriteLine($"  仅 info/warning 判为提示: {(okAdvisory352 ? "OK" : "FAIL")}");

        // 有 error 一律按失败；有失败锚点也按失败；被中断不算
        var withError352 = analyze352
            + "  error • Undefined name 'foo' • lib/pages/d.dart:5:3 • undefined_identifier\n";
        var anchor352 = "   info • x • lib/a.dart:1:1 • prefer_const_constructors\n"
            + "Target aot_android_asset_bundle failed: Exception: boom\n";
        var okStrict352 = !BuildPlugin.IsAdvisoryOnly(1, withError352)
            && !BuildPlugin.IsAdvisoryOnly(1, anchor352)
            && !BuildPlugin.IsAdvisoryOnly(1, analyze352, cancelled: true)
            && !BuildPlugin.IsAdvisoryOnly(2, "ls: cannot access 'x'\n");
        Console.WriteLine($"  有 error / 锚点 / 中断 / 无诊断仍按失败: {(okStrict352 ? "OK" : "FAIL")}");

        // 单条诊断也成立（不能要求「至少两条」才叫提示）
        var one332 = "  info • Prefer const • lib/a.dart:1:1 • prefer_const_constructors\n";
        var okOne352 = BuildPlugin.IsAdvisoryOnly(1, one332);
        Console.WriteLine($"  单条 info 也判提示: {(okOne352 ? "OK" : "FAIL")}");

        // ToolFailure 口径：这族的首行是成功行，验证状态要刷新
        var line352 = "静态检查跑完了：0 个 error，3 条 info / warning 提示（不影响构建）（退出码 1，用时 2.0s）";
        var okJudge352 = ToolFailure.Judge("run_lint", line352) == ToolFailure.ToolOutcome.Success
            && !ToolFailure.IsFailure("run_lint", line352)
            && ToolFailure.Judge("run_lint", "静态检查发现问题（退出码 1，用时 1.0s）  \n错误 3 个、警告 0 个")
                == ToolFailure.ToolOutcome.Failure;
        Console.WriteLine($"  成功行刷新验证状态、真失败仍判失败: {(okJudge352 ? "OK" : "FAIL")}");

        // 非 Flutter 工具（eslint 配 --max-warnings 0 之类）没有锚点也没有 error 行，
        // 不能因为「没诊断」被误判成提示——IsAdvisoryOnly 要求至少一条诊断。
        var okNoDiag352 = !BuildPlugin.IsAdvisoryOnly(1, "some unrelated output\n");
        Console.WriteLine($"  无诊断不误判为提示: {(okNoDiag352 ? "OK" : "FAIL")}");

        var ok352 = okAdvisory352 && okStrict352 && okOne352 && okJudge352 && okNoDiag352;
        Console.WriteLine($"  【测试 3.352】{(ok352 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.353 落盘轮保留「前置读」：只给写工具等于把先读后写变成死路
    // -----------------------------------------------------------------
    static void TestWriteRoundKeepsReads353()
    {
        Console.WriteLine("【测试 3.353】落盘轮/只写轮保留 read_file 等前置读工具（先读后写闸门）");

        static ToolFunction Fn(string name)
            => ToolFunction.Create(name, "test", (_, _) => ValueTask.FromResult<object?>("ok"));

        var all = new[]
        {
            "write_file", "edit_file", "read_file", "notebook_read", "strings",
            "grep", "glob", "file_outline", "run_build", "run_tests", "list_files",
        }.Select(Fn).ToList();

        var flush = ToolTightening.Filter(all, new ToolPolicy(), writeOnly: true)
            .Select(f => f.Name).OrderBy(n => n).ToList();

        var okKeeps = flush.SequenceEqual(
            ["edit_file", "notebook_read", "read_file", "run_build", "run_tests", "strings", "write_file"]);
        Console.WriteLine($"  写类 + 构建类 + 前置读，侦察类照旧剔除: {(okKeeps ? "OK" : "FAIL")}（{string.Join(" ", flush)}）");

        // 只读模式下列不出任何写类：这时不能再留读工具拼出一张「只能读不能写」的表
        var readOnly = new ToolPolicy();
        readOnly.EnterTurnReadOnly();
        var underReadOnly = ToolTightening.Filter(all, readOnly, writeOnly: true);
        var okEmpty = underReadOnly.Count == 0;
        Console.WriteLine($"  写类被策略拦掉时不残留空转的读表: {(okEmpty ? "OK" : "FAIL")}");

        // 允许清单里只有写类（没有 read_file）时，不凭空发明工具——收紧只做减法
        var onlyWrites = new ToolPolicy(allowedTools: ["write_file", "edit_file"]);
        var whitelisted = ToolTightening.Filter(all, onlyWrites, writeOnly: true)
            .Select(f => f.Name).OrderBy(n => n).ToList();
        var okSubset = whitelisted.SequenceEqual(["edit_file", "write_file"]);
        Console.WriteLine($"  收紧只做减法、不越过允许清单: {(okSubset ? "OK" : "FAIL")}");

        // 非写轮不受影响：read_file 本来就在，grep/glob 也不该被这个规则动
        var normal = ToolTightening.Filter(all, new ToolPolicy()).Select(f => f.Name).ToList();
        var okNormalUnchanged = normal.Count == all.Count;
        Console.WriteLine($"  不收紧时工具表逐项不变: {(okNormalUnchanged ? "OK" : "FAIL")}");

        // 落盘轮文案要点明前置读也开放
        var okMessage = StepBudget.FlushMessage(1, 2).Contains("read_file", StringComparison.Ordinal)
            && StepBudget.FlushMessage(1, 2).Contains("先读后写", StringComparison.Ordinal);
        Console.WriteLine($"  落盘轮提示写明前置读: {(okMessage ? "OK" : "FAIL")}");

        // IsWriteSupportTool 只认会登记读取的三个工具，grep/glob/file_outline 不算
        var okSupport = StepBudget.IsWriteSupportTool("read_file")
            && StepBudget.IsWriteSupportTool("FileSystemPlugin.notebook_read")
            && StepBudget.IsWriteSupportTool("strings")
            && !StepBudget.IsWriteSupportTool("grep")
            && !StepBudget.IsWriteSupportTool("file_outline")
            && !StepBudget.IsWriteSupportTool("write_file");
        Console.WriteLine($"  前置读工具名单精确: {(okSupport ? "OK" : "FAIL")}");

        var ok353 = okKeeps && okEmpty && okSubset && okNormalUnchanged && okMessage && okSupport;
        Console.WriteLine($"  【测试 3.353】{(ok353 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.354 包启动器不在 PATH ≠ 没装：pip/pytest 用「py -3 -m」，tsc/eslint 用 npx
    //
    // 来历：会话 20261204-151645 第 2 步 `py -3 -V && pip -V` → 「'pip' 不是内部或外部命令」，
    // 旧兜底建议「改用 read_file / grep / list_files」，与 pip 毫无关系；模型两步后才自己
    // 想到 `py -3 -m pip`。这里锁住三条：① 按解释器/包管理器给路线；② 通用兜底不再把
    // 文件工具当答案；③ python/adb/sed/PowerShell 的既有分支不被新名单抢走。
    // -----------------------------------------------------------------
    static void TestPackageLauncherAdvice354()
    {
        Console.WriteLine("【测试 3.354】包启动器缺失 → 解释器 -m / npx（不再建议 read_file）");

        // ① python -m 路线（含模块名换算：命令名与模块名相同的直接替换，pip3/py.test 走特例）
        var pip354 = FailureHint.For("退出码: 1\n错误输出:\n'pip' 不是内部或外部命令，也不是可运行的程序") ?? "";
        var pytest354 = FailureHint.AdviceForMissing("pytest");
        var rufl354 = FailureHint.AdviceForMissing("ruff");
        var pip3a354 = FailureHint.AdviceForMissing("pip3");
        var okPython354 = pip354.Contains("py -3 -m pip", StringComparison.Ordinal)
            && !pip354.Contains("read_file", StringComparison.Ordinal)
            && pytest354.Contains("py -3 -m pytest", StringComparison.Ordinal)
            && rufl354.Contains("py -3 -m ruff", StringComparison.Ordinal)
            && pip3a354.Contains("py -3 -m pip", StringComparison.Ordinal);
        Console.WriteLine($"  Python 入口按 py -3 -m: {(okPython354 ? "OK" : "FAIL")}");

        // ② Node 入口按 npx（含 create-* 脚手架）
        var tsc354 = FailureHint.For("'tsc' is not recognized as an internal or external command,\r\noperable program or batch file.") ?? "";
        var eslint354 = FailureHint.AdviceForMissing("eslint");
        var create354 = FailureHint.AdviceForMissing("create-vite");
        var okNode354 = tsc354.Contains("npx tsc", StringComparison.Ordinal)
            && !tsc354.Contains("read_file", StringComparison.Ordinal)
            && eslint354.Contains("npx eslint", StringComparison.Ordinal)
            && create354.Contains("npx create-vite", StringComparison.Ordinal);
        Console.WriteLine($"  Node 入口按 npx: {(okNode354 ? "OK" : "FAIL")}");

        // ③ 既有分支不被抢：python→py -3、adb→platform-tools、sed→Unix、Select-Object→.ps1
        var py354 = FailureHint.AdviceForMissing("python");
        var adb354 = FailureHint.AdviceForMissing("adb");
        var sed354 = FailureHint.AdviceForMissing("sed");
        var ps354 = FailureHint.AdviceForMissing("Select-Object");
        var okKeep354 = py354.Contains("py -3", StringComparison.Ordinal)
            && !py354.Contains("py -3 -m", StringComparison.Ordinal)
            && adb354.Contains("platform-tools", StringComparison.Ordinal)
            && sed354.Contains("Unix", StringComparison.Ordinal)
            && ps354.Contains(".ps1", StringComparison.Ordinal);
        Console.WriteLine($"  python/adb/sed/cmdlet 既有分支不变: {(okKeep354 ? "OK" : "FAIL")}");

        // ④ 通用兜底与规则表兜底都不再把「文件工具」当答案（缺的是命令，不是文件）
        var unknown354 = FailureHint.AdviceForMissing("foobar");
        var table354 = FailureHint.For("退出码: 1\n错误输出:\n'foobar' 不是内部或外部命令") ?? "";
        var okUnknown354 = unknown354.Contains("where foobar", StringComparison.Ordinal)
            && !unknown354.Contains("read_file", StringComparison.Ordinal)
            && !unknown354.Contains("list_files", StringComparison.Ordinal)
            && table354.Contains("where", StringComparison.Ordinal)
            && !table354.Contains("read_file", StringComparison.Ordinal);
        Console.WriteLine($"  通用兜底不误导到文件工具: {(okUnknown354 ? "OK" : "FAIL")}");

        var ok354 = okPython354 && okNode354 && okKeep354 && okUnknown354;
        Console.WriteLine($"  【测试 3.354】{(ok354 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.355 view_image：判定全在程序侧（扩展名 + 文件头 + 大小 + 张数 + 访问边界）
    //
    // 来历：会话 20261204-151645 用户只说「01 文件夹里是压力表说明书」，模型没有任何能
    // 「打开图片」的工具，于是 77 步里写了 29 个临时 OCR / ASCII 网格脚本。这里的重点不是
    // 「能读图」，而是**不合格的输入一律给可执行替代**、合格的图片只在对的一批里暂存。
    // -----------------------------------------------------------------
    static void TestViewImageValidation355()
    {
        Console.WriteLine("【测试 3.355】view_image 判定：格式 / 文件头 / 大小 / 张数 / 边界");

        var dir355 = Path.Combine(Path.GetTempPath(), "skagent-e2e-355");
        var outDir355 = Path.Combine(Path.GetTempPath(), "skagent-e2e-355-out");
        try
        {
            Directory.CreateDirectory(dir355);

            // 一张最小合法 PNG（8 字节签名 + IHDR/IDAT/IEND 用不到真像素：判定只看文件头）
            static byte[] Png() =>
            [
                0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
                0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
                0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
                0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89,
            ];

            File.WriteAllBytes(Path.Combine(dir355, "ok.png"), Png());
            File.WriteAllBytes(Path.Combine(dir355, "fake.png"), [0x00, 0x01, 0x02, 0x03]);  // 扩展名对、内容不对
            File.WriteAllText(Path.Combine(dir355, "doc.pdf"), "%PDF-1.7", new UTF8Encoding(false));
            File.WriteAllBytes(Path.Combine(dir355, "empty.png"), []);
            File.WriteAllBytes(Path.Combine(dir355, "ok2.png"), Png());
            File.WriteAllBytes(Path.Combine(dir355, "ok3.png"), Png());
            File.WriteAllBytes(Path.Combine(dir355, "ok4.png"), Png());
            File.WriteAllBytes(Path.Combine(dir355, "ok5.png"), Png());
            // 超过 8MB 上限：只靠长度判定，不必真的塞满内容
            File.WriteAllBytes(Path.Combine(dir355, "huge.png"), Png().Concat(new byte[(int)ImagePlugin.MaxBytes]).ToArray());

            var fs355 = new FileSystemPlugin(dir355, approveChanges: false, pathAccess: PathAccessMode.Deny);
            var img355 = new ImagePlugin(fs355);
            ImagePlugin.DiscardPending();

            // ① 合格图片：回执说明「已附上」并暂存 1 张；回执明确禁止 OCR 脚本
            var ok355 = img355.ViewImage("ok.png");
            var okAccepted355 = ok355.Contains("已附上 1 张图片", StringComparison.Ordinal)
                && ok355.Contains("不要写 OCR", StringComparison.Ordinal)
                && ImagePlugin.HasPending;
            var taken355 = ImagePlugin.TakePending();
            var okPending355 = taken355.Count == 1
                && taken355[0].FileName == "ok.png"
                && taken355[0].MimeType == "image/png"
                && taken355[0].Data.AsSpan().SequenceEqual(Png())
                && !ImagePlugin.HasPending;   // 取走即清空，不重复投递
            Console.WriteLine($"  合格图片暂存并取走: {(okAccepted355 && okPending355 ? "OK" : "FAIL")}");

            // ② 扩展名对、内容不对：不暂存；文件头判据与用户贴图同一个函数
            var fake355 = img355.ViewImage("fake.png");
            var okFake355 = fake355.Contains("内容与扩展名不符", StringComparison.Ordinal)
                && !ImagePlugin.HasPending
                && ImageInput.MatchesSignature([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], ".png");
            Console.WriteLine($"  伪 PNG 被文件头挡下: {(okFake355 ? "OK" : "FAIL")}");

            // ③ PDF / 空文件 / 超大：给的是可执行替代（PyMuPDF 渲染 / 重新导出 / Pillow 缩图），不是「打不开」
            var pdf355 = img355.ViewImage("doc.pdf");
            var empty355 = img355.ViewImage("empty.png");
            var huge355 = img355.ViewImage("huge.png");
            var okAdvice355 = pdf355.Contains("PyMuPDF", StringComparison.Ordinal)
                && empty355.Contains("空文件", StringComparison.Ordinal)
                && huge355.Contains("Pillow", StringComparison.Ordinal)
                && huge355.Contains("缩到长边 ≤2000", StringComparison.Ordinal)
                && !ImagePlugin.HasPending;
            Console.WriteLine($"  PDF / 空 / 超大给替代路线: {(okAdvice355 ? "OK" : "FAIL")}");

            // ④ 张数上限：一次最多 4 张，第 5 张不附带但要说清「分两次调用」
            var many355 = img355.ViewImage("ok.png", "ok2.png, ok3.png\nok4.png, ok5.png");
            var okMany355 = many355.Contains("超过单次 4 张上限", StringComparison.Ordinal)
                && many355.Contains("已附上 4 张图片", StringComparison.Ordinal)
                && ImagePlugin.TakePending().Count == 4;
            Console.WriteLine($"  第 5 张被挡但已附 4 张: {(okMany355 ? "OK" : "FAIL")}");

            // ⑤ 目录 / 不存在 / 越界：都要能直接照着做（列文件 / glob / 授权）
            var dirAdvice355 = img355.ViewImage(".");
            var missing355 = img355.ViewImage("nope.png");
            var outside355 = img355.ViewImage(Path.Combine(outDir355, "x.png"));
            var okPath355 = dirAdvice355.Contains("是目录", StringComparison.Ordinal)
                && dirAdvice355.Contains("list_files", StringComparison.Ordinal)
                && missing355.Contains("文件不存在", StringComparison.Ordinal)
                && missing355.Contains("glob", StringComparison.Ordinal)
                && outside355.Contains("禁止访问可访问目录之外的路径", StringComparison.Ordinal)
                && !ImagePlugin.HasPending;
            Console.WriteLine($"  目录 / 不存在 / 越界各有出口: {(okPath355 ? "OK" : "FAIL")}");

            // ⑥ 子代理里不发放：图片只送达主对话，回执要让主代理接手（不是假装附上了）
            var delegated355 = "";
            using (FileSystemPlugin.EnterDelegation())
                delegated355 = img355.ViewImage("ok.png");
            var okDelegated355 = delegated355.Contains("子代理看不到图片本体", StringComparison.Ordinal)
                && delegated355.Contains("ok.png", StringComparison.Ordinal)
                && !ImagePlugin.HasPending;
            Console.WriteLine($"  子代理如实回绝并交回路径: {(okDelegated355 ? "OK" : "FAIL")}");

            var ok = okAccepted355 && okPending355 && okFake355 && okAdvice355
                && okMany355 && okPath355 && okDelegated355;
            Console.WriteLine($"  【测试 3.355】{(ok ? "全部 OK" : "存在失败项")}\n");
        }
        finally
        {
            ImagePlugin.DiscardPending();
            try { Directory.Delete(dir355, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
    }

    // -----------------------------------------------------------------
    // 3.356 图片送达：tool 结果通道只能放文本，图片由宿主追加成一条**注入的多模态消息**
    //
    // 离线验证两件事：① 消息结构正确（文本 + ImageContent，且标成注入，压缩时不当用户指令）；
    // ② 线上写法确实是 user 消息里的 image_url 片段（WriteToolResults 永远只有字符串）。
    // -----------------------------------------------------------------
    static void TestViewImageDelivery356()
    {
        Console.WriteLine("【测试 3.356】view_image 图片按「注入的多模态 user 消息」送达");

        ImagePlugin.DiscardPending();
        var png356 = new byte[]
        {
            0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
            0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        };
        var images356 = new List<ImageAttachment>
        {
            new("C:/p/a.png", "a.png", "image/png", png356.Length, png356),
            new("C:/p/b.jpg", "b.jpg", "image/jpeg", 3, [0xFF, 0xD8, 0xFF]),
        };
        var message356 = AgentService.BuildImageDeliveryMessage(images356);

        // ① 结构：一条 user 消息，文本 1 段 + 图片 2 段；标了注入（压缩摘要不把它当「最新用户指令」）
        var texts356 = message356.Items.OfType<TextContent>().ToList();
        var imgs356 = message356.Items.OfType<ImageContent>().ToList();
        var okShape356 = message356.Role == AuthorRole.User
            && message356.IsInjected
            && AgentService.IsInjectedPrompt(message356)
            && texts356.Count == 1 && texts356[0].Text!.Contains("已通过 view_image 载入 2 张", StringComparison.Ordinal)
            && texts356[0].Text!.Contains("a.png", StringComparison.Ordinal)
            && texts356[0].Text!.Contains("不要写 OCR", StringComparison.Ordinal)
            && imgs356.Count == 2
            && imgs356[0].MimeType == "image/png"
            && imgs356[1].MimeType == "image/jpeg";
        Console.WriteLine($"  文本 + 2 张 ImageContent 且标注入: {(okShape356 ? "OK" : "FAIL")}");

        // ② 线上写法：user 消息带 image_url（data URI），而不是把 base64 混进正文
        var history356 = new List<ChatMessageContent> { message356 };
        var body356 = Encoding.UTF8.GetString(OpenAiWire.WriteRequest(
            "m", history356, new ChatRequestOptions(), stream: false));
        var okWire356 = body356.Contains("\"type\":\"image_url\"", StringComparison.Ordinal)
            && body356.Contains("data:image/png;base64,", StringComparison.Ordinal)
            && body356.Contains("data:image/jpeg;base64,", StringComparison.Ordinal)
            && !body356.Contains("\"role\":\"tool\"", StringComparison.Ordinal);
        Console.WriteLine($"  线上为 image_url 片段: {(okWire356 ? "OK" : "FAIL")}");

        // ③ 压缩摘要：图片只留一行占位（不把 base64 塞进摘要输入，也别让「看过图」凭空消失）
        var rendered356 = AgentService.RenderMessage(message356);
        var okRender356 = rendered356.StartsWith("[系统备注]", StringComparison.Ordinal)
            && rendered356.Contains("[图片]: 2 张", StringComparison.Ordinal)
            && !rendered356.Contains("base64", StringComparison.Ordinal);
        Console.WriteLine($"  摘要输入只留占位: {(okRender356 ? "OK" : "FAIL")}");

        // ④ 环境估算：图片按固定 token 计（与用户贴图同一口径），不是按字节
        var imageUnits356 = ContextEstimator.Message(message356);
        var okEstimate356 = imageUnits356 > 2 * ContextEstimator.ImageTokenEstimate;
        Console.WriteLine($"  上下文估算含图片开销: {(okEstimate356 ? "OK" : "FAIL")}（{imageUnits356}）");

        var ok356 = okShape356 && okWire356 && okRender356 && okEstimate356;
        Console.WriteLine($"  【测试 3.356】{(ok356 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.357 长轮次无计划（按步数）：会话 20261204-151645 的 77 步 / 83 次调用里
    //   43 次 run_command + 25 次 write_file 全落在 .agent-tmp 的临时脚本上——
    //   写脚本清零侦察计数、又不算项目写入，已有的三条闸门一次都没响，全场 0 次 show_intent。
    //   这条只看整轮累计步数，与用什么工具无关。
    // -----------------------------------------------------------------
    static void TestLongTurnIntent357()
    {
        Console.WriteLine("【测试 3.357】长轮次无计划（按整轮步数触发；已出计划 / 已提醒不再打扰）");

        // ① 阈值与触发：未出计划、未提醒过，到阈值才说话（19 步不说、20 步说）；
        //    一次批次跨 6 步（20/21…26）时看**当前**步数，不会因为跨批就漏掉
        var below357 = IntentNudge.LongTurnThreshold - 1;
        var okCross357 = IntentNudge.LongTurnHintFor(false, false, below357) is null
            && IntentNudge.LongTurnHintFor(false, false, IntentNudge.LongTurnThreshold) is { } crossed357
            && crossed357.Contains($"已经跑了 {IntentNudge.LongTurnThreshold} 步", StringComparison.Ordinal)
            && crossed357.Contains("show_intent", StringComparison.Ordinal)
            && crossed357.Contains("已完成的步骤", StringComparison.Ordinal)
            && crossed357.Contains("回头检查", StringComparison.Ordinal)
            // 超过阈值后由调用方的闩锁收口（纯函数本身不按窗口防重放，见 LongTurnHintFor 注释）
            && IntentNudge.LongTurnHintFor(false, true, IntentNudge.LongTurnThreshold + 6) is null;
        Console.WriteLine($"  到步数阈值才触发: {(okCross357 ? "OK" : "FAIL")}");

        // ② 已出计划 / 已提醒过 / 纯只读轮的兜底：前两者由函数本身让开
        var okSilent357 = IntentNudge.LongTurnHintFor(true, false, 99) is null
            && IntentNudge.LongTurnHintFor(false, true, 99) is null;
        Console.WriteLine($"  已出计划 / 已提醒不重复: {(okSilent357 ? "OK" : "FAIL")}");

        // ③ 首句不与已有几条撞车，且能被 InjectedPromptMarkers 认出（续聊压缩不把它当用户指令）
        var text357 = IntentNudge.LongTurnFormat(IntentNudge.LongTurnThreshold);
        var okDistinct357 = !text357.Contains("你还没有用 show_intent 展示计划", StringComparison.Ordinal)
            && !text357.Contains("本轮你已经用 show_intent 展示过计划", StringComparison.Ordinal)
            && AgentService.IsInjectedPrompt(text357)
            && !AgentService.IsInjectedPrompt("帮我整理一下 01 文件夹里的说明书");
        Console.WriteLine($"  文案独立且注入标记可识别: {(okDistinct357 ? "OK" : "FAIL")}");

        // ④ 闸门已登记且可关闭；终端一行带步数（回看时能分辨是哪道闸门先触发）
        var okGate357 = NudgeGate.All.Any(n => n.Id == "intent_long")
            && NudgeGate.Allow("intent_long")
            && NudgeGate.Allow("intent-long")
            && IntentNudge.LongTurnConsoleLine(25).Contains("25 步", StringComparison.Ordinal)
            && IntentNudge.LongTurnConsoleLine(25).Contains("show_intent", StringComparison.Ordinal);
        Console.WriteLine($"  intent_long 已登记且可识别: {(okGate357 ? "OK" : "FAIL")}");

        // ⑤ 阈值与既有几条拉开：比「改第二处」「连读 3 批」都晚，但远早于默认 150 步预算
        var okWindow357 = IntentNudge.LongTurnThreshold > IntentNudge.EarlyReconThreshold
            && IntentNudge.LongTurnThreshold > IntentNudge.WriteThreshold
            && IntentNudge.LongTurnThreshold * 4 < 150;
        Console.WriteLine($"  阈值位置（晚于既有闸门、早于预算）: {(okWindow357 ? "OK" : "FAIL")}");

        var ok357 = okCross357 && okSilent357 && okDistinct357 && okGate357 && okWindow357;
        Console.WriteLine($"  【测试 3.357】{(ok357 ? "全部 OK" : "存在失败项")}\n");
    }
}

// -----------------------------------------------------------------
// 3.358 – 3.361 来自会话 20261207-143528（MasterGo 图层 → Flutter 页面）：
//   Flutter/Dart 的 analyze 输出在新版 SDK 里是横杠式 `sev - msg - file:line:col - code`，
//   解析层一条都认不出来 → 「只有 info」的检查被记成失败 → 同签名第 4 次直接拦掉 run_lint，
//   验证工具在最需要它的时候不可用；同时护栏给出的调整方向是按工具名猜的，
//   与结果里写明的真实原因（读得不完整 / 工具本轮未开放 / 需要用户去画布选中）互相打架。
// -----------------------------------------------------------------
partial class Program
{
    // -----------------------------------------------------------------
    // 3.358 Dart analyze 横杠式诊断：只有 info 必须判成「跑完了」，真 error 照常失败
    // -----------------------------------------------------------------
    static void TestDartDashDiagnostics358()
    {
        Console.WriteLine("【测试 3.358】flutter analyze 横杠式输出：info/warning 可解析，有 error 才判失败");

        // 会话 20261207-143528 第 30 步的真实输出（6 条 info + 结尾汇总行）
        var infoOnly358 = string.Join("\n",
            "Analyzing demo_app...",
            "   info - Use 'const' with the constructor to improve performance - lib\\pages\\home_page.dart:14:13 - prefer_const_constructors",
            "   info - Use 'const' with the constructor to improve performance - lib\\pages\\home_page.dart:15:16 - prefer_const_constructors",
            "   info - Use 'const' with the constructor to improve performance - lib\\pages\\home_page.dart:17:18 - prefer_const_constructors",
            "   info - Use 'const' with the constructor to improve performance - lib\\theme\\app_theme.dart:131:18 - prefer_const_constructors",
            "   info - Use 'const' with the constructor to improve performance - lib\\theme\\app_theme.dart:135:16 - prefer_const_constructors",
            "   info - Use 'const' with the constructor to improve performance - lib\\theme\\app_theme.dart:156:29 - prefer_const_constructors",
            "6 issues found. (ran in 2.6s)");

        var diags358 = BuildPlugin.ParseDiagnostics(infoOnly358);
        var okParse358 = diags358.Count == 6
            && diags358.All(d => d.Severity == "warning" && d.Code == "prefer_const_constructors")
            && diags358.Any(d => d.File == "lib\\pages\\home_page.dart" && d.Line == 14 && d.Column == 13)
            && diags358.Any(d => d.File == "lib\\theme\\app_theme.dart" && d.Line == 156 && d.Column == 29)
            && diags358[0].Message.StartsWith("Use 'const'", StringComparison.Ordinal);
        Console.WriteLine($"  横杠式 6 条全部解析: {(okParse358 ? "OK" : "FAIL")}（{diags358.Count} 条）");

        // 只有 info/warning：退出码 1 是工具默认，判「跑完了」——这正是第 30 步被记成失败的那一形态
        var okAdvisory358 = BuildPlugin.IsAdvisoryOnly(1, infoOnly358)
            && !BuildPlugin.IsAdvisoryOnly(1, infoOnly358 + "\n  error - Undefined name 'AgentDesign' - lib\\pages\\widgets\\agent_header.dart:33:18 - undefined_identifier");
        Console.WriteLine($"  只有 info 判提示、含 error 判失败: {(okAdvisory358 ? "OK" : "FAIL")}");

        // 第 101 步的真实输出：error 行带缩进两格（"  error - …"），且行列与 code 都在
        var errors358 = string.Join("\n",
            "Analyzing demo_app...",
            "  error - Target of URI doesn't exist: '../theme/agent_design.dart' - lib\\pages\\widgets\\agent_header.dart:4:8 - uri_does_not_exist",
            "  error - Undefined name 'AgentDesign' - lib\\pages\\widgets\\agent_header.dart:33:18 - undefined_identifier");
        var errDiags358 = BuildPlugin.ParseDiagnostics(errors358);
        var okError358 = errDiags358.Count == 2
            && errDiags358.All(d => d.Severity == "error")
            && errDiags358[0].File == "lib\\pages\\widgets\\agent_header.dart"
            && errDiags358[0].Line == 4 && errDiags358[0].Column == 8
            && errDiags358[0].Message == "Target of URI doesn't exist: '../theme/agent_design.dart'"
            && !BuildPlugin.IsAdvisoryOnly(1, errors358);

        // 渲染出来要有 file:line 与错误码，模型才能直接定位
        var rendered358 = BuildPlugin.RenderDiagnostics(errors358, preferErrors: true);
        var okRender358 = okError358
            && rendered358.Contains("错误 2 个", StringComparison.Ordinal)
            && rendered358.Contains("lib/pages/widgets/agent_header.dart:4", StringComparison.Ordinal)
            && rendered358.Contains("uri_does_not_exist", StringComparison.Ordinal)
            && !rendered358.Contains("未能解析出诊断", StringComparison.Ordinal);
        Console.WriteLine($"  error 可解析并可定位: {(okError358 ? "OK" : "FAIL")}");
        Console.WriteLine($"  渲染含 文件:行 与错误码: {(okRender358 ? "OK" : "FAIL")}");

        // 两种 Dart 形态并存（老 SDK 的 • 与新 SDK 的 -）与 hint 级别
        var mixed358 = "info • Avoid print calls • lib/util.dart:3:1 • avoid_print\n"
            + "hint - Prefer final for variable declarations - lib/a.dart:7:9 - prefer_final_locals";
        var mixedDiags358 = BuildPlugin.ParseDiagnostics(mixed358);
        var okMixed358 = mixedDiags358.Count == 2
            && mixedDiags358.All(d => d.Severity == "warning")
            && mixedDiags358.Any(d => d.Code == "avoid_print")
            && mixedDiags358.Any(d => d.Code == "prefer_final_locals");
        Console.WriteLine($"  • 与 - 两种形态并存: {(okMixed358 ? "OK" : "FAIL")}");

        // 回归：别的生态的横杠式（vuedx）不被 Dart 规则抢走（错误码是纯数字）
        var vuedx358 = "src/a.vue:10:5 - error 2322: Type 'string' is not assignable to type 'number'";
        var vuedxDiags358 = BuildPlugin.ParseDiagnostics(vuedx358);
        var okVuedx358 = vuedxDiags358.Count == 1
            && vuedxDiags358[0].Severity == "error"
            && vuedxDiags358[0].File == "src/a.vue";
        Console.WriteLine($"  vuedx 横杠式不被误认: {(okVuedx358 ? "OK" : "FAIL")}");

        var ok358 = okParse358 && okAdvisory358 && okRender358 && okMixed358 && okVuedx358;
        Console.WriteLine($"  【测试 3.358】{(ok358 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.359 护栏按真实失败原因给建议（不再按工具名猜）
    // -----------------------------------------------------------------
    static void TestGuardAdviceFromResult359()
    {
        Console.WriteLine("【测试 3.359】重复失败护栏按结果原文给调整方向");

        static FunctionCallContent Call359(string fn, params (string Key, object? Value)[] args)
        {
            var ka = new ToolArguments();
            foreach (var (k, v) in args) ka[k] = v;
            return new FunctionCallContent(fn, "P", null, ka);
        }

        // ① 写入被「先读后写」闸门拒了 → 建议必须先读 / 改局部，而不是「内容过长、分批写」
        var g1 = new ToolFailureGuard();
        var writeCall = Call359("write_file", ("path", "lib/main.dart"), ("content", "x"));
        var refused = "未读取 lib\\main.dart 就尝试修改，已拒绝（文件未改动）。请先 read_file 读一遍确认现有内容，再决定怎么改——盲改最容易整段删掉已有内容。";
        g1.Record(writeCall, failed: true, refused);
        var h1 = g1.Record(writeCall, failed: true, refused) ?? "";
        g1.Record(writeCall, failed: true, refused);
        var blocked1 = g1.BlockReason(writeCall) ?? "";
        var okReadGuard = h1.Contains("先读后写", StringComparison.Ordinal)
            && h1.Contains("read_file", StringComparison.Ordinal)
            && !h1.Contains("单次内容过长", StringComparison.Ordinal)
            && blocked1.Contains("先读后写", StringComparison.Ordinal)
            && !blocked1.Contains("单次内容过长", StringComparison.Ordinal);
        Console.WriteLine($"  先读后写拒绝 → 先读 / 局部改: {(okReadGuard ? "OK" : "FAIL")}");

        // ② 只读了一部分 → 读完全文（与「未读取」区分开）
        var g2 = new ToolFailureGuard();
        g2.Record(writeCall, failed: true, "只读过 lib\\main.dart 的一部分，整篇覆盖前需要完整读完，已拒绝（文件未改动）。");
        var h2 = g2.Record(writeCall, failed: true, "只读过 lib\\main.dart 的一部分，整篇覆盖前需要完整读完，已拒绝（文件未改动）。") ?? "";
        var okPartialRead = h2.Contains("读完全文", StringComparison.Ordinal)
            && !h2.Contains("单次内容过长", StringComparison.Ordinal);
        Console.WriteLine($"  只读过一部分 → 读完全文: {(okPartialRead ? "OK" : "FAIL")}");

        // ③ 缩水护栏 → edit_file / allowShrink，而不是分批写
        var g3 = new ToolFailureGuard();
        var shrink = "写入被拦下：lib\\main.dart 原文件 5091 字符，本次要写入的只有 421 字符（少了 91%），文件未改动。";
        g3.Record(writeCall, failed: true, shrink);
        var h3 = g3.Record(writeCall, failed: true, shrink) ?? "";
        var okShrink = h3.Contains("allowShrink", StringComparison.Ordinal)
            && h3.Contains("edit_file", StringComparison.Ordinal)
            && !h3.Contains("分批追加", StringComparison.Ordinal);
        Console.WriteLine($"  缩水被拦下 → edit_file / allowShrink: {(okShrink ? "OK" : "FAIL")}");

        // ④ 「本轮未开放该工具」 → 说明是收尾轮收紧，下一轮恢复；不要重复试探
        var g4 = new ToolFailureGuard();
        var editCall = Call359("edit_file", ("path", "lib/a.dart"), ("oldText", "a"), ("newText", "b"));
        var notOffered = "本轮未开放该工具: edit_file。当前只开放 run_build / run_lint / run_tests，请改用其中之一，或直接给出文字结论（下一轮工具集会恢复）。";
        g4.Record(editCall, failed: true, notOffered);
        var h4 = g4.Record(editCall, failed: true, notOffered) ?? "";
        var okNotOffered = h4.Contains("本轮没有开放", StringComparison.Ordinal)
            && h4.Contains("下一轮工具集会恢复", StringComparison.Ordinal)
            && !h4.Contains("oldText 太长", StringComparison.Ordinal);
        Console.WriteLine($"  本轮未开放 → 下一轮恢复: {(okNotOffered ? "OK" : "FAIL")}");

        // ⑤ run_lint 只有 info、空参数 → 按 file:line 修；绝不能说「补齐必填参数」
        var g5 = new ToolFailureGuard();
        var lintCall = new FunctionCallContent("run_lint", "P", null, null);
        var lintResult = "静态检查发现问题（退出码 1，用时 6.6s）\r\n项目: Flutter / pubspec.yaml\r\n"
            + "   info - Use 'const' with the constructor to improve performance - lib\\pages\\a.dart:148:20 - prefer_const_constructors\r\n"
            + "1 issue found. (ran in 6.6s)";
        g5.Record(lintCall, failed: true, lintResult);
        var h5 = g5.Record(lintCall, failed: true, lintResult) ?? "";
        var okLint = h5.Contains("file:line", StringComparison.Ordinal)
            && h5.Contains("只有 info / warning", StringComparison.Ordinal)
            && !h5.Contains("一个参数都没传", StringComparison.Ordinal)
            && !h5.Contains("必填参数", StringComparison.Ordinal);
        Console.WriteLine($"  lint 失败 → 按 file:line 修: {(okLint ? "OK" : "FAIL")}");

        // ⑥ 命令护栏的改向 → 照「建议:」换专用工具（不是「内容过长 / 换个写法」）
        var g6 = new ToolFailureGuard();
        var runCall = Call359("run_command", ("command", "flutter analyze"));
        var redirect = "错误: 未执行——静态检查请用 run_lint，不要用 shell 的 flutter analyze。\r\n"
            + "建议: run_lint()（构建/测试类工具走独立步数预算 MaxVerifySteps，不占普通工具步数）。";
        g6.Record(runCall, failed: true, redirect);
        var h6 = g6.Record(runCall, failed: true, redirect) ?? "";
        var okRedirect = h6.Contains("专用工具", StringComparison.Ordinal)
            && h6.Contains("run_lint", StringComparison.Ordinal);
        Console.WriteLine($"  命令改向 → 照建议换工具: {(okRedirect ? "OK" : "FAIL")}");

        // ⑦ 回归：结果里没有具体原因时，仍按工具名给旧建议（3.303 的口径不变）
        var g7 = new ToolFailureGuard();
        var genericFail = "错误: 磁盘已满";
        g7.Record(writeCall, failed: true, genericFail);
        var h7 = g7.Record(writeCall, failed: true, genericFail) ?? "";
        var okGeneric = h7.Contains("单次内容过长", StringComparison.Ordinal);

        // 空参数仍是「一个参数都没传」，不并列「内容过长」（3.303）；验证类工具例外，见 3.360
        var g8 = new ToolFailureGuard();
        var emptyCall = new FunctionCallContent("write_file", "P", null, null);
        g8.Record(emptyCall, failed: true);
        var h8 = g8.Record(emptyCall, failed: true) ?? "";
        var okEmptyArgs = h8.Contains("一个参数都没传", StringComparison.Ordinal)
            && !h8.Contains("单次内容过长", StringComparison.Ordinal);
        var okFallback = okGeneric && okEmptyArgs;
        Console.WriteLine($"  无具体原因时回退到工具名建议: {(okFallback ? "OK" : "FAIL")}");

        var ok359 = okReadGuard && okPartialRead && okShrink && okNotOffered && okLint && okRedirect && okFallback;
        Console.WriteLine($"  【测试 3.359】{(ok359 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.360 验证类工具不被同签名失败拦截；原因变了重算计数
    // -----------------------------------------------------------------
    static void TestVerificationNotBlocked360()
    {
        Console.WriteLine("【测试 3.360】run_lint 连续失败不被拦截");

        static FunctionCallContent Call360(string fn, params (string Key, object? Value)[] args)
        {
            var ka = new ToolArguments();
            foreach (var (k, v) in args) ka[k] = v;
            return new FunctionCallContent(fn, "P", null, ka);
        }

        // ① 空参数的 run_lint 失败 5 次（真实会话里第 3 次之后每次调用都被拦）——一次都不能拦。
        //    结果文本每次都相同（同一批诊断重跑），这样「原因变了重算计数」不会干扰本组
        var guard = new ToolFailureGuard();
        var lintCall = new FunctionCallContent("run_lint", "P", null, null);
        var neverBlocked = true;
        var hints = new List<string>();
        var sameLintResult = "静态检查发现问题（退出码 1，用时 5.0s）\r\n error - x - lib\\a.dart:3:1 - undefined_identifier";
        for (var i = 0; i < 5; i++)
        {
            neverBlocked &= guard.BlockReason(lintCall) is null;
            if (guard.Record(lintCall, failed: true, sameLintResult) is { } hint)
                hints.Add(hint);
        }
        var okNotBlocked = neverBlocked && guard.BlockReason(lintCall) is null;
        // 提示里也不能出现「补齐必填参数」，并要说明验证工具不拦
        var okHints = hints.Count > 0
            && hints.All(h => !h.Contains("必填参数", StringComparison.Ordinal))
            && hints.Any(h => h.Contains("不会因连续失败被拦截", StringComparison.Ordinal))
            && hints.All(h => h.Contains("file:line", StringComparison.Ordinal));
        Console.WriteLine($"  验证工具不被拦截: {(okNotBlocked ? "OK" : "FAIL")}");
        Console.WriteLine($"  提示为此类工具量身: {(okHints ? "OK" : "FAIL")}");

        // ② run_build / run_tests 同一口径；命令形态的构建（npm run build）也算验证，同样不拦
        var g2 = new ToolFailureGuard();
        var buildCall = Call360("run_build", ("target", "app.csproj"));
        var testCall = Call360("run_tests", ("path", "."));
        var npmBuild = Call360("run_command", ("command", "npm run build"));
        for (var i = 0; i < 4; i++)
        {
            g2.Record(buildCall, failed: true, $"构建失败（退出码 1，用时 1.{i}s）");
            g2.Record(testCall, failed: true, $"测试失败（退出码 1，用时 1.{i}s）");
            g2.Record(npmBuild, failed: true, $"退出码: 1\r\n标准错误:\r\nERROR TS2322 第 {i} 处");
        }
        var okAllVerify = g2.BlockReason(buildCall) is null
            && g2.BlockReason(testCall) is null
            // npm run build 的 run_command：验证类同样不拦
            && g2.BlockReason(npmBuild) is null;
        Console.WriteLine($"  build / tests / npm run build 同样不拦: {(okAllVerify ? "OK" : "FAIL")}");

        // ③ 普通工具不受影响：同签名第 4 次照常拦截（不能因为个例影响全局）
        var g3 = new ToolFailureGuard();
        var grepCall = Call360("grep", ("pattern", "x"));
        for (var i = 0; i < 3; i++) g3.Record(grepCall, failed: true, "错误: 正则无效");
        var okNormal = g3.BlockReason(grepCall) is not null
            && (g3.BlockReason(grepCall) ?? "").StartsWith("已拦截：", StringComparison.Ordinal);
        Console.WriteLine($"  普通工具照常拦截: {(okNormal ? "OK" : "FAIL")}");

        // ④ 失败原因变了 → 同签名计数从 1 重算（info → error → info 回合不算「原地重试」）
        var g4 = new ToolFailureGuard();
        var round = Call360("run_lint");
        g4.Record(round, failed: true, "A: 只有 info");
        g4.Record(round, failed: true, "B: 有 error");
        g4.Record(round, failed: true, "C: 只有 info");
        var okRecompute = g4.FailureCount(round) == 1;
        // 同样两条结果则继续累计
        var g5 = new ToolFailureGuard();
        g5.Record(round, failed: true, "同一个错误");
        g5.Record(round, failed: true, "同一个错误");
        var okSameStays = g5.FailureCount(round) == 2;
        Console.WriteLine($"  失败原因变化时重算计数: {(okRecompute ? "OK" : "FAIL")}");
        Console.WriteLine($"  同样结果继续累计: {(okSameStays ? "OK" : "FAIL")}");

        var ok360 = okNotBlocked && okHints && okAllVerify && okNormal && okRecompute && okSameStays;
        Console.WriteLine($"  【测试 3.360】{(ok360 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.361 MCP「需要用户动手」的失败：单独识别，不计入护栏、不劝换参数
    // -----------------------------------------------------------------
    static void TestUserActionFailure361()
    {
        Console.WriteLine("【测试 3.361】需要用户在画布上动手的失败单独识别");

        static FunctionCallContent Call361(string fn, params (string Key, object? Value)[] args)
        {
            var ka = new ToolArguments();
            foreach (var (k, v) in args) ka[k] = v;
            return new FunctionCallContent(fn, "P", null, ka);
        }

        var noSelection = "工具执行失败: ❌ 没有选中图层：请先在 MasterGo 画布中选中目标页面或图层，然后重试。";
        var badNodeId = "工具执行失败: ❌ 已提供目标图层参数，但未解析出合法的节点 ID 或包含 layer_id 的 MasterGo goto 链接。";

        // ① 谓词：两种形态都识别；普通失败不误判
        var okPredicate = ToolFailure.NeedsUserAction(noSelection)
            && ToolFailure.NeedsUserAction(badNodeId)
            && !ToolFailure.NeedsUserAction("错误: 文件不存在: a.txt")
            && !ToolFailure.NeedsUserAction(null);
        Console.WriteLine($"  谓词识别两种形态: {(okPredicate ? "OK" : "FAIL")}");

        // ② FailureHint：让用户选中后原样再调，不换参数/工具
        var hint = FailureHint.For(noSelection) ?? "";
        var okHint = hint.Contains("原样再调", StringComparison.Ordinal)
            && hint.Contains("选中", StringComparison.Ordinal)
            && hint.Contains("不要改参数", StringComparison.Ordinal)
            && (FailureHint.For(badNodeId) ?? "").Contains("28:5535", StringComparison.Ordinal)
            && (FailureHint.For(badNodeId) ?? "").Contains("文档", StringComparison.Ordinal);
        Console.WriteLine($"  建议指向「请用户选中」: {(okHint ? "OK" : "FAIL")}");

        // ③ 护栏：连续失败不计数、不提示、永不拦截；也不进「换思路」计数
        var guard = new ToolFailureGuard();
        var selectCall = Call361("get_selection_node");
        var anyHint = false;
        var anyBlocked = false;
        for (var i = 0; i < 10; i++)
        {
            anyBlocked |= guard.BlockReason(selectCall) is not null;
            if (guard.Record(selectCall, failed: true, noSelection) is not null) anyHint = true;
        }
        var okGuard = !anyBlocked && !anyHint
            && guard.FailureCount(selectCall) == 0
            && guard.DistinctFailures == 0
            && guard.ConsecutiveFailures == 0;
        Console.WriteLine($"  不计数、不提示、不拦截: {(okGuard ? "OK" : "FAIL")}");

        // ④ 同一工具因**别的原因**失败时照常计数（不能把这些工具整体豁免）
        var guard2 = new ToolFailureGuard();
        var toolCall = Call361("get_selection_node", ("targetNodeId", "28:5535"));
        guard2.Record(toolCall, failed: true, "工具执行失败: ❌ 服务连接已断开");
        guard2.Record(toolCall, failed: true, "工具执行失败: ❌ 服务连接已断开");
        var okOtherReason = guard2.FailureCount(toolCall) == 2;
        Console.WriteLine($"  同工具的其它失败照常计数: {(okOtherReason ? "OK" : "FAIL")}");

        var ok361 = okPredicate && okHint && okGuard && okOtherReason;
        Console.WriteLine($"  【测试 3.361】{(ok361 ? "全部 OK" : "存在失败项")}\n");
    }
}
