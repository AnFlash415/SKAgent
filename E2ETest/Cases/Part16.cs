using System.Reflection;
using System.Text.Json;
using SKAgent.Core;
using SKAgent.Llm;
using SKAgent.Plugins;

// -----------------------------------------------------------------
// 离线用例：测试 3.246 – 3.258（绘图工具集 PaintBlock / 锚定区 FrameSlot / 宽度口径与覆盖层文案 /
// 三区布局 / 任务清单滞后提醒 / 清单进度推断 / 单项标记 todo_mark / 叫停由程序执行 /
// 流式半行输出 / 模型名 404 处置 / glob 依赖目录 / 列目录重定向文案 / 纯只读轮豁免）。
// 前几块是 TerminalUi 的底座：覆盖层绘制统一走 PaintBlock.Build（截断补白只此一处），
// 固定块的位置记账统一走 FrameSlot（换页 / 平移 / 作废），区域划分统一走 ComputeLayoutWithDock。
// 纯结构，不依赖真实终端。
// -----------------------------------------------------------------
partial class Program
{
    static void Part16(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        _ = cmdArgs; _ = onlyChat; _ = root; _ = skillsDir;
        if (!onlyPlugin && onlyChat) return; // 只有对话模式时不跑

        TestPaintBlock246();
        TestFrameSlot247();
        TestTextWidth248();
        TestDockLayout249();
        TestTodoStale250();
        TestTodoInference251();
        TestTodoMark252();
        TestTurnStop253();
        TestStreamPartial254();
        TestUnknownModel255();
        TestGlobDeps256();
        TestListRedirect257();
        TestReadOnlyTask258();
    }

    // -----------------------------------------------------------------
    // 3.252 单项标记 todo_mark（改一项状态不必重抄整表）
    //       背景：todo_write 是整表覆盖，做完第 4 项也要把前 3 项的文字重抄一遍；
    //       抄错一个字就原样落进清单，清单越长抄写成本越高。而「定位一项 + 归一化状态 +
    //       同时最多一项 in_progress」全是系统算得出来的事，不该求模型转写。
    // -----------------------------------------------------------------
    static void TestTodoMark252()
    {
        Console.WriteLine("【测试 3.252】单项标记 todo_mark（按序号/片段定位，不必重传整表）");

        // ① status 严格解析：三态与简写都认，拼错的**不**静默降成 pending
        var okStatus252 = TodoPlugin.ResolveStatus("completed") == "completed"
            && TodoPlugin.ResolveStatus("已完成") == "completed"
            && TodoPlugin.ResolveStatus("进行中") == "in_progress"
            && TodoPlugin.ResolveStatus("in progress") == "in_progress"
            && TodoPlugin.ResolveStatus("In-Progress") == "in_progress"
            && TodoPlugin.ResolveStatus("x") == "completed"
            && TodoPlugin.ResolveStatus("pending") == "pending"
            && TodoPlugin.ResolveStatus("待办") == "pending"
            && TodoPlugin.ResolveStatus("complet") is null
            && TodoPlugin.ResolveStatus("乱写") is null
            && TodoPlugin.ResolveStatus("") is null
            && TodoPlugin.ResolveStatus(null) is null;

        // ② 按序号改一项：其余项原样保留，返回里带序号/内容/进度摘要
        var todos252 = new TodoPlugin();
        var changed252 = new List<IReadOnlyList<TodoPlugin.TodoItem>>();
        todos252.OnChanged = items => changed252.Add(items);
        todos252.TodoWrite("""[{"content":"侦察后端实现","status":"in_progress"},{"content":"改 TerminalUi 面板","status":"pending"},{"content":"补 E2E 用例","status":"pending"}]""");
        var mark252 = todos252.TodoMark("2", "completed");
        var afterMark252 = todos252.Items;
        var okIndex252 = mark252.Contains("第 2 项", StringComparison.Ordinal)
            && mark252.Contains("completed", StringComparison.Ordinal)
            && mark252.Contains("改 TerminalUi 面板", StringComparison.Ordinal)
            && mark252.Contains("已完成 1 项", StringComparison.Ordinal)
            && afterMark252.Count == 3
            && afterMark252[0].Content == "侦察后端实现" && afterMark252[0].Status == "in_progress"
            && afterMark252[1].Status == "completed"
            && afterMark252[2].Content == "补 E2E 用例" && afterMark252[2].Status == "pending";

        // ③ 按内容片段定位（不区分大小写）；片段同时命中已完成项时优先**未完成**项
        //    （已完成项的文字常与后续项重复，模型想改的通常还是没做的那条）
        var frag252 = new TodoPlugin();
        frag252.TodoWrite("- [v] 改 TerminalUi 面板\n- [ ] 补 TerminalUi 面板测试\n- [ ] 收尾");
        var markFrag252 = frag252.TodoMark("terminalui", "in_progress");
        var okFragment252 = markFrag252.Contains("第 2 项", StringComparison.Ordinal)
            && frag252.Items[0].Status == "completed"   // 已完成那条没被改
            && frag252.Items[1].Status == "in_progress"
            && frag252.Items[2].Status == "pending";

        // ④ 标 in_progress 时把原先进行中的另一项回退 pending（同时最多一项进行中），
        //    但不擅自把它标成 completed——是否真做完系统推不出来。
        todos252.TodoWrite("- [>] 甲\n- [ ] 乙\n- [v] 丙");
        var markNext252 = todos252.TodoMark("2", "in_progress");
        var afterNext252 = todos252.Items;
        var okDemote252 = afterNext252[0] is { Status: "pending" }
            && afterNext252[1] is { Status: "in_progress" }
            && afterNext252[2] is { Status: "completed" }
            && markNext252.Contains("甲", StringComparison.Ordinal)
            && markNext252.Contains("回退为 pending", StringComparison.Ordinal)
            && afterNext252.Count(t => t.Status == "in_progress") == 1;

        // ⑤ 定位不了就不猜：越界 / 命中多项 / 命不中 / 空 target 都返回候选清单且不改清单
        var beforeGuard252 = string.Join("|", todos252.Items.Select(t => t.Content + ":" + t.Status));
        var ambiguity252 = new TodoPlugin();
        ambiguity252.TodoWrite("- [ ] 改甲文件\n- [ ] 改乙文件\n- [ ] 收尾");
        var ambiguous252 = ambiguity252.TodoMark("改", "completed");
        var okAmbiguous252 = ambiguous252.Contains("命中 2 项", StringComparison.Ordinal)
            && ambiguous252.Contains("1. [ ] 改甲文件", StringComparison.Ordinal)
            && ambiguity252.Items.All(t => t.Status == "pending");
        var okRange252 = todos252.TodoMark("9", "completed").Contains("超出范围", StringComparison.Ordinal)
            && todos252.TodoMark("没有这一项", "completed").Contains("没有含", StringComparison.Ordinal)
            && todos252.TodoMark("  ", "completed").Contains("target 不能为空", StringComparison.Ordinal)
            && todos252.TodoMark("1", "complet").Contains("无法识别", StringComparison.Ordinal)
            && string.Join("|", todos252.Items.Select(t => t.Content + ":" + t.Status)) == beforeGuard252;
        var empty252 = new TodoPlugin();
        var okEmpty252 = empty252.TodoMark("1", "completed").Contains("清单为空", StringComparison.Ordinal);

        // ⑥ 每次成功写入都把**完整**清单交给 OnChanged（落盘 / 面板 / 系统提示都挂在这条链上），
        //    失败路径一次都不触发。② 一次 todo_write + ③④ 三次 todo_mark = 4 次。
        var okChanged252 = changed252.Count == 4
            && changed252[^1].Count == 3
            && changed252[^1][0].Status == "pending" && changed252[^1][1].Status == "in_progress";

        // ⑦ 契约与面板归类：todo_mark 也算「清单刷新」（滞后提醒据此清零），
        //    且属于讨论类工具——它不推进任务，不该把中区清单面板顶出来。
        var okWiring252 = TodoNudge.IsTodoUpdateTool("todo_mark")
            && TodoNudge.IsTodoUpdateTool("TodoPlugin.todo_mark")
            && TodoNudge.IsTodoUpdateTool("todo_write")
            && TodoNudge.IsTodoWriteTool("todo_mark") == false
            && !TaskPanel.IsExecutionTool("TodoPlugin.todo_mark")
            && !TaskPanel.IsExecutionTool("todo_write")
            && ToolContracts.IsQuiet("todo_mark")
            && !ToolContracts.IsParallel("todo_mark")   // 有写入与打印，不能并进并行批次
            && AgentService.VolatileSectionNote("最近一次 todo_write / todo_mark 的结果")
                .Contains("todo_mark", StringComparison.Ordinal);

        Console.WriteLine($"  status 严格解析: {(okStatus252 ? "OK" : "FAIL")}");
        Console.WriteLine($"  按序号改一项: {(okIndex252 ? "OK" : "FAIL")}");
        Console.WriteLine($"  按内容片段定位: {(okFragment252 ? "OK" : "FAIL")}");
        Console.WriteLine($"  in_progress 互斥回退: {(okDemote252 ? "OK" : "FAIL")}");
        Console.WriteLine($"  歧义/越界/坏状态不写: {(okAmbiguous252 && okRange252 && okEmpty252 ? "OK" : "FAIL")}");
        Console.WriteLine($"  变更回调带完整清单: {(okChanged252 ? "OK" : "FAIL")}");
        Console.WriteLine($"  契约/面板归类: {(okWiring252 ? "OK" : "FAIL")}");

        var ok252 = okStatus252 && okIndex252 && okFragment252 && okDemote252
            && okAmbiguous252 && okRange252 && okEmpty252 && okChanged252 && okWiring252;
        Console.WriteLine($"  【测试 3.252】{(ok252 ? "全部 OK" : "存在失败项")}\n");
        if (!ok252)
            Console.WriteLine($"    status={okStatus252} index={okIndex252} frag={okFragment252} "
                + $"demote={okDemote252} amb={okAmbiguous252} range={okRange252} empty={okEmpty252} "
                + $"changed={okChanged252}({changed252.Count}) wiring={okWiring252}");
    }

