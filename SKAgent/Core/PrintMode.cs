using System.Text.Json.Nodes;

namespace SKAgent.Core;

/// <summary>
/// 无界面（headless）模式：执行一条指令后退出，适合脚本/CI。
///
/// 输出契约：
///  - <b>stdout 只有结果</b>：文本模式写模型回复，JSON 模式写一条结构化结果；
///    启用 <c>--json-schema</c> 时输出的是校验通过、重新格式化的 JSON（失败则退出码 1）；
///  - <b>其余全部走 stderr</b>：启动横幅、设置层、流式过程、工具进度、钩子输出都被重定向，
///    保证 `SKAgent -p "..." --output-format json | jq` 拿到的永远是干净 JSON；
///  - <b>退出码</b>：0 成功 / 1 执行失败 / 2 参数错误（参数错误在 Program.cs 里直接返回）。
/// </summary>
public static class PrintMode
{
    public static async Task<int> RunAsync(CliOptions cli, AgentSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cli);
        ArgumentNullException.ThrowIfNull(settings);

        var prompt = cli.Prompt ?? "";
        var json = string.Equals(cli.OutputFormat, "json", StringComparison.OrdinalIgnoreCase);
        var streamJson = string.Equals(cli.OutputFormat, "stream-json", StringComparison.OrdinalIgnoreCase);
        var streamJsonInput = string.Equals(cli.InputFormat, "stream-json", StringComparison.OrdinalIgnoreCase);

        // --json-schema：把约束追加到本轮提示，并在返回后校验（schema 合法性已在参数解析期检查过）
        var schema = string.IsNullOrWhiteSpace(cli.JsonSchema)
            ? null
            : JsonSchemaValidator.ParseSchema(cli.JsonSchema, out _);
        if (schema is not null)
            prompt = prompt.Length == 0
                ? JsonSchemaValidator.BuildInstruction(cli.JsonSchema!)
                : $"{prompt}\n\n{JsonSchemaValidator.BuildInstruction(cli.JsonSchema!)}";

        // 先把 stdout 让给小日志（流式正文、工具调用进度、钩子输出都打到 stderr），
        // 收尾时再恢复 stdout 只写结果——避免污染管道下游。
        var stdout = Console.Out;
        Console.SetOut(Console.Error);

