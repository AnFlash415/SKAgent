using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Core;
using SKAgent.Llm;
using SKAgent.Plugins;

// 离线用例：测试 3.234 – 3.241（移除 Semantic Kernel 阶段 1：自写模型传输与工具层 SKAgent/Llm/；3.241 为阶段 4 的 AOT 序列化覆盖）。
// 期望值全部来自 SK 1.80.1 的实测输出（E2ETest/Fixtures/llm/sk-*.json），SSE / JSON 响应夹具为合成数据。
partial class Program
{
    static async Task Part13(string[] cmdArgs, bool onlyPlugin, bool onlyChat, string root, string skillsDir)
    {
        var llmFixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "llm");
        string Fixture(string name) => File.ReadAllText(Path.Combine(llmFixtures, name), Encoding.UTF8);

        // -----------------------------------------------------------------
        // 3.234 流式回放：SSE 夹具逐个过假网关，核对正文 / 推理 / 工具调用 / finish_reason / usage
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.234】流式回放（假网关 + SSE 夹具）");
            await using var gateway = FakeLlmGateway.Start();
            var client = new ChatClient(HttpClients.CreateWithRetry(TimeSpan.FromSeconds(20)), gateway.Endpoint, "test-key", "fake-model");
            var history = new ChatHistory("SYS");
            history.AddUserMessage("hi");

            async Task<(StreamedMessageBuilder Builder, int Updates)> Replay(string fixture)
            {
                gateway.Enqueue(FakeLlmResponse.Sse(Fixture(fixture)));
                var builder = new StreamedMessageBuilder();
                var count = 0;
                await foreach (var update in client.StreamAsync(history))
                {
                    builder.Add(update);
                    count++;
                }
                return (builder, count);
            }

            // ① 纯文本：注释行 / 只有 role 的块跳过；usage 在 choices:[] 的尾块
            var (text, _) = await Replay("text.sse");
            var okText = text.Text == "你好，世界" && text.FinishReason == "stop"
                         && text.Usage == new TokenUsage(120, 4, 64, 0, 1) && text.ModelId == "fake-model";
            Console.WriteLine($"  纯文本 + usage: {(okText ? "OK" : "FAIL")}");

            // ② 并行工具调用：name 跨块拼接（read + _file）、arguments 跨块交错
            var (parallel, _) = await Replay("tool-calls-parallel.sse");
            var calls = parallel.Build().Items.OfType<FunctionCallContent>().ToList();
            var okParallel = parallel.Text == "先看两个文件。" && parallel.FinishReason == "tool_calls"
                             && calls.Count == 2
                             && calls[0] is { Id: "call_r1", PluginName: "FileSystemPlugin", FunctionName: "read_file", Exception: null }
                             && calls[0].Arguments?["path"] as string == "src/中文.txt"
                             && calls[1] is { Id: "call_g2", PluginName: "FileSystemPlugin", FunctionName: "glob" }
                             && calls[1].Arguments?["pattern"] as string == "**/*.cs"
                             && parallel.Usage == new TokenUsage(300, 40, 0, 0, 1);
            Console.WriteLine($"  并行工具调用分片合并: {(okParallel ? "OK" : "FAIL")}");

            // ③ 输出截断：finish_reason 原文 length
            var (length, _) = await Replay("length.sse");
            var okLength = length.Text == "写到一半" && length.FinishReason == "length" && length.Usage?.CompletionTokens == 4096;
            Console.WriteLine($"  finish_reason=length: {(okLength ? "OK" : "FAIL")}");

            // ④ 推理内容单独收集，不进正文
            var (reasoning, _) = await Replay("reasoning.sse");
            var reasoningMessage = reasoning.Build();
            var okReasoning = reasoning.Reasoning == "先想一想再想一想" && reasoning.Text == "答案是 42"
                              && reasoningMessage.Content == "答案是 42" && reasoning.Usage?.ReasoningTokens == 25;
            Console.WriteLine($"  reasoning_content 分离: {(okReasoning ? "OK" : "FAIL")}");

            // ⑤ 中途断流（没有 [DONE]）：不抛异常，已收到的正文保留，半截参数的调用挂 invalid JSON
            var (truncated, _) = await Replay("truncated.sse");
            var truncatedCall = truncated.Build().Items.OfType<FunctionCallContent>().SingleOrDefault();
            var okTruncated = truncated.Text == "半截" && truncated.FinishReason is null && truncated.Usage is null
                              && truncatedCall is { Id: "call_t", FunctionName: "write_file", Arguments: null }
                              && truncatedCall.Exception is ToolArgumentException { Message: ToolArgumentException.InvalidJsonMessage, InnerException: JsonException };
            Console.WriteLine($"  断流保留已收内容: {(okTruncated ? "OK" : "FAIL")}");

            // ⑥ CRLF 行尾
            var (crlf, _) = await Replay("crlf.sse");
            var okCrlf = crlf.Text == "crlf" && crlf.FinishReason == "stop";
            Console.WriteLine($"  CRLF 行尾: {(okCrlf ? "OK" : "FAIL")}");

            // ⑦ 用量登记：每次带 usage 的请求记一次（断流与 crlf 夹具没有 usage），归到请求模型名下
            var byModel = client.Usage.ByModel;
            var okUsage = byModel.TryGetValue("fake-model", out var fakeUsage)
                          && fakeUsage.Requests == 4
                          && fakeUsage.PromptTokens == 120 + 300 + 10 + 20
                          && client.Usage.LastRequest.PromptTokens == 20;
            Console.WriteLine($"  用量登记进 TokenUsageTracker: {(okUsage ? "OK" : "FAIL")}");