    // -----------------------------------------------------------------
    // 3.251 清单进度推断（用工具目标把面板往前推，不必等模型 todo_write）
    //       背景（会话 20261115-163855）：清单建好后 22 次工具调用没再更新，中区挂着
    //       「侦察中」6 分钟。「现在做哪一项」其实推得出来——条目多半带文件名或动作词，
    //       而每次工具调用的目标 SKAgent 本来就有。推得出来就不该求模型整理。
    // -----------------------------------------------------------------
    static void TestTodoInference251()
    {
        Console.WriteLine("【测试 3.251】清单进度推断（工具目标 → 当前项 → 面板投影）");

        // ① 线索词提取：引号里的目标取文件名主干 + 开头的动作词
        var kwEdit251 = TaskPanel.Keywords("编辑文件 “SKAgent/Core/TerminalUi.cs”");
        var kwBuild251 = TaskPanel.Keywords("运行测试 “E2ETest”");
        var kwGrep251 = TaskPanel.Keywords("搜索 “TaskPanel.Build”");
        var okKeywords251 = kwEdit251.Contains("TerminalUi", StringComparer.Ordinal)
            && kwEdit251.Contains("编辑文件", StringComparer.Ordinal)
            && !kwEdit251.Contains("cs", StringComparer.Ordinal)
            && kwBuild251.Contains("运行测试", StringComparer.Ordinal)
            && kwGrep251.Contains("TaskPanel", StringComparer.Ordinal)
            && TaskPanel.Keywords("").Count == 0
            && TaskPanel.Keywords(null).Count == 0;

        // ② 噪声过滤：扩展名（cs/md）这种不足 3 字符的 ASCII 不当线索
        var okNoise251 = !TaskPanel.Keywords("读取文件 “a.cs”").Contains("cs", StringComparer.Ordinal)
            && TaskPanel.Keywords("编辑文件 x 的正文").Contains("编辑文件", StringComparer.Ordinal);

        // ③ 命中的是**未完成项**，已完成项跳过
        var items251 = new[]
        {
            new TodoPlugin.TodoItem("侦察后端剩余实现", "completed"),
            new TodoPlugin.TodoItem("改 TerminalUi 面板推断", "pending"),
            new TodoPlugin.TodoItem("补 E2E 用例", "pending"),
        };
        var idx251 = TaskPanel.InferCurrentIndex(items251, ["TerminalUi"]);
        var okInfer251 = idx251 == 1
            && TaskPanel.InferCurrentIndex(items251, ["侦察"]) == -1        // 已完成项不命中
            && TaskPanel.InferCurrentIndex(items251, ["完全无关的词"]) == -1
            && TaskPanel.InferCurrentIndex(items251, []) == -1
            && TaskPanel.InferCurrentIndex(null, ["TerminalUi"]) == -1;

        // ④ 多线索按**最新**优先：最近一次动作才说明此刻在哪一项
        var okNewest251 = TaskPanel.InferCurrentIndex(items251, ["TerminalUi", "E2E"]) == 2;

        // ⑤ 投影：当前项标 in_progress，它**之前**未完成项推定 completed，之后原样不动
        var projected251 = TaskPanel.Project(items251, 2);
        var okProject251 = projected251[0].Status == "completed"
            && projected251[1].Status == "completed"     // 计划顺序即执行顺序 → 推定翻篇
            && projected251[2].Status == "in_progress"
            && projected251[2].Content == "补 E2E 用例";
        // 入参本身不被改动（Project 返回新列表）
        var okImmutable251 = items251[1].Status == "pending" && items251[2].Status == "pending";

        // ⑥ 边界：index <= 0 时不改写（第一项还没开始，不能把整张表推成已完成）；
        //    越界同样原样返回
        var okBounds251 = ReferenceEquals(TaskPanel.Project(items251, 0), items251)
            && ReferenceEquals(TaskPanel.Project(items251, -1), items251)
            && ReferenceEquals(TaskPanel.Project(items251, 9), items251);

        // ⑦ 面板真的跟着变：投影前高亮「侦察后端剩余实现」，投影后高亮「补 E2E 用例」
        var before251 = TaskPanel.Build(items251, 4, 0);
        var after251 = TaskPanel.Build(projected251, 4, 0);
        var curBefore251 = before251.FirstOrDefault(r => r.Kind == TaskPanel.RowKind.Current);
        var curAfter251 = after251.FirstOrDefault(r => r.Kind == TaskPanel.RowKind.Current);
        var okPanel251 = curAfter251 is not null
            && curAfter251.Text.Contains("补 E2E 用例", StringComparison.Ordinal)
            && after251.Count(r => r.Kind == TaskPanel.RowKind.Current) == 1
            // 投影把前一项推定翻篇后，面板确实少了一条待办、多了一条已完成
            && before251.Count(r => r.Kind == TaskPanel.RowKind.Done) == 1
            && after251.Count(r => r.Kind == TaskPanel.RowKind.Done) == 2;

        Console.WriteLine($"  线索词提取: {(okKeywords251 ? "OK" : "FAIL")}");
        Console.WriteLine($"  扩展名噪声过滤: {(okNoise251 ? "OK" : "FAIL")}");
        Console.WriteLine($"  只命中未完成项: {(okInfer251 ? "OK" : "FAIL")}");
        Console.WriteLine($"  多线索按最新优先: {(okNewest251 ? "OK" : "FAIL")}");
        Console.WriteLine($"  投影规则: {(okProject251 ? "OK" : "FAIL")}");
        Console.WriteLine($"  入参不被改写: {(okImmutable251 ? "OK" : "FAIL")}");
        Console.WriteLine($"  越界与首项不改写: {(okBounds251 ? "OK" : "FAIL")}");
        Console.WriteLine($"  面板跟随投影: {(okPanel251 ? "OK" : "FAIL")}");

        var ok251 = okKeywords251 && okNoise251 && okInfer251 && okNewest251
            && okProject251 && okImmutable251 && okBounds251 && okPanel251;
        Console.WriteLine($"  【测试 3.251】{(ok251 ? "全部 OK" : "存在失败项")}\n");
    }

    // -----------------------------------------------------------------
    // 3.250 任务清单滞后提醒（清单建好后连续多步不更新 → 面板进度脱节）
    //       背景（会话 20261115-163855）：16:43:19 建清单把第 1 项标 in_progress，
    //       随后 22 次工具调用（读文件、edit_file、ask_questions），直到 16:49:23
    //       才第二次 todo_write——6 分钟里中区一直写着「侦察中」。
    //       3.188 / 3.192 那两条只管「还没建清单」，建好之后整轮沉默，于是没有任何机制
    //       提醒模型它已经落后于实际进度。
    // -----------------------------------------------------------------
    static void TestTodoStale250()
    {
        Console.WriteLine("【测试 3.250】任务清单滞后提醒（清单建好后多步不更新 → 重传清单）");

        // ① 阈值语义：恰好到阈值才提醒，差一步不打扰
        var stale250 = TodoNudge.StaleHintFor(hasList: true, hasUnfinished: true,
            hasInProgress: true, stepsSinceUpdate: TodoNudge.StaleStepThreshold, nudged: false);
        var okThreshold250 = TodoNudge.StaleStepThreshold == 8
            && TodoNudge.StaleHintFor(true, true, true, TodoNudge.StaleStepThreshold - 1, false) is null
            && stale250 is not null;

        // ② 前置条件：没清单 / 全做完 / 已提醒过，都不说话
        var okGuards250 = TodoNudge.StaleHintFor(false, true, true, 99, false) is null
            && TodoNudge.StaleHintFor(true, false, false, 99, false) is null
            && TodoNudge.StaleHintFor(true, true, true, 99, true) is null;

        // ③ 文案分叉：有 in_progress 时催「做完就标 completed」，没有时催「把手上这步标进去」
        var textWith250 = TodoNudge.StaleFormat(hasInProgress: true);
        var textWithout250 = TodoNudge.StaleFormat(hasInProgress: false);
        // 文案引导的是单项 todo_mark（状态变化本来就是逐项的，不必重抄整表），
        // 只有清单结构也要改时才让模型走 todo_write。
        var okText250 = textWith250.Contains("标 completed", StringComparison.Ordinal)
            && textWithout250.Contains("没有 in_progress 项", StringComparison.Ordinal)
            && textWith250 != textWithout250
            && textWith250.Contains("不必重传整表", StringComparison.Ordinal)
            && textWith250.Contains("todo_mark", StringComparison.Ordinal);

        // ④ 首句含固定片段，压缩/回放时不会被当成用户发言
        var okMarker250 = AgentService.IsInjectedPrompt(textWith250)
            && AgentService.IsInjectedPrompt(textWithout250)
            && !AgentService.IsInjectedPrompt("把导出按钮挪到列表右上角");

        // ⑤ 终端提示带实际步数，回看时能分辨是哪条闸门先响
        var line250 = TodoNudge.StaleConsoleLine(11);
        var okLine250 = line250.StartsWith("! ", StringComparison.Ordinal)
            && line250.Contains("11", StringComparison.Ordinal)
            && line250.Contains("任务清单", StringComparison.Ordinal);

        // ⑥ 真实时序复刻：建清单 → 每批 3 步 → 第 3 批跨过 8 步命中；
        //    中途 todo_write 一次则把计数与闩锁一起清零，下一段滞后还能再提醒。
        var steps250 = 0;
        var nudged250 = false;
        var fired250 = new List<int>();
        var batches250 = new (int Steps, bool Todo)[]
        {
            (3, false), (3, false), (3, false), (2, true), (3, false), (3, false), (3, false),
        };
        foreach (var (batchSteps, wroteTodo) in batches250)
        {
            if (wroteTodo) { steps250 = 0; nudged250 = false; }
            else steps250 += batchSteps;
            if (TodoNudge.StaleHintFor(true, true, true, steps250, nudged250) is not null)
            {
                nudged250 = true;
                fired250.Add(steps250);
            }
        }
        var okTimeline250 = fired250.Count == 2 && fired250[0] == 9 && fired250[1] == 9;

        // ⑦ 与「还没建清单」那条不打架：同一时序下 3.188 的提醒照常，两条闸门互不影响
        var okIndependent250 = TodoNudge.HintFor(false, TodoNudge.WriteThreshold, false) is not null
            && TodoNudge.StaleHintFor(false, false, false, 99, false) is null
            && TodoNudge.StaleHintFor(true, true, false, TodoNudge.StaleStepThreshold, false) is not null;

        Console.WriteLine($"  阈值边界: {(okThreshold250 ? "OK" : "FAIL")}");
        Console.WriteLine($"  无清单/已完成/已提醒不打扰: {(okGuards250 ? "OK" : "FAIL")}");
        Console.WriteLine($"  文案按有无进行中分叉: {(okText250 ? "OK" : "FAIL")}");
        Console.WriteLine($"  注入标记可识别: {(okMarker250 ? "OK" : "FAIL")}");
        Console.WriteLine($"  终端提示含步数: {(okLine250 ? "OK" : "FAIL")}");
        Console.WriteLine($"  真实时序复刻（两段各命中一次）: {(okTimeline250 ? "OK" : "FAIL")}");
        Console.WriteLine($"  与未建清单提醒互不影响: {(okIndependent250 ? "OK" : "FAIL")}");

        var ok250 = okThreshold250 && okGuards250 && okText250 && okMarker250
            && okLine250 && okTimeline250 && okIndependent250;
        Console.WriteLine($"  【测试 3.250】{(ok250 ? "全部 OK" : "存在失败项")}\n");
        if (!ok250)
            Console.WriteLine($"    fired=[{string.Join(",", fired250)}] steps={steps250} nudged={nudged250}");
    }

