using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using SKAgent.Llm;

namespace SKAgent.Core;

/// <summary>
/// <c>--output-format stream-json</c> 的 NDJSON 事件写入器（对标 Claude Code 的 stream-json）。
///
/// 契约：<b>每行一个完整 JSON 对象</b>（NDJSON），只写 stdout；日志/流式原文/工具进度仍走 stderr。
/// 事件顺序：
///   1. <c>system/init</c>——会话开始（session_id / model / cwd）；
///   2. <c>stream_event</c>——模型正文增量（逐块）；
///   3. <c>assistant</c>——一次模型回复结束（正文 + tool_use 块，工具调用在真正执行前发出）；
///   4. <c>user</c>——工具结果（tool_result）；
///   5. <c>result</c>——最终结果，字段与 <c>--output-format json</c> 完全一致（单行）。
/// </summary>
public sealed class StreamJsonWriter
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly TextWriter _output;
    private readonly object _gate = new();

    public StreamJsonWriter(TextWriter output)
    {
        ArgumentNullException.ThrowIfNull(output);
        _output = output;
    }

    /// <summary>会话开始事件。</summary>
    public void Init(string? sessionId, string? model, string? workingRoot) =>
        Emit(new JsonObject
        {
            ["type"] = "system",
            ["subtype"] = "init",
            ["session_id"] = sessionId,
            ["model"] = model,
            ["cwd"] = workingRoot,
            ["output_format"] = "stream-json",
        });

    /// <summary>模型正文增量（每个流式块一条）。</summary>
    public void TextDelta(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        Emit(new JsonObject
        {
            ["type"] = "stream_event",
            ["event"] = new JsonObject
            {
                ["type"] = "text_delta",
                ["text"] = text,
            },
        });
    }

    /// <summary>一次模型回复结束（正文；没有正文时省略该事件由调用方决定）。</summary>
    public void AssistantMessage(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        Emit(new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = new JsonArray
                {
                    (JsonNode)new JsonObject { ["type"] = "text", ["text"] = text },
                },
            },
        });
    }

    /// <summary>模型请求调用工具（在执行前发出）。</summary>
    public void ToolUse(FunctionCallContent call)
    {
        ArgumentNullException.ThrowIfNull(call);
        ToolUse(call.Id, call.FunctionName, ArgumentMap(call));
    }

    /// <summary>
    /// 模型请求调用工具（纯数据版，供事件流宿主使用，不依赖 <see cref="FunctionCallContent"/>）。
    /// </summary>
    public void ToolUse(string? id, string? name, IReadOnlyDictionary<string, object?>? input)
    {
        Emit(new JsonObject
        {
            ["type"] = "assistant",
            ["message"] = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = new JsonArray
                {
                    (JsonNode)new JsonObject
                    {
                        ["type"] = "tool_use",
                        ["id"] = id,
                        ["name"] = name,
                        ["input"] = InputNode(input),
                    },
                },
            },
        });
    }

    /// <summary>工具执行结果。</summary>
    public void ToolResult(FunctionCallContent call, string? content, bool isError)
    {
        ArgumentNullException.ThrowIfNull(call);
        ToolResult(call.Id, call.FunctionName, content, isError);
    }

    /// <summary>
    /// 工具执行结果（纯数据版，供事件流宿主使用）。
    /// </summary>
    public void ToolResult(string? id, string? name, string? content, bool isError)
    {
        Emit(new JsonObject
        {
            ["type"] = "user",
            ["message"] = new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray
                {
                    (JsonNode)new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = id,
                        ["name"] = name,
                        ["content"] = content ?? "",
                        ["is_error"] = isError,
                    },
                },
            },
        });
    }

    /// <summary>最终结果（与 json 模式字段一致，单行）。</summary>
    public void Result(
        string? reply, string? sessionId, string? model,
        TokenUsage usage, decimal? cost, bool isError, string? error = null,
        JsonNode? structuredOutput = null) =>
        WriteRaw(CliOptions.FormatJson(
            reply, sessionId, model, usage, cost, isError, error, structuredOutput, indented: false));

    private void Emit(JsonObject payload) =>
        WriteRaw(payload.ToJsonString(Options));

    private static JsonObject InputNode(IReadOnlyDictionary<string, object?>? input)
    {
        var node = new JsonObject();
        if (input is not null)
            foreach (var pair in input)
                node[pair.Key] = AppJson.ToNode(pair.Value);
        return node;
    }

    private void WriteRaw(string line)
    {
        lock (_gate)
        {
            _output.WriteLine(line);
            _output.Flush();
        }
    }

    /// <summary>把工具参数转成普通字典再序列化（不直接序列化 ToolArguments，避免带出元数据）。</summary>
    private static Dictionary<string, object?> ArgumentMap(FunctionCallContent call)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (call.Arguments is { } arguments)
            foreach (var pair in arguments)
                map[pair.Key] = pair.Value;
        return map;
    }
}