            var all = okText && okParallel && okLength && okReasoning && okTruncated && okCrlf && okUsage;
            Console.WriteLine($"  【测试 3.234】{(all ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.234b 流式健壮性：流中途错误 / 空闲超时 / 断流标记
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.234b】流式健壮性（中途错误、空闲超时、断流标记）");
            await using var gateway = FakeLlmGateway.Start();
            var client = new ChatClient(
                HttpClients.CreateWithRetry(TimeSpan.FromSeconds(20)), gateway.Endpoint, "test-key", "fake-model",
                streamIdleTimeout: TimeSpan.FromMilliseconds(300));
            var history = new ChatHistory("SYS");
            history.AddUserMessage("hi");

            // ① 流中途 data: {"error":…}：必须抛 LlmApiException，且被上下文超窗识别认出来。
            //    旧行为把错误块当空块丢掉，用户只看到一次「空回复 + 重试」。
            gateway.Enqueue(FakeLlmResponse.Sse(Fixture("error-midstream.sse")));
            Exception? midError = null;
            var midText = new StringBuilder();
            try
            {
                await foreach (var update in client.StreamAsync(history))
                    if (update.TextDelta is { } delta) midText.Append(delta);
            }
            catch (Exception ex) { midError = ex; }

            var okMidError = midError is LlmApiException { StatusCode: 400 } api
                             && api.Message.Contains("maximum context length", StringComparison.Ordinal)
                             && AgentService.IsContextOverflow(api)
                             && !AgentService.IsModelUnavailable(api)
                             && midText.ToString() == "前面";      // 错误块之前的正文照常交出
            Console.WriteLine($"  流中途 error 抛 LlmApiException 并识别超窗: {(okMidError ? "OK" : "FAIL")}（{midError?.GetType().Name ?? "无异常"}）");

            // ② 网关不回任何数据（且声明了更多字节）：空闲超时抛 TimeoutException，按模型超时处理。
            //    旧行为会一直挂着，只能 Ctrl+C。
            gateway.Enqueue(FakeLlmResponse.Stall("", missingBytes: 64, TimeSpan.FromSeconds(3)));
            Exception? idleError = null;
            try
            {
                await foreach (var _ in client.StreamAsync(history)) { }
            }
            catch (Exception ex) { idleError = ex; }

            var okIdle = idleError is TimeoutException
                         && AgentService.IsModelTimeout(idleError, CancellationToken.None)
                         && AgentService.IsModelUnavailable(idleError);
            Console.WriteLine($"  空闲超时按模型超时处理: {(okIdle ? "OK" : "FAIL")}（{idleError?.GetType().Name ?? "无异常"}）");

            // ③ 用户取消不能误报成超时
            using var cancelCts = new CancellationTokenSource();
            await cancelCts.CancelAsync();
            Exception? cancelError = null;
            try
            {
                await foreach (var _ in client.StreamAsync(history, cancellationToken: cancelCts.Token)) { }
            }
            catch (Exception ex) { cancelError = ex; }

            var okCancel = cancelError is OperationCanceledException
                           && !AgentService.IsModelTimeout(cancelError, cancelCts.Token);
            Console.WriteLine($"  用户取消不记成超时: {(okCancel ? "OK" : "FAIL")}（{cancelError?.GetType().Name ?? "无异常"}）");

            // ④ 断流（没有 [DONE]、没有 finish_reason）：交出一个 Interrupted 标记块，
            //    上层据此走截断续写/警告，而不是把半截答案当完整回答。
            gateway.Enqueue(FakeLlmResponse.Sse(Fixture("truncated.sse")));
            var interrupted = new StreamedMessageBuilder();
            var sawInterrupted = false;
            await foreach (var update in client.StreamAsync(history))
            {
                if (update.Interrupted) sawInterrupted = true;
                interrupted.Add(update);
            }
            var okInterrupted = sawInterrupted && interrupted.Interrupted
                                && interrupted.Build().Interrupted
                                && OutputTruncation.Decide(null, false, 0, interrupted: interrupted.Interrupted)
                                    == TruncationAction.Continue
                                && OutputTruncation.Decide("stop", false, 0, interrupted: false) == TruncationAction.None
                                // 断流 + 工具调用：参数可能半截，先提醒再执行
                                && OutputTruncation.Decide(null, true, 0, interrupted: true) == TruncationAction.WarnToolArgs
                                && OutputTruncation.ToolArgsNotice(null, interrupted: true).Contains("中途断开", StringComparison.Ordinal);
            Console.WriteLine($"  断流标记并走续写路径: {(okInterrupted ? "OK" : "FAIL")}");

            // ⑤ 正常结束（有 [DONE]）不能误报中断
            gateway.Enqueue(FakeLlmResponse.Sse(Fixture("text.sse")));
            var normal = new StreamedMessageBuilder();
            await foreach (var update in client.StreamAsync(history)) normal.Add(update);
            var okNormal = !normal.Interrupted && normal.FinishReason == "stop";
            Console.WriteLine($"  正常结束不误报中断: {(okNormal ? "OK" : "FAIL")}");

            var ok234b = okMidError && okIdle && okCancel && okInterrupted && okNormal;
            Console.WriteLine($"  【测试 3.234b】{(ok234b ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.235 非流式补全 + 按请求指定模型
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.235】非流式补全与模型覆盖");
            await using var gateway = FakeLlmGateway.Start();
            var client = new ChatClient(HttpClients.CreateWithRetry(TimeSpan.FromSeconds(20)), gateway.Endpoint, "", "fake-model");
            var history = new ChatHistory("SYS");
            history.AddUserMessage("hi");

            gateway.Enqueue(FakeLlmResponse.Json(Fixture("completion-tools.json")));
            var toolMessage = await client.CompleteAsync(history);
            var toolCall = toolMessage.Items.OfType<FunctionCallContent>().SingleOrDefault();
            var okTools = toolMessage.Role == AuthorRole.Assistant && toolMessage.Content is null
                          && toolMessage.FinishReason == "tool_calls"
                          && toolMessage.Usage == new TokenUsage(50, 12, 32, 0, 1)
                          && toolCall is { Id: "call_n1", PluginName: "FileSystemPlugin", FunctionName: "read_file" }
                          && toolCall.Arguments?["PATH"] as string == "README.md";   // 参数名大小写不敏感
            Console.WriteLine($"  工具调用响应: {(okTools ? "OK" : "FAIL")}");

            gateway.Enqueue(FakeLlmResponse.Json(Fixture("completion-text.json")));
            var textMessage = await client.CompleteAsync(history, new ChatRequestOptions { Model = "other-model" });
            var request = gateway.Requests.Last();
            var requestJson = JsonNode.Parse(request.Body)!.AsObject();
            var okText = textMessage.Content == "摘要完成" && textMessage.ModelId == "other-model"
                         && requestJson["model"]!.GetValue<string>() == "other-model"
                         && !requestJson.ContainsKey("stream") && !requestJson.ContainsKey("tools")
                         && client.Usage.ByModel.TryGetValue("other-model", out var otherUsage) && otherUsage.PromptTokens == 80
                         && client.CurrentModel == "fake-model";
            Console.WriteLine($"  按请求覆盖模型、用量分模型登记: {(okText ? "OK" : "FAIL")}");

            // 空 key 不发 Authorization；User-Agent 走 ProductInfoHandler
            var okHeaders = !request.Head.Contains("Authorization:", StringComparison.OrdinalIgnoreCase)
                            && request.Head.Contains("User-Agent: SKAgent/", StringComparison.OrdinalIgnoreCase)
                            && request.Head.StartsWith("POST /v1/chat/completions ", StringComparison.Ordinal);
            Console.WriteLine($"  请求行与请求头: {(okHeaders ? "OK" : "FAIL")}");

            client.CurrentModel = "  m2 ";
            var switched = client.CurrentModel == "m2";
            client.CurrentModel = "";
            var okSwitch = switched && client.CurrentModel == "fake-model" && client.DefaultModel == "fake-model";
            Console.WriteLine($"  CurrentModel 切换与回落: {(okSwitch ? "OK" : "FAIL")}");

            var all = okTools && okText && okHeaders && okSwitch;
            Console.WriteLine($"  【测试 3.235】{(all ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.236 请求体与 SK 1.80.1 实发请求逐项一致（同一段历史、同一组探针工具）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.236】请求体结构对照 SK");
            var tools = new ToolRegistry([
                ToolPlugin.FromObject(new LlmProbe(), "Probe", LlmProbe.JsonOptions),
                ToolPlugin.FromObject(new LlmProbe2(), "Probe2", LlmProbe.JsonOptions),
            ]);
            var history = LlmProbe.BuildHistory();

            var streamOptions = new ChatRequestOptions
            {
                Temperature = 0.3, MaxTokens = 1000, ToolChoice = ToolChoice.Auto(), Tools = tools,
            };
            var noneOptions = new ChatRequestOptions
            {
                Temperature = 0, MaxTokens = 400, ToolChoice = ToolChoice.None(), Tools = tools,
            };

            static bool SameJson(string actual, string expected, string label)
            {
                var same = JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected));
                if (!same) Console.WriteLine($"    [{label}] 实际: {actual}");
                return same;
            }