    // -----------------------------------------------------------------
    // 3.246 绘图工具集（截断/补白/单帧/分栏着色）
    // -----------------------------------------------------------------
    static void TestPaintBlock246()
    {
        Console.WriteLine("【测试 3.246】绘图工具集 PaintBlock（截断补白 / 单帧 / 分栏着色）");

        // ① Fit 是「不会折行」的唯一出处：恰好补齐到 cols 列，CJK 按 2 列
        var fitOk = PaintBlock.Fit("abc", 5) == "abc  "
            && PaintBlock.Fit("abc", 3) == "abc"
            && PaintBlock.Fit("abcdef", 3) == "abc"
            && PaintBlock.Fit("", 3) == "   "
            && PaintBlock.Fit("abc", 0) == ""
            && PaintBlock.Fit("测", 1) == " "          // 放不下半个全角字
            && PaintBlock.Fit("测", 2) == "测"
            && PaintBlock.Fit("测", 4) == "测  "
            && TerminalUi.FitOverlayLine("abc", 5) == "abc  ";  // 旧入口保持同一口径

        // ② 含 SGR 的行按**显示宽度**补白（ANSI 序列不占列）——
        //    旧 FitOverlayLine 用 DisplayWidth 会把 ESC 每个字节算一列，行内含颜色时补不全。
        var ansiFit = PaintBlock.Fit("\x1b[32mab\x1b[0m", 6);
        var okAnsiFit = ScrollbackBuffer.WidthOf(ansiFit) == 6
            && ansiFit.EndsWith("    ", StringComparison.Ordinal);

        // ③ 一帧：逐行定位到 topRow 起的连续行，每行写满 cols 并统一补 reset
        var frame = PaintBlock.Build(3, [PaintBlock.Plain("a"), PaintBlock.Plain("测")], 4);
        var okFrame = frame == "\x1b[3;1Ha   \x1b[0m\x1b[4;1H测  \x1b[0m"
            // 行首行号越界 / 空块 → 不产生任何输出（不会误画到第 0 行）
            && PaintBlock.Build(0, [PaintBlock.Plain("a")], 4) == ""
            && PaintBlock.Build(1, Array.Empty<PaintBlock.Row>(), 4) == "";

        // ④ erase 帧每行先发 ESC[2K（整区重绘用），普通帧不发
        var eraseFrame = PaintBlock.Build(2, [PaintBlock.Plain("x")], 3, erase: true);
        var okErase = eraseFrame.Contains("\x1b[2K", StringComparison.Ordinal)
            && !frame.Contains("\x1b[2K", StringComparison.Ordinal);

        // ⑤ Blank：抹 count 行、每行 cols 个空格；非法参数不输出
        var blank = PaintBlock.Blank(5, 2, 3);
        var okBlank = blank == "\x1b[5;1H   \x1b[6;1H   "
            && PaintBlock.Blank(0, 2, 3) == ""
            && PaintBlock.Blank(5, 0, 3) == ""
            && PaintBlock.Blank(5, 2, 0) == "";

        // ⑥ Wrapped：关自动换行 → 内容 → 开自动换行；空内容不包装（不留孤立的开关）
        var wrapped = PaintBlock.Wrapped("body");
        var okWrapped = wrapped == TerminalUi.WrapOff + "body" + TerminalUi.WrapOn
            && PaintBlock.Wrapped("") == "";

        // ⑦ 分栏行：左段按**自身**宽度占位，右段吃掉剩余列。
        //    切点记的是字符下标（左段含分隔符「 | 」），右段从切点起。
        //    旧实现先把左段补齐到 w-1 再算剩余，剩余恒为 0——预览在屏幕上根本没画出来。
        var splitRow = new PaintBlock.Row("ab | XY", "\x1b[32m", 5, "\x1b[90m");
        var splitFrame = PaintBlock.Build(1, [splitRow], 9);
        var okSplit = splitFrame == "\x1b[1;1H\x1b[32mab | \x1b[90mXY  \x1b[0m"
            && ScrollbackBuffer.WidthOf("ab | XY") == 7;
        // 左段就占满整行：右侧不画（窄窗口退化，不是错误）
        var tightFrame = PaintBlock.Build(1, [splitRow], 4);
        var okSplitTight = ScrollbackBuffer.WidthOf(tightFrame) == 4
            && !tightFrame.Contains("XY", StringComparison.Ordinal);
        // 切点越界（0 / 超过行长）按普通行处理
        var okSplitGuard = PaintBlock.Build(1, [new PaintBlock.Row("abc", "", 0)], 3)
            == "\x1b[1;1Habc\x1b[0m"
            && PaintBlock.Build(1, [new PaintBlock.Row("abc", "", 9)], 3)
            == "\x1b[1;1Habc\x1b[0m";

        // ⑧ 单色块重载：所有行同一颜色
        var rows = PaintBlock.Build(1, RenderBlock.Of("a", "b"), 2, "\x1b[90m");
        var okColor = rows == "\x1b[1;1H\x1b[90ma \x1b[0m\x1b[2;1H\x1b[90mb \x1b[0m";

        Console.WriteLine($"  截断补齐（CJK/越界）: {(fitOk ? "OK" : "FAIL")}");
        Console.WriteLine($"  含 SGR 按显示宽度补齐: {(okAnsiFit ? "OK" : "FAIL")}");
        Console.WriteLine($"  单帧定位与统一 reset: {(okFrame ? "OK" : "FAIL")}");
        Console.WriteLine($"  整区擦除帧: {(okErase ? "OK" : "FAIL")}");
        Console.WriteLine($"  抹行: {(okBlank ? "OK" : "FAIL")}");
        Console.WriteLine($"  关/开自动换行: {(okWrapped ? "OK" : "FAIL")}");
        Console.WriteLine($"  分栏行左右列分配: {(okSplit ? "OK" : "FAIL")}");
        Console.WriteLine($"  分栏窄窗与切点越界: {(okSplitTight && okSplitGuard ? "OK" : "FAIL")}");
        Console.WriteLine($"  单色块: {(okColor ? "OK" : "FAIL")}");

        var ok246 = fitOk && okAnsiFit && okFrame && okErase && okBlank && okWrapped
            && okSplit && okSplitTight && okSplitGuard && okColor;
        Console.WriteLine($"  【测试 3.246】{(ok246 ? "全部 OK" : "存在失败项")}\n");
        if (!ok246)
            Console.WriteLine($"    fit={fitOk} ansi={okAnsiFit} frame={okFrame} erase={okErase} "
                + $"blank={okBlank} wrap={okWrapped} split={okSplit} tight={okSplitTight} "
                + $"guard={okSplitGuard} color={okColor}");
    }

    // -----------------------------------------------------------------
    // 3.247 锚定区（预留 / 采纳 / 平移 / 作废）
    // -----------------------------------------------------------------
    static void TestFrameSlot247()
    {
        Console.WriteLine("【测试 3.247】锚定区 FrameSlot（预留 / 采纳 / 平移 / 作废）");

        // ① 未预留时一切都是空操作；Fits 恒 false，渲染退回底部兜底
        var fresh = new FrameSlot();
        var okFresh = !fresh.IsActive && fresh.Top == 0 && fresh.Bottom == 0 && fresh.Height == 0
            && fresh.ReportBottom == 0 && !fresh.Fits(1) && !fresh.WithinRegion(24);

        // ② Reserve：已知末行与高度，顶行由末行反推（顶对齐）
        var slot = new FrameSlot();
        slot.Reserve(20, 6);
        var okReserve = slot.IsActive && slot.Top == 15 && slot.Bottom == 20 && slot.Height == 6
            && slot.Fits(6) && slot.Fits(4) && !slot.Fits(7)      // 页比预留高 → 放不下
            && slot.WithinRegion(24) && !slot.WithinRegion(19);  // 露出预留区外即失效
        // 高度 <= 0 视为不预留
        var none = new FrameSlot();
        none.Reserve(20, 0);
        var okReserveGuard = !none.IsActive;

        // ③ Adopt：整块完整落在滚动区内且不超过可视行数才采纳
        var adopt = new FrameSlot { ReportBottom = 20 };
        var adoptOk = adopt.Adopt(20, 5, 24);
        var okAdopt = adoptOk && adopt.Top == 16 && adopt.Bottom == 20 && adopt.Height == 5
            && adopt.ReportBottom == 20;
        // 块顶被挤出滚动区（顶行 < 1）/ 末行越过滚动区 / 块比可视行数还高 → 都不采纳
        var tooHigh = new FrameSlot { ReportBottom = 3 };
        var overRegion = new FrameSlot { ReportBottom = 30 };
        var tallerThanView = new FrameSlot { ReportBottom = 24 };
        var okAdoptGuard = !tooHigh.Adopt(3, 5, 24)
            && !overRegion.Adopt(30, 5, 24)
            && !tallerThanView.Adopt(24, 24, 24)
            // 不采纳也要保留 ReportBottom：调用方还要靠它把光标带出这一块
            && tooHigh.ReportBottom == 3 && overRegion.ReportBottom == 30
            && !tooHigh.IsActive && !overRegion.IsActive;

        // ④ Shift：滚动区高度变化时整体平移，块内相对位置不变（块底记录同步平移）
        var shift = new FrameSlot { ReportBottom = 20 };
        shift.Reserve(20, 6);              // 15..20
        var shiftOk = shift.Shift(2, 22);  // 栏体长高 2 行 → 区域末行 22
        var okShift = shiftOk && shift.Top == 13 && shift.Bottom == 18
            && shift.Height == 6 && shift.ReportBottom == 18;
        // 平移后底部越过新的区域末行 → 作废（退回兜底，宁可下移也不截内容）
        var shiftOut = new FrameSlot { ReportBottom = 20 };
        shiftOut.Reserve(20, 6);
        var shiftOutOk = shiftOut.Shift(-8, 26);    // 往下移 8 行 → 底行 28 > 区域末行 26
        var okShiftOut = !shiftOutOk && !shiftOut.IsActive && shiftOut.Bottom == 0;
        // 平移后顶部 < 1 → 作废
        var shiftTop = new FrameSlot();
        shiftTop.Reserve(8, 6);           // 3..8
        var okShiftTop = !shiftTop.Shift(5, 30) && !shiftTop.IsActive;

        // ⑤ Drop：先记下原末行（供光标下移），再清空
        var drop = new FrameSlot();
        drop.Reserve(20, 6);
        var dropped = drop.Drop();
        var okDrop = dropped == 20 && !drop.IsActive && drop.Top == 0
            && drop.ReportBottom == 20;

        // ⑥ Invalidate 只作废锚点、保留块底；Clear 全清
        var invalid = new FrameSlot { ReportBottom = 20 };
        invalid.Adopt(20, 5, 24);
        invalid.Invalidate();
        var okInvalid = !invalid.IsActive && invalid.Top == 0 && invalid.Height == 0
            && invalid.ReportBottom == 20;
        invalid.Clear();
        var okClear = invalid.ReportBottom == 0;

        // ⑦ 真实序列：开题预留 → 换成更高的页 → Drop 重印 → 采纳新块 → 换矮页仍原地重绘
        var cycle = new FrameSlot { ReportBottom = 18 };
        cycle.Reserve(18, 5);                       // 14..18
        var step1 = cycle.Fits(5);                  // 答题页放得下
        var reprint = cycle.Fits(8) == false && cycle.Drop() == 18;
        cycle.ReportBottom = 20;                    // 在底部重新打印后是 20
        var adopted = cycle.Adopt(20, 8, 24);       // 13..20
        var step3 = cycle.Fits(5) && cycle.Top == 13 && cycle.Bottom == 20;
        var okCycle = step1 && reprint && adopted && step3;

        Console.WriteLine($"  未预留: {(okFresh ? "OK" : "FAIL")}");
        Console.WriteLine($"  预留（顶对齐/放不下）: {(okReserve && okReserveGuard ? "OK" : "FAIL")}");
        Console.WriteLine($"  采纳（越界不采纳）: {(okAdopt && okAdoptGuard ? "OK" : "FAIL")}");
        Console.WriteLine($"  平移与失效: {(okShift && okShiftOut && okShiftTop ? "OK" : "FAIL")}");
        Console.WriteLine($"  丢弃保留块底: {(okDrop ? "OK" : "FAIL")}");
        Console.WriteLine($"  作废与清空: {(okInvalid && okClear ? "OK" : "FAIL")}");
        Console.WriteLine($"  重印一轮的完整序列: {(okCycle ? "OK" : "FAIL")}");

        var ok247 = okFresh && okReserve && okReserveGuard && okAdopt && okAdoptGuard
            && okShift && okShiftOut && okShiftTop && okDrop && okInvalid && okClear && okCycle;
        Console.WriteLine($"  【测试 3.247】{(ok247 ? "全部 OK" : "存在失败项")}\n");
        if (!ok247)
            Console.WriteLine($"    fresh={okFresh} reserve={okReserve}/{okReserveGuard} "
                + $"adopt={okAdopt}/{okAdoptGuard} shift={okShift}/{okShiftOut}/{okShiftTop} "
                + $"drop={okDrop} invalid={okInvalid}/{okClear} cycle={okCycle}");
    }