        AgentService? agent = null;
        StreamJsonWriter? stream = null;
        IDisposable? eventsSubscription = null;
        try
        {
            agent = await AgentService.CreateAsync(
                settings, cli.ResumeId, cli.Apply, cli.ContinueLatest, cli.SettingsFile, cli.ForkSession,
                cli.NoSessionPersistence, cli.SettingSources);
            agent.CleanTempDir();
            agent.ApplyStartupPermissionMode(cli.Permission);
            agent.ApplyStartupDirs(cli.AddDirs);

            if (streamJson)
            {
                // NDJSON 事件直写真正的 stdout（此时 Console.Out 已被指向 stderr）
                stream = new StreamJsonWriter(stdout);
                stream.Init(agent.SessionId, agent.CurrentModel, agent.WorkingRoot);
                // 宿主只订阅事件流（方案 A）：正文增量 → stream_event；工具开始/结束 →
                // assistant(tool_use) / user(tool_result)。不再占用 AgentService 的旧回调。
                var sink = stream;
                eventsSubscription = agent.Events.Subscribe(evt =>
                {
                    switch (evt)
                    {
                        case AssistantDeltaEvent delta:
                            sink.TextDelta(delta.Text);
                            break;
                        case ToolStartedEvent started:
                            sink.ToolUse(started.CallId, started.Tool, started.Arguments);
                            break;
                        case ToolFinishedEvent finished:
                            sink.ToolResult(finished.CallId, finished.Tool, finished.Content, finished.IsError);
                            break;
                    }
                }, "stream-json");
            }

            // 无界面模式不做交互式工具登记（ScanNewToolsAsync），只静默刷新清单
            await agent.RefreshSkillsDescriptionAsync();
            await agent.RefreshToolsDescriptionAsync();
            await agent.RefreshKnowledgeDescriptionAsync();

            // 模型常带前后空行：无界面输出去掉首尾空白，管道下游拿到的是干净结果。
            // --input-format stream-json：stdin 的每一行是一条用户消息，按顺序执行多轮，
            // 事件流在每轮结束时补一条 assistant；最终 result 用最后一轮的正文与用量。
            var reply = "";
            if (streamJsonInput)
            {
                if (!StreamJsonInput.TryReadStdin(Console.OpenStandardInput(), out var prompts, out var inputError))
                {
                    Console.SetOut(stdout);
                    if (stream is not null)
                        stream.Result("", agent.SessionId, agent.CurrentModel,
                            TokenUsage.Zero, null, isError: true, error: inputError);
                    else
                        Console.Error.WriteLine($"[失败] {inputError}");
                    return 1;
                }

                foreach (var turnPrompt in prompts)
                {
                    var (turnText, turnImages) = EnrichForSend(turnPrompt, agent);
                    reply = (await agent.SendAsync(turnText, turnImages, ct)).Trim();
                    if (stream is not null)
                        stream.AssistantMessage(reply);
                }
            }
            else
            {
                var (sendText, sendImages) = EnrichForSend(prompt, agent);
                reply = (await agent.SendAsync(sendText, sendImages, ct)).Trim();
            }

            // 结构化输出：解析 → 校验 → 重新格式化。不凭「看起来像 JSON」放过，
            // schema 是下游程序的契约，必须当场客观核对（失败即退出码 1，不输出半成品）。
            JsonNode? structured = null;
            var structuredFailure = (string?)null;
            if (schema is not null)
            {
                if (!JsonSchemaValidator.TryParseOutput(reply, out structured, out var parseError))
                    structuredFailure = $"--json-schema 校验失败：模型输出不是合法 JSON（{parseError}）";
                else if (JsonSchemaValidator.Validate(schema, structured) is { Ok: false } verdict)
                    structuredFailure = "--json-schema 校验失败：" + string.Join("；", verdict.Errors);
                else
                    reply = JsonSchemaValidator.Normalize(structured);
            }

            Console.SetOut(stdout);
            if (structuredFailure is not null)
            {
                if (stream is not null)
                {
                    stream.AssistantMessage(reply);
                    stream.Result(reply, agent.SessionId, agent.CurrentModel,
                        agent.LastTurnUsage, agent.LastTurnCost, isError: true, error: structuredFailure);
                }
                else if (json)
                    Console.WriteLine(CliOptions.FormatJson(
                        reply, agent.SessionId, agent.CurrentModel,
                        agent.LastTurnUsage, agent.LastTurnCost, isError: true, error: structuredFailure));
                else
                    Console.Error.WriteLine($"[失败] {structuredFailure}");
                return 1;
            }

            if (stream is not null)
            {
                // 一次模型回复结束补一条完整 assistant 事件（正文已在上面逐块发过），
                // 最后一行必须是 result——下游按「最后一行」取最终结果。
                // 流式输入已在每轮结束时发过 assistant，这里不再重复最后一条。
                if (!streamJsonInput)
                    stream.AssistantMessage(reply);
                stream.Result(reply, agent.SessionId, agent.CurrentModel,
                    agent.LastTurnUsage, agent.LastTurnCost, isError: false, structuredOutput: structured);
            }
            else if (json)
                Console.WriteLine(CliOptions.FormatJson(
                    reply, agent.SessionId, agent.CurrentModel,
                    agent.LastTurnUsage, agent.LastTurnCost, isError: false,
                    structuredOutput: structured));
            else
                Console.WriteLine(reply);
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.SetOut(stdout);
            if (stream is not null)
                stream.Result("", agent?.SessionId, agent?.CurrentModel ?? settings.Model,
                    TokenUsage.Zero, null, isError: true, error: "已取消");
            else if (json)
                Console.WriteLine(CliOptions.FormatJson(
                    "", agent?.SessionId, agent?.CurrentModel ?? settings.Model,
                    TokenUsage.Zero, null, isError: true, error: "已取消"));
            else
                Console.Error.WriteLine("[失败] 已取消");
            return 1;
        }
        catch (Exception ex)
        {
            Console.SetOut(stdout);
            if (stream is not null)
                stream.Result("", agent?.SessionId, agent?.CurrentModel ?? settings.Model,
                    agent?.LastTurnUsage ?? TokenUsage.Zero, agent?.LastTurnCost,
                    isError: true, error: ex.Message);
            else if (json)
                Console.WriteLine(CliOptions.FormatJson(
                    "", agent?.SessionId, agent?.CurrentModel ?? settings.Model,
                    agent?.LastTurnUsage ?? TokenUsage.Zero, agent?.LastTurnCost,
                    isError: true, error: ex.Message));
            else
            {
                Console.Error.WriteLine($"[失败] {ex.Message}");
                // 「网关不认识这个模型名」换模型即可解决，给一条可执行提示；
                // JSON/stream-json 的 error 字段仍保留原始报错，不掺入建议文本。
                if (ModelNameResolver.IsUnknownModel(ex))
                    Console.Error.WriteLine(ModelNameResolver.OneLine(ex, agent?.CurrentModel ?? settings.Model));
            }
            return 1;
        }
        finally
        {
            Console.SetOut(stdout);
            eventsSubscription?.Dispose();
            if (agent is not null)
            {
                // 收尾清理失败不应改变已确定的退出码
                try { await agent.DisposeAsync(); }
                catch (Exception ex) { Console.Error.WriteLine($"[清理失败] {ex.Message}"); }
            }
        }
    }

    /// <summary>
    /// 无界面模式的输入预处理：与交互模式、执行中消息共用 <see cref="InputEnrichment"/>。
    /// 不处理 <c>@session:</c>——无界面模式没有交互输入栏的会话浏览语境，且提示只写 stderr，
    /// 宿主拿不到「已引用哪个会话」的回执（需要时单独评估）。
    /// </summary>
    private static (string Text, IReadOnlyList<ImageAttachment>? Images) EnrichForSend(
        string input, AgentService agent)
    {
        var enriched = InputEnrichment.Prepare(input, agent.WorkingRoot);
        foreach (var notice in enriched.Notices)
            Console.Error.WriteLine(notice.Level == InputNoticeLevel.Warning
                ? $"[警告] {notice.Text}"
                : notice.Text);
        return (enriched.Text, enriched.Images.Count > 0 ? enriched.Images : null);
    }
}