            var okStream = SameJson(ChatClient.PreviewRequest("fake-model", history, streamOptions, stream: true),
                Fixture("sk-probe-request-stream.json"), "stream");
            Console.WriteLine($"  流式 + Auto 与 SK 一致: {(okStream ? "OK" : "FAIL")}");

            var okNone = SameJson(ChatClient.PreviewRequest("fake-model", history, noneOptions, stream: false),
                Fixture("sk-probe-request-none.json"), "none");
            Console.WriteLine($"  非流式 + None（照发 tools）与 SK 一致: {(okNone ? "OK" : "FAIL")}");

            // 子集 / 空集 / 不带工具
            var probeOpt = tools.Plugins["Probe"]["p_opt"];
            var subset = JsonNode.Parse(ChatClient.PreviewRequest("m", history,
                new ChatRequestOptions { ToolChoice = ToolChoice.Auto([probeOpt]), Tools = tools }, false))!;
            var okSubset = subset["tools"]!.AsArray().Count == 1
                           && subset["tools"]![0]!["function"]!["name"]!.GetValue<string>() == "Probe-p_opt"
                           && subset["tool_choice"]!.GetValue<string>() == "auto";
            Console.WriteLine($"  Auto(子集) 只发子集: {(okSubset ? "OK" : "FAIL")}");

            var empty = JsonNode.Parse(ChatClient.PreviewRequest("m", history,
                new ChatRequestOptions { ToolChoice = ToolChoice.Auto([]), Tools = tools }, false))!;
            var placeholder = """{"type":"function","function":{"description":"占位工具：当前没有可用的真实工具时下发，模型不应调用它","name":"NonInvocableTool","parameters":{"type":"object","required":[],"properties":{}}}}""";
            var okEmpty = empty["tools"]!.AsArray().Count == 1
                          && JsonNode.DeepEquals(empty["tools"]![0], JsonNode.Parse(placeholder))
                          && empty["tool_choice"]!.GetValue<string>() == "none";
            Console.WriteLine($"  Auto(空集) 发占位工具 + none: {(okEmpty ? "OK" : "FAIL")}");

            var noTools = JsonNode.Parse(ChatClient.PreviewRequest("m", history, new ChatRequestOptions(), false))!.AsObject();
            var okNoTools = !noTools.ContainsKey("tools") && !noTools.ContainsKey("tool_choice")
                            && !noTools.ContainsKey("temperature") && !noTools.ContainsKey("max_completion_tokens");
            Console.WriteLine($"  不设工具选择时不带 tools: {(okNoTools ? "OK" : "FAIL")}");

            // 经过真实 HTTP 往返的请求体与预览一致；Bearer 头照发
            await using var gateway = FakeLlmGateway.Start();
            var client = new ChatClient(HttpClients.CreateWithRetry(TimeSpan.FromSeconds(20)), gateway.Endpoint, "test-key", "fake-model");
            gateway.Enqueue(FakeLlmResponse.Sse(Fixture("text.sse")));
            await foreach (var _ in client.StreamAsync(history, streamOptions)) { }
            var sent = gateway.Requests.Single();
            var okWire = SameJson(sent.Body, Fixture("sk-probe-request-stream.json"), "wire")
                         && sent.Head.Contains("Authorization: Bearer test-key", StringComparison.Ordinal);
            Console.WriteLine($"  线上请求体与 Bearer 头: {(okWire ? "OK" : "FAIL")}");

            // 工具结果文本化：异常 → SK 固定前缀；对象 → JSON
            var okResult = OpenAiWire.FormatToolResult(new InvalidOperationException("x")) == "错误: 调用工具时发生异常: x"
                           && OpenAiWire.FormatToolResult(42) == "42"
                           && OpenAiWire.FormatToolResult(null) == "";
            var noResult = false;
            try
            {
                ChatClient.PreviewRequest("m", [new ChatMessageContent(AuthorRole.Tool, "orphan")], new ChatRequestOptions(), false);
            }
            catch (NotSupportedException) { noResult = true; }
            Console.WriteLine($"  工具结果文本化 / 无结果的 tool 消息报错: {(okResult && noResult ? "OK" : "FAIL")}");