    // -----------------------------------------------------------------
    // 3.248 宽度口径统一与覆盖层文案
    // -----------------------------------------------------------------
    static void TestTextWidth248()
    {
        Console.WriteLine("【测试 3.248】宽度口径统一（TextWidth）与覆盖层文案只用 ASCII/宽字符");

        // ① 四份 IsWide 合成一份后口径一致：转发成员与被转发者逐字相等
        static bool Accounting(string? s)
        {
            foreach (var ch in s ?? "")
                if (ch >= 0x80 && !TextWidth.IsWide(ch)) return false;
            return true;
        }
        var asciiOk = TextWidth.Of("abc") == 3
            && TextWidth.Of("中文") == 4
            && TextWidth.Of("工 作") == 5
            && TextWidth.Of("") == 0
            && TextWidth.Of(null) == 0
            && TextWidth.IsWide('中') && !TextWidth.IsWide('a')
            // 分叉过的那一段：FE50–FE6F（小写变体）现在四处一致按 2 列
            && TextWidth.IsWide('﹐') && TextWidth.IsWide('﹯')
            // Ambiguous 不算宽（· → ✓ 都按 1 列），绘制处负责避开它们
            && !TextWidth.IsWide('·') && !TextWidth.IsWide('→') && !TextWidth.IsWide('✓');

        var forwardOk = TerminalUi.DisplayWidth("中文") == TextWidth.Of("中文")
            && TerminalUi.IsWide('中') == TextWidth.IsWide('中')
            && ContextReport.DisplayWidth("中文") == TextWidth.Of("中文")
            && ContextReport.IsWide('中') == TextWidth.IsWide('中')
            // ANSI 感知版本也走同一份 IsWide
            && ScrollbackBuffer.WidthOf("\x1b[32m中文\x1b[0m") == 4;

        // ② 补白语义统一：够宽时原样返回**不**多补一个空格（PackageManifest 旧实现在这里多补一列）
        var padOk = TextWidth.Pad("ab", 5) == "ab   "
            && TextWidth.Pad("中文", 4) == "中文"
            && TextWidth.Pad("中文", 2) == "中文"          // 恰好够宽：不加空格
            && TextWidth.Pad("abcdef", 3) == "abcdef"      // 超宽：不截断、不加空格
            && TextWidth.Pad(null, 2) == "  "
            && ContextReport.PadRightDisplay("工具", 8) == "工具    ";

        // ③ 覆盖层文案：只含 ASCII 与宽字符（Ambiguous 一个都不能有）
        var literalsOk = Accounting(TerminalUi.InputPlaceholder)
            && Accounting(TerminalUi.SuggestionHeader)
            && Accounting(TerminalUi.SearchHint)
            // 反例自检：确认判定函数真的会拦下 `·` / `…` / `⏎` / `↑↓`
            && !Accounting("a · b") && !Accounting("a…") && !Accounting("a⏎") && !Accounting("↑↓");

        // ④ 文案内容仍可读（防止改 ASCII 时误删信息）
        var contentOk = TerminalUi.InputPlaceholder.Contains("Shift+Enter", StringComparison.Ordinal)
            && TerminalUi.SuggestionHeader.Contains("Tab", StringComparison.Ordinal)
            && TerminalUi.SuggestionHeader.Contains("Enter", StringComparison.Ordinal)
            && TerminalUi.SearchHint.Contains("Ctrl+R", StringComparison.Ordinal)
            && TerminalUi.SearchHint.Contains("Esc", StringComparison.Ordinal);

        // ⑤ 分类/状态行分隔符同样只用 ASCII（读的是格式化后的真实输出）
        var separatorOk = Accounting(TaskPanel.Build([new SKAgent.Plugins.TodoPlugin.TodoItem("甲", "in_progress")], 4, 80)[0].Text)
            && Accounting(StatusLineFormatter.Format(null, new StatusLineFormatter.Data(
                "m", "s", "d", "1%", 0, 0, null, TokenUsage.Zero)));

        Console.WriteLine($"  宽字符判定与转发一致: {(asciiOk && forwardOk ? "OK" : "FAIL")}");
        Console.WriteLine($"  补白语义统一（不多补一列）: {(padOk ? "OK" : "FAIL")}");
        Console.WriteLine($"  覆盖层文案只含 ASCII/宽字符: {(literalsOk ? "OK" : "FAIL")}");
        Console.WriteLine($"  文案信息量保留: {(contentOk ? "OK" : "FAIL")}");
        Console.WriteLine($"  面板/状态行分隔符: {(separatorOk ? "OK" : "FAIL")}");

        var ok248 = asciiOk && forwardOk && padOk && literalsOk && contentOk && separatorOk;
        Console.WriteLine($"  【测试 3.248】{(ok248 ? "全部 OK" : "存在失败项")}\n");
        if (!ok248)
            Console.WriteLine($"    ascii={asciiOk} forward={forwardOk} pad={padOk} "
                + $"literals={literalsOk} content={contentOk} sep={separatorOk}");
    }

    // -----------------------------------------------------------------
    // 3.249 三区布局（上区滚动 / 中区 dock / 输入框与信息行）
    // -----------------------------------------------------------------
    static void TestDockLayout249()
    {
        Console.WriteLine("【测试 3.249】三区布局（dock 优先级 / 不变量 / 让位顺序）");

        // ① 优先级：选择模态 > 候选/搜索 > 任务清单；都没有时中区不占行
        var okPriority249 =
            TerminalUi.ResolveDockKind(choiceActive: true, overlayActive: true, hasTasks: true) == TerminalUi.DockKind.Choice
            && TerminalUi.ResolveDockKind(choiceActive: false, overlayActive: true, hasTasks: true) == TerminalUi.DockKind.Overlay
            && TerminalUi.ResolveDockKind(choiceActive: false, overlayActive: false, hasTasks: true) == TerminalUi.DockKind.Tasks
            && TerminalUi.ResolveDockKind(choiceActive: false, overlayActive: false, hasTasks: false) == TerminalUi.DockKind.None;

        // ② 不变量：DockBottom == BarTop - 1、RegionBottom == DockTop - 1，输入框下边框钉在窗口底部（减信息行）
        var l249 = TerminalUi.ComputeLayoutWithDock(30, 2, 0, 3, 1);
        var okInvariants249 = l249.DockRows == 3
            && l249.DockTop + l249.DockRows - 1 == l249.BarTop - 1
            && l249.RegionBottom == l249.DockTop - 1
            && l249.BarBottom == 29
            && l249.BarTop + 2 + 1 == l249.BarBottom;   // 上边框 + 2 行内容 + 下边框
            // 无中区时上区直接贴着输入框上边框
        var l249b = TerminalUi.ComputeLayoutWithDock(30, 2, 0, 0, 1);
        var okNoDock249 = l249b.DockRows == 0 && l249b.DockTop == 0
            && l249b.RegionBottom == l249b.BarTop - 1;

        // ③ 输入框不动：中区从 0 行长到 3 行，输入框上下边框的行号都不变，只有上区收缩
        var okFixedBar249 = l249b.BarTop == l249.BarTop && l249b.BarBottom == l249.BarBottom
            && l249.RegionBottom == l249b.RegionBottom - 3;

        // ④ 让位顺序：窗口过矮时**中区先让**（整体退回 0 行），而不是挤掉输入框或上区
        var cap8 = TerminalUi.ComputeDockCap(8, 1);
        var tiny249 = TerminalUi.ComputeLayoutWithDock(8, 1, 0, 4, 1);
        var okGiveWay249 = cap8 == 0 && tiny249.DockRows == 0
            && tiny249.RegionBottom >= 1 && tiny249.BarTop + 2 <= tiny249.BarBottom;

        // ⑤ 中区上限：40% 与「上区至少留 5 行」取小；高窗口按 40% 封顶
        var okCap249 = TerminalUi.ComputeDockCap(40, 1) == 16
            && TerminalUi.ComputeDockCap(24, 1) == 9          // min(9, 24-1-3-5=15)
            && TerminalUi.ComputeDockCap(12, 1) == 3          // min(4, 3)
            && TerminalUi.ComputeDockCap(8, 1) == 0;

        // ⑥ 排队行与中区共存：中区在上、排队行在输入框内部，两者都不进滚动区
        var both249 = TerminalUi.ComputeLayoutWithDock(30, 1, 2, 3, 1);
        var okCoexist249 = both249.DockRows == 3 && both249.QueueRows == 2
            && both249.QueueTop >= both249.BarTop + 1
            && both249.QueueTop + both249.QueueRows - 1 <= both249.BarBottom - 2
            && both249.DockTop + both249.DockRows - 1 <= both249.BarTop - 1;

        // ⑦ 全高度扫一遍：任何高度/信息行组合下三区都不越界、不重叠
        var okSweep249 = true;
        var firstBad249 = "";
        for (var h249 = 8; h249 <= 40; h249++)
        {
            foreach (var info249 in new[] { 0, 1, 2, 3 })
            {
                foreach (var dock249 in new[] { 0, 1, 3, 8 })
                {
                    var l = TerminalUi.ComputeLayoutWithDock(h249, 3, 2, dock249, info249);
                    var info = Math.Clamp(info249, 0, 3);
                    var dockEnd = l.DockRows > 0 ? l.DockTop + l.DockRows - 1 : l.DockTop;
                    var ok = l.RegionBottom >= 1
                        && l.BarBottom == h249 - info
                        && l.BarTop > l.RegionBottom
                        && (l.DockRows == 0
                            ? l.DockTop == 0 && l.RegionBottom == l.BarTop - 1
                            : dockEnd == l.BarTop - 1 && l.RegionBottom == l.DockTop - 1)
                        && l.ContentRows >= 1
                        && l.DockRows <= dock249;
                    if (!ok) { okSweep249 = false; firstBad249 = $"h={h249} info={info249} dock={dock249}"; break; }
                }
                if (!okSweep249) break;
            }
            if (!okSweep249) break;
        }

        // ⑧ 模态高度估算：复盘页 = 标签条 + 「复核答案」+ 每题一行 + 「确认提交？」+ 三选项
        var q249 = new[]
        {
            new ChoiceQuestion("甲", ["a", "b"], title: "甲"),
            new ChoiceQuestion("乙", ["a", "b"], title: "乙"),
        };
        var round249 = TerminalUi.ComputeChoiceRoundHeight(q249, 80);
        var reviewOnly249 = TerminalUi.ComputeChoiceRoundHeight([new ChoiceQuestion("丙", ["a"])], 80);
        var okHeight249 = round249 >= 1 + 1 + 2 + 1 + 3   // 2 题：多题才画标签条
            && reviewOnly249 >= 1 + 1 + 1 + 3;            // 单题：没有标签条
        // 单题复盘页比两题短：估算确实随题数增长，不是常数
        var okMonotonic249 = round249 > reviewOnly249;

        Console.WriteLine($"  占用者优先级: {(okPriority249 ? "OK" : "FAIL")}");
        Console.WriteLine($"  三区不变量: {(okInvariants249 && okNoDock249 ? "OK" : "FAIL")}");
        Console.WriteLine($"  清单出现时输入框不动: {(okFixedBar249 ? "OK" : "FAIL")}");
        Console.WriteLine($"  过矮时中区先让: {(okGiveWay249 ? "OK" : "FAIL")}");
        Console.WriteLine($"  中区高度上限: {(okCap249 ? "OK" : "FAIL")}");
        Console.WriteLine($"  排队行与中区共存: {(okCoexist249 ? "OK" : "FAIL")}");
        Console.WriteLine($"  全高度扫描不越界: {(okSweep249 ? "OK" : "FAIL")}");
        Console.WriteLine($"  模态整轮高度估算: {(okHeight249 && okMonotonic249 ? "OK" : "FAIL")}");

        var ok249 = okPriority249 && okInvariants249 && okNoDock249 && okFixedBar249
            && okGiveWay249 && okCap249 && okCoexist249 && okSweep249
            && okHeight249 && okMonotonic249;
        Console.WriteLine($"  【测试 3.249】{(ok249 ? "全部 OK" : "存在失败项")}\n");
        if (!ok249)
            Console.WriteLine($"    priority={okPriority249} invariants={okInvariants249}/{okNoDock249} "
                + $"fixed={okFixedBar249} giveway={okGiveWay249}/{cap8} cap={okCap249} "
                + $"coexist={okCoexist249} sweep={okSweep249}{(firstBad249.Length > 0 ? " @" + firstBad249 : "")} "
                + $"height={okHeight249}/{okMonotonic249}(round={round249},review={reviewOnly249})");
    }

