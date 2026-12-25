using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent;
using SKAgent.Core;
using SKAgent.Plugins;
using SKAgent.Llm;
using ModelContextProtocol.Protocol;

// 离线用例：测试 3.107 – 3.128（由原 Program.cs 顶层语句原样搬入，执行顺序见 Program.cs）。
partial class Program
{
    static async Task Part06(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        // -----------------------------------------------------------------
        // 3.107 工具结果收尾统一（PersistToolResult：串行/并行共用，历史截断 + 会话原文）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.107】工具结果收尾统一（PersistToolResult）");

            var call = new FunctionCallContent("read_file", "FileSystemPlugin", "call_1",
                new ToolArguments { ["path"] = "big.txt" });
            var history = new ChatHistory();
            string? sessionText = null;
            var sessionError = false;

            // FunctionResultContent.ToChatMessage() 把结果放在 Items 里（Content 为 null），
            // 所以核对历史正文要从 Items 取 FunctionResultContent.Result。
            static string ResultText(ChatMessageContent m) =>
                m.Items.OfType<FunctionResultContent>().FirstOrDefault()?.Result?.ToString() ?? m.Content ?? "";

            // ① 大结果：历史只留头尾，会话文件保留完整原文（并行批次此前漏了这一步）
            var big = string.Join("\n", Enumerable.Range(1, 800).Select(i => $"L{i:D4}-" + new string('x', 40)));
            var omitted = AgentService.PersistToolResult(history, call, big, isError: false,
                (t, e) => { sessionText = t; sessionError = e; });

            var historyText = ResultText(history[^1]);
            var okBig = omitted > 0 && history.Count == 1
                && historyText.Contains("工具结果过长")
                && historyText.Length < big.Length
                && sessionText == big && !sessionError;
            Console.WriteLine($"  历史截断与会话原文: {(okBig ? "OK" : "FAIL")}");

            // ② 小结果：原文进历史不截断，isError 透传给会话写入，角色是 tool
            var small = "内容很短";
            var omittedSmall = AgentService.PersistToolResult(history, call, small, isError: true,
                (t, e) => { sessionText = t; sessionError = e; });
            var okSmall = omittedSmall == 0 && history.Count == 2
                && ResultText(history[^1]) == small && history[^1].Role == AuthorRole.Tool
                && sessionText == small && sessionError;
            Console.WriteLine($"  小结果原样与失败透传: {(okSmall ? "OK" : "FAIL")}");

            // ③ 空结果：照样写一条历史与会话记录，不抛异常
            var omittedEmpty = AgentService.PersistToolResult(history, call, null, isError: false,
                (t, e) => { sessionText = t; sessionError = e; });
            var okEmpty = omittedEmpty == 0 && history.Count == 3
                && sessionText is null && !sessionError;
            Console.WriteLine($"  空结果不崩: {(okEmpty ? "OK" : "FAIL")}");

            var okPersist = okBig && okSmall && okEmpty;
            Console.WriteLine($"  【测试 3.107】{(okPersist ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.108 工具循环内压缩与安全裁剪（FindMidTurnKeepFrom / SafeTrimCount）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.108】工具循环内压缩与安全裁剪");

            static ChatMessageContent CallMsg(string id)
            {
                var msg = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
                msg.Items.Add(new FunctionCallContent("read_file", "FileSystemPlugin", id,
                    new ToolArguments { ["path"] = $"{id}.txt" }));
                return msg;
            }

            static ChatMessageContent ToolMsg(string id, string text) =>
                new FunctionResultContent(
                    new FunctionCallContent("read_file", "FileSystemPlugin", id, new ToolArguments()),
                    text).ToChatMessage();

            // ① 中途压缩只保留当前这一步的调用链 + 其后的提示消息
            var midHist = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "系统"),
                new(AuthorRole.User, "生成模板"),
                CallMsg("c1"),
                ToolMsg("c1", "结果1"),
                CallMsg("c2"),
                ToolMsg("c2", "结果2"),
                new(AuthorRole.User, "⚠ 工具步数预算已用 26/50（52%）"),
            };
            var midKeep = AgentService.FindMidTurnKeepFrom(midHist);
            var okMid = midKeep == 4
                && !AgentService.IsToolResultMessage(midHist[midKeep])
                && midHist[midKeep].Items.OfType<FunctionCallContent>().Any();
            Console.WriteLine($"  中途裁剪点: 索引={midKeep}（期望4，且指向调用消息）: {(okMid ? "OK" : "FAIL")}");

            // ② 尾部没有提示消息时只留 [调用, 结果]
            var noHint = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "系统"),
                new(AuthorRole.User, "生成模板"),
                CallMsg("c1"),
                ToolMsg("c1", "结果1"),
            };
            var okNoHint = AgentService.FindMidTurnKeepFrom(noHint) == 2;
            Console.WriteLine($"  无提示消息时的裁剪点: {(okNoHint ? "OK" : "FAIL")}");

            // ③ 尾段没有工具结果（不在工具链上）→ 返回 1，调用方跳过压缩
            var noTool = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "系统"),
                new(AuthorRole.User, "你好"),
                new(AuthorRole.Assistant, "你好，有什么可以帮你？"),
            };
            var okNoTool = AgentService.FindMidTurnKeepFrom(noTool) == 1;
            Console.WriteLine($"  无工具链时返回1: {(okNoTool ? "OK" : "FAIL")}");

            // ④ 条数兜底裁剪不能落在工具结果上（否则新历史以孤儿 tool 消息开头 → 网关 400）
            var trimHist = new List<ChatMessageContent> { new(AuthorRole.System, "系统") };
            for (var i = 0; i < 12; i++)
            {
                trimHist.Add(CallMsg($"t{i}"));
                trimHist.Add(ToolMsg($"t{i}", "r"));
            }
            var naiveRemove = trimHist.Count - 10;              // 25 - 10 = 15 → 会切在工具结果上
            var safeRemove = AgentService.SafeTrimCount(trimHist, 10);
            var okTrim = safeRemove > 0
                && safeRemove < naiveRemove
                && !AgentService.IsToolResultMessage(trimHist[1 + safeRemove])
                && AgentService.SafeTrimCount(trimHist, 100) == 0;
            Console.WriteLine($"  安全条数裁剪: 直接删={naiveRemove} 安全删={safeRemove}: {(okTrim ? "OK" : "FAIL")}");

            // ⑤ 压缩后若保留侧以 assistant 开头，必须补一条 user 消息（网关要求助手前有用户消息，
            //    否则 [system, summary, assistant(tool_calls), tool] 会被判为非法请求，实测 400）
            var keepAssistant = new List<ChatMessageContent> { CallMsg("c1"), ToolMsg("c1", "结果") };
            var keepUser = new List<ChatMessageContent> { new(AuthorRole.User, "继续"), CallMsg("c1") };
            var okContinuation = AgentService.NeedsContinuationUserTurn(keepAssistant)
                && AgentService.NeedsContinuationUserTurn(new List<ChatMessageContent>())
                && !AgentService.NeedsContinuationUserTurn(keepUser)
                && AgentService.BuildContinuationPrompt("生成 4 个模板").Contains("生成 4 个模板")
                && AgentService.BuildContinuationPrompt(null).Contains("历史已压缩");
            Console.WriteLine($"  压缩后补 user 消息: {(okContinuation ? "OK" : "FAIL")}");

            // ⑥ 中途压缩的进度文案要标明发生在工具循环中，默认文案不受影响
            var midText = AgentService.CompactProgressText(12, 3, midTurn: true);
            var normalText = AgentService.CompactProgressText(12, 30);
            var okText = midText.Contains("工具循环中途") && midText.Contains("12 条早期消息")
                && !normalText.Contains("工具循环中途")
                && normalText.Contains("保留最近 30 条") && normalText.EndsWith(' ');
            Console.WriteLine($"  中途压缩文案与默认文案: {(okText ? "OK" : "FAIL")}");

            var okMidTurn = okMid && okNoHint && okNoTool && okTrim && okContinuation && okText;
            Console.WriteLine($"  【测试 3.108】{(okMidTurn ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.109 历史形状修复与请求自愈（HistorySanitizer + IsRequestRejected）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.109】历史形状修复与请求自愈");

            // ① 悬空调用 / 孤儿结果 / 空消息：都清掉，但同条消息里的正文要保留
            var h = new ChatHistory();
            h.Add(new ChatMessageContent(AuthorRole.System, "系统"));
            h.Add(new ChatMessageContent(AuthorRole.User, "做点事"));

            var okCall = new FunctionCallContent("read_file", "FileSystemPlugin", "ok1", new ToolArguments());
            var okCallMsg = new ChatMessageContent(AuthorRole.Assistant, "先看一下");
            okCallMsg.Items.Add(okCall);
            h.Add(okCallMsg);
            h.Add(new FunctionResultContent(okCall, "内容").ToChatMessage());

            var danglingMsg = new ChatMessageContent(AuthorRole.Assistant, "这句正文要保留");
            danglingMsg.Items.Add(new FunctionCallContent("read_file", "FileSystemPlugin", "dangling", new ToolArguments()));
            h.Add(danglingMsg);

            h.Add(new FunctionResultContent(
                new FunctionCallContent("read_file", "FileSystemPlugin", "ghost", new ToolArguments()), "孤儿结果").ToChatMessage());

            var onlyDangling = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
            onlyDangling.Items.Add(new FunctionCallContent("glob", "FileSystemPlugin", "d2", new ToolArguments()));
            h.Add(onlyDangling);

            var beforeCount = h.Count;
            var report = HistorySanitizer.Sanitize(h);
            // 注意：ChatMessageContent(role, text) 自带一个 TextContent 项，Items.Count 不是「调用数」，
            // 要按 FunctionCallContent 数判断。
            var okPair = report.DroppedCalls == 2 && report.DroppedResults == 1
                && report.DroppedMessages == 1 && report.InsertedUser == 0
                && h.Count == beforeCount - 1
                && !danglingMsg.Items.OfType<FunctionCallContent>().Any()
                && danglingMsg.Content == "这句正文要保留"            // 同条消息的正文要留下
                && okCallMsg.Items.OfType<FunctionCallContent>().Count() == 1; // 合法配对不动
            Console.WriteLine($"  悬空调用与孤儿结果: {(okPair ? "OK" : "FAIL")}（{report.Describe()}）");

            // ② 完整历史：不该有任何改动（Changed 为 false，调用方据此不把 400 当历史问题）
            var clean = new ChatHistory();
            clean.Add(new ChatMessageContent(AuthorRole.System, "系统"));
            clean.Add(new ChatMessageContent(AuthorRole.User, "你好"));
            var cleanCall = new FunctionCallContent("read_file", "FileSystemPlugin", "c1", new ToolArguments());
            var cleanMsg = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
            cleanMsg.Items.Add(cleanCall);
            clean.Add(cleanMsg);
            clean.Add(new FunctionResultContent(cleanCall, "好的").ToChatMessage());
            clean.Add(new ChatMessageContent(AuthorRole.Assistant, "完成"));
            var cleanReport = HistorySanitizer.Sanitize(clean);
            var okClean = !cleanReport.Changed && clean.Count == 5;
            Console.WriteLine($"  合法历史不动: {(okClean ? "OK" : "FAIL")}");

            // ③ 首个非系统消息是 assistant（截断后的典型形态）→ 补一条 user
            var h2 = new ChatHistory();
            h2.Add(new ChatMessageContent(AuthorRole.System, "系统"));
            h2.Add(new ChatMessageContent(AuthorRole.Assistant, "我先做了点事"));
            var r2 = HistorySanitizer.Sanitize(h2);
            var okInsert = r2.InsertedUser == 1 && h2.Count == 3
                && h2[1].Role == AuthorRole.User && h2[1].Content == HistorySanitizer.ContinuationPrompt
                && h2[2].Role == AuthorRole.Assistant;
            Console.WriteLine($"  补用户消息: {(okInsert ? "OK" : "FAIL")}");

            // ④ 只有系统提示（新会话）：不补 user，也不改任何东西
            var h3 = new ChatHistory { new ChatMessageContent(AuthorRole.System, "系统") };
            var r3 = HistorySanitizer.Sanitize(h3);
            var okSystemOnly = !r3.Changed && h3.Count == 1;
            Console.WriteLine($"  仅系统提示不补位: {(okSystemOnly ? "OK" : "FAIL")}");

            // ⑤ 400/422 才算「请求被拒」；5xx 属于暂时不可用（走备用模型），不能混
            var e400 = new HttpRequestException("bad", null, System.Net.HttpStatusCode.BadRequest);
            var e422 = new HttpRequestException("bad", null, (System.Net.HttpStatusCode)422);
            var e500 = new HttpRequestException("boom", null, System.Net.HttpStatusCode.InternalServerError);
            var okRejected = AgentService.IsRequestRejected(e400)
                && AgentService.IsRequestRejected(e422)
                && !AgentService.IsRequestRejected(e500)
                && !AgentService.IsRequestRejected(new InvalidOperationException("其它错误"))
                && !AgentService.IsRequestRejected(null);
            Console.WriteLine($"  请求被拒判定: {(okRejected ? "OK" : "FAIL")}");

            var okSanitizer = okPair && okClean && okInsert && okSystemOnly && okRejected;
            Console.WriteLine($"  【测试 3.109】{(okSanitizer ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.110 子代理上下文预算（ContextEstimator + PruneOldToolResults）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.110】子代理上下文预算与早期工具结果省略");

            // 构造 n 对「工具调用 + 工具结果」，每条结果 chars 个 ASCII 字符
            static ChatHistory BuildSubHistory(int pairs, int chars)
            {
                var h = new ChatHistory();
                h.Add(new ChatMessageContent(AuthorRole.System, "系统"));
                h.Add(new ChatMessageContent(AuthorRole.User, "任务"));
                for (var i = 0; i < pairs; i++)
                {
                    var call = new FunctionCallContent("read_file", "FileSystemPlugin", $"c{i}", new ToolArguments());
                    var assistant = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
                    assistant.Items.Add(call);
                    h.Add(assistant);
                    h.Add(new FunctionResultContent(call, new string('a', chars)).ToChatMessage());
                }
                return h;
            }

            // ① 估算口径：中文（非 ASCII）算 2、ASCII 算 1，null 为 0
            var okEstimate = ContextEstimator.Text("abc") == 3
                && ContextEstimator.Text("中文") == 4
                && ContextEstimator.Text(null) == 0
                && ContextEstimator.Message(new ChatMessageContent(AuthorRole.User, "ab中")) == 4;
            Console.WriteLine($"  估算口径: {(okEstimate ? "OK" : "FAIL")}");

            // ② 超预算：只压最早的，最近 2 条原样，消息数/调用数/结果数都不变（配对不破）
            var history = BuildSubHistory(5, 1000);
            var messagesBefore = history.Count;
            var callsBefore = history.SelectMany(m => m.Items).OfType<FunctionCallContent>().Count();
            var resultsBefore = history.SelectMany(m => m.Items).OfType<FunctionResultContent>().Count();
            var usedBefore = ContextEstimator.History(history);
            var pruned = SubagentService.PruneOldToolResults(history, 2500);
            var usedAfter = ContextEstimator.History(history);
            var results = history.SelectMany(m => m.Items).OfType<FunctionResultContent>().ToList();
            // 注意：保留开头 300 字符后单条只省 ~700 单位，候选被压完也未必正好回到预算内——
            // 断言「所有可压的都压了 + 用量确实下降」，而不是「一定降到预算以下」。
            var okPrune = pruned == resultsBefore - SubagentService.KeepRecentToolResults && usedAfter < usedBefore
                && history.Count == messagesBefore
                && history.SelectMany(m => m.Items).OfType<FunctionCallContent>().Count() == callsBefore
                && results.Count == resultsBefore
                && results.Take(results.Count - 2)
                    .All(r => (r.Result?.ToString() ?? "").StartsWith(SubagentService.PrunedMarkerPrefix))
                && results.TakeLast(2)
                    .All(r => !(r.Result?.ToString() ?? "").StartsWith(SubagentService.PrunedMarkerPrefix))
                && results.Select(r => r.CallId).SequenceEqual(Enumerable.Range(0, 5).Select(i => $"c{i}")); // 结果仍挂着原调用
            Console.WriteLine($"  超预算只压早期结果: {(okPrune ? "OK" : "FAIL")}（省略 {pruned} 条，{usedBefore}→{usedAfter}）");

            // ③ 幂等：再压一次不会重复计数（占位符本身不再被当作可压结果）
            var again = SubagentService.PruneOldToolResults(history, 2500);
            Console.WriteLine($"  重复压缩幂等: {(again == 0 ? "OK" : "FAIL")}");

            // ④ 未超预算：一个字都不动
            var under = BuildSubHistory(2, 100);
            var underBefore = ContextEstimator.History(under);
            var underPruned = SubagentService.PruneOldToolResults(under, 100_000);
            var okUnder = underPruned == 0 && ContextEstimator.History(under) == underBefore
                && under.SelectMany(m => m.Items).OfType<FunctionResultContent>()
                    .All(r => !(r.Result?.ToString() ?? "").StartsWith(SubagentService.PrunedMarkerPrefix));
            Console.WriteLine($"  未超预算不动: {(okUnder ? "OK" : "FAIL")}");

            // ⑤ 短结果不压（压了也没收益，还得留几十字符的占位符）
            var shortHistory = BuildSubHistory(5, 50);
            var okShort = SubagentService.PruneOldToolResults(shortHistory, 10) == 0;
            Console.WriteLine($"  短结果不压: {(okShort ? "OK" : "FAIL")}");

            // ⑥ 占位符说清原长与怎么拿回来，并保留开头（文件首行常在这里）
            var original = new string('x', 12345);
            var placeholder = SubagentService.BuildPrunedPlaceholder("read_file", original);
            var okPlaceholder = placeholder.StartsWith(SubagentService.PrunedMarkerPrefix)
                && placeholder.Contains("12345") && placeholder.Contains("read_file")
                && placeholder.Contains("重新调用")
                && placeholder.EndsWith(new string('x', SubagentService.PrunedHeadChars));
            Console.WriteLine($"  占位符文案: {(okPlaceholder ? "OK" : "FAIL")}");

            var okSubagentBudget = okEstimate && okPrune && again == 0 && okUnder && okShort && okPlaceholder;
            Console.WriteLine($"  【测试 3.110】{(okSubagentBudget ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.111 子代理可中断、超时可配置、超时保留阶段性成果
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.111】子代理取消令牌传递与超时抢救");

            // ① 绑定器会把 CancellationToken 参数从「模型可见参数」里剔除并注入 InvokeAsync 的令牌。
            //    这是子代理能被打断的前提：参数一旦进了 metadata，模型就会把它当成要填的参数。
            //    用「运行中取消」来验证令牌确实被注入到方法参数。
            var probeFn = ToolPlugin.FromObject(new CancelProbeTool(), "Probe")["probe"];
            using var probeCts = new CancellationTokenSource(100);
            var probeResult = await probeFn.InvokeAsync(new ToolArguments(), probeCts.Token);
            var okCtInjection = probeResult as string == "cancelled"
                && probeFn.Parameters.All(p =>
                    !p.Name.Contains("cancellationToken", StringComparison.OrdinalIgnoreCase));
            Console.WriteLine($"  取消令牌注入: {(okCtInjection ? "OK" : "FAIL")}");

            // ② 两个委派入口都把令牌声明为末位参数，且它不出现在工具元数据里
            //    （否则模型会被要求传 cancellationToken 这个根本不存在的参数）。
            var metaKernel = new ToolRegistry();
            var metaPlugin = ToolPlugin.FromObject(
                new SubagentPlugin(metaKernel, OfflineChat, () => null), "SubagentPlugin");
            var metaFns = metaPlugin;
            var metaSingle = metaFns.First(f => f.Name == "invoke_subagent");
            var metaParallel = metaFns.First(f => f.Name == "invoke_subagents");
            static bool NoTokenParam(ToolFunction f) =>
                f.Parameters.All(p => !p.Name.Contains("cancellationToken", StringComparison.OrdinalIgnoreCase));
            var okMeta = NoTokenParam(metaSingle) && NoTokenParam(metaParallel)
                && metaSingle.Parameters.Any(p => p.Name == "task")
                && metaSingle.Parameters.Any(p => p.Name == "maxSteps");
            Console.WriteLine($"  委派入口元数据: {(okMeta ? "OK" : "FAIL")}"
                + $"（invoke_subagent 参数: {string.Join(", ", metaSingle.Parameters.Select(p => p.Name))}）");

            // ③ 超时可配置并夹取：0/负数回落内置默认（300，与模型请求超时对齐），下限 10，上限 3600
            var okTimeout = SubagentPlugin.DefaultTimeoutSeconds == 300
                && new SubagentPlugin(metaKernel, OfflineChat, () => null, subagentTimeoutSeconds: 0).TimeoutSeconds == 300
                && new SubagentPlugin(metaKernel, OfflineChat, () => null, subagentTimeoutSeconds: -5).TimeoutSeconds == 300
                && new SubagentPlugin(metaKernel, OfflineChat, () => null, subagentTimeoutSeconds: 5).TimeoutSeconds == 10
                && new SubagentPlugin(metaKernel, OfflineChat, () => null, subagentTimeoutSeconds: 99999).TimeoutSeconds == 3600
                && new SubagentPlugin(metaKernel, OfflineChat, () => null, subagentTimeoutSeconds: 300).TimeoutSeconds == 300;
            Console.WriteLine($"  超时配置与夹取: {(okTimeout ? "OK" : "FAIL")}");

            // ④ 超时抢救：提示词要求只讲已验证事实、不许再调工具；结果带前缀让主代理识别这是「阶段性」
            var salvagePrompt = SubagentService.BuildSalvagePrompt();
            var okSalvage = SubagentService.SalvageTimeoutSeconds == 30
                && salvagePrompt.Contains("已经获得的信息")
                && salvagePrompt.Contains("不要凭印象")
                && SubagentService.FormatSalvagedText("结论") == SubagentService.SalvagePrefix + "\n结论";
            Console.WriteLine($"  超时抢救文案: {(okSalvage ? "OK" : "FAIL")}");

            var okSubagentInterrupt = okCtInjection && okMeta && okTimeout && okSalvage;
            Console.WriteLine($"  【测试 3.111】{(okSubagentInterrupt ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.112 文件工具路径语义（grep/glob 支持单文件 + 类型不对时如实提示）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.112】文件工具单文件检索与路径类型提示");

            var pathRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_PathSemantics");
            if (Directory.Exists(pathRoot))
                Directory.Delete(pathRoot, recursive: true);
            Directory.CreateDirectory(Path.Combine(pathRoot, "sub"));
            File.WriteAllText(Path.Combine(pathRoot, "a.cs"), "needle one\nclass A { }");
            File.WriteAllText(Path.Combine(pathRoot, "b.cs"), "needle two\nclass B { }");
            File.WriteAllText(Path.Combine(pathRoot, "sub", "c.cs"), "needle three");
            File.WriteAllText(Path.Combine(pathRoot, "data.json"), "{\"ContractInfo\":{\"LegalRep\":\"张三\"}}");
            // 二进制：前 8KB 内出现 NUL
            File.WriteAllBytes(Path.Combine(pathRoot, "blob.bin"),
                [.. Encoding.UTF8.GetBytes("needle"), 0, 1, 2, 3]);
            // 超过 grep 单文件上限 2MB
            File.WriteAllText(Path.Combine(pathRoot, "big.txt"), "needle\n" + new string('x', 2 * 1024 * 1024 + 16));

            var fsPath = new FileSystemPlugin(pathRoot, approveChanges: false);

            // ① grep 的 path 指向单个文件：只搜这一个，glob 不再参与过滤
            var p1 = fsPath.Grep("needle", path: "a.cs");
            var okGrepSingle = p1.Contains("a.cs:1:") && !p1.Contains("b.cs") && !p1.Contains("sub/c.cs");
            var p2 = fsPath.Grep("needle", path: "a.cs", glob: "*.zzz");
            var okGrepSingleIgnoreGlob = p2.Contains("a.cs:1:");
            Console.WriteLine($"  grep 单文件: 只搜目标={okGrepSingle} 忽略glob={okGrepSingleIgnoreGlob}");

            // ② 单文件过大 / 二进制要说明真实原因，而不是「未找到匹配」（那会让模型以为内容不存在）
            var p3 = fsPath.Grep("needle", path: "big.txt");
            var okGrepOversize = p3.Contains("过大") && p3.Contains("2MB") && !p3.StartsWith("未找到匹配");
            var p4 = fsPath.Grep("needle", path: "blob.bin");
            var okGrepBinary = p4.Contains("二进制文件") && !p4.StartsWith("未找到匹配");
            Console.WriteLine($"  grep 单文件异常: 过大={okGrepOversize} 二进制={okGrepBinary}");

            // ③ glob 的 path 也可以指向单个文件；文件不存在时给出「路径不存在」
            var p5 = fsPath.Glob("*.cs", path: "a.cs");
            var okGlobSingle = p5.Contains("\"count\": 1") && p5.Contains("a.cs") && !p5.Contains("b.cs");
            var p6 = fsPath.Glob("*.cs", path: "nope.cs");
            var okGlobSingleMissing = p6.Contains("路径不存在");
            Console.WriteLine($"  glob 单文件: 命中={okGlobSingle} 不存在={okGlobSingleMissing}");

            // ④ 要文件却给了目录：说明「路径是目录」并指向正确工具（此前一律报「文件不存在」，事实错误）
            var p7 = fsPath.ReadFile("sub");
            var p8 = fsPath.FileOutline("sub");
            var p9 = fsPath.ReadJsonPath("sub", "a.b");
            var p10 = fsPath.EditFile("sub", [new FileSystemPlugin.EditOperation { OldText = "x", NewText = "y" }]);
            var p11 = fsPath.DeleteFile("sub");
            var okDirNotFile = p7.StartsWith("路径是目录，不能当文件用")
                && p8.StartsWith("路径是目录，不能当文件用")
                && p9.StartsWith("路径是目录，不能当文件用")
                && p10.StartsWith("路径是目录，不能当文件用")
                && p11.StartsWith("路径是目录，不能当文件用")
                && p7.Contains("list_files");

            // ⑤ 要目录却给了文件：同理说明真实原因
            var p12 = fsPath.ListFiles("a.cs");
            var p13 = fsPath.RepoOverview("a.cs");
            var okFileNotDir = p12.StartsWith("路径是文件，不能当目录用")
                && p13.StartsWith("路径是文件，不能当目录用")
                && p12.Contains("read_file");
            Console.WriteLine($"  路径类型: 文件≠目录={okDirNotFile} 目录≠文件={okFileNotDir}");

            // ⑥ 真正不存在：文案带解析后的绝对路径，便于核对相对路径基准
            var p14 = fsPath.ReadFile("nope.txt");
            var okMissing = p14.StartsWith("路径不存在: nope.txt")
                && p14.Contains("相对路径以基础目录为基准")
                && p14.Contains(pathRoot);
            Console.WriteLine($"  路径不存在文案: {(okMissing ? "OK" : "FAIL")}");

            // ⑦ replace_in_files 的单文件 path 仍然只处理那一个文件
            fsPath.ReplaceInFiles("needle", "pin", path: "a.cs", dryRun: false);
            var afterA = File.ReadAllText(Path.Combine(pathRoot, "a.cs"));
            var afterB = File.ReadAllText(Path.Combine(pathRoot, "b.cs"));
            var okReplaceSingle = afterA.StartsWith("pin one") && afterB.StartsWith("needle two");
            Console.WriteLine($"  批量替换单文件: {(okReplaceSingle ? "OK" : "FAIL")}");

            // ⑧ 新文案要进 ToolFailure：否则 isError 仍是 false，/stats 统计不到
            var okPathFailure = ToolFailure.IsFailure("read_file", p7)
                && ToolFailure.IsFailure("list_files", p12)
                && ToolFailure.IsFailure("read_file", p14);
            Console.WriteLine($"  失败识别: {(okPathFailure ? "OK" : "FAIL")}");

            var okPathSemantics = okGrepSingle && okGrepSingleIgnoreGlob && okGrepOversize && okGrepBinary
                && okGlobSingle && okGlobSingleMissing && okDirNotFile && okFileNotDir
                && okMissing && okReplaceSingle && okPathFailure;
            Console.WriteLine($"  【测试 3.112】{(okPathSemantics ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.113 失败自助诊断（FailureHint）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.113】失败自助诊断提示（把常见报错翻译成下一步动作）");

            // ① Python 内联 -c 的引号被 shell 吃掉：必须指向「写成脚本文件」，而不是让它再试一次
            var pyFail = "退出码: 1\r\n错误输出:\n  File \"<string>\", line 1\n    \"import\n    ^\n"
                + "SyntaxError: unterminated string literal (detected at line 1)";
            var h1 = FailureHint.Suffix(pyFail);
            var okPython = h1 is not null && h1.StartsWith(FailureHint.Prefix) && h1.Contains("脚本文件") && h1.Contains("不要用 -c 内联");

            // ② 命令不存在：中文 cmd 与英文两种文案都要覆盖，并给出 where / py -3 的替代
            var h2 = FailureHint.For("退出码: 1\r\n错误输出:\n'python' 不是内部或外部命令，也不是可运行的程序");
            var h3 = FailureHint.For("'foo' is not recognized as an internal or external command,\r\noperable program or batch file.");
            var okMissingCmd = h2 is not null && h2.Contains("py -3") && h3 is not null && h3.Contains("where");

            // ③ cmd 路径引号问题
            var h4 = FailureHint.For("退出码: 1\r\n错误输出:\n文件名、目录名或卷标语法不正确。");
            var okQuoting = h4 is not null && h4.Contains("双引号");

            // ④ 超时必须同时给出 timeoutMs 与 background 两条出路（只说「请检查」没有用）
            var h5 = FailureHint.For("错误: 命令执行超时（30000ms），已终止进程树\n命令: py -3 run.py");
            var okTimeout = h5 is not null && h5.Contains("timeoutMs") && h5.Contains("background=true");

            // ⑤ 无匹配时不给建议（避免刷屏）；空白结果同样不产生建议
            var okNone = FailureHint.For("退出码: 0\n标准输出:\nhello") is null
                && FailureHint.Suffix(null) is null
                && FailureHint.Suffix("") is null;

            // ⑥ 一次只给一条：Python 那条同时含 File "<string>" 与 SyntaxError 两个标记
            var okSingle = h1 is not null
                && h1.IndexOf(FailureHint.Prefix, StringComparison.Ordinal)
                    == h1.LastIndexOf(FailureHint.Prefix, StringComparison.Ordinal);

            // ⑦ 与 ToolFailure 的分工：同一段文字，run_command 的结果算失败、read_file 读到不算
            var fakeOutput = "退出码: 1\r\n错误输出:\n文件名、目录名或卷标语法不正确。";
            var okWithFailure = ToolFailure.IsFailure("run_command", fakeOutput) && FailureHint.For(fakeOutput) is not null;
            var okContentNotFailure = !ToolFailure.IsFailure("read_file", "文件名、目录名或卷标语法不正确。");

            Console.WriteLine($"  规则命中: Python内联={okPython} 命令不存在={okMissingCmd} 路径引号={okQuoting} 超时={okTimeout}");
            Console.WriteLine($"  边界: 无匹配不提示={okNone} 只给一条={okSingle} 需先判失败={okWithFailure && okContentNotFailure}");

            var okFailureHint = okPython && okMissingCmd && okQuoting && okTimeout && okNone && okSingle
                && okWithFailure && okContentNotFailure;
            Console.WriteLine($"  【测试 3.113】{(okFailureHint ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.114 外部工具执行对齐（GBK 输出 / 超时尾部 / 取消令牌 / 输出上限）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.114】run_tool 输出编码、超时尾部与取消");

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var gbk = Encoding.GetEncoding(936);

            var toolRoot = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_ToolRun");
            if (Directory.Exists(toolRoot))
                Directory.Delete(toolRoot, recursive: true);
            var spill = Path.Combine(toolRoot, "tmp");
            var echoDir = Path.Combine(toolRoot, "echo-gbk");
            var slowDir = Path.Combine(toolRoot, "slow");
            var bigDir = Path.Combine(toolRoot, "big");
            Directory.CreateDirectory(echoDir);
            Directory.CreateDirectory(slowDir);
            Directory.CreateDirectory(bigDir);
            Directory.CreateDirectory(spill);

            // 批处理文件按 ANSI(936) 解析，echo 出来的就是 GBK 原始字节——正是中文 Windows 工具的真实输出形态。
            // 此前 run_tool 硬编码 StandardOutputEncoding=UTF8，这些字节会被解成 \uFFFD。
            File.WriteAllText(Path.Combine(echoDir, "echo.cmd"),
                "@echo off\r\nchcp 936>nul\r\necho 工具中文输出\r\n", gbk);
            File.WriteAllText(Path.Combine(slowDir, "slow.cmd"),
                "@echo off\r\nchcp 936>nul\r\necho 已开始处理\r\nping -n 30 127.0.0.1 >nul\r\n", gbk);
            File.WriteAllText(Path.Combine(bigDir, "big.cmd"),
                "@echo off\r\nfor /l %%i in (1,1,200) do @echo AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\r\n", gbk);

            File.WriteAllText(Path.Combine(toolRoot, "tools.json"),
                """
                {"version":1,"tools":[
                  {"name":"echo-gbk","type":"executable","entry":"echo.cmd","description":"GBK 输出"},
                  {"name":"slow","type":"executable","entry":"slow.cmd","description":"慢工具"},
                  {"name":"big","type":"executable","entry":"big.cmd","description":"大输出"}
                ]}
                """, new UTF8Encoding(false));

            var tools = new ToolRegistryPlugin(toolRoot, spill, maxOutputChars: 4096);

            // ① GBK 工具输出按原始字节读回，不再出现 \uFFFD 乱码
            var r1 = await tools.RunToolAsync("echo-gbk");
            var okGbk = r1.Contains("工具中文输出") && !r1.Contains('\uFFFD');

            // ② 超时要把已经产生的输出尾部还给模型 + 给日志路径（此前只回一句「超时」）
            var sw = Stopwatch.StartNew();
            var r2 = await tools.RunToolAsync("slow", timeoutMs: 1500);
            sw.Stop();
            var okToolTimeout = r2.Contains("工具执行超时") && r2.Contains("已开始处理")
                && r2.Contains("输出日志") && r2.Contains("最近输出（超时前）")
                && sw.Elapsed < TimeSpan.FromSeconds(15);

            // ③ 取消令牌能真正终止 run_tool（此前完全没有取消能力，只能等到 timeoutMs）
            using var cts1 = new CancellationTokenSource(800);
            sw.Restart();
            var r3 = await tools.RunToolAsync("slow", timeoutMs: 60000, cancellationToken: cts1.Token);
            sw.Stop();
            var okToolCancel = r3.Contains("已被用户中断") && r3.Contains("已开始处理")
                && sw.Elapsed < TimeSpan.FromSeconds(15);
            Console.WriteLine($"  工具结果: GBK 解码={okGbk} 超时尾部={okToolTimeout} 取消={okToolCancel}");

            // ④ run_command 同样能被 Ctrl+C 打断（长训练任务不再只能等 timeoutMs）
            // 用慢脚本文件而不是 ping -n 空转：后者已被 CommandRedirect 重定向到 wait_command（见 3.136）。
            var cmdPlugin = new CommandPlugin(toolRoot, spill);
            using var cts2 = new CancellationTokenSource(800);
            sw.Restart();
            var slowCmdPath = Path.Combine(slowDir, "slow.cmd");
            var r4 = await cmdPlugin.RunCommandAsync($"\"{slowCmdPath}\"",
                timeoutMs: 60000, cancellationToken: cts2.Token);
            sw.Stop();
            var okCmdCancel = r4.Contains("已被用户中断") && sw.Elapsed < TimeSpan.FromSeconds(15);
            Console.WriteLine($"  run_command 取消: {(okCmdCancel ? "OK" : "FAIL")}（用时 {sw.Elapsed.TotalSeconds:F1}s）");

            // ⑤ 取消令牌不进模型可见参数（否则模型会被要求传一个不存在的参数）
            var toolPluginObj = ToolPlugin.FromObject(
                new ToolRegistryPlugin(toolRoot, spill), "ToolRegistryPlugin");
            var cmdPluginObj = ToolPlugin.FromObject(
                new CommandPlugin(toolRoot, spill), "CommandPlugin");
            static bool NoTokenParam(ToolFunction f) =>
                f.Parameters.All(p => !p.Name.Contains("cancellationToken", StringComparison.OrdinalIgnoreCase));
            var runToolMeta = toolPluginObj.First(f => f.Name == "run_tool");
            var runCmdMeta = cmdPluginObj.First(f => f.Name == "run_command");
            var okMeta = NoTokenParam(runToolMeta) && NoTokenParam(runCmdMeta)
                && runToolMeta.Parameters.Any(p => p.Name == "timeoutMs")
                && runCmdMeta.Parameters.Any(p => p.Name == "background");

            // ⑥ 大输出截断 + 落盘：run_tool 此前把几十 KB 原样塞进上下文
            var r5 = await tools.RunToolAsync("big");
            const string spillHint = "完整输出已保存到: ";
            var idx = r5.IndexOf(spillHint, StringComparison.Ordinal);
            var spillPath = idx >= 0 ? r5[(idx + spillHint.Length)..].Split('（')[0].Trim() : "";
            var okLimit = r5.Length < 6000 && idx >= 0 && File.Exists(spillPath);
            Console.WriteLine($"  元数据与大输出: 令牌隐藏={okMeta} 截断落盘={okLimit}");

            // ⑦ 新文案要能被失败识别与自助诊断接住
            var okDiagnosis = ToolFailure.IsFailure("run_tool", r2)
                && FailureHint.For(r2) is { } tip && tip.Contains("timeoutMs")
                && ToolFailure.IsFailure("run_tool", r3);
            Console.WriteLine($"  失败识别与建议: {(okDiagnosis ? "OK" : "FAIL")}");

            var okToolRun = okGbk && okToolTimeout && okToolCancel && okCmdCancel
                && okMeta && okLimit && okDiagnosis;
            Console.WriteLine($"  【测试 3.114】{(okToolRun ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.115 可中断执行覆盖剩余工具（构建 / git / HTTP）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.115】run_build·git·web 的取消能力与进程执行器编码");

            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            var root115 = Path.Combine(Path.GetTempPath(), "SKAgent_E2E_Cancel115");
            if (Directory.Exists(root115))
                Directory.Delete(root115, recursive: true);
            var work115 = Path.Combine(root115, "work");
            var spill115 = Path.Combine(root115, "tmp");
            Directory.CreateDirectory(work115);
            Directory.CreateDirectory(spill115);

            // ① 结构断言：这些 ToolFunction 的最后一个参数必须是「有默认值的 CancellationToken」，
            //    否则 SK 注入的中断令牌根本传不进来，取消能力等于没接。
            static bool HasTokenParam(Type type, string method)
            {
                var m = type.GetMethod(method, BindingFlags.Public | BindingFlags.Instance);
                if (m is null) return false;
                var ps = m.GetParameters();
                return ps.Length > 0
                    && ps[^1].ParameterType == typeof(CancellationToken)
                    && ps[^1].HasDefaultValue;
            }
            var okSignature =
                HasTokenParam(typeof(BuildPlugin), "RunBuildAsync")
                && HasTokenParam(typeof(BuildPlugin), "RunTestsAsync")
                && HasTokenParam(typeof(BuildPlugin), "RunLintAsync")
                && HasTokenParam(typeof(GitPlugin), "GitStatus")
                && HasTokenParam(typeof(GitPlugin), "GitDiff")
                && HasTokenParam(typeof(GitPlugin), "GitLog")
                && HasTokenParam(typeof(GitPlugin), "GitShow")
                && HasTokenParam(typeof(WebPlugin), "HttpGetAsync")
                && HasTokenParam(typeof(WebPlugin), "HttpPostAsync")
                && HasTokenParam(typeof(WebPlugin), "WebFetchAsync")
                && HasTokenParam(typeof(WebPlugin), "WebSearchAsync");

            // ② 令牌不能出现在模型可见参数里（否则模型会被要求传一个它不该管的参数）
            static bool NoTokenParam115(ToolFunction f) =>
                f.Parameters.All(p => !p.Name.Contains("cancellationToken", StringComparison.OrdinalIgnoreCase));
            var meta115 = ToolPlugin.FromObject(new BuildPlugin(work115, spill115), "BuildPlugin")
                .Concat(ToolPlugin.FromObject(new GitPlugin(work115), "GitPlugin"))
                .Concat(ToolPlugin.FromObject(new WebPlugin(timeoutSeconds: 30), "WebPlugin"))
                .ToList();
            var okMeta115 = meta115.Count >= 11 && meta115.All(NoTokenParam115);
            Console.WriteLine($"  签名与元数据: 取消参数={okSignature} 令牌隐藏={okMeta115}（{meta115.Count} 个函数）");

            // ③ 进程执行器（git / gh 共用）：按原始字节读回并识别 GBK；已取消的令牌立刻终止进程树
            var gbkScript115 = Path.Combine(work115, "echo-gbk.cmd");
            File.WriteAllText(gbkScript115,
                "@echo off\r\nchcp 936>nul\r\necho 执行器中文输出\r\n", Encoding.GetEncoding(936));
            var rGbk115 = await ProcessRunner.RunAsync("cmd.exe", ["/c", gbkScript115], work115, 15_000);
            var okRunnerGbk = rGbk115.Stdout.Contains("执行器中文输出") && !rGbk115.Stdout.Contains('\uFFFD');

            using var cancelled115 = new CancellationTokenSource();
            cancelled115.Cancel();
            var sw115 = Stopwatch.StartNew();
            var rRunner115 = await ProcessRunner.RunAsync("cmd.exe", ["/c", "ping -n 30 127.0.0.1 >nul"], work115,
                60_000, cancellationToken: cancelled115.Token);
            sw115.Stop();
            var okRunnerCancel = rRunner115.Error is { } runnerError
                && runnerError.Contains("已被用户中断")
                && sw115.Elapsed < TimeSpan.FromSeconds(15);
            Console.WriteLine($"  进程执行器: GBK 解码={okRunnerGbk} 取消={okRunnerCancel}");

            // ④ git_* 不再只能干等 15 秒超时
            var gitRepo115 = Path.Combine(work115, "repo");
            Directory.CreateDirectory(gitRepo115);
            var git115 = new GitPlugin(gitRepo115);
            sw115.Restart();
            var rGit115 = await git115.GitStatus(cancelled115.Token);
            sw115.Stop();
            var okGitCancel = rGit115.Contains("已被用户中断") && sw115.Elapsed < TimeSpan.FromSeconds(15);

            // ⑤ run_build：最小 .NET 项目 + 已取消的令牌，必须立刻收手并如实说明（不是伪装成编译失败）
            var proj115 = Path.Combine(work115, "proj");
            Directory.CreateDirectory(proj115);
            File.WriteAllText(Path.Combine(proj115, "Mini.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>"
                + "<TargetFramework>net10.0</TargetFramework><OutputType>Library</OutputType>"
                + "</PropertyGroup></Project>", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(proj115, "A.cs"),
                "namespace Mini; public static class A { public static int X => 1; }", new UTF8Encoding(false));
            var build115 = new BuildPlugin(work115, spill115);
            sw115.Restart();
            var rBuild115 = await build115.RunBuildAsync(proj115, "Debug", timeoutMs: 120_000, cancellationToken: cancelled115.Token);
            sw115.Stop();
            var okBuildCancel = rBuild115.Contains("构建已中断")
                && rBuild115.Contains("已被用户中断（Ctrl+C）")
                && sw115.Elapsed < TimeSpan.FromSeconds(20);
            Console.WriteLine($"  git 取消: {(okGitCancel ? "OK" : "FAIL")}；构建取消: {(okBuildCancel ? "OK" : "FAIL")}（{sw115.Elapsed.TotalSeconds:F1}s）");

            // ⑥ web：慢响应也能被 Ctrl+C 打断（此前用独立超时令牌，取消完全无效，只能等到 30s/300s）
            var listener115 = new TcpListener(IPAddress.Loopback, 0);
            listener115.Start();
            var port115 = ((IPEndPoint)listener115.LocalEndpoint).Port;
            using var serverCts115 = new CancellationTokenSource();
            var server115 = Task.Run(async () =>
            {
                while (!serverCts115.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await listener115.AcceptTcpClientAsync(serverCts115.Token); }
                    catch { break; }
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var c = client;
                            using var stream = c.GetStream();
                            var head = new List<byte>();
                            var one = new byte[1];
                            while (head.Count < 8192)
                            {
                                if (await stream.ReadAsync(one, serverCts115.Token) == 0) return;
                                head.Add(one[0]);
                                if (head.Count >= 4 && head[^4] == 13 && head[^3] == 10 && head[^2] == 13 && head[^1] == 10)
                                    break;
                            }
                            // 故意慢：客户端不等 10 秒就说明取消生效了
                            await Task.Delay(10_000, serverCts115.Token);
                            var payload = Encoding.UTF8.GetBytes("late");
                            var header = Encoding.ASCII.GetBytes(
                                $"HTTP/1.1 200 OK\r\nContent-Type: text/plain; charset=utf-8\r\n"
                                + $"Content-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                            await stream.WriteAsync(header, serverCts115.Token);
                            await stream.WriteAsync(payload, serverCts115.Token);
                            await stream.FlushAsync(serverCts115.Token);
                        }
                        catch { /* 取消/断开都正常 */ }
                    });
                }
            });

            try
            {
                var web115 = new WebPlugin(timeoutSeconds: 30);
                var slowUrl115 = $"http://127.0.0.1:{port115}/slow";

                using var webCts1 = new CancellationTokenSource(800);
                sw115.Restart();
                var rFetch115 = await web115.WebFetchAsync(slowUrl115, cancellationToken: webCts1.Token);
                var fetchElapsed = sw115.Elapsed;

                using var webCts2 = new CancellationTokenSource(800);
                sw115.Restart();
                var rGet115 = await web115.HttpGetAsync(slowUrl115, cancellationToken: webCts2.Token);
                var getElapsed = sw115.Elapsed;

                var okWebCancel = rFetch115.Contains("抓取已中断") && rGet115.Contains("请求已中断")
                    && fetchElapsed < TimeSpan.FromSeconds(10) && getElapsed < TimeSpan.FromSeconds(10)
                    // 「中断」不是失败：不该被 ToolFailure 记成 isError
                    && !ToolFailure.IsFailure("web_fetch", rFetch115)
                    && !ToolFailure.IsFailure("http_get", rGet115);
                Console.WriteLine($"  web 取消: {(okWebCancel ? "OK" : "FAIL")}"
                    + $"（{fetchElapsed.TotalSeconds:F1}s / {getElapsed.TotalSeconds:F1}s）");

                var okCancel115 = okSignature && okMeta115 && okRunnerGbk && okRunnerCancel
                    && okGitCancel && okBuildCancel && okWebCancel;
                Console.WriteLine($"  【测试 3.115】{(okCancel115 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { serverCts115.Cancel(); } catch { /* 忽略 */ }
                try { listener115.Stop(); } catch { /* 忽略 */ }
                try { await Task.WhenAny(server115, Task.Delay(2000)); } catch { /* 忽略 */ }
                try { Directory.Delete(root115, recursive: true); } catch { /* 清理失败不影响结论 */ }
            }
        }

        // -----------------------------------------------------------------
        // 3.116 上下文超窗自愈（IsContextOverflow + DropOldestForOverflow）
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.116】上下文超窗识别与兜底裁剪");

            // ① 识别：明确锚点命中（不同网关文案 / 嵌套异常），普通 400 与其它错误不误判
            var overflowCases = new (string? Text, bool Expected)[]
            {
                ("Error code: 400 - context_length_exceeded", true),
                ("This model's maximum context length is 8192 tokens", true),
                ("please reduce the length of the messages", true),
                ("prompt is too long: 210000 tokens", true),
                ("上下文长度超出模型上限", true),
                ("Error code: 400 - invalid_request_error: bad temperature", false),
                ("rate limit exceeded", false),
                (null, false),
            };
            var okOverflowDetect = overflowCases.All(c =>
                AgentService.IsContextOverflow(c.Text is null ? null : new Exception(c.Text)) == c.Expected);
            var okOverflowNested = AgentService.IsContextOverflow(
                new Exception("outer", new Exception("context_length_exceeded")));
            Console.WriteLine($"  超窗识别: {(okOverflowDetect && okOverflowNested ? "OK" : "FAIL")}");

            // ② 兜底裁剪：丢最旧、保留系统提示，且不把「调用/结果」拆散
            static ChatHistory BuildOverflowHistory(int pairs, int chars = 1000)
            {
                var h = new ChatHistory();
                h.Add(new ChatMessageContent(AuthorRole.System, "系统"));
                h.Add(new ChatMessageContent(AuthorRole.User, "原始任务"));
                for (var i = 0; i < pairs; i++)
                {
                    var call = new FunctionCallContent("read_file", "FileSystemPlugin", $"c{i}", new ToolArguments());
                    var assistant = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
                    assistant.Items.Add(call);
                    h.Add(assistant);
                    h.Add(new FunctionResultContent(call, new string('a', chars)).ToChatMessage());
                }
                return h;
            }

            var dropHistory = BuildOverflowHistory(6);
            var dropBefore = dropHistory.Count;
            var dropped = AgentService.DropOldestForOverflow(dropHistory, keepLast: 2);
            var keptCalls = dropHistory.SelectMany(m => m.Items).OfType<FunctionCallContent>()
                .Select(c => c.Id ?? "").ToHashSet();
            var keptResults = dropHistory.SelectMany(m => m.Items).OfType<FunctionResultContent>().ToList();
            // 保留侧不以 user 开头时会补一条说明消息，所以条数可能比「原数 − 丢弃数」多 1。
            var expectedCount = dropBefore - dropped;
            var okDrop = dropped > 0
                && dropHistory[0].Role == AuthorRole.System
                && (dropHistory.Count == expectedCount || dropHistory.Count == expectedCount + 1)
                && !AgentService.IsToolResultMessage(dropHistory[1])     // 不以孤儿工具结果开头
                && dropHistory[1].Role == AuthorRole.User                // 保留侧必须有 user
                && keptResults.All(r => keptCalls.Contains(r.CallId ?? ""))
                && keptResults.Count == keptCalls.Count;                 // 调用与结果一一对应
            Console.WriteLine($"  兜底裁剪: {(okDrop ? "OK" : "FAIL")}（丢 {dropped} 条，剩 {dropHistory.Count} 条）");

            // ③ 尾部全是工具结果：退回 AdjustCutToSafePoint（并上发起调用的 assistant），配对仍完整
            var tailHistory = new ChatHistory();
            tailHistory.Add(new ChatMessageContent(AuthorRole.System, "系统"));
            tailHistory.Add(new ChatMessageContent(AuthorRole.User, "任务"));
            var tailCall = new FunctionCallContent("read_file", "FileSystemPlugin", "t0", new ToolArguments());
            var tailAssistant = new ChatMessageContent(AuthorRole.Assistant, string.Empty);
            tailAssistant.Items.Add(tailCall);
            tailHistory.Add(tailAssistant);
            tailHistory.Add(new FunctionResultContent(tailCall, "结果").ToChatMessage());
            var tailDropped = AgentService.DropOldestForOverflow(tailHistory, keepLast: 1);
            var okTail = tailDropped == 1
                && tailHistory[0].Role == AuthorRole.System
                && tailHistory[1].Role == AuthorRole.User
                && tailHistory.SelectMany(m => m.Items).OfType<FunctionCallContent>().Count() == 1
                && tailHistory.SelectMany(m => m.Items).OfType<FunctionResultContent>().Count() == 1;
            Console.WriteLine($"  尾部全为工具结果: {(okTail ? "OK" : "FAIL")}");

            // ④ 历史太短：一条都不动
            var shortHistory116 = new ChatHistory();
            shortHistory116.Add(new ChatMessageContent(AuthorRole.System, "系统"));
            shortHistory116.Add(new ChatMessageContent(AuthorRole.User, "任务"));
            var okShort116 = AgentService.DropOldestForOverflow(shortHistory116, keepLast: 4) == 0
                && shortHistory116.Count == 2;
            Console.WriteLine($"  历史太短不动: {(okShort116 ? "OK" : "FAIL")}");

            // ⑤ 超窗兜底口径 keepRecent=0：连最近一条工具结果也压（窗口已满，宁可让模型重新调用）
            var emergency = BuildOverflowHistory(3);
            var emergencyPruned = SubagentService.PruneOldToolResults(emergency, 0, keepRecent: 0);
            var emergencyResults = emergency.SelectMany(m => m.Items).OfType<FunctionResultContent>().ToList();
            var okEmergencyPrune = emergencyPruned == 3
                && emergencyResults.All(r => (r.Result?.ToString() ?? "").StartsWith(SubagentService.PrunedMarkerPrefix))
                && emergency.SelectMany(m => m.Items).OfType<FunctionCallContent>().Count() == 3;
            Console.WriteLine($"  超窗全压: {(okEmergencyPrune ? "OK" : "FAIL")}（{emergencyPruned} 条）");

            // ⑥ 常规口径不变：默认仍保留最近 2 条
            var normal = BuildOverflowHistory(3);
            var normalPruned = SubagentService.PruneOldToolResults(normal, 0);
            var normalResults = normal.SelectMany(m => m.Items).OfType<FunctionResultContent>().ToList();
            var okNormalKeep = normalPruned == 1
                && (normalResults[0].Result?.ToString() ?? "").StartsWith(SubagentService.PrunedMarkerPrefix)
                && normalResults.Skip(1).All(r => !(r.Result?.ToString() ?? "").StartsWith(SubagentService.PrunedMarkerPrefix));
            Console.WriteLine($"  常规保留最近 2 条: {(okNormalKeep ? "OK" : "FAIL")}");

            var okOverflow = okOverflowDetect && okOverflowNested && okDrop && okTail && okShort116
                && okEmergencyPrune && okNormalKeep;
            Console.WriteLine($"  【测试 3.116】{(okOverflow ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.117 输出截断（finish_reason=length）识别与续写处置
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.117】输出截断识别与续写处置");

            // ① 流式拼装把 finish_reason 落到消息的强类型属性上（只在末块出现；从头到尾没有为 null）。
            //    线上解析由 3.234 的假网关回放覆盖，这里只核对拼装口径。
            static string? Finish(params StreamingUpdate[] updates)
            {
                var builder = new StreamedMessageBuilder();
                foreach (var u in updates) builder.Add(u);
                return builder.Build().FinishReason;
            }
            var okFinishReason =
                Finish(new StreamingUpdate { TextDelta = "a" }, new StreamingUpdate { FinishReason = "length" }) == "length"
                && Finish(new StreamingUpdate { TextDelta = "a", FinishReason = "stop" }) == "stop"
                && Finish(new StreamingUpdate { TextDelta = "a" }) is null
                && Finish() is null;
            Console.WriteLine($"  finish_reason 提取: {(okFinishReason ? "OK" : "FAIL")}");

            // ② 截断标记：各家写法都认，正常结束不误判
            var okIsTruncated =
                OutputTruncation.IsTruncated("length")
                && OutputTruncation.IsTruncated("max_tokens")
                && OutputTruncation.IsTruncated("MAX_TOKENS")
                && OutputTruncation.IsTruncated("max-tokens")
                && OutputTruncation.IsTruncated("max_output_tokens")
                && OutputTruncation.IsTruncated("token_limit")
                && !OutputTruncation.IsTruncated("stop")
                && !OutputTruncation.IsTruncated("tool_calls")
                && !OutputTruncation.IsTruncated("content_filter")
                && !OutputTruncation.IsTruncated("")
                && !OutputTruncation.IsTruncated(null);
            Console.WriteLine($"  截断标记判定: {(okIsTruncated ? "OK" : "FAIL")}");

            // ③ 归一化：只留字母数字并小写
            var okNormalize = OutputTruncation.Normalize("Max-Tokens!_x") == "maxtokensx"
                              && OutputTruncation.Normalize("***") == "";
            Console.WriteLine($"  归一化: {(okNormalize ? "OK" : "FAIL")}");

            // ④ 处置决策：未截断不动 / 工具调用只提醒 / 纯文本续写两次后交付
            var okDecide =
                OutputTruncation.Decide("stop", false, 0) == TruncationAction.None
                && OutputTruncation.Decide(null, false, 0) == TruncationAction.None
                && OutputTruncation.Decide("length", true, 0) == TruncationAction.WarnToolArgs
                && OutputTruncation.Decide("max_tokens", true, 2) == TruncationAction.WarnToolArgs
                && OutputTruncation.Decide("length", false, 0) == TruncationAction.Continue
                && OutputTruncation.Decide("length", false, 1) == TruncationAction.Continue
                && OutputTruncation.Decide("length", false, 2) == TruncationAction.DeliverWithWarning
                && OutputTruncation.Decide("length", false, 3) == TruncationAction.DeliverWithWarning
                && OutputTruncation.Decide("length", false, 0, maxContinuations: 0) == TruncationAction.DeliverWithWarning;
            Console.WriteLine($"  处置决策: {(okDecide ? "OK" : "FAIL")}");

            // ⑤ 文案：续写要求「从断点继续」，交付提示「可能不完整」，工具提醒「参数可能不完整」
            var continueNotice = OutputTruncation.ContinueNotice("length", 1, 2);
            var deliverNotice = OutputTruncation.DeliverNotice(2);
            var toolNotice = OutputTruncation.ToolArgsNotice("length");
            var okNotices =
                continueNotice.Contains("被截断") && continueNotice.Contains("1/2")
                && deliverNotice.Contains("可能不完整")
                && toolNotice.Contains("参数可能不完整")
                && OutputTruncation.ContinuePrompt.Contains("从断点继续")
                && OutputTruncation.ContinuePrompt.Contains("不要重复");
            Console.WriteLine($"  提示文案: {(okNotices ? "OK" : "FAIL")}");

            var okTruncation117 = okFinishReason && okIsTruncated && okNormalize && okDecide && okNotices;
            Console.WriteLine($"  【测试 3.117】{(okTruncation117 ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.118 助手旁白（工具调用前的说明）显示与落盘
        // -----------------------------------------------------------------
        if (!onlyChat)
        {
            Console.WriteLine("【测试 3.118】助手旁白（工具调用前的说明）显示与落盘");

            var narrationLines = new[]
            {
                "{\"role\":\"user\",\"ts\":\"2026-10-27T10:00:00\",\"content\":\"看看目录\"}",
                "{\"role\":\"assistant\",\"ts\":\"2026-10-27T10:00:03\",\"content\":\"我先看一下目录结构。\",\"partial\":true}",
                "{\"role\":\"tool_call\",\"ts\":\"2026-10-27T10:00:04\",\"plugin\":\"FileSystemPlugin\",\"function\":\"repo_overview\",\"arguments\":{}}",
                "{\"role\":\"tool_result\",\"ts\":\"2026-10-27T10:00:05\",\"plugin\":\"FileSystemPlugin\",\"function\":\"repo_overview\",\"result\":\"...\"}",
                "{\"role\":\"assistant\",\"ts\":\"2026-10-27T10:00:09\",\"content\":\"目录里有 4 个文件。\"}",
                "{\"role\":\"usage\",\"ts\":\"2026-10-27T10:00:10\",\"model\":\"m\",\"prompt\":10,\"completion\":5,\"requests\":1}",
            };

            // ① 统计口径：旁白是同一轮里的过程说明，不算一轮、也不算一条助手消息
            var narrationTurns = UsageStats.ScanSession("s", narrationLines);
            var narrationStats = SessionStats.ScanSession("s", narrationLines);
            var okNarrationCounts = narrationTurns is { Turns: 1 }
                && narrationStats is { AssistantMessages: 1, UserMessages: 1, ToolCalls: 1 };
            Console.WriteLine($"  旁白不计入轮数与消息数: {(okNarrationCounts ? "OK" : "FAIL")}");

            // ② 导出：旁白单独标注，且排在它引发的工具调用之前（"先说后做"的顺序不能乱）
            var narrationMd = SessionExporter.RenderMarkdown(
                narrationLines, "s", new DateTime(2026, 10, 27, 12, 0, 0));
            var narrationPos = narrationMd.IndexOf("## 助手（过程说明）", StringComparison.Ordinal);
            var finalPos = narrationMd.IndexOf("## 助手 `10:00:09`", StringComparison.Ordinal);
            var toolPos = narrationMd.IndexOf("### 工具调用", StringComparison.Ordinal);
            var okNarrationExport = narrationPos >= 0 && finalPos > narrationPos
                && toolPos > narrationPos
                && narrationMd.Contains("我先看一下目录结构。");
            Console.WriteLine($"  导出区分过程说明与最终回答: {(okNarrationExport ? "OK" : "FAIL")}");

            // ③ 检索：旁白里的关键词也能搜到（否则回看时"当时那句判断"就消失了）
            var narrationHits = SessionSearch.SearchLines("s", narrationLines, "目录结构");
            var okNarrationSearch = narrationHits.Count == 1
                && narrationHits[0].Role == "assistant"
                && narrationHits[0].Text.Contains("我先看一下目录结构");
            Console.WriteLine($"  旁白可被 /search 检索: {(okNarrationSearch ? "OK" : "FAIL")}");

            // ④ 落盘形状：partial 只在过程说明行出现，最终回答保持旧格式（旧会话文件与新文件一致）
            var narrationDir = Path.Combine(Path.GetTempPath(), "skagent-narration-" + Guid.NewGuid().ToString("N"));
            var okNarrationRow = false;
            try
            {
                var narrStore = new SessionStore(narrationDir);
                narrStore.AppendAssistant("我先看一下目录结构。", partial: true);
                narrStore.AppendAssistant("目录里有 4 个文件。");
                var rawLines = narrStore.LoadRawLines();

                // 会话 JSON 默认转义中文（\\uXXXX），所以用 JSON 解析核对内容，不用原始字符串比对。
                var contents = new List<(string Content, bool Partial)>();
                foreach (var line in rawLines)
                {
                    using var doc = JsonDocument.Parse(line);
                    contents.Add((
                        doc.RootElement.TryGetProperty("content", out var cv) ? cv.GetString() ?? "" : "",
                        doc.RootElement.TryGetProperty("partial", out var pv) && pv.ValueKind == JsonValueKind.True));
                }

                okNarrationRow = contents.Count == 2
                    && contents[0] == ("我先看一下目录结构。", true)
                    && contents[1] == ("目录里有 4 个文件。", false);
                if (!okNarrationRow)
                    foreach (var c in contents)
                        Console.WriteLine($"    · partial={c.Partial} content={c.Content}");
            }
            finally
            {
                try { if (Directory.Exists(narrationDir)) Directory.Delete(narrationDir, true); } catch { }
            }
            Console.WriteLine($"  会话行形状（partial 仅过程说明）: {(okNarrationRow ? "OK" : "FAIL")}");

            var okNarration118 = okNarrationCounts && okNarrationExport && okNarrationSearch && okNarrationRow;
            Console.WriteLine($"  【测试 3.118】{(okNarration118 ? "全部 OK" : "存在失败项")}\n");

            // -----------------------------------------------------------------
            // 3.119 压缩时的「最近用户指令」不被系统注入消息污染
            //      真实会话里压缩摘要头部出现过两层「继续执行下面的任务（历史已压缩…）」，
            //      真实指令被挤到最后；根因是压缩自己注入的续跑提示被当成用户说的话。
            // -----------------------------------------------------------------
            Console.WriteLine("【测试 3.119】压缩的「最近用户指令」不被系统注入消息污染");

            // ① 八类系统注入全部识别为「非用户指令」，真实指令不受影响
            var injectedSamples = new[]
            {
                "（上一轮你没有输出任何内容。请基于当前任务直接给出答复：若需要操作工具就直接调用，否则用文字作答，不要留空。）",
                "你已接近本会话允许的最大工具调用次数。请立即基于已有信息给出最终结论，不要调用任何工具。",
                AgentService.BuildContinuationPrompt("生成 4 个模板"),
                AgentService.BuildContinuationPrompt(null),
                "（上下文窗口已满，早期历史已裁剪。请基于现有信息继续当前任务。）",
                HistorySanitizer.ContinuationPrompt,
                OutputTruncation.ContinuePrompt,
                StepBudget.Format(50, 26, urgent: false),
            };
            var injHistory = new List<ChatMessageContent> { new(AuthorRole.User, "生成 4 个模板") };
            injHistory.AddRange(injectedSamples.Select(t => new ChatMessageContent(AuthorRole.User, t)));
            var okInjPending = injectedSamples.All(AgentService.IsInjectedPrompt)
                && AgentService.ExtractPendingTask(injHistory) == "生成 4 个模板";
            Console.WriteLine($"  八类注入都不算用户指令: {(okInjPending ? "OK" : "FAIL")}");

            // ② 嵌套的续跑提示不会把真实指令挤掉（复现真实会话的污染形态）
            var nestedPrompt = AgentService.BuildContinuationPrompt(
                AgentService.BuildContinuationPrompt("开始"));
            var nestedHistory = new List<ChatMessageContent>
            {
                new(AuthorRole.User, "开始"),
                new(AuthorRole.User, nestedPrompt),
            };
            var okNestedPrompt = AgentService.ExtractPendingTask(nestedHistory) == "开始";
            Console.WriteLine($"  嵌套续跑提示不累积: {(okNestedPrompt ? "OK" : "FAIL")}");

            // ③ 元数据标记优先：文案看不出是注入的也能识别（新增注入点忘了补文案时兜底）
            var marked = AgentService.InjectedUserMessage("继续吧");
            var markedHistory = new List<ChatMessageContent>
            {
                new(AuthorRole.User, "原始任务"),
                marked,
            };
            var okInjectedFlag = marked.Role == AuthorRole.User
                && AgentService.IsInjectedPrompt(marked)
                && AgentService.ExtractPendingTask(markedHistory) == "原始任务";
            Console.WriteLine($"  元数据标记识别注入: {(okInjectedFlag ? "OK" : "FAIL")}");

            // ④ FindActiveInstructionIndex 同样跳过注入消息，保留的「活跃指令」才是用户真说的那句
            var actMessages = new List<ChatMessageContent>
            {
                new(AuthorRole.System, "sys"),
                new(AuthorRole.User, "统计日志里的错误数"),
                new(AuthorRole.Assistant, "好的"),
                AgentService.InjectedUserMessage(StepBudget.Format(50, 26, urgent: false)),
            };
            var okActiveIndex = AgentService.FindActiveInstructionIndex(actMessages, actMessages.Count, limit: 10) == 1;
            Console.WriteLine($"  活跃指令下标跳过注入: {(okActiveIndex ? "OK" : "FAIL")}");

            var okInjected119 = okInjPending && okNestedPrompt && okInjectedFlag && okActiveIndex;
            Console.WriteLine($"  【测试 3.119】{(okInjected119 ? "全部 OK" : "存在失败项")}\n");

            // -----------------------------------------------------------------
            // 3.120 子进程输出的无 BOM UTF-16 与 ANSI 转义
            //      真实会话里 onnxruntime 的 stderr 是 UTF-16LE（无 BOM），被当成 UTF-8 解出 500+ 个 NUL，
            //      模型看到的是 "[ 1 ; 3 1 m 2 0 2 6 …"，错误信息完全不可读；同一批结果里还带着 \x1b[1;31m。
            // -----------------------------------------------------------------
            Console.WriteLine("【测试 3.120】子进程输出的无 BOM UTF-16 与 ANSI 转义");

            const string u16Text = "错误: 无法加载 abc.dll\r\n第二行 ok";
            var leBytes = new UnicodeEncoding(bigEndian: false, byteOrderMark: false).GetBytes(u16Text);
            var (leText, leEnc) = FileSystemPlugin.DecodeWithEncoding(leBytes);
            var okUtf16Le = leText == u16Text
                && !leText.Contains('\0')
                && leEnc.CodePage == Encoding.Unicode.CodePage
                && leEnc.GetPreamble().Length == 0;
            Console.WriteLine($"  UTF-16LE 无 BOM 正确解码: {(okUtf16Le ? "OK" : "FAIL")}");

            var beBytes = new UnicodeEncoding(bigEndian: true, byteOrderMark: false).GetBytes(u16Text);
            var (beText, beEnc) = FileSystemPlugin.DecodeWithEncoding(beBytes);
            var okUtf16Be = beText == u16Text
                && !beText.Contains('\0')
                && beEnc.CodePage == Encoding.BigEndianUnicode.CodePage
                && beEnc.GetPreamble().Length == 0;
            Console.WriteLine($"  UTF-16BE 无 BOM 正确解码: {(okUtf16Be ? "OK" : "FAIL")}");

            // 带 BOM 的仍走原有 BOM 分支（写回保留 BOM）
            var leBomEnc = new UnicodeEncoding(bigEndian: false, byteOrderMark: true);
            // GetBytes 不含 BOM，必须手工拼上 Preamble 才叫「带 BOM 的文件」
            var leBom = leBomEnc.GetPreamble().Concat(leBomEnc.GetBytes(u16Text)).ToArray();
            var (leBomText, leBomDecodedEnc) = FileSystemPlugin.DecodeWithEncoding(leBom);
            var okUtf16Bom = leBomText == u16Text && leBomDecodedEnc.GetPreamble().Length == 2;
            Console.WriteLine($"  UTF-16 带 BOM 仍保留 BOM 编码: {(okUtf16Bom ? "OK" : "FAIL")}");

            // 正常 UTF-8 / GBK 不被误判（回归）
            var utf8Text = "中文测试 abc\r\n";
            var (u8Text, u8Enc) = FileSystemPlugin.DecodeWithEncoding(Encoding.UTF8.GetBytes(utf8Text));
            var (gbkText, gbkEnc) = FileSystemPlugin.DecodeWithEncoding(Encoding.GetEncoding(936).GetBytes("中文测试 abc"));
            var okNoFalsePositive = u8Text == utf8Text && u8Enc.CodePage == 65001
                && gbkText == "中文测试 abc" && gbkEnc.CodePage == 936;
            Console.WriteLine($"  正常 UTF-8 / GBK 不误判: {(okNoFalsePositive ? "OK" : "FAIL")}");

            // 二进制（奇偶位都有 NUL 或解码后全是控制字符）不被当成 UTF-16
            var mixedNul = new byte[] { 0x00, 0x01, 0x00, 0x02, 0x00, 0x03, 0x00, 0x04, 0x05, 0x06 };
            var controlOnly = new byte[] { 0x01, 0x00, 0x02, 0x00, 0x03, 0x00, 0x04, 0x00 };
            var okBinaryRejected = !FileSystemPlugin.TryDetectUtf16NoBom(mixedNul, out _)
                && !FileSystemPlugin.TryDetectUtf16NoBom(controlOnly, out _)
                && !FileSystemPlugin.TryDetectUtf16NoBom(new byte[] { 0x41, 0x00, 0x42 }, out _);
            Console.WriteLine($"  二进制与过短样本不误判: {(okBinaryRejected ? "OK" : "FAIL")}");

            // ANSI 转义序列剥除（CSI 颜色 / OSC 标题），正文原样保留
            var ansiInput = "\x1b[1;31mERROR\x1b[0m: boom\r\n\x1b]0;窗口标题\x07结尾";
            var ansiOut = CommandPlugin.StripAnsi(ansiInput);
            var okStripAnsi = ansiOut == "ERROR: boom\r\n结尾"
                && CommandPlugin.StripAnsi("纯文本") == "纯文本"
                && CommandPlugin.StripAnsi("") == "";
            Console.WriteLine($"  ANSI 转义序列剥除: {(okStripAnsi ? "OK" : "FAIL")}");

            var okEncoding120 = okUtf16Le && okUtf16Be && okUtf16Bom && okNoFalsePositive
                && okBinaryRejected && okStripAnsi;
            Console.WriteLine($"  【测试 3.120】{(okEncoding120 ? "全部 OK" : "存在失败项")}\n");

            // -----------------------------------------------------------------
            // 3.121 运行时状态目录（StateRoot：用户级 ~/.skagent + 两代旧位置迁移）
            //      真实事故：rm -rf bin 把 bin/<配置>/net10.0/Sessions 里的整份会话与检查点一起删了。
            //      状态（会话/检查点/输入历史/权限/钩子）不该放在构建产物目录里；
            //      位置也从 %LOCALAPPDATA%\SKAgent\state 收敛到 ~/.skagent（与 ~/.claude 同一习惯）。
            // -----------------------------------------------------------------
            Console.WriteLine("【测试 3.121】运行时状态目录（~/.skagent + 旧位置迁移）");

            var stateTmp = Path.Combine(Path.GetTempPath(), "skagent-state-" + Guid.NewGuid().ToString("N")[..8]);
            var stateProject = Path.Combine(stateTmp, "0913");
            var stateOther = Path.Combine(stateTmp, "other");
            try
            {
                Directory.CreateDirectory(stateProject);
                Directory.CreateDirectory(stateOther);

                // ① 解析：显式路径原样用、相对路径以 WorkingRoot 为基准、默认稳定且不在运行目录（bin）里
                var explicitDir = Path.Combine(stateTmp, "explicit-state");
                var rAbs = StateRoot.Resolve(stateProject, explicitDir);
                var rRel = StateRoot.Resolve(stateProject, "custom-state");
                var rDefault = StateRoot.Resolve(stateProject);
                var rDefaultAgain = StateRoot.Resolve(stateProject);
                var rOther = StateRoot.Resolve(stateOther);
                var defaultSlash = rDefault.Replace('\\', '/');
                var okResolve = rAbs == Path.GetFullPath(explicitDir)
                    && rRel == Path.GetFullPath(Path.Combine(stateProject, "custom-state"))
                    && rDefault == rDefaultAgain                       // 同一项目稳定（可预期、可备份）
                    && rDefault != rOther                              // 不同项目互不冲突
                    && defaultSlash.Contains("/.skagent/", StringComparison.OrdinalIgnoreCase)  // 用户级点目录
                    && !defaultSlash.Contains("/AppData/", StringComparison.OrdinalIgnoreCase)  // 不再躺进 AppData
                    && !defaultSlash.StartsWith(AppContext.BaseDirectory.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
                    && !defaultSlash.Contains("/bin/", StringComparison.OrdinalIgnoreCase);
                Console.WriteLine($"  状态目录解析与稳定性: {(okResolve ? "OK" : "FAIL")}");

                // ② 项目键：目录名 + 8 位路径哈希（同名不同路径不会撞车）
                var key = StateRoot.ProjectKey(stateProject);
                var keyOther = StateRoot.ProjectKey(stateOther);
                var okKey = System.Text.RegularExpressions.Regex.IsMatch(key, @"^[\p{L}\p{N}._-]+-[0-9a-f]{8}$")
                    && key.StartsWith("0913-", StringComparison.Ordinal)
                    && key != keyOther
                    && StateRoot.ProjectKey(stateProject + Path.DirectorySeparatorChar) == key; // 尾部分隔符不影响
                Console.WriteLine($"  项目键（目录名+哈希）: {(okKey ? "OK" : "FAIL")}");

                // ③ 旧位置识别：bin/<配置>/<TFM>/Sessions 与 bin/<配置>/Sessions 两种布局
                var fakeRuntime = Path.Combine(stateTmp, "fake", "bin", "Release", "net10.0");
                var legacyRelease = Path.Combine(fakeRuntime, "Sessions");
                var legacyDebug = Path.Combine(stateTmp, "fake", "bin", "Debug", "net10.0", "Sessions");
                var legacyFlat = Path.Combine(stateTmp, "fake", "bin", "Debug", "Sessions");
                Directory.CreateDirectory(legacyRelease);
                Directory.CreateDirectory(legacyDebug);
                Directory.CreateDirectory(legacyFlat);
                var legacyDirs = StateRoot.LegacySessionDirs(fakeRuntime);
                var okLegacyDirs = legacyDirs.Count == 3
                    && legacyDirs.Contains(legacyRelease)
                    && legacyDirs.Contains(legacyDebug)
                    && legacyDirs.Contains(legacyFlat);
                Console.WriteLine($"  旧位置识别（多布局）: {(okLegacyDirs ? "OK" : "FAIL")}");

                // ④ 迁移：会话 + 检查点一起复制，旧文件保留不删
                const string legacyId = "20260101-120000";
                var legacyFile = Path.Combine(legacyDebug, legacyId + ".jsonl");
                File.WriteAllText(legacyFile,
                    "{\"role\":\"user\",\"ts\":\"2026-01-01T12:00:00\",\"content\":\"旧会话内容\"}\n",
                    new UTF8Encoding(false));
                var legacyCp = Path.Combine(legacyDebug, "checkpoints", legacyId);
                Directory.CreateDirectory(Path.Combine(legacyCp, "blobs"));
                File.WriteAllText(Path.Combine(legacyCp, "journal.jsonl"), "{\"type\":\"turn\"}\n", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(legacyCp, "blobs", "abc.bin"), "snapshot");

                var newState = Path.Combine(stateTmp, "newstate");
                var newSessions = Path.Combine(newState, "Sessions");
                var migrateLog = new List<string>();
                var copied = StateRoot.MigrateLegacySessions(newSessions, fakeRuntime, migrateLog.Add);
                var migratedFile = Path.Combine(newSessions, legacyId + ".jsonl");
                var okMigrate = copied.Count == 1 && copied[0] == legacyId
                    && File.Exists(migratedFile)
                    && File.Exists(Path.Combine(newSessions, "checkpoints", legacyId, "journal.jsonl"))
                    && File.Exists(Path.Combine(newSessions, "checkpoints", legacyId, "blobs", "abc.bin"))
                    && File.Exists(Path.Combine(newSessions, StateRoot.MigrationMarkerName))
                    && File.Exists(legacyFile)                                    // 旧文件保留（只复制不移动）
                    && File.ReadAllText(migratedFile).Contains("旧会话内容");
                Console.WriteLine($"  迁移会话与检查点: {(okMigrate ? "OK" : "FAIL")}");

                // ⑤ 迁移幂等：标记生效后不再扫描；即便删掉标记，也不覆盖新位置已有的同名会话
                var again = StateRoot.MigrateLegacySessions(newSessions, fakeRuntime);
                var okIdempotent = again.Count == 0;

                File.WriteAllText(migratedFile, "新位置的新内容", new UTF8Encoding(false));
                File.Delete(Path.Combine(newSessions, StateRoot.MigrationMarkerName));
                var overwriteTry = StateRoot.MigrateLegacySessions(newSessions, fakeRuntime);
                var okNoOverwrite = overwriteTry.Count == 0
                    && File.ReadAllText(migratedFile) == "新位置的新内容";   // 新位置为准
                Console.WriteLine($"  迁移幂等且不覆盖: {(okIdempotent && okNoOverwrite ? "OK" : "FAIL")}");

                // ⑥ --no-session-persistence 连目录都不建（真正零痕迹）
                var noPersistDir = Path.Combine(stateTmp, "no-persist");
                var ephemeral = new SessionStore(noPersistDir, persist: false, legacyDirs: []);
                var okNoPersistDir = !ephemeral.PersistEnabled
                    && !Directory.Exists(noPersistDir)
                    && ephemeral.SessionId.StartsWith("ephemeral-", StringComparison.Ordinal);
                Console.WriteLine($"  不落盘时不建目录: {(okNoPersistDir ? "OK" : "FAIL")}");

                // ⑦ 跨构建兜底仍可用：旧目录里的会话能被续接（不在当前状态目录另写副本）
                var residentDir = Path.Combine(stateTmp, "resident", "Sessions");
                var resumed = new SessionStore(residentDir, legacyId, legacyDirs: legacyDirs);
                var okLegacyResume = resumed.SessionId == legacyId
                    && resumed.LoadRawLines().Count == 1
                    && !File.Exists(Path.Combine(residentDir, legacyId + ".jsonl"));
                Console.WriteLine($"  旧位置会话仍可续接: {(okLegacyResume ? "OK" : "FAIL")}");

                // ⑧ 目录迁移（知识库用）：只复制、按 pattern 过滤、幂等、不覆盖、坏入参返回 0
                var legacyKnowledge = Path.Combine(stateTmp, "old-knowledge");
                Directory.CreateDirectory(Path.Combine(legacyKnowledge, "sub"));
                File.WriteAllText(Path.Combine(legacyKnowledge, "起步.md"), "# 起步", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(legacyKnowledge, "sub", "技巧.md"), "# 技巧", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(legacyKnowledge, ".gitkeep"), "", new UTF8Encoding(false));
                var stateKnowledge = Path.Combine(stateTmp, "state-knowledge");
                var dirCopied = StateRoot.MigrateLegacyDirectory(legacyKnowledge, stateKnowledge, "*.md");
                var okDirMigrate = dirCopied == 2
                    && File.Exists(Path.Combine(stateKnowledge, "起步.md"))
                    && File.Exists(Path.Combine(stateKnowledge, "sub", "技巧.md"))
                    && !File.Exists(Path.Combine(stateKnowledge, ".gitkeep"))     // pattern 过滤
                    && File.Exists(Path.Combine(legacyKnowledge, "起步.md"));     // 旧文件保留（只复制不移动）

                // 新位置已有同名文件：以新的为准，重复迁移不覆盖、不再计数
                File.WriteAllText(Path.Combine(stateKnowledge, "起步.md"), "新内容", new UTF8Encoding(false));
                var dirAgain = StateRoot.MigrateLegacyDirectory(legacyKnowledge, stateKnowledge, "*.md");
                var okDirNoOverwrite = dirAgain == 0
                    && File.ReadAllText(Path.Combine(stateKnowledge, "起步.md")) == "新内容";

                // 源目录不存在 / 源与目标是同一目录 → 0（不建目录、不抛异常）
                var okDirEdge = StateRoot.MigrateLegacyDirectory(Path.Combine(stateTmp, "no-such-dir"), stateKnowledge) == 0
                    && StateRoot.MigrateLegacyDirectory(stateKnowledge, stateKnowledge) == 0;
                var okDirMigrateAll = okDirMigrate && okDirNoOverwrite && okDirEdge;
                Console.WriteLine($"  目录迁移（只复制/过滤/幂等）: {(okDirMigrateAll ? "OK" : "FAIL")}");

                // ⑨ 工具登记数据与可执行文件分根：manifest 只在 registryRoot 生效，单参构造行为不变
                var exeRoot = Path.Combine(stateTmp, "Tool");
                var regRoot = Path.Combine(stateTmp, "state-tools");
                Directory.CreateDirectory(Path.Combine(exeRoot, "demo"));
                Directory.CreateDirectory(regRoot);
                File.WriteAllText(Path.Combine(regRoot, ToolRegistryPlugin.ManifestFile),
                    "{\"version\":1,\"tools\":[{\"name\":\"split-demo\",\"type\":\"executable\",\"description\":\"分根测试\"}]}",
                    new UTF8Encoding(false));
                var splitPlugin = new ToolRegistryPlugin(exeRoot, stateTmp, 50 * 1024, regRoot);
                var defaultPlugin = new ToolRegistryPlugin(exeRoot, stateTmp);
                var okRegistrySplit = splitPlugin.ToolsRoot == Path.GetFullPath(exeRoot)
                    && splitPlugin.RegistryRoot == Path.GetFullPath(regRoot)
                    && splitPlugin.ToolCount == 1                                  // 读的是 registryRoot 的清单
                    && defaultPlugin.RegistryRoot == Path.GetFullPath(exeRoot)     // 留空 = 旧行为
                    && defaultPlugin.ToolCount == 0                                // exeRoot 下没有清单
                    && ToolRegistryPlugin.PidsFile == ".pids.json"
                    && ToolRegistryPlugin.NotesFile == "NOTES.md";
                Console.WriteLine($"  工具登记与可执行文件分根: {(okRegistrySplit ? "OK" : "FAIL")}");

                // ⑩ 旧默认状态根（%LOCALAPPDATA%\SKAgent\state\<键>）→ ~/.skagent：整树复制 + 幂等 + 以新为准
                var legacyStateRoot = Path.Combine(stateTmp, "legacy-state-root");
                Directory.CreateDirectory(Path.Combine(legacyStateRoot, "Sessions"));
                Directory.CreateDirectory(Path.Combine(legacyStateRoot, "knowledge"));
                File.WriteAllText(Path.Combine(legacyStateRoot, "Sessions", "old.jsonl"), "旧会话", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(legacyStateRoot, "knowledge", "经验.md"), "# 经验", new UTF8Encoding(false));
                File.WriteAllText(Path.Combine(legacyStateRoot, "permissions.json"), "{\"version\":1}", new UTF8Encoding(false));

                var migratedRoot = Path.Combine(stateTmp, "migrated-state-root");
                var stateCopied = StateRoot.MigrateLegacyStateRoot(legacyStateRoot, migratedRoot);
                var okStateMigrate = stateCopied == 3
                    && File.Exists(Path.Combine(migratedRoot, "Sessions", "old.jsonl"))
                    && File.Exists(Path.Combine(migratedRoot, "knowledge", "经验.md"))
                    && File.Exists(Path.Combine(migratedRoot, "permissions.json"))
                    && File.Exists(Path.Combine(migratedRoot, StateRoot.LegacyStateMarkerName))
                    && File.Exists(Path.Combine(legacyStateRoot, "Sessions", "old.jsonl"));  // 旧文件保留（只复制不移动）

                // 标记生效后不再扫；即便删掉标记，也只补缺失文件、不覆盖新位置已有的内容
                var okStateMigrateIdempotent = StateRoot.MigrateLegacyStateRoot(legacyStateRoot, migratedRoot) == 0;
                File.WriteAllText(Path.Combine(migratedRoot, "permissions.json"),
                    "{\"version\":1,\"allowed\":[\"x\"]}", new UTF8Encoding(false));
                File.Delete(Path.Combine(migratedRoot, "Sessions", "old.jsonl"));
                File.Delete(Path.Combine(migratedRoot, StateRoot.LegacyStateMarkerName));
                var secondCopy = StateRoot.MigrateLegacyStateRoot(legacyStateRoot, migratedRoot);
                var okStateMigrateNoOverwrite = secondCopy == 1
                    && File.Exists(Path.Combine(migratedRoot, "Sessions", "old.jsonl"))
                    && File.ReadAllText(Path.Combine(migratedRoot, "permissions.json")).Contains("\"allowed\"", StringComparison.Ordinal);

                // 旧默认根探测：不存在的项目键返回 null（不会平白建目录）
                var okLegacyProbe = StateRoot.LegacyDefaultStateRoot(
                    Path.Combine(stateTmp, "no-such-project-" + Guid.NewGuid().ToString("N"))) == null;
                var okStateMigrateAll = okStateMigrate && okStateMigrateIdempotent
                    && okStateMigrateNoOverwrite && okLegacyProbe;
                Console.WriteLine($"  旧默认状态目录迁移: {(okStateMigrateAll ? "OK" : "FAIL")}");

                var okState121 = okResolve && okKey && okLegacyDirs && okMigrate
                    && okIdempotent && okNoOverwrite && okNoPersistDir && okLegacyResume
                    && okDirMigrateAll && okRegistrySplit && okStateMigrateAll;
                Console.WriteLine($"  【测试 3.121】{(okState121 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(stateTmp, recursive: true); } catch { /* 清理失败不影响结果 */ }
            }

            // -------------------------------------------------------------
            Console.WriteLine("【测试 3.122】终端展示：整篇 diff 折叠、完成行不重复目标、毫秒不显示耗时");
            var dispRoot = Path.Combine(Path.GetTempPath(), "e2e-disp-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dispRoot);
            try
            {
                var fsDisp = new FileSystemPlugin(dispRoot, approveChanges: false);
                var lines = Enumerable.Range(1, 40).Select(i => $"line-{i}").ToArray();
                var origOutD = Console.Out;

                static string Capture(Action action)
                {
                    var saved = Console.Out;
                    var w = new StringWriter();
                    Console.SetOut(w);
                    try { action(); }
                    finally { Console.SetOut(saved); }
                    return w.ToString();
                }

                // ① 新建 40 行文件：只留首尾各 5 行 + 省略提示，中间行不打印（实测一次任务 452/605 行都是这种噪音）
                var outNew = Capture(() => fsDisp.WriteFile("big-new.txt", string.Join("\n", lines)));
                var okCollapse = outNew.Contains("[新建文件]")
                    && outNew.Contains("(+40 -0)")
                    && outNew.Contains("已省略中间的 30 行，共 40 行")
                    && outNew.Contains("line-1") && outNew.Contains("line-5")
                    && outNew.Contains("line-36") && outNew.Contains("line-40")
                    && !outNew.Contains("line-20");
                Console.WriteLine($"  新建大文件折叠为首尾各 5 行: {(okCollapse ? "OK" : "FAIL")}");

                // ② 覆盖已有文件：局部改动仍全量展示（风险点在覆盖，不能被折叠藏掉）
                var modified = lines.ToArray();
                modified[19] = "line-20-CHANGED";
                var outMod = Capture(() => fsDisp.WriteFile("big-new.txt", string.Join("\n", modified)));
                var okNoCollapse = outMod.Contains("[写入文件]")
                    && outMod.Contains("line-20-CHANGED")
                    && !outMod.Contains("已省略");
                Console.WriteLine($"  覆盖已有文件不折叠: {(okNoCollapse ? "OK" : "FAIL")}");

                // ③ 规模不足阈值的小文件不折叠（省不下什么，反而多一行提示）
                var outSmall = Capture(() => fsDisp.WriteFile("small.txt", "a1\na2\na3\na4\na5"));
                var okSmall = !outSmall.Contains("已省略") && outSmall.Contains("a3");
                Console.WriteLine($"  小文件不折叠: {(okSmall ? "OK" : "FAIL")}");

                // ④ /diff 与 /review 的模型提示用 FormatTextDiff，必须始终完整（不能被终端折叠影响）
                var fullText = FileSystemPlugin.FormatTextDiff("x.html", "新建文件", "", string.Join("\n", lines));
                var okFullText = !fullText.Contains("已省略") && fullText.Contains("line-20");
                Console.WriteLine($"  /diff·/review 取完整内容: {(okFullText ? "OK" : "FAIL")}");

                // ⑤ 完成行不再重复目标文本；1 秒以下不显示耗时
                var okDone = AgentService.CompletionLine("write_file", TimeSpan.FromMilliseconds(3), false, null)
                        == "V write_file 完成"
                    && AgentService.CompletionLine("run_command", TimeSpan.FromSeconds(2.5), false, null)
                        .Contains(" · ")
                    && AgentService.CompletionLine("read_file", TimeSpan.Zero, true, "文件不存在: a.txt")
                        == "X read_file 失败: 文件不存在: a.txt"
                    // 中文动作词已自带「完成」语义，不能拼成「思考完成 完成」
                    && AgentService.CompletionLine("思考完成", TimeSpan.FromSeconds(1), false, null)
                        .StartsWith("V 思考完成", StringComparison.Ordinal);
                Console.WriteLine($"  完成行简洁 + 毫秒不显示耗时: {(okDone ? "OK" : "FAIL")}");

                // ⑥ 终端只显示函数名（插件前缀留给 --debug）
                var callFull = new FunctionCallContent("read_file", "FileSystemPlugin", "c1", new ToolArguments());
                var okLabel = AgentService.ToolCallLabel(callFull) == "read_file";
                Console.WriteLine($"  调用行去掉插件前缀: {(okLabel ? "OK" : "FAIL")}");

                // ⑦ 自检占位符展示**产物**而非源：连续自检多个模板时源路径相同，只显示源会让四行长得一样
                var checkArgs = new ToolArguments
                {
                    ["sourcePath"] = "demo/SourceFields.txt",
                    ["outputPath"] = "demo/templates/01_员工档案表.html",
                };
                var checkCall = new FunctionCallContent("check_placeholder_diff", "FileSystemPlugin", "c2", checkArgs);
                var checkTarget = AgentService.FormatCallTarget(checkCall);
                var okTarget = checkTarget.Contains("01_员工档案表.html")
                    && !checkTarget.Contains("SourceFields.txt")
                    && checkTarget.StartsWith("自检占位符", StringComparison.Ordinal);
                Console.WriteLine($"  自检占位符显示产物路径: {(okTarget ? "OK" : "FAIL")}");

                // ⑦b 长工具行折行：续行缩进 2 列（与状态槽同宽）。不折行时段落由终端自动折，
                //     续行掉回第 0 列，长路径会把整屏排版顶散。
                var longPath = "demo/templates/" + new string('a', 60) + ".html";
                var wrapped = AgentService.WrapToolLine("写入文件", $"\"{longPath}\"", 40);
                var single = AgentService.WrapToolLine("读取文件", "\"a.txt\"", 80);
                var noWrap = AgentService.WrapToolLine("读取文件", "\"a.txt\"", 0);
                var okWrap = wrapped.Count > 1
                    && wrapped[0].StartsWith("O 写入文件 ", StringComparison.Ordinal)
                    // 续行都以 2 空格缩进，且没有超过宽度
                    && wrapped.Skip(1).All(l => l.StartsWith("  ", StringComparison.Ordinal)
                                                 && TerminalUi.DisplayWidth(l) <= 40)
                    // 拼回去等于原文（只多了缩进，没有丢字）
                    && string.Concat(wrapped).Replace(" ", "") == $"O写入文件\"{longPath}\"".Replace(" ", "")
                    && single.Count == 1 && single[0] == "O 读取文件 \"a.txt\""
                    // 宽度 0（管道/CI）不折行
                    && noWrap.Count == 1
                    // 首行带色时仍是「标记 + 加粗动作」，与单行版本同一形态
                    && AgentService.WrapToolLine("读取文件", null, 40, color: true)[0]
                        .Contains("读取文件", StringComparison.Ordinal);
                Console.WriteLine($"  长工具行折行缩进: {(okWrap ? "OK" : "FAIL")}");

                // ⑧ 状态槽：assistant 正文每行从第 2 列起排，与工具行（"O "/"V "）、用户回显（"> "）
                //    共用一条文字左边界；首行放一个纯 ASCII 标记，其后补空格。
                //    标记必须能正确测量宽度（East-Asian Ambiguous 在中文终端会变双列，对齐反而更乱）。
                var gutterMd = "第一段\n\n- 列表项\n- 第二条\n\n```cs\nvar x = 1;\n```";
                var gutterOn = MarkdownRenderer.Render(gutterMd, ansi: true, gutter: true);
                var gutterOff = MarkdownRenderer.Render(gutterMd, ansi: true);
                var gutterLines = gutterOn.Split('\n');
                var okGutter = gutterOn != gutterOff
                    // 首行带标记；其余非空行都以两空格槽位开头（正文左边界一致）
                    && gutterLines[0].StartsWith("* ", StringComparison.Ordinal)
                    && gutterLines.Skip(1).All(l => l.Length == 0 || l.StartsWith("  ", StringComparison.Ordinal))
                    // 每行可见宽度至少 2（槽位本身），空行不留尾随空格
                    && gutterLines.All(l => l.Length == 0 || TerminalUi.DisplayWidth(l) >= 2)
                    && gutterLines.Any(l => l.Length == 0)
                    // 管道输出（ansi:false）与非 gutter 渲染逐字不变
                    && MarkdownRenderer.Render(gutterMd, ansi: false, gutter: true) == gutterMd
                    // 标记宽度是 2 个显示列（纯 ASCII，不受终端字体影响）
                    && TerminalUi.DisplayWidth("* ") == 2
                    // 与工具行前缀同宽：正文起点对齐
                    && AgentService.FormatToolStart("读取文件", null).StartsWith("O ", StringComparison.Ordinal)
                    && TerminalUi.FormatEcho("x").StartsWith("> ", StringComparison.Ordinal);
                Console.WriteLine($"  正文状态槽对齐: {(okGutter ? "OK" : "FAIL")}");

                var okDisplay122 = okCollapse && okNoCollapse && okSmall && okFullText && okDone && okLabel && okTarget
                    && okWrap && okGutter;
                Console.WriteLine($"  【测试 3.122】{(okDisplay122 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(dispRoot, recursive: true); } catch { /* 清理失败不影响结果 */ }
            }

            // -------------------------------------------------------------
            Console.WriteLine("【测试 3.123】自检未通过必须显性化为工具失败");
            var cfRoot = Path.Combine(Path.GetTempPath(), "e2e-checkfail-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(cfRoot);
            try
            {
                var fsCf = new FileSystemPlugin(cfRoot);
                var allPlaceholders = string.Concat(
                    Enumerable.Range(0, 11).Select(i => "{{" + (char)('A' + i) + "}}"));   // {{A}}..{{K}}

                fsCf.WriteFile("src.tpl", allPlaceholders);
                fsCf.WriteFile("out-miss.tpl", "{{A}}");                 // 丢 10 个
                fsCf.WriteFile("out-extra.tpl", allPlaceholders + "{{Z}}"); // 多 1 个
                fsCf.WriteFile("out-pass.tpl", allPlaceholders);           // 全保留

                // ① 缺失：首行结论 + 前 8 个清单 + 「等 N 个」折叠 + 判失败 + 终端摘要
                var miss = fsCf.CheckPlaceholderDiff("src.tpl", "out-miss.tpl");
                var missFirst = ToolFailure.FirstLine(miss);
                var okMiss = missFirst.StartsWith("自检未通过：", StringComparison.Ordinal)
                    && missFirst.Contains("缺失 10 个占位符", StringComparison.Ordinal)
                    && missFirst.Contains("{{B}}", StringComparison.Ordinal)
                    && missFirst.Contains("{{I}}", StringComparison.Ordinal)
                    && !missFirst.Contains("{{J}}", StringComparison.Ordinal)   // 只列前 8 个
                    && missFirst.Contains("等 10 个", StringComparison.Ordinal)
                    && ToolFailure.IsFailure("check_placeholder_diff", miss)
                    && ToolFailure.Summary(miss).StartsWith("自检未通过：", StringComparison.Ordinal);
                Console.WriteLine($"  缺失 10 个：首行结论+折叠+判失败: {(okMiss ? "OK" : "FAIL")} → {missFirst}");

                // ② 多出：结论直说多出，不混入「缺失」
                var extra = fsCf.CheckPlaceholderDiff("src.tpl", "out-extra.tpl");
                var extraFirst = ToolFailure.FirstLine(extra);
                var okExtra = extraFirst.StartsWith("自检未通过：", StringComparison.Ordinal)
                    && extraFirst.Contains("多出 1 个占位符", StringComparison.Ordinal)
                    && extraFirst.Contains("{{Z}}", StringComparison.Ordinal)
                    && !extraFirst.Contains("缺失", StringComparison.Ordinal)
                    && ToolFailure.IsFailure("check_placeholder_diff", extra);
                Console.WriteLine($"  多出 1 个：首行结论+判失败: {(okExtra ? "OK" : "FAIL")} → {extraFirst}");

                // ③ 全部保留：不加任何前缀，仍是可解析 JSON，且不判失败
                var passed = fsCf.CheckPlaceholderDiff("src.tpl", "out-pass.tpl");
                var okPass = !passed.Contains("自检未通过", StringComparison.Ordinal)
                    && passed.TrimStart().StartsWith("{", StringComparison.Ordinal)
                    && !ToolFailure.IsFailure("check_placeholder_diff", passed);
                Console.WriteLine($"  全部保留：不加结论、仍判成功: {(okPass ? "OK" : "FAIL")}");

                // ④ 多段模板源未指定片段：结论第二行给出 sourceJsonPath 指引（真实事故：模型把 missing 解释掉）
                fsCf.WriteFile("multi.json", """
                    {
                      "EmployeeFiles": { "RichText": "<b>{{X}}{{Y}}{{Z}}</b>" },
                      "LaborContract": { "RichText": "<i>{{P}}{{Q}}</i>" }
                    }
                    """);
                fsCf.WriteFile("outA.html", "<b>{{X}}{{Y}}</b>");
                var whole = fsCf.CheckPlaceholderDiff("multi.json", "outA.html");
                var wholeLines = whole.Replace("\r\n", "\n").Split('\n');
                var okHint = wholeLines[0].StartsWith("自检未通过：", StringComparison.Ordinal)
                    && wholeLines.Length > 1
                    && wholeLines[1].Contains("sourceJsonPath", StringComparison.Ordinal)
                    && ToolFailure.IsFailure("check_placeholder_diff", whole);

                // 指定片段后：只报本模板真丢的 {{Z}}，不再出现「该用 sourceJsonPath」的指引
                var scoped = fsCf.CheckPlaceholderDiff("multi.json", "outA.html", sourceJsonPath: "EmployeeFiles.RichText");
                var scopedFirst = ToolFailure.FirstLine(scoped);
                var okScoped = scopedFirst.StartsWith("自检未通过：", StringComparison.Ordinal)
                    && scopedFirst.Contains("缺失 1 个占位符", StringComparison.Ordinal)
                    && scopedFirst.Contains("{{Z}}", StringComparison.Ordinal)
                    && !scoped.Contains("请用 sourceJsonPath", StringComparison.Ordinal);
                Console.WriteLine($"  多段源：结论带 sourceJsonPath 指引: {(okHint ? "OK" : "FAIL")}");
                Console.WriteLine($"  指定片段后只报本模板: {(okScoped ? "OK" : "FAIL")} → {scopedFirst}");

                var okCheckFail123 = okMiss && okExtra && okPass && okHint && okScoped;
                Console.WriteLine($"  【测试 3.123】{(okCheckFail123 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(cfRoot, recursive: true); } catch { /* 清理失败不影响结果 */ }
            }

            Console.WriteLine("【测试 3.124】续聊复盘：终端只回放最近 N 条（避免长会话刷屏）");

            // 31 条可显示记录（1 条摘要 + 30 条消息）+ 3 条应忽略的（工具结果 / 坏行 / 空内容）
            var resumeLines = new List<string> { "{\"role\":\"meta\",\"summary\":\"早期摘要\"}" };
            for (var i = 0; i < 30; i++)
                resumeLines.Add("{\"role\":\"" + (i % 2 == 0 ? "user" : "assistant") + "\",\"content\":\"msg" + i + "\"}");
            resumeLines.Add("{\"role\":\"tool_result\",\"plugin\":\"FileSystemPlugin\",\"function\":\"read_file\",\"result\":\"工具结果不展示\"}");
            resumeLines.Add("{ 这不是合法 JSON");
            resumeLines.Add("{\"role\":\"user\",\"content\":\"   \"}");

            // ① 30 条消息的会话只回放最后 20 条，并报出省略条数
            var shownTail = AgentService.FormatResumedEntries(
                resumeLines, AgentService.ResumedPrintLimit, out var skippedTail);
            var okTail = shownTail.Count == 20
                && skippedTail == 11                       // 31 条可显示 → 省 11
                && shownTail[0].Contains("msg10", StringComparison.Ordinal)
                && shownTail[^1].Contains("msg29", StringComparison.Ordinal);
            Console.WriteLine($"  只回放最后 20 条: {(okTail ? "OK" : "FAIL")} → 显示 {shownTail.Count} 条，省略 {skippedTail} 条");

            // ② 记录数未超上限时全部显示；上限非正数时至少保留 1 条
            var shownAll = AgentService.FormatResumedEntries(resumeLines, 100, out var skippedAll);
            var shownMin = AgentService.FormatResumedEntries(resumeLines, 0, out var skippedMin);
            var okBounds = shownAll.Count == 31 && skippedAll == 0
                && shownMin.Count == 1 && skippedMin == 30
                && shownMin[0].Contains("msg29", StringComparison.Ordinal);
            Console.WriteLine($"  上限内全显示 / 上限 0 保 1 条: {(okBounds ? "OK" : "FAIL")}");

            // ③ 各角色渲染正确；工具结果、坏行、空内容不产生条目；超长内容截断
            var renderLines = new[]
            {
                "{\"role\":\"meta\",\"summary\":\"早期摘要\"}",
                "{\"role\":\"user\",\"content\":\"你好\"}",
                "{\"role\":\"assistant\",\"content\":\"过程说明\",\"partial\":true}",
                "{\"role\":\"assistant\",\"content\":\"最终回答\"}",
                "{\"role\":\"tool_call\",\"plugin\":\"FileSystemPlugin\",\"function\":\"read_file\"}",
                "{\"role\":\"tool_result\",\"plugin\":\"FileSystemPlugin\",\"function\":\"read_file\",\"result\":\"大段结果\"}",
                "{ 坏行",
                "{\"role\":\"user\",\"content\":\"" + new string('长', 300) + "\"}",
            };
            var shownRender = AgentService.FormatResumedEntries(renderLines, 100, out var skippedRender);
            var okRender = shownRender.Count == 6 && skippedRender == 0
                && shownRender[0] == "  [摘要] 早期摘要"
                && shownRender[1] == "  你> 你好"
                && shownRender[2] == "  助手· 过程说明"
                && shownRender[3] == "  助手> 最终回答"
                && shownRender[4] == "  [调用] FileSystemPlugin.read_file"
                && shownRender[5].Contains("(截断,共300字符)", StringComparison.Ordinal);
            Console.WriteLine($"  角色渲染/忽略工具结果/截断: {(okRender ? "OK" : "FAIL")}");

            // ③b 多行条目的续行必须缩进到同一条左边界：以前正文里带换行时，第二行从第 0 列起排，
            //     前面的「你> 」「助手> 」前缀被顶成孤立的一行，整屏看着像错位。
            var multiLines = new[]
            {
                "{\"role\":\"user\",\"content\":\"第一行\\n第二行\"}",
                "{\"role\":\"meta\",\"summary\":\"摘要一\\n摘要二\"}",
                "{\"role\":\"assistant\",\"content\":\"甲\\n乙\",\"partial\":true}",
            };
            var shownMulti = AgentService.FormatResumedEntries(multiLines, 100, out _);
            var okMultiIndent = shownMulti.Count == 3
                && shownMulti[0] == "  你> 第一行\n  第二行"
                && shownMulti[1] == "  [摘要] 摘要一\n  摘要二"
                && shownMulti[2] == "  助手· 甲\n  乙";
            Console.WriteLine($"  多行条目续行缩进: {(okMultiIndent ? "OK" : "FAIL")}");

            var okResumePrint124 = okTail && okBounds && okRender && okMultiIndent;
            Console.WriteLine($"  【测试 3.124】{(okResumePrint124 ? "全部 OK" : "存在失败项")}\n");
        }

        Console.WriteLine("【测试 3.125】长任务编排不丢：清单落盘/续聊恢复/摘要不被兜底裁剪删掉");

        // ① 清单变更回调：写入时给完整清单；恢复时静默（不重复落盘）；清空时给空清单
        var todoHookPlugin = new TodoPlugin();
        var todoHookEvents = new List<IReadOnlyList<TodoPlugin.TodoItem>>();
        todoHookPlugin.OnChanged = items => todoHookEvents.Add(items.ToArray());
        todoHookPlugin.TodoWrite("[{\"content\":\"读源模板\",\"status\":\"completed\"},{\"content\":\"生成 HTML\",\"status\":\"in_progress\"}]");
        var okTodoHook = todoHookEvents.Count == 1
            && todoHookEvents[0].Count == 2
            && todoHookEvents[0][0].Status == "completed"
            && todoHookEvents[0][1].Status == "in_progress";
        todoHookPlugin.Load(new[] { new TodoPlugin.TodoItem("续聊恢复的步骤", "completed") });
        okTodoHook &= todoHookEvents.Count == 1                     // Load 不触发回调（否则会重复落盘）
            && todoHookPlugin.Items.Count == 1
            && todoHookPlugin.Items[0].Content == "续聊恢复的步骤";
        todoHookPlugin.Clear();
        okTodoHook &= todoHookEvents.Count == 2
            && todoHookEvents[1].Count == 0                          // 清空也要落盘（空数组语义）
            && todoHookPlugin.Items.Count == 0;
        Console.WriteLine($"  变更回调/静默恢复/清空: {(okTodoHook ? "OK" : "FAIL")}");

        // ② SessionStore.AppendTodo 的行形状 + 反读往返
        var todoSessionDir = Path.Combine(Path.GetTempPath(), "skagent-e2e-todo-" + Guid.NewGuid().ToString("N")[..8]);
        IReadOnlyList<TodoPlugin.TodoItem>? todoRoundTrip;
        string todoLineText;
        try
        {
            var todoStore = new SessionStore(todoSessionDir);
            todoStore.AppendTodo(new[]
            {
                new TodoPlugin.TodoItem("步骤一", "completed"),
                new TodoPlugin.TodoItem("步骤二", "pending"),
            });
            var todoFiles = Directory.GetFiles(todoSessionDir, "*.jsonl");
            // 会话文件首行现在是版本头（role=header），按行解析而不是把整篇当一个 JSON
            var todoLines = todoFiles.Length == 1 ? File.ReadAllLines(todoFiles[0], Encoding.UTF8) : Array.Empty<string>();
            todoLineText = todoLines.FirstOrDefault(l => l.Contains("\"role\":\"todo\"", StringComparison.Ordinal)) ?? "";
            todoRoundTrip = AgentService.ParseLastTodoRecord(todoLines.Length > 0 ? todoLines : null);
        }
        finally
        {
            try { Directory.Delete(todoSessionDir, recursive: true); } catch { /* 清理失败不影响结果 */ }
        }
        var okTodoAppend = todoLineText.Contains("\"role\":\"todo\"", StringComparison.Ordinal)
            && todoLineText.Contains("\"items\":[", StringComparison.Ordinal)
            && todoRoundTrip is { Count: 2 }
            && todoRoundTrip![0].Content == "步骤一" && todoRoundTrip[0].Status == "completed"
            && todoRoundTrip[1].Content == "步骤二" && todoRoundTrip[1].Status == "pending";
        Console.WriteLine($"  落盘行形状与往返: {(okTodoAppend ? "OK" : "FAIL")}");

        // ③ 恢复取最后一条；空数组表示已清空；坏行跳过；没有记录返回 null
        var todoParseLines = new[]
        {
            "{\"role\":\"todo\",\"items\":[{\"content\":\"旧版步骤\",\"status\":\"pending\"}]}",
            "{ 坏行",
            "{\"role\":\"todo\",\"items\":[{\"content\":\"新步骤A\",\"status\":\"completed\"},{\"content\":\"新步骤B\",\"status\":\"进行中\"}]}",
        };
        var parsedLast = AgentService.ParseLastTodoRecord(todoParseLines);
        var parsedCleared = AgentService.ParseLastTodoRecord(new[]
        {
            "{\"role\":\"todo\",\"items\":[{\"content\":\"步骤\",\"status\":\"pending\"}]}",
            "{\"role\":\"todo\",\"items\":[]}",
        });
        var okTodoParse = parsedLast is { Count: 2 }
            && parsedLast![0].Content == "新步骤A"
            && parsedLast[1].Status == "in_progress"                 // 中文状态归一化
            && parsedCleared is { Count: 0 }
            && AgentService.ParseLastTodoRecord(null) is null
            && AgentService.ParseLastTodoRecord(new[] { "{\"role\":\"user\",\"content\":\"无关\"}" }) is null;
        Console.WriteLine($"  取最后一条/空数组清空/坏行跳过: {(okTodoParse ? "OK" : "FAIL")}");

        // ④ 兜底裁剪：压缩摘要（index 1）必须留着，且裁剪后首条不是孤儿工具结果
        var trimSys = new ChatMessageContent(AuthorRole.System, "系统提示");
        var trimSummary = new ChatMessageContent(AuthorRole.System, AgentService.SummaryMarker + "\n早期目标：生成 4 个模板");
        var trimHistory = new List<ChatMessageContent> { trimSys, trimSummary };
        for (var i = 0; i < 6; i++)
        {
            trimHistory.Add(new ChatMessageContent(AuthorRole.User, $"第{i}轮"));
            trimHistory.Add(new ChatMessageContent(AuthorRole.Assistant, $"答{i}"));
        }
        trimHistory.Add(new ChatMessageContent(AuthorRole.Assistant, "调用工具"));
        trimHistory.Add(new ChatMessageContent(AuthorRole.Tool, "工具结果"));

        var hasSummaryBefore = AgentService.HasLeadingSummary(trimHistory);
        var trimStart125 = hasSummaryBefore ? 2 : 1;
        var trimCount125 = AgentService.SafeTrimCount(trimHistory, 8, trimStart125);
        trimHistory.RemoveRange(trimStart125, trimCount125);
        var okSummaryKept = hasSummaryBefore
            && trimCount125 > 0
            && trimHistory.Count == 8
            && trimHistory[1].Role == AuthorRole.System
            && (trimHistory[1].Content ?? "").StartsWith(AgentService.SummaryMarker, StringComparison.Ordinal)
            && trimHistory[2].Role == AuthorRole.User
            && AgentService.HasLeadingSummary(trimHistory);

        // 裁剪点落在工具结果上时向前回退（保留调用链），且不会把摘要算进去
        var trimHistory2 = new List<ChatMessageContent>
        {
            new(AuthorRole.System, "系统提示"),
            new(AuthorRole.System, AgentService.SummaryMarker + "\n摘要"),
            new(AuthorRole.User, "u0"),
            new(AuthorRole.Assistant, "a0"),
            new(AuthorRole.Tool, "结果1"),
            new(AuthorRole.Tool, "结果2"),
            new(AuthorRole.User, "u1"),
        };
        var safeCount125 = AgentService.SafeTrimCount(trimHistory2, 4, 2);
        okSummaryKept = okSummaryKept && safeCount125 == 1
            && !AgentService.HasLeadingSummary(new[] { new ChatMessageContent(AuthorRole.System, "x") });
        Console.WriteLine($"  摘要不被兜底裁剪删掉: {(okSummaryKept ? "OK" : "FAIL")} → 删除 {trimCount125} 条");

        // ⑤ 终端复盘展示清单摘要；重建历史时忽略 todo 行（不产生对话消息）
        var todoRenderLines = new[]
        {
            "{\"role\":\"todo\",\"items\":[{\"content\":\"读源模板\",\"status\":\"completed\"},{\"content\":\"生成 HTML\",\"status\":\"in_progress\"},{\"content\":\"自检\",\"status\":\"pending\"}]}",
            "{\"role\":\"todo\",\"items\":[]}",
        };
        var shownTodos = AgentService.FormatResumedEntries(todoRenderLines, 10, out _);
        var okTodoRender = shownTodos.Count == 2
            && shownTodos[0] == "  [任务清单] 3 项（已完成 1），进行中：生成 HTML"
            && shownTodos[1] == "  [任务清单] 已清空"
            && AgentService.RebuildChatHistory(todoRenderLines).Count == 0;
        Console.WriteLine($"  复盘渲染/历史重建忽略: {(okTodoRender ? "OK" : "FAIL")}");

        // ⑥ 会话导出包含任务清单（回看长任务时能看出当时做到第几步）
        var exportedTodo = SessionExporter.RenderMarkdown(todoRenderLines, "todo-demo", new DateTime(2026, 10, 28, 9, 0, 0));
        var okTodoExport = exportedTodo.Contains("## 任务清单", StringComparison.Ordinal)
            && exportedTodo.Contains("- [v] 1. 读源模板", StringComparison.Ordinal)
            && exportedTodo.Contains("- [>] 2. 生成 HTML", StringComparison.Ordinal)
            && exportedTodo.Contains("- [ ] 3. 自检", StringComparison.Ordinal)
            && exportedTodo.Contains("（清单为空）", StringComparison.Ordinal);
        Console.WriteLine($"  导出含任务清单: {(okTodoExport ? "OK" : "FAIL")}");

        var okTodo125 = okTodoHook && okTodoAppend && okTodoParse && okSummaryKept && okTodoRender && okTodoExport;
        Console.WriteLine($"  【测试 3.125】{(okTodo125 ? "全部 OK" : "存在失败项")}\n");

        // ------------------------------------------------------------
        // 【测试 3.126】续聊工具账本：参数可见 / 敏感脱敏 / 失败标记 / 条目上限
        // 续聊重建历史时只写「调用 write_file」等于让模型忘了改的是哪个文件，
        // 只能重做一遍；账本必须带参数摘要，但长正文与密钥不能原样进上下文。
        // ------------------------------------------------------------
        Console.WriteLine("【测试 3.126】续聊工具账本：参数可见/敏感脱敏/失败标记/条目上限");

        static string DescribeArgs126(string json)
        {
            using var doc = JsonDocument.Parse(json);
            return AgentService.SummarizeToolArguments(doc.RootElement);
        }

        // ① 基本参数：路径与命令可读，换行压平（账本是一行一条）
        var argsPath126 = DescribeArgs126("{\"path\":\"demo/a.html\",\"content\":\"第一行\\n第二行\"}");
        var argsCmd126 = DescribeArgs126("{\"command\":\"dotnet build -c Release\",\"timeoutMs\":120000}");
        var okArgsBasic126 = argsPath126 == "path=\"demo/a.html\", content=\"第一行 第二行\""
            && argsCmd126 == "command=\"dotnet build -c Release\", timeoutMs=120000"
            && DescribeArgs126("{}") == ""
            && DescribeArgs126("\"not-an-object\"") == "";
        Console.WriteLine($"  参数摘要/换行压平/非对象: {(okArgsBasic126 ? "OK" : "FAIL")}");

        // ② 长内容只留长度（40KB 正文绝不能原样进上下文）
        var longContent126 = new string('x', 3000);
        var argsLong126 = DescribeArgs126($"{{\"path\":\"a.html\",\"content\":\"{longContent126}\"}}");
        var okArgsLong126 = argsLong126.Contains("…(共 3000 字符)", StringComparison.Ordinal)
            && !argsLong126.Contains(new string('x', 200), StringComparison.Ordinal)
            && argsLong126.Length < 300;
        Console.WriteLine($"  长内容折叠成长度: {(okArgsLong126 ? "OK" : "FAIL")}");

        // ②b 截断不劈半代理对：半个代理对是非法 UTF-16，序列化请求体时会让整轮对话抛异常
        static bool HasLoneSurrogate126(string s)
        {
            for (var i = 0; i < s.Length; i++)
            {
                if (char.IsHighSurrogate(s[i]))
                {
                    if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return true;
                    i++;
                }
                else if (char.IsLowSurrogate(s[i]))
                {
                    return true;
                }
            }
            return false;
        }

        var emoji126 = new string('a', 59) + "😀" + new string('b', 100); // 高位代理正好落在第 60 个字符
        var argsEmoji126 = DescribeArgs126($"{{\"c\":\"{emoji126}\"}}");
        var okArgsEmoji126 = !HasLoneSurrogate126(argsEmoji126)
            && argsEmoji126.Contains("…(共 ", StringComparison.Ordinal)
            && JsonSerializer.Serialize(new { text = argsEmoji126 }).Length > 0;
        Console.WriteLine($"  截断不劈半代理对: {(okArgsEmoji126 ? "OK" : "FAIL")}");

        // ③ 敏感参数脱敏：账本会随会话留档，不该把密钥写进上下文
        var argsSecret126 = DescribeArgs126(
            "{\"apiKey\":\"sk-live-123\",\"Authorization\":\"Bearer abc\",\"password\":\"p@ss\",\"path\":\"a.txt\"}");
        var okArgsSecret126 = argsSecret126.Contains("apiKey=***", StringComparison.Ordinal)
            && argsSecret126.Contains("Authorization=***", StringComparison.Ordinal)
            && argsSecret126.Contains("password=***", StringComparison.Ordinal)
            && argsSecret126.Contains("path=\"a.txt\"", StringComparison.Ordinal)
            && !argsSecret126.Contains("sk-live-123", StringComparison.Ordinal)
            && !argsSecret126.Contains("Bearer abc", StringComparison.Ordinal);
        Console.WriteLine($"  敏感参数脱敏: {(okArgsSecret126 ? "OK" : "FAIL")}");

        // ④ 字段上限与总长上限：数组/对象只留规模
        var argsCap126 = DescribeArgs126(
            "{\"a\":1,\"b\":2,\"c\":3,\"d\":4,\"e\":5,\"f\":6,\"g\":7,\"h\":8}");
        var argsShape126 = DescribeArgs126("{\"items\":[1,2,3],\"meta\":{\"a\":1},\"flag\":true,\"none\":null}");
        var wide126 = string.Join(",", Enumerable.Range(1, 6).Select(i => $"\"f{i}\":\"{new string('y', 60)}\""));
        var argsWide126 = DescribeArgs126("{" + wide126 + "}");
        var okArgsCap126 = argsCap126.Contains("另有 2 个参数", StringComparison.Ordinal)
            && argsShape126 == "items=<3 项>, meta=<对象>, flag=true, none=null"
            && argsWide126.EndsWith("…", StringComparison.Ordinal)
            && argsWide126.Length <= AgentService.ToolArgSummaryMaxChars + 1;
        Console.WriteLine($"  字段/总长上限与数组折叠: {(okArgsCap126 ? "OK" : "FAIL")}");

        // ⑤ 重建历史：参数进账本、失败带标记
        var ledger126 = new[]
        {
            JsonSerializer.Serialize(new { role = "user", ts = "2026-10-28T10:00:00", content = "生成模板" }),
            JsonSerializer.Serialize(new
            {
                role = "tool_call", ts = "2026-10-28T10:00:01", plugin = "FileSystem", function = "write_file",
                arguments = new { path = "demo/a.html", content = longContent126 },
            }),
            JsonSerializer.Serialize(new
            {
                role = "tool_result", ts = "2026-10-28T10:00:02", plugin = "FileSystem", function = "write_file",
                result = "已写入 3000 字符", isError = false,
            }),
            JsonSerializer.Serialize(new
            {
                role = "tool_call", ts = "2026-10-28T10:00:03", plugin = "Command", function = "run_command",
                arguments = new { command = "dotnet build -c Release" },
            }),
            JsonSerializer.Serialize(new
            {
                role = "tool_result", ts = "2026-10-28T10:00:04", plugin = "Command", function = "run_command",
                result = "退出码: 1", isError = true,
            }),
        };
        var ledger126History = AgentService.RebuildChatHistory(ledger126);
        var ledger126Text = string.Join("\n", ledger126History.Select(m => m.Content));
        var okLedger126 = ledger126History.Count == 2
            && ledger126History[1].Role == AuthorRole.Assistant
            && ledger126Text.Contains("调用 FileSystem.write_file(path=\"demo/a.html\"", StringComparison.Ordinal)
            && ledger126Text.Contains("共 3000 字符", StringComparison.Ordinal)
            && ledger126Text.Contains("调用 Command.run_command(command=\"dotnet build -c Release\")", StringComparison.Ordinal)
            && ledger126Text.Contains("→ run_command（失败）: 退出码: 1", StringComparison.Ordinal)
            && ledger126Text.Contains("→ write_file: 已写入 3000 字符", StringComparison.Ordinal);
        Console.WriteLine($"  重建历史带参数与失败标记: {(okLedger126 ? "OK" : "FAIL")}");

        // ⑥ 账本条目上限：超出只留最近 120 条，头部注明省略数量
        var many126 = Enumerable.Range(1, 130).Select(i => $"  - 调用 f{i}").ToArray();
        var manyBody126 = AgentService.BuildToolLedgerBody(many126);
        var manyLines126 = manyBody126.Split('\n');
        var okLedgerCap126 = manyLines126.Length == 121
            && manyLines126[0].Contains("另有 10 条较早记录已省略", StringComparison.Ordinal)
            && manyLines126[1] == "  - 调用 f11"
            && manyLines126[^1] == "  - 调用 f130"
            && AgentService.BuildToolLedgerBody(new[] { "a", "b" }) == "a\nb";
        Console.WriteLine($"  账本条目上限: {(okLedgerCap126 ? "OK" : "FAIL")}");

        // ⑦ 终端复盘同样带参数（人回看长会话时看得出改了什么）
        var resumed126 = AgentService.FormatResumedEntries(ledger126, 20, out _);
        var okResumedArgs126 = resumed126.Any(e => e.Contains("write_file(path=\"demo/a.html\"", StringComparison.Ordinal))
            && resumed126.Any(e => e.Contains("run_command(command=\"dotnet build -c Release\")", StringComparison.Ordinal));
        Console.WriteLine($"  复盘展示工具参数: {(okResumedArgs126 ? "OK" : "FAIL")}");

        var okLedger126All = okArgsBasic126 && okArgsLong126 && okArgsEmoji126 && okArgsSecret126 && okArgsCap126
            && okLedger126 && okLedgerCap126 && okResumedArgs126;
        Console.WriteLine($"  【测试 3.126】{(okLedger126All ? "全部 OK" : "存在失败项")}\n");

        // 【测试 3.127】续聊用量接续：usage 记录逐条累加 / 容错 / 重建累计 / 坏记录跳过
        // 背景：用量每轮落盘，但早先 --resume 后没人读回，/cost 与 /status 一律「暂无数据」。
        Console.WriteLine("【测试 3.127】续聊用量接续：usage 记录回放/容错/重建累计");

        // ① 同一模型多条记录必须**相加**（每条是每轮增量），不同模型分组累加，最近一条作「最近请求」
        var usageLines127 = new[]
        {
            "{\"role\":\"usage\",\"model\":\"m-a\",\"prompt\":100,\"completion\":20,\"cached\":0,\"reasoning\":0,\"requests\":1}",
            "{\"role\":\"usage\",\"model\":\"m-b\",\"prompt\":50,\"completion\":10,\"cached\":5,\"reasoning\":2,\"requests\":2}",
            "{\"role\":\"usage\",\"model\":\"m-a\",\"prompt\":30,\"completion\":3,\"cached\":7,\"reasoning\":0,\"requests\":1}",
        };
        var recs127 = AgentService.ParseUsageRecords(usageLines127);
        var tracker127 = new TokenUsageTracker();
        tracker127.Record("stale-model", new TokenUsage(999, 999, 0, 0, 9)); // 预置脏数据，验证 Restore 会先清空
        var restoredTotal127 = tracker127.Restore(recs127);
        var byModel127 = tracker127.ByModel;
        var okUsageSum127 = recs127.Count == 3
            && restoredTotal127 == new TokenUsage(180, 33, 12, 2, 4)
            && byModel127.Count == 2
            && byModel127["m-a"] == new TokenUsage(130, 23, 7, 0, 2)
            && byModel127["m-b"] == new TokenUsage(50, 10, 5, 2, 2)
            && !byModel127.ContainsKey("stale-model")
            && tracker127.LastModel == "m-a"
            && tracker127.LastRequest == new TokenUsage(30, 3, 7, 0, 1);
        Console.WriteLine($"  同模型多条累加/分组/最近请求: {(okUsageSum127 ? "OK" : "FAIL")}");

        // ② 容错：坏行、非对象、非 usage、空记录跳过；缺 requests 按 1 次；模型名空白归 unknown；负数按 0
        var messyLines127 = new List<string>
        {
            "",
            "not json at all",
            "[1,2,3]",
            "{\"role\":\"assistant\",\"content\":\"hi\"}",
            "{\"role\":\"usage\",\"model\":\"\",\"prompt\":0,\"completion\":0,\"requests\":0}",      // 空记录 → 忽略
            "{\"role\":\"usage\",\"model\":\"  \",\"prompt\":12,\"completion\":3}",                  // 缺 requests → 1；模型 → unknown
            "{\"role\":\"usage\",\"model\":\"m-c\",\"prompt\":-5,\"completion\":4,\"cached\":\"6\",\"requests\":\"2\"}", // 负数按 0、字符串数字可读
        };
        var recs127b = AgentService.ParseUsageRecords(messyLines127);
        var okUsageTolerant127 = recs127b.Count == 2
            && recs127b[0].Model == "unknown"
            && recs127b[0].Usage == new TokenUsage(12, 3, 0, 0, 1)
            && recs127b[1].Model == "m-c"
            && recs127b[1].Usage == new TokenUsage(0, 4, 6, 0, 2)
            && AgentService.ParseUsageRecords(null).Count == 0
            && AgentService.ParseUsageRecords(Array.Empty<string>()).Count == 0;
        Console.WriteLine($"  坏行/空记录/缺字段容错: {(okUsageTolerant127 ? "OK" : "FAIL")}");

        // ③ Restore 幂等（先清空，不叠加）；/cost 报告据此不再显示「暂无数据」
        var tracker127c = new TokenUsageTracker();
        tracker127c.Restore(recs127);
        tracker127c.Restore(recs127);
        var okRestoreIdempotent127 = tracker127c.Total == new TokenUsage(180, 33, 12, 2, 4);
        var costReport127 = AgentService.FormatCostReport(
            tracker127c.Total, tracker127c.ByModel, _ => null, tracker127c.LastRequest, tracker127c.LastModel);
        var okCostReport127 = okRestoreIdempotent127
            && !costReport127.Contains("暂无数据", StringComparison.Ordinal)
            && costReport127.Contains("213", StringComparison.Ordinal)   // 180 + 33 合计 tokens
            && costReport127.Contains("未配置单价", StringComparison.Ordinal);
        Console.WriteLine($"  重建累计幂等与 /cost 报告: {(okCostReport127 ? "OK" : "FAIL")}");

        var okUsage127All = okUsageSum127 && okUsageTolerant127 && okCostReport127;
        Console.WriteLine($"  【测试 3.127】{(okUsage127All ? "全部 OK" : "存在失败项")}\n");

        // 【测试 3.128】重复成功调用提示（ToolRepeatGuard）：只提示不拦截
        // 背景：实测会话 25 次调用里有 2 对完全相同（wmic process / dir /b /s）且结果一字不差。
        // 另补 dsh 的「同签名连续链 3/5/8 次提醒」：结果每次不同但调用原地不动（典型是轮询）。
        Console.WriteLine("【测试 3.128】重复成功调用提示：同签名同结果才提示/连续链 3·5·8 提醒/每轮重置");
        {
            static FunctionCallContent Call128(string fn, params (string Key, object? Value)[] args)
            {
                var ka = new ToolArguments();
                foreach (var (k, v) in args) ka[k] = v;
                return new FunctionCallContent(fn, "P", null, ka);
            }

            // ① 首次不提示；同签名同结果第 2 次提示一次；第 3 次不再刷屏
            var repeat128 = new ToolRepeatGuard();
            var cmd128 = Call128("run_command", ("command", "wmic process get processid,name"));
            const string output128 = "PID  NAME\n123  python.exe";
            var first128 = repeat128.Observe(cmd128, output128);
            var second128 = repeat128.Observe(cmd128, output128);
            var third128 = repeat128.Observe(cmd128, output128);
            var okRepeatBasic128 = first128 is null
                && second128 is not null && second128.Contains("完全相同", StringComparison.Ordinal)
                && second128.Contains("步数", StringComparison.Ordinal)
                && second128.Contains("run_command", StringComparison.Ordinal)
                && third128 is null
                && repeat128.RepeatCount(cmd128) == 3;
            Console.WriteLine($"  首次静默/第二次提示/第三次不刷屏: {(okRepeatBasic128 ? "OK" : "FAIL")}");

            // ② 结果变化（读→写→再读）不误报「完全相同」，但同签名连续第 3 次会触发「原地轮询」提醒
            var path128 = Call128("read_file", ("path", "a.txt"));
            var v1 = repeat128.Observe(path128, "v1");
            var v2 = repeat128.Observe(path128, "v2");
            var v1Again = repeat128.Observe(path128, "v1");
            var okChanged128 = v1 is null && v2 is null
                && v1Again is not null
                && v1Again.Contains("第 3 次", StringComparison.Ordinal)
                && v1Again.Contains("原地轮询", StringComparison.Ordinal)
                && !v1Again.Contains("完全相同", StringComparison.Ordinal);
            Console.WriteLine($"  结果变化不误报相同/第三次提醒轮询: {(okChanged128 ? "OK" : "FAIL")}");

            // ③ 参数顺序不同视为同一签名；不同签名互不影响
            var ordered128 = Call128("run_command", ("command", "dir"), ("timeoutMs", 5000));
            var reordered128 = Call128("run_command", ("timeoutMs", 5000), ("command", "dir"));
            repeat128.Observe(ordered128, "same-output");
            var orderHint128 = repeat128.Observe(reordered128, "same-output");
            var other128 = repeat128.Observe(Call128("run_command", ("command", "dir2")), "same-output");
            var okSignature128 = orderHint128 is not null && other128 is null;
            Console.WriteLine($"  参数顺序无关/签名隔离: {(okSignature128 ? "OK" : "FAIL")}");

            // ④ 空结果不参与比较；Reset 后从头计数
            var empty128 = Call128("write_file", ("path", "x.txt"));
            var okEmpty128 = repeat128.Observe(empty128, "") is null && repeat128.Observe(empty128, null) is null
                && repeat128.RepeatCount(empty128) == 0;
            repeat128.Reset();
            var afterReset128 = repeat128.Observe(cmd128, output128);
            var okReset128 = okEmpty128 && afterReset128 is null && repeat128.RepeatCount(cmd128) == 1;
            Console.WriteLine($"  空结果跳过/每轮重置: {(okReset128 ? "OK" : "FAIL")}");

            // ⑤ 超长结果按哈希+长度比较，同样只在第二次提示（不把整段结果留在内存里比较）
            var big128 = new string('x', 60_000);
            var bigCall128 = Call128("read_file", ("path", "big.log"));
            var okBig128 = repeat128.Observe(bigCall128, big128) is null
                && repeat128.Observe(bigCall128, big128) is not null;
            Console.WriteLine($"  超长结果按哈希比较: {(okBig128 ? "OK" : "FAIL")}");

            // ⑥ 同签名连续调用、结果每次都不同：只在第 3/5/8 次提醒（共 3 次），不拦截
            var chain128 = new ToolRepeatGuard();
            var poll128 = Call128("run_command", ("command", "tasklist | findstr python"));
            var hints128 = new List<string?>();
            for (var i = 1; i <= 8; i++)
                hints128.Add(chain128.Observe(poll128, $"输出 {i}"));
            var okChain128 = hints128[0] is null && hints128[1] is null
                && hints128[2] is { } h3 && h3.Contains("第 3 次", StringComparison.Ordinal)
                && hints128[3] is null
                && hints128[4] is { } h5 && h5.Contains("第 5 次", StringComparison.Ordinal)
                && hints128[5] is null && hints128[6] is null
                && hints128[7] is { } h8 && h8.Contains("第 8 次", StringComparison.Ordinal)
                && h3.Contains("command=tasklist", StringComparison.Ordinal)
                && chain128.ConsecutiveCount(poll128) == 8;
            // 换一个不同参数的调用会重开连续链
            var pollOther128 = Call128("run_command", ("command", "dir"));
            chain128.Observe(pollOther128, "x");
            var okChainReset128 = chain128.ConsecutiveCount(poll128) == 0
                && chain128.ConsecutiveCount(pollOther128) == 1;
            Console.WriteLine($"  连续链 3/5/8 提醒/换参数重开: {(okChain128 && okChainReset128 ? "OK" : "FAIL")}");

            // ⑦ todo_write 透明：不计数、不提醒，也不打断其它工具的连续链
            var transparent128 = new ToolRepeatGuard();
            var todo128 = Call128("todo_write", ("todos", "[{\"content\":\"a\",\"status\":\"pending\"}]"));
            var readA128 = Call128("read_file", ("path", "a.txt"));
            var t128a = transparent128.Observe(readA128, "r1");
            var t128b = transparent128.Observe(readA128, "r2");
            var t128c = transparent128.Observe(todo128, "清单已更新 v1");
            var t128d = transparent128.Observe(readA128, "r3");
            var todoNever128 = Enumerable.Range(1, 8)
                .Select(i => transparent128.Observe(todo128, $"清单已更新 v{i}"))
                .All(x => x is null);
            var okTransparent128 = t128a is null && t128b is null && t128c is null
                && t128d is not null && t128d.Contains("第 3 次", StringComparison.Ordinal)
                && todoNever128
                && transparent128.RepeatCount(todo128) == 0;
            Console.WriteLine($"  todo_write 透明不打断连续链: {(okTransparent128 ? "OK" : "FAIL")}");

            // ⑧ 幂等列表类工具（list_files）：同签名同结果第 2 次提示，第 3 次起丢弃正文
            //    重复的目录清单对模型没有任何新信息，整份再塞一遍纯属浪费上下文。
            var list128 = new ToolRepeatGuard();
            var ls128 = Call128("list_files", ("dir", "."));
            const string lsOut128 = "- a.cs\n- b.cs";
            var ls1 = list128.ObserveWithVerdict(ls128, lsOut128);
            var ls2 = list128.ObserveWithVerdict(ls128, lsOut128);
            var ls3 = list128.ObserveWithVerdict(ls128, lsOut128);
            var ls4 = list128.Observe(ls128, lsOut128);   // 兼容入口仍只返回文本（追加语义）
            var okDrop128 = !ls1.DropResult && ls1.Text is null
                && !ls2.DropResult && ls2.Text is not null && ls2.Text.Contains("完全相同", StringComparison.Ordinal)
                && ls3.DropResult && ls3.Text is not null
                && ls3.Text.Contains("不再重复返回正文", StringComparison.Ordinal)
                && !ls3.Text.Contains("返回结果与上次", StringComparison.Ordinal)
                && ls4 is not null;
            // 只在幂等列表工具上丢弃；read_file 反复读同一段仍保留正文（内容可能被别的进程改过）
            var readRepeat128 = new ToolRepeatGuard();
            var rf128 = Call128("read_file", ("path", "a.txt"));
            readRepeat128.Observe(rf128, "same");
            readRepeat128.Observe(rf128, "same");
            var rf3 = readRepeat128.ObserveWithVerdict(rf128, "same");
            var okDropScope128 = !rf3.DropResult;
            Console.WriteLine($"  list_files 第三次丢弃正文/其它工具不丢: {(okDrop128 && okDropScope128 ? "OK" : "FAIL")}");

            // ⑨ 输出被藏起来的命令不算「没有新信息」：重定向 / 空输出时只劝「去看文件」，
            //    不替模型判定「重复执行不会带来新信息」，也绝不丢弃正文
            //    实测会话 20261126-214748：verify.py > v.log 连跑两次，两次都只回「done」。
            var redir128 = new ToolRepeatGuard();
            var redirCall128 = Call128("run_command",
                ("command", "py -3 .agent-tmp\\verify.py > .agent-tmp\\v.log 2>&1 & echo done"));
            const string redirOut128 = "退出码: 0\n标准输出:\ndone";
            var r1 = redir128.ObserveWithVerdict(redirCall128, redirOut128);
            var r2 = redir128.ObserveWithVerdict(redirCall128, redirOut128);
            var r5 = redirOut128;
            for (var i = 3; i <= 5; i++) r5 = redir128.Observe(redirCall128, redirOut128) ?? r5;
            var okRedir128 = r1.Text is null && !r1.DropResult
                && r2.Text is not null && !r2.DropResult
                && r2.Text.Contains("不代表这次执行没有变化", StringComparison.Ordinal)
                && r2.Text.Contains("去读它写出的文件", StringComparison.Ordinal)
                && !r2.Text.Contains("不会带来新信息", StringComparison.Ordinal)
                && redir128.RepeatCount(redirCall128) == 5;
            // 第 5 次也不丢正文（正文本来就只有一行回执，丢了只剩一句误导性说明）
            var okRedirNoDrop128 = !(redir128.ObserveWithVerdict(redirCall128, redirOut128) is { DropResult: true });

            // 空输出同理：「（无输出）」说明返回值反映不出执行内容
            var emptyOut128 = new ToolRepeatGuard();
            var silentCall128 = Call128("run_command", ("command", "build.cmd"));
            const string silent128 = "退出码: 0\n（无输出）";
            emptyOut128.Observe(silentCall128, silent128);
            var silentHint128 = emptyOut128.Observe(silentCall128, silent128);
            var okSilent128 = silentHint128 is not null
                && silentHint128.Contains("不代表这次执行没有变化", StringComparison.Ordinal);

            // 纯函数：引号内 / cmd 转义符后的 > 不算重定向；其它工具一律不算
            var okRedirFn128 = ToolRepeatGuard.RedirectsOutput("py x.py > out.log")
                && ToolRepeatGuard.RedirectsOutput("cmd >> log.txt")
                && !ToolRepeatGuard.RedirectsOutput("findstr /C:\"a>b\" x.log")
                && !ToolRepeatGuard.RedirectsOutput("py -c \"print('x>y')\"")
                && !ToolRepeatGuard.RedirectsOutput("echo ^> not-a-redirect")
                && !ToolRepeatGuard.RedirectsOutput("tasklist")
                && !ToolRepeatGuard.RedirectsOutput("")
                && !ToolRepeatGuard.RedirectsOutput(null)
                && ToolRepeatGuard.HidesExecution(redirCall128, redirOut128)
                && !ToolRepeatGuard.HidesExecution(Call128("read_file", ("path", "a.txt")), ">")
                && ToolRepeatGuard.HidesExecution(Call128("run_command", ("command", "x")), "退出码: 0\n（无输出）");
            Console.WriteLine($"  重定向/空输出不算无新信息: {(okRedir128 && okRedirNoDrop128 && okSilent128 && okRedirFn128 ? "OK" : "FAIL")}");

            var okRepeat128All = okRepeatBasic128 && okChanged128 && okSignature128 && okReset128 && okBig128
                && okChain128 && okChainReset128 && okTransparent128 && okDrop128 && okDropScope128
                && okRedir128 && okRedirNoDrop128 && okSilent128 && okRedirFn128;
            Console.WriteLine($"  【测试 3.128】{(okRepeat128All ? "全部 OK" : "存在失败项")}\n");
        }
    }

    /// <summary>3.111 ①：只有一个取消令牌参数的探针工具（internal：生成的工具描述符要能引用它，private 会报 SKTG001）。</summary>
#pragma warning disable SKTG004 // 探针不需要描述
    internal sealed class CancelProbeTool
    {
        [Tool("probe")]
        public static async Task<string> ProbeAsync(CancellationToken ct)
        {
            try { await Task.Delay(5000, ct); return "ok"; }
            catch (OperationCanceledException) { return "cancelled"; }
        }
    }
#pragma warning restore SKTG004
}