            var all = okStream && okNone && okSubset && okEmpty && okNoTools && okWire && okResult && noResult;
            Console.WriteLine($"  【测试 3.236】{(all ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.237 参数绑定矩阵：64 条与 SK 1.80.1 实测结果逐条一致
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.237】参数绑定矩阵对照 SK");
            var tools = new ToolRegistry([
                ToolPlugin.FromObject(new LlmProbe(), "Probe", LlmProbe.JsonOptions),
                ToolPlugin.FromObject(new LlmProbe2(), "Probe2", LlmProbe.JsonOptions),
            ]);

            using var matrix = JsonDocument.Parse(Fixture("sk-binding-matrix.json"));
            var total = 0;
            var mismatches = new List<string>();
            foreach (var entry in matrix.RootElement.EnumerateArray())
            {
                total++;
                var fn = entry.GetProperty("fn").GetString()!;
                var args = entry.GetProperty("args").GetString()!;
                var expect = entry.GetProperty("expect").GetString()!;
                var call = OpenAiWire.ParseToolCall("c1", fn.Contains('-') ? fn : "Probe-" + fn, args);
                var actual = await LlmProbe.Classify(tools, call);
                if (actual != expect) mismatches.Add($"{fn} {args} → 期望 {expect}，实际 {actual}");
            }
            foreach (var m in mismatches) Console.WriteLine($"    {m}");
            var okMatrix = total == 64 && mismatches.Count == 0;
            Console.WriteLine($"  矩阵 {total - mismatches.Count}/{total} 一致: {(okMatrix ? "OK" : "FAIL")}");

            // 异常文案逐字一致（InvalidToolArgs 按文案识别，E2E 也断言这些文案）
            async Task<Exception?> Fail(string fn, string args)
            {
                try { await tools.InvokeAsync(OpenAiWire.ParseToolCall("c1", "Probe-" + fn, args)); return null; }
                catch (Exception ex) { return ex; }
            }
            var missing = await Fail("p_all", """{"i":1,"b":false,"d":1}""");
            var badInt = await Fail("p_all", """{"s":"a","i":1.5,"b":false,"d":1}""");
            var badBool = await Fail("p_all", """{"s":"a","i":1,"b":"yes","d":1}""");
            var nullInt = await Fail("p_all", """{"s":"a","i":null,"b":false,"d":1}""");
            var badList = await Fail("p_list", """{"edits":"not json"}""");
            var badJson = await Fail("p_async", "{bad");
            var okMessages =
                missing is ToolArgumentException { Message: "缺少必填参数 's'。", ParameterName: "s", InnerException: ArgumentException { ParamName: "s" } }
                && badInt?.Message == "1.5 不是 Int32 的合法取值。 (Parameter 'value') (Parameter 'i')"
                && badBool?.Message == "yes 不是 Boolean 的合法取值。 (Parameter 'b')"
                && nullInt?.Message == "null 不能转换为值类型。 (Parameter 'i')"
                && badList is ArgumentException { Message: var listMessage } && listMessage.StartsWith("字符串无法转换为类型 'System.Collections.Generic.List`1[", StringComparison.Ordinal)
                && badJson is ToolArgumentException { Message: ToolArgumentException.InvalidJsonMessage, InnerException: JsonException };
            Console.WriteLine($"  异常文案为中文且类型可辨: {(okMessages ? "OK" : "FAIL")}");

            // 原生类型的参数（进程内调用）直接用，不经过文本
            var direct = await tools.Plugins["Probe"]["p_all"].InvokeAsync(new ToolArguments { ["s"] = "a", ["i"] = 7, ["b"] = true, ["d"] = 2.5 });
            var okDirect = direct as string == "s=<a> i=7 b=True d=2.5 ns=<NULL> oi=5 ob=False os=<x>";
            Console.WriteLine($"  原生类型参数直传: {(okDirect ? "OK" : "FAIL")}");

            // 取消令牌注入
            using var cts = new CancellationTokenSource();
            var ctPlugin = ToolPlugin.FromObject(new LlmProbeCt());
            var ctResult = await ctPlugin["p_ct"].InvokeAsync(null, cts.Token);
            var okCt = ctResult is true;
            Console.WriteLine($"  CancellationToken 注入: {(okCt ? "OK" : "FAIL")}");

            var all = okMatrix && okMessages && okDirect && okCt;
            Console.WriteLine($"  【测试 3.237】{(all ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.238 网关错误：429 退避后成功、400 上下文超窗、404 / 500 文案、找不到函数
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.238】网关错误与重试");
            await using var gateway = FakeLlmGateway.Start();
            var client = new ChatClient(HttpClients.CreateWithRetry(TimeSpan.FromSeconds(20), maxRetries: 2, initialDelayMs: 50),
                gateway.Endpoint, "k", "fake-model");
            var history = new ChatHistory("SYS");
            history.AddUserMessage("hi");

            // ① 429（Retry-After: 0）→ 重试 → 成功；ByteArrayContent 可重复发送
            gateway.Enqueue(new FakeLlmResponse(429, "application/json", """{"error":{"message":"slow down","type":"rate_limit"}}""", "Retry-After: 0"));
            gateway.Enqueue(FakeLlmResponse.Sse(Fixture("text.sse")));
            var retried = new StreamedMessageBuilder();
            await foreach (var update in client.StreamAsync(history)) retried.Add(update);
            var okRetry = retried.Text == "你好，世界" && gateway.Requests.Count == 2
                          && gateway.Requests.First().Body == gateway.Requests.Last().Body;
            Console.WriteLine($"  429 退避重试后成功: {(okRetry ? "OK" : "FAIL")}");

            // ② 400 context_length_exceeded：文案与 SK 相同，IsContextOverflow 照常识别（流式与非流式）
            async Task<Exception?> Capture(Func<Task> action)
            {
                try { await action(); return null; }
                catch (Exception ex) { return ex; }
            }
            gateway.Enqueue(new FakeLlmResponse(400, "application/json", Fixture("error-context.json")));
            var overflow = await Capture(() => client.CompleteAsync(history));
            gateway.Enqueue(new FakeLlmResponse(400, "application/json", Fixture("error-context.json")));
            var overflowStream = await Capture(async () => { await foreach (var _ in client.StreamAsync(history)) { } });
            var expectedOverflow = "HTTP 400 (invalid_request_error: context_length_exceeded)\n\n"
                                   + "This model's maximum context length is 65536 tokens. However, your messages resulted in 70000 tokens.";
            var okOverflow = overflow is LlmApiException { StatusCode: 400 } api && api.Message == expectedOverflow
                             && api.Body.Contains("context_length_exceeded", StringComparison.Ordinal)
                             && AgentService.IsContextOverflow(overflow)
                             && overflowStream is LlmApiException { StatusCode: 400 } && AgentService.IsContextOverflow(overflowStream);
            Console.WriteLine($"  400 超窗文案与识别: {(okOverflow ? "OK" : "FAIL")}");

            // ③ 404 缺 type/code、500 非 JSON
            gateway.Enqueue(new FakeLlmResponse(404, "application/json", """{"error":{"message":"model not found"}}"""));
            var notFound = await Capture(() => client.CompleteAsync(history));
            gateway.Enqueue(new FakeLlmResponse(500, "text/plain", "oops"));
            var server = await Capture(() => client.CompleteAsync(history));
            var okOther = notFound?.Message == "HTTP 404 (: )\n\nmodel not found"
                          && server is LlmApiException { StatusCode: 500 } serverError
                          && serverError.Message.StartsWith("服务请求失败。\n状态: 500 (Internal Server Error)\n", StringComparison.Ordinal)
                          && serverError.Message.Contains("oops", StringComparison.Ordinal);
            Console.WriteLine($"  404 / 500 文案: {(okOther ? "OK" : "FAIL")}");

            // ④ 找不到函数：KeyNotFoundException 文案可读
            var tools = new ToolRegistry([ToolPlugin.FromObject(new LlmProbe(), "Probe", LlmProbe.JsonOptions)]);
            var unknown = await Capture(() => tools.InvokeAsync(new FunctionCallContent("nope", "Probe", "c1")));
            var okUnknown = unknown is KeyNotFoundException
                            && unknown.Message == "工具表里没有这个插件/函数：插件名 - 'Probe'，函数名 - 'nope'。";
            Console.WriteLine($"  未知函数文案: {(okUnknown ? "OK" : "FAIL")}");

            var all = okRetry && okOverflow && okOther && okUnknown;
            Console.WriteLine($"  【测试 3.238】{(all ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.239 消息模型与工具表的基本语义（与 SK 同名类型的行为对齐）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.239】消息模型与工具表语义");

            // ① ChatMessageContent.Content：读第一个文本项；写入改它或追加；null 不追加
            var message = new ChatMessageContent(AuthorRole.Assistant, (string?)null);
            var noItem = message.Items.Count == 0 && message.Content is null;
            message.Items.Add(new FunctionCallContent("f", "P", "id1"));
            message.Content = "正文";
            var okContent = noItem && message.Items.Count == 2 && message.Content == "正文"
                            && new ChatMessageContent(AuthorRole.User, "").Items.Count == 1
                            && message.ToString() == "正文";
            Console.WriteLine($"  Content 读写语义: {(okContent ? "OK" : "FAIL")}");

            // ② 角色大小写不敏感；ToChatMessage 包成 tool 消息
            var call = new FunctionCallContent("write_file", "FileSystemPlugin", "c1", new ToolArguments { ["Path"] = "a" });
            var toolMessage = new FunctionResultContent(call, "done").ToChatMessage();
            var okRole = new AuthorRole("USER") == AuthorRole.User && AuthorRole.User != AuthorRole.Tool
                         && toolMessage.Role == AuthorRole.Tool
                         && toolMessage.Items.Single() is FunctionResultContent { CallId: "c1", FunctionName: "write_file", Result: "done" }
                         && call.Arguments!.ContainsName("path");
            Console.WriteLine($"  角色比较 / ToChatMessage / 参数名大小写: {(okRole ? "OK" : "FAIL")}");

            // ③ 工具名：省略时取方法名去 Async；线上名在第一个 '-' 处切开
            var plugin = ToolPlugin.FromObject(new LlmProbeNaming());
            var okNames = plugin.Name == nameof(LlmProbeNaming) && plugin.Contains("P2") && plugin.Contains("Fetch")
                          && plugin["fetch"].FullyQualifiedName == "LlmProbeNaming-Fetch"
                          && OpenAiWire.ParseFullyQualifiedName("A-b-c") == ("A", "b-c")
                          && OpenAiWire.ParseFullyQualifiedName("solo") == (null, "solo");
            Console.WriteLine($"  工具命名与线上名解析: {(okNames ? "OK" : "FAIL")}");

            // ④ 插件集合：重名拒绝、按名大小写不敏感、移除；非法名字拒绝
            var registry = new ToolRegistry([plugin]);
            var duplicate = false;
            try { registry.Plugins.Add(ToolPlugin.FromObject(new LlmProbeNaming(), "LLMPROBENAMING")); } catch (ArgumentException) { duplicate = true; }
            var badName = false;
            try { _ = new ToolPlugin("bad-name", null, []); } catch (ArgumentException) { badName = true; }
            var found = registry.TryGetFunction("llmprobenaming", "p2", out _) && registry.TryGetFunction(null, "fetch", out _);
            var removed = registry.Plugins.Remove("LLMPROBENAMING") && registry.Plugins.Count == 0;
            var okCollection = duplicate && badName && found && removed;
            Console.WriteLine($"  插件集合语义: {(okCollection ? "OK" : "FAIL")}");

            // ⑤ ToolFunction.Create：Schema 原样（MCP 直通），调用委托收到原始参数字典
            ToolArguments? seen = null;
            var mcp = ToolFunction.Create("echo", "回显", (args, _) => { seen = args; return ValueTask.FromResult<object?>("ok"); },
                """{"type":"object","properties":{"text":{"type":"string"}},"required":["text"]}""");
            var mcpPlugin = new ToolPlugin("mcp_srv", "MCP", [mcp]);
            var mcpRegistry = new ToolRegistry([mcpPlugin]);
            var mcpResult = await mcpRegistry.InvokeAsync(OpenAiWire.ParseToolCall("c9", "mcp_srv-echo", """{"text":"hi"}"""));
            var okMcp = mcpResult.Result as string == "ok" && seen?["text"] as string == "hi"
                        && mcpPlugin["echo"].ParametersSchema.Contains("\"required\":[\"text\"]", StringComparison.Ordinal)
                        && mcpPlugin["echo"].FullyQualifiedName == "mcp_srv-echo";
            Console.WriteLine($"  ToolFunction.Create（MCP 直通）: {(okMcp ? "OK" : "FAIL")}");

            // ⑤b 函数名允许 '-'（SK 1.80.1 时期 MCP 工具 resolve-library-id 就是原样上线的），插件名不允许；
            //     线上名按第一个 '-' 切开，所以带 '-' 的函数名照样能路由回来。顶层 $schema 去掉、其余原样。
            var hyphen = ToolFunction.Create(McpPlugin.SanitizeFunctionName("resolve-library-id"), "d",
                (_, _) => ValueTask.FromResult<object?>("hit"));
            var hyphenRegistry = new ToolRegistry([new ToolPlugin(McpPlugin.SanitizePluginName("context-7"), null, [hyphen])]);
            var hyphenResult = await hyphenRegistry.InvokeAsync(OpenAiWire.ParseToolCall("c10", "context_7-resolve-library-id", "{}"));
            using var schemaDoc = JsonDocument.Parse("""{"$schema":"http://json-schema.org/draft-07/schema#","type":"object","properties":{"q":{"type":"string","description":"查询","enum":["a","b"]}},"additionalProperties":false}""");
            var stripped = McpPlugin.ObjectSchemaText(schemaDoc.RootElement);
            var okHyphen = hyphenResult.Result as string == "hit"
                           && McpPlugin.SanitizeFunctionName("a.b/c d-e") == "a_b_c_d-e"
                           && stripped == """{"type":"object","properties":{"q":{"type":"string","description":"查询","enum":["a","b"]}},"additionalProperties":false}"""
                           && McpPlugin.ObjectSchemaText(JsonDocument.Parse("""{"type":"string"}""").RootElement) is null;
            Console.WriteLine($"  MCP 函数名保留连字符 / 去顶层 $schema: {(okHyphen ? "OK" : "FAIL")}");
            okMcp &= okHyphen;

            // ⑥ 参数元数据：必填 = 无默认值；CancellationToken 不进参数表
            var pAll = new ToolRegistry([ToolPlugin.FromObject(new LlmProbe(), "Probe")]).Plugins["Probe"]["p_all"];
            var okMeta = string.Join(",", pAll.Parameters.Where(p => p.IsRequired).Select(p => p.Name)) == "s,i,b,d"
                         && pAll.Parameters.Count == 8
                         && pAll.Parameters.Single(p => p.Name == "oi").DefaultValue is 5;
            Console.WriteLine($"  参数元数据: {(okMeta ? "OK" : "FAIL")}");

            var all = okContent && okRole && okNames && okCollection && okMcp && okMeta;
            Console.WriteLine($"  【测试 3.239】{(all ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.240 内置工具定义与 SK 快照逐项一致（sk-tools-snapshot.json：SK 1.80.1 下真实主 Agent 发给网关的 tools 数组）
        // 插件实例用 GetUninitializedObject 造——生成定义只看方法签名与特性，不跑构造函数也不调用工具。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.240】内置工具定义与 SK 快照一致");
            var snapshot = JsonNode.Parse(Fixture("sk-tools-snapshot.json"))!.AsArray();
            var plugins = new Dictionary<string, ToolPlugin>(StringComparer.Ordinal);
            var mismatches = new List<string>();
            var expectedOrder = new List<string>();

            foreach (var entry in snapshot)
            {
                var function = entry!["function"]!;
                var wireName = (string)function["name"]!;
                expectedOrder.Add(wireName);
                var (pluginName, functionName) = OpenAiWire.ParseFullyQualifiedName(wireName);
                if (!plugins.TryGetValue(pluginName!, out var plugin))
                {
                    var type = typeof(AgentService).Assembly.GetTypes()
                        .FirstOrDefault(t => t.Name == pluginName && t.Namespace?.StartsWith("SKAgent", StringComparison.Ordinal) == true);
                    if (type is null) { mismatches.Add($"{pluginName}: 找不到插件类型"); continue; }
                    plugin = ToolPlugin.FromObject(
                        System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type), AgentService.ToolJsonOptions);
                    plugins[pluginName!] = plugin;
                }

                if (!plugin.TryGetFunction(functionName, out var fn)) { mismatches.Add($"{wireName}: 缺函数"); continue; }
                var actual = JsonNode.Parse($"{{\"description\":{JsonSerializer.Serialize(fn.Description)},\"name\":\"{fn.FullyQualifiedName}\",\"parameters\":{fn.ParametersSchema}}}")!;
                if ((string?)function["description"] != (string?)actual["description"]) mismatches.Add($"{wireName}: description");
                if ((string?)function["name"] != (string?)actual["name"]) mismatches.Add($"{wireName}: name");
                if (!JsonNode.DeepEquals(function["parameters"], actual["parameters"]))
                    mismatches.Add($"{wireName}: parameters\n      SK : {function["parameters"]!.ToJsonString()}\n      新 : {actual["parameters"]!.ToJsonString()}");
            }

            // 插件内的函数顺序也要一致（模型看到的工具表顺序不变）
            var actualOrder = plugins.Values.SelectMany(p => p).Select(f => f.FullyQualifiedName).ToList();
            var okOrder = expectedOrder.Count == 73
                          && expectedOrder.GroupBy(n => OpenAiWire.ParseFullyQualifiedName(n).Item1)
                              .All(g => g.SequenceEqual(actualOrder.Where(n => n.StartsWith(g.Key + "-", StringComparison.Ordinal))));
            foreach (var m in mismatches.Take(10)) Console.WriteLine($"    {m}");
            Console.WriteLine($"  73 个工具 description / name / parameters 逐项一致: {(mismatches.Count == 0 ? "OK" : "FAIL")}");
            Console.WriteLine($"  插件内函数顺序一致: {(okOrder ? "OK" : "FAIL")}");

            // 线上写法：WriteTool 产物与快照条目逐字段相同（含 type / strict）
            var probe = plugins["FileSystemPlugin"]["read_file"];
            var buffer = new System.Buffers.ArrayBufferWriter<byte>();
            using (var w = new Utf8JsonWriter(buffer)) OpenAiWire.WriteTool(w, probe);
            var written = JsonNode.Parse(buffer.WrittenSpan);
            var okWire = JsonNode.DeepEquals(written, snapshot.First(e => (string?)e!["function"]!["name"] == "FileSystemPlugin-read_file"));
            Console.WriteLine($"  WriteTool 线上写法: {(okWire ? "OK" : "FAIL")}");

            var all = mismatches.Count == 0 && okOrder && okWire;
            Console.WriteLine($"  【测试 3.240】{(all ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.241 AOT 序列化覆盖：按类型序列化的地方都只认 AppJsonContext（AOT 下没有反射兜底），
        // 漏登记的类型在 JIT 下照常可用、到 AOT 产物里才抛 NotSupportedException——这里提前拦下。
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.241】AOT 序列化覆盖（AppJsonContext 登记）");
            var context = AppJsonContext.Default;

            // 工具参数：基础类型由 ToolBinder 自己解析，其余（数组 / 对象）走 options.GetTypeInfo
            static bool BinderParsesItself(Type t)
                => t == typeof(CancellationToken) || Type.GetTypeCode(Nullable.GetUnderlyingType(t) ?? t) != TypeCode.Object;
            var toolMethods = typeof(AgentService).Assembly.GetTypes()
                .Where(t => t.Namespace?.StartsWith("SKAgent", StringComparison.Ordinal) == true)
                .SelectMany(t => t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                                              | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly))
                .Where(m => m.GetCustomAttributes(typeof(ToolAttribute), false).Length > 0)
                .ToList();
            var complexParams = toolMethods
                .SelectMany(m => m.GetParameters().Select(p => (Method: m, p.ParameterType)))
                .Where(x => !BinderParsesItself(x.ParameterType))
                .ToList();
            var missingParams = complexParams.Where(x => context.GetTypeInfo(x.ParameterType) is null)
                .Select(x => $"{x.Method.DeclaringType!.Name}.{x.Method.Name}: {x.ParameterType}").ToList();
            foreach (var m in missingParams) Console.WriteLine($"    未登记的工具参数类型 {m}");
            var okParams = toolMethods.Count >= 71 && complexParams.Count > 0 && missingParams.Count == 0;
            Console.WriteLine($"  {toolMethods.Count} 个工具的 {complexParams.Count} 个复杂参数类型都已登记: {(okParams ? "OK" : "FAIL")}");

            // 复杂参数经主 Agent 的选项真绑一次（字符串形式的 JSON 数组）
            var okBind = complexParams.Select(x => x.ParameterType).Distinct()
                .All(t => ToolBinder.ConvertValue("[]", t, "x", AgentService.ToolJsonOptions) is System.Collections.IEnumerable);
            Console.WriteLine($"  复杂参数按 ToolJsonOptions 绑定 \"[]\": {(okBind ? "OK" : "FAIL")}");

            // 设置字段：/config 与分层设置按字段类型动态读写
            var settingsProps = typeof(AgentSettings).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Where(p => p.CanWrite).ToList();
            var missingSettings = settingsProps.Where(p => context.GetTypeInfo(p.PropertyType) is null)
                .Select(p => $"{p.Name}: {p.PropertyType}").ToList();
            foreach (var m in missingSettings) Console.WriteLine($"    未登记的设置字段类型 {m}");
            var okSettings = settingsProps.Count > 0 && missingSettings.Count == 0;
            Console.WriteLine($"  AgentSettings 的 {settingsProps.Count} 个字段类型都已登记: {(okSettings ? "OK" : "FAIL")}");

            // 持久化清单与 TypeInfo<T>() 直取的类型
            Type[] persisted =
            [
                typeof(McpRegistryPlugin.McpManifest), typeof(ToolRegistryPlugin.ToolManifest), typeof(ToolRegistryPlugin.ToolEntry),
                typeof(List<ToolRegistryPlugin.ToolInfoDto>), typeof(Dictionary<string, ToolRegistryPlugin.PidEntry>),
                typeof(Dictionary<string, string>), typeof(string),
            ];
            var missingPersisted = persisted.Where(t => context.GetTypeInfo(t) is null).ToList();
            foreach (var t in missingPersisted) Console.WriteLine($"    未登记的持久化类型 {t}");
            Console.WriteLine($"  持久化清单类型都已登记: {(missingPersisted.Count == 0 ? "OK" : "FAIL")}");

            // 没挂解析器的选项传给 FromObject 会被补上源生成上下文（否则复杂参数一律报类型不匹配）
            var bare = new ToolRegistry([ToolPlugin.FromObject(new LlmProbe(), "Probe", new JsonSerializerOptions { PropertyNameCaseInsensitive = true })]);
            var okBare = await LlmProbe.Classify(bare, OpenAiWire.ParseToolCall("c1", "Probe-p_strs", """{"items":["a","b"]}""")) == """ok:["a","b"]""";
            Console.WriteLine($"  无解析器的选项可直接注册插件: {(okBare ? "OK" : "FAIL")}");

            var all = okParams && okBind && okSettings && missingPersisted.Count == 0 && okBare;
            Console.WriteLine($"  【测试 3.241】{(all ? "全部 OK" : "存在失败项")}\n");
        }

        // -----------------------------------------------------------------
        // 3.242 原子写入（配置/状态文件不会留半截）
        // -----------------------------------------------------------------
        {
            Console.WriteLine("【测试 3.242】原子写入（临时文件 + 整体替换）");
            var dir = Path.Combine(Path.GetTempPath(), "skagent-e2e-atomic-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            try
            {
                // ① 新建：内容完整、目录里没有残留临时文件
                var path = Path.Combine(dir, "new.json");
                AtomicFile.WriteAllText(path, "{\"a\":1}", new UTF8Encoding(false));
                var okNew = File.ReadAllText(path) == "{\"a\":1}"
                            && Directory.GetFiles(dir).Length == 1
                            && !Directory.GetFiles(dir).Any(f => f.EndsWith(".tmp", StringComparison.Ordinal));
                Console.WriteLine($"  新建文件内容完整且无临时文件残留: {(okNew ? "OK" : "FAIL")}");

                // ② 覆盖：内容整体换掉，不残留旧内容；BOM 由 encoding 决定
                var bomPath = Path.Combine(dir, "bom.txt");
                AtomicFile.WriteAllText(bomPath, "旧内容很长很长很长", new UTF8Encoding(true));
                AtomicFile.WriteAllText(bomPath, "新", new UTF8Encoding(true));
                var bytes = File.ReadAllBytes(bomPath);
                var okOverwrite = bytes.Length == 3 + Encoding.UTF8.GetByteCount("新")
                                  && (bytes[0], bytes[1], bytes[2]) == (0xEF, 0xBB, 0xBF)
                                  && Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3) == "新";
                Console.WriteLine($"  覆盖保留编码/BOM 且不残留旧内容: {(okOverwrite ? "OK" : "FAIL")}");

                // ③ 只读文件也能覆盖，且换完仍保留只读属性（Windows 上 ReplaceFile 的行为）
                var roPath = Path.Combine(dir, "readonly.txt");
                AtomicFile.WriteAllText(roPath, "旧", new UTF8Encoding(false));
                File.SetAttributes(roPath, FileAttributes.ReadOnly);
                var roOk = true;
                try
                {
                    AtomicFile.WriteAllText(roPath, "新", new UTF8Encoding(false));
                    roOk = File.ReadAllText(roPath) == "新"
                           && (File.GetAttributes(roPath) & FileAttributes.ReadOnly) != 0;
                }
                catch (Exception ex)
                {
                    roOk = false;
                    Console.WriteLine($"    {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    File.SetAttributes(roPath, FileAttributes.Normal);
                }
                Console.WriteLine($"  只读文件可覆盖且属性保留: {(roOk ? "OK" : "FAIL")}");

                // ④ 写入失败（目标是已存在的目录）不能留下临时文件，原文件也不受影响
                var existing = Path.Combine(dir, "fail.json");
                AtomicFile.WriteAllText(existing, "原内容", new UTF8Encoding(false));
                var badTarget = Path.Combine(dir, "a-directory");
                Directory.CreateDirectory(badTarget);
                var failed = false;
                try { AtomicFile.WriteAllText(badTarget, "x", new UTF8Encoding(false)); }
                catch (Exception) { failed = true; }
                var okFail = failed
                             && File.ReadAllText(existing) == "原内容"
                             && !Directory.GetFiles(dir).Any(f => f.EndsWith(".tmp", StringComparison.Ordinal));
                Console.WriteLine($"  写入失败不留临时文件、不损坏原文件: {(okFail ? "OK" : "FAIL")}");

                // ⑤ 走真实配置存储：权限规则落盘后能被读回，且目录里没有临时文件
                var permPath = Path.Combine(dir, "permissions.json");
                var saved = PermissionStore.Save(permPath,
                    new PermissionStore.PermissionRules(["read_file", "grep"], ["run_command"]));
                var reloaded = PermissionStore.Load(permPath);
                var okStore = saved
                              && reloaded.Allowed.SequenceEqual(["read_file", "grep"])
                              && reloaded.Denied.SequenceEqual(["run_command"])
                              && !Directory.GetFiles(dir).Any(f => f.EndsWith(".tmp", StringComparison.Ordinal));
                Console.WriteLine($"  配置存储落盘后可读回: {(okStore ? "OK" : "FAIL")}");

                var ok242 = okNew && okOverwrite && roOk && okFail && okStore;
                Console.WriteLine($"  【测试 3.242】{(ok242 ? "全部 OK" : "存在失败项")}\n");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }
}

// ---------------- 探针工具：与生成 SK 对照夹具的探针（artifacts/skprobe）逐项相同，只把 [KernelFunction] 换成 [Tool] ----------------

internal sealed class LlmEditOp
{
    [Description("old")] public string OldText { get; set; } = "";
    [Description("new")] public string NewText { get; set; } = "";
}

internal sealed class LlmQ
{
    [Description("prompt")] public string Prompt { get; set; } = "";
    [Description("options")] public List<string>? Options { get; set; }
    [Description("multi")] public bool MultiSelect { get; set; }
    [Description("idx")] public int DefaultIndex { get; set; }
}

#pragma warning disable CA1822, CA1031 // 探针方法签名必须与 SK 对照探针一致（实例方法、按异常分类）
#pragma warning disable SKTG004 // 部分探针刻意不写 [Description]（与 SK 对照探针一致）
internal sealed class LlmProbe
{
    // 探针的复杂参数类型（LlmEditOp/LlmQ）不在 AppJsonContext 里：测试工程不走 AOT，显式挂反射解析器
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    [Tool("p_all"), Description("all types")]
    public string PAll([Description("str")] string s, [Description("int")] int i, [Description("bool")] bool b, [Description("dbl")] double d,
        [Description("nullable str")] string? ns = null, [Description("opt int")] int oi = 5, [Description("opt bool")] bool ob = false,
        [Description("opt str")] string os = "x", CancellationToken cancellationToken = default)
        => $"s=<{s ?? "NULL"}> i={i} b={b} d={d} ns=<{ns ?? "NULL"}> oi={oi} ob={ob} os=<{os ?? "NULL"}>";

    [Tool("p_async"), Description("async")]
    public async Task<string> PAsync([Description("s")] string s, CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        return $"s=<{s ?? "NULL"}>";
    }

    [Tool("p_opt"), Description("all optional")]
    public string POpt([Description("o")] string o = "dflt", [Description("n")] int n = 3) => $"o=<{o}> n={n}";

    [Tool("p_list"), Description("list")]
    public string PList([Description("edits")] List<LlmEditOp> edits) => edits is null ? "NULL" : JsonSerializer.Serialize(edits);

    [Tool("p_strs"), Description("strs")]
    public string PStrs([Description("items")] IReadOnlyList<string> items) => items is null ? "NULL" : JsonSerializer.Serialize(items);

    [Tool("p_qs"), Description("qs")]
    public string PQs([Description("qs")] IReadOnlyList<LlmQ> qs) => qs is null ? "NULL" : JsonSerializer.Serialize(qs);

    [Tool("p_dbl"), Description("dbl")]
    public string PDbl([Description("d")] double d = 0.5) => $"d={d}";

    [Tool("p_nint"), Description("nint")]
    public string PNint([Description("n")] int? n = null) => $"n={(n?.ToString() ?? "NULL")}";

    [Tool("p_throw"), Description("throws")]
    public string PThrow() => throw new InvalidOperationException("boom");

    [Tool("p_throw_async"), Description("throws async")]
    public async Task<string> PThrowAsync()
    {
        await Task.Yield();
        throw new InvalidOperationException("boom async");
    }

    [Tool("p_void"), Description("void")]
    public void PVoid() { }

    [Tool("p_int"), Description("int ret")]
    public int PInt() => 42;

    /// <summary>与 SK 探针生成请求夹具时相同的历史。</summary>
    public static ChatHistory BuildHistory()
    {
        var history = new ChatHistory("SYS");
        history.AddUserMessage("hello");
        history.AddUserMessage([new TextContent("look"), new ImageContent(new byte[] { 1, 2, 3 }, "image/png")]);

        var first = new ChatMessageContent(AuthorRole.Assistant, "");
        first.Items.Add(new FunctionCallContent("p_async", "Probe", "call_1", new ToolArguments { ["s"] = "v" }));
        history.Add(first);
        history.Add(new ChatMessageContent(AuthorRole.Tool, [new FunctionResultContent("p_async", "Probe", "call_1", "result text")]));

        var second = new ChatMessageContent(AuthorRole.Assistant, (string?)null);
        second.Items.Add(new FunctionCallContent("p_all", "Probe", "call_2", new ToolArguments { ["s"] = "a", ["i"] = 1, ["b"] = true, ["d"] = 1.5 }));
        history.Add(second);
        history.Add(new ChatMessageContent(AuthorRole.Tool, [new FunctionResultContent("p_all", "Probe", "call_2", (object?)null)]));

        history.AddAssistantMessage("final");
        history.Add(new ChatMessageContent(AuthorRole.User, "with name") { AuthorName = "bob" });
        return history;
    }

    /// <summary>调用结果分类，口径与生成 sk-binding-matrix.json 时相同。</summary>
    public static async Task<string> Classify(ToolRegistry tools, FunctionCallContent call)
    {
        try
        {
            var result = await tools.InvokeAsync(call);
            return "ok:" + (result.Result?.ToString() ?? "null");
        }
        catch (ToolArgumentException ex) when (InvalidToolArgs.IsMissingArgument(ex))
        {
            return "missing:" + ex.ParameterName;
        }
        catch (ToolArgumentException ex) when (InvalidToolArgs.IsInvalidArguments(ex))
        {
            return "invalidjson";
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return "badvalue:" + ex.ParamName;
        }
        catch (ArgumentException ex) when (InvalidToolArgs.IsParameterTypeMismatch(ex))
        {
            return "typemismatch";
        }
        catch (Exception ex)
        {
            return "throws:" + ex.Message;
        }
    }
}

internal sealed class LlmProbe2
{
    [Tool("p2")]
    public string P2(string x) => $"x={x}";
}

/// <summary>不在 SK 对照里：插件名省略取类型名；工具名省略取方法名去掉 Async 后缀。</summary>
internal sealed class LlmProbeNaming
{
    [Tool]
    public string P2(string x) => $"x={x}";

    [Tool]
    public Task<string> FetchAsync() => Task.FromResult("f");
}

/// <summary>不在 SK 对照里：验证取消令牌注入；非公开、静态方法也能注册。</summary>
internal sealed class LlmProbeCt
{
    [Tool("p_ct")]
    private static bool PCt(CancellationToken cancellationToken) => cancellationToken.CanBeCanceled;
}
#pragma warning restore SKTG004
#pragma warning restore CA1822, CA1031

// ---------------- 进程内假 OpenAI 网关（TcpListener，写法与 3.222 相同；HttpListener 在 Windows 上要 URL ACL） ----------------

internal sealed record FakeLlmResponse(
    int Status,
    string ContentType,
    string Body,
    string? ExtraHeader = null,
    TimeSpan HoldAfterPayload = default,
    int ExtraContentLength = 0)
{
    public static FakeLlmResponse Sse(string body) => new(200, "text/event-stream", body);

    public static FakeLlmResponse Json(string body) => new(200, "application/json", body);

    /// <summary>
    /// 发完 <paramref name="body"/> 就挂住不再发（声明比实际多 <paramref name="missingBytes"/> 字节，
    /// 让客户端继续等），用来复现「网关卡住不发数据」的空闲超时。
    /// </summary>
    public static FakeLlmResponse Stall(string body, int missingBytes, TimeSpan hold)
        => new(200, "text/event-stream", body, null, hold, missingBytes);
}

internal sealed record FakeLlmRequest(string Head, string Body);

internal sealed class FakeLlmGateway : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<FakeLlmResponse> _responses = new();
    private readonly ConcurrentQueue<FakeLlmRequest> _requests = new();
    private readonly Task _loop;

    private FakeLlmGateway()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Endpoint = new Uri($"http://127.0.0.1:{port}/v1");
        _loop = Task.Run(AcceptLoopAsync);
    }

    public static FakeLlmGateway Start() => new();

    public Uri Endpoint { get; }

    /// <summary>已收到的请求（按到达顺序）。</summary>
    public IReadOnlyCollection<FakeLlmRequest> Requests => _requests.ToArray();

    /// <summary>排队一个响应；每个请求取一个，没有排队的响应时回 500。</summary>
    public void Enqueue(FakeLlmResponse response) => _responses.Enqueue(response);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var (head, body) = await ReadRequestAsync(stream);
            if (head.Length == 0) return;
            _requests.Enqueue(new FakeLlmRequest(head, body));

            var response = _responses.TryDequeue(out var next)
                ? next
                : new FakeLlmResponse(500, "text/plain", "no scripted response");
            var payload = Encoding.UTF8.GetBytes(response.Body);
            var header = new StringBuilder()
                .Append($"HTTP/1.1 {response.Status} {Reason(response.Status)}\r\n")
                .Append($"Content-Type: {response.ContentType}; charset=utf-8\r\n")
                .Append($"Content-Length: {payload.Length + response.ExtraContentLength}\r\n");
            if (response.ExtraHeader is { } extra) header.Append(extra).Append("\r\n");
            header.Append("Connection: close\r\n\r\n");
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header.ToString()));
            await stream.WriteAsync(payload);
            await stream.FlushAsync();
            if (response.HoldAfterPayload > TimeSpan.Zero)
                await Task.Delay(response.HoldAfterPayload, _cts.Token);
        }
        catch (IOException) { }
        catch (SocketException) { }
        catch (OperationCanceledException) { }
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        404 => "Not Found",
        429 => "Too Many Requests",
        500 => "Internal Server Error",
        503 => "Service Unavailable",
        _ => "Status",
    };

    private static async Task<(string Head, string Body)> ReadRequestAsync(NetworkStream stream)
    {
        var buffer = new MemoryStream();
        var chunk = new byte[16384];
        int headerEnd = -1, contentLength = 0;
        while (true)
        {
            var n = await stream.ReadAsync(chunk);
            if (n <= 0) break;
            buffer.Write(chunk, 0, n);
            var all = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
            if (headerEnd < 0)
            {
                headerEnd = all.IndexOf("\r\n\r\n"u8);
                if (headerEnd < 0) continue;
                foreach (var line in Encoding.ASCII.GetString(all[..headerEnd]).Split("\r\n"))
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                        contentLength = int.Parse(line["Content-Length:".Length..].Trim(), System.Globalization.CultureInfo.InvariantCulture);
            }
            if (buffer.Length >= headerEnd + 4 + contentLength) break;
        }
        if (headerEnd < 0) return ("", "");
        var bytes = buffer.ToArray();
        return (Encoding.ASCII.GetString(bytes, 0, headerEnd),
                Encoding.UTF8.GetString(bytes, headerEnd + 4, Math.Min(contentLength, bytes.Length - headerEnd - 4)));
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        try { await _loop; } catch { }
        _cts.Dispose();
    }
}
