using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;

namespace SKAgent.Core;

/// <summary>
/// 历史形状修复：把「工具调用 ↔ 工具结果」配对补平，并保证助手消息之前出现过用户消息。
///
/// 为什么需要：不同网关对消息序列的校验松紧不一。同一条历史在 A 网关能跑，换到 B 网关就
/// 400 `inference request is invalid`（实测本仓库网关就拒绝 `[system, summary, assistant(tool_calls), tool]`）。
/// 这些形状通常来自**历史被截断**——`/rewind` 回退、条数裁剪、压缩切点落在调用链中间——
/// 而不是用户的问题，直接把这轮判死太可惜。
///
/// 因此模型调用被 400/422 拒绝时，先跑一次修复再重试**一次**：
///   - 没有配对结果的工具调用 → 删掉该调用项（保留同条消息里的正文）；
///   - 没有对应调用的工具结果（孤儿）→ 删掉该结果项；
///   - 清空后的空消息 → 整条丢弃；
///   - 首个非系统消息不是 user → 在它前面补一条「继续执行」的 user 消息。
///
/// 纯逻辑（只改传入的 <see cref="ChatHistory"/>，不读文件、不打印），供 E2E 直接验证。
/// </summary>
internal static class HistorySanitizer
{
    /// <summary>补位用的用户消息：说明历史刚被修正，让模型接着做而不是从头来过。</summary>
    public const string ContinuationPrompt = "（历史已修正，请继续执行上面的任务。）";

    /// <summary>一次修复做了什么。全是 0 表示历史本来就没问题（调用方据此不要把 400 当成历史问题）。</summary>
    public readonly record struct Report(
        int DroppedCalls,
        int DroppedResults,
        int InsertedUser,
        int DroppedMessages)
    {
        public bool Changed => DroppedCalls + DroppedResults + InsertedUser + DroppedMessages > 0;

        /// <summary>终端/日志用的一行说明。</summary>
        public string Describe()
        {
            var parts = new List<string>();
            if (DroppedCalls > 0) parts.Add($"移除未完成的工具调用 {DroppedCalls} 个");
            if (DroppedResults > 0) parts.Add($"移除无主的工具结果 {DroppedResults} 条");
            if (DroppedMessages > 0) parts.Add($"丢弃空消息 {DroppedMessages} 条");
            if (InsertedUser > 0) parts.Add("补一条用户消息");
            return parts.Count == 0 ? "无改动" : string.Join("、", parts);
        }
    }

    /// <summary>就地修复 <paramref name="history"/>，返回修复报告。</summary>
    public static Report Sanitize(ChatHistory history)
    {
        if (history.Count == 0) return default;

        // 先扫全量 id：一个调用可能的结果在很后面（并行/多步），先收集再配对，
        // 不能只和相邻消息比——否则合法的跨消息配对会被误删。
        var callIds = new HashSet<string>(StringComparer.Ordinal);
        var resultIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var message in history)
        {
            foreach (var call in message.Items.OfType<FunctionCallContent>())
                if (!string.IsNullOrEmpty(call.Id)) callIds.Add(call.Id);
            foreach (var result in message.Items.OfType<FunctionResultContent>())
                if (!string.IsNullOrEmpty(result.CallId)) resultIds.Add(result.CallId);
        }

        var droppedCalls = 0;
        var droppedResults = 0;
        var droppedMessages = 0;

        for (var i = history.Count - 1; i >= 0; i--)
        {
            var message = history[i];
            if (message.Role == AuthorRole.System) continue; // 系统提示与摘要保持原样

            for (var j = message.Items.Count - 1; j >= 0; j--)
            {
                switch (message.Items[j])
                {
                    // 没有对应调用的结果（典型来源：回退/裁剪把调用消息切掉了）
                    case FunctionResultContent result
                        when string.IsNullOrEmpty(result.CallId) || !callIds.Contains(result.CallId):
                        message.Items.RemoveAt(j);
                        droppedResults++;
                        break;

                    // 没有结果回填的调用（典型来源：回退把结果切掉了）
                    case FunctionCallContent call
                        when string.IsNullOrEmpty(call.Id) || !resultIds.Contains(call.Id):
                        message.Items.RemoveAt(j);
                        droppedCalls++;
                        break;
                }
            }

            // 条目被清空、正文也空 → 整条消息没有信息量（保留会变成空 content 的 assistant 消息）
            if (message.Items.Count == 0 && string.IsNullOrWhiteSpace(message.Content))
            {
                history.RemoveAt(i);
                droppedMessages++;
            }
        }

        // OpenAI 兼容网关要求「助手消息之前出现过用户消息」：历史被截断后首条常是
        // assistant（工具调用）或 tool，直接发出去就是 400。
        var insertedUser = 0;
        var firstNonSystem = -1;
        for (var i = 0; i < history.Count; i++)
        {
            if (history[i].Role == AuthorRole.System) continue;
            firstNonSystem = i;
            break;
        }
        if (firstNonSystem >= 0 && history[firstNonSystem].Role != AuthorRole.User)
        {
            history.Insert(firstNonSystem, new ChatMessageContent(AuthorRole.User, ContinuationPrompt));
            insertedUser = 1;
        }

        return new Report(droppedCalls, droppedResults, insertedUser, droppedMessages);
    }
}