    // -----------------------------------------------------------------
    // 3.253 叫停必须由程序执行（用户说「先别动 / 沟通讨论 / 取消了确认」→ 本轮真的结束）
    //       背景（会话 20261115-175629）：用户在 show_intent 选「先别动，我要讨论」、又在 clarify
    //       选「沟通讨论」并补了一句要求，模型收到「请停止」的回执后照样 grep / read_file，
    //       随后真的 edit_file 改了两个文件，中间还两次写「我不再打断」。
    //       根因：叫停此前只是一段回执文字，没有任何程序层约束。
    //       TurnStopSignal 由工具置位、主工具循环在批边界消费——本用例把这条链上可离线验证的部分
    //       （信号语义 / 两个插件的置位 / 确认门结果 / 复盘识别）全部固定住。
    // -----------------------------------------------------------------
    static void TestTurnStop253()
    {
        Console.WriteLine("【测试 3.253】叫停由程序执行（TurnStopSignal / 插件置位 / 复盘识别）");

        // ① 信号语义：未置位 → Discuss / Cancel → 一轮只认第一次；Clear 复位
        var stop253 = new TurnStopSignal();
        var okFresh253 = !stop253.IsRequested && stop253.Outcome is null && stop253.Reason is null;
        stop253.Discuss("  向用户提问  ");
        var okDiscuss253 = stop253.IsRequested
            && stop253.Outcome == TurnStopSignal.DiscussOutcome
            && stop253.Reason == "向用户提问"          // 首尾空白已去掉
            && stop253.ConsoleLine.Contains("本轮已停下", StringComparison.Ordinal)
            && stop253.SkipResult.Contains("不要继续执行", StringComparison.Ordinal)
            && !stop253.SkipResult.Contains("取消了确认", StringComparison.Ordinal);
        // 同一批里后面的工具再置位也改变不了用户最初的选择（先讨论就叫停，不再降级成取消）
        stop253.Cancel("批量替换");
        var okFirstWins253 = stop253.Outcome == TurnStopSignal.DiscussOutcome
            && stop253.Reason == "向用户提问";
        stop253.Clear();
        var okClear253 = !stop253.IsRequested && stop253.Outcome is null && stop253.Reason is null;

        var cancel253 = new TurnStopSignal();
        cancel253.Cancel("写入文件 x.cs");
        var okCancel253 = cancel253.Outcome == TurnStopSignal.CancelledOutcome
            && cancel253.Outcome != "cancelled"        // 刻意与 Ctrl+C 的 cancelled 区分
            && cancel253.ConsoleLine.Contains("取消了确认", StringComparison.Ordinal)
            && cancel253.SkipResult.Contains("不要再调用工具", StringComparison.Ordinal);

        // ② 线程安全：并行工具批会并发置位，最终状态必须仍是「第一次」的那一条
        var race253 = new TurnStopSignal();
        Parallel.For(0, 64, i => race253.Discuss($"原因 {i}"));
        var okRace253 = race253.IsRequested && race253.Outcome == TurnStopSignal.DiscussOutcome
            && race253.Reason is { Length: > 0 };

        // ③ 两个提问工具都置位：取消 → Cancel、沟通讨论 → Discuss、正常作答 → 什么都不做
        var askStop253 = new TurnStopSignal();
        var normal253 = ClarifyPlugin.LatchAskStop(ChoiceResult.Ok(new[] { 0 }), askStop253, "向用户提问");
        var okNormal253 = normal253 == ClarifyPlugin.AskStop.None && !askStop253.IsRequested;
        var discussStop253 = new TurnStopSignal();
        var discuss253 = ClarifyPlugin.LatchAskStop(ChoiceResult.Discuss(), discussStop253, "向用户提问");
        var okDiscussAsk253 = discuss253 == ClarifyPlugin.AskStop.Discuss
            && discussStop253.Outcome == TurnStopSignal.DiscussOutcome;
        var cancelStop253 = new TurnStopSignal();
        var cancelAsk253 = ClarifyPlugin.LatchAskStop(ChoiceResult.Cancel(), cancelStop253, "向用户提问");
        var okCancelAsk253 = cancelAsk253 == ClarifyPlugin.AskStop.Cancel
            && cancelStop253.Outcome == TurnStopSignal.CancelledOutcome;
        // 多题形态同样认：第 2 题选「沟通讨论」，此前已答的题不影响判定
        var multiStop253 = new TurnStopSignal();
        var multi253 = ClarifyPlugin.LatchAskStop(
            ChoiceAnswers.DiscussAt(new[] { ChoiceResult.Ok(new[] { 0 }) }, 1), multiStop253, "向用户提问");
        var okMulti253 = multi253 == ClarifyPlugin.AskStop.Discuss && multiStop253.IsRequested;
        // 没有共享信号（子代理 / 旧构造）时不抛异常，行为与旧版一致
        var okNoSignal253 = ClarifyPlugin.LatchAskStop(ChoiceResult.Discuss(), null, "向用户提问")
            == ClarifyPlugin.AskStop.Discuss;

        // ④ 写文件确认门：同样区分「沟通讨论」与「取消」，并把「本轮已停止」写进结果
        var gateStop253 = new TurnStopSignal();
        var gateDiscuss253 = FileSystemPlugin.ApplyConfirmChoice(
            ChoiceResult.Discuss(), gateStop253, "编辑文件 a.cs", "用户取消了编辑 a.cs（未修改）", out var allA253);
        var gateCancelStop253 = new TurnStopSignal();
        var gateCancel253 = FileSystemPlugin.ApplyConfirmChoice(
            ChoiceResult.Cancel(), gateCancelStop253, "编辑文件 a.cs", "用户取消了编辑 a.cs（未修改）", out _);
        var gateOk253 = FileSystemPlugin.ApplyConfirmChoice(
            ChoiceResult.Ok(new[] { 0 }), new TurnStopSignal(), "编辑文件 a.cs", "x", out var accepted253);
        var gateAll253 = FileSystemPlugin.ApplyConfirmChoice(
            ChoiceResult.Ok(new[] { 1 }), null, "编辑文件 a.cs", "x", out var acceptedAll253);
        var gateOther253 = FileSystemPlugin.ApplyConfirmChoice(
            ChoiceResult.Ok(new[] { 9 }), null, "编辑文件 a.cs", "用户取消了编辑 a.cs（未修改）", out _);
        var okGate253 = gateDiscuss253 is not null
            && gateDiscuss253.Contains("用户取消了编辑 a.cs（未修改）", StringComparison.Ordinal)
            && gateDiscuss253.Contains(ChoiceResult.DiscussLabel, StringComparison.Ordinal)
            && gateDiscuss253.Contains("本轮已停止", StringComparison.Ordinal)
            && gateStop253.Outcome == TurnStopSignal.DiscussOutcome
            && !allA253
            && gateCancel253 is not null
            && gateCancel253.Contains("本轮已停止", StringComparison.Ordinal)
            && gateCancelStop253.Outcome == TurnStopSignal.CancelledOutcome
            // 0/1 号放行：返回 null（第二次返回 null 时 acceptedAll 为 true，调用方据此切 auto）
            && gateOk253 is null && !accepted253 && gateAll253 is null && acceptedAll253
            // 越界下标按普通中止处理：不置位、结果保持原样
            && gateOther253 == "用户取消了编辑 a.cs（未修改）";
        // 取消类结果仍不算「工具失败」（E2E 3.102 的口径不变）：多出来的那句是补充说明
        var okNotFailure253 = !ToolFailure.IsFailure("edit_file", "用户取消了编辑 a.cs（未修改）")
            && !ToolFailure.IsFailure("edit_file", gateDiscuss253)
            && !ToolFailure.IsFailure("edit_file", gateCancel253);

        // ⑤ 复盘：写类工具的「本轮已停止」与提问类的「沟通讨论」都算被叫停，
        //    叫停后用户没开口就改文件 → stop-ignored；用户先开口再改 → 不报
        var t253 = new DateTimeOffset(2026, 11, 15, 18, 2, 35, TimeSpan.FromHours(8));
        string Ts253(int s) => t253.AddSeconds(s).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        string Line253(object o) => JsonSerializer.Serialize(o);
        var discussReply253 = "用户在第 1 题选择了「沟通讨论」：要不要新建定时任务？\n"
            + "说明我对需求的理解可能有误。请停止当前操作，直接与用户对话澄清，不要继续执行，不要重复提问。";
        List<string> Turn253(string tool, string result, params string[] after)
        {
            var lines = new List<string>
            {
                Line253(new { role = "turn/start", ts = Ts253(0), turn = 1, model = "m" }),
                Line253(new { role = "user", ts = Ts253(1), content = "超过30天自动掉公海" }),
                Line253(new { role = "tool_call", ts = Ts253(2), plugin = "Clarify", function = tool, arguments = new { } }),
                Line253(new { role = "tool_result", ts = Ts253(3), plugin = "Clarify", function = tool, result, isError = false }),
            };
            lines.AddRange(after);
            return lines;
        }
        var editCall253 = Line253(new { role = "tool_call", ts = Ts253(5), plugin = "FileSystem", function = "edit_file", arguments = new { path = "a.cs" } });
        var discussReport253 = SessionTimeline.Analyze(Turn253("ask_questions", discussReply253, editCall253));
        var okStopDetected253 = discussReport253.Count(SessionTimeline.Kinds.IntentStopped) == 1
            && discussReport253.Count(SessionTimeline.Kinds.StopIgnored) == 1
            && discussReport253.Findings.First(f => f.Kind == SessionTimeline.Kinds.IntentStopped)
                .Message.Contains("ask_questions", StringComparison.Ordinal);
        // 用户开口讨论之后再改文件：叫停已解除，不该再报
        var discussed253 = SessionTimeline.Analyze(Turn253("ask_questions", discussReply253,
            Line253(new { role = "user", ts = Ts253(4), content = "定时任务在另一个项目" }), editCall253));
        var okTalked253 = !discussed253.Has(SessionTimeline.Kinds.StopIgnored);
        // 写类确认门的「本轮已停止」同样被认出（否则拆成两套叫停语义，复盘只认得一半）
        var gateReport253 = SessionTimeline.Analyze(
        [
            Line253(new { role = "turn/start", ts = Ts253(0), turn = 1, model = "m" }),
            Line253(new { role = "user", ts = Ts253(1), content = "改一下客户列表" }),
            Line253(new { role = "tool_call", ts = Ts253(2), plugin = "FileSystem", function = "edit_file", arguments = new { path = "a.cs" } }),
            Line253(new { role = "tool_result", ts = Ts253(3), plugin = "FileSystem", function = "edit_file",
                result = gateDiscuss253, isError = false }),
            Line253(new { role = "tool_call", ts = Ts253(4), plugin = "FileSystem", function = "write_file", arguments = new { path = "b.cs" } }),
        ]);
        var okGateReport253 = gateReport253.Count(SessionTimeline.Kinds.IntentStopped) == 1
            && gateReport253.Count(SessionTimeline.Kinds.StopIgnored) == 1
            && gateReport253.Findings.First(f => f.Kind == SessionTimeline.Kinds.StopIgnored)
                .Message.Contains("b.cs", StringComparison.Ordinal);
        // 正常完成的结果不能被误认成叫停（否则每次写入都报一条假的 stop-ignored）
        var normalReport253 = SessionTimeline.Analyze(Turn253("clarify", "用户确认了意图：改客户列表。", editCall253));
        var okNoFalseStop253 = !normalReport253.Has(SessionTimeline.Kinds.IntentStopped)
            && !normalReport253.Has(SessionTimeline.Kinds.StopIgnored);

        // ⑥ 覆盖范围：所有写类工具都在叫停识别表里（新增写工具时不会只改一半）
        var okCoverage253 = VerifyReminder.IsWriteTool("write_file")
            && new[] { "write_file", "append_file", "edit_file", "delete_file", "copy_file", "replace_in_files",
                       "notebook_edit", "notebook_insert", "notebook_delete" }
                .All(t => SessionTimeline.Analyze(
                [
                    Line253(new { role = "turn/start", ts = Ts253(0), turn = 1, model = "m" }),
                    Line253(new { role = "user", ts = Ts253(1), content = "改" }),
                    Line253(new { role = "tool_call", ts = Ts253(2), plugin = "FileSystem", function = t, arguments = new { path = "a.cs" } }),
                    Line253(new { role = "tool_result", ts = Ts253(3), plugin = "FileSystem", function = t,
                        result = "用户取消了编辑 a.cs（未修改）\n用户取消了确认：本轮已停止，不要再调用任何工具，直接与用户对话。", isError = false }),
                ]).Has(SessionTimeline.Kinds.IntentStopped));

        // ⑦ 接线：AgentService 持有同一个信号（默认未叫停），轮首 Clear
        var prop253 = typeof(AgentService).GetProperty("StopSignal", BindingFlags.NonPublic | BindingFlags.Instance);
        var okWiring253 = prop253 is not null
            && prop253.PropertyType == typeof(TurnStopSignal)
            && prop253.GetGetMethod(nonPublic: true) is not null;

        Console.WriteLine($"  信号置位与复位: {(okFresh253 && okDiscuss253 && okClear253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  一轮只认第一次: {(okFirstWins253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  取消与 Ctrl+C 区分: {(okCancel253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  并发置位: {(okRace253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  提问工具置位: {(okNormal253 && okDiscussAsk253 && okCancelAsk253 && okMulti253 && okNoSignal253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  写文件确认门置位: {(okGate253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  取消类结果不算失败: {(okNotFailure253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  复盘认出叫停与叫停后动手: {(okStopDetected253 && okTalked253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  写类确认门同样被认出: {(okGateReport253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  正常结果不误判叫停: {(okNoFalseStop253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  写类工具全覆盖: {(okCoverage253 ? "OK" : "FAIL")}");
        Console.WriteLine($"  服务接线: {(okWiring253 ? "OK" : "FAIL")}");

        var ok253 = okFresh253 && okDiscuss253 && okFirstWins253 && okClear253 && okCancel253 && okRace253
            && okNormal253 && okDiscussAsk253 && okCancelAsk253 && okMulti253 && okNoSignal253 && okGate253
            && okNotFailure253 && okStopDetected253 && okTalked253 && okGateReport253 && okNoFalseStop253
            && okCoverage253 && okWiring253;
        Console.WriteLine($"  【测试 3.253】{(ok253 ? "全部 OK" : "存在失败项")}\n");
        if (!ok253)
            Console.WriteLine($"    fresh={okFresh253} discuss={okDiscuss253} first={okFirstWins253} clear={okClear253} "
                + $"cancel={okCancel253} race={okRace253} ask={okNormal253}/{okDiscussAsk253}/{okCancelAsk253}/{okMulti253} "
                + $"gate={okGate253} notfail={okNotFailure253} stop={okStopDetected253} talked={okTalked253} "
                + $"gateReport={okGateReport253} noFalse={okNoFalseStop253} cover={okCoverage253} wiring={okWiring253}");
    }

