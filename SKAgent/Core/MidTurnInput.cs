using System.Threading.Channels;

namespace SKAgent.Core;

/// <summary>
/// 执行中用户消息（Claude Code 的「一边跑一边说」）：终端提交线程把消息写进同一个输入通道，
/// Agent 工具循环在每次模型调用前取走「普通消息」注入当前轮——模型下一步就能看到并按新要求调整，
/// 不必等当前任务全部做完。
///
/// 设计约束（纯逻辑，无 Console 依赖，供 AgentService 与离线 E2E 共用）：
/// <list type="bullet">
///   <item>斜杠命令与 <c>!</c> Shell 不参与中途注入——它们必须由主循环按命令处理，
///         作为队列屏障留在通道里，顺序不会乱；</item>
///   <item>后台任务完成通知有固定前缀，留给主循环按通知语义处理，不能当成用户新指令；</item>
///   <item>只取一条、不等待：调用方循环取到 null 为止。</item>
/// </list>
/// </summary>
internal static class MidTurnInput
{
    /// <summary>判断一条输入是否适合中途注入：非空、不是斜杠命令、不是 ! Shell、不是系统通知。</summary>
    internal static bool IsInjectable(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        if (JobNotifications.IsNotification(text)) return false;
        var trimmed = text.TrimStart();
        return trimmed[0] != '/' && trimmed[0] != '!';
    }

    /// <summary>
    /// 从输入通道取一条可注入消息；队首不是普通消息（命令/Shell/通知/空）时返回 null，
    /// 让它留在通道里由主循环按原语义处理。只读不等待，供工具循环每步调用。
    /// </summary>
    internal static string? TryTake(ChannelReader<string> reader)
    {
        while (reader.TryPeek(out var pending))
        {
            if (!IsInjectable(pending)) return null;
            if (reader.TryRead(out var text)) return text;
        }
        return null;
    }
}