    // -----------------------------------------------------------------
    // 3.254 流式半行输出（「思考完成后停顿一下」不再出现）
    //       背景：模型调用工具前的那句旁白通常没有换行，旧渲染器按行输出，整句要等流结束
    //       （之后工具调用的参数 JSON 还要 0.6–1.5 秒才下发完）才上屏。于是屏幕上先出现
    //       「✓ 思考完成」，然后一片空白，用户反馈就是「停顿一下才展示内容」。
    //       这里断言：① 默认关闭时输出逐字不变（3.25 的口径）；② 开启后句子写完即可先上屏，
    //       且补换行时不重复；③ 工具调用开始时 FlushPendingLine 一定收尾（表格缓冲的例外）。
    //       半行输出与整行排版必须一致，否则同一句话会随分片到达节奏变样。
    // -----------------------------------------------------------------
    static void TestStreamPartial254()
    {
        Console.WriteLine("【测试 3.254】流式半行输出（旁白不再等到流结束才出现）");

        // ① 默认关闭（一次性渲染 / E2E 断言）：没有换行的行不进输出
        var off254 = new MarkdownStreamRenderer(ansi: true);
        var offEarly254 = off254.Write("我先看看目录结构。");
        var offTail254 = off254.Flush();
        var okOff254 = offEarly254.Length == 0 && offTail254 == "我先看看目录结构。";

        // ② 开启后：句子写完先上屏；后续分片只补新增部分；补换行时整行已输出、不重复
        var on254 = new MarkdownStreamRenderer(ansi: true, streamPartial: true);
        var first254 = on254.Write("我先看看目录结构。");
        var half254 = on254.Write("接着");
        var rest254 = on254.Write("读一下技能清单。");
        var nl254 = on254.Write("\n");
        var flushOn254 = on254.Flush();
        var okEarly254 = first254 == "我先看看目录结构。"
            && half254.Length == 0                       // 没到句末：先攒着
            && rest254 == "接着读一下技能清单。"           // 句末：只补后半段
            && nl254 == "\n"                             // 整行已输出：只补换行
            && flushOn254.Length == 0
            && !on254.HasPendingText
            && first254 + half254 + rest254 + nl254 + flushOn254 == "我先看看目录结构。接着读一下技能清单。\n";

        // ③ 半行输出只在句末触发：冒号后面跟的是清单正文，不是可独立收尾的句子
        var wait254 = new MarkdownStreamRenderer(ansi: true, streamPartial: true);
        var waitText254 = wait254.Write("先读文件");
        var waitColon254 = wait254.Write("：");
        var waitPending254 = wait254.FlushPendingLine();   // 工具调用开始：兜底整行渲染
        var okNoEarly254 = waitText254.Length == 0
            && waitColon254.Length == 0
            && waitPending254 == "先读文件：\n"
            && !wait254.HasPendingText;

        // ④ 与整行排版逐字一致：状态槽（首行 `* `、续行两空格）与 CJK 折行必须在两条路径上相同。
        //    中文旁白本身没有空格，贪心按列硬断的断点是确定的，所以可以逐字比对。
        const int width254 = 20;
        const string long254 = "我现在先读取项目的目录结构，然后再看技能清单。";
        var partial254 = new MarkdownStreamRenderer(ansi: true, maxWidth: width254, gutter: true, streamPartial: true);
        var partialOut254 = partial254.Write(long254) + partial254.Flush();
        var wholeOut254 = MarkdownRenderer.Render(long254, ansi: true, maxWidth: width254, gutter: true);
        var partialLines254 = partialOut254.Split('\n');
        var okAlign254 = partialOut254 == wholeOut254
            && partialLines254.Length == 3
            && partialLines254[0].StartsWith("* ", StringComparison.Ordinal)
            && partialLines254[1].StartsWith("  ", StringComparison.Ordinal)
            && partialLines254[2].StartsWith("  ", StringComparison.Ordinal)
            && partialLines254.All(l => TerminalUi.DisplayWidth(l) <= width254)
            && partialLines254[0].TrimStart().Length > 0;

        // ④′ 含空格的中英混排：断点可能与整行「回退到上一个空格」略有差异（都是合理断点），
        //     但**一个字都不能丢**，且每行仍不超宽。
        const string mixed254 = "先读 Core/MarkdownRenderer.cs 再看 AgentService.Conversation.cs 里的调用位置。";
        var mixedProbe254 = new MarkdownStreamRenderer(ansi: true, maxWidth: width254, gutter: true, streamPartial: true);
        var mixedOut254 = mixedProbe254.Write(mixed254) + mixedProbe254.Flush();
        var mixedLines254 = CommandPlugin.StripAnsi(mixedOut254).Split('\n');
        static string Squash254(string s) => new string(s.Where(c => !char.IsWhiteSpace(c)).ToArray());
        var okMixed254 = mixedLines254.All(l => TerminalUi.DisplayWidth(l) <= width254)
            && Squash254(string.Concat(mixedLines254.Select(l => l.Length > 2 ? l[2..] : ""))) == Squash254(mixed254);

        // ⑤ 行内标记 / 列表行不提前输出（半行打出去无法回头重排），
        //    但工具边界上的 FlushPendingLine 按整行规则渲染，屏幕上不会留下残缺的 `**`
        var inline254 = new MarkdownStreamRenderer(ansi: true, streamPartial: true);
        var inlineEarly254 = inline254.Write("这是 **粗体**。");
        var inlinePending254 = inline254.FlushPendingLine();
        var list254 = new MarkdownStreamRenderer(ansi: true, streamPartial: true);
        var listEarly254 = list254.Write("- 项目一。");
        var listPending254 = list254.FlushPendingLine();
        var okMarkup254 = inlineEarly254.Length == 0
            && listEarly254.Length == 0
            && inlinePending254.Contains("\x1b[1m粗体", StringComparison.Ordinal)
            && !inlinePending254.Contains("**", StringComparison.Ordinal)
            // 列表符号与正文之间有配色复位序列，按片段断言
            && listPending254.Contains("- ", StringComparison.Ordinal)
            && listPending254.Contains("项目一。", StringComparison.Ordinal);

        // ⑥ 表格：行被压进表格缓冲时 FlushPendingLine 不能当普通段落打出去（列宽要等整表收齐），
        //    HasPendingText 仍为真，最终由 Flush 整体输出
        var row254 = new MarkdownStreamRenderer(ansi: true, streamPartial: true);
        var rowWrite254 = row254.Write("| 名称 | 数量 |");
        var rowPending254 = row254.FlushPendingLine();
        var table254 = new MarkdownStreamRenderer(ansi: true, streamPartial: true);
        var tableRows254 = table254.Write("| 名称 | 数量 |\n| --- | ---: |\n| 苹果 | 3 |\n");
        var tablePending254 = table254.FlushPendingLine();
        var tableOut254 = table254.Flush();
        var tablePlain254 = CommandPlugin.StripAnsi(tableOut254);   // 边框与单元格之间有配色复位序列
        var okTable254 = rowWrite254.Length == 0
            && rowPending254.Length == 0
            && row254.HasPendingText
            && tableRows254.Length == 0
            && tablePending254.Length == 0
            && tablePlain254.Contains("│ 名称 │ 数量 │", StringComparison.Ordinal)
            && tablePlain254.Contains("│ 苹果 │    3 │", StringComparison.Ordinal)
            && !table254.HasPendingText;

        // ⑦ HasPendingText：缓冲区有东西为真，整行收尾后为假（调用方据此决定工具行前要不要补换行）
        var pend254 = new MarkdownStreamRenderer(ansi: true);
        var pendWrite254 = pend254.Write("正文");
        var okPendingBefore254 = pendWrite254.Length == 0 && pend254.HasPendingText;
        pend254.Write("。\n");
        var okPendingAfter254 = !pend254.HasPendingText;

        // ⑧ 默认构造保持关闭：一次性渲染与 E2E 断言由它出图，不能因为实时流式的改动而变化
        var okDefaultCtor254 = new MarkdownStreamRenderer(ansi: true).Write("一句话。").Length == 0;

        Console.WriteLine($"  默认关闭时行为不变: {(okOff254 ? "OK" : "FAIL")}");
        Console.WriteLine($"  句子写完即上屏且不重复: {(okEarly254 ? "OK" : "FAIL")}");
        Console.WriteLine($"  非句末不抢屏: {(okNoEarly254 ? "OK" : "FAIL")}");
        Console.WriteLine($"  与整行排版逐字一致: {(okAlign254 ? "OK" : "FAIL")}");
        Console.WriteLine($"  中英混排不丢字: {(okMixed254 ? "OK" : "FAIL")}");
        Console.WriteLine($"  行内标记/列表等整行: {(okMarkup254 ? "OK" : "FAIL")}");
        Console.WriteLine($"  表格缓冲: {(okTable254 ? "OK" : "FAIL")}");
        Console.WriteLine($"  待输出判定: {(okPendingBefore254 && okPendingAfter254 && okDefaultCtor254 ? "OK" : "FAIL")}");

        var ok254 = okOff254 && okEarly254 && okNoEarly254 && okAlign254 && okMixed254 && okMarkup254 && okTable254
            && okPendingBefore254 && okPendingAfter254 && okDefaultCtor254;
        Console.WriteLine($"  【测试 3.254】{(ok254 ? "全部 OK" : "存在失败项")}\n");
        if (!ok254)
            Console.WriteLine($"    off={okOff254} early={okEarly254} noEarly={okNoEarly254} align={okAlign254} "
                + $"mixed={okMixed254} markup={okMarkup254} table={okTable254} "
                + $"pending={okPendingBefore254}/{okPendingAfter254} defaultCtor={okDefaultCtor254}");
    }

    // -----------------------------------------------------------------
    // 3.255 网关不认模型名（HTTP 404 not_found_error）的识别与提示
    //       背景：实测会话 20261116-001706 第 1 轮第 4 步，同一个模型名 auto/hy4free
    //       前三步都是 200，第四步网关返回 not_found_error（动态路由组被摘除）。旧逻辑把
    //       404 一律当「配置/鉴权问题、换模型也没用」，既不告诉用户 /model 可以换一个
    //       网关认的名字，也不允许自动切备用模型——而这条判断对「模型名不存在」恰好是反的。
    // -----------------------------------------------------------------
    static void TestUnknownModel255()
    {
        Console.WriteLine("【测试 3.255】网关不认模型名的识别与提示");

        // 真实报错原文（来自会话 20261116-001706 的 attempt 记录）
        var body = "{\"error\":{\"message\":\"magpie knows no model \\\"group/auto-hy4free\\\"; "
                 + "did you mean workbuddy-ai/hy4free, group/deepseek-v4.1-flash, workbuddy/hy3? "
                 + "it has group/deepseek-v4.1-flash, workbuddy/hy3\",\"type\":\"not_found_error\"}}";
        var ex = new LlmApiException(404, body,
            "HTTP 404 (not_found_error: not_found_error)\n\n" + body);

        // ① 识别：认得出「网关不认识这个模型名」
        var okDetect255 = ModelNameResolver.IsUnknownModel(ex);
        // ② 候选模型：从「did you mean …?」原样提取，不猜、不硬编码
        var suggestions255 = ModelNameResolver.Suggestions(ex);
        var okSuggest255 = suggestions255.Count == 3
            && suggestions255[0] == "workbuddy-ai/hy4free"
            && suggestions255[1] == "group/deepseek-v4.1-flash"
            && suggestions255[2] == "workbuddy/hy3";
        // ③ 提示：说清是哪个模型 + 指向 /model + 列出候选
        var hint255 = ModelNameResolver.Hint(ex, "group/auto-hy4free");
        var okHint255 = hint255.Contains("group/auto-hy4free")
            && hint255.Contains("/model")
            && hint255.Contains("workbuddy-ai/hy4free")
            && hint255.Contains("HTTP 404");
        // ④ 不许误判：普通 404、鉴权失败、限流都不算「模型名不存在」
        var okNoFalsePositive255 =
            !ModelNameResolver.IsUnknownModel(new LlmApiException(404, "", "HTTP 404\n\nNot Found"))
            && !ModelNameResolver.IsUnknownModel(new LlmApiException(401, "", "HTTP 401 (invalid_api_key)\n\nbad key"))
            && !ModelNameResolver.IsUnknownModel(new LlmApiException(429, "", "HTTP 429\n\nrate limited"))
            && !ModelNameResolver.IsUnknownModel(new LlmApiException(500, "", "HTTP 500\n\ntoo many connections"))
            && !ModelNameResolver.IsUnknownModel(null);
        // ⑤ 与备用模型闸门的关系：404 本身仍不是「暂时不可用」（旧语义保留），
        //    但「不认识模型名」单独放行——所以 IsModelUnavailable 仍为 false，两个判断互不覆盖。
        var okFallbackGate255 = !AgentService.IsModelUnavailable(ex)
            && ModelNameResolver.IsUnknownModel(ex)
            // 兼容 OpenAI 的 model_not_found 文案（大小写不敏感）
            && ModelNameResolver.IsUnknownModel(new LlmApiException(404, "", "HTTP 404 (model_not_found)\n\nno such model"));

        Console.WriteLine($"  识别模型名 404: {(okDetect255 ? "OK" : "FAIL")}");
        Console.WriteLine($"  提取候选模型: {(okSuggest255 ? "OK" : "FAIL")}");
        Console.WriteLine($"  可执行提示: {(okHint255 ? "OK" : "FAIL")}");
        Console.WriteLine($"  普通 404/鉴权/限流不误判: {(okNoFalsePositive255 ? "OK" : "FAIL")}");
        Console.WriteLine($"  与备用模型闸门互补: {(okFallbackGate255 ? "OK" : "FAIL")}");

        var ok255 = okDetect255 && okSuggest255 && okHint255 && okNoFalsePositive255 && okFallbackGate255;
        Console.WriteLine($"  【测试 3.255】{(ok255 ? "全部 OK" : "存在失败项")}\n");
        if (!ok255)
            Console.WriteLine($"    提示原文: {hint255.ReplaceLineEndings(" | ")}");
    }

    // -----------------------------------------------------------------
    // 3.256 glob 里的依赖目录：默认跳过，明确指向时放行
    //       背景：实测会话 20261116-001706 模型要找 rea-agents 这个包，它真实存在于
    //       …/_npx/…/node_modules/ 下，而 glob("**/rea-agents/package.json") 返回 0——
    //       node_modules 被无条件剪掉。模型只能改走 dir /s /b，又被重定向挡回去。
    // -----------------------------------------------------------------
    static void TestGlobDeps256()
    {
        Console.WriteLine("【测试 3.256】依赖目录（glob/grep 都默认跳过，明确指向时放行）");

        var depsRoot256 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_GlobDeps");
        if (Directory.Exists(depsRoot256))
            Directory.Delete(depsRoot256, recursive: true);
        Directory.CreateDirectory(Path.Combine(depsRoot256, "src"));
        Directory.CreateDirectory(Path.Combine(depsRoot256, "node_modules", "rea-agents"));
        Directory.CreateDirectory(Path.Combine(depsRoot256, "bin"));
        File.WriteAllText(Path.Combine(depsRoot256, "src", "App.cs"), "class App { }");
        File.WriteAllText(Path.Combine(depsRoot256, "node_modules", "rea-agents", "package.json"), "{\"name\":\"rea-agents\"}");
        File.WriteAllText(Path.Combine(depsRoot256, "node_modules", "rea-agents", "rea.mjs"), "export {}");
        File.WriteAllText(Path.Combine(depsRoot256, "bin", "Noise.cs"), "class Noise { }");
        File.WriteAllText(Path.Combine(depsRoot256, "node_modules", "rea-agents", "index.mjs"),
            "export const Marker256 = 'needle256';");

        var fs256 = new FileSystemPlugin(depsRoot256, approveChanges: false);

        // ① 默认仍跳过依赖与产物目录（回归：3.12 的行为不能变）
        var g1 = fs256.Glob("**/*.cs");
        var okDefault256 = g1.Contains("src/App.cs") && !g1.Contains("node_modules") && !g1.Contains("bin/");
        // ② includeDependencies=true 要能翻到依赖目录里（产物目录仍然跳过）
        var g2 = fs256.Glob("**/rea-agents/package.json", includeDependencies: true);
        var okInclude256 = g2.Contains("node_modules/rea-agents/package.json") && !g2.Contains("bin/");
        // ③ path 直接指到依赖目录里时自动放行，不必再传参数
        var g3 = fs256.Glob("*.mjs", path: "node_modules/rea-agents");
        var okPath256 = g3.Contains("node_modules/rea-agents/rea.mjs");
        // ④ pattern 自己写出依赖目录名时同样放行（模型的自然写法）
        var g4 = fs256.Glob("**/node_modules/rea-agents/*.mjs");
        var okPattern256 = g4.Contains("rea.mjs");
        // ⑤ 零结果且确实剪过依赖目录 → 结果里直接说明原因，不用模型去猜
        var g5 = fs256.Glob("**/rea.mjs");
        var okNote256 = g5.Contains("\"count\": 0") && g5.Contains("includeDependencies")
            && g5.Contains("依赖目录");

        // ⑥ grep 同一口径：path 指进依赖目录时不再静默剪枝（旧版 grep 不分场合都剪，
        //    模型照 glob 的经验把 path 写对了，结果仍是 0，只能以为代码不存在）
        var gr1 = fs256.Grep("needle256", path: "node_modules/rea-agents");
        var okGrepDeps256 = gr1.Contains("node_modules/rea-agents/index.mjs");
        // ⑦ 没指 path 时保持剪枝，并在零结果里说明原因（与 glob 的 note 一致）
        var gr2 = fs256.Grep("needle256");
        var okGrepNote256 = gr2.StartsWith("未找到匹配") && gr2.Contains("依赖目录");

        Directory.Delete(depsRoot256, recursive: true);

        // ⑧ 纯函数：判据只看「目标有没有明确指向依赖目录」
        var okPrune256 = FileSystemPlugin.ShouldPruneIgnoredDirs("**/*.cs", null)
            && !FileSystemPlugin.ShouldPruneIgnoredDirs("**/*.cs", null, includeDependencies: true)
            && !FileSystemPlugin.ShouldPruneIgnoredDirs("**/*.cs", "node_modules/x")
            && !FileSystemPlugin.ShouldPruneIgnoredDirs("**/node_modules/**/*.js", null)
            // 构建产物不享受这条豁免：找包没有理由翻 bin/obj
            && FileSystemPlugin.ShouldPruneIgnoredDirs("**/*.cs", "bin");

        Console.WriteLine($"  默认跳过: {(okDefault256 ? "OK" : "FAIL")}");
        Console.WriteLine($"  includeDependencies 放行依赖: {(okInclude256 ? "OK" : "FAIL")}");
        Console.WriteLine($"  path 指向依赖目录自动放行: {(okPath256 ? "OK" : "FAIL")}");
        Console.WriteLine($"  pattern 写出依赖目录自动放行: {(okPattern256 ? "OK" : "FAIL")}");
        Console.WriteLine($"  零结果说明剪枝原因: {(okNote256 ? "OK" : "FAIL")}");
        Console.WriteLine($"  剪枝判据: {(okPrune256 ? "OK" : "FAIL")}");
        Console.WriteLine($"  grep path 指依赖目录放行: {(okGrepDeps256 ? "OK" : "FAIL")}");
        Console.WriteLine($"  grep 零结果说明剪枝: {(okGrepNote256 ? "OK" : "FAIL")}");

        var ok256 = okDefault256 && okInclude256 && okPath256 && okPattern256 && okNote256 && okPrune256
            && okGrepDeps256 && okGrepNote256;
        Console.WriteLine($"  【测试 3.256】{(ok256 ? "全部 OK" : "存在失败项")}\n");
        if (!ok256)
            Console.WriteLine($"    g2={g2.ReplaceLineEndings(" | ")}\n    g5={g5.ReplaceLineEndings(" | ")}"
                + $"\n    gr1={gr1.ReplaceLineEndings(" | ")}\n    gr2={gr2.ReplaceLineEndings(" | ")}");
    }

    // -----------------------------------------------------------------
    // 3.257 重定向的建议必须按真实参数生成
    //       背景：实测会话 20261116-001706 的三条 dir/ls/Get-ChildItem 拦截，建议分别是
    //       ① powershell 分支给空目标、② 未展开的 %D% 被原样粘进建议、
    //       ③ 硬编码 "*.dart" 与当前项目无关。
    //       同类扫尾：其余 powershell 分支（Remove-Item / Get-Content / Select-String /
    //       Copy-Item）此前直接沿用外层 tokens，整段脚本被当成路径，建议全部不可执行。
    // -----------------------------------------------------------------
    static void TestListRedirect257()
    {
        Console.WriteLine("【测试 3.257】重定向的建议按真实参数生成（列目录 + PowerShell 各分支）");

        // ① 普通 dir：路径进建议，且不再出现空参数或硬编码扩展名
        var dir257 = CommandRedirect.TryRedirect("dir /b assets") ?? "";
        // 形参必须是 dir：list_files(path=…) 里的 path 是未知键，ToolBinder 会静默丢掉，
        // 工具照常成功、只是列的是基础目录（见 3.312 ⑦）。
        var okDir257 = dir257.Contains("list_files(dir=\"assets\")")
            && !dir257.Contains("list_files(path=")
            && dir257.Contains("list_files")
            && dir257.Contains("glob")
            && !dir257.Contains("list_files(,")
            && !dir257.Contains("*.dart");
        // ② dir /s：递归时直接给能递归的 glob，并点明 list_files 只列一层
        var dirS257 = CommandRedirect.TryRedirect("dir /s /b assets") ?? "";
        var okDirS257 = dirS257.Contains("glob(pattern=\"**/<模式>\"") && dirS257.Contains("只列一层");
        // ③ 未展开变量：不把 %D% 粘进建议，改成让调用方填实际目录
        var dirVar257 = CommandRedirect.TryRedirect("dir %D%\\src") ?? "";
        var okVar257 = !dirVar257.Contains("path=\"%D%")
            && dirVar257.Contains("变量")
            && dirVar257.Contains("list_files");
        // ④ powershell：取到真实 -Path 与 -Filter（旧实现两处都丢）
        var gci257 = CommandRedirect.TryRedirect(
            "powershell -Command \"Get-ChildItem -Path . -Recurse -Filter *.dart\"") ?? "";
        var okGci257 = gci257.Contains("list_files(dir=\".\")")
            && gci257.Contains("glob(pattern=\"**/*.dart\"")
            && gci257.Contains("list_files")
            && !gci257.Contains("path=\"Get-ChildItem\"");
        // ⑤ powershell 不带 -Path：不编造路径，也不给空参数
        var gciBare257 = CommandRedirect.TryRedirect("powershell -Command \"Get-ChildItem -Recurse\"") ?? "";
        var okGciBare257 = gciBare257.Contains("list_files()")
            && !gciBare257.Contains("list_files(path=")
            && gciBare257.Contains("glob(pattern=\"**/<模式>\"");
        // ⑥ ls：与 dir 同一套语义
        var ls257 = CommandRedirect.TryRedirect("ls -la src") ?? "";
        var okLs257 = ls257.Contains("list_files(dir=\"src\"") || ls257.Contains("list_files(dir=\"-la\"");
        // ⑦ 未展开判据本身
        var okUnexpanded257 = CommandRedirect.LooksUnexpanded("%D%")
            && CommandRedirect.LooksUnexpanded("$env:TEMP")
            && !CommandRedirect.LooksUnexpanded("src")
            && !CommandRedirect.LooksUnexpanded("C:\\work\\a.cs");

        // ⑧ 同类扫尾：其余 powershell 分支也必须先重新切词，否则整段脚本会被当成路径。
        //    `Remove-Item old.txt` 旧版会给出 delete_file(path="Remove-Item old.txt")。
        var rm257 = CommandRedirect.TryRedirect("powershell -Command \"Remove-Item old.txt\"") ?? "";
        var okRm257 = rm257.Contains("delete_file(path=\"old.txt\")") && !rm257.Contains("path=\"Remove-Item");
        // ⑨ 递归删除必须放行给命令护栏（高危），不能被降级成 delete_file。
        //    -Recurse 只有重新切词后才看得见，旧版这里会返回一条普通删除建议。
        var rmRecurse257 = CommandRedirect.TryRedirect("powershell -Command \"Remove-Item -Recurse -Force .\\out\"");
        var okRmRecurse257 = rmRecurse257 is null;
        // ⑩ 读文件：-Path 与位置参数都要取到
        var gc257 = CommandRedirect.TryRedirect(
            "powershell -NoProfile -Command \"Get-Content -Raw android\\app\\build.gradle\"") ?? "";
        var okGc257 = gc257.Contains("read_file(path=\"android\\app\\build.gradle\")");
        // ⑪ Select-String：位置参数是**模式**不是路径，路径只能来自 -Path
        var ss257 = CommandRedirect.TryRedirect(
            "powershell -Command \"Select-String -Path src -Pattern 'TODO'\"") ?? "";
        var okSs257 = ss257.Contains("grep(pattern=\"TODO\", path=\"src\")");
        var ssPos257 = CommandRedirect.TryRedirect("powershell -Command \"Select-String TODO\"") ?? "";
        var okSsPos257 = ssPos257.Contains("grep(pattern=\"TODO\"") && !ssPos257.Contains("path=\"TODO\"");
        // ⑫ Copy-Item：源/目标从重新切好的词里取
        var cp257 = CommandRedirect.TryRedirect(
            "powershell -NoProfile -Command \"Copy-Item 'a.dart' 'b.dart' -Force\"") ?? "";
        var okCp257 = cp257.Contains("copy_file(source=\"a.dart\", destination=\"b.dart\"");

        Console.WriteLine($"  dir 带路径: {(okDir257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  dir /s 给递归 glob: {(okDirS257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  未展开变量不当路径: {(okVar257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  powershell 取到 -Path/-Filter: {(okGci257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  powershell 无路径不编造: {(okGciBare257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  ls 同语义: {(okLs257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  未展开判据: {(okUnexpanded257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  Remove-Item 取到真实路径: {(okRm257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  递归删除放行给护栏: {(okRmRecurse257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  Get-Content 取到路径: {(okGc257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  Select-String 模式/路径不混: {(okSs257 && okSsPos257 ? "OK" : "FAIL")}");
        Console.WriteLine($"  Copy-Item 源/目标: {(okCp257 ? "OK" : "FAIL")}");

        var ok257 = okDir257 && okDirS257 && okVar257 && okGci257 && okGciBare257 && okLs257 && okUnexpanded257
            && okRm257 && okRmRecurse257 && okGc257 && okSs257 && okSsPos257 && okCp257;
        Console.WriteLine($"  【测试 3.257】{(ok257 ? "全部 OK" : "存在失败项")}\n");
        if (!ok257)
            Console.WriteLine($"    dir={dir257.ReplaceLineEndings(" | ")}\n    gci={gci257.ReplaceLineEndings(" | ")}");
    }

    // -----------------------------------------------------------------
    // 3.258 纯只读轮豁免：只看/分析的请求不该被催计划、更不该被禁读
    //       背景：实测会话 20261116-001706 第 4 轮全是 grep/glob/read_file，
    //       越过 EarlyReconThreshold（3 批）后注入「先 show_intent」，模型据此弹确认，
    //       用户点了「先别动」——整轮被一个不该存在的计划闸门掐断。
    // -----------------------------------------------------------------
    static void TestReadOnlyTask258()
    {
        Console.WriteLine("【测试 3.258】纯只读轮豁免");

        // ① 典型的只读请求
        var okRead258 = ReadOnlyTask.LooksReadOnly("看下这次会话 20261116-001706 看是工具问题还是模型问题")
            && ReadOnlyTask.LooksReadOnly("分析一下这个报错")
            && ReadOnlyTask.LooksReadOnly("解释这段代码在做什么")
            && ReadOnlyTask.LooksReadOnly("这个项目都用了哪些依赖")
            && ReadOnlyTask.LooksReadOnly("总结一下这个模块的结构")
            // 保守默认：带改动动词的（哪怕其实只是「总结上次改动」）不豁免——
            // 误判成只读会让真正的改动任务失去「先出计划」约束，误判成改动只是回到旧逻辑。
            && !ReadOnlyTask.LooksReadOnly("总结上次改动");
        // ② 明确说了「不要改」时，即便出现改动动词也按只读算
        var okNegated258 = ReadOnlyTask.LooksReadOnly("先看下现状，不要改任何文件")
            && ReadOnlyTask.LooksReadOnly("只解释，别动代码");
        // ③ 改动类请求一律不豁免（哪怕很短）
        var okWrite258 = !ReadOnlyTask.LooksReadOnly("修一下这个 bug")
            && !ReadOnlyTask.LooksReadOnly("给登录页加个记住密码")
            && !ReadOnlyTask.LooksReadOnly("把这几个文件重构一下")
            && !ReadOnlyTask.LooksReadOnly("删除旧的迁移脚本")
            && !ReadOnlyTask.LooksReadOnly("fix the failing test")
            && !ReadOnlyTask.LooksReadOnly("implement retry")
            && !ReadOnlyTask.LooksReadOnly("提交代码");
        // ④ 空消息 / 系统注入不算只读（调用方另有 isInjected 判定，这里兜一层）
        var okEmpty258 = !ReadOnlyTask.LooksReadOnly(null)
            && !ReadOnlyTask.LooksReadOnly("")
            && !ReadOnlyTask.LooksReadOnly("   ");
        // ⑤ 到阈值的纯只读轮里，计划提醒本身仍会触发（提醒逻辑没被改坏），
        //    由调用方按 readOnlyTurn 关掉——这里只验证门函数的原行为，防止误删门槛。
        var okGateIntact258 = IntentNudge.EarlyReconHintFor(false, false, IntentNudge.EarlyReconThreshold) is not null
            && IntentNudge.ReconHintFor(false, false, ReconBudget.StepThreshold, 0) is not null;

        Console.WriteLine($"  只读请求识别: {(okRead258 ? "OK" : "FAIL")}");
        Console.WriteLine($"  显式「不要改」: {(okNegated258 ? "OK" : "FAIL")}");
        Console.WriteLine($"  改动请求不豁免: {(okWrite258 ? "OK" : "FAIL")}");
        Console.WriteLine($"  空消息不算只读: {(okEmpty258 ? "OK" : "FAIL")}");
        Console.WriteLine($"  提醒门函数未被改坏: {(okGateIntact258 ? "OK" : "FAIL")}");

        var ok258 = okRead258 && okNegated258 && okWrite258 && okEmpty258 && okGateIntact258;
        Console.WriteLine($"  【测试 3.258】{(ok258 ? "全部 OK" : "存在失败项")}\n");
    }
}
